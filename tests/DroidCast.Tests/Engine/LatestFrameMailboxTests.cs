using System.Buffers.Binary;
using DroidCast.Core.Contracts;
using DroidCast.Core.Protocol;
using DroidCast.Engine.Streaming;
using Xunit;

namespace DroidCast.Tests.Engine;

public sealed class LatestFrameMailboxTests
{
    [Fact]
    public void PublishFrame_OverwritesUnconsumedFrame_AndTracksDropCount()
    {
        var mailbox = new LatestFrameMailbox(maxFrameBytes: 1024);
        var h1 = new ScrcpyPacketMeta(100, false, true, 4);
        var h2 = new ScrcpyPacketMeta(200, false, false, 4);

        mailbox.PublishFrame(new byte[] { 1, 2, 3, 4 }, h1, 1.0);
        mailbox.PublishFrame(new byte[] { 5, 6, 7, 8 }, h2, 1.2);

        Assert.Equal(1, mailbox.DroppedOverwriteCount);

        byte[] dest = new byte[1024];
        bool took = mailbox.TryTakeLatest(dest, out ScrcpyPacketMeta outMeta, out int outLen, out double readMs);
        Assert.True(took);
        Assert.Equal(200UL, outMeta.PtsUs);
        Assert.Equal(4, outLen);
        Assert.Equal(1.2, readMs);
        Assert.Equal(new byte[] { 5, 6, 7, 8 }, dest[..4]);

        Assert.False(mailbox.TryTakeLatest(dest, out _, out _, out _));
    }

    [Fact]
    public void PublishFrame_PreservesConfigPacket_WhenIdrArrivesBeforeConsume()
    {
        var mailbox = new LatestFrameMailbox(maxFrameBytes: 1024);
        byte[] spsPps = [0x00, 0x00, 0x00, 0x01, 0x67, 0x64, 0x00, 0x28];
        byte[] idrFrame = [0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84];
        byte[] pFrame = [0x00, 0x00, 0x00, 0x01, 0x41, 0x9A];

        mailbox.PublishFrame(spsPps, new ScrcpyPacketMeta(0, true, false, spsPps.Length), 0.3);
        mailbox.PublishFrame(idrFrame, new ScrcpyPacketMeta(1000, false, true, idrFrame.Length), 0.6);
        mailbox.PublishFrame(pFrame, new ScrcpyPacketMeta(2000, false, false, pFrame.Length), 0.9);

        Assert.Equal(1, mailbox.DroppedOverwriteCount);

        byte[] dest = new byte[1024];

        Assert.True(mailbox.TryTakeLatest(dest, out ScrcpyPacketMeta configMeta, out int configLen, out double configReadMs));
        Assert.True(configMeta.IsConfigPacket);
        Assert.Equal(spsPps.Length, configLen);
        Assert.Equal(0.3, configReadMs);
        Assert.Equal(spsPps, dest[..configLen]);

        Assert.True(mailbox.TryTakeLatest(dest, out ScrcpyPacketMeta videoMeta, out int videoLen, out double videoReadMs));
        Assert.False(videoMeta.IsConfigPacket);
        Assert.Equal(2000UL, videoMeta.PtsUs);
        Assert.Equal(pFrame.Length, videoLen);
        Assert.Equal(0.9, videoReadMs);
        Assert.Equal(pFrame, dest[..videoLen]);

        Assert.False(mailbox.TryTakeLatest(dest, out _, out _, out _));
    }

    [Fact]
    public void PublishFrame_RejectsEmptyOrOversizedPayload()
    {
        const int maxFrameBytes = 64;
        var mailbox = new LatestFrameMailbox(maxFrameBytes);

        var emptyMeta = new ScrcpyPacketMeta(100, false, false, 0);
        Assert.Throws<ContractViolationException>(() => mailbox.PublishFrame(ReadOnlySpan<byte>.Empty, emptyMeta, 0.2));

        var oversizedMeta = new ScrcpyPacketMeta(100, false, false, maxFrameBytes + 1);
        Assert.Throws<ContractViolationException>(() => mailbox.PublishFrame(new byte[maxFrameBytes + 1], oversizedMeta, 0.5));
    }

