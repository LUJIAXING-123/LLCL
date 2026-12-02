using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LLCL.Core.Resources;

namespace LLCL.Core.Minecraft;

/// <summary>一个已安装模组的描述。</summary>
public sealed class ModEntry
{
    /// <summary>jar 的完整路径（已禁用时指向 .jar.disabled）。</summary>
    public string FilePath { get; init; } = string.Empty;

    public string FileName { get; init; } = string.Empty;

    /// <summary>模组 ID（fabric.mod.json 的 id / mods.toml 的 modId）。</summary>
    public string ModId { get; init; } = string.Empty;

    /// <summary>模组自报的显示名（通常是英文）。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>中文名（来自 mcmod 数据，可能为空）。</summary>
    public string ChineseName { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    /// <summary>模组自带的图标在 jar 内的路径，已解压到缓存目录后是本地路径。</summary>
    public string? IconPath { get; init; }

    public bool IsEnabled { get; init; }

    /// <summary>来源平台的项目 ID（来自 .llcl-meta.json，可能为空）。</summary>
    public string? ProjectId { get; init; }

    public string? Source { get; init; }

    public long SizeBytes { get; init; }

    /// <summary>列表里显示的主标题：优先中文名，其次模组自报名字，最后用文件名。</summary>
    public string DisplayName =>
        !string.IsNullOrWhiteSpace(ChineseName) ? ChineseName
        : !string.IsNullOrWhiteSpace(Name) ? Name
        : StripJarSuffix(FileName);

    /// <summary>
    /// 去掉 .jar / .jar.disabled 后缀。
    /// 不能用两次 GetFileNameWithoutExtension：它会把文件名里的版本号
    /// 当成扩展名再切一次（weird-mod-1.0.jar → weird-mod-1）。
    /// </summary>
    private static string StripJarSuffix(string fileName)
    {
        var name = fileName;

        if (name.EndsWith(ModScanner.DisabledSuffix, StringComparison.OrdinalIgnoreCase))
            name = name[..^ModScanner.DisabledSuffix.Length];

        if (name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];

        return name;
    }

    /// <summary>副标题：英文名与模组 ID，用于区分同名模组。</summary>
    public string DisplaySubtitle
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(ChineseName) && !string.IsNullOrWhiteSpace(Name))
                parts.Add(Name);
            if (!string.IsNullOrWhiteSpace(Version)) parts.Add("v" + Version);
            if (!string.IsNullOrWhiteSpace(ModId)) parts.Add(ModId);
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// 扫描版本实例的 mods 目录，读取每个 jar 的元数据。
/// <para>
/// 只做「读」与「改名启禁用」，不修改 jar 内容。
/// 解析顺序按加载器惯例：fabric.mod.json → META-INF/neoforge.mods.toml
/// → META-INF/mods.toml → META-INF/mcmod.info。
/// 全部缺失时仍把文件列出来（用文件名兜底），而不是跳过——
/// 用户需要知道目录里有什么。
/// </para>
/// </summary>
public static class ModScanner
{
    public const string DisabledSuffix = ".disabled";
    private const string MetaFileName = ".llcl-meta.json";

    /// <summary>扫描指定版本的模组目录。</summary>
    public static List<ModEntry> Scan(string versionId, CancellationToken ct = default)
    {
        var result = new List<ModEntry>();

        // 配置损坏或版本目录异常时，GetGameDir 会抛。
        // 这个调用来自 UI 事件，抛出去就会崩掉 App——
        // 这里兜住并返回空列表，由界面显示「读取失败」。
        string gameDir;
        try
        {
            gameDir = VersionSettings.Load(versionId).GetGameDir(versionId);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, $"读取版本目录失败 {versionId}");
            return result;
        }

        var modsDir = Path.Combine(gameDir, "mods");
        if (!Directory.Exists(modsDir)) return result;

        var meta = LoadMeta(modsDir);

        // 图标缓存放在版本目录下，避免污染 mods
        var iconCacheDir = Path.Combine(Paths.DataRoot, "cache", "mod-icons", versionId);

        foreach (var file in Directory.EnumerateFiles(modsDir, "*.jar*"))
        {
            ct.ThrowIfCancellationRequested();

            var name = Path.GetFileName(file);
            if (!name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(".jar" + DisabledSuffix, StringComparison.OrdinalIgnoreCase))
                continue;

            var isEnabled = name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);

