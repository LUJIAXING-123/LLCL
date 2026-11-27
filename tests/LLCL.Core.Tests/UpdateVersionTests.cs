using LLCL.Core.Update;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>版本比较。自动更新靠它判断「有没有新版本」，错判会导致反复提示或漏更新。</summary>
public class UpdateVersionTests
{
    [Theory]
    // 补丁号
    [InlineData("0.1.4-beta.1", "0.1.3-beta.1", true)]
    [InlineData("0.1.3-beta.2", "0.1.3-beta.1", true)]
    [InlineData("0.1.3-beta.1", "0.1.3-beta.1", false)]
    [InlineData("0.1.3-beta.1", "0.1.3-beta.2", false)]
    // 次版本 / 主版本优先于阶段
    [InlineData("0.2.0-dev.1", "0.1.9-release", true)]
    [InlineData("1.0.0-dev.1", "0.9.9-release", true)]
    // 同主体下阶段递进
    [InlineData("0.1.3-release", "0.1.3-beta.9", true)]
    [InlineData("0.1.3-rc.1", "0.1.3-beta.9", true)]
    [InlineData("0.1.3-preview.1", "0.1.3-beta.9", true)]
    [InlineData("0.1.3-beta.1", "0.1.3-dev.9", true)]
    // 前缀 v 要能忽略
    [InlineData("v0.1.4-beta.1", "0.1.3-beta.1", true)]
    public void IsNewer_比较结果正确(string remote, string current, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsNewer(remote, current));
    }

    [Fact]
    public void IsNewer_缺段不抛异常()
    {
        // 远端数据格式异常时不应崩溃，按缺失段为 0 处理
        Assert.False(UpdateService.IsNewer("0.1", "0.1.3-beta.1"));
        Assert.True(UpdateService.IsNewer("0.2", "0.1.3-beta.1"));
    }
}
