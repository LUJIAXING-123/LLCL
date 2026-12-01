using System.Text.Json;
using System.Text.Json.Nodes;
using LLCL.Core.Minecraft;

namespace LLCL.Core.Resources;

public enum ResourceType
{
    Mod,
    Modpack,
    ResourcePack,
    Shader,
    World,
    Datapack
}

public enum ResourceSource
{
    Modrinth,
    CurseForge
}

/// <summary>搜索结果中的一项。</summary>
public sealed class ResourceHit
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Author { get; init; } = string.Empty;
    public long Downloads { get; init; }
    public string? IconUrl { get; init; }
    public ResourceSource Source { get; init; }
    public ResourceType Type { get; init; }
    public string? LatestVersion { get; init; }
    public string? Categories { get; init; }

    /// <summary>标识名，用于跨源判重（PCL 的 IsLike 会比对 slug）。</summary>
    public string Slug { get; init; } = string.Empty;

    /// <summary>支持的 Mod 加载器，已排序合并为字符串，用于跨源判重。</summary>
    public string? Loaders { get; init; }

    /// <summary>支持的 MC 版本，已排序合并为字符串，用于跨源判重。</summary>
    public string? GameVersions { get; init; }

    /// <summary>最后更新时间，用于跨源判重。</summary>
    public DateTime? Updated { get; init; }
}

/// <summary>可下载的具体文件。</summary>
public sealed class ResourceFile
{
    public string Url { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public string? Sha1 { get; init; }
    public long Size { get; init; }
    public string VersionName { get; init; } = string.Empty;
    public string? GameVersions { get; init; }
    public string? Loaders { get; init; }

    /// <summary>该文件声明的前置依赖。</summary>
    public IReadOnlyList<ResourceDependency> Dependencies { get; init; } = [];

    /// <summary>所属项目 ID（下载后写进 .llcl-meta.json，供模组管理页追溯来源）。</summary>
    public string? ProjectId { get; init; }

    /// <summary>来源平台名：Modrinth / CurseForge。</summary>
    public string? SourceName { get; init; }

    /// <summary>项目 slug（Modrinth 的可读标识）。</summary>
    public string? Slug { get; init; }
}

/// <summary>资源的前置依赖项。</summary>
public sealed class ResourceDependency
{
    /// <summary>前置项目 ID；Modrinth 为字符串，CurseForge 为数字字符串。</summary>
    public string ProjectId { get; init; } = string.Empty;

    /// <summary>指定版本 ID，可能为空，表示任选可用版本。</summary>
    public string? VersionId { get; init; }

    /// <summary>依赖类型：required / optional / incompatible 等。</summary>
    public string Kind { get; init; } = "required";

    /// <summary>项目名称，取不到时回退为 ID。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>是否为必须安装的前置。</summary>
    public bool IsRequired => Kind.Equals("required", StringComparison.OrdinalIgnoreCase);
}


/// <summary>
/// 社区资源下载：Modrinth 与 CurseForge（经 mcimirror 镜像）。
/// </summary>
public static class ResourceService
{
    private const string ModrinthApi = "https://api.modrinth.com/v2";

