using System.Text.Json.Nodes;

namespace LLCL.Core.Update;

/// <summary>一次更新检查的结果。</summary>
public sealed class UpdateCheckResult
{
    public bool HasUpdate { get; init; }
    public string? LatestTag { get; init; }
    public string? ReleaseName { get; init; }
    public string? ReleaseNotes { get; init; }
    public string? PageUrl { get; init; }
    public string? DownloadUrl { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// 从 GitHub 检查并下载更新。
///
/// <para>
/// <b>取哪个 Release</b>：1.0.0 之前只有一个 Release 会打上 Latest 标记
/// （见 <c>AGENTS.md</c> 的版本规则），所以直接查 <c>releases/latest</c> 即可，
/// 不必遍历全部标签再比大小。正式版发布之后这个规则停用，届时改用
/// <c>releases</c> 列表按语义化版本比较。
/// </para>
/// </summary>
public static class UpdateService
{
    private const string Owner = "LUJIAXING-123";
    private const string Repo = "LLCL";

    private static string ApiBase => $"https://api.github.com/repos/{Owner}/{Repo}";

    /// <summary>查询最新版本。网络失败不抛异常，通过 <see cref="UpdateCheckResult.Error"/> 返回。</summary>
    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            var json = await FetchLatestReleaseAsync(ct).ConfigureAwait(false);

            if (json is null)
                return new UpdateCheckResult { Error = "无法获取版本信息，请检查网络" };

            var tag = json["tag_name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(tag))
                return new UpdateCheckResult { Error = "返回数据缺少版本号" };

            var newer = IsNewer(tag, LauncherInfo.Version);

            // 优先拿安装包，没有则退回第一个资源
            string? download = null;
            if (json["assets"] is JsonArray assets)
            {
                var preferred = assets.OfType<JsonObject>()
                    .FirstOrDefault(a => a["name"]?.GetValue<string>()?.EndsWith(".msi",
                        StringComparison.OrdinalIgnoreCase) == true)
                    ?? assets.OfType<JsonObject>().FirstOrDefault();

                download = preferred?["browser_download_url"]?.GetValue<string>();
            }

            return new UpdateCheckResult
            {
                HasUpdate = newer,
                LatestTag = tag,
                ReleaseName = json["name"]?.GetValue<string>() ?? tag,
                ReleaseNotes = json["body"]?.GetValue<string>(),
                PageUrl = json["html_url"]?.GetValue<string>(),
                DownloadUrl = download
            };
        }
        catch (Exception ex)
        {
            Logger.Warn($"检查更新失败: {ex.Message}");
            return new UpdateCheckResult { Error = "检查更新失败：" + Link.FriendlyError.ToText(ex) };
        }
    }

    /// <summary>
    /// 取最新的 Release 数据。
    /// <para>
    /// 先用 <c>releases/latest</c>：它直接返回唯一不带 prerelease 的版本，
    /// 正好对应「1.0.0 之前只有一个 Latest」的规则。
    /// </para>
    /// <para>
    /// 但这个端点在「所有发布都是 prerelease」时返回 404（仓库刚起步时常有），
    /// 所以失败后回退到列表接口，按语义化版本挑最大的：
    /// 优先不带 prerelease 的，都带则取版本号最大的。
    /// </para>
    /// </summary>
    private static async Task<JsonObject?> FetchLatestReleaseAsync(CancellationToken ct)
    {
        try
        {
            var body = await Net.Http.GetStringAsync($"{ApiBase}/releases/latest", 1, ct)
                .ConfigureAwait(false);
            return System.Text.Json.Nodes.JsonNode.Parse(body) as JsonObject;
        }
        catch (Exception ex)
        {
            Logger.Debug($"releases/latest 不可用（{ex.Message}），回退到列表查询");
        }

        var listBody = await Net.Http.GetStringAsync($"{ApiBase}/releases?per_page=30", 2, ct)
            .ConfigureAwait(false);

        if (System.Text.Json.Nodes.JsonNode.Parse(listBody) is not JsonArray releases)
            return null;

        var candidates = releases.OfType<JsonObject>()
            .Where(r => r["draft"]?.GetValue<bool>() != true)
            .Where(r => !string.IsNullOrWhiteSpace(r["tag_name"]?.GetValue<string>()))
            .ToList();

        if (candidates.Count == 0) return null;

        var stable = candidates.Where(r => r["prerelease"]?.GetValue<bool>() != true).ToList();
        var pool = stable.Count > 0 ? stable : candidates;

        JsonObject? best = null;
        foreach (var item in pool)
        {
            var tag = item["tag_name"]!.GetValue<string>();
            if (best is null) { best = item; continue; }
            if (IsNewer(tag, best["tag_name"]!.GetValue<string>()!)) best = item;
        }

        return best;
    }

    /// <summary>
    /// 判断 <paramref name="remote"/> 是否比 <paramref name="current"/> 新。
    /// 只比较版本主体与阶段序；阶段内序号仅在阶段相同时参与比较。
    /// </summary>
    public static bool IsNewer(string remote, string current)
    {
        var (rMajor, rMinor, rPatch, rStage, rNum) = Parse(remote);
        var (cMajor, cMinor, cPatch, cStage, cNum) = Parse(current);

        if (rMajor != cMajor) return rMajor > cMajor;
        if (rMinor != cMinor) return rMinor > cMinor;
        if (rPatch != cPatch) return rPatch > cPatch;

        if (rStage != cStage) return rStage > cStage;
        return rNum > cNum;
    }

    /// <summary>阶段排序：dev &lt; beta &lt; preview &lt; rc &lt; 正式。</summary>
    private static int StageRank(string stage) => stage.ToLowerInvariant() switch
    {
        "dev" => 0,
        "beta" => 1,
        "preview" => 2,
        "rc" => 3,
        _ => 4
    };

    private static (int Major, int Minor, int Patch, int Stage, int Number) Parse(string version)
    {
        var text = version.TrimStart('v', 'V');

        var dash = text.IndexOf('-');
        var core = dash < 0 ? text : text[..dash];
        var suffix = dash < 0 ? string.Empty : text[(dash + 1)..];

        var parts = core.Split('.');
        var major = GetInt(parts, 0);
        var minor = GetInt(parts, 1);
        var patch = GetInt(parts, 2);

        if (suffix.Length == 0) return (major, minor, patch, 4, 0);

        var dot = suffix.IndexOf('.');
        var stage = dot < 0 ? suffix : suffix[..dot];
        var number = dot < 0 ? 0 : int.TryParse(suffix[(dot + 1)..], out var n) ? n : 0;

        return (major, minor, patch, StageRank(stage), number);
    }

    private static int GetInt(string[] parts, int index) =>
        index < parts.Length && int.TryParse(parts[index], out var value) ? value : 0;
}

