using System.Collections.Concurrent;

namespace LLCL.Core.Net;

/// <summary>下载任务类型，用于界面分组展示。</summary>
public enum DownloadTaskKind
{
    Vanilla,
    Loader,
    Resource,
    Other
}

/// <summary>一个下载队列任务。</summary>
public sealed class DownloadTask
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public DownloadTaskKind Kind { get; set; } = DownloadTaskKind.Other;
    public DownloadState State { get; internal set; } = DownloadState.Idle;
    public double Ratio { get; internal set; }
    public long DownloadedBytes { get; internal set; }
    public long TotalBytes { get; internal set; }
    public long SpeedBytesPerSecond { get; internal set; }
    public string? CurrentFile { get; internal set; }
    public string? ErrorMessage { get; internal set; }

    /// <summary>
    /// 是否处于「不确定进度」状态。
    /// 运行安装器这类阶段没有可量化的比例，界面应显示滚动条而不是固定百分比。
    /// </summary>
    public bool IsIndeterminate { get; internal set; }

    public DateTime StartedAt { get; } = DateTime.Now;

    /// <summary>
    /// 该任务安装到的游戏版本 ID。
    /// 取消时据此清理整个版本目录，避免留下半成品。
    /// </summary>
    public string? TargetVersion { get; set; }

    internal CancellationTokenSource? Cts { get; set; }
    internal FileDownloader? Downloader { get; set; }
    internal Task? Runner { get; set; }

    /// <summary>进度文本，如 "12.3 MB / 45.6 MB · 1.2 MB/s"。</summary>
    public string ProgressText
    {
        get
        {
            if (State == DownloadState.Paused) return "已暂停";
            if (State == DownloadState.Completed) return "已完成";
            if (State == DownloadState.Failed) return ErrorMessage ?? "下载失败";
            if (State == DownloadState.Canceled) return "已取消";
            if (State == DownloadState.Idle) return "等待中";

            // 不确定进度阶段（例如运行安装器）直接显示阶段提示，
            // 这时没有字节数可报，显示「已下载 0 B」反而像卡住了。
            if (IsIndeterminate && !string.IsNullOrWhiteSpace(CurrentFile))
                return CurrentFile!;

            var done = FormatSize(DownloadedBytes);

            // 总大小未知时不要显示“未知”，只展示已下载量与速度
            if (TotalBytes <= 0)
            {
                var speedOnly = FileDownloader.FormatSpeed(SpeedBytesPerSecond);
                return speedOnly == "—" ? $"已下载 {done}" : $"已下载 {done} · {speedOnly}";
            }

            var total = FormatSize(TotalBytes);
            var speed = FileDownloader.FormatSpeed(SpeedBytesPerSecond);
            return $"{done} / {total} · {speed}";
        }
    }

    public string StateText => State switch
    {
        DownloadState.Idle => "等待中",
        DownloadState.Running => "下载中",
        DownloadState.Paused => "已暂停",
        DownloadState.Completed => "已完成",
        DownloadState.Failed => "失败",
        DownloadState.Canceled => "已取消",
        _ => "未知"
    };

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";

        var kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        var mb = kb / 1024;
        if (mb < 1024) return $"{mb:F1} MB";
        return $"{mb / 1024:F2} GB";
    }
}

/// <summary>
/// 全局下载队列：串行执行任务，支持暂停 / 继续 / 取消与状态广播。
/// </summary>
public static class DownloadQueue
{
    private static readonly List<DownloadTask> _tasks = [];
    private static readonly SemaphoreSlim _runnerGate = new(3, 3);
    private static readonly object _lock = new();

    /// <summary>
    /// 当前正在执行的任务。
    /// <para>
    /// 装原版、装整合包、装加载器这些流程会在内部另建 FileDownloader，
    /// 那些下载器的进度不会经过队列自己的实例。用 AsyncLocal 把
    /// 「这条异步流属于哪个任务」记住，内部流程调用 <see cref="ReportProgress"/>
    /// 时就能落到正确的任务卡上，而不是靠一个全局静态字段猜。
    /// </para>
    /// </summary>
    private static readonly System.Threading.AsyncLocal<DownloadTask?> CurrentTask = new();