            try
            {
                var entry = ReadJar(file, isEnabled);
                if (entry is null) continue;

                meta.TryGetValue(name, out var info);

                result.Add(new ModEntry
                {
                    FilePath = file,
                    FileName = name,
                    ModId = entry.ModId,
                    Name = entry.Name,
                    ChineseName = ModNameTranslation.TryGetChineseName(entry.ModId) ?? string.Empty,
                    Version = entry.Version,
                    Description = entry.Description,
                    IconPath = ExtractIcon(file, entry.IconEntry, iconCacheDir, entry.ModId),
                    IsEnabled = isEnabled,
                    ProjectId = info?.ProjectId,
                    Source = info?.Source,
                    SizeBytes = new FileInfo(file).Length
                });
            }
            catch (Exception ex)
            {
                // 单个坏 jar 不能让整页打不开
                Logger.Warn($"读取模组信息失败 {name}: {ex.Message}");

                result.Add(new ModEntry
                {
                    FilePath = file,
                    FileName = name,
                    IsEnabled = isEnabled,
                    SizeBytes = new FileInfo(file).Length
                });
            }
        }

        return result
            .OrderByDescending(m => m.IsEnabled)
            .ThenBy(m => m.DisplayName, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>
    /// 批量启用 / 禁用。
    /// 返回成功与失败数量——个别文件被占用时不该让整批都失败。
    /// </summary>
    public static (int Succeeded, int Failed) SetEnabledMany(IEnumerable<ModEntry> mods, bool enabled)
    {
        var ok = 0;
        var failed = 0;

        foreach (var mod in mods)
        {
            if (SetEnabled(mod, enabled)) ok++;
            else failed++;
        }

        return (ok, failed);
    }

    /// <summary>
    /// 应用一次更新：下载新文件，成功后删除旧文件与旧元数据。
    /// 返回新的文件路径；失败抛出，由调用方提示。
    /// </summary>
    public static async Task<string> ApplyUpdateAsync(string versionId, ModEntry mod,
        Resources.ResourceFile latest, IProgress<(string step, double ratio)>? progress = null,
        CancellationToken ct = default)
    {
        // 先下载到 mods 目录（ResourceService 会顺带写入来源元数据）
        var newPath = await Resources.ResourceService
            .DownloadToVersionAsync(latest, versionId, Resources.ResourceType.Mod, progress, ct)
            .ConfigureAwait(false);

        // 新旧文件名不同才删旧的：同名时上面已经是覆盖写入
        if (!string.Equals(Path.GetFileName(newPath), mod.FileName, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (File.Exists(mod.FilePath)) File.Delete(mod.FilePath);

                var modsDir = Path.GetDirectoryName(mod.FilePath);
                if (modsDir is not null) RemoveMeta(modsDir, mod.FileName);
            }
            catch (Exception ex)
            {
                // 新文件已经装好，旧文件删不掉只是多留一个 jar，记日志即可，
                // 不要把整次更新判为失败。
                Logger.Warn($"更新后删除旧模组失败 {mod.FileName}: {ex.Message}");
            }
        }

        return newPath;
    }

    /// <summary>启用 / 禁用模组（改扩展名，不改内容）。</summary>
    public static bool SetEnabled(ModEntry mod, bool enabled)
    {
        var path = mod.FilePath;
        var isEnabled = path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);

        if (enabled == isEnabled) return true;

        var target = enabled
            ? path[..^DisabledSuffix.Length]
            : path + DisabledSuffix;

        try
        {
            if (File.Exists(target)) return false;

            File.Move(path, target);
            return true;
        }
        catch (FileNotFoundException ex)
        {
            Logger.Warn($"切换模组状态失败（文件不存在）{path}: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, $"切换模组状态失败 {path}");
            return false;
        }
    }

    /// <summary>删除模组文件，同时清掉它的元数据与图标缓存。</summary>
    public static bool Delete(ModEntry mod, string versionId)
    {
        try
        {
            if (File.Exists(mod.FilePath)) File.Delete(mod.FilePath);

            var modsDir = Path.GetDirectoryName(mod.FilePath);
            if (modsDir is not null) RemoveMeta(modsDir, mod.FileName);

            if (mod.IconPath is not null && File.Exists(mod.IconPath))
            {
                try { File.Delete(mod.IconPath); } catch { }
            }

            return true;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, $"删除模组失败 {mod.FilePath}");
            return false;
        }
    }

