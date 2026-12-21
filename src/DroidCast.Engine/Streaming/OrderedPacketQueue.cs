using System.Buffers;
using DroidCast.Core.Contracts;
using DroidCast.Core.Protocol;

namespace DroidCast.Engine.Streaming;

/// <summary>
/// Thread-safe, event-signaled bounded FIFO queue for compressed H.264/H.265 NAL packets.
/// Preserves every P-frame in decode order with zero polling sleep and ArrayPool buffer reuse.
/// </summary>
public sealed class OrderedPacketQueue : IDisposable
{
    private readonly struct QueuedPacket
    {
        public QueuedPacket(byte[] rentedBuffer, int length, ScrcpyPacketMeta meta, double socketReadMs)
        {
            RentedBuffer = rentedBuffer;
            Length = length;
            Meta = meta;
            SocketReadMs = socketReadMs;
        }

        public byte[] RentedBuffer { get; }
        public int Length { get; }
        public ScrcpyPacketMeta Meta { get; }
        public double SocketReadMs { get; }
    }

    private readonly Queue<QueuedPacket> _queue;
    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private long _droppedPackets;
    private int _disposed;

    public OrderedPacketQueue(int capacity = 64)
    {
        Guard.InRange(capacity, 2, 1024, nameof(capacity));
        _capacity = capacity;
        _queue = new Queue<QueuedPacket>(capacity);
    }

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count;
            }
        }
    }

    public long DroppedPacketCount => Interlocked.Read(ref _droppedPackets);

    public void Enqueue(ReadOnlySpan<byte> payload, ScrcpyPacketMeta meta, double socketReadMs)
    {
        Guard.Requires(
            payload.Length > 0 && payload.Length <= ScrcpyFrameParser.MaxFrameBytes,
            $"Frame size {payload.Length} exceeds packet bound {ScrcpyFrameParser.MaxFrameBytes}.");
        Guard.Requires(
            double.IsFinite(socketReadMs) && socketReadMs >= 0.0,
            "Socket read duration must be finite and non-negative.");

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(payload.Length);
        payload.CopyTo(rented);

        bool signaled = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                ArrayPool<byte>.Shared.Return(rented);
                return;
            }

            // Snap latency back to zero when a fresh IDR keyframe arrives and backlog > 2 frames.
            if (meta.IsKeyFrame && !meta.IsConfigPacket && _queue.Count > 2)
            {
                int keep = _queue.Count;
                for (int i = 0; i < keep; i++)
                {
                    QueuedPacket existing = _queue.Dequeue();
                    if (existing.Meta.IsConfigPacket)
                    {
                        _queue.Enqueue(existing);
                    }
                    else
                    {
                        ArrayPool<byte>.Shared.Return(existing.RentedBuffer);
                        Interlocked.Increment(ref _droppedPackets);
                    }
                }
            }

            // Only drop if decoder falls behind by full capacity; preserve config packets.
            if (_queue.Count >= _capacity)
            {
                QueuedPacket dropped = _queue.Dequeue();
                ArrayPool<byte>.Shared.Return(dropped.RentedBuffer);
                Interlocked.Increment(ref _droppedPackets);
            }

            _queue.Enqueue(new QueuedPacket(rented, payload.Length, meta, socketReadMs));
            signaled = true;
        }

        if (signaled)
        {
            try
            {
                _signal.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public bool WaitTake(
        Span<byte> destination,
        out ScrcpyPacketMeta meta,
        out int length,
        out double socketReadMs,
        out bool hasMore,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            QueuedPacket pkt = default;
            bool got = false;
            hasMore = false;

            lock (_gate)
            {
                if (_queue.Count > 0)
                {
                    pkt = _queue.Dequeue();
                    hasMore = _queue.Count > 0;
                    got = true;
                }
            }

            if (got)
            {
                try
                {
                    Guard.Requires(
                        destination.Length >= pkt.Length,
                        $"Destination span ({destination.Length}) is smaller than packet length ({pkt.Length}).");
                    pkt.RentedBuffer.AsSpan(0, pkt.Length).CopyTo(destination);
                    meta = pkt.Meta;
                    length = pkt.Length;
                    socketReadMs = pkt.SocketReadMs;
                    return true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(pkt.RentedBuffer);
                }
            }

            try
            {
                _signal.Wait(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }

        meta = default;
        length = 0;
        socketReadMs = 0;
        hasMore = false;
        return false;
    }

    public void Clear()
    {
        lock (_gate)
        {
            while (_queue.Count > 0)
            {
                ArrayPool<byte>.Shared.Return(_queue.Dequeue().RentedBuffer);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Clear();
        _signal.Dispose();
    }
}
