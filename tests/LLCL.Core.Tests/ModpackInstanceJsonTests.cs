using System.Text.Json.Nodes;
using LLCL.Core;
using LLCL.Core.Minecraft;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>
/// 整合包实例的版本文件生成。
/// <para>
/// 这里只测「源版本 json 找不到时」这条分支——它是真实故障：
/// Forge / NeoForge 安装器写出的 json 文件名与目录名不一致时，
/// 旧代码直接 return，实例没有版本文件，在列表里被标成「缺少版本 JSON」。
/// </para>
/// </summary>
public class ModpackInstanceJsonTests
{
    private static string NewTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "llcl-mpjson-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        return root;
    }

    [Fact]
    public void 目录名与json名一致时能直接找到()
    {
        var root = NewTempRoot();
        try
        {
            var id = "1.20.1-forge-47.2.0";
            var dir = Path.Combine(root, id);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, id + ".json"),
                """{"id":"1.20.1-forge-47.2.0","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher"}""");

            var found = typeof(ModpackInstaller)
                .GetMethod("FindVersionJson", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, [dir, id]) as string;

            Assert.NotNull(found);
            Assert.EndsWith(id + ".json", found!);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void 目录名与json名不一致时仍能找到()
    {
        var root = NewTempRoot();
        try
        {
            // 真实场景：目录叫 neoforge-21.1.80，json 却叫 21.1.80.json
            var dirName = "neoforge-21.1.80";
            var dir = Path.Combine(root, dirName);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "21.1.80.json"),
                """{"id":"21.1.80","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher"}""");

            var found = typeof(ModpackInstaller)
                .GetMethod("FindVersionJson", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, [dir, dirName]) as string;

            Assert.NotNull(found);
            Assert.EndsWith("21.1.80.json", found!);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void 非版本json会被排除()
    {
        var root = NewTempRoot();
        try
        {
            var dir = Path.Combine(root, "some-version");
            Directory.CreateDirectory(dir);

            // launcher_profiles.json 没有 id / mainClass / libraries
            File.WriteAllText(Path.Combine(dir, "launcher_profiles.json"),
                """{"profiles":{},"settings":{}}""");

            var found = typeof(ModpackInstaller)
                .GetMethod("FindVersionJson", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, [dir, "some-version"]) as string;

            Assert.Null(found);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void 目录不存在时返回空()
    {
        var root = NewTempRoot();
        try
        {
            var found = typeof(ModpackInstaller)
                .GetMethod("FindVersionJson", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, [Path.Combine(root, "nope"), "nope"]) as string;

            Assert.Null(found);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void 完全缺少json时会写出最小骨架()
    {
        var root = NewTempRoot();
        try
        {
            var instanceId = "我整合包";
            // 源目录存在但没有任何 json
            var sourceId = "26.3-Fabric-0.20.1";
            Directory.CreateDirectory(Path.Combine(root, sourceId));

            typeof(ModpackInstaller)
                .GetMethod("WriteFallbackInstanceJson", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, [instanceId, root, sourceId]);

            var path = Path.Combine(root, instanceId, instanceId + ".json");
            Assert.True(File.Exists(path), "应当写出骨架版本文件");

            var json = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            Assert.NotNull(json);
            Assert.Equal(instanceId, json!["id"]?.GetValue<string>());

            // 从加载器 id 推出游戏版本，实例仍可依赖原版启动
            Assert.Equal("26.3", json["inheritsFrom"]?.GetValue<string>());
            Assert.Equal("26.3", json["llclParent"]?.GetValue<string>());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void 已有json时骨架不覆盖()
    {
        var root = NewTempRoot();
        try
        {
            var instanceId = "existing";
            var dir = Path.Combine(root, instanceId);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, instanceId + ".json");
            File.WriteAllText(path, """{"id":"original"}""");

            typeof(ModpackInstaller)
                .GetMethod("WriteFallbackInstanceJson", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, [instanceId, root, "26.3-Fabric-0.20.1"]);

            // 内容不能被覆盖
            Assert.Contains("original", File.ReadAllText(path));
        }
        finally { Directory.Delete(root, true); }
    }
}
