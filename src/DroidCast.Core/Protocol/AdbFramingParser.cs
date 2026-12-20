using System.Text;

namespace DroidCast.Core.Protocol;

/// <summary>
/// Represents a single device entry emitted by <c>adb track-devices</c>.
/// </summary>
public readonly record struct AdbDeviceRecord(string Serial, string State);

/// <summary>
/// Pure protocol parser for ADB length-prefixed framing and <c>track-devices</c> payloads.
/// </summary>
public static class AdbFramingParser
{
    /// <summary>
    /// Parses a 4-byte ASCII hexadecimal length prefix into an integer payload length in [0, 65536].
    /// </summary>
    public static bool TryParseHexLengthPrefix(ReadOnlySpan<byte> header4, out int payloadLength)
    {
        if (header4.Length != 4)
        {
            payloadLength = 0;
            return false;
        }

        int value = 0;
        for (int i = 0; i < 4; i++)
        {
            int nibble = ParseHexNibble(header4[i]);
            if (nibble < 0)
            {
                payloadLength = 0;
                return false;
            }

            value = (value << 4) | nibble;
        }

        if ((uint)value > 65536u)
        {
            payloadLength = 0;
            return false;
        }

        payloadLength = value;
        return true;
    }

    /// <summary>
    /// Parses a UTF-8 <c>adb track-devices</c> payload into device serial/state records, ignoring malformed lines.
    /// </summary>
    public static IReadOnlyList<AdbDeviceRecord> ParseTrackDevicesPayload(ReadOnlySpan<byte> utf8Payload)
    {
        if (utf8Payload.IsEmpty)
        {
            return Array.Empty<AdbDeviceRecord>();
        }

        string text = Encoding.UTF8.GetString(utf8Payload);
        var records = new List<AdbDeviceRecord>();

        foreach (ReadOnlySpan<char> line in text.AsSpan().EnumerateLines())
        {
            int tabIndex = line.IndexOf('\t');
            if (tabIndex <= 0)
            {
                continue;
            }

            ReadOnlySpan<char> serial = line[..tabIndex].Trim();
            ReadOnlySpan<char> state = line[(tabIndex + 1)..].Trim();
            if (serial.IsEmpty || state.IsEmpty)
            {
                continue;
            }

            records.Add(new AdbDeviceRecord(serial.ToString(), state.ToString()));
        }

        return records;
    }

    private static int ParseHexNibble(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => -1
    };
}
