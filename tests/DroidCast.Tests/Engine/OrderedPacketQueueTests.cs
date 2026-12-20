using DroidCast.Core.Contracts;
using DroidCast.Core.Protocol;
using DroidCast.Engine.Streaming;
using Xunit;

namespace DroidCast.Tests.Engine;

public sealed class OrderedPacketQueueTests
{
    [Fact]
    public void Enqueue_And_TryDequeue_PreservesFifoOrder_ForAllPFrames()
    {
        using var queue = new OrderedPacketQueue(capacity: 16);
        var m0 = new ScrcpyPacketMeta(10, true, false, 3);
        var m1 = new ScrcpyPacketMeta(20, false, true, 3);
        var m2 = new ScrcpyPacketMeta(30, false, false, 3);
        var m3 = new ScrcpyPacketMeta(40, false, false, 3);

        queue.Enqueue(new byte[] { 1, 2, 3 }, m0, 0.5);
        queue.Enqueue(new byte[] { 4, 5, 6 }, m1, 0.6);
        queue.Enqueue(new byte[] { 7, 8, 9 }, m2, 0.7);
        queue.Enqueue(new byte[] { 10, 11, 12 }, m3, 0.8);

        Assert.Equal(0, queue.DroppedPacketCount);
        Assert.Equal(4, queue.PendingCount);

        byte[] dest = new byte[64];
        Assert.True(queue.WaitTake(dest, out var o0, out int l0, out _, out bool hasMore0, CancellationToken.None));
        Assert.True(o0.IsConfigPacket);
        Assert.Equal(3, l0);
        Assert.True(hasMore0);

        Assert.True(queue.WaitTake(dest, out var o1, out _, out _, out bool hasMore1, CancellationToken.None));
        Assert.Equal(20UL, o1.PtsUs);
        Assert.True(hasMore1);

        Assert.True(queue.WaitTake(dest, out var o2, out _, out _, out bool hasMore2, CancellationToken.None));
        Assert.Equal(30UL, o2.PtsUs);
        Assert.True(hasMore2);

        Assert.True(queue.WaitTake(dest, out var o3, out _, out _, out bool hasMore3, CancellationToken.None));
        Assert.Equal(40UL, o3.PtsUs);
        Assert.False(hasMore3);
    }

    [Fact]
    public void Enqueue_RejectsZeroOrOversizedPayload()
    {
        using var queue = new OrderedPacketQueue(capacity: 8);
        var meta = new ScrcpyPacketMeta(1, false, false, 1);
        Assert.Throws<ContractViolationException>(() => { queue.Enqueue(ReadOnlySpan<byte>.Empty, meta, 0.1); });
        Assert.Throws<ContractViolationException>(() =>
        {
            queue.Enqueue(new byte[ScrcpyFrameParser.MaxFrameBytes + 1], meta, 0.1);
        });
    }

    [Fact]
    public void WaitTake_ReturnsFalse_WhenCancelled()
    {
        using var queue = new OrderedPacketQueue(capacity: 8);
        using var cts = new CancellationTokenSource(20);
        byte[] dest = new byte[64];
        Assert.False(queue.WaitTake(dest, out _, out _, out _, out _, cts.Token));
    }
}
