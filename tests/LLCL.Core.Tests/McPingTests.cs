using LLCL.Core.Link;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>
/// Minecraft 状态查询的握手包编码。
/// 端口在协议里是固定 2 字节大端；写成 varint 会让非 25565 端口全部失败——
/// 局域网世界用的都是随机高端口，这直接导致「扫描永远找不到世界」。
/// 这里直接验证真实实现 <see cref="McPing.BuildHandshake"/>，不复制一份逻辑。
/// </summary>
public class McPingTests
{
    [Theory]
    [InlineData(25565)]
    [InlineData(1234)]
    [InlineData(54321)]
    [InlineData(65535)]
    [InlineData(1)]
    public void 握手包里的端口是两字节大端(int port)
    {
        var packet = McPing.BuildHandshake("127.0.0.1", port);

        var index = 0;

        var length = ReadVarInt(packet, ref index);
        Assert.True(length > 0);

        Assert.Equal(0x00, ReadVarInt(packet, ref index));   // 包 ID

        ReadVarInt(packet, ref index);                        // 协议版本

        var hostLen = ReadVarInt(packet, ref index);
        Assert.True(hostLen > 0);
        index += hostLen;                                     // 跳过 host

        Assert.True(index + 2 <= packet.Length, "握手包在端口字段前就被截断了");

        var actual = (packet[index] << 8) | packet[index + 1];
        Assert.Equal(port, actual);

        index += 2;
        Assert.Equal(1, ReadVarInt(packet, ref index));       // 下一状态：状态查询
    }

    [Fact]
    public void 端口字段不随数值改变长度()
    {
        // varint 编码会变长（25565 编成 3 字节），2 字节大端永远固定。
        // 这条断言能直接抓住「又改回 varint」的回归。
        var small = McPing.BuildHandshake("127.0.0.1", 1);
        var large = McPing.BuildHandshake("127.0.0.1", 65535);

        Assert.Equal(small.Length, large.Length);
    }

    [Fact]
    public void 主机名按UTF8长度前缀写入()
    {
        var packet = McPing.BuildHandshake("example.com", 25565);

        var index = 0;
        ReadVarInt(packet, ref index);   // 长度
        ReadVarInt(packet, ref index);   // 包 ID
        ReadVarInt(packet, ref index);   // 协议版本

        var hostLen = ReadVarInt(packet, ref index);
        Assert.Equal(11, hostLen);

        var host = System.Text.Encoding.UTF8.GetString(packet, index, hostLen);
        Assert.Equal("example.com", host);
    }

    private static int ReadVarInt(byte[] buffer, ref int index)
    {
        var result = 0;
        var shift = 0;

        while (index < buffer.Length)
        {
            var b = buffer[index++];
            result |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
        }

        return -1;
    }
}
