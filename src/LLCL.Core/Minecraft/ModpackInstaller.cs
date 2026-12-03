using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using LLCL.Core.Net;

namespace LLCL.Core.Minecraft;

/// <summary>整合包格式。</summary>
public enum ModpackFormat
{
    /// <summary>无法识别，按普通压缩包处理。</summary>
    Unknown,
    /// <summary>CurseForge：根目录 manifest.json，含 minecraft 与 modLoaders。</summary>
    CurseForge,
    /// <summary>Modrinth：根目录 modrinth.index.json。</summary>
    Modrinth,
    /// <summary>HMCL：modpack.json。</summary>
    Hmcl,
    /// <summary>MCBBS：mcbbs.packmeta。</summary>
    Mcbbs,
    /// <summary>MMC：mmc-pack.json。</summary>
    Mmc
}

/// <summary>整合包安装时解析出的元信息。</summary>
public sealed class ModpackInfo
{
    public ModpackFormat Format { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Version { get; init; }
    public string? Author { get; init; }
    public string? Summary { get; init; }

    /// <summary>需要的原版版本。</summary>
    public string MinecraftVersion { get; init; } = string.Empty;

    /// <summary>需要的加载器，为空表示纯原版。</summary>
    public LoaderInstaller.Kind? Loader { get; init; }
    public string? LoaderVersion { get; init; }

    /// <summary>压缩包内的基础目录（可能为空，也可能形如 <c>包名/</c>）。</summary>
    public string BaseFolder { get; init; } = string.Empty;

    /// <summary>待下载的文件清单。</summary>
    public List<ModpackFile> Files { get; init; } = [];
}

/// <summary>整合包中需要单独下载的文件。</summary>
public sealed class ModpackFile
{
    public string RelativePath { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string? Sha1 { get; init; }
    public long Size { get; init; }

    /// <summary>客户端是否必须安装。optional 的文件默认跳过。</summary>
    public bool Required { get; init; } = true;

    /// <summary>
    /// CurseForge 的项目 ID。manifest 里不提供直链，
    /// 需要凭 projectID + fileID 现查下载地址。
    /// </summary>
    public long? CurseForgeProjectId { get; init; }

    /// <summary>CurseForge 的文件 ID。</summary>
    public long? CurseForgeFileId { get; init; }
}

/// <summary>
/// 整合包安装。逻辑对齐 PCL-CE 的 ModModpack：
/// 识别格式 → 解压并铺开 overrides → 下载补全文件 → 安装对应游戏与加载器。
/// </summary>
public static class ModpackInstaller
{
    /// <summary>
    /// 只读取整合包元信息，不落盘。用于安装前预览与重名检查。
    /// </summary>
    public static ModpackInfo? Inspect(string archivePath)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        return Detect(archive);
    }

    /// <summary>
    /// 安装整合包到指定实例名。返回实际使用的实例名。
    /// </summary>
    public static async Task<string> InstallAsync(string archivePath, string instanceId, string versionsRoot,
        IProgress<(string step, double ratio)>? progress = null, CancellationToken ct = default)
    {
        using var archive = ZipFile.OpenRead(archivePath);

        var info = Detect(archive)
                   ?? throw new InvalidOperationException("无法识别的整合包格式，请确认这是 Minecraft 整合包。");

        var instanceDir = Path.Combine(versionsRoot, instanceId);

        // 记录安装前目录是否已存在。
        // 覆盖安装一个已有实例时，这个目录里有用户的存档、mods、配置，
        // 失败时若无条件 Directory.Delete 会把它们全部删光——不可逆的数据丢失。
        // 只有「本次新建」的目录才允许在失败时整体删除。
        var existedBefore = Directory.Exists(instanceDir);

        Directory.CreateDirectory(instanceDir);

        // ---------- 1. 铺开 overrides ----------
        progress?.Report(("正在解压整合包", 0.05));
        var extracted = 0;

        // 本次安装实际写入的 mods 文件（相对路径）。
        // 覆盖安装时用它和旧目录比对，删掉新包里已经不再包含的旧模组——
        // 否则旧的 jar 会继续留在 mods 里，和新版本一起被加载，
        // 表现为「更新了整合包却照样崩」。
        var writtenMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(entry.Name)) continue; // 目录项

            var relative = entry.FullName;

            // 去掉压缩包可能自带的一层根目录
            if (info.BaseFolder.Length > 0 && relative.StartsWith(info.BaseFolder, StringComparison.Ordinal))
                relative = relative[info.BaseFolder.Length..];

            // 只处理 overrides / client-overrides 下的内容
            var overridesPrefix = new[] { "overrides/", "client-overrides/" };
            var matched = overridesPrefix.FirstOrDefault(p =>
                relative.StartsWith(p, StringComparison.OrdinalIgnoreCase));

            if (matched is null) continue;

            relative = relative[matched.Length..];
            if (string.IsNullOrWhiteSpace(relative)) continue;

            var target = SafeCombine(instanceDir, relative);
            if (target is null) continue; // 越界路径直接丢弃

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            try
            {
                entry.ExtractToFile(target, true);
                extracted++;

                // 记录本次写入的 mods 文件，供覆盖安装后清理旧文件
                if (relative.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                    writtenMods.Add(relative);
            }
            catch (Exception ex)
            {
                Logger.Warn($"解压 {entry.FullName} 失败: {ex.Message}");
            }
        }

