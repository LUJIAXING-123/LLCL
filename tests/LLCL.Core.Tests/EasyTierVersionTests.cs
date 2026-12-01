using LLCL.Core.Link;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>
/// 内核版本排序。
/// 之前用字符串排序选择「已安装的最新内核」，导致 2.9.1 排在 2.10.0 前面，
/// 装了新版反而退回旧内核。
/// </summary>
public class EasyTierVersionTests
{
    [Theory]
    // 关键回归：字符串比较下 "2.9.1" > "2.10.0"
    [InlineData("2.10.0", "2.9.1")]
    [InlineData("2.9.10", "2.9.9")]
    [InlineData("3.0.0", "2.99.99")]
    [InlineData("2.6.4", "2.6.3")]
    public void 按版本号比较而不是字符串(string newer, string older)
    {
        Assert.True(string.CompareOrdinal(
            EasyTierCore.ParseVersionSafe(newer),
            EasyTierCore.ParseVersionSafe(older)) > 0);
    }

    [Fact]
    public void 排序结果取到真正最新的()
    {
        var installed = new[] { "2.9.1", "2.10.0", "2.6.4" };

        var latest = installed
            .OrderByDescending(EasyTierCore.ParseVersionSafe)
            .First();

        Assert.Equal("2.10.0", latest);
    }

    [Fact]
    public void 带前缀与后缀也能解析()
    {
        Assert.Equal(
            EasyTierCore.ParseVersionSafe("2.10.0"),
            EasyTierCore.ParseVersionSafe("v2.10.0"));
    }

    [Fact]
    public void 段数不足按零补齐()
    {
        // 2.6 与 2.6.0 应视为同一版本
        Assert.Equal(
            EasyTierCore.ParseVersionSafe("2.6.0"),
            EasyTierCore.ParseVersionSafe("2.6"));
    }
}
