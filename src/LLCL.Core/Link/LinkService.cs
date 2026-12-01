using System.Net;
using System.Net.Sockets;

namespace LLCL.Core.Link;

public enum LinkState
{
    Idle,
    Initializing,
    Scanning,
    Creating,
    Joining,
    Connected,
    Leaving,
    Error
}

public sealed class LinkEventArgs : EventArgs
{
    public required LinkState State { get; init; }
    public string? Message { get; init; }
    public Exception? Exception { get; init; }

    /// <summary>已翻译成中文的提示（可直接显示在界面）。</summary>
    public string? FriendlyMessage { get; init; }
}

/// <summary>联机状态快照，供状态面板直接绑定。</summary>
public sealed record LinkStatus
{
    public LinkState State { get; init; } = LinkState.Idle;
    public bool IsHost { get; init; }
    public string? RoomCode { get; init; }

    /// <summary>房主的虚拟网络 IPv4。</summary>
    public string? VirtualIp { get; init; }

    /// <summary>加入方在虚拟网络中的本地 IP（从 peer 列表推断，仅展示用）。</summary>
    public string? LocalVirtualIp { get; init; }

    /// <summary>当前使用的中继节点。</summary>
    public string? Relay { get; init; }

    /// <summary>中继是否正常工作。</summary>
    public RelayStatus RelayState { get; init; } = RelayStatus.Unknown;

    /// <summary>与房主的延迟（毫秒）。</summary>
    public double Ping { get; init; }

    /// <summary>当前房间在线人数（含房主）。</summary>
    public int OnlineCount { get; init; }

    /// <summary>加入方本地转发端口。</summary>
    public int? LocalPort { get; init; }

    /// <summary>
    /// 加入方应使用的连接地址，形如 <c>127.0.0.1:50827</c>。
    /// <para>
    /// 由于联机走 EasyTier 的端口转发模式（--no-tun），不建立虚拟网卡，
    /// Minecraft 的「多人游戏」靠 UDP 多播扫描真实网卡，扫不到虚拟网络里的房间。
    /// 因此加入后需要手动「直接连接」这个地址。
    /// </para>
    /// </summary>
    public string? JoinerAddress =>
        IsHost || LocalPort is null or <= 0 ? null : $"127.0.0.1:{LocalPort.Value}";

    /// <summary>
    /// 加入后对房主游戏端口的连通性自检结果。
    /// <c>null</c> 表示未检测，<c>false</c> 表示房主的游戏端口当前连不上。
    /// </summary>
    public bool? TunnelReachable { get; init; }

    /// <summary>房间内成员昵称。</summary>
    public IReadOnlyList<string> Players { get; init; } = [];

    public string StateText => State switch
    {
        LinkState.Idle => "未联机",
        LinkState.Initializing => "正在准备内核",
        LinkState.Scanning => "正在扫描局域网",
        LinkState.Creating => "正在创建房间",
        LinkState.Joining => "正在加入房间",
        LinkState.Connected => "已连接",
        LinkState.Leaving => "正在离开",
        _ => "发生错误"
    };

    public string RelayText => RelayState switch
    {
        RelayStatus.Direct => "直连（P2P）",
        RelayStatus.Relay => "经中继",
        RelayStatus.Local => "局域网直连",
        RelayStatus.Failed => "中继不可用",
        _ => "未知"
    };

    public string PingText => Ping <= 0 ? "—" : $"{Ping:F0} ms";
}

public enum RelayStatus
{
    Unknown,
    Direct,
    Relay,
    Local,
    Failed
}

/// <summary>
/// 联机会话管理：创建房间（EasyTier 主机）、加入房间（房间码 + 端口转发）、
/// 局域网扫描、成员列表刷新、离开房间。
/// 所有对外错误都经过 <see cref="FriendlyError"/> 翻译成中文提示。
/// </summary>
public sealed class LinkService : IAsyncDisposable
{
    private static LinkService? _instance;
    public static LinkService Instance => _instance ??= new LinkService();

    private readonly EasyTierCore _core = new();
    private LanScanner? _scanner;
    private LanBroadcaster? _broadcaster;

    /// <summary>加入方使用：把本地转发端口广播给本机 Minecraft 的多人游戏列表。</summary>
    private LocalBroadcaster? _localBroadcaster;
    private Timer? _peerTimer;
    private volatile bool _disposed;

    private List<PeerInfo> _lastPeers = [];