        Logger.Info($"[整合包] 已解压 {extracted} 个覆写文件到 {instanceDir}");

        // ---------- 2. 下载缺失文件 ----------
        if (info.Files.Count > 0)
        {
            // 清单里的文件也算本次写入，覆盖安装清理时不能把它们删掉
            foreach (var file in info.Files)
            {
                if (file.RelativePath.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                    writtenMods.Add(file.RelativePath);
            }

            Logger.Info($"[整合包] 开始下载 {info.Files.Count} 个文件（必需 {info.Files.Count(f => f.Required)} 个）");
            progress?.Report(($"正在下载 {info.Files.Count} 个文件", 0.35));
            await DownloadFilesAsync(info.Files, instanceDir, progress, ct).ConfigureAwait(false);
            Logger.Info("[整合包] 文件下载阶段结束");
        }

        // ---------- 3. 安装游戏与加载器 ----------
        // 这一段失败时实例目录里只剩 overrides（mods / config），
        // 没有版本 JSON，会在版本列表里显示成一个「损坏」的空壳。
        // 所以失败时把刚建好的实例目录删掉，让用户可以干净地重试。
        try
        {
            // 原版在本次安装前是否已存在。
            // 只有本次新下载的那个才在最后清理，用户原本就装好的原版不能动。
            var vanillaExisted = Directory.Exists(
                Path.Combine(versionsRoot, info.MinecraftVersion));

            progress?.Report(("正在安装游戏本体", 0.55));
            Logger.Info($"[整合包] 开始安装原版 {info.MinecraftVersion}");

            // 这里必须把进度透传下去。
            // 之前传的是 null：原版要下载几百 MB，期间既没有进度也没有日志，
            // 界面就停在解压之后一动不动，看起来完全像卡死。
            var vanillaProgress = progress is null
                ? null
                : new Progress<(string step, double ratio)>(p =>
                    progress.Report(p.ratio < 0
                        ? (p.step, -1)
                        : ($"原版：{p.step}", 0.55 + p.ratio * 0.2)));

            await VanillaInstaller.InstallAsync(info.MinecraftVersion, versionsRoot, vanillaProgress, ct)
                .ConfigureAwait(false);

            Logger.Info($"[整合包] 原版 {info.MinecraftVersion} 安装完成");

            // 启动目标：有加载器就是加载器版本，否则是原版
            var launchSourceId = info.MinecraftVersion;
            string? createdLoaderId = null;

            if (info.Loader is { } kind && !string.IsNullOrWhiteSpace(info.LoaderVersion))
            {
                progress?.Report(($"正在安装 {kind} {info.LoaderVersion}", 0.75));

                // 必须把进度透传下去。
                // 之前这里传的是 null，加载器安装期间没有任何回调，
                // 界面就一直停在 75% 不动，也不会切到滚动条，
                // 看起来就像卡死——和直接装加载器时的表现完全不同。
                // 这里把 0~1 的子进度映射到 0.75~0.92 这一段，
                // 负比例（无可量化进度）保持为负，让上层切成滚动条。
                var loaderProgress = progress is null
                    ? null
                    : new Progress<(string step, double ratio)>(p =>
                        progress.Report(p.ratio < 0
                            ? (p.step, -1)
                            : (p.step, 0.75 + p.ratio * 0.17)));

                launchSourceId = await LoaderInstaller.InstallAsync(kind, info.MinecraftVersion,
                    info.LoaderVersion, loaderProgress, ct).ConfigureAwait(false);

                createdLoaderId = launchSourceId;
            }

            // ---------- 4. 为实例生成自己的版本文件 ----------
            // 上一步把游戏与加载器装在了各自命名的目录里，实例目录下只有 overrides。
            // 版本管理器要求存在 <实例>/<实例>.json，否则会判定为「缺少版本 JSON」而标红。
            // 这里把启动目标的版本文件复制到实例目录并改成实例 ID，
            // 让实例成为可独立启动的完整版本。
            progress?.Report(("正在生成版本文件", 0.9));
            CreateInstanceVersion(instanceId, launchSourceId, versionsRoot);

            // ---------- 4.5 清掉中间产物 ----------
            // 安装过程会先后产生「原版」「加载器」「实例」三个版本目录。
            // 实例已经合并了父版本内容、复制了 jar，是自包含的，
            // 中间那两个留着只会让版本列表里多出跟整合包无关的条目。
            if (createdLoaderId is not null)
                DeleteIntermediateLoaderVersion(createdLoaderId, instanceId, versionsRoot);

            // 只清理本次安装新下载的原版；用户原本就有的保留
            if (!vanillaExisted)
                DeleteIntermediateVanillaVersion(info.MinecraftVersion, instanceId, versionsRoot);

            // ---------- 4.6 覆盖安装：清掉新包里已不存在的旧模组 ----------
            // 只动 mods/：存档、配置、资源包一概不碰（那些是用户的东西，
            // 整合包更新时不应该被删）。
            if (existedBefore)
                CleanupStaleMods(instanceDir, writtenMods);
        }
        catch (OperationCanceledException)
        {
            CleanupFailedInstance(instanceDir, existedBefore);
            throw;
        }
        catch (Exception ex)
        {
            CleanupFailedInstance(instanceDir, existedBefore);

            // 加载器安装失败最常见的原因是官方安装器自身下载依赖时断流，
            // 给出可操作的提示，而不是让用户对着堆栈发呆。
            throw new InvalidOperationException(
                "整合包的游戏或加载器未能安装完成，已清理未完成的实例。\n" +
                "这通常是因为从官方源下载依赖时网络中断，请重试；\n" +
                "若持续失败，可先单独安装好对应版本的加载器再安装整合包。\n\n" +
                $"原始错误：{ex.Message}", ex);
        }

        // ---------- 5. 记录整合包信息 ----------
        var settings = VersionSettings.Load(instanceId);
        settings.DisplayName = info.Name;
        settings.ModpackSource = info.Format.ToString();
        settings.ModpackVersion = info.Version;
        settings.Comment = info.Summary;
        settings.Save();

        progress?.Report(("安装完成", 1.0));
        return instanceId;
    }