    /// <summary>
    /// 判断已存在的文件是否可以复用：有 SHA1 就必须哈希一致，
    /// 否则退回大小比较（大小未知时视为不可用，重新下载）。
    /// </summary>
    private static bool IsExistingFileUsable(string path, ResourceFile file)
    {
        try
        {
            if (!File.Exists(path)) return false;

            if (!string.IsNullOrWhiteSpace(file.Sha1))
            {
                using var stream = File.OpenRead(path);
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(stream));
                return string.Equals(hash, file.Sha1, StringComparison.OrdinalIgnoreCase);
            }

            return file.Size > 0 && new FileInfo(path).Length == file.Size;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 中文简介查询与缓存。键为「来源:项目 ID」。
    /// 列表每页 40 条，同一次浏览里会反复回填，缓存能避免重复请求。
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?>
        TranslationCache = new(StringComparer.Ordinal);

    /// <summary>
    /// 取项目的中文简介。数据来自 PCL 使用的同一个翻译服务
    /// （mod.mcimirror.top，与 CurseForge 镜像同一站点）。
    /// 没有译文或请求失败时返回 null，调用方继续显示原文。
    /// </summary>
    public static async Task<string?> GetTranslatedDescriptionAsync(ResourceSource source, string id,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;

        var key = $"{(source == ResourceSource.Modrinth ? "modrinth" : "curseforge")}:{id}";
        if (TranslationCache.TryGetValue(key, out var cached)) return cached;

        try
        {
            var from = source == ResourceSource.Modrinth ? "modrinth" : "curseforge";

            // 只请求一次。没有译文的项目会返回 404，这是正常情况，
            // 默认重试 3 次会让每条未收录的模组白等四秒并刷一堆告警。
            var body = await Net.Http.GetStringAsync(
                    $"https://mod.mcimirror.top/translate/{from}/{id}", 1, ct)
                .ConfigureAwait(false);

            var json = System.Text.Json.Nodes.JsonNode.Parse(body);
            var text = json?["translated"]?.GetValue<string>();
            var result = string.IsNullOrWhiteSpace(text) ? null : text.Trim();

            TranslationCache[key] = result;
            return result;
        }
        catch (Exception ex)
        {
            // 翻译只是锦上添花，失败不能影响列表
            Logger.Debug($"获取中文简介失败 {key}: {ex.Message}");
            TranslationCache[key] = null;
            return null;
        }
    }
    private const string ModrinthMirror = "https://mod.mcimirror.top/modrinth/v2";
    private const string CurseForgeMirror = "https://mod.mcimirror.top/curseforge/v1";

    public static string TypeToProjectType(ResourceType type) => type switch
    {
        ResourceType.Mod => "mod",
        ResourceType.Modpack => "modpack",
        ResourceType.ResourcePack => "resourcepack",
        ResourceType.Shader => "shader",
        ResourceType.World => "world",
        _ => "datapack"
    };

    /// <summary>CurseForge classId 映射。</summary>
    private static int TypeToClassId(ResourceType type) => type switch
    {
        ResourceType.Mod => 6,
        ResourceType.Modpack => 4471,
        ResourceType.ResourcePack => 12,
        ResourceType.Shader => 6552,
        ResourceType.World => 17,
        _ => 6
    };

    // ---------------- Modrinth ----------------

    /// <summary>搜索 Modrinth 资源。</summary>
    public static async Task<List<ResourceHit>> SearchModrinthAsync(string query, ResourceType type,
        string? gameVersion = null, string? loader = null, int limit = 20, int offset = 0,
        CancellationToken ct = default)
    {
        var facets = new List<string> { $"[[\"project_type:{TypeToProjectType(type)}\"]" };
        if (!string.IsNullOrEmpty(gameVersion)) facets[0] += $",[\"versions:{gameVersion}\"]";
        if (!string.IsNullOrEmpty(loader) && type is ResourceType.Mod or ResourceType.Modpack)
            facets[0] += $",[\"categories:{loader}\"]";
        facets[0] += "]";

        var url = $"{ModrinthApi}/search?query={Uri.EscapeDataString(query)}" +
                  $"&facets={Uri.EscapeDataString(facets[0])}&limit={limit}&offset={offset}" +
                  "&index=relevance";

        var json = await GetJsonWithFallbackAsync(url, ModrinthMirror + url[ModrinthApi.Length..], ct)
            .ConfigureAwait(false);
        if (json is null) return [];

        var hits = new List<ResourceHit>();
        if (json["hits"] is not JsonArray arr) return hits;

        foreach (var item in arr)
        {
            if (item is not JsonObject obj) continue;

            // Modrinth 的 versions 是支持的 MC 版本列表，categories 里混有加载器名
            var modrinthVersions = obj["versions"] is JsonArray vArr
                ? string.Join(",", vArr.Select(v => v?.GetValue<string>() ?? string.Empty)
                    .Where(s => s.Length > 0).OrderBy(s => s, StringComparer.Ordinal))
                : null;

            var modrinthLoaders = obj["categories"] is JsonArray cArr
                ? string.Join(",", cArr.Select(c => c?.GetValue<string>() ?? string.Empty)
                    .Where(IsLoaderName).OrderBy(s => s, StringComparer.Ordinal))
                : null;

            hits.Add(new ResourceHit
            {
                Id = obj["project_id"]?.GetValue<string>() ?? string.Empty,
                Name = obj["title"]?.GetValue<string>() ?? string.Empty,
                Description = obj["description"]?.GetValue<string>() ?? string.Empty,
                Author = obj["author"]?.GetValue<string>() ?? string.Empty,
                Downloads = obj["downloads"]?.GetValue<long>() ?? 0,
                IconUrl = obj["icon_url"]?.GetValue<string>(),
                Source = ResourceSource.Modrinth,
                Type = type,
                Slug = obj["slug"]?.GetValue<string>() ?? string.Empty,
                Loaders = modrinthLoaders,
                GameVersions = modrinthVersions,
                Updated = ParseDate(obj["date_modified"]),
                LatestVersion = obj["versions"] is JsonArray vs && vs.Count > 0
                    ? vs[^1]?.GetValue<string>()
                    : null,
                Categories = obj["categories"] is JsonArray cats
                    ? string.Join(", ", cats.Select(c => c?.GetValue<string>() ?? string.Empty))
                    : null
            });
        }

        return hits;
    }

    /// <summary>判断分类名是否为 Mod 加载器。</summary>
    private static bool IsLoaderName(string name) =>
        name is "forge" or "fabric" or "neoforge" or "quilt" or "liteloader" or "rift";

    /// <summary>解析 API 返回的时间字符串。</summary>
    private static DateTime? ParseDate(JsonNode? node)
    {
        var text = node?.GetValue<string>();
        return DateTime.TryParse(text, out var value) ? value : null;
    }

    /// <summary>CurseForge 的加载器枚举值。</summary>
    private static int LoaderToCurseForgeId(string loader) => loader.ToLowerInvariant() switch
    {
        "forge" => 1,
        "fabric" => 4,
        "quilt" => 5,
        "neoforge" => 6,
        _ => 0
    };

    /// <summary>查询项目名称，用于展示前置依赖。</summary>
    public static async Task<string?> GetProjectNameAsync(ResourceSource source, string projectId,
        CancellationToken ct = default)
    {
        try
        {
            var url = source == ResourceSource.Modrinth
                ? $"{ModrinthApi}/project/{projectId}"
                : $"{CurseForgeMirror}/mods/{projectId}";

            var json = source == ResourceSource.Modrinth
                ? await GetJsonWithFallbackAsync(url, ModrinthMirror + url[ModrinthApi.Length..], ct)
                    .ConfigureAwait(false)
                : await GetJsonAsync(url, ct).ConfigureAwait(false);

            if (json is null) return null;

            // CurseForge 的项目对象包在 data 里
            var obj = source == ResourceSource.Modrinth
                ? json as JsonObject
                : json["data"] as JsonObject;

            return obj?["title"]?.GetValue<string>() ?? obj?["name"]?.GetValue<string>();
        }
        catch (Exception ex)
        {
            Logger.Debug($"查询前置项目名称失败 {projectId}: {ex.Message}");
            return null;
        }
    }


    /// <summary>获取 Modrinth 项目的可用文件列表。</summary>
    public static async Task<List<ResourceFile>> GetModrinthFilesAsync(string projectId, string? gameVersion,
        string? loader, CancellationToken ct = default)
    {
        var url = $"{ModrinthApi}/project/{projectId}/version";
        if (!string.IsNullOrEmpty(gameVersion) || !string.IsNullOrEmpty(loader))
        {
            var parts = new List<string>();
            if (gameVersion is not null) parts.Add($"game_versions=%5B%22{Uri.EscapeDataString(gameVersion)}%22%5D");
            if (loader is not null) parts.Add($"loaders=%5B%22{Uri.EscapeDataString(loader)}%22%5D");
            url += "?" + string.Join("&", parts);
        }

        var json = await GetJsonWithFallbackAsync(url, ModrinthMirror + url[ModrinthApi.Length..], ct)
            .ConfigureAwait(false);
        if (json is JsonArray arr)
        {
            var files = new List<ResourceFile>();
            foreach (var version in arr)
            {
                if (version is not JsonObject obj) continue;
                if (obj["files"] is not JsonArray fileArr) continue;

                foreach (var file in fileArr)
                {
                    if (file is not JsonObject fileObj) continue;
                    var primary = fileObj["primary"]?.GetValue<bool>() ?? false;

                    // 依赖挂在版本对象上，同一版本的所有文件共享
                    var deps = new List<ResourceDependency>();
                    if (obj["dependencies"] is JsonArray depArr)
                    {
                        foreach (var dep in depArr)
                        {
                            if (dep is not JsonObject depObj) continue;
                            deps.Add(new ResourceDependency
                            {
                                ProjectId = depObj["project_id"]?.GetValue<string>() ?? string.Empty,
                                VersionId = depObj["version_id"]?.GetValue<string>(),
                                Kind = depObj["dependency_type"]?.GetValue<string>() ?? "required"
                            });
                        }
                    }

                    files.Add(new ResourceFile
                    {
                        Url = fileObj["url"]?.GetValue<string>() ?? string.Empty,
                        FileName = fileObj["filename"]?.GetValue<string>() ?? string.Empty,
                        Sha1 = fileObj["hashes"]?["sha1"]?.GetValue<string>(),
                        Size = fileObj["size"]?.GetValue<long>() ?? 0,
                        VersionName = obj["name"]?.GetValue<string>() ?? obj["version_number"]?.GetValue<string>() ?? string.Empty,
                        GameVersions = obj["game_versions"] is JsonArray gv
                            ? string.Join(", ", gv.Select(v => v?.GetValue<string>() ?? string.Empty))
                            : null,
                        Loaders = obj["loaders"] is JsonArray ld
                            ? string.Join(", ", ld.Select(v => v?.GetValue<string>() ?? string.Empty))
                            : null,
                        Dependencies = deps.Where(d => !string.IsNullOrEmpty(d.ProjectId)).ToList(),

                        // 记下来源，安装后写进 .llcl-meta.json
                        ProjectId = projectId,
                        SourceName = "Modrinth",
                        Slug = projectId
                    });

                    if (primary) break;
                }
            }

            return files;
        }

        return [];
    }

    // ---------------- CurseForge ----------------

    /// <summary>
    /// 搜索 CurseForge 资源（经镜像）。
    /// <para>
    /// 排序参数按 PCL-CE 的 Default 分支取 2。
    /// CurseForge 的枚举不直觉：2 是「关注数」、4 是「相关性」、6 才是「下载量」。
    /// 虽然 2 对应关注数，但 PCL 的默认浏览也用它，为保证两边的结果一致这里沿用。
    /// </para>
    /// </summary>
    public static async Task<List<ResourceHit>> SearchCurseForgeAsync(string query, ResourceType type,
        string? gameVersion = null, string? loader = null, int limit = 20, int offset = 0,
        CancellationToken ct = default)
    {
        var url = $"{CurseForgeMirror}/mods/search?gameId=432&classId={TypeToClassId(type)}" +
                  $"&searchFilter={Uri.EscapeDataString(query)}&pageSize={limit}" +
                  $"&index={offset}&sortField=2&sortOrder=desc";
        if (!string.IsNullOrEmpty(gameVersion))
            url += $"&gameVersion={Uri.EscapeDataString(gameVersion)}";
        if (!string.IsNullOrEmpty(loader) && LoaderToCurseForgeId(loader) is > 0 and var loaderId)
            url += $"&modLoaderType={loaderId}";

        var json = await GetJsonAsync(url, ct).ConfigureAwait(false);
        if (json?["data"] is not JsonArray arr) return [];

        var hits = new List<ResourceHit>();
        foreach (var item in arr)
        {
            if (item is not JsonObject obj) continue;

            // latestFilesIndexes 里同时带着 MC 版本与加载器，按项目去重合并
            string? cfVersions = null;
            string? cfLoaders = null;
            if (obj["latestFilesIndexes"] is JsonArray indexes)
            {
                var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var loaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var entry in indexes)
                {
                    if (entry is not JsonObject e) continue;

                    var gv = e["gameVersion"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(gv)) versions.Add(gv);

                    var cfLoaderId = e["modLoader"]?.GetValue<int>() ?? 0;
                    var name = cfLoaderId switch
                    {
                        1 => "forge",
                        4 => "fabric",
                        5 => "quilt",
                        6 => "neoforge",
                        _ => null
                    };
                    if (name is not null) loaders.Add(name);
                }

                if (versions.Count > 0)
                    cfVersions = string.Join(",", versions.OrderBy(s => s, StringComparer.Ordinal));
                if (loaders.Count > 0)
                    cfLoaders = string.Join(",", loaders.OrderBy(s => s, StringComparer.Ordinal));
            }

            hits.Add(new ResourceHit
            {
                Id = obj["id"]?.GetValue<long>().ToString() ?? string.Empty,
                Name = obj["name"]?.GetValue<string>() ?? string.Empty,
                Description = obj["summary"]?.GetValue<string>() ?? string.Empty,
                Author = obj["authors"] is JsonArray authors && authors.Count > 0
                    ? authors[0]?["name"]?.GetValue<string>() ?? string.Empty
                    : string.Empty,
                Downloads = obj["downloadCount"]?.GetValue<long>() ?? 0,
                IconUrl = obj["logo"]?["thumbnailUrl"]?.GetValue<string>(),
                Source = ResourceSource.CurseForge,
                Type = type,
                Slug = obj["slug"]?.GetValue<string>() ?? string.Empty,
                Loaders = cfLoaders,
                GameVersions = cfVersions,
                Updated = ParseDate(obj["dateModified"]),
                LatestVersion = obj["latestFilesIndexes"] is JsonArray idx && idx.Count > 0
                    ? idx[0]?["filename"]?.GetValue<string>()
                    : null
            });
        }

        return hits;
    }

