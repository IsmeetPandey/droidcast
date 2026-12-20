using DroidCast.Core.Contracts;
using DroidCast.Core.Protocol;

namespace DroidCast.Engine.Streaming;

/// <summary>
/// Thread-safe, zero-allocation latest-frame mailbox holding at most one unread frame across two preallocated buffers.
/// </summary>
public sealed class LatestFrameMailbox
{
    private readonly byte[][] _slots;
    private readonly ScrcpyPacketMeta[] _metas = new ScrcpyPacketMeta[2];
    private readonly int[] _lengths = new int[2];
    private readonly double[] _readMs = new double[2];
    private readonly object _gate = new();
    private int _writeIndex;
    private int _readyIndex = -1;
    private long _droppedOverwrites;

    public LatestFrameMailbox(int maxFrameBytes = ScrcpyFrameParser.MaxFrameBytes)
    {
        Guard.InRange(maxFrameBytes, 1, ScrcpyFrameParser.MaxFrameBytes, nameof(maxFrameBytes));
        MaxFrameBytes = maxFrameBytes;
        _slots = [new byte[maxFrameBytes], new byte[maxFrameBytes]];
    }

    public int MaxFrameBytes { get; }

    public long DroppedOverwriteCount => Interlocked.Read(ref _droppedOverwrites);

    /// <summary>
    /// Copies <paramref name="payload"/> into the inactive buffer slot and publishes it as the latest frame.
    /// </summary>
    public void PublishFrame(ReadOnlySpan<byte> payload, ScrcpyPacketMeta meta, double socketReadMs)
    {
        Guard.Requires(
            payload.Length > 0 && payload.Length <= MaxFrameBytes,
            $"Frame size {payload.Length} must be in range [1, {MaxFrameBytes}].");
        Guard.Requires(
            double.IsFinite(socketReadMs) && socketReadMs >= 0,
            "Socket read duration must be finite and non-negative.");

        lock (_gate)
        {
            if (_readyIndex >= 0)
            {
                Interlocked.Increment(ref _droppedOverwrites);
            }

            payload.CopyTo(_slots[_writeIndex]);
            _metas[_writeIndex] = meta;
            _lengths[_writeIndex] = payload.Length;
            _readMs[_writeIndex] = socketReadMs;
            _readyIndex = _writeIndex;
            _writeIndex = 1 - _writeIndex;
        }
    }

    /// <summary>
    /// Attempts to consume the latest unread frame into <paramref name="destination"/>.
    /// </summary>
    public bool TryTakeLatest(
        Span<byte> destination,
        out ScrcpyPacketMeta meta,
        out int length,
        out double socketReadMs)
    {
        lock (_gate)
        {
            if (_readyIndex < 0)
            {
                meta = default;
                length = 0;
                socketReadMs = 0;
                return false;
            }

            int idx = _readyIndex;
            int frameLength = _lengths[idx];
            Guard.Requires(
                destination.Length >= frameLength,
                $"Destination span length ({destination.Length}) is smaller than frame length ({frameLength}).");

            _readyIndex = -1;
            _slots[idx].AsSpan(0, frameLength).CopyTo(destination);
            length = frameLength;
            meta = _metas[idx];
            socketReadMs = _readMs[idx];
            return true;
        }
    }
}
