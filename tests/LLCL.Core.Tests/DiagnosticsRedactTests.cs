using LLCL.Core.Diagnostics;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>
/// 诊断包脱敏。用户会把压缩包发给别人，
/// 令牌一旦漏出去等于账号被拿走，这里必须逐项验证。
/// </summary>
public class DiagnosticsRedactTests
{
    [Theory]
    [InlineData("{\"access_token\":\"abc123\"}", "abc123")]
    [InlineData("{\"refresh_token\":\"xyz789\"}", "xyz789")]
    [InlineData("{\"AccessToken\":\"secret\"}", "secret")]
    [InlineData("{\"RefreshToken\":\"secret\"}", "secret")]
    [InlineData("{\"ClientToken\":\"secret\"}", "secret")]
    [InlineData("{\"password\":\"pa55\"}", "pa55")]
    public void JSON里的敏感值被替换(string input, string secret)
    {
        var result = DiagnosticsExporter.Redact(input);

        Assert.DoesNotContain(secret, result);
        Assert.Contains("***", result);
    }

    [Theory]
    [InlineData("https://example.com/api?access_token=abc123&x=1", "abc123")]
    [InlineData("refresh_token=xyz789&user=a", "xyz789")]
    public void 查询串里的敏感值被替换(string input, string secret)
    {
        var result = DiagnosticsExporter.Redact(input);

        Assert.DoesNotContain(secret, result);
        Assert.Contains("***", result);
    }

    [Fact]
    public void JWT被整体替换()
    {
        // 形如真实令牌的三段 base64
        const string jwt = "eyJraWQiOiIwNDkxODEiLCJhbGciOiJSUzI1NiJ9.eyJ4dWlkIjoiMjUzNTQyIn0.cnkxxZISs4ACZiiEgKDZ1N";
        var input = $"Authorization: Bearer {jwt}";

        var result = DiagnosticsExporter.Redact(input);

        Assert.DoesNotContain("eyJraWQiOiIwNDkxODEiLCJhbGciOiJSUzI1NiJ9", result);
        Assert.Contains("***JWT***", result);
    }

    [Fact]
    public void 普通文本不受影响()
    {
        const string input = "启动版本 1.20.1，Java 路径 C:\\Program Files\\Java";
        Assert.Equal(input, DiagnosticsExporter.Redact(input));
    }

    [Fact]
    public void 空输入不抛异常()
    {
        Assert.Equal(string.Empty, DiagnosticsExporter.Redact(string.Empty));
        Assert.Null(DiagnosticsExporter.Redact(null!));
    }

    [Fact]
    public void 保留键名便于排查()
    {
        var result = DiagnosticsExporter.Redact("{\"access_token\":\"abc\"}");

        // 键名要留着，否则无法判断配置里到底有没有这个字段
        Assert.Contains("access_token", result);
    }
}
