using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLCL.Core.Link;

/// <summary>
/// EasyTier 内核管理：版本检查、自动下载更新、进程启动/停止、状态查询。
/// </summary>
public sealed class EasyTierCore : IDisposable
{
    public const string RepoOwner = "EasyTier";
    public const string RepoName = "EasyTier";

    private Process? _process;
    private int _rpcPort;
    private bool _disposed;

    public string? Version { get; private set; }
    public string InstallDir => Path.Combine(Paths.EasyTierDir, Version ?? "unknown");
    public int RpcPort => _rpcPort;
    public bool IsRunning => _process is { HasExited: false };
    public event Action<string>? OnLog;

    /// <summary>
    /// 内核进程意外退出时触发（主动 Stop 不会触发）。
    /// <para>
    /// 之前打开了 EnableRaisingEvents 却从没订阅 Exited，
    /// 内核挂掉后 IsRunning 变 false、成员列表变空，但状态仍显示「已连接」，
    /// 用户只会觉得「莫名其妙掉线了」且永远不会自动恢复。
    /// </para>
    /// </summary>
    public event Action<int>? ProcessExited;

    /// <summary>主动停止时置位，用于区分「自己关的」和「意外退出」。</summary>
    private volatile bool _stopping;

    public static string ArchName => RuntimeInformation.OSArchitecture switch
    {
        Architecture.Arm64 => "arm64",
        Architecture.X86 => "i686",
        _ => "x86_64"
    };

    #region 下载 / 更新

    private sealed class GithubRelease
    {
        [System.Text.Json.Serialization.JsonPropertyName("tag_name")]
        public string TagName { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("assets")]
        public List<GithubAsset> Assets { get; set; } = [];
        [System.Text.Json.Serialization.JsonPropertyName("body")]
        public string Body { get; set; } = string.Empty;
    }

    private sealed class GithubAsset
    {
        [System.Text.Json.Serialization.JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("browser_download_url")]
        public string Url { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("size")] public long Size { get; set; }
    }

    /// <summary>国内可用的 GitHub 加速前缀。</summary>
    public const string ProxyPrefix = "https://v6.gh-proxy.org/";

    /// <summary>查询 GitHub 最新版本号（不含 v 前缀）。优先走加速前缀，失败回退直连。</summary>
    public static async Task<string?> GetLatestVersionAsync(CancellationToken ct = default)
    {
        var api = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
        foreach (var url in new[] { ProxyPrefix + api, api })
        {
            try
            {
                var json = await Net.Http.GetStringAsync(url, 2, ct).ConfigureAwait(false);
                var release = JsonSerializer.Deserialize<GithubRelease>(json, LauncherConfig.JsonOptions);
                if (release?.TagName is { Length: > 0 })
                    return release.TagName.TrimStart('v', 'V');
            }
            catch (Exception ex)
            {
                Logger.Warn($"获取 EasyTier 版本失败 {url}: {ex.Message}");
            }
        }

        return null;
    }

    /// <summary>
    /// 确保内核可用：已安装则直接返回，否则下载并解压最新版本。
    /// </summary>
    public static async Task<string> EnsureInstalledAsync(IProgress<(string, double)>? progress = null,
        CancellationToken ct = default)
    {
        var installed = GetInstalledVersions();
        var configured = LauncherConfig.Current.EasyTierVersion;

        if (!string.IsNullOrEmpty(configured) && installed.Contains(configured))
            return configured;

        if (installed.Count > 0)
            // 按版本号比较，不能按字符串。
            // 字符串排序下 "2.9.1" 会排在 "2.10.0" 前面（逐字符 '9' > '1'），
            // 装了新版内核反而退回旧的。
            return installed.OrderByDescending(ParseVersionSafe).First();

        // 无本地内核：下载最新版
        var latest = await GetLatestVersionAsync(ct).ConfigureAwait(false) ?? "2.6.4";
        progress?.Report(("下载 EasyTier 内核", 0.05));
        await InstallVersionAsync(latest, progress, ct).ConfigureAwait(false);
        return latest;
    }

    /// <summary>
    /// 把版本字符串解析成可比较的值。
    /// 不能直接用版本字符串排序（"2.9.1" &gt; "2.10.0"），也不能用 System.Version
    /// （它要求 major.minor 至少两段且不接受预发布后缀），
    /// 这里按「数字段逐段比较 + 段数兜底」实现。
    /// </summary>
    internal static string ParseVersionSafe(string version)
    {
        // 取前四段数字，每段补零到 5 位，拼成定长字符串以便字典序等于版本序。
        // 例如 2.10.0 -> 00002.00010.00000.00000，2.9.1 -> 00002.00009.00001.00000
        var parts = new int[4];

        var text = version.TrimStart('v', 'V');
        var dash = text.IndexOfAny(['-', '+']);
        if (dash > 0) text = text[..dash];

        var segments = text.Split('.');
        for (var i = 0; i < parts.Length && i < segments.Length; i++)
        {
            var digits = new string(segments[i].TakeWhile(char.IsDigit).ToArray());
            parts[i] = int.TryParse(digits, out var n) ? Math.Clamp(n, 0, 99999) : 0;
        }

        return string.Join('.', parts.Select(p => p.ToString("D5")));
    }

