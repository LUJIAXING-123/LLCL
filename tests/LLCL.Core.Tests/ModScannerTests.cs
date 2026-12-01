using LLCL.Core.Minecraft;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>
/// 模组元数据解析。
/// 这里不测 WinUI，只测「从 jar 里读到的文本怎么变成模组信息」这段纯解析逻辑——
/// 它有真实的坑：占位符、行尾注释、多 [[mods]] 块、CRLF。
/// </summary>
public class ModScannerTests
{
    private const string SampleToml = """
        modLoader="javafml"
        loaderVersion="[47,)"
        license="MIT"

        [[mods]]
        modId="appleskin"
        version="${file.jarVersion}"
        displayName="AppleSkin"
        description='''Adds food info'''
        logoFile="icon.png"

        [[dependencies.appleskin]]
        modId="forge"
        mandatory=true
        """;

    [Fact]
    public void 解析mods_toml的基本字段()
    {
        var info = ModScanner.ParseModsToml(SampleToml);

        Assert.NotNull(info);
        Assert.Equal("appleskin", info!.ModId);
        Assert.Equal("AppleSkin", info.Name);
        Assert.Equal("icon.png", info.IconEntry);
    }

    [Fact]
    public void 占位符版本号不应显示成字面量()
    {
        var info = ModScanner.ParseModsToml(SampleToml);

        // ${file.jarVersion} 由安装器运行时替换，jar 里是原样文本，
        // 直接显示会变成「v${file.jarVersion}」
        Assert.Equal(string.Empty, info!.Version);
    }

    [Fact]
    public void 行尾注释被去掉()
    {
        var text = """
            [[mods]]
            modId="testmod"   # 这是注释
            displayName="Test" # 另一个注释
            version="1.2.3"
            """;

        var info = ModScanner.ParseModsToml(text);

        Assert.Equal("testmod", info!.ModId);
        Assert.Equal("Test", info.Name);
        Assert.Equal("1.2.3", info.Version);
    }

    [Fact]
    public void 只取第一个mods块不串到依赖块()
    {
        var text = """
            [[mods]]
            modId="first"
            displayName="First"

            [[dependencies.first]]
            modId="not-this-one"
            """;

        var info = ModScanner.ParseModsToml(text);

        Assert.Equal("first", info!.ModId);
        Assert.DoesNotContain("not-this-one", info.ModId);
    }

    [Fact]
    public void 单引号包裹的值也能解析()
    {
        var text = """
            [[mods]]
            modId='singlem'
            displayName='Single Quoted'
            """;

        var info = ModScanner.ParseModsToml(text);

        Assert.Equal("singlem", info!.ModId);
        Assert.Equal("Single Quoted", info.Name);
    }

    [Fact]
    public void 没有mods块时返回空()
    {
        Assert.Null(ModScanner.ParseModsToml("modLoader=\"javafml\""));
    }

    [Fact]
    public void 显示名优先中文其次英文最后文件名()
    {
        var withChinese = new ModEntry { ChineseName = "苹果皮", Name = "AppleSkin", FileName = "appleskin.jar" };
        Assert.Equal("苹果皮", withChinese.DisplayName);

        var englishOnly = new ModEntry { Name = "AppleSkin", FileName = "appleskin.jar" };
        Assert.Equal("AppleSkin", englishOnly.DisplayName);

        var nothing = new ModEntry { FileName = "weird-mod-1.0.jar" };
        Assert.Equal("weird-mod-1.0", nothing.DisplayName);
    }

    [Fact]
    public void 副标题在中文名下仍保留英文名()
    {
        var entry = new ModEntry
        {
            ChineseName = "苹果皮",
            Name = "AppleSkin",
            Version = "1.2.3",
            ModId = "appleskin"
        };

        // 同名模组很多，只显示中文名不够区分
        Assert.Contains("AppleSkin", entry.DisplaySubtitle);
        Assert.Contains("1.2.3", entry.DisplaySubtitle);
        Assert.Contains("appleskin", entry.DisplaySubtitle);
    }
}