    /// <summary>
    /// 把一个「流程内部自建」的下载器绑到当前任务上。
    /// <para>
    /// 装原版、装整合包、装加载器、下资源这些流程都会自己 new FileDownloader，
    /// 队列无从知晓它们的字节数与速度，导致任务卡上速度一直显示「—」、
    /// 进度也只能靠流程个别上报的阶段比例（看起来像假进度）。
    /// </para>
    /// <para>
    /// 这里在下载器启动时自动挂上进度转发：把真实字节数、总大小、速度、
    /// 当前文件写回任务。<b>不覆盖 Ratio</b>——比例仍由流程通过
    /// <see cref="ReportProgress"/> 按阶段映射，避免两套比例互相打架。
    /// </para>
    /// </summary>
    public static void BindInnerDownloader(FileDownloader downloader)
    {
        var task = CurrentTask.Value;
        if (task is null) return;

        // 队列自己持有的那个下载器已经在上面的 Progress 处理器里接过了
        if (ReferenceEquals(task.Downloader, downloader)) return;

        downloader.Progress += (_, e) =>
        {
            task.DownloadedBytes = e.DownloadedBytes;
            task.TotalBytes = e.TotalBytes;
            task.SpeedBytesPerSecond = e.SpeedBytesPerSecond;

            if (!string.IsNullOrEmpty(e.CurrentFile))
                task.CurrentFile = Path.GetFileName(e.CurrentFile);

            // 比例交给流程上报（它会映射到当前阶段区间）；
            // 这里只在流程还没报过任何比例时，退而用这一批的字节完成度，
            // 否则进度条会完全不动。
            if (task.Ratio <= 0 && e.TotalBytes > 0)
                task.Ratio = Math.Clamp(e.Ratio, 0, 1);

            _NotifyProgress(task);
        };
    }

    /// <summary>
    /// 上报当前任务的进度。供内部自建下载器的流程调用。
    /// 不在任何任务上下文中时静默忽略。
    /// </summary>
    public static void ReportProgress(string? step, double ratio)
    {
        var task = CurrentTask.Value ?? _SingleRunningTask();
        if (task is null) return;

        if (ratio >= 0) task.Ratio = Math.Clamp(ratio, 0, 1);
        if (!string.IsNullOrWhiteSpace(step)) task.CurrentFile = step;

        _NotifyProgress(task);
    }

    /// <summary>
    /// 兜底：找不到归属时，若恰好只有一个任务在跑就用它。
    /// <para>
    /// 为什么需要这个兜底：内部安装流程会把 <c>progress.Report</c> 挂在自己下载器的
    /// Progress 事件上，而那个事件是在下载器内部用 Task.Run 起的线程上触发的——
    /// 那条线程不继承队列任务的 ExecutionContext，AsyncLocal 读到的是 null。
    /// 没有兜底的话，上报会被静默丢弃，进度条只剩阶段锚点在跳（看起来就是假进度），
    /// 速度也永远不更新。
    /// </para>
    /// <para>
    /// 只在「只有一个运行中任务」时兜底：并行多任务时宁可丢弃，
    /// 也不能把 A 的进度写到 B 的任务卡上。
    /// </para>
    /// </summary>
    private static DownloadTask? _SingleRunningTask()
    {
        lock (_lock)
        {
            DownloadTask? found = null;
            var count = 0;

            foreach (var t in _tasks)
            {
                if (t.State != DownloadState.Running) continue;
                found = t;
                if (++count > 1) return null;
            }

            return count == 1 ? found : null;
        }
    }

    /// <summary>
    /// 队列是否处于暂停状态。
    /// <para>
    /// 安装整合包、补全版本文件这些流程会在内部自行创建 FileDownloader，
    /// 队列拿不到那些实例，只暂停自己持有的下载器等于什么也没停住。
    /// 所以暂停做成队列级：置位后所有下载器在传输循环里都会等待。
    /// 用简单的 volatile 布尔而不是事件对象，
    /// 避免多任务并行时 Set/Reset 互相覆盖导致状态错乱。
    /// </para>
    /// </summary>
    internal static volatile bool IsQueuePaused;

    /// <summary>任务列表变化（新增 / 移除 / 状态更新）。</summary>
    public static event Action? Changed;

    /// <summary>最近一次进度更新。</summary>
    public static event Action<DownloadTask>? ProgressUpdated;

    public static IReadOnlyList<DownloadTask> Tasks
    {
        get
        {
            lock (_lock) return _tasks.ToList();
        }
    }

    public static bool HasActiveTask
    {
        get
        {
            lock (_lock)
                return _tasks.Any(t => t.State is DownloadState.Running or DownloadState.Paused
                                       or DownloadState.Idle);
        }
    }