    public static List<string> GetInstalledVersions()
    {
        var result = new List<string>();
        if (!Directory.Exists(Paths.EasyTierDir)) return result;

        foreach (var dir in Directory.GetDirectories(Paths.EasyTierDir))
        {
            if (File.Exists(Path.Combine(dir, "easytier-core.exe")) &&
                File.Exists(Path.Combine(dir, "easytier-cli.exe")))
                result.Add(Path.GetFileName(dir));
        }

        return result;
    }

    /// <summary>下载并解压指定版本的 EasyTier。</summary>
    public static async Task InstallVersionAsync(string version, IProgress<(string, double)>? progress = null,
        CancellationToken ct = default)
    {
        var tag = $"v{version.TrimStart('v', 'V')}";
        var zipName = $"easytier-windows-{ArchName}-{tag}.zip";
        var githubUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/download/{tag}/{zipName}";

        progress?.Report(($"下载 {zipName}", 0.1));

        var targetDir = Path.Combine(Paths.EasyTierDir, version.TrimStart('v', 'V'));
        Directory.CreateDirectory(targetDir);

        var tempZip = Path.Combine(Paths.CacheDir, zipName);
        Directory.CreateDirectory(Paths.CacheDir);

        // 优先使用加速前缀，失败时回退其他镜像与 GitHub 直连
        var urls = new[]
        {
            ProxyPrefix + githubUrl,
            $"https://gh-proxy.com/{githubUrl}",
            $"https://ghfast.top/{githubUrl}",
            githubUrl
        };

        Exception? last = null;
        var downloaded = false;
        foreach (var candidate in urls)
        {
            try
            {
                await _DownloadFileAsync(candidate, tempZip, p => progress?.Report(($"下载 {zipName}", 0.1 + p * 0.7)),
                    ct).ConfigureAwait(false);
                downloaded = true;
                break;
            }
            catch (Exception ex)
            {
                last = ex;
                Logger.Warn($"EasyTier 下载失败 {candidate}: {ex.Message}");
            }
        }

        if (!downloaded)
            throw new IOException("EasyTier 内核下载失败，请检查网络", last);

        progress?.Report(("解压内核", 0.85));

        using (var zip = ZipFile.OpenRead(tempZip))
        {
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/')) continue;
                // 只解压需要的文件
                var name = Path.GetFileName(entry.FullName);
                if (name.Length == 0) continue;
                entry.ExtractToFile(Path.Combine(targetDir, name), true);
            }
        }

        try { File.Delete(tempZip); } catch { }

        // 记录当前版本
        LauncherConfig.Current.EasyTierVersion = version.TrimStart('v', 'V');
        LauncherConfig.Current.Save();

