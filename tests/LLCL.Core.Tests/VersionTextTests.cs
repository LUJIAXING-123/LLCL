using LLCL.Core.Minecraft;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>
/// 模组版本号比较。
/// 模组版本格式极不统一，这里只保证「常见的几种能得到正确顺序」，
/// 以及「判断不了时返回 null 而不是瞎猜」。
/// </summary>
public class VersionTextTests
{
    [Theory]
    [InlineData("1.2.3", "1.2.2", 1)]
    [InlineData("1.10.0", "1.9.1", 1)]        // 数字段按数值比，不按字符串
    [InlineData("2.0", "2.0.1", -1)]
    [InlineData("1.20.1-3.4.3.3", "1.20.1-3.4.3.2", 1)]
    [InlineData("1.2.0", "1.2", 0)]           // 末尾 0 段视为相同
    [InlineData("v1.2.3", "1.2.3", 0)]        // v 前缀忽略
    [InlineData("1.0.0-beta", "1.0.0", -1)]   // 预发布比正式版低
    public void 常见版本格式能正确比较(string left, string right, int expectedSign)
    {
        var result = VersionText.Compare(left, right);

        Assert.NotNull(result);
        Assert.Equal(expectedSign, Math.Sign(result!.Value));
    }

    [Theory]
    [InlineData(null, "1.0")]
    [InlineData("1.0", null)]
    [InlineData("", "1.0")]
    [InlineData("abc", "")]
    public void 无法比较时返回空(string? left, string? right)
    {
        Assert.Null(VersionText.Compare(left, right));
    }

    [Fact]
    public void 较长的版本号不因为缺段被判小()
    {
        // 1.2.3 比 1.2 多一位，应更大
        Assert.True(VersionText.Compare("1.2.3", "1.2") > 0);
    }

    [Fact]
    public void 平台版本更旧时不提示更新()
    {
        // 用户手动装了 2.0，而平台适配当前游戏版本的最新是 1.9
        var mod = new ModEntry { FileName = "mod-2.0.jar", Version = "2.0" };
        var latest = new LLCL.Core.Resources.ResourceFile
        {
            FileName = "mod-1.9.jar",
            VersionName = "1.9"
        };

        Assert.False(ModUpdateService.HasUpdate(mod, latest));
    }

    [Fact]
    public void 平台版本更新时提示更新()
    {
        var mod = new ModEntry { FileName = "mod-1.9.jar", Version = "1.9" };
        var latest = new LLCL.Core.Resources.ResourceFile
        {
            FileName = "mod-2.0.jar",
            VersionName = "2.0"
        };

        Assert.True(ModUpdateService.HasUpdate(mod, latest));
    }

    [Fact]
    public void 文件名相同视为同一个构建()
    {
        var mod = new ModEntry { FileName = "mod-1.0.jar", Version = "1.0" };
        var latest = new LLCL.Core.Resources.ResourceFile
        {
            FileName = "mod-1.0.jar",
            VersionName = "1.0"
        };

        Assert.False(ModUpdateService.HasUpdate(mod, latest));
    }

    [Fact]
    public void 已禁用状态的残留后缀也能识别为同一文件()
    {
        // 本地是禁用状态（.jar.disabled），平台同名文件不应判为更新
        var mod = new ModEntry { FileName = "mod-1.0.jar.disabled", Version = "1.0" };
        var latest = new LLCL.Core.Resources.ResourceFile
        {
            FileName = "mod-1.0.jar",
            VersionName = "1.0"
        };

        Assert.False(ModUpdateService.HasUpdate(mod, latest));
    }

    [Fact]
    public void 版本号缺失时按文件名判断()
    {
        // 版本号是 ${file.jarVersion} 这类占位符时解析出来是空
        var mod = new ModEntry { FileName = "mod-old.jar", Version = "" };
        var latest = new LLCL.Core.Resources.ResourceFile
        {
            FileName = "mod-new.jar",
            VersionName = "1.1"
        };

        Assert.True(ModUpdateService.HasUpdate(mod, latest));
    }
}