    /// <summary>
    /// 把一个下载操作入队并等待完成。
    /// </summary>
    /// <param name="title">任务标题，显示在界面上。</param>
    /// <param name="kind">任务类型。</param>
    /// <param name="work">实际下载逻辑，收到一个 <see cref="FileDownloader"/> 用于暂停控制。</param>
    /// <param name="ct">外部取消令牌。</param>
    public static async Task<DownloadState> RunAsync(string title, DownloadTaskKind kind,
        Func<FileDownloader, CancellationToken, Task> work, CancellationToken ct = default,
        string? targetVersion = null)
    {
        var task = new DownloadTask
        {
            Title = title,
            Kind = kind,
            State = DownloadState.Idle,
            TargetVersion = targetVersion
        };

        lock (_lock)
        {
            _tasks.Add(task);
        }

        _Notify(task);

        // 允许并行的任务数。此前是 1（完全串行），
        // 用户同时装整合包又要下模组时，后一个会一直排队到前一个结束，
        // 看起来像「多个任务不能并行下载」。限制到 3 个既能并行，
        // 又不至于把带宽摊薄到每个都很慢。
        var syncing = true;

        await _runnerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 进入实际下载前先校正全局暂停标志：
            // 只剩已完成/已取消的任务时，队列本身不该是暂停状态，
            // 否则本次新建的下载器会立刻卡在暂停等待里。
            lock (_lock) IsQueuePaused = _tasks.Any(t => t.State == DownloadState.Paused);

            var downloader = new FileDownloader();
            task.Downloader = downloader;

            var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            task.Cts = linked;
            task.State = DownloadState.Running;
            _Notify(task);

            // 让「当前任务」在异步流里可被取到。
            // 装原版、装整合包、装加载器这些流程都会自己 new 一个 FileDownloader，
            // 队列无从知晓它们的进度；之前靠静态的 FileDownloader.Active 兜底，
            // 并行时又拿错别人的统计。用 AsyncLocal 把归属关系固定下来：
            // 流程内部只要调 ReportProgress 或 FileDownloader 上报，都会落到正确的任务上。
            CurrentTask.Value = task;

            downloader.Progress += (_, e) =>
            {
                task.Ratio = e.Ratio;
                task.DownloadedBytes = e.DownloadedBytes;
                task.TotalBytes = e.TotalBytes;
                task.SpeedBytesPerSecond = e.SpeedBytesPerSecond;
                task.CurrentFile = e.CurrentFile;

                // 以下载器实际状态为准，避免 UI 与真实状态不一致
                var wasPaused = task.State == DownloadState.Paused;
                task.State = downloader.IsPaused ? DownloadState.Paused : DownloadState.Running;

                // 状态发生切换时才需要结构刷新，纯进度更新只发进度事件
                if (wasPaused != (task.State == DownloadState.Paused)) _Notify(task);
                else _NotifyProgress(task);
            };

            // 周期性同步：某些安装流程（如 VanillaInstaller / LoaderInstaller）
            // 内部自行创建 FileDownloader，不会把进度事件传到队列，
            // 因此这里主动读取下载器的实时统计，避免任务一直显示“未知”。
            var syncTask = Task.Run(async () =>
            {
                while (syncing && !linked.IsCancellationRequested)
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    if (!syncing) break;

                    // 只采样本任务自己的下载器。
                    // 之前会优先用静态的 FileDownloader.Active，那是「最后创建的下载器」，
                    // 并行跑多个任务时拿到的是别人的统计，进度条与速度就串台了。
                    var snapshot = downloader.Snapshot;
                    if (snapshot is null) continue;

                    task.Ratio = snapshot.Ratio;
                    task.DownloadedBytes = snapshot.DownloadedBytes;
                    task.TotalBytes = snapshot.TotalBytes;
                    task.SpeedBytesPerSecond = snapshot.SpeedBytesPerSecond;
                    task.CurrentFile = snapshot.CurrentFile;

                    // 这里不要再改 task.State。
                    // 之前按下载器状态回写 Running/Paused，会把 Pause() 刚设好的
                    // 暂停状态在 500ms 内又翻回运行，界面上看起来就像「暂停没反应」。
                    // 状态现在只由 Pause/Resume 与任务终态负责。

                    _NotifyProgress(task);
                }
            }, linked.Token);

