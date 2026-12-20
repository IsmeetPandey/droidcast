using System.Buffers.Binary;
using System.Text;

namespace DroidCast.Core.Protocol;

/// <summary>
/// Status returned when parsing a scrcpy video packet header.
/// </summary>
public enum FrameParseStatus
{
    Ok,
    TruncatedHeader,
    InvalidSize
}

/// <summary>
/// Video stream metadata header emitted at the start of a scrcpy video stream.
/// </summary>
public readonly record struct ScrcpyVideoStreamHeader(uint CodecId, int Width, int Height);

/// <summary>
/// Parsed metadata for a single scrcpy video frame or codec-config packet.
/// </summary>
public readonly record struct ScrcpyPacketMeta(ulong PtsUs, bool IsConfigPacket, bool IsKeyFrame, int PacketSize);

/// <summary>
/// Pure binary protocol parser and control message builder for scrcpy video/control streams.
/// </summary>
public static class ScrcpyFrameParser
{
    public const int DeviceHeaderSize = 64;
    public const int VideoMetaSize = 12;
    public const int PacketHeaderSize = 12;
    public const int MaxFrameBytes = 16 * 1024 * 1024;
    public const uint CodecH264 = 0x68323634;
    public const uint CodecH265 = 0x68323635;
    public const uint CodecAudioRaw = 0x00726177;
    public const uint CodecAudioOpus = 0x6F707573;

    private const int MaxVideoDimension = 8192;
    private const ulong ConfigPacketFlag = 1UL << 63;
    private const ulong KeyFrameFlag = 1UL << 62;
    private const ulong PtsMask = ~(ConfigPacketFlag | KeyFrameFlag);
    private const byte ControlMsgSetDisplayPower = 10;
    private const byte DisplayPowerOff = 0;
    private const byte DisplayPowerNormal = 2;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Parses the 64-byte NUL-terminated strict UTF-8 device name header.
    /// </summary>
    public static bool TryParseDeviceHeader(ReadOnlySpan<byte> buffer, out string deviceName)
    {
        if (buffer.Length < DeviceHeaderSize)
        {
            deviceName = string.Empty;
            return false;
        }

        ReadOnlySpan<byte> header = buffer[..DeviceHeaderSize];
        int nulIndex = header.IndexOf((byte)0);
        ReadOnlySpan<byte> nameSlice = nulIndex >= 0 ? header[..nulIndex] : header;
        if (nameSlice.IsEmpty)
        {
            deviceName = string.Empty;
            return false;
        }

        string decoded;
        try
        {
            decoded = StrictUtf8.GetString(nameSlice);
        }
        catch (DecoderFallbackException)
        {
            deviceName = string.Empty;
            return false;
        }

        string trimmed = decoded.Trim();
        if (trimmed.Length == 0 || ContainsControlCharacter(trimmed))
        {
            deviceName = string.Empty;
            return false;
        }

        deviceName = trimmed;
        return true;
    }

    /// <summary>
    /// Parses the 12-byte big-endian video stream header (codec ID, width, height).
    /// </summary>
    public static bool TryParseVideoStreamHeader(ReadOnlySpan<byte> buffer, out ScrcpyVideoStreamHeader header)
    {
        if (buffer.Length < VideoMetaSize)
        {
            header = default;
            return false;
        }

        uint codecId = BinaryPrimitives.ReadUInt32BigEndian(buffer[..4]);
        if (codecId != CodecH264 && codecId != CodecH265)
        {
            header = default;
            return false;
        }

        int width = BinaryPrimitives.ReadInt32BigEndian(buffer.Slice(4, 4));
        int height = BinaryPrimitives.ReadInt32BigEndian(buffer.Slice(8, 4));
        if (width <= 0 || width > MaxVideoDimension || height <= 0 || height > MaxVideoDimension)
        {
            header = default;
            return false;
        }

        header = new ScrcpyVideoStreamHeader(codecId, width, height);
        return true;
    }

    public static bool TryParseAudioCodecHeader(ReadOnlySpan<byte> buffer4, out uint codecId)
    {
        if (buffer4.Length < 4)
        {
            codecId = 0;
            return false;
        }

        codecId = BinaryPrimitives.ReadUInt32BigEndian(buffer4[..4]);
        return codecId == CodecAudioRaw || codecId == CodecAudioOpus;
    }

    /// <summary>
    /// Parses a 12-byte scrcpy video packet header (64-bit PTS/flags + 32-bit big-endian payload size).
    /// </summary>
    public static FrameParseStatus TryParsePacketHeader(ReadOnlySpan<byte> buffer, out ScrcpyPacketMeta meta)
    {
        if (buffer.Length < PacketHeaderSize)
        {
            meta = default;
            return FrameParseStatus.TruncatedHeader;
        }

        ulong ptsAndFlags = BinaryPrimitives.ReadUInt64BigEndian(buffer[..8]);
        uint rawSize = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(8, 4));
        if (rawSize == 0 || rawSize > MaxFrameBytes)
        {
            meta = default;
            return FrameParseStatus.InvalidSize;
        }

        bool isConfigPacket = (ptsAndFlags & ConfigPacketFlag) != 0;
        bool isKeyFrame = (ptsAndFlags & KeyFrameFlag) != 0;
        ulong ptsUs = ptsAndFlags & PtsMask;

        meta = new ScrcpyPacketMeta(ptsUs, isConfigPacket, isKeyFrame, (int)rawSize);
        return FrameParseStatus.Ok;
    }

    /// <summary>
    /// Builds a scrcpy <c>SET_DISPLAY_POWER</c> (type 10) control message payload.
    /// </summary>
    public static byte[] BuildSetDisplayPowerMessage(bool screenOn) =>
        [ControlMsgSetDisplayPower, screenOn ? DisplayPowerNormal : DisplayPowerOff];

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
}