    [Fact]
    public void TryTakeLatest_RejectsSmallDestinationSpan()
    {
        var mailbox = new LatestFrameMailbox(maxFrameBytes: 128);
        var meta = new ScrcpyPacketMeta(300, false, true, 16);
        mailbox.PublishFrame(new byte[16], meta, 0.8);

        byte[] smallDestination = new byte[15];
        Assert.Throws<ContractViolationException>(() =>
            mailbox.TryTakeLatest(smallDestination, out _, out _, out _));
    }

    [Fact]
    public async Task PublishFrame_And_TryTakeLatest_AreThreadSafeUnderContention()
    {
        const int maxFrameBytes = 512;
        const int totalFrames = 4000;
        var mailbox = new LatestFrameMailbox(maxFrameBytes);
        using var startGate = new ManualResetEventSlim(false);
        var writerDone = 0;

        Task writer = Task.Run(() =>
        {
            byte[] src = new byte[maxFrameBytes];
            startGate.Wait();
            try
            {
                for (int seq = 1; seq <= totalFrames; seq++)
                {
                    int len = 16 + (seq % (maxFrameBytes - 15));
                    byte fill = unchecked((byte)(seq * 31));
                    src.AsSpan(0, len).Fill(fill);
                    BinaryPrimitives.WriteInt32LittleEndian(src.AsSpan(0, 4), seq);
                    BinaryPrimitives.WriteInt32LittleEndian(src.AsSpan(len - 4, 4), seq);

                    var meta = new ScrcpyPacketMeta((ulong)seq, false, seq % 30 == 1, len);
                    mailbox.PublishFrame(src.AsSpan(0, len), meta, seq * 0.01);
                }
            }
            finally
            {
                Volatile.Write(ref writerDone, 1);
            }
        });

        Task reader = Task.Run(() =>
        {
            byte[] dst = new byte[maxFrameBytes];
            ulong lastPts = 0;
            long framesRead = 0;

            startGate.Wait();
            while (Volatile.Read(ref writerDone) == 0 || framesRead == 0)
            {
                if (mailbox.TryTakeLatest(dst, out ScrcpyPacketMeta meta, out int len, out _))
                {
                    Assert.True(meta.PtsUs > lastPts, $"Expected monotonic PTS > {lastPts}, got {meta.PtsUs}.");
                    lastPts = meta.PtsUs;

                    int seq = (int)meta.PtsUs;
                    int expectedLen = 16 + (seq % (maxFrameBytes - 15));
                    Assert.Equal(expectedLen, len);
                    Assert.Equal(expectedLen, meta.PacketSize);

                    int headSeq = BinaryPrimitives.ReadInt32LittleEndian(dst.AsSpan(0, 4));
                    int tailSeq = BinaryPrimitives.ReadInt32LittleEndian(dst.AsSpan(len - 4, 4));
                    Assert.Equal(seq, headSeq);
                    Assert.Equal(seq, tailSeq);

                    byte expectedFill = unchecked((byte)(seq * 31));
                    for (int i = 4; i < len - 4; i++)
                    {
                        Assert.Equal(expectedFill, dst[i]);
                    }

                    framesRead++;
                }
            }

            if (mailbox.TryTakeLatest(dst, out ScrcpyPacketMeta finalMeta, out int finalLen, out _))
            {
                Assert.True(finalMeta.PtsUs > lastPts);
                int seq = (int)finalMeta.PtsUs;
                Assert.Equal(seq, BinaryPrimitives.ReadInt32LittleEndian(dst.AsSpan(0, 4)));
                Assert.Equal(seq, BinaryPrimitives.ReadInt32LittleEndian(dst.AsSpan(finalLen - 4, 4)));
            }
        });

        startGate.Set();
        await Task.WhenAll(writer, reader);
    }
}
