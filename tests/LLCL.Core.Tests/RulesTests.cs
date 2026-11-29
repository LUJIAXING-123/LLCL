using LLCL.Core.Minecraft;
using System.Text.Json.Nodes;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>
/// 版本参数规则的求值。
/// 之前带 rules 的参数被静默丢弃过一次，这里把关键行为钉住。
/// </summary>
public class RulesTests
{
    [Fact]
    public void 无规则时参数保留()
    {
        var entries = new List<object> { "-XX:+UseG1GC" };
        var flat = ArgumentEvaluator.Flatten(entries);

        Assert.Single(flat);
        Assert.Equal("-XX:+UseG1GC", flat[0]);
    }

    [Fact]
    public void 允许型规则匹配时保留参数()
    {
        // windows 上应生效
        var obj = JsonNode.Parse("""
        {"rules":[{"action":"allow","os":{"name":"windows"}}],"value":"-Dwin=true"}
        """) as JsonObject;

        var flat = ArgumentEvaluator.Flatten([obj!]);
        Assert.Contains("-Dwin=true", flat);
    }

    [Fact]
    public void 不匹配平台的规则被排除()
    {
        var obj = JsonNode.Parse("""
        {"rules":[{"action":"allow","os":{"name":"linux"}}],"value":"-Dlinux=true"}
        """) as JsonObject;

        var flat = ArgumentEvaluator.Flatten([obj!]);
        Assert.DoesNotContain("-Dlinux=true", flat);
    }

    [Fact]
    public void 数组型value逐项展开()
    {
        var obj = JsonNode.Parse("""
        {"rules":[],"value":["-Da=1","-Db=2"]}
        """) as JsonObject;

        var flat = ArgumentEvaluator.Flatten([obj!]);
        Assert.Equal(["-Da=1", "-Db=2"], flat);
    }

    [Fact]
    public void os版本规则参与匹配()
    {
        // 之前解析了 os.version 却从不参与匹配，等于该条件恒成立。
        // 用一个不可能匹配的版本号验证它确实生效。
        Assert.False(RuleEvaluator.MatchesOsVersion("^0\\.0\\.0-不可能"));
    }

    [Fact]
    public void os版本规则用正则匹配()
    {
        // 当前 Windows 版本号形如 10.0.xxxxx
        Assert.True(RuleEvaluator.MatchesOsVersion(@"^10\."));
    }

    [Fact]
    public void 非法正则不抛异常()
    {
        // 坏规则不能让整个启动崩掉，退化为包含判断
        var result = RuleEvaluator.MatchesOsVersion("([unclosed");
        Assert.False(result);
    }
}