            task.Runner = work(downloader, linked.Token);
            await task.Runner.ConfigureAwait(false);
            // 只有没被取消才算完成。
            // 用户点取消时，内部工作可能恰好已经执行完毕，
            // 若这里无条件写 Completed，界面会显示「已完成」而不是「已取消」，
            // 用户会以为取消没生效。
            if (linked.IsCancellationRequested || task.State == DownloadState.Canceled)
            {
                task.State = DownloadState.Canceled;
                task.SpeedBytesPerSecond = 0;
            }
            else
            {
                task.State = DownloadState.Completed;
                task.Ratio = 1;
                task.SpeedBytesPerSecond = 0;
            }
        }
        catch (OperationCanceledException)
        {
            // 用户主动取消不是错误，不要抛给调用方。
            // 之前这里 throw 之后，调用方按「失败」处理，
            // 界面上就会在正常取消后弹出一条「下载资源失败: A task was canceled.」。
            task.State = DownloadState.Canceled;
            task.ErrorMessage = null;
            task.SpeedBytesPerSecond = 0;
        }
        catch (Exception ex)
        {
            task.State = DownloadState.Failed;
            task.ErrorMessage = Link.FriendlyError.ToText(ex);
            task.SpeedBytesPerSecond = 0;
            throw;
        }
        finally
        {
            syncing = false;

            // 清掉归属标记，避免后续无关的异步流程把进度写到这个任务上
            CurrentTask.Value = null;

            // 被取消的任务不要再报「已完成」：上面的 try 分支可能已经走过，
            // 这里再兜一次，确保终态一定是 Canceled。
            if (task.Cts?.IsCancellationRequested == true && task.State == DownloadState.Completed)
                task.State = DownloadState.Canceled;

            task.Cts?.Dispose();
            task.Cts = null;

            // 只有确实没有别的任务处于暂停时才放开全局闸门。
            // 允许多任务并行后，这里如果无条件 Set，
            // 任何一个任务结束都会把其他正在暂停的任务一起放开。
            lock (_lock)
            {
                IsQueuePaused = _tasks.Any(t => t.State == DownloadState.Paused);
            }

            _runnerGate.Release();

            // 终态必须广播一次，否则界面会停留在“下载中”
            _Notify(task);
        }

        // 把终态返回给调用方。用户取消是正常结束、不抛异常，
        // 调用方需要据此判断该显示「已完成」还是「已取消」。
        return task.State;
    }

    /// <summary>
    /// 把正在运行的任务切换成「不确定进度」并显示给定提示；
    /// 传 null 表示恢复按实际比例显示。
    /// <para>
    /// 用于运行安装器这类没有可量化进度的阶段：进度条一直在动，
    /// 但比例长时间不变，界面看起来像卡住。
    /// </para>
    /// </summary>
    public static void SetIndeterminate(string? stageText)
    {
        List<DownloadTask> affected = [];

        lock (_lock)
        {
            foreach (var task in _tasks)
            {
                if (task.State != DownloadState.Running) continue;

                task.IsIndeterminate = stageText is not null;
                if (stageText is not null) task.CurrentFile = stageText;
                affected.Add(task);
            }
        }

        foreach (var task in affected) _Notify(task);
    }

    /// <summary>
    /// 进度更新通知：只触发 <see cref="ProgressUpdated"/>，不触发 <see cref="Changed"/>。
    /// 进度每 500ms 采样一次，若同时触发 Changed 会让界面反复重建列表而闪烁。
    /// </summary>
    private static void _NotifyProgress(DownloadTask task)
    {
        try { ProgressUpdated?.Invoke(task); } catch (Exception ex) { Logger.Warn($"下载进度通知失败: {ex.Message}"); }
    }

    /// <summary>
    /// 结构性变化通知（新增 / 移除 / 状态切换）：同时触发两个事件。
    /// </summary>
    private static void _Notify(DownloadTask task)
    {
        try { Changed?.Invoke(); } catch (Exception ex) { Logger.Warn($"下载队列通知失败: {ex.Message}"); }
        try { ProgressUpdated?.Invoke(task); } catch (Exception ex) { Logger.Warn($"下载进度通知失败: {ex.Message}"); }
    }

    /// <summary>暂停指定任务（或全部正在运行的任务）。</summary>
    public static void Pause(string? taskId = null)
    {
        List<DownloadTask> affected = [];

        lock (_lock)
        {
            foreach (var task in _tasks)
            {
                if (taskId is not null && task.Id != taskId) continue;
                if (task.State != DownloadState.Running) continue;

                task.Downloader?.Pause();
                task.State = DownloadState.Paused;
                affected.Add(task);
            }
        }

        // 只有「暂停全部」时才置全局暂停。
        // 之前无论暂停单个还是全部都置 IsQueuePaused = true，
        // 而 _WaitIfPausedAsync 对所有下载器生效，于是暂停任务 A
        // 会把同时在跑的 B、C 一起卡住，界面上却仍显示「下载中」。
        if (taskId is null)
        {
            lock (_lock) IsQueuePaused = true;
        }

        foreach (var task in affected) _Notify(task);
        if (affected.Count == 0) Changed?.Invoke();
    }

    /// <summary>继续指定任务（或全部已暂停的任务）。</summary>
    public static void Resume(string? taskId = null)
    {
        List<DownloadTask> affected = [];

        lock (_lock)
        {
            foreach (var task in _tasks)
            {
                if (taskId is not null && task.Id != taskId) continue;
                if (task.State != DownloadState.Paused) continue;

                task.Downloader?.Resume();
                task.State = DownloadState.Running;
                affected.Add(task);
            }
        }

        // 只要还有任务处于暂停，队列就保持暂停状态
        lock (_lock) IsQueuePaused = _tasks.Any(t => t.State == DownloadState.Paused);

        foreach (var task in affected) _Notify(task);
        if (affected.Count == 0) Changed?.Invoke();
    }

    /// <summary>取消指定任务（或全部未完成任务）。</summary>
    public static void Cancel(string? taskId = null)
    {
        List<DownloadTask> affected = [];

        lock (_lock)
        {
            foreach (var task in _tasks)
            {
                if (taskId is not null && task.Id != taskId) continue;
                if (task.State is DownloadState.Completed or DownloadState.Failed
                    or DownloadState.Canceled) continue;

                task.Downloader?.Cancel();
                try { task.Cts?.Cancel(); } catch { }
                affected.Add(task);
            }
        }

        foreach (var task in affected) _Notify(task);

        // 取消之后必须重算全局暂停标志。
        // 之前这里不重算：用户「暂停」再「取消」，IsQueuePaused 会一直停在 true，
        // 而整合包安装随后会新建一个独立下载器去补文件，
        // 那个下载器一进 _WaitIfPausedAsync 就永远等下去——
        // 表现就是「压缩包下完了却卡住，安装器根本不启动」。
        lock (_lock) IsQueuePaused = _tasks.Any(t => t.State == DownloadState.Paused);

        if (affected.Count == 0) Changed?.Invoke();
    }

    /// <summary>
    /// 取消单个任务并把它的记录从列表移除。
    /// <para>
    /// 只影响这一个任务：下载器在取消时已经清掉自己的 .part 临时文件，
    /// 不会动到同版本里其它已经下好的资源（例如模组、资源包）。
    /// </para>
    /// </summary>
    public static void CancelAndRemove(string taskId)
    {
        lock (_lock)
        {
            var target = _tasks.FirstOrDefault(t => t.Id == taskId);
            if (target is null) return;

            target.Downloader?.Cancel();
            try { target.Cts?.Cancel(); } catch { }
            _tasks.Remove(target);
        }

        Changed?.Invoke();
    }

    /// <summary>彻底删除某个版本的目录与相关缓存文件。</summary>
    private static void PurgeVersionDirectory(string versionId)
    {
        // 安全校验：versionId 为空时 Path.Combine 会得到 versions 根目录，
        // 直接删除会清掉所有版本，必须拦截。
        if (string.IsNullOrWhiteSpace(versionId) ||
            versionId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            versionId.Contains(Path.DirectorySeparatorChar) ||
            versionId.Contains(Path.AltDirectorySeparatorChar))
        {
            Logger.Warn($"拒绝清理版本目录：非法版本 ID「{versionId}」");
            return;
        }

        try
        {
            var versionDir = Path.Combine(Paths.VersionsDir, versionId);
            var fullDir = Path.GetFullPath(versionDir);
            var fullRoot = Path.GetFullPath(Paths.VersionsDir);

            // 目标必须在 versions 目录之内，且不能是 versions 本身
            if (!fullDir.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fullDir, fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                Logger.Warn($"拒绝清理版本目录：路径越界 {fullDir}");
                return;
            }

            if (Directory.Exists(versionDir))
            {
                Directory.Delete(versionDir, true);
                Logger.Info($"已删除版本目录: {versionDir}");
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"删除版本目录失败 {versionId}: {ex.Message}");
        }
    }

    /// <summary>移除已完成 / 失败 / 取消的任务记录。</summary>
    public static void PruneFinished()
    {
        lock (_lock)
        {
            _tasks.RemoveAll(t => t.State is DownloadState.Completed or DownloadState.Failed
                or DownloadState.Canceled);
        }

        Changed?.Invoke();
    }

    /// <summary>移除全部任务记录（不影响进行中的下载）。</summary>
    public static void Clear()
    {
        lock (_lock)
        {
            _tasks.Clear();
        }

        Changed?.Invoke();
    }
}







