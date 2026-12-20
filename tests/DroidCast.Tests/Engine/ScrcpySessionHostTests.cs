using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using DroidCast.Core.Protocol;
using DroidCast.Core.Streaming;
using DroidCast.Engine.Adb;
using DroidCast.Engine.Streaming;
using Xunit;

namespace DroidCast.Tests.Engine;

public sealed class ScrcpySessionHostTests
{
    [Fact]
    public async Task StartAsync_StreamsHeadersAndPackets_SendsDisplayPower_AndRemovesForwardOnDispose()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var adb = new RecordingAdbClient();
        var mailbox = new LatestFrameMailbox(maxFrameBytes: 4096);
        await using var host = new ScrcpySessionHost(adb, mailbox);

        byte[] expectedPayload = [0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x21];
        byte[] receivedControl = new byte[2];
        var controlReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task serverTask = Task.Run(async () =>
        {
            using TcpClient videoClient = await listener.AcceptTcpClientAsync(serverCts.Token);
            using TcpClient controlClient = await listener.AcceptTcpClientAsync(serverCts.Token);

            await using NetworkStream videoStream = videoClient.GetStream();
            await using NetworkStream controlStream = controlClient.GetStream();

            byte[] deviceHeader = new byte[ScrcpyFrameParser.DeviceHeaderSize];
            Encoding.UTF8.GetBytes("OnePlus 12").CopyTo(deviceHeader, 0);
            await videoStream.WriteAsync(deviceHeader, serverCts.Token);

            byte[] videoHeader = new byte[ScrcpyFrameParser.VideoMetaSize];
            BinaryPrimitives.WriteUInt32BigEndian(videoHeader.AsSpan(0, 4), ScrcpyFrameParser.CodecH264);
            BinaryPrimitives.WriteInt32BigEndian(videoHeader.AsSpan(4, 4), 1440);
            BinaryPrimitives.WriteInt32BigEndian(videoHeader.AsSpan(8, 4), 3168);
            await videoStream.WriteAsync(videoHeader, serverCts.Token);

            byte[] packetHeader = new byte[ScrcpyFrameParser.PacketHeaderSize];
            ulong ptsAndFlags = (1UL << 62) | 123456UL;
            BinaryPrimitives.WriteUInt64BigEndian(packetHeader.AsSpan(0, 8), ptsAndFlags);
            BinaryPrimitives.WriteUInt32BigEndian(packetHeader.AsSpan(8, 4), (uint)expectedPayload.Length);
            await videoStream.WriteAsync(packetHeader, serverCts.Token);
            await videoStream.WriteAsync(expectedPayload, serverCts.Token);
            await videoStream.FlushAsync(serverCts.Token);

            await controlStream.ReadExactlyAsync(receivedControl, serverCts.Token);
            controlReceived.TrySetResult(receivedControl);
        }, serverCts.Token);

        await host.StartAsync("OP12SERIAL", @"C:\tools\scrcpy-server", localPort: port, ct: serverCts.Token);

        Assert.Equal("OnePlus 12", host.DeviceName);
        Assert.Equal(ScrcpyFrameParser.CodecH264, host.VideoMeta.CodecId);
        Assert.Equal(1440, host.VideoMeta.Width);
        Assert.Equal(3168, host.VideoMeta.Height);

        Assert.Single(adb.ForwardCalls);
        Assert.Equal(("OP12SERIAL", port, "localabstract:scrcpy"), adb.ForwardCalls[0]);
        Assert.Single(adb.PushCalls);
        Assert.Equal(("OP12SERIAL", @"C:\tools\scrcpy-server", "/data/local/tmp/droidcast-server.jar"), adb.PushCalls[0]);
        Assert.Single(adb.ShellCalls);
        Assert.Contains("com.genymobile.scrcpy.Server 2.7", adb.ShellCalls[0].Command);

        byte[] frameDest = new byte[1024];
        ScrcpyPacketMeta outMeta = default;
        int outLen = 0;
        bool gotFrame = false;

        long deadline = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < deadline)
        {
            if (mailbox.TryTakeLatest(frameDest, out outMeta, out outLen, out _))
            {
                gotFrame = true;
                break;
            }
            await Task.Delay(10, serverCts.Token);
        }

        Assert.True(gotFrame);
        Assert.Equal(123456UL, outMeta.PtsUs);
        Assert.True(outMeta.IsKeyFrame);
        Assert.False(outMeta.IsConfigPacket);
        Assert.Equal(expectedPayload.Length, outLen);
        Assert.Equal(expectedPayload, frameDest[..outLen]);
        Assert.Equal(StreamState.Live, host.State);

        await host.SetDisplayPowerAsync(false, serverCts.Token);
        byte[] actualControlBytes = await controlReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new byte[] { 10, 0 }, actualControlBytes);

        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        await host.DisposeAsync();

        Assert.Equal(StreamState.Idle, host.State);
        Assert.Contains(
            adb.RunCalls,
            args => args.SequenceEqual(["-s", "OP12SERIAL", "forward", "--remove", $"tcp:{port}"]));
    }

    private sealed class RecordingAdbClient : IAdbClient
    {
        public List<(string Serial, string LocalPath, string RemotePath)> PushCalls { get; } = [];
        public List<(string Serial, int LocalPort, string Remote)> ForwardCalls { get; } = [];
        public List<(string Serial, string Command)> ShellCalls { get; } = [];
        public List<IReadOnlyList<string>> RunCalls { get; } = [];

        public async IAsyncEnumerable<IReadOnlyList<AdbDeviceRecord>> TrackDevicesAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<AdbCommandResult> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default)
        {
            RunCalls.Add(args.ToArray());
            return Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty));
        }

        public async Task<AdbCommandResult> ShellAsync(string serial, string command, CancellationToken cancellationToken = default)
        {
            ShellCalls.Add((serial, command));
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Expected when ScrcpySessionHost cancels session CTS on dispose.
            }

            return new AdbCommandResult(0, string.Empty, string.Empty);
        }

        public Task<AdbCommandResult> EnableTcpIpAsync(string serial, int port = 5555, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty));

        public Task<string?> GetWlanIpAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<AdbCommandResult> PairAsync(string hostPort, string pairingCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty));

        public Task<AdbCommandResult> ConnectAsync(string hostPort, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty));

        public Task<bool> PushIfChangedAsync(string serial, string localPath, string remotePath, CancellationToken cancellationToken = default)
        {
            PushCalls.Add((serial, localPath, remotePath));
            return Task.FromResult(true);
        }

        public Task<AdbCommandResult> ForwardTcpAsync(string serial, int localPort, string remote, CancellationToken cancellationToken = default)
        {
            ForwardCalls.Add((serial, localPort, remote));
            return Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty));
        }
    }
}
