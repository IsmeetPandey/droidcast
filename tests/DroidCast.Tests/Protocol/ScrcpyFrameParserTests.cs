using System.Buffers.Binary;
using System.Text;
using DroidCast.Core.Protocol;
using FsCheck;
using FsCheck.Xunit;
using Xunit;

namespace DroidCast.Tests.Protocol;

public sealed class ScrcpyFrameParserTests
{
    [Theory]
    [InlineData(0x68323634u, 1920, 1080, true)]
    [InlineData(0x68323635u, 1280, 720, true)]
    [InlineData(0x68323634u, 8192, 8192, true)]
    [InlineData(0x12345678u, 1920, 1080, false)]
    [InlineData(0x68323634u, 0, 1080, false)]
    [InlineData(0x68323634u, 1920, 0, false)]
    [InlineData(0x68323634u, -1, 1080, false)]
    [InlineData(0x68323634u, 1920, -1, false)]
    [InlineData(0x68323634u, 8193, 1080, false)]
    [InlineData(0x68323635u, 1920, 8193, false)]
    public void TryParseVideoStreamHeader_ReadsCodecAndDimensions(
        uint codecId,
        int width,
        int height,
        bool expectedSuccess)
    {
        byte[] buffer = new byte[ScrcpyFrameParser.VideoMetaSize];
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(0, 4), codecId);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(4, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(8, 4), height);

        bool success = ScrcpyFrameParser.TryParseVideoStreamHeader(buffer, out ScrcpyVideoStreamHeader header);

        Assert.Equal(expectedSuccess, success);
        if (expectedSuccess)
        {
            Assert.Equal(new ScrcpyVideoStreamHeader(codecId, width, height), header);
        }
        else
        {
            Assert.Equal(default, header);
        }
    }

    [Fact]
    public void TryParseVideoStreamHeader_RejectsTruncatedBuffer()
    {
        byte[] truncated = new byte[ScrcpyFrameParser.VideoMetaSize - 1];

        bool success = ScrcpyFrameParser.TryParseVideoStreamHeader(truncated, out ScrcpyVideoStreamHeader header);

        Assert.False(success);
        Assert.Equal(default, header);
    }

    [Fact]
    public void TryParseDeviceHeader_TrimsNullTerminatedName()
    {
        byte[] buffer = new byte[ScrcpyFrameParser.DeviceHeaderSize];
        Array.Fill(buffer, (byte)'X');
        byte[] nameBytes = Encoding.UTF8.GetBytes("OnePlus 12\0trailing-garbage");
        nameBytes.CopyTo(buffer, 0);

        bool success = ScrcpyFrameParser.TryParseDeviceHeader(buffer, out string deviceName);

        Assert.True(success);
        Assert.Equal("OnePlus 12", deviceName);
    }

    [Fact]
    public void TryParseDeviceHeader_RejectsTruncatedBuffer()
    {
        byte[] truncated = new byte[ScrcpyFrameParser.DeviceHeaderSize - 1];

        bool success = ScrcpyFrameParser.TryParseDeviceHeader(truncated, out string deviceName);

        Assert.False(success);
        Assert.Equal(string.Empty, deviceName);
    }

    [Fact]
    public void TryParsePacketHeader_RejectsZeroOrOversizedPackets()
    {
        byte[] truncated = new byte[ScrcpyFrameParser.PacketHeaderSize - 1];
        Assert.Equal(
            FrameParseStatus.TruncatedHeader,
            ScrcpyFrameParser.TryParsePacketHeader(truncated, out ScrcpyPacketMeta truncatedMeta));
        Assert.Equal(default, truncatedMeta);

        byte[] zeroPacket = BuildPacketHeader(ptsAndFlags: 100UL, packetSize: 0);
        Assert.Equal(
            FrameParseStatus.InvalidSize,
            ScrcpyFrameParser.TryParsePacketHeader(zeroPacket, out ScrcpyPacketMeta zeroMeta));
        Assert.Equal(default, zeroMeta);

        byte[] oversizedPacket = BuildPacketHeader(
            ptsAndFlags: 100UL,
            packetSize: (uint)(ScrcpyFrameParser.MaxFrameBytes + 1));
        Assert.Equal(
            FrameParseStatus.InvalidSize,
            ScrcpyFrameParser.TryParsePacketHeader(oversizedPacket, out ScrcpyPacketMeta oversizedMeta));
        Assert.Equal(default, oversizedMeta);

        byte[] configPacket = BuildPacketHeader(ptsAndFlags: (1UL << 63) | 12345UL, packetSize: 128);
        Assert.Equal(
            FrameParseStatus.Ok,
            ScrcpyFrameParser.TryParsePacketHeader(configPacket, out ScrcpyPacketMeta configMeta));
        Assert.Equal(new ScrcpyPacketMeta(12345UL, IsConfigPacket: true, IsKeyFrame: false, PacketSize: 128), configMeta);

        byte[] keyframePacket = BuildPacketHeader(ptsAndFlags: (1UL << 62) | 987654UL, packetSize: 4096);
        Assert.Equal(
            FrameParseStatus.Ok,
            ScrcpyFrameParser.TryParsePacketHeader(keyframePacket, out ScrcpyPacketMeta keyframeMeta));
        Assert.Equal(new ScrcpyPacketMeta(987654UL, IsConfigPacket: false, IsKeyFrame: true, PacketSize: 4096), keyframeMeta);
    }

    [Fact]
    public void BuildSetDisplayPowerMessage_UsesScrcpyControlType10()
    {
        Assert.Equal(new byte[] { 10, 0 }, ScrcpyFrameParser.BuildSetDisplayPowerMessage(false));
        Assert.Equal(new byte[] { 10, 2 }, ScrcpyFrameParser.BuildSetDisplayPowerMessage(true));
    }

    [Property(MaxTest = 500)]
    public Property TryParsePacketHeader_EnforcesSizeBounds(byte[]? headerBytes)
    {
        ReadOnlySpan<byte> span = headerBytes ?? [];
        FrameParseStatus status = ScrcpyFrameParser.TryParsePacketHeader(span, out ScrcpyPacketMeta meta);

        bool valid;
        if (span.Length < ScrcpyFrameParser.PacketHeaderSize)
        {
            valid = status == FrameParseStatus.TruncatedHeader && meta == default;
        }
        else if (status == FrameParseStatus.Ok)
        {
            valid = meta.PacketSize > 0 && meta.PacketSize <= ScrcpyFrameParser.MaxFrameBytes;
        }
        else
        {
            valid = status == FrameParseStatus.InvalidSize && meta == default;
        }

        return valid.ToProperty();
    }

    private static byte[] BuildPacketHeader(ulong ptsAndFlags, uint packetSize)
    {
        byte[] buffer = new byte[ScrcpyFrameParser.PacketHeaderSize];
        BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(0, 8), ptsAndFlags);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(8, 4), packetSize);
        return buffer;
    }
}