    public LinkState State { get; private set; } = LinkState.Idle;
    public bool IsHost { get; private set; }
    public string? CurrentRoomCode { get; private set; }
    public int? JoinerLocalPort { get; private set; }
    public string DisplayName { get; private set; } = "Player";
    public int HostPort { get; private set; } = RoomCode.DefaultPort;

    /// <summary>加入或创建时使用的游戏端口，重建会话与转发时需要。</summary>
    private int _joinedPort = RoomCode.DefaultPort;

    /// <summary>加入时使用的完整房间码，用于内核重启后自动重连。</summary>
    private string? _joinedCode;

    /// <summary>最近一次的计算状态快照。</summary>
    public LinkStatus Status { get; private set; } = new();

    public event Action<LinkEventArgs>? OnStateChanged;
    public event Action<List<PeerInfo>>? OnPeersUpdated;
    public event Action<LanWorld>? OnWorldFound;
    public event Action<string>? OnLog;
    public event Action<LinkStatus>? OnStatusUpdated;

    private LinkService()
    {
        _core.OnLog += line =>
        {
            OnLog?.Invoke(line);

            // 内核日志里的路径相关事件作为「提前信号」：
            // 只用来提前触发一次自检，不据此下结论。
            // 自检本身是廉价的（本地端口 + 一次 MC 状态查询），误判没有副作用，
            // 但能把发现断流的时间从心跳周期缩短到几乎瞬间。
            if (_LooksLikePathEvent(line)) _probeDue = true;
        };

        // 内核是整条联机链路的单点：它一退出，虚拟网络与端口转发全部消失。
        // 事件先于定时器守护触发，能更快地让界面从「已连接」变成「重连中」。
        _core.ProcessExited += code =>
        {
            if (State != LinkState.Connected) return;
            Logger.Warn($"检测到联机内核退出（{code}），准备重建会话");
            HandleCoreLost();
        };
    }

