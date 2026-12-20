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
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Parses a 4-byte ASCII hexadecimal length prefix into an integer payload length in [0, 65535].
    /// </summary>
    public static bool TryParseHexLengthPrefix(ReadOnlySpan<byte> header4, out int payloadLength)
    {
        if (header4.Length < 4)
        {
            payloadLength = 0;
            return false;
        }

        ReadOnlySpan<byte> prefix = header4[..4];
        int value = 0;
        for (int i = 0; i < prefix.Length; i++)
        {
            int nibble = ParseHexNibble(prefix[i]);
            if (nibble < 0)
            {
                payloadLength = 0;
                return false;
            }

            value = (value << 4) | nibble;
        }

        payloadLength = value;
        return true;
    }

    /// <summary>
    /// Parses a strict UTF-8 <c>adb track-devices</c> payload into device serial/state records, ignoring malformed lines.
    /// </summary>
    public static IReadOnlyList<AdbDeviceRecord> ParseTrackDevicesPayload(ReadOnlySpan<byte> utf8Payload)
    {
        if (utf8Payload.IsEmpty)
        {
            return Array.Empty<AdbDeviceRecord>();
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(utf8Payload);
        }
        catch (DecoderFallbackException)
        {
            return Array.Empty<AdbDeviceRecord>();
        }

        var records = new List<AdbDeviceRecord>();

        foreach (ReadOnlySpan<char> line in text.AsSpan().EnumerateLines())
        {
            int tabIndex = line.IndexOf('\t');
            if (tabIndex <= 0)
            {
                continue;
            }

            ReadOnlySpan<char> afterTab = line[(tabIndex + 1)..];
            if (afterTab.IndexOf('\t') >= 0)
            {
                continue;
            }

            ReadOnlySpan<char> serial = line[..tabIndex].Trim();
            ReadOnlySpan<char> state = afterTab.Trim();
            if (serial.IsEmpty || state.IsEmpty)
            {
                continue;
            }

            if (ContainsControlCharacter(serial) || ContainsControlCharacter(state))
            {
                continue;
            }

            records.Add(new AdbDeviceRecord(serial.ToString(), state.ToString()));
        }

        return records;
    }

    private static bool ContainsControlCharacter(ReadOnlySpan<char> value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }

    private static int ParseHexNibble(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => -1
    };
}
