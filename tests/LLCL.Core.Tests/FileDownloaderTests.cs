using LLCL.Core.Net;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>
/// 下载完整性相关的判定。
/// 这两块以前各出过一次数据损坏问题，用测试钉住。
/// </summary>
public class FileDownloaderTests
{
    [Theory]
    // 正常续传：.part 小于期望大小
    [InlineData(1000, 400, true)]
    // 大小未知：一律不续传（此前会把残缺 .part 当基点，拼出坏文件）
    [InlineData(0, 400, false)]
    [InlineData(-1, 400, false)]
    // .part 已超过期望大小：来自别的下载，丢弃
    [InlineData(1000, 1200, false)]
    // 已经完整：不需要续传
    [InlineData(1000, 1000, false)]
    // 没有 .part
    [InlineData(1000, 0, false)]
    public void 续传判定(long expectedSize, long existing, bool shouldResume)
    {
        Assert.Equal(shouldResume, FileDownloader.ShouldResume(expectedSize, existing));
    }
}
