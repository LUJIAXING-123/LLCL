using LLCL.Core;
using LLCL.Core.Net;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>
/// 下载任务的进度上报。
/// <para>
/// 装原版 / 装整合包 / 装加载器这些流程会自己新建 FileDownloader，
/// 队列拿不到它们的统计，只能靠流程内部调用 ReportProgress。
/// 曾经因为改用 AsyncLocal 前删掉了静态 Active 兜底，导致这些任务的
/// 进度恒为 0——界面上就是「没有进度条」。这里把归属规则钉住。
/// </para>
/// </summary>
public class DownloadProgressTests
{
    [Fact]
    public async Task 任务内部上报的进度会落到该任务上()
    {
        Paths.ResolveWritableRoot();

        var observed = new List<(double Ratio, string? Step)>();

        void Handler(DownloadTask t)
        {
            if (t.Title != "进度归属测试") return;
            observed.Add((t.Ratio, t.CurrentFile));
        }

        DownloadQueue.ProgressUpdated += Handler;

        try
        {
            await DownloadQueue.RunAsync("进度归属测试", DownloadTaskKind.Other,
                async (_, ct) =>
                {
                    // 模拟「内部自建下载器」的流程：直接上报进度
                    DownloadQueue.ReportProgress("下载一半", 0.5);
                    await Task.Delay(50, ct);
                }, default);
        }
        finally
        {
            DownloadQueue.ProgressUpdated -= Handler;
        }

        // 完成后 Ratio 会被置 1，所以要看运行过程中是否真的收到了 0.5
        Assert.Contains(observed, o => Math.Abs(o.Ratio - 0.5) < 0.001);
        Assert.Contains(observed, o => o.Step == "下载一半");

        DownloadQueue.PruneFinished();
    }

    [Fact]
    public async Task 任务结束后归属被清空不再接收外部上报()
    {
        Paths.ResolveWritableRoot();

        await DownloadQueue.RunAsync("归属清理测试", DownloadTaskKind.Other,
            async (_, ct) => await Task.Delay(30, ct), default);

        var before = DownloadQueue.Tasks.First(t => t.Title == "归属清理测试").Ratio;

        // 任务已结束，此时再上报不应影响任何任务
        DownloadQueue.ReportProgress("迟到的上报", 0.99);

        var after = DownloadQueue.Tasks.First(t => t.Title == "归属清理测试").Ratio;
        Assert.Equal(before, after);

        DownloadQueue.PruneFinished();
    }

    [Fact]
    public void 没有任务上下文时上报是空操作()
    {
        // 不应抛异常，也不应影响任何任务
        DownloadQueue.ReportProgress("无上下文", 0.5);
    }

    [Fact]
    public async Task 从其它线程上报也能落到唯一运行的任务上()
    {
        Paths.ResolveWritableRoot();

        // 这是真实场景：内部安装流程把 progress.Report 挂在下载器的 Progress 事件上，
        // 而那个事件在下载器内部 Task.Run 起的线程上触发——那条线程不继承
        // 队列任务的 ExecutionContext，AsyncLocal 读到 null。
        // 没有兜底的话上报会被静默丢弃，进度条只剩阶段锚点（看起来是假进度）、
        // 速度也永远不更新。
        var observed = new List<double>();

        void Handler(DownloadTask t)
        {
            if (t.Title != "跨线程上报测试") return;
            observed.Add(t.Ratio);
        }

        DownloadQueue.ProgressUpdated += Handler;

        try
        {
            await DownloadQueue.RunAsync("跨线程上报测试", DownloadTaskKind.Other,
                async (_, ct) =>
                {
                    // 刻意切到别的线程再上报
                    await Task.Run(() => DownloadQueue.ReportProgress("后台线程", 0.42), ct);
                    await Task.Delay(30, ct);
                }, default);
        }
        finally
        {
            DownloadQueue.ProgressUpdated -= Handler;
        }

        Assert.Contains(observed, r => Math.Abs(r - 0.42) < 0.001);

        DownloadQueue.PruneFinished();
    }
}