        progress?.Report(("内核就绪", 1.0));
        Logger.Info($"EasyTier {version} 安装完成: {targetDir}");
    }

    /// <summary>检查更新：若远端版本比本地新，自动升级。</summary>
    public static async Task<string?> CheckUpdateAsync(bool force = false, CancellationToken ct = default)
    {
        if (!LauncherConfig.Current.AutoUpdateEasyTier && !force) return null;

        var latest = await GetLatestVersionAsync(ct).ConfigureAwait(false);
        if (latest is null) return null;

        var installed = GetInstalledVersions();
        if (installed.Contains(latest)) return null;

        Logger.Info($"发现 EasyTier 新版本 {latest}，开始自动更新");
        await InstallVersionAsync(latest, null, ct).ConfigureAwait(false);
        return latest;
    }

    private static async Task _DownloadFileAsync(string url, string target,
        Action<double>? onProgress, CancellationToken ct)
    {
        using var resp = await Net.Http.Client.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var total = resp.Content.Headers.ContentLength ?? -1;
        await using var input = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = File.Create(target);

        var buffer = new byte[81920];
        long written = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) break;
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            written += read;
            if (total > 0) onProgress?.Invoke((double)written / total);
        }
    }

    #endregion

    #region 进程控制

    private static int _NewPort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = listener.LocalEndpoint is System.Net.IPEndPoint ep ? ep.Port : 0;
        listener.Stop();
        return port;
    }

    /// <summary>
    /// 启动 EasyTier 内核，加入/创建虚拟网络。
    /// </summary>
    public async Task StartAsync(string? version, RoomCode code, bool isHost, string displayName,
        int mcPort, CancellationToken ct = default)
    {
        Version = version ?? await EnsureInstalledAsync(null, ct).ConfigureAwait(false);
        var dir = InstallDir;

        var coreExe = Path.Combine(dir, "easytier-core.exe");
        var cliExe = Path.Combine(dir, "easytier-cli.exe");
        if (!File.Exists(coreExe))
            throw new FileNotFoundException($"EasyTier 内核缺失: {coreExe}");

        _rpcPort = _NewPort();

        var args = new List<string>
        {
            "--no-tun",
            "--multi-thread",
            "--enable-kcp-proxy",
            "--enable-quic-proxy",
            "--private-mode", "true",
            "--encryption-algorithm", "aes-gcm",
            "--compression", "zstd",
            "--network-name", code.NetworkName,
            "--network-secret", code.NetworkSecret,
            "--hostname", (isHost ? "H|" : "J|") + displayName,
            "--rpc-portal", $"127.0.0.1:{_rpcPort}",
            "--machine-id", GetMachineId()
        };

        if (!LauncherConfig.Current.EnableIPv6) args.Add("--disable-ipv6");
        if (!LauncherConfig.Current.AutoPunchSymmetricNat) args.Add("--disable-sym-hole-punching");

        // 按延迟选路，而不是按跳数。
        //
        // 不加这个参数时 EasyTier 用 LeastHop：中继服务器本身也是一个「直连 peer」，
        // 经中继和 P2P 直连在它眼里都是 1 跳，谁先建好就用谁。
        // 中继服务器 7×24 在线、连接早就在，P2P 打洞要协商、慢半拍，
        // 于是流量永远走中继，P2P 即使后来打通也接管不了——这正对应
        // 「LLCL 几乎全程走中继、比 PCL 掉线频繁」的实测现象。
        //
        // 加上它之后走 LeastCost：P2P 直连延迟明显低于绕中继，一建立就自动接管，
        // 中继退为备用。PCL 的 LinkLatencyFirstMode 默认也是 true。
        //
        // 注意：该参数与 --p2p-only 互斥（EasyTier 内部用 p2p_only 覆盖 latency_first），
        // 本项目没有使用 --p2p-only，所以直接加即可生效。
        if (LauncherConfig.Current.LinkLatencyFirst) args.Add("--latency-first");

        if (LauncherConfig.Current.ForceRelay)
        {
            args.Add("--disable-p2p");
        }

        // 中继节点。
        // 注意：EasyTier 2.x 的参数名是 --peers（复数，可跟多个值）；
        // 旧参数 --p 已在 2.6 移除，写成 --p 会导致进程启动即报错退出。
        var relays = await _RelayNodesAsync(ct).ConfigureAwait(false);
        if (relays.Count == 1)
        {
            args.Add("--peers");
            args.Add(relays[0]);
        }
        else if (relays.Count > 1)
        {
            args.Add("--peers");
            args.AddRange(relays);
        }

        if (isHost)
        {
            // 房主固定使用房间码生成的虚拟 IP，加入端按机器派生，避免冲突。
            // 旧参数 --i 已移除，正确写法是 --ipv4。
            args.Add("--ipv4");
            args.Add(RoomCode.HostIp);
            args.Add("--tcp-whitelist");
            args.Add(mcPort.ToString());
            args.Add("--udp-whitelist");
            args.Add(mcPort.ToString());
        }
        else
        {
            // 加入方同样必须指定虚拟 IP。
            // 无 TUN 模式下缺了这个参数，节点会退化成「纯转发」：
            // port-forward 规则虽然能加成功、本地端口也在监听，
            // 但真正建立连接时会被对端重置，表现为「已加入房间却连不上」。
            args.Add("--ipv4");
            args.Add(RoomCode.JoinerIp(GetMachineId()));

            // 加入方要访问房主的游戏端口，端口可能落在任意值上，
            // 因此放通全部端口。早先写的 "0" 并非合法端口，
            // 白名单语义上应当写单个端口或范围。
            args.Add("--tcp-whitelist");
            args.Add("1-65535");
            args.Add("--udp-whitelist");
            args.Add("1-65535");
        }

        // 监听端口改为随机分配。
        // EasyTier 默认绑定 11010-11013，一旦本机有残留内核进程或其他程序占用，
        // 新实例会因 bind 失败直接退出（os error 10048），表现为「内核启动失败」。
        // 显式指定 -l 会完全替代默认监听列表，改用系统分配的随机端口。
        args.Add("-l");
        args.Add("tcp://0.0.0.0:0");
        args.Add("-l");
        args.Add("udp://0.0.0.0:0");

        Logger.Info("启动 EasyTier: " + string.Join(" ", args));

        var psi = new ProcessStartInfo
        {
            FileName = coreExe,
            WorkingDirectory = dir,
            Arguments = string.Join(" ", args.Select(_Quote)),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };

        // 保留最近若干行输出，启动失败时附到异常消息里，
        // 否则用户只能看到「退出码 1」，无法判断是端口占用还是参数错误。
        var recent = new LinkedList<string>();
        void Capture(string line)
        {
            lock (recent)
            {
                recent.AddLast(line);
                while (recent.Count > 12) recent.RemoveFirst();
            }

            // 内核自身日志也写入启动器日志，便于事后排查
            Logger.Debug($"[EasyTier] {line}");

            // 转发给上层：LinkService 用它做路径事件的提前信号，
            // 界面也可以展示内核输出。之前这个事件从未被触发过，
            // 等于订阅方永远收不到内核日志。
            try { OnLog?.Invoke(line); } catch { }
        }

        _process.OutputDataReceived += (_, e) => { if (e.Data is not null) Capture(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Capture(e.Data); };

        // 订阅退出事件：内核是整条联机链路的单点，它一退出
        // 虚拟网卡、路由、端口转发全部消失。必须让上层知道。
        _stopping = false;
        _process.Exited += OnProcessExited;

        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        // 关键：EasyTier 对未知参数会立即报错退出，若此处不校验存活，
        // 上层会误以为房间已建立，实际虚拟网络根本不存在，
        // 表现为房主显示"已连接"、加入端永远等待超时。
        await Task.Delay(800, ct).ConfigureAwait(false);

        if (_process.HasExited)
        {
            var exitCode = _process.ExitCode;
            _process = null;

            string detail;
            lock (recent) detail = string.Join("\n", recent);

            // 端口占用是最常见的失败原因，单独给出可读结论
            var hint = detail.Contains("10048") || detail.Contains("只允许使用一次")
                ? "端口被占用。可能是上次的房间内核尚未退出，请稍等片刻或重启启动器后重试。"
                : "通常是内核参数不兼容或缺少依赖。";

            Logger.Error($"EasyTier 启动失败，退出码 {exitCode}。内核输出：\n{detail}");

            throw new InvalidOperationException(
                $"EasyTier 内核启动失败（退出码 {exitCode}）。\n{hint}");
        }

        Logger.Info("EasyTier 内核已启动并保持运行");
    }

    /// <summary>
    /// 官方公共中继域名，DNS 记录已不存在，仅作为最后的兜底尝试。
    /// </summary>
    private static readonly string[] OfficialFallbackNodes =
    [
        "tcp://public.easytier.top:11010",
        "tcp://public2.easytier.cn:54321"
    ];

    /// <summary>
    /// EasyTier 社区公共节点监控站。返回 JSON 配置，其中
    /// publicGroupList 的分组里包含各节点的地址与「可中转 / 禁中转」标注。
    /// 这是目前最可靠的节点来源，实测可同时连上多个中继。
    /// </summary>
    private const string CommunityMonitorUrl =
        "https://info.qtet.cn/uptime/api/status-page/easytier";

    /// <summary>社区维护的节点解析接口，每次请求返回一个可用地址。</summary>
    private static readonly string[] NodeResolverUrls =
    [
        "https://etnode.zkitefly.eu.org/node1",
        "https://etnode.zkitefly.eu.org/node2"
    ];

    /// <summary>提供公共中继节点的官方动态接口（与 PCL-CE 使用的一致）。</summary>
    private const string RelayApiUrl =
        "https://uptime.easytier.cn/api/nodes?page=1&per_page=50&is_active=true";

    /// <summary>动态获取到的节点缓存，避免每次建房都重新请求。</summary>
    private static List<string>? _dynamicNodes;
    private static DateTime _dynamicNodesExpire = DateTime.MinValue;

    /// <summary>
    /// 汇总本次启动需要携带的中继节点。
    /// <para>
    /// 顺序：用户自定义 → 动态获取的公共节点 → 官方兜底。
    /// 动态获取失败时不阻塞建房，直接使用兜底列表。
    /// </para>
    /// </summary>
    private static async Task<List<string>> _RelayNodesAsync(CancellationToken ct)
    {
        var nodes = new List<string>();

        var primary = LauncherConfig.Current.EasyTierRelay;
        if (!string.IsNullOrWhiteSpace(primary)) nodes.Add(primary);

        foreach (var node in LauncherConfig.Current.ExtraRelayNodes.Split([';', '\n', ','],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (node.Contains("://", StringComparison.Ordinal)) nodes.Add(node);
        }

        foreach (var node in await _GetPublicNodesAsync(ct).ConfigureAwait(false))
            nodes.Add(node);

        // 硬兜底：只用实测存活的社区节点。
        // 官方那两个（public.easytier.top / public2.easytier.cn）DNS 已失效，
        // 加进来只会在死节点上白等，所以不抄 PCL 的那份列表。
        // 放在动态节点之后，只在接口拿不到东西时救场。
        foreach (var node in FallbackRelayNodes) nodes.Add(node);

        // 限制节点数量：过多会拖慢连接建立，PCL-CE 同样限制为 6 个
        return nodes.Distinct().Take(6).ToList();
    }

    /// <summary>
    /// 硬编码兜底中继节点，仅保留<b>实测可连</b>的。
    /// 仅在动态接口失败时起作用，避免接口挂掉就完全连不上。
    /// <para>
    /// 为什么不抄 PCL 那份 6 个：
    /// public.easytier.top / public2.easytier.cn 的 DNS 已经解析不出来，
    /// etnode.zkitefly.eu.org 在 11010 上也连不上（它 443 上是别的服务）。
    /// 把这些塞进 --peers 只会在死节点上白等，拖慢重连。
    /// 加新节点前先实测：能解析 + 端口能连，两者都满足才加。
    /// </para>
    /// </summary>
    private static readonly string[] FallbackRelayNodes =
    [
        "tcp://easytier.weiai.org.cn:11010"
    ];

    /// <summary>
    /// 并发探测各中继节点的 TCP 连接耗时，按 RTT 升序返回。
    /// 连不上的节点被排到最后（而不是直接丢掉，留给内核自己重试）。
    /// </summary>
    private static async Task<List<string>> SortByLatencyAsync(List<string> nodes, CancellationToken ct)
    {
        var probes = nodes.Distinct().Select(async address =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                var (host, port) = _ParseHostPort(address);
                if (host is null) return (address, long.MaxValue);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));

                using var client = new System.Net.Sockets.TcpClient();
                await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);

                sw.Stop();
                return (address, sw.ElapsedMilliseconds);
            }
            catch
            {
                return (address, long.MaxValue);
            }
        });

        var results = await Task.WhenAll(probes).ConfigureAwait(false);

        var sorted = results.OrderBy(r => r.Item2).Select(r => r.Item1).ToList();

        var reachable = results.Count(r => r.Item2 != long.MaxValue);
        Logger.Info($"中继节点延迟探测完成：{reachable}/{results.Length} 个可连");

        return sorted;
    }

    /// <summary>从 <c>tcp://host:port</c> 里取出主机与端口。</summary>
    private static (string? Host, int Port) _ParseHostPort(string address)
    {
        try
        {
            var text = address;

            var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd >= 0) text = text[(schemeEnd + 3)..];

            // 去掉可能的路径部分
            var slash = text.IndexOf('/');
            if (slash >= 0) text = text[..slash];

            var colon = text.LastIndexOf(':');
            if (colon <= 0) return (text, 11010);

            var host = text[..colon];
            var portText = text[(colon + 1)..];

            return (host, int.TryParse(portText, out var port) ? port : 11010);
        }
        catch
        {
            return (null, 0);
        }
    }

    /// <summary>
    /// 获取公共中继节点，带 10 分钟缓存。
    /// 依次尝试官方 API、社区监控站、社区解析接口，并做延迟择优。
    /// </summary>
    private static async Task<List<string>> _GetPublicNodesAsync(CancellationToken ct)
    {
        if (_dynamicNodes is not null && DateTime.Now < _dynamicNodesExpire)
            return _dynamicNodes;

        var result = new List<string>();

        // 1. 官方节点 API
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));

            var json = await Net.Http.GetStringAsync(RelayApiUrl, 1, TimeSpan.FromSeconds(12), cts.Token)
                .ConfigureAwait(false);

            var node = JsonNode.Parse(json);
            if (node?["data"]?["items"] is JsonArray items)
            {
                foreach (var item in items)
                {
                    if (item?["is_active"]?.GetValue<bool>() != true) continue;
                    if (item["allow_relay"]?.GetValue<bool>() != true) continue;

                    var address = item["address"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(address)) result.Add(address);
                }
            }

            if (result.Count > 0)
                Logger.Info($"从官方接口获取 {result.Count} 个公共中继节点");
        }
        catch (Exception ex)
        {
            Logger.Warn($"官方中继接口不可用: {ex.Message}");
        }

        // 2. 社区公共节点监控站：这是目前最可靠的来源，
        //    实测可同时连上多个中继（Murphy / WIN-JN / kk 等节点）。
        if (result.Count == 0)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(12));

                var json = await Net.Http.GetStringAsync(CommunityMonitorUrl, 1,
                    TimeSpan.FromSeconds(12), cts.Token).ConfigureAwait(false);

                var node = JsonNode.Parse(json);
                if (node?["publicGroupList"] is JsonArray groups)
                {
                    foreach (var group in groups)
                    {
                        var groupName = group?["name"]?.GetValue<string>() ?? string.Empty;
                        if (!groupName.Contains("社区公共节点", StringComparison.Ordinal)) continue;

                        if (group?["monitorList"] is not JsonArray monitors) continue;

                        foreach (var monitor in monitors)
                        {
                            var name = monitor?["name"]?.GetValue<string>() ?? string.Empty;

                            // 名称形如：tcp://easytier.weiai.org.cn:11010（为爱… / 可中转）
                            // 打码的地址（含 *）跳过，取括号前的地址部分
                            var addrEnd = name.IndexOf('（');
                            var address = addrEnd > 0 ? name[..addrEnd].Trim() : name.Trim();

                            // 去掉「[我的]」「[海外]」之类的前缀标签
                            address = address.TrimStart('[', ']');
                            address = System.Text.RegularExpressions.Regex
                                .Replace(address, @"^\[[^\]]*\]", string.Empty).Trim();

                            if (address.Contains('*')) continue;
                            if (address.Contains("禁中转", StringComparison.Ordinal)) continue;

                            // 只保留 EasyTier 支持的连接协议；
                            // https:// 与 txt:// 是其它用途的地址，不能作为 peer
                            var scheme = address.Split("://", 2)[0].ToLowerInvariant();
                            if (scheme is not ("tcp" or "udp" or "ws" or "wss" or "quic" or "faketcp"))
                                continue;

                            result.Add(address);
                        }
                    }
                }

                if (result.Count > 0)
                    Logger.Info($"从社区监控站获取 {result.Count} 个公共中继节点");
            }
            catch (Exception ex)
            {
                Logger.Warn($"社区监控站不可用: {ex.Message}");
            }
        }

        // 3. 社区节点解析接口
        if (result.Count == 0)
        {
            foreach (var url in NodeResolverUrls)
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(12));

                    var text = await Net.Http.GetStringAsync(url, 1, TimeSpan.FromSeconds(12), cts.Token)
                        .ConfigureAwait(false);

                    var address = text.Trim();
                    if (address.Contains("://", StringComparison.Ordinal))
                    {
                        result.Add(address);
                        Logger.Info($"从社区接口获取公共中继节点: {address}");
                        break;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Debug($"社区节点接口不可用 {url}: {ex.Message}");
                }
            }
        }

        // 两者都失败：保留上次成功的缓存，避免每次都重新探测
        if (result.Count > 0)
        {
            // 按延迟排序：接口返回顺序与节点质量无关，
            // 取前几个不一定是最快的。并发探测后按 RTT 从低到高排，
            // 让内核优先连近的节点，减少绕远路。
            result = await SortByLatencyAsync(result, ct).ConfigureAwait(false);

            _dynamicNodes = result;
            _dynamicNodesExpire = DateTime.Now.AddMinutes(10);
        }
        else
        {
            Logger.Warn("未能获取任何公共中继节点，将使用兜底地址");
            _dynamicNodes ??= [];
        }

        return result;
    }

    private static string _Quote(string arg)
        => arg.Any(c => c is ' ' or '"') ? "\"" + arg.Replace("\"", "\\\"") + "\"" : arg;

    private static string GetMachineId()    {
        try
        {
            var file = Path.Combine(Paths.DataRoot, "machine.id");
            if (File.Exists(file))
            {
                var existing = File.ReadAllText(file).Trim();
                if (existing.Length > 0) return existing;
            }

            var id = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(Paths.DataRoot);
            File.WriteAllText(file, id);
            return id;
        }
        catch
        {
            return "llcl-default-id";
        }
    }

    /// <summary>
    /// 清理上次运行遗留的内核进程。
    /// <para>
    /// 正常关闭会走 LeaveAsync 停掉内核，但启动器被任务管理器强杀、
    /// 或自身崩溃时没有机会清理，内核会一直留在房间里占着网络名。
    /// 下次启动时按可执行文件路径判断归属，只结束确实来自本安装目录的进程。
    /// </para>
    /// </summary>
    public static int CleanupOrphanProcesses()
    {
        var killed = 0;

        try
        {
            // 以 EasyTier 的整个安装根目录判断归属，覆盖各版本子目录，
            // 避免只清理当前版本而漏掉旧版本的内核。
            var dir = Path.GetFullPath(Paths.EasyTierDir);

            foreach (var process in System.Diagnostics.Process.GetProcessesByName("easytier-core"))
            {
                try
                {
                    var path = process.MainModule?.FileName;
                    if (string.IsNullOrEmpty(path)) continue;

                    // 只处理本安装目录下的内核，避免误杀用户自己的 EasyTier
                    if (!Path.GetFullPath(path).StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                        continue;

                    process.Kill(true);
                    process.WaitForExit(3000);
                    killed++;
                }
                catch (Exception ex)
                {
                    Logger.Debug($"清理残留内核 {process.Id} 失败: {ex.Message}");
                }
                finally
                {
                    process.Dispose();
                }
            }

            if (killed > 0) Logger.Info($"已清理 {killed} 个残留的联机内核进程");
        }
        catch (Exception ex)
        {
            Logger.Warn($"清理残留内核时出错: {ex.Message}");
        }

        return killed;
    }

    /// <summary>查询在线成员。返回解析后的 peer 列表。</summary>
    public async Task<List<PeerInfo>> GetPeersAsync(CancellationToken ct = default)
    {
        if (!IsRunning) return [];

        var cliExe = Path.Combine(InstallDir, "easytier-cli.exe");
        if (!File.Exists(cliExe)) return [];

        // 这是每两秒跑一次的高频轮询，必须自带超时。
        // 一旦 RPC 卡住，没有超时就会不断堆积 easytier-cli 子进程，
        // 挂机久了会拖慢整机并让联机状态彻底不动。
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeoutCts.Token;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = cliExe,
                WorkingDirectory = InstallDir,
                Arguments = $"--rpc-portal 127.0.0.1:{_rpcPort} -o json peer",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var cli = Process.Start(psi);
            if (cli is null) return [];

            try
            {
                var output = await cli.StandardOutput.ReadToEndAsync(token).ConfigureAwait(false);
                var err = await cli.StandardError.ReadToEndAsync(token).ConfigureAwait(false);
                await cli.WaitForExitAsync(token).ConfigureAwait(false);

                var json = output.Trim();
                if (json.Length == 0) json = err.Trim();
                if (json.Length == 0) return [];

                var start = json.IndexOf('[');
                var end = json.LastIndexOf(']');
                if (start < 0 || end <= start) return [];

                var peers = JsonSerializer.Deserialize<List<PeerInfo>>(json[start..(end + 1)],
                    LauncherConfig.JsonOptions) ?? [];
                return peers;
            }
            finally
            {
                // 超时或异常时必须显式杀掉子进程。
                // using 的 Dispose 只是释放句柄，不会终止进程，
                // 每 2 秒漏一个 easytier-cli.exe，挂机久了整机都会被拖慢。
                try
                {
                    if (!cli.HasExited) cli.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 进程可能恰好已退出
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 只是这一轮超时，不当作错误刷日志
            Logger.Debug("查询成员列表超时，跳过本轮");
            return [];
        }
        catch (Exception ex)
        {
            Logger.Warn($"获取 EasyTier 成员列表失败: {ex.Message}");
            return [];
        }
    }

    /// <summary>添加端口转发（加入方把远端 MC 端口映射到本地端口）。</summary>
    public async Task<int> AddPortForwardAsync(string targetIp, int targetPort, CancellationToken ct = default)
    {
        var localPort = _NewPort();
        var cliExe = Path.Combine(InstallDir, "easytier-cli.exe");
        if (!File.Exists(cliExe))
        {
            Logger.Warn("找不到 easytier-cli.exe，无法建立端口转发");
            return 0;
        }

        // 游戏只用 TCP，UDP 转发失败不应影响联机，因此仅警告。
        var tcpOk = false;

        foreach (var protocol in new[] { "tcp", "udp" })
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = cliExe,
                    WorkingDirectory = InstallDir,
                    Arguments = $"--rpc-portal 127.0.0.1:{_rpcPort} port-forward add {protocol} 127.0.0.1:{localPort} {targetIp}:{targetPort}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using var cli = Process.Start(psi);
                if (cli is null) continue;

                // 必须带超时并确保进程被回收。
                // 之前只有调用方的 token：定时器自检传的是 CancellationToken.None，
                // RPC 一旦卡住，这里会无限期等下去，把整个成员轮询堵死
                // （_peerPolling 不复位，之后再也不刷新）。
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));

                try
                {
                    var stdout = await cli.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
                    var stderr = await cli.StandardError.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
                    await cli.WaitForExitAsync(timeout.Token).ConfigureAwait(false);

                    var ok = cli.ExitCode == 0;
                    if (ok)
                    {
                        if (protocol == "tcp") tcpOk = true;
                        Logger.Info($"端口转发已建立 ({protocol}) 127.0.0.1:{localPort} -> {targetIp}:{targetPort}");
                    }
                    else
                    {
                        var detail = string.Join(" ", new[] { stdout, stderr })
                            .Trim().Replace("\r", " ").Replace("\n", " ");
                        Logger.Warn($"端口转发失败 ({protocol})，退出码 {cli.ExitCode}: {detail}");
                    }
                }
                finally
                {
                    try
                    {
                        if (!cli.HasExited) cli.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                        // 进程可能恰好已退出
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"端口转发异常 ({protocol}): {ex.Message}");
            }
        }

        // TCP 转发不可用时，广播出去的端口是死的，游戏连接会被重置。
        // 返回 0 让上层直接报错，而不是让用户对着一个连不上的世界反复尝试。
        return tcpOk ? localPort : 0;
    }

    /// <summary>
    /// 移除一条已建立的端口转发规则（尽力而为，失败只记日志）。
    /// <para>
    /// port-forward 在核心里是只增不减的：反复重建而不移除，
    /// 会让规则列表越积越长，旧端口一直占着监听，干扰后续连接。
    /// </para>
    /// </summary>
    public void RemovePortForward(string targetIp, int targetPort, int localPort)
    {
        if (localPort <= 0) return;

        var cliExe = Path.Combine(InstallDir, "easytier-cli.exe");
        if (!File.Exists(cliExe)) return;

        foreach (var protocol in new[] { "tcp", "udp" })
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = cliExe,
                    WorkingDirectory = InstallDir,
                    Arguments = $"--rpc-portal 127.0.0.1:{_rpcPort} port-forward remove " +
                                $"{protocol} 127.0.0.1:{localPort} {targetIp}:{targetPort}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using var cli = Process.Start(psi);
                if (cli is null) continue;

                // 移除是尽力操作，给个短超时即可，卡住就杀掉
                if (!cli.WaitForExit(3000))
                {
                    try { cli.Kill(entireProcessTree: true); } catch { }
                }

                Logger.Debug($"已请求移除端口转发 ({protocol}) 127.0.0.1:{localPort}");
            }
            catch (Exception ex)
            {
                Logger.Debug($"移除端口转发失败 ({protocol}): {ex.Message}");
            }
        }
    }

    public void Stop()
    {
        // 先置位再 Kill：否则 Kill 触发的 Exited 会被当成「意外退出」，
        // 上层可能立刻开始重连，而我们正在主动关闭。
        _stopping = true;

        var process = _process;
        _process = null;

        if (process is null) return;

        // 先退订再释放。
        // 之前只把 _process 置 null，事件处理器还挂在旧进程上：
        // 它的 Exited 回调是异步投递的，等它真正执行时重连可能已经开始、
        // _stopping 已被新会话重置为 false，于是旧进程的退出被当成「意外退出」，
        // 又触发一次重连——两个内核同时跑，网络直接乱掉。
        try
        {
            process.Exited -= OnProcessExited;
        }
        catch
        {
            // 进程可能已释放
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(true);
                process.WaitForExit(3000);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"关闭 EasyTier 失败: {ex.Message}");
        }
        finally
        {
            try { process.Dispose(); } catch { }
        }
    }

    /// <summary>内核退出事件的统一处理入口（保留引用以便 Stop 时退订）。</summary>
    private void OnProcessExited(object? sender, EventArgs e)
    {
        // 主动停止不触发重连
        if (_stopping) return;

        // 只认当前进程：旧进程的迟到回调直接丢弃
        if (sender is System.Diagnostics.Process p && !ReferenceEquals(p, _process)) return;

        var code = -1;
        try { code = (sender as System.Diagnostics.Process)?.ExitCode ?? -1; } catch { }

        Logger.Warn($"EasyTier 内核意外退出（退出码 {code}）");
        ProcessExited?.Invoke(code);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    #endregion
}

/// <summary>EasyTier 节点信息。</summary>
public sealed class PeerInfo
{
    [System.Text.Json.Serialization.JsonPropertyName("hostname")]
    public string Hostname { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonPropertyName("ipv4")]
    public string Ipv4 { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonPropertyName("cost")]
    public string Cost { get; set; } = string.Empty;
    // 字段名必须与 easytier-cli -o json peer 的实际输出一致。
    // 早先写成 ping / loss，而内核实际给出的是 lat_ms / loss_rate，
    // 反序列化后恒为默认值，界面上的延迟就一直显示成「—」。
    [System.Text.Json.Serialization.JsonPropertyName("lat_ms")]
    public string Ping { get; set; } = "-";
    [System.Text.Json.Serialization.JsonPropertyName("loss_rate")]
    public string Loss { get; set; } = "-";
    [System.Text.Json.Serialization.JsonPropertyName("nat_type")]
    public string? NatType { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsHost => Hostname.StartsWith("H|", StringComparison.Ordinal);

    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayName
    {
        get
        {
            var parts = Hostname.Split('|');
            return parts.Length >= 2 ? parts[1] : Hostname;
        }
    }
}