    /// <summary>
    /// 安装中途失败时的清理。
    /// <para>
    /// <b>只在目录是本次新建时才整体删除。</b>
    /// 覆盖安装已有实例时，目录里有用户的存档、mods 与配置，
    /// 直接删会变成不可逆的数据丢失；这种情况只清掉本次写进去的临时痕迹。
    /// </para>
    /// </summary>
    private static void CleanupFailedInstance(string instanceDir, bool existedBefore)
    {
        try
        {
            if (!Directory.Exists(instanceDir)) return;

            if (existedBefore)
            {
                // 已有实例：不删目录，只提示用户可以重试
                Logger.Warn($"[整合包] 安装失败，保留已有实例目录（可能含存档）：{instanceDir}");
                return;
            }

            Directory.Delete(instanceDir, true);
            Logger.Info($"[整合包] 已清理未完成的实例目录：{instanceDir}");
        }
        catch (Exception ex)
        {
            Logger.Warn($"[整合包] 清理实例目录失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 用启动目标的版本文件生成实例自己的 <c>.json</c> 与 <c>.jar</c>。
    /// <para>
    /// 改 id 而不沿用源版本 ID 是为了让实例自包含：
    /// 启动时 classpath 的根版本 ID 取自 JSON 里的 id，
    /// 若保留源 ID，jar 仍会去源版本目录找，用户清理旧版本时实例就会失效。
    /// </para>
    /// </summary>
    private static void CreateInstanceVersion(string instanceId, string sourceId, string versionsRoot)
    {
        // 版本 json 的文件名未必等于目录名。
        // Forge / NeoForge 安装器写出的目录名与 json 名偶尔不一致
        // （例如目录 neoforge-21.1.80、json 21.1.80.json），
        // 直接拼 sourceId + ".json" 会判定为「找不到」，实例于是没有版本文件，
        // 在版本列表里显示成「缺少版本 JSON」的损坏项。
        var sourceDir = Path.Combine(versionsRoot, sourceId);
        var sourceJson = FindVersionJson(sourceDir, sourceId);

        if (sourceJson is null)
        {
            // 兜底：源目录里没有任何 json 时，至少把可用的加载器信息落成一个
            // 最小可启动的版本文件，而不是留下一个没有 json 的空壳。
            Logger.Warn($"[整合包] 源版本 {sourceId} 缺少版本 JSON，改用最小骨架生成实例文件");
            WriteFallbackInstanceJson(instanceId, versionsRoot, sourceId);
            return;
        }

        try
        {
            var instanceDir = Path.Combine(versionsRoot, instanceId);
            Directory.CreateDirectory(instanceDir);

            // 复制 JSON 并把 id 改成实例 ID。
            // 关键一步：把父版本（原版）的内容合并进来并去掉 inheritsFrom，
            // 让实例完全自包含。否则实例启动时要依赖原版目录，
            // 那个目录既不能删（删了实例就坏），又会一直占着版本列表，
            // 用户看到的就像「装完整合包还多出一个原版」。
            var json = JsonNode.Parse(File.ReadAllText(sourceJson));
            if (json is JsonObject obj)
            {
                obj["id"] = instanceId;

                var parentId = obj["inheritsFrom"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(parentId))
                {
                    obj = MergeParentVersion(obj, parentId, versionsRoot);
                    obj["id"] = instanceId;
                    obj.Remove("inheritsFrom");
                }

                File.WriteAllText(
                    Path.Combine(instanceDir, instanceId + ".json"),
                    obj.ToJsonString(new System.Text.Json.JsonSerializerOptions
                    {
                        WriteIndented = true,
                        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                    }));
            }

            // 复制本体 jar。加载器版本已把原版 jar 复制到自己目录，
            // 所以源目录里一定有可用的 jar。
            var sourceJar = Path.Combine(versionsRoot, sourceId, sourceId + ".jar");
            if (!File.Exists(sourceJar))
            {
                var alt = Path.Combine(versionsRoot, sourceId, "client.jar");
                if (File.Exists(alt)) sourceJar = alt;
            }

            if (File.Exists(sourceJar))
            {
                var targetJar = Path.Combine(instanceDir, instanceId + ".jar");
                File.Copy(sourceJar, targetJar, true);
                Logger.Info($"[整合包] 已生成实例版本文件，jar 来自 {sourceJar}");
            }
            else
            {
                Logger.Warn($"[整合包] 源版本 {sourceId} 没有 jar，实例可能无法启动");
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"[整合包] 生成实例版本文件失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 在版本目录里找版本 JSON。
    /// <para>
    /// 优先 <c>&lt;目录名&gt;.json</c>，找不到就取目录内任意一个「看起来像版本文件」
    /// 的 json（含 id / mainClass / libraries 任一字段）。
    /// 安装器写出的文件名与目录名不一致时，这一步能把实例救回来。
    /// </para>
    /// </summary>
    private static string? FindVersionJson(string versionDir, string versionId)
    {
        if (!Directory.Exists(versionDir)) return null;

        var exact = Path.Combine(versionDir, versionId + ".json");
        if (File.Exists(exact) && new FileInfo(exact).Length > 2) return exact;

        foreach (var candidate in Directory.EnumerateFiles(versionDir, "*.json"))
        {
            try
            {
                if (new FileInfo(candidate).Length <= 2) continue;

                using var stream = File.OpenRead(candidate);
                using var doc = System.Text.Json.JsonDocument.Parse(stream);
                var root = doc.RootElement;

                if (root.TryGetProperty("id", out _) ||
                    root.TryGetProperty("mainClass", out _) ||
                    root.TryGetProperty("libraries", out _))
                {
                    Logger.Info($"[整合包] 版本 {versionId} 的 JSON 实际文件名是 {Path.GetFileName(candidate)}");
                    return candidate;
                }
            }
            catch
            {
                // 坏文件跳过
            }
        }

        return null;
    }

    /// <summary>
    /// 源版本完全没有版本 JSON 时的兜底：写一个最小可启动的骨架。
    /// <para>
    /// 这种情形通常出现在安装器半路失败、或用户手动动过 versions 目录。
    /// 与其留一个没有 json 的目录被标成「损坏」，不如写个骨架——
    /// 至少实例能被识别、能进设置页，用户还有机会修。
    /// </para>
    /// </summary>
    private static void WriteFallbackInstanceJson(string instanceId, string versionsRoot,
        string sourceId)
    {
        try
        {
            var instanceDir = Path.Combine(versionsRoot, instanceId);
            Directory.CreateDirectory(instanceDir);

            // 从加载器 id 里推游戏版本：26.3-Fabric-0.20.1 → 26.3
            var gameVersion = sourceId;
            foreach (var marker in new[] { "-Fabric-", "-Forge-", "-NeoForge-", "-Quilt-" })
            {
                var index = sourceId.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (index > 0) { gameVersion = sourceId[..index]; break; }
            }

            var skeleton = new JsonObject
            {
                ["id"] = instanceId,
                ["type"] = "release",
                ["mainClass"] = "net.minecraft.client.main.Main",
                ["inheritsFrom"] = gameVersion,
                ["llclParent"] = gameVersion,
                ["libraries"] = new JsonArray(),
                ["arguments"] = new JsonObject
                {
                    ["game"] = new JsonArray(),
                    ["jvm"] = new JsonArray()
                }
            };

            var path = Path.Combine(instanceDir, instanceId + ".json");
            if (File.Exists(path)) return;

            File.WriteAllText(path, skeleton.ToJsonString(new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));

            Logger.Info($"[整合包] 已为 {instanceId} 写入最小版本文件（依赖 {gameVersion}）");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, $"[整合包] 写入最小版本文件失败 {instanceId}");
        }
    }

    /// <summary>
    /// 把父版本的内容合并进子版本 JSON，返回新的对象。
    /// 合并规则：父版本提供默认值，子版本已有的字段优先；
    /// libraries 与 arguments 做追加（父在前），这样加载器注入的库与参数都会保留。
    /// </summary>
    private static JsonObject MergeParentVersion(JsonObject child, string parentId, string versionsRoot)
    {
        var parentPath = Path.Combine(versionsRoot, parentId, parentId + ".json");

        if (!File.Exists(parentPath))
        {
            Logger.Warn($"[整合包] 找不到父版本 {parentId} 的 JSON，实例仍将依赖它");
            return child;
        }

        var parent = JsonNode.Parse(File.ReadAllText(parentPath)) as JsonObject;
        if (parent is null) return child;

        var merged = (JsonObject)parent.DeepClone();

        foreach (var kv in child)
        {
            var key = kv.Key;

            switch (key)
            {
                // 追加型字段：父在前，子在后
                case "libraries":
                    if (merged[key] is JsonArray parentLibs && kv.Value is JsonArray childLibs)
                    {
                        foreach (var item in childLibs.ToList())
                        {
                            childLibs.Remove(item);
                            parentLibs.Add(item);
                        }

                        continue;
                    }

                    break;

                case "arguments":
                    if (merged[key] is JsonObject parentArgs && kv.Value is JsonObject childArgs)
                    {
                        foreach (var group in childArgs)
                        {
                            if (parentArgs[group.Key] is JsonArray parentArr && group.Value is JsonArray childArr)
                            {
                                foreach (var item in childArr.ToList())
                                {
                                    childArr.Remove(item);
                                    parentArr.Add(item);
                                }
                            }
                            else
                            {
                                parentArgs[group.Key] = group.Value?.DeepClone();
                            }
                        }

                        continue;
                    }

                    break;
            }

            merged[key] = kv.Value?.DeepClone();
        }

        // 父版本里可能还有自己的 inheritsFrom（链式继承），继续向上合并
        var grandParent = merged["inheritsFrom"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(grandParent) &&
            !string.Equals(grandParent, parentId, StringComparison.OrdinalIgnoreCase))
        {
            merged = MergeParentVersion(merged, grandParent, versionsRoot);
        }

        merged.Remove("inheritsFrom");
        return merged;
    }

    /// <summary>
    /// 覆盖安装后删除 <c>mods/</c> 里新包已不再包含的旧文件。
    /// <para>
    /// 只处理 mods 目录：存档（saves）、配置（config）、资源包都是用户的数据，
    /// 整合包更新时不该被删。旧模组 jar 留着才是真正的问题——
    /// 它会被继续加载，和新版本混在一起，表现为「更新了却照样崩」。
    /// </para>
    /// </summary>
    private static void CleanupStaleMods(string instanceDir, HashSet<string> written)
    {
        try
        {
            var modsDir = Path.Combine(instanceDir, "mods");
            if (!Directory.Exists(modsDir)) return;

            var removed = 0;

            foreach (var path in Directory.GetFiles(modsDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(instanceDir, path).Replace('\\', '/');

                // 本次写入的（含清单里的文件）保留
                if (written.Contains(relative)) continue;

                // .disabled 之类的也一并清理
                try
                {
                    File.Delete(path);
                    removed++;
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[整合包] 删除旧模组失败 {relative}: {ex.Message}");
                }
            }

            if (removed > 0)
                Logger.Info($"[整合包] 覆盖安装：已清理 {removed} 个新包中不存在的旧模组");
        }
        catch (Exception ex)
        {
            Logger.Warn($"[整合包] 清理旧模组失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 清理一次整合包安装留下的痕迹：临时压缩包、未完成的实例目录。
    /// <para>
    /// 在安装流程的 finally 里调用。成功时它什么都不做
    /// （实例目录里有版本 JSON 就说明装完了，不能删）。
    /// <b>取消或失败时也只删目录内有本次写入标记的情况</b>——
    /// 覆盖安装已有实例时目录里有用户的存档，不能整删。
    /// </para>
    /// </summary>
    public static void CleanupArtifacts(string instanceId, string? archivePath, string versionsRoot,
        bool instanceExistedBefore = false)
    {
        // 1. 临时压缩包
        try
        {
            if (!string.IsNullOrWhiteSpace(archivePath) && File.Exists(archivePath))
            {
                File.Delete(archivePath);
                Logger.Info($"[整合包] 已删除临时压缩包 {archivePath}");
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"[整合包] 删除临时压缩包失败: {ex.Message}");
        }

        // 2. 未完成的实例目录（仅限本次新建的）
        try
        {
            var instanceDir = Path.Combine(versionsRoot, instanceId);
            if (!Directory.Exists(instanceDir)) return;

            if (instanceExistedBefore)
            {
                Logger.Warn($"[整合包] 保留已有实例目录（可能含存档）：{instanceDir}");
                return;
            }

            var hasJson = Directory.GetFiles(instanceDir, "*.json")
                .Any(f => string.Equals(Path.GetFileNameWithoutExtension(f), instanceId,
                              StringComparison.OrdinalIgnoreCase));

            if (hasJson) return;

            Directory.Delete(instanceDir, true);
            Logger.Info($"[整合包] 已清理未完成的实例目录 {instanceDir}");
        }
        catch (Exception ex)
        {
            Logger.Warn($"[整合包] 清理未完成实例失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 删除整合包安装过程中生成的中间原版版本目录。
    /// <para>
    /// 实例 JSON 已经把原版内容合并进来并去掉了 inheritsFrom，不再依赖这个目录。
    /// 但删除前仍会检查：只要还有别的版本 inheritsFrom 指向它，就保留。
    /// 另外用户自己在用的同名原版也会被这个检查保护到——若没有其它版本依赖，
    /// 说明这个原版本来就是为本次安装下载的，删掉是安全的。
    /// </para>
    /// </summary>
    private static void DeleteIntermediateVanillaVersion(string mcVersion, string instanceId,
        string versionsRoot)
    {
        DeleteVersionIfUnreferenced(mcVersion, instanceId, versionsRoot, "原版");
    }

    /// <summary>删除某个版本目录，前提是没有其它版本依赖它。</summary>
    private static void DeleteVersionIfUnreferenced(string versionId, string instanceId,
        string versionsRoot, string label)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(versionId)) return;
            if (string.Equals(versionId, instanceId, StringComparison.OrdinalIgnoreCase)) return;

            var dir = Path.Combine(versionsRoot, versionId);
            if (!Directory.Exists(dir)) return;

            foreach (var other in Directory.GetDirectories(versionsRoot))
            {
                var otherId = Path.GetFileName(other);
                if (string.Equals(otherId, versionId, StringComparison.OrdinalIgnoreCase)) continue;

                var jsonPath = Path.Combine(other, otherId + ".json");
                if (!File.Exists(jsonPath)) continue;

                try
                {
                    var json = JsonNode.Parse(File.ReadAllText(jsonPath));
                    var parent = json?["inheritsFrom"]?.GetValue<string>();

                    if (string.Equals(parent, versionId, StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Info($"[整合包] 保留中间{label}版本 {versionId}：{otherId} 依赖它");
                        return;
                    }
                }
                catch
                {
                    // 解析失败忽略
                }
            }

            Directory.Delete(dir, true);
            Logger.Info($"[整合包] 已清理中间{label}版本 {versionId}");
        }
        catch (Exception ex)
        {
            Logger.Warn($"[整合包] 清理中间{label}版本 {versionId} 失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 删除整合包安装过程中生成的中间加载器版本目录。
    /// <para>
    /// 只删中间那一个：实例目录已经复制了它的 json 与 jar，自身可独立启动。
    /// 原版目录不动——实例 json 的 inheritsFrom 仍指向它。
    /// 有任何其他版本以它为父版本时也跳过，避免把别人依赖的目录删掉。
    /// </para>
    /// </summary>
    private static void DeleteIntermediateLoaderVersion(string loaderId, string instanceId,
        string versionsRoot)
    {
        try
        {
            var dir = Path.Combine(versionsRoot, loaderId);

            // 实例就是它、或目录不存在，都不用处理
            if (string.Equals(loaderId, instanceId, StringComparison.OrdinalIgnoreCase)) return;
            if (!Directory.Exists(dir)) return;

            // 检查是否还有别的版本依赖它
            foreach (var other in Directory.GetDirectories(versionsRoot))
            {
                var otherId = Path.GetFileName(other);
                if (string.Equals(otherId, loaderId, StringComparison.OrdinalIgnoreCase)) continue;

                var jsonPath = Path.Combine(other, otherId + ".json");
                if (!File.Exists(jsonPath)) continue;

                try
                {
                    var json = JsonNode.Parse(File.ReadAllText(jsonPath));
                    var parent = json?["inheritsFrom"]?.GetValue<string>();

                    if (string.Equals(parent, loaderId, StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Info($"[整合包] 保留中间版本 {loaderId}：{otherId} 依赖它");
                        return;
                    }
                }
                catch
                {
                    // 解析失败的条目忽略
                }
            }

            Directory.Delete(dir, true);
            Logger.Info($"[整合包] 已清理中间加载器版本 {loaderId}");
        }
        catch (Exception ex)
        {
            Logger.Warn($"[整合包] 清理中间版本 {loaderId} 失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 用 projectID + fileID 查 CurseForge 文件的直链。
    /// 官方 API 需要密钥，这里走 PCL 使用的镜像站，无需鉴权。
    /// 查不到返回 null，调用方跳过该文件而不是让整包失败。
    /// </summary>
    private static async Task<string?> ResolveCurseForgeUrlAsync(long projectId, long fileId,
        CancellationToken ct)
    {
        // 先查镜像站的文件详情，里面带 downloadUrl
        var endpoints = new[]
        {
            $"https://mod.mcimirror.top/curseforge/v1/mods/{projectId}/files/{fileId}",
            $"https://api.curseforge.com/v1/mods/{projectId}/files/{fileId}"
        };

        foreach (var endpoint in endpoints)
        {
            try
            {
                var body = await Net.Http.GetStringAsync(endpoint, 1, ct).ConfigureAwait(false);
                var json = System.Text.Json.Nodes.JsonNode.Parse(body);

                var url = json?["data"]?["downloadUrl"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(url)) return url;

                // downloadUrl 为空时用 fileName 拼 CDN 地址
                var fileName = json?["data"]?["fileName"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    return
                        $"https://edge.forgecdn.net/files/{fileId / 1000}/{fileId % 1000}/{Uri.EscapeDataString(fileName)}";
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"解析 CurseForge 文件地址失败 {endpoint}: {ex.Message}");
            }
        }

        return null;
    }

    private static async Task DownloadFilesAsync(List<ModpackFile> files, string instanceDir,
        IProgress<(string step, double ratio)>? progress, CancellationToken ct)
    {
        var downloader = new FileDownloader();
        var items = new List<DownloadItem>();
        var total = files.Count;
        var done = 0;

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();

            // optional 文件默认仍然安装。
            //
            // 之前一律跳过（required=false 就 continue），结果很糟：
            // Modrinth 里很多「被必需模组依赖」的前置本身标的是 optional，
            // 跳过之后必需模组缺前置，游戏直接崩在启动阶段。
            // 真正不该装的只有 env.client = unsupported，那个在解析阶段已经排除了。
            //
            // 想要「只装必需」的用户可以在设置里关掉这个开关。
            if (!file.Required && !LauncherConfig.Current.ModpackInstallOptional)
            {
                Logger.Info($"[整合包] 按设置跳过可选文件 {file.RelativePath}");
                continue;
            }

            var target = SafeCombine(instanceDir, file.RelativePath);
            if (target is null)
            {
                Logger.Warn($"[整合包] 跳过越界路径: {file.RelativePath}");
                continue;
            }

            // 已存在且大小一致则跳过
            if (File.Exists(target) && file.Size > 0 && new FileInfo(target).Length == file.Size)
            {
                done++;
                continue;
            }

            // CurseForge 的 manifest 只有 projectID / fileID，没有直链。
            // 之前这里直接把空 URL 塞进下载项，结果每个模组都下载失败，
            // 还留下一个看起来装好了、实际上 mods 目录是空的实例。
            var url = file.Url;
            if (string.IsNullOrWhiteSpace(url) && file.CurseForgeProjectId is > 0 && file.CurseForgeFileId is > 0)
            {
                url = await ResolveCurseForgeUrlAsync(file.CurseForgeProjectId!.Value,
                    file.CurseForgeFileId!.Value, ct).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(url))
                {
                    Logger.Warn($"[整合包] 无法解析下载地址: {file.CurseForgeProjectId}/{file.CurseForgeFileId}");
                    continue;
                }

                progress?.Report(($"解析文件地址 {done + 1}/{total}", 0.35));
            }

            if (string.IsNullOrWhiteSpace(url))
            {
                Logger.Warn($"[整合包] 跳过无下载地址的文件: {file.RelativePath}");
                continue;
            }

            items.Add(new DownloadItem { Url = url, TargetPath = target, Sha1 = file.Sha1, Size = file.Size });
        }

        if (items.Count == 0)
        {
            Logger.Info("[整合包] 没有需要下载的文件，跳过下载阶段");
            return;
        }

        Logger.Info($"[整合包] 需要下载 {items.Count} 个文件（跳过 {total - items.Count} 个）");

        // 把内部下载器的进度转发出去。
        // 之前这里是「发一句『正在下载 90 个文件』然后闷头干」，
        // 下载几百 MB 期间界面没有任何变化，看起来就像卡死。
        // 现在按文件数 + 字节数双轨上报，任务卡会持续刷新。
        var lastReport = 0L;

        downloader.Progress += (_, e) =>
        {
            // 限流：最多每 400ms 上报一次，避免刷屏
            var now = Environment.TickCount64;
            if (now - lastReport < 400) return;
            lastReport = now;

            var step = e.TotalFiles > 0
                ? $"下载整合包文件 {e.CompletedFiles}/{e.TotalFiles}"
                : "下载整合包文件";

            if (!string.IsNullOrEmpty(e.CurrentFile))
                step += " · " + Path.GetFileName(e.CurrentFile);

            // 0.35~0.5 是这一段的进度区间
            progress?.Report((step, 0.35 + e.Ratio * 0.15));
        };

        await downloader.DownloadAllAsync(items, ct).ConfigureAwait(false);

        progress?.Report(($"已下载 {total} 个文件", 0.5));
    }

    /// <summary>
    /// 把相对路径拼到根目录下，并校验结果仍在根目录内，
    /// 防止压缩包里的 ../ 造成路径穿越。
    /// </summary>
    internal static string? SafeCombine(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var rootFull = Path.GetFullPath(root);

        return full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? full
            : null;
    }

    // ---------------------------------------------------------------- 格式识别

    private static ModpackInfo? Detect(ZipArchive archive)
    {
        // 先在根目录找，再在一级子目录找（很多整合包会多套一层文件夹）
        foreach (var (prefix, entry) in EnumerateRootCandidates(archive))
        {
            if (entry is null) continue;

            var name = entry.Name;

            if (name == "modrinth.index.json") return ParseModrinth(archive, prefix, entry);
            if (name == "manifest.json") return ParseCurseForge(archive, prefix, entry);
            if (name == "modpack.json") return ParseHmcl(archive, prefix, entry);
            if (name == "mcbbs.packmeta") return ParseMcbbs(archive, prefix, entry);
        }

        return null;
    }

    /// <summary>依次尝试根目录与各个一级子目录，返回前缀与入口文件。</summary>
    private static IEnumerable<(string Prefix, ZipArchiveEntry? Entry)> EnumerateRootCandidates(ZipArchive archive)
    {
        var names = new[] { "modrinth.index.json", "manifest.json", "modpack.json", "mcbbs.packmeta" };

        // 根目录
        foreach (var name in names)
            yield return ("", archive.GetEntry(name));

        // 一级子目录
        var folders = archive.Entries
            .Select(e => e.FullName.Split('/'))
            .Where(parts => parts.Length == 2 && parts[1].Length > 0)
            .Select(parts => parts[0])
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var folder in folders)
        {
            foreach (var name in names)
                yield return ($"{folder}/", archive.GetEntry($"{folder}/{name}"));
        }
    }

    private static JsonObject? ReadJson(ZipArchiveEntry entry)
    {
        try
        {
            using var stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return JsonNode.Parse(reader.ReadToEnd()) as JsonObject;
        }
        catch (Exception ex)
        {
            Logger.Warn($"读取 {entry.FullName} 失败: {ex.Message}");
            return null;
        }
    }

    private static ModpackInfo? ParseModrinth(ZipArchive archive, string prefix, ZipArchiveEntry entry)
    {
        var json = ReadJson(entry);
        if (json is null) return null;

        var deps = json["dependencies"] as JsonObject ?? [];

        var minecraft = deps["minecraft"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(minecraft)) return null;

        LoaderInstaller.Kind? kind = null;
        string? loaderVersion = null;

        if (deps["forge"]?.GetValue<string>() is { } forge)
        {
            kind = LoaderInstaller.Kind.Forge;
            loaderVersion = forge;
        }
        else if (deps["neoforge"]?.GetValue<string>() is { } neo)
        {
            kind = LoaderInstaller.Kind.NeoForge;
            loaderVersion = neo;
        }
        else if (deps["fabric-loader"]?.GetValue<string>() is { } fabric)
        {
            kind = LoaderInstaller.Kind.Fabric;
            loaderVersion = fabric;
        }
        else if (deps["quilt-loader"] is not null)
        {
            // Quilt 与 Fabric 的安装方式接近，但依赖名不同，暂不支持
            Logger.Warn("[整合包] 暂不支持 Quilt 加载器的整合包");
        }

        var files = new List<ModpackFile>();

        if (json["files"] is JsonArray fileArray)
        {
            foreach (var node in fileArray)
            {
                if (node is not JsonObject file) continue;

                var path = file["path"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(path)) continue;

                // env.client：optional 默认跳过，unsupported 一律跳过
                var clientEnv = file["env"]?["client"]?.GetValue<string>();
                if (clientEnv is "unsupported") continue;

                var required = clientEnv is not "optional";

                var url = (file["downloads"] as JsonArray)?
                    .Select(d => d?.GetValue<string>())
                    .FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));
                if (string.IsNullOrWhiteSpace(url)) continue;

                files.Add(new ModpackFile
                {
                    RelativePath = path,
                    Url = url,
                    Sha1 = file["hashes"]?["sha1"]?.GetValue<string>(),
                    Size = file["fileSize"]?.GetValue<long>() ?? 0,
                    Required = required
                });
            }
        }

        return new ModpackInfo
        {
            Format = ModpackFormat.Modrinth,
            Name = json["name"]?.GetValue<string>() ?? "整合包",
            Version = json["versionId"]?.GetValue<string>(),
            Summary = json["summary"]?.GetValue<string>(),
            MinecraftVersion = minecraft,
            Loader = kind,
            LoaderVersion = loaderVersion,
            BaseFolder = prefix,
            Files = files
        };
    }

    private static ModpackInfo? ParseCurseForge(ZipArchive archive, string prefix, ZipArchiveEntry entry)
    {
        var json = ReadJson(entry);
        if (json is null) return null;

        var minecraftObj = json["minecraft"] as JsonObject;
        var minecraft = minecraftObj?["version"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(minecraft)) return null;

        LoaderInstaller.Kind? kind = null;
        string? loaderVersion = null;

        if (minecraftObj?["modLoaders"] is JsonArray loaders)
        {
            // 形如 forge-47.2.0 / fabric-0.15.7；primary 为 true 的那条才是要装的
            var primary = loaders
                .OfType<JsonObject>()
                .FirstOrDefault(l => l["primary"]?.GetValue<bool>() == true)
                ?? loaders.OfType<JsonObject>().FirstOrDefault();

            var id = primary?["id"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(id))
            {
                var dash = id.IndexOf('-');
                var loaderName = dash > 0 ? id[..dash] : id;
                var version = dash > 0 ? id[(dash + 1)..] : null;

                kind = loaderName.ToLowerInvariant() switch
                {
                    "forge" => LoaderInstaller.Kind.Forge,
                    "fabric" => LoaderInstaller.Kind.Fabric,
                    "neoforge" => LoaderInstaller.Kind.NeoForge,
                    "quilt" => null,
                    _ => null
                };

                if (kind is not null) loaderVersion = version;
            }
        }

        // CurseForge 只给出项目与文件 ID，需要逐个查询下载地址。
        // 这里先记录下来，交给调用方按需补全。
        var files = new List<ModpackFile>();
        if (json["files"] is JsonArray fileArray)
        {
            foreach (var node in fileArray)
            {
                if (node is not JsonObject file) continue;

                var projectId = file["projectID"]?.GetValue<long>();
                var fileId = file["fileID"]?.GetValue<long>();
                if (projectId is null || fileId is null) continue;

                // 文件名与路径只能靠接口查，这里用 ID 占位
                files.Add(new ModpackFile
                {
                    RelativePath = $"mods/{projectId}-{fileId}.jar",
                    Url = string.Empty, // 需要按 ID 解析
                    Required = file["required"]?.GetValue<bool>() ?? true,
                    CurseForgeProjectId = projectId,
                    CurseForgeFileId = fileId
                });
            }
        }

        return new ModpackInfo
        {
            Format = ModpackFormat.CurseForge,
            Name = json["name"]?.GetValue<string>() ?? "整合包",
            Version = json["version"]?.GetValue<string>(),
            Author = json["author"]?.GetValue<string>(),
            Summary = json["manifest"]?["description"]?.GetValue<string>(),
            MinecraftVersion = minecraft,
            Loader = kind,
            LoaderVersion = loaderVersion,
            BaseFolder = prefix,
            Files = files
        };
    }

    private static ModpackInfo? ParseHmcl(ZipArchive archive, string prefix, ZipArchiveEntry entry)
    {
        var json = ReadJson(entry);
        if (json is null) return null;

        // HMCL 的 modpack.json 结构不固定，能取到多少算多少
        var minecraft = json["gameVersion"]?.GetValue<string>()
                        ?? json["minecraft"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(minecraft)) return null;

        return new ModpackInfo
        {
            Format = ModpackFormat.Hmcl,
            Name = json["name"]?.GetValue<string>() ?? "整合包",
            Version = json["version"]?.GetValue<string>(),
            Author = json["author"]?.GetValue<string>(),
            MinecraftVersion = minecraft,
            BaseFolder = prefix
        };
    }

    private static ModpackInfo? ParseMcbbs(ZipArchive archive, string prefix, ZipArchiveEntry entry)
    {
        // MCBBS 的 packmeta 是二进制 NBT，这里只做基本识别，
        // 具体版本信息需要额外解析，暂不支持自动安装。
        Logger.Warn("[整合包] MCBBS 格式暂不支持自动安装");
        return null;
    }
}



