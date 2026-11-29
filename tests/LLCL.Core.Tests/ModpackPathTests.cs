using LLCL.Core;
using LLCL.Core.Minecraft;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>
/// 整合包解压的路径安全。
/// 压缩包里出现 ../ 时必须丢弃，否则能把文件写到游戏目录外面。
/// </summary>
public class ModpackPathTests
{
    [Theory]
    [InlineData("mods/foo.jar")]
    [InlineData("config/a.toml")]
    [InlineData("mods/sub/dir/x.jar")]
    public void 正常相对路径被接受(string relative)
    {
        var root = Path.Combine(Path.GetTempPath(), "llcl-test-root");
        var result = ModpackInstaller.SafeCombine(root, relative);

        Assert.NotNull(result);
        Assert.StartsWith(root, result!);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("mods/../../evil.txt")]
    [InlineData("mods/./../../evil.txt")]
    public void 越界路径被拒绝(string relative)
    {
        var root = Path.Combine(Path.GetTempPath(), "llcl-test-root");
        var result = ModpackInstaller.SafeCombine(root, relative);

        Assert.Null(result);
    }

    [Fact]
    public void 反斜杠写法同样能识别越界()
    {
        var root = Path.Combine(Path.GetTempPath(), "llcl-test-root");
        // 压缩包一般用正斜杠，但恶意包可能混用
        var result = ModpackInstaller.SafeCombine(root, "..\\evil.txt");

        Assert.Null(result);
    }
}

/// <summary>日志文件的命名与分段。</summary>
public class LogPathTests
{
    [Fact]
    public void 首段不带序号()
    {
        var path = Logger.BuildLogPath(new DateTime(2026, 11, 29), 0);

        Assert.EndsWith("LLCL-20261129.log", path);
    }

    [Fact]
    public void 分段带序号()
    {
        var path = Logger.BuildLogPath(new DateTime(2026, 11, 29), 3);

        Assert.EndsWith("LLCL-20261129.3.log", path);
    }
}