    /// <summary>
    /// 判断一行内核日志是否与连接路径相关。
    /// 不同 EasyTier 版本措辞不同，这里只看通用关键词，宁可多触发几次自检。
    /// </summary>
    private static bool _LooksLikePathEvent(string line)
    {
        if (string.IsNullOrEmpty(line)) return false;

        ReadOnlySpan<string> keys =
        [
            "relay", "peer", "route", "conn", "handshake", "timeout",
            "disconnect", "lost", "p2p", "nat"
        ];

        foreach (var key in keys)
        {
            if (line.Contains(key, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    #region 内核准备

    /// <summary>启动时调用：同步/更新 EasyTier 内核并检查新版本。</summary>
    public async Task<string?> PrepareAsync(IProgress<(string step, double ratio)>? progress = null,
        CancellationToken ct = default)
    {
        _SetState(LinkState.Initializing, "检查 EasyTier 内核");
        try
        {
            var version = await EasyTierCore.EnsureInstalledAsync(progress, ct).ConfigureAwait(false);
            Logger.Info($"EasyTier 内核就绪: {version}");

            if (LauncherConfig.Current.AutoUpdateEasyTier)
            {
                try
                {
                    var updated = await EasyTierCore.CheckUpdateAsync(false, ct).ConfigureAwait(false);
                    if (updated is not null)
                    {
                        version = updated;
                        Logger.Info($"EasyTier 已自动更新到 {updated}");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"EasyTier 自动更新失败: {ex.Message}");
                }
            }

            _SetState(LinkState.Idle, $"EasyTier {version} 已就绪");
            return version;
        }
        catch (Exception ex)
        {
            var friendly = FriendlyError.LogAndTranslate(ex, "EasyTier 初始化失败");
            _SetState(LinkState.Error, friendly, ex);
            return null;
        }
    }

    #endregion

    #region 局域网扫描

    /// <summary>扫描局域网中的开放多人游戏。</summary>
    public async Task<List<LanWorld>> ScanLanAsync(TimeSpan? duration = null, CancellationToken ct = default)
    {
        _scanner?.Dispose();
        _scanner = new LanScanner();
        _scanner.OnWorldFound += w => OnWorldFound?.Invoke(w);

        _SetState(LinkState.Scanning, "正在扫描局域网开放游戏");
        var worlds = await _scanner.ScanAsync(duration ?? TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        _SetState(LinkState.Idle, worlds.Count == 0 ? "未发现局域网世界" : $"发现 {worlds.Count} 个局域网世界");
        return worlds;
    }

    #endregion

    #region 创建 / 加入

    /// <summary>
    /// 创建房间。
    /// </summary>
    /// <param name="displayName">显示昵称。</param>
    /// <param name="mcPort">Minecraft 局域网世界端口（可手动填写）。</param>
    /// <param name="ct">取消令牌。</param>
    public Task<bool> CreateRoomAsync(string displayName, int mcPort, CancellationToken ct = default)
        => CreateRoomCoreAsync(displayName, mcPort, null, ct);

    /// <summary>
    /// 创建房间（带房间码复用）。
    /// <paramref name="reuseCode"/> 非空时沿用同一个房间码，网络名与密钥不变，
    /// 用于内核崩溃后的自动重连——否则会生成全新房间，原来的加入者全部被踢。
    /// </summary>
    private async Task<bool> CreateRoomCoreAsync(string displayName, int mcPort, RoomCode? reuseCode,
        CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            Logger.Warn("[联机] 上一次操作尚未结束，忽略这次创建房间请求");
            return false;
        }

        try
        {
            return await _CreateRoomCoreAsync(displayName, mcPort, reuseCode, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private async Task<bool> _CreateRoomCoreAsync(string displayName, int mcPort, RoomCode? reuseCode,
        CancellationToken ct)
    {
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Player" : displayName.Trim();

        // 端口合法性前置检查，避免把底层 SocketException 直接抛给用户
        if (!FriendlyError.IsPortReachable(mcPort, out var portError))
        {
            _SetState(LinkState.Error, portError ?? "端口不可用");
            return false;
        }

        HostPort = mcPort;

        // 记住房主的游戏端口。
        // 之前这个字段只在「加入房间」时赋值，房主分支从来没写过，
        // 于是内核崩溃后重连会用默认的 25565 去建房——端口错了，
        // 好友那边也连不上，而且新房间会生成全新的网络名与密钥，
        // 原来的加入者被永久踢出。
        _joinedPort = mcPort;

        try
        {
            // 上一轮会话未完全退出时，内核会继续占用监听端口，
            // 导致新内核绑定失败（os error 10048）。先彻底清理。
            // 必须在改变状态之前判断，否则条件恒为真。
            if (CurrentRoomCode is not null || _core.IsRunning)
            {
                Logger.Info("[联机] 创建新房间前清理上一轮会话");
                CleanupInternal();
                await Task.Delay(300, ct).ConfigureAwait(false);
            }

            _SetState(LinkState.Creating, "正在创建房间");

            var version = await EasyTierCore.EnsureInstalledAsync(null, ct).ConfigureAwait(false);

            // 重连时沿用原房间码，保证网络名与密钥不变，好友不用换码
            var code = reuseCode ?? RoomCode.Generate(mcPort);

            await _core.StartAsync(version, code, true, DisplayName, mcPort, ct).ConfigureAwait(false);

            IsHost = true;
            CurrentRoomCode = code.FullCode;

            _broadcaster = new LanBroadcaster();
            _broadcaster.Start($"LLCL 房间 · {DisplayName}", mcPort);

            RoomHistory.Add(code.FullCode, mcPort, true, DisplayName);
            _StartPeerTimer();
            _SetState(LinkState.Connected, $"房间已创建：{code.FullCode}");
            return true;
        }
        catch (Exception ex)
        {
            var friendly = FriendlyError.LogAndTranslate(ex, "创建房间失败");
            CleanupInternal();
            _SetState(LinkState.Error, friendly, ex);
            return false;
        }
    }

    /// <summary>加入/创建是否正在进行，防止连点导致重复启动内核。</summary>
    private int _busy;

    /// <summary>通过房间码加入房间。端口可从房间码解析，也可手动覆盖。</summary>
    public async Task<bool> JoinRoomAsync(string roomCode, string displayName, int? portOverride = null,
        CancellationToken ct = default)
    {
        // 连点「加入」会启动两个内核、建两套端口转发，
        // 日志里表现为短时间内两条「正在加入房间」并各自成功。
        // 后者会覆盖前者的会话状态，本地端口也对不上，用户看到的多半是坏的那一半。
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            Logger.Warn("[联机] 上一次加入尚未结束，忽略这次请求");
            return false;
        }

        try
        {
            return await _JoinRoomCoreAsync(roomCode, displayName, portOverride, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private async Task<bool> _JoinRoomCoreAsync(string roomCode, string displayName, int? portOverride,
        CancellationToken ct)
    {
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Player" : displayName.Trim();

        var parsed = RoomCode.Parse(roomCode, out var error, portOverride);
        if (parsed is null)
        {
            _SetState(LinkState.Error, error ?? "房间码无效");
            return false;
        }

        HostPort = parsed.Port;

        try
        {
            // 同上：先清理上一轮会话，避免内核监听端口被占用。
            // 必须在改变状态之前判断，否则条件恒为真。
            if (CurrentRoomCode is not null || _core.IsRunning)
            {
                Logger.Info("[联机] 加入新房间前清理上一轮会话");
                CleanupInternal();
                await Task.Delay(300, ct).ConfigureAwait(false);
            }

            _SetState(LinkState.Joining, "正在加入房间");

            var version = await EasyTierCore.EnsureInstalledAsync(null, ct).ConfigureAwait(false);
            await _core.StartAsync(version, parsed, false, DisplayName, parsed.Port, ct).ConfigureAwait(false);

            IsHost = false;
            CurrentRoomCode = parsed.FullCode;

            _SetState(LinkState.Joining, "等待虚拟网络就绪");
            var ready = await _WaitForNetworkAsync(TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
            if (!ready)
            {
                CleanupInternal();
                _SetState(LinkState.Error,
                    "未能连接到房间。请确认房主仍在线、房间码正确，且双方网络可以访问中继服务器。");
                return false;
            }

            var forwardPort = await _core.AddPortForwardAsync(RoomCode.HostIp, parsed.Port, ct)
                .ConfigureAwait(false);

            if (forwardPort <= 0)
            {
                CleanupInternal();
                _SetState(LinkState.Error,
                    "已连上房间，但建立端口转发失败，游戏仍无法进入。请退出房间后重试，或查看日志中的「端口转发」条目。");
                return false;
            }

            JoinerLocalPort = forwardPort;

            // 记录当前端口与房间码，供转发自检重建、内核重启自动重连使用
            _tunnelLocalPort = forwardPort;
            _joinedPort = parsed.Port;
            _joinedCode = parsed.FullCode;

            // EasyTier 的 port-forward 已经在 127.0.0.1:forwardPort 上监听，
            // 并把连接转发到虚拟网络内的房主。
            // 这里不能再叠一层 TcpForwarder 绑同一端口（会 bind 失败，
            // 表现为游戏端 Connection reset），直接广播该端口即可。

            // 关键步骤：把本地转发端口以「局域网世界」的名义广播给本机的 Minecraft。
            // 走 EasyTier 的端口转发模式时没有虚拟网卡，游戏的多人游戏列表
            // 只扫描真实网卡，因此搜不到对端世界；广播后即可直接出现在列表中。
            _localBroadcaster = new LocalBroadcaster();
            _localBroadcaster.Start($"LLCL 房间 · {parsed.Port}", forwardPort);

            // 探测房主的游戏端口是否真的能连上。
            // 虚拟网络通、但房主已关闭世界或换了端口时，
            // 游戏里只会显示一句「Connection reset」，用户无从判断原因。
            var reachable = await _ProbeTunnelAsync(forwardPort, TimeSpan.FromSeconds(6), ct)
                .ConfigureAwait(false);

            RoomHistory.Add(parsed.FullCode, parsed.Port, false, DisplayName);
            _StartPeerTimer();

            Status = Status with { TunnelReachable = reachable };

            if (reachable)
            {
                _SetState(LinkState.Connected,
                    $"已加入房间：{parsed.FullCode}，本地端口 {forwardPort}");
            }
            else
            {
                _SetState(LinkState.Connected,
                    $"已加入房间，但房主的游戏端口 {parsed.Port} 暂时连不上。" +
                    "请让房主确认已「对局域网开放」且没有关闭世界，然后重新加入房间。");
            }

            return true;
        }
        catch (Exception ex)
        {
            var friendly = FriendlyError.LogAndTranslate(ex, "加入房间失败");
            CleanupInternal();
            _SetState(LinkState.Error, friendly, ex);
            return false;
        }
    }

    /// <summary>
    /// 通过本地转发端口确认房主的游戏是否真的可进入。
    /// <para>
    /// 只测 TCP 能否连通是不够的：端口后面可能是别的服务，
    /// 连接能建立但 Minecraft 握手过不去，游戏里仍表现为 Connection reset。
    /// 因此这里按 Minecraft 协议做一次状态查询，只有收到合法的状态响应才算可达。
    /// </para>
    /// </summary>
    private static async Task<bool> _ProbeTunnelAsync(int port, TimeSpan timeout, CancellationToken ct)
    {
        var ok = await MinecraftPing.PingAsync(port, timeout, ct).ConfigureAwait(false);
        if (ok)
            Logger.Info($"连接自检：房主游戏端口 {port} 可达");
        else
            Logger.Warn($"连接自检：房主游戏端口 {port} 未响应 Minecraft 状态查询");

        return ok;
    }

    private async Task<bool> _WaitForNetworkAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.Now + timeout;
        while (DateTime.Now < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var peers = await _core.GetPeersAsync(ct).ConfigureAwait(false);
            if (peers.Any(p => p.Hostname.StartsWith("H|", StringComparison.Ordinal)))
            {
                _lastPeers = peers;
                OnPeersUpdated?.Invoke(peers);
                return true;
            }

            await Task.Delay(800, ct).ConfigureAwait(false);
        }

        return false;
    }

    #endregion

    #region 状态刷新

    /// <summary>轮询是否正在执行，用于防止上一轮未结束时重入。</summary>
    private int _peerPolling;

    private void _StartPeerTimer()
    {
        _peerTimer = new Timer(async _ =>
        {
            if (State != LinkState.Connected) return;

            // 单飞：定时器两秒触发一次，但一次查询可能因为 RPC 变慢而超过两秒。
            // 没有这个标记就会不断叠加并发查询，越积越多。
            if (Interlocked.Exchange(ref _peerPolling, 1) == 1) return;

            try
            {
                // 守护：内核进程可能已经退出（崩溃、被杀、系统休眠后回收）。
                // 之前的代码从不检查，内核一挂就变成「UI 显示已连接、游戏连不上」，
                // 而且永远不会自己恢复——这就是用户说的「莫名其妙掉线」。
                if (!_core.IsRunning)
                {
                    Logger.Warn("联机内核已退出，尝试重建会话");
                    HandleCoreLost();
                    return;
                }

                var peers = await _core.GetPeersAsync().ConfigureAwait(false);
                _lastPeers = peers;
                OnPeersUpdated?.Invoke(peers);
                _RefreshStatus(peers);

                // 路径变化检测：peer 的 IP + 连接代价构成一个「连通性指纹」。
                // P2P 与中继之间切换时这个指纹会变（代价从 Direct 变 Relay 或反之），
                // 而切换的一瞬间端口转发链路通常已经失效。
                // 之前固定每 30 秒才自检一次，意味着最长 30 秒窗口内连接是死的——
                // 玩家早就被踢出去了。改成指纹一变就立刻自检。
                var signature = string.Join("|", peers
                    .Where(p => !string.IsNullOrWhiteSpace(p.Ipv4))
                    .OrderBy(p => p.Ipv4, StringComparer.Ordinal)
                    .Select(p => $"{p.Ipv4}:{_ClassifyCost(p)}"));

                if (signature != _lastPeerSignature)
                {
                    _lastPeerSignature = signature;
                    _probeDue = true;
                }

                // 除了路径变化，还保留一个心跳自检兜底：
                // 中继静默断流时指纹可能不变，但链路已经不通。
                if (!_probeDue &&
                    Environment.TickCount64 - _lastProbeTick >= 10_000)
                {
                    _probeDue = true;
                }

                if (_probeDue)
                {
                    _probeDue = false;
                    _lastProbeTick = Environment.TickCount64;
                    await _CheckTunnelAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"刷新成员状态失败: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _peerPolling, 0);
            }
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
    }

    /// <summary>上一次的连通性指纹（peer IP + 连接代价），用于发现路径切换。</summary>
    private string _lastPeerSignature = string.Empty;

    /// <summary>是否需要在下一轮立刻自检。</summary>
    private volatile bool _probeDue;

    /// <summary>上一次自检的时间戳（Environment.TickCount64）。</summary>
    private long _lastProbeTick;

    /// <summary>当前转发用的本地端口（加入方有效）。</summary>
    private int _tunnelLocalPort;

    /// <summary>连续重建失败次数，用于退避。</summary>
    private int _rebuildFailures;

    /// <summary>上一次尝试重建的时间戳。</summary>
    private long _lastRebuildTick;

    /// <summary>
    /// 定期检查端口转发是否仍然可用；失效则重建并更新状态。
    /// </summary>
    private async Task _CheckTunnelAsync()
    {
        if (IsHost || _tunnelLocalPort <= 0) return;
        if (State != LinkState.Connected) return;

        // 退避：连续重建失败时降低频率，避免房主关掉世界后
        // 我们每 10 秒就重建一次、刷一堆日志和无意义的 RPC。
        if (_rebuildFailures > 0 &&
            Environment.TickCount64 - _lastRebuildTick < 15_000)
            return;

        try
        {
            var alive = await _ProbeTunnelAsync(_tunnelLocalPort, TimeSpan.FromSeconds(4), CancellationToken.None)
                .ConfigureAwait(false);

            if (alive)
            {
                _rebuildFailures = 0;
                if (Status.TunnelReachable != true)
                {
                    Status = Status with { TunnelReachable = true };
                    try { OnStatusUpdated?.Invoke(Status); } catch { }
                }
                return;
            }

            Logger.Warn($"转发端口 {_tunnelLocalPort} 已失联，尝试重建");

            // 重建：先向内核申请新转发
            var newPort = await _core.AddPortForwardAsync(RoomCode.HostIp, _joinedPort, CancellationToken.None)
                .ConfigureAwait(false);

            _lastRebuildTick = Environment.TickCount64;

            if (newPort <= 0)
            {
                _rebuildFailures++;
                Status = Status with { TunnelReachable = false };
                try { OnStatusUpdated?.Invoke(Status); } catch { }
                Logger.Warn($"重建端口转发失败（连续 {_rebuildFailures} 次），联机可能已中断");
                return;
            }

            // 必须验证新端口真的能用，再对外宣称已恢复。
            // 之前拿到端口就直接置 TunnelReachable = true，
            // 新规则可能根本没生效，界面却显示「正常」，
            // 玩家接着进游戏还是连不上。
            var verified = await _ProbeTunnelAsync(newPort, TimeSpan.FromSeconds(4), CancellationToken.None)
                .ConfigureAwait(false);

            if (!verified)
            {
                _rebuildFailures++;
                _lastRebuildTick = Environment.TickCount64;

                // 新端口不通就把旧规则也收掉，避免转发规则在核心里越积越多
                _core.RemovePortForward(RoomCode.HostIp, _joinedPort, newPort);

                Status = Status with { TunnelReachable = false };
                try { OnStatusUpdated?.Invoke(Status); } catch { }
                Logger.Warn($"重建后的端口 {newPort} 仍不可达（连续 {_rebuildFailures} 次）");
                return;
            }

            // 旧的转发规则要显式移除。
            // EasyTier 的 port-forward 只增不减，反复重建会在核心里累积一堆死端口。
            _core.RemovePortForward(RoomCode.HostIp, _joinedPort, _tunnelLocalPort);

            _rebuildFailures = 0;
            _tunnelLocalPort = newPort;
            JoinerLocalPort = newPort;

            // 重新广播，让游戏的多人列表指向新端口
            try
            {
                _localBroadcaster?.Stop();
                _localBroadcaster = new LocalBroadcaster();
                _localBroadcaster.Start($"LLCL 房间 · {_joinedPort}", newPort);
            }
            catch (Exception ex)
            {
                Logger.Warn($"重新广播局域网世界失败: {ex.Message}");
            }

            Status = Status with { TunnelReachable = true };
            try { OnStatusUpdated?.Invoke(Status); } catch { }
            Logger.Info($"端口转发已重建并验证可用：{newPort}");
        }
        catch (Exception ex)
        {
            Logger.Debug($"转发自检失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 内核意外退出后的处理：更新状态并尝试自动重建。
    /// </summary>
    private void HandleCoreLost()
    {
        // 防止事件与定时器守护同时触发，重复重建
        if (Interlocked.Exchange(ref _recovering, 1) == 1) return;

        // 记录本次重连的身份：房间码与是否房主。
        // 1.5 秒的延迟里用户完全可能已经点了「离开」，
        // 那时 IsHost / CurrentRoomCode 都被 CleanupInternal 清空，
        // 若无条件继续重建，会拉起刚被杀掉的内核、甚至拿空房间码去加入，
        // 弹一句「房间码无效」——这正是「崩溃后点离开，房间又自己回来了」。
        var wasHost = IsHost;

        // 房主也要留住房间码：重连时沿用同一个网络名与密钥，
        // 否则好友手里的房间码会立刻失效，全员被踢。
        var roomCode = wasHost ? CurrentRoomCode : _joinedCode;

        _SetState(LinkState.Error, "联机内核已退出，正在尝试重连…");
        _ = Task.Run(async () =>
        {
            try
            {
                // 给内核一点时间被系统完全回收
                await Task.Delay(1500).ConfigureAwait(false);

                // 延迟结束后重新校验，任何一条不满足就放弃自动重连
                if (_disposed || State is LinkState.Idle or LinkState.Leaving)
                {
                    Logger.Info("用户已离开房间，取消自动重连");
                    return;
                }

                if (!wasHost && string.IsNullOrWhiteSpace(roomCode))
                {
                    Logger.Warn("没有可用的房间码，取消自动重连");
                    return;
                }

                bool ok;
                if (wasHost)
                {
                    // 尽量复用原房间码；解析失败（房间码结构变了/为空）才新建
                    var reuse = string.IsNullOrWhiteSpace(roomCode)
                        ? null
                        : RoomCode.Parse(roomCode, out _);

                    ok = await CreateRoomCoreAsync(DisplayName, _joinedPort, reuse, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                else
                {
                    ok = await JoinRoomAsync(roomCode!, DisplayName, null, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                Logger.Info(ok ? "联机会话已自动重建" : "联机会话自动重建失败");
            }
            catch (Exception ex)
            {
                Logger.Warn($"自动重建联机会话失败: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _recovering, 0);
            }
        });
    }

    /// <summary>重连进行中标记，避免事件与定时器重复触发。</summary>
    private int _recovering;

    /// <summary>强制刷新一次状态（界面可手动调用）。</summary>
    public async Task RefreshStatusAsync()
    {
        if (State != LinkState.Connected) return;
        var peers = await _core.GetPeersAsync().ConfigureAwait(false);
        _lastPeers = peers;
        OnPeersUpdated?.Invoke(peers);
        _RefreshStatus(peers);
    }

    private void _RefreshStatus(List<PeerInfo> peers)
    {
        // peer 列表里包含本节点自己（cost 为 Local），
        // 直接拿它判断连接方式会把房主永远显示成「局域网直连」。
        var self = peers.FirstOrDefault(p => _ClassifyCost(p) == RelayStatus.Local);
        var host = peers.FirstOrDefault(p => p.IsHost);

        // 加入方关心的是「我到房主怎么连的」；
        // 房主则是「其他人到我怎么连的」，取其中最优的一条代表整体状态。
        PeerInfo? reference;
        if (IsHost)
        {
            reference = peers
                .Where(p => !ReferenceEquals(p, self) && !p.IsHost)
                .OrderBy(p => _CostRank(_ClassifyCost(p)))
                .FirstOrDefault();
        }
        else
        {
            reference = host ?? peers.FirstOrDefault(p => !ReferenceEquals(p, self));
        }

        var players = peers.Select(p => p.DisplayName).Where(n => n.Length > 0).ToList();

        var ping = reference is not null ? _ParsePing(reference.Ping) : 0.0;

        var relayState = reference is not null
            ? _ClassifyCost(reference)
            : RelayStatus.Local; // 房主独自在线时就是这么个状态

        var relayNode = LauncherConfig.Current.EasyTierRelay;

        var status = new LinkStatus
        {
            State = State,
            IsHost = IsHost,
            RoomCode = CurrentRoomCode,
            // 自己的虚拟地址：房主固定在房间码里，加入方按机器派生。
            // 修复前加入方不带 --ipv4，这里取到的是空值。
            VirtualIp = IsHost
                ? RoomCode.HostIp
                : string.IsNullOrWhiteSpace(self?.Ipv4) ? null : self.Ipv4,
            LocalVirtualIp = string.IsNullOrWhiteSpace(self?.Ipv4) ? null : self.Ipv4,
            Relay = relayNode,
            RelayState = relayState,
            Ping = ping,
            OnlineCount = players.Count == 0 ? (IsHost ? 1 : 0) : players.Count,
            LocalPort = JoinerLocalPort,
            Players = players,

            // 保留上一次的转发自检结果。
            // 这里每次都会重建整个 Status，之前没带上 TunnelReachable，
            // 于是自检一旦设为 false，下一轮（2 秒后）就被冲回 null，
            // UI 上的「连不上」提示永远是闪一下就消失、或者根本不出现。
            TunnelReachable = Status.TunnelReachable
        };

        Status = status;
        try { OnStatusUpdated?.Invoke(status); } catch { }
    }

    private static RelayStatus _ClassifyCost(PeerInfo peer)
    {
        var cost = peer.Cost ?? string.Empty;
        if (cost.Contains("local", StringComparison.OrdinalIgnoreCase)) return RelayStatus.Local;
        if (cost.Contains("relay", StringComparison.OrdinalIgnoreCase)) return RelayStatus.Relay;
        if (cost.Contains("p2p", StringComparison.OrdinalIgnoreCase)) return RelayStatus.Direct;
        return RelayStatus.Unknown;
    }

    /// <summary>连接方式的优劣排序，越小越好。</summary>
    private static int _CostRank(RelayStatus status) => status switch
    {
        RelayStatus.Direct => 0,
        RelayStatus.Relay => 1,
        RelayStatus.Local => 2,
        RelayStatus.Unknown => 3,
        _ => 4
    };

    private static double _ParsePing(string? ping) =>
        double.TryParse(ping?.Replace("%", string.Empty), out var value) ? value : 0;

    #endregion

    #region 离开 / 清理

    public async Task LeaveAsync()
    {
        _SetState(LinkState.Leaving, "正在离开房间");
        CleanupInternal();
        await Task.Delay(200).ConfigureAwait(false);
        _SetState(LinkState.Idle, "已离开房间");
    }

    private void CleanupInternal()
    {
        _peerTimer?.Dispose();
        _peerTimer = null;
        _broadcaster?.Stop();
        _broadcaster = null;
        _localBroadcaster?.Stop();
        _localBroadcaster = null;
        _core.Stop();
        _lastPeers = [];
        JoinerLocalPort = null;
        CurrentRoomCode = null;
        IsHost = false;

        // 转发端口与重连标记一并复位，否则下一次加入会沿用上一个房间的状态
        _tunnelLocalPort = 0;
        _lastPeerSignature = string.Empty;
        _probeDue = false;
        _lastProbeTick = 0;
        _rebuildFailures = 0;
        _lastRebuildTick = 0;
        Interlocked.Exchange(ref _recovering, 0);

        Status = new LinkStatus { State = LinkState.Idle };
    }

    private void _SetState(LinkState state, string? message = null, Exception? ex = null)
    {
        State = state;
        Logger.Info($"[联机] {state}: {message ?? string.Empty}");

        // 有异常时统一翻译成中文
        var friendly = ex is null ? message : FriendlyError.ToText(ex);
        if (ex is not null && message is not null && friendly is not null && !friendly.Contains(message))
            friendly = message + "\n" + friendly;

        var args = new LinkEventArgs
        {
            State = state,
            Message = message,
            Exception = ex,
            FriendlyMessage = friendly
        };

        Status = Status with { State = state };
        try { OnStateChanged?.Invoke(args); } catch { }
        try { OnStatusUpdated?.Invoke(Status); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        CleanupInternal();
        _scanner?.Dispose();
        _core.Dispose();
        await Task.CompletedTask;
    }

    #endregion
}

/// <summary>简单 TCP 端口转发（加入方本地直连使用）。</summary>
public sealed class TcpForwarder : IDisposable
{
    private readonly int _localPort;
    private readonly string _remoteHost;
    private readonly int _remotePort;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public TcpForwarder(int localPort, string remoteHost, int remotePort)
    {
        _localPort = localPort;
        _remoteHost = remoteHost;
        _remotePort = remotePort;
    }

    public void Start()
    {
        try
        {
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, _localPort);
            _listener.Start();
            _ = Task.Run(() => _AcceptLoopAsync(_cts.Token));
            Logger.Info($"本地转发 {_localPort} -> {_remoteHost}:{_remotePort}");
        }
        catch (SocketException ex)
        {
            // 端口占用等异常转成中文，不向上抛
            Logger.Warn($"本地端口转发启动失败：{FriendlyError.ToText(ex)}");
            _listener = null;
        }
    }

    private async Task _AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => _PipeAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) { Logger.Warn($"转发接受连接失败: {ex.Message}"); }
        }
    }

    private async Task _PipeAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using var remote = new TcpClient();
            await remote.ConnectAsync(_remoteHost, _remotePort, ct).ConfigureAwait(false);

            using var _ = client;
            client.NoDelay = true;
            remote.NoDelay = true;

            await using var a = client.GetStream();
            await using var b = remote.GetStream();

            var t1 = _CopyAsync(a, b, ct);
            var t2 = _CopyAsync(b, a, ct);
            await Task.WhenAny(t1, t2).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Debug($"转发连接失败: {ex.Message}");
        }
        finally
        {
            try { client.Close(); } catch { }
        }
    }

    private static async Task _CopyAsync(Stream src, Stream dst, CancellationToken ct)
    {
        try { await src.CopyToAsync(dst, ct).ConfigureAwait(false); } catch { }
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _listener = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}