    /// <summary>获取 CurseForge 项目的文件列表。</summary>
    public static async Task<List<ResourceFile>> GetCurseForgeFilesAsync(string projectId, string? gameVersion,
        string? loader = null, CancellationToken ct = default)
    {
        var url = $"{CurseForgeMirror}/mods/{projectId}/files?pageSize=50";
        if (!string.IsNullOrEmpty(gameVersion))
            url += $"&gameVersion={Uri.EscapeDataString(gameVersion)}";
        if (!string.IsNullOrEmpty(loader) && LoaderToCurseForgeId(loader) is > 0 and var loaderId)
            url += $"&modLoaderType={loaderId}";

        var json = await GetJsonAsync(url, ct).ConfigureAwait(false);
        if (json?["data"] is not JsonArray arr) return [];

        var files = new List<ResourceFile>();
        foreach (var item in arr)
        {
            if (item is not JsonObject obj) continue;
            var downloadUrl = obj["downloadUrl"]?.GetValue<string>();
            if (string.IsNullOrEmpty(downloadUrl)) continue;

            var deps = new List<ResourceDependency>();
            if (obj["dependencies"] is JsonArray depArr)
            {
                foreach (var dep in depArr)
                {
                    if (dep is not JsonObject depObj) continue;
                    var modId = depObj["modId"]?.GetValue<long>();
                    if (modId is null or 0) continue;

                    // relationType: 2=可选 3=必需 5=不兼容，其余按可选处理
                    var relation = depObj["relationType"]?.GetValue<int>() ?? 0;
                    deps.Add(new ResourceDependency
                    {
                        ProjectId = modId.Value.ToString(),
                        Kind = relation switch
                        {
                            3 => "required",
                            5 => "incompatible",
                            _ => "optional"
                        }
                    });
                }
            }

            files.Add(new ResourceFile
            {
                Url = downloadUrl,
                FileName = obj["fileName"]?.GetValue<string>() ?? string.Empty,
                Sha1 = obj["hashes"] is JsonArray hashes
                    ? hashes.FirstOrDefault(h => h?["algo"]?.GetValue<int>() == 1)?["value"]?.GetValue<string>()
                    : null,
                Size = obj["fileLength"]?.GetValue<long>() ?? 0,
                VersionName = obj["displayName"]?.GetValue<string>() ?? string.Empty,
                GameVersions = obj["gameVersions"] is JsonArray gv
                    ? string.Join(", ", gv.Select(v => v?.GetValue<string>() ?? string.Empty))
                    : null,
                Dependencies = deps,

                // 记下来源，安装后写进 .llcl-meta.json
                ProjectId = projectId,
                SourceName = "CurseForge"
            });
        }

        return files;
    }

