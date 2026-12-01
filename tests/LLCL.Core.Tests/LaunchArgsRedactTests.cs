using LLCL.Core;
using LLCL.Core.Diagnostics;
using LLCL.Core.Net;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>
/// 启动参数里的凭据脱敏。
/// MC 的启动参数是 <c>--accessToken &lt;值&gt;</c> 空格分隔，
/// 而 Redact 早期只认 JSON 与 <c>k=v</c> 两种形式——
/// 外置登录（authlib-injector）的 token 不是 JWT，会原样落进日志并被打进诊断包。
/// </summary>
public class LaunchArgsRedactTests
{
    [Theory]
    [InlineData("--accessToken eyJhbGciOiJIUzI1NiJ9.eyJ4IjoxfQ.abc123def456")]
    [InlineData("--accessToken opaque-third-party-token")]
    [InlineData("--accessToken \"quoted token value\"")]
    [InlineData("--uuid 069a79f444e94726a5befca90e38aaf5")]
    [InlineData("--clientId abc123")]
    public void 启动参数里的凭据被脱敏(string line)
    {
        var result = DiagnosticsExporter.Redact(line);

        Assert.Contains("***", result);

        // 原始值不能再出现（按空格切出关键片段比对）
        var value = line.Split(' ', 2)[1].Trim('"');
        Assert.DoesNotContain(value, result);
    }

    [Fact]
    public void 不误伤普通启动参数()
    {
        const string line =
            "--username Steve --version 1.20.1 --gameDir C:\\Games --width 854 --height 480";

        var result = DiagnosticsExporter.Redact(line);

        Assert.Contains("--username Steve", result);
        Assert.Contains("--version 1.20.1", result);
        Assert.DoesNotContain("***", result);
    }

    [Fact]
    public void 完整命令行里多个凭据都能覆盖()
    {
        const string line =
            "--username Steve --uuid 069a79f4 --accessToken secret-token-123 --version 1.20.1";

        var result = DiagnosticsExporter.Redact(line);

        Assert.DoesNotContain("069a79f4", result);
        Assert.DoesNotContain("secret-token-123", result);
        Assert.Contains("--username Steve", result);
        Assert.Contains("--version 1.20.1", result);
    }
}

/// <summary>
/// 内部下载器绑定的作用域。
/// 不校验来源会让「边下载边启动游戏」时的文件补全进度串到下载任务卡上。
/// </summary>
public class DownloadScopeTests
{
    [Fact]
    public void 任务外的下载器不会被绑定()
    {
        Paths.ResolveWritableRoot();

        // 没有任务在跑时创建并绑定：应当静默忽略，不影响任何任务
        var stray = new FileDownloader();
        DownloadQueue.BindInnerDownloader(stray);

        Assert.DoesNotContain(DownloadQueue.Tasks, t => t.HasInnerProgress);
    }

    [Fact]
    public async Task 任务结束后作用域被清空()
    {
        Paths.ResolveWritableRoot();

        await DownloadQueue.RunAsync("作用域清理测试", DownloadTaskKind.Other,
            async (_, ct) => await Task.Delay(20, ct), default);

        // 任务已结束，此时再绑定新的下载器不应落到任何任务上
        var stray = new FileDownloader();
        DownloadQueue.BindInnerDownloader(stray);

        var task = DownloadQueue.Tasks.First(t => t.Title == "作用域清理测试");
        Assert.False(task.HasInnerProgress);

        DownloadQueue.PruneFinished();
    }
}
