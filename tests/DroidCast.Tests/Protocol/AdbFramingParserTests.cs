using System.Text;
using DroidCast.Core.Protocol;
using FsCheck;
using FsCheck.Xunit;
using Xunit;

namespace DroidCast.Tests.Protocol;

public sealed class AdbFramingParserTests
{
    [Theory]
    [InlineData("001A", true, 26)]
    [InlineData("0000", true, 0)]
    [InlineData("FFFF", true, 65535)]
    [InlineData("00ff", true, 255)]
    [InlineData("001A0", true, 26)]
    [InlineData("001AZZZZ", true, 26)]
    [InlineData("ZZZZ", false, 0)]
    [InlineData("12", false, 0)]
    [InlineData("", false, 0)]
    public void TryParseHexLengthPrefix_Validates4HexDigits(string hexPrefix, bool expectedSuccess, int expectedLength)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(hexPrefix);

        bool success = AdbFramingParser.TryParseHexLengthPrefix(bytes, out int payloadLength);

        Assert.Equal(expectedSuccess, success);
        Assert.Equal(expectedLength, payloadLength);
    }

    [Fact]
    public void ParseTrackDevicesPayload_ParsesCrLfAndLfLines()
    {
        const string payload =
            "8310cce2\tdevice\r\n" +
            "malformed-line-without-tab\n" +
            "192.168.1.5:5555\toffline\r\n" +
            "\tmissing-serial\n" +
            "missing-state\t\n" +
            "\r\n" +
            "emulator-5554\tunauthorized\n";

        IReadOnlyList<AdbDeviceRecord> records = AdbFramingParser.ParseTrackDevicesPayload(Encoding.UTF8.GetBytes(payload));

        Assert.Equal(
            [
                new AdbDeviceRecord("8310cce2", "device"),
                new AdbDeviceRecord("192.168.1.5:5555", "offline"),
                new AdbDeviceRecord("emulator-5554", "unauthorized")
            ],
            records);
    }

    [Fact]
    public void ParseTrackDevicesPayload_ReturnsEmpty_OnEmptyOrInvalidUtf8()
    {
        Assert.Empty(AdbFramingParser.ParseTrackDevicesPayload(ReadOnlySpan<byte>.Empty));

        byte[] invalidUtf8 = [0xFF, 0xFE, (byte)'\t', (byte)'d', (byte)'e', (byte)'v'];
        Assert.Empty(AdbFramingParser.ParseTrackDevicesPayload(invalidUtf8));
    }

    [Fact]
    public void ParseTrackDevicesPayload_SkipsMultiTabAndControlCharacterLines()
    {
        const string payload =
            "extra\ttab\tdevice\n" +
            "bad\u0007serial\tdevice\n" +
            "serial\tbad\u001Bstate\n" +
            "valid-serial\tdevice\n";

        IReadOnlyList<AdbDeviceRecord> records = AdbFramingParser.ParseTrackDevicesPayload(Encoding.UTF8.GetBytes(payload));

        Assert.Equal([new AdbDeviceRecord("valid-serial", "device")], records);
    }

    [Property(MaxTest = 500)]
    public Property TryParseHexLengthPrefix_NeverThrowsOnArbitraryBytes(byte[]? headerBytes)
    {
        ReadOnlySpan<byte> span = headerBytes ?? [];
        bool success = AdbFramingParser.TryParseHexLengthPrefix(span, out int payloadLength);

        bool valid = success
            ? headerBytes is { Length: >= 4 } && payloadLength >= 0 && payloadLength <= 65535
            : payloadLength == 0;

        return valid.ToProperty();
    }
}
