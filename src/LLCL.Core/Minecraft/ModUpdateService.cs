using System.Text.Json;
using System.Text.RegularExpressions;
using LLCL.Core.Resources;

namespace LLCL.Core.Minecraft;

/// <summary>单个模组的更新检查结果。</summary>
public sealed class ModUpdateInfo
{
    public ModEntry Mod { get; init; } = new();

    /// <summary>平台上找到的最新兼容文件；为空表示没查到。</summary>
    public ResourceFile? LatestFile { get; init; }

    public bool HasUpdate { get; init; }

    /// <summary>给用户看的一句话说明（为什么判定有/无更新）。</summary>
    public string Reason { get; init; } = string.Empty;

    public string StatusText => HasUpdate
        ? $"{ShowVersion(Mod)} → {LatestFile?.VersionName ?? "新版本"}"
        : Reason;

    private static string ShowVersion(ModEntry mod) =>
        !string.IsNullOrWhiteSpace(mod.Version) ? mod.Version
        : StripExt(mod.FileName);

    private static string StripExt(string name)
    {
        var trimmed = name;
        if (trimmed.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^".disabled".Length];
        if (trimmed.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed;
    }
}

/// <summary>
/// 模组更新检查。
/// <para>
/// 只对「通过启动器安装、记录了来源」的模组生效——没有 projectId 就无法查平台，
/// 硬猜会给出错误的更新建议，比不检查更糟。
/// </para>
/// <para>
/// 判定规则刻意保守：
/// 1. 平台返回的最新文件与本地文件名不同，且版本号更高 → 有更新；
/// 2. 版本号无法比较（模组版本号五花八门）时，只要文件名不同就提示，
///    但把「版本号相同」的情况当作同版本不同构建，仍然允许更新。
/// 宁可多提示一次让用户自己判断，也不要漏掉真正的新版本。
/// </para>
/// </summary>
public static class ModUpdateService
{
    /// <summary>检查一个实例里所有可追溯来源的模组。</summary>
    public static async Task<List<ModUpdateInfo>> CheckAsync(string versionId,
        IReadOnlyList<ModEntry> mods, IProgress<(string step, double ratio)>? progress = null,
        CancellationToken ct = default)
    {
        var result = new List<ModUpdateInfo>();

        var context = TryGetGameContext(versionId)
            ?? throw new InvalidOperationException("无法确定该实例的游戏版本，无法检查更新。");

        var targets = mods.Where(m => !string.IsNullOrWhiteSpace(m.ProjectId)).ToList();

        if (targets.Count == 0)
            return result;

        var done = 0;

        foreach (var mod in targets)
        {
            ct.ThrowIfCancellationRequested();

            progress?.Report(($"检查 {mod.DisplayName}", (double)done / targets.Count));

            try
            {
                var files = string.Equals(mod.Source, "CurseForge", StringComparison.OrdinalIgnoreCase)
                    ? await ResourceService.GetCurseForgeFilesAsync(mod.ProjectId!, context.GameVersion,
                        context.Loader, ct).ConfigureAwait(false)
                    : await ResourceService.GetModrinthFilesAsync(mod.ProjectId!, context.GameVersion,
                        context.Loader, ct).ConfigureAwait(false);

                var latest = files.FirstOrDefault();

                if (latest is null)
                {
                    result.Add(new ModUpdateInfo
                    {
                        Mod = mod,
                        Reason = "平台上没有适配当前版本的构建"
                    });
                }
                else
                {
                    var hasUpdate = HasUpdate(mod, latest);
                    result.Add(new ModUpdateInfo
                    {
                        Mod = mod,
                        LatestFile = latest,
                        HasUpdate = hasUpdate,
                        Reason = hasUpdate ? string.Empty : "已是最新"
                    });
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warn($"检查模组更新失败 {mod.FileName}: {ex.Message}");
                result.Add(new ModUpdateInfo { Mod = mod, Reason = "检查失败：" + ex.Message });
            }

            done++;
        }

        progress?.Report(("检查完成", 1.0));
        return result;
    }

    /// <summary>判断本地文件是否需要更新。</summary>
    internal static bool HasUpdate(ModEntry mod, ResourceFile latest)
    {
        // 文件名完全一致 → 就是同一个构建
        if (string.Equals(Normalize(mod.FileName), Normalize(latest.FileName),
                StringComparison.OrdinalIgnoreCase))
            return false;

        var comparison = VersionText.Compare(latest.VersionName, mod.Version);

        // 平台上的版本比本地还旧 → 不要「更新」成降级。
        // 这通常发生在用户手动装了更新版、而平台适配当前游戏版本的列表较旧。
        if (comparison is not null && comparison < 0)
            return false;

        // 其余情况（平台更新，或版本号相同但构建不同）都提示更新。
        // 同版本换构建更新一次后文件名会一致，下次检查就不会再提示，不会反复刷。
        return true;
    }

    private static string Normalize(string name) =>
        name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            ? name[..^".disabled".Length]
            : name;

    /// <summary>
    /// 取该实例的游戏版本与加载器。
    /// 游戏版本要靠 inheritsFrom 链走到根（Forge 实例的 id 不是游戏版本号）。
    /// </summary>
    internal static (string GameVersion, string Loader)? TryGetGameContext(string versionId)
    {
        try
        {
            var gameVersion = ResolveGameVersion(versionId);

            var loader = VersionManager.ScanAll()
                .FirstOrDefault(v => string.Equals(v.Id, versionId, StringComparison.OrdinalIgnoreCase))
                ?.Loader ?? "vanilla";

            if (loader == "vanilla") loader = string.Empty;

            return string.IsNullOrWhiteSpace(gameVersion)
                ? null
                : (gameVersion, loader);
        }
        catch (Exception ex)
        {
            Logger.Warn($"解析实例游戏版本失败 {versionId}: {ex.Message}");
            return null;
        }
    }

    private static string? ResolveGameVersion(string versionId)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = versionId;
        var root = versionId;

        while (!string.IsNullOrWhiteSpace(current) && seen.Add(current))
        {
            var jsonPath = Path.Combine(Paths.VersionsDir, current, current + ".json");
            if (!File.Exists(jsonPath)) break;

            root = current;

            using var document = JsonDocument.Parse(File.ReadAllText(jsonPath));
            current = document.RootElement.TryGetProperty("inheritsFrom", out var parent)
                ? parent.GetString() ?? string.Empty
                : string.Empty;
        }

        // 根 id 形如 1.20.1；Forge 实例形如 1.20.1-forge-47.2.0，取前两段数字兜底
        var match = Regex.Match(root, @"^\d+\.\d+(\.\d+)?");
        return match.Success ? match.Value : root;
    }
}

/// <summary>
/// 模组版本号的比较。
/// <para>
/// 模组的版本号格式极不统一（1.2.3 / v1.2 / 1.20.1-3.4.3.3 / 2.0.0-beta / build.42），
/// 所以这里只做「尽力而为」：拆成数字段逐段比较，数字相同再用字符串兜底。
/// 无法判断时返回 null，由调用方决定保守处理。
/// </para>
/// </summary>
public static class VersionText
{
    public static int? Compare(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return null;

        var a = Tokenize(left);
        var b = Tokenize(right);

        if (a.Count == 0 || b.Count == 0) return null;

        var length = Math.Max(a.Count, b.Count);

        for (var i = 0; i < length; i++)
        {
            // 缺段按 0 处理并继续比，不能直接判定「相等」——
            // 否则 2.0 与 2.0.1 会在第二段就返回 0，被当成同一版本。
            var x = (object?)(i < a.Count ? a[i] : null) ?? 0;
            var y = (object?)(i < b.Count ? b[i] : null) ?? 0;

            int cmp;
            if (x is int xi && y is int yi) cmp = xi.CompareTo(yi);
            else if (x is int) cmp = 1;        // 数字段大于字母段（1.0.0 > 1.0.0-beta）
            else if (y is int) cmp = -1;
            else cmp = string.CompareOrdinal((string)x, (string)y);

            if (cmp != 0) return cmp;
        }

        return 0;
    }

    private static List<object> Tokenize(string text)
    {
        var tokens = new List<object>();

        var trimmed = text.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V')) trimmed = trimmed[1..];

        foreach (Match match in Regex.Matches(trimmed, @"\d+|[A-Za-z]+"))
        {
            var value = match.Value;
            tokens.Add(int.TryParse(value, out var number) ? number : value.ToLowerInvariant());
        }

        // 末尾的 0 段没有意义（1.2.0 == 1.2）
        while (tokens.Count > 0 && tokens[^1] is int last && last == 0) tokens.RemoveAt(tokens.Count - 1);

        return tokens;
    }
}
