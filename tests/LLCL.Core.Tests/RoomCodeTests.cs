using LLCL.Core.Link;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>房间码生成与解析。错一个字符会导致加入失败，必须能本地校验出来。</summary>
public class RoomCodeTests
{
    [Fact]
    public void 生成后能原样解析回来()
    {
        var code = RoomCode.Generate(25565);
        var parsed = RoomCode.Parse(code.FullCode, out var error);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Equal(code.FullCode, parsed!.FullCode);
        Assert.Equal(code.Port, parsed.Port);
        Assert.Equal(code.NetworkName, parsed.NetworkName);
        Assert.Equal(code.NetworkSecret, parsed.NetworkSecret);
    }

    [Fact]
    public void 端口能往返()
    {
        foreach (var port in new[] { 25565, 25566, 30000, 65535 })
        {
            var code = RoomCode.Generate(port);
            var parsed = RoomCode.Parse(code.FullCode, out _);
            Assert.Equal(port, parsed!.Port);
        }
    }

    [Fact]
    public void 省略校验位应被拒绝()
    {
        var code = RoomCode.Generate(25565);

        // 25 位是数据段长度，没有校验位
        var payloadOnly = code.FullCode.Replace("-", string.Empty)[..25];
        var parsed = RoomCode.Parse(payloadOnly, out var error);

        Assert.Null(parsed);
        Assert.NotNull(error);
    }

    [Fact]
    public void 改动任意一位应被拒绝()
    {
        var code = RoomCode.Generate(25565);
        var chars = code.FullCode.ToCharArray();

        // 找第一个非分隔符位置改掉
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] == '-') continue;
            chars[i] = chars[i] == 'A' ? 'B' : 'A';
            break;
        }

        var parsed = RoomCode.Parse(new string(chars), out var error);
        Assert.Null(parsed);
        Assert.NotNull(error);
    }

    [Fact]
    public void 每次生成的密钥段都不同()
    {
        var secrets = Enumerable.Range(0, 5)
            .Select(_ => RoomCode.Generate(25565).NetworkSecret)
            .ToList();

        // 密钥段若只有低位有效，会出现重复
        Assert.Equal(secrets.Count, secrets.Distinct().Count());
    }

    [Fact]
    public void 加入方地址与房主错开且稳定()
    {
        const string machineId = "aa11bb22cc33dd44ee55ff66";

        var first = RoomCode.JoinerIp(machineId);
        var second = RoomCode.JoinerIp(machineId);

        Assert.Equal(first, second);
        Assert.NotEqual(RoomCode.HostIp, first);
        Assert.StartsWith("10.114.51.", first);
    }

    [Fact]
    public void 不同机器的加入方地址不同()
    {
        var a = RoomCode.JoinerIp("000000000000000000000001");
        var b = RoomCode.JoinerIp("000000000000000000000002");
        Assert.NotEqual(a, b);
    }
}