    // ---------------- 下载到实例 ----------------

    /// <summary>把资源文件下载到对应目录（mods/resourcepacks/shaderpacks/saves）。</summary>
    public static async Task<string> DownloadToVersionAsync(ResourceFile file, string versionId,
        ResourceType type, IProgress<(string step, double ratio)>? progress = null,
        CancellationToken ct = default)
    {
        // 与 PCL 一致：默认放入 .minecraft 根目录的对应子目录，开启版本隔离后放入 versions/<id>
        var settings = VersionSettings.Load(versionId);
        var baseDir = settings.GetGameDir(versionId);
        // 整合包不是「放进某个子目录」的资源，而是需要解压成独立实例，
        // 误走这条路径会把 .mrpack 直接丢进 mods 目录，游戏根本加载不了。
        // 正确的入口是 ModpackInstaller.InstallAsync。
        if (type == ResourceType.Modpack)
        {
            throw new InvalidOperationException(
                "整合包需要单独安装，请使用 ModpackInstaller 进行解压与依赖补全。");
        }

        var subDir = type switch
        {
            ResourceType.Mod => "mods",
            ResourceType.ResourcePack => "resourcepacks",
            ResourceType.Shader => "shaderpacks",
            ResourceType.World => "saves",
            _ => "mods"
        };

        var targetDir = Path.Combine(baseDir, subDir);
        Directory.CreateDirectory(targetDir);

        var target = Path.Combine(targetDir, file.FileName);

        // 已存在时不能只看大小：
        // 同大小的损坏文件（下载中断、磁盘错误）会被当成已完成直接跳过，
        // 而后续下载器的哈希校验也就永远轮不到它，坏文件会一直留在版本里。
        // 有 SHA1 就先比对哈希；没有哈希才退回比大小。
        if (File.Exists(target) && IsExistingFileUsable(target, file))
        {
            progress?.Report(("已存在，跳过", 1.0));
            return target;
        }

        progress?.Report(($"下载 {file.FileName}", 0.1));

        var downloader = new Net.FileDownloader();
        downloader.Progress += (_, e) =>
        {
            if (e.TotalBytes > 0)
                progress?.Report(($"下载 {file.FileName}", 0.1 + 0.9 * e.DownloadedBytes / e.TotalBytes));
        };

        await downloader.DownloadAllAsync(
        [
            new Net.DownloadItem
            {
                Url = file.Url,
                TargetPath = target,
                Sha1 = file.Sha1,
                Size = file.Size
            }
        ], ct).ConfigureAwait(false);

        // 记录来源，供模组管理页展示与以后的「检查更新」使用。
        // 只写 .llcl-meta.json，不改 jar 本身；失败不影响安装。
        if (type == ResourceType.Mod)
        {
            var projectId = file.ProjectId;
            var source = file.SourceName;
            var slug = file.Slug;

            Minecraft.ModScanner.RecordInstall(versionId, file.FileName, projectId, source, slug);
        }

        progress?.Report(("下载完成", 1.0));
        return target;
    }

    // ---------------- 内部 ----------------

    private static async Task<JsonNode?> GetJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            var text = await Net.Http.GetStringAsync(url, 3, ct).ConfigureAwait(false);
            return JsonNode.Parse(text);
        }
        catch (Exception ex)
        {
            Logger.Warn($"请求失败 {url}: {ex.Message}");
            return null;
        }
    }

    private static async Task<JsonNode?> GetJsonWithFallbackAsync(string primary, string fallback,
        CancellationToken ct)
    {
        var json = await GetJsonAsync(primary, ct).ConfigureAwait(false);
        if (json is not null) return json;
        Logger.Info($"主源不可用，回退镜像: {fallback}");
        return await GetJsonAsync(fallback, ct).ConfigureAwait(false);
    }
}