    /// <summary>
    /// 记录一次来源安装，写进 mods/.llcl-meta.json。
    /// 供以后做「检查更新」用——现在只写不读也可以，但要趁早开始记录，
    /// 否则已有的模组永远补不回来源信息。
    /// </summary>
    public static void RecordInstall(string versionId, string fileName, string? projectId,
        string? source, string? slug)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return;

        try
        {
            var gameDir = VersionSettings.Load(versionId).GetGameDir(versionId);
            var modsDir = Path.Combine(gameDir, "mods");
            Directory.CreateDirectory(modsDir);

            var meta = LoadMeta(modsDir);
            meta[fileName] = new ModMeta
            {
                ProjectId = projectId,
                Source = source,
                Slug = slug,
                InstalledAt = DateTime.UtcNow.ToString("O")
            };

            SaveMeta(modsDir, meta);
        }
        catch (Exception ex)
        {
            Logger.Warn($"写入模组元数据失败 {fileName}: {ex.Message}");
        }
    }

    #region 元数据解析

    internal sealed class ModMeta
    {
        public string? ProjectId { get; set; }
        public string? Source { get; set; }
        public string? Slug { get; set; }
        public string? InstalledAt { get; set; }
    }

    internal sealed class JarInfo
    {
        public string ModId { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public string? IconEntry { get; init; }
    }

    private static JarInfo? ReadJar(string path, bool _)
    {
        using var zip = ZipFile.OpenRead(path);

        // 1. Fabric / Quilt
        var fabric = zip.GetEntry("fabric.mod.json");
        if (fabric is not null)
        {
            using var stream = fabric.Open();
            var node = JsonNode.Parse(stream) as JsonObject;
            if (node is not null)
            {
                return new JarInfo
                {
                    ModId = node["id"]?.GetValue<string>() ?? string.Empty,
                    Name = node["name"]?.GetValue<string>() ?? string.Empty,
                    Version = node["version"]?.GetValue<string>() ?? string.Empty,
                    Description = node["description"]?.GetValue<string>() ?? string.Empty,
                    IconEntry = ReadFabricIcon(node)
                };
            }
        }

        // 2. NeoForge / Forge（新版）
        foreach (var tomlName in new[] { "META-INF/neoforge.mods.toml", "META-INF/mods.toml" })
        {
            var toml = zip.GetEntry(tomlName);
            if (toml is null) continue;

            using var reader = new StreamReader(toml.Open());
            var info = ParseModsToml(reader.ReadToEnd());
            if (info is not null) return info;
        }

        // 3. 旧版 Forge
        var mcmod = zip.GetEntry("META-INF/mcmod.info");
        if (mcmod is not null)
        {
            using var reader = new StreamReader(mcmod.Open());
            var info = ParseMcmodInfo(reader.ReadToEnd());
            if (info is not null) return info;
        }

        return null;
    }

    private static string? ReadFabricIcon(JsonObject node)
    {
        var icon = node["icon"];

        if (icon is JsonValue value && value.TryGetValue<string>(out var single))
            return single;

        if (icon is JsonObject map)
        {
            // 常见键：128 / 64 / 32；取最大的那个
            foreach (var key in new[] { "128", "64", "32" })
            {
                if (map[key] is JsonValue v && v.TryGetValue<string>(out var path))
                    return path;
            }
        }

        return null;
    }

    /// <summary>
    /// 轻量解析 mods.toml。
    /// 不引入 TOML 库：这里只需要 [[mods]] 块里的几个键，
    /// 用正则足够，且不会因为个别模组的畸形 TOML 抛异常。
    /// </summary>
    internal static JarInfo? ParseModsToml(string text)
    {
        // 只取第一个 [[mods]] 块
        var blockMatch = Regex.Match(text, @"\[\[mods\]\](.*?)(?=\[\[|$)",
            RegexOptions.Singleline);

        var scope = blockMatch.Success ? blockMatch.Groups[1].Value : text;

        var modId = ReadTomlValue(scope, "modId");
        var displayName = ReadTomlValue(scope, "displayName");
        var version = ReadTomlValue(scope, "version");
        var description = ReadTomlValue(scope, "description");
        var logo = ReadTomlValue(scope, "logoFile");

        if (string.IsNullOrWhiteSpace(modId) && string.IsNullOrWhiteSpace(displayName))
            return null;

        return new JarInfo
        {
            ModId = modId ?? string.Empty,
            Name = displayName ?? modId ?? string.Empty,
            Version = version ?? string.Empty,
            Description = description ?? string.Empty,
            IconEntry = string.IsNullOrWhiteSpace(logo) ? null : logo
        };
    }

    internal static string? ReadTomlValue(string scope, string key)
    {
        var match = Regex.Match(scope, $@"^\s*{key}\s*=\s*(.+)$",
            RegexOptions.Multiline | RegexOptions.IgnoreCase);

        if (!match.Success) return null;

        var raw = match.Groups[1].Value.Trim();

        // 去掉行尾注释（引号外的 #）
        if (raw.StartsWith('"') || raw.StartsWith('\''))
        {
            var quote = raw[0];
            var end = raw.IndexOf(quote, 1);
            raw = end > 0 ? raw[1..end] : raw.Trim(quote);
        }
        else
        {
            var hash = raw.IndexOf('#');
            if (hash >= 0) raw = raw[..hash];
            raw = raw.Trim();
        }

        // ${file.jarVersion} 这类占位符由安装器在运行时替换，jar 里存的就是原样文本，
        // 直接显示会变成「v${file.jarVersion}」。没有真实版本时不如留空。
        if (raw.StartsWith("${", StringComparison.Ordinal)) return string.Empty;

        return raw;
    }

    private static JarInfo? ParseMcmodInfo(string text)
    {
        try
        {
            var node = JsonNode.Parse(text);
            var first = (node as JsonArray)?.FirstOrDefault() as JsonObject;
            if (first is null) return null;

            return new JarInfo
            {
                ModId = first["modid"]?.GetValue<string>() ?? string.Empty,
                Name = first["name"]?.GetValue<string>() ?? string.Empty,
                Version = first["version"]?.GetValue<string>() ?? string.Empty,
                Description = first["description"]?.GetValue<string>() ?? string.Empty,
                IconEntry = first["logoFile"]?.GetValue<string>()
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把 jar 内的图标解压到缓存目录，返回本地路径（失败返回 null）。</summary>
    private static string? ExtractIcon(string jarPath, string? iconEntry, string cacheDir, string modId)
    {
        if (string.IsNullOrWhiteSpace(iconEntry)) return null;

        var raw = iconEntry.TrimStart('/');

        try
        {
            var key = string.IsNullOrWhiteSpace(modId)
                ? Path.GetFileNameWithoutExtension(jarPath)
                : modId;

            var ext = Path.GetExtension(raw);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".png";

            // 用 jar 的修改时间做缓存失效：换了模组文件图标会自动更新
            var stamp = new FileInfo(jarPath).LastWriteTimeUtc.Ticks;
            var safeKey = string.Concat(key.Where(c => !Path.GetInvalidFileNameChars().Contains(c)));
            var target = Path.Combine(cacheDir, $"{safeKey}-{stamp}{ext}");

            if (File.Exists(target)) return target;

            Directory.CreateDirectory(cacheDir);

            using var zip = ZipFile.OpenRead(jarPath);
            var entry = zip.GetEntry(raw) ?? zip.GetEntry(iconEntry);
            if (entry is null) return null;

            entry.ExtractToFile(target, overwrite: true);
            return target;
        }
        catch (Exception ex)
        {
            Logger.Warn($"提取模组图标失败 {Path.GetFileName(jarPath)}: {ex.Message}");
            return null;
        }
    }

    #endregion

    #region 元数据文件

    private static Dictionary<string, ModMeta> LoadMeta(string modsDir)
    {
        var path = Path.Combine(modsDir, MetaFileName);

        try
        {
            if (!File.Exists(path)) return [];

            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<Dictionary<string, ModMeta>>(json) ?? [];
        }
        catch (Exception ex)
        {
            Logger.Warn($"读取模组元数据失败: {ex.Message}");
            return [];
        }
    }

    private static void SaveMeta(string modsDir, Dictionary<string, ModMeta> meta)
    {
        var path = Path.Combine(modsDir, MetaFileName);

        try
        {
            var json = JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true });

            // 先写临时文件再替换，避免写到一半断电留下半截 JSON
            var temp = path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Logger.Warn($"保存模组元数据失败: {ex.Message}");
        }
    }

    private static void RemoveMeta(string modsDir, string fileName)
    {
        try
        {
            var meta = LoadMeta(modsDir);
            if (!meta.Remove(fileName)) return;
            SaveMeta(modsDir, meta);
        }
        catch (Exception ex)
        {
            Logger.Warn($"清理模组元数据失败: {ex.Message}");
        }
    }

    #endregion
}



