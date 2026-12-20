using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using DroidCast.Core.Contracts;
using DroidCast.Core.Protocol;
using DroidCast.Core.Streaming;
using DroidCast.Engine.Adb;

namespace DroidCast.Engine.Streaming;

/// <summary>
/// Manages deployment, socket handshake, packet streaming, and control power commands for a scrcpy server session.
/// </summary>
public sealed class ScrcpySessionHost : IAsyncDisposable
{
    private const string RemoteServerPath = "/data/local/tmp/droidcast-server.jar";
    private const string RemoteAbstractSocketName = "localabstract:scrcpy";
    private static readonly TimeSpan ConnectRetryTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ConnectRetryInterval = TimeSpan.FromMilliseconds(75);

    private readonly IAdbClient _adb;
    private readonly LatestFrameMailbox _mailbox;
    private readonly StreamSessionStateMachine _stateMachine = new();
    private readonly SemaphoreSlim _controlWriteLock = new(1, 1);

    private TcpClient? _videoSocket;
    private TcpClient? _controlSocket;
    private NetworkStream? _controlStream;
    private CancellationTokenSource? _cts;
    private Task<AdbCommandResult>? _serverTask;
    private Task? _readerTask;
    private int _disposed;

    public ScrcpySessionHost(IAdbClient adb, LatestFrameMailbox mailbox)
    {
        _adb = Guard.AgainstNull(adb, nameof(adb));
        _mailbox = Guard.AgainstNull(mailbox, nameof(mailbox));
    }

    public StreamState State => _stateMachine.CurrentState;
    public ScrcpyVideoStreamHeader VideoMeta { get; private set; }
    public string DeviceName { get; private set; } = string.Empty;

    /// <summary>
    /// Pushes <c>scrcpy-server</c> if needed, forwards TCP port <paramref name="localPort"/>, starts the server,
    /// performs the scrcpy video/control handshake, and begins streaming packets into <see cref="LatestFrameMailbox"/>.
    /// </summary>
    public async Task StartAsync(
        string serial,
        string localServerJarPath,
        int localPort = 27183,
        int maxFps = 60,
        int bitRate = 12_000_000,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Guard.Requires(_cts is null, "Scrcpy session has already been started.");
        Guard.Requires(!string.IsNullOrWhiteSpace(serial), "Device serial cannot be empty.");
        Guard.Requires(!string.IsNullOrWhiteSpace(localServerJarPath), "Local server JAR path cannot be empty.");
        Guard.InRange(localPort, 1, 65535);
        Guard.InRange(maxFps, 1, 240);
        Guard.Requires(bitRate > 0, "BitRate must be greater than zero.");

        _stateMachine.Apply(new StreamEvent.StartRequested(maxFps, bitRate));

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken sessionCt = _cts.Token;

        try
        {
            await _adb.PushIfChangedAsync(serial, localServerJarPath, RemoteServerPath, sessionCt)
                .ConfigureAwait(false);

            AdbCommandResult forwardResult = await _adb.ForwardTcpAsync(
                serial,
                localPort,
                RemoteAbstractSocketName,
                sessionCt).ConfigureAwait(false);

            if (forwardResult.ExitCode != 0)
            {
                string reason = string.IsNullOrWhiteSpace(forwardResult.StdErr)
                    ? $"ADB forward failed with exit code {forwardResult.ExitCode}."
                    : forwardResult.StdErr.Trim();
                _stateMachine.Apply(new StreamEvent.FatalError(reason));
                throw new InvalidOperationException(reason);
            }

            string serverCommand = string.Create(
                CultureInfo.InvariantCulture,
                $"CLASSPATH={RemoteServerPath} app_process / com.genymobile.scrcpy.Server 2.7 tunnel_forward=true max_fps={maxFps} video_bit_rate={bitRate} video_codec=h264 audio=false control=true send_frame_meta=true send_dummy_byte=false power_off_on_close=false");

            _serverTask = _adb.ShellAsync(serial, serverCommand, sessionCt);

            NetworkStream videoStream = await ConnectAndReadHeadersWithRetryAsync(localPort, sessionCt)
                .ConfigureAwait(false);

            _stateMachine.Apply(new StreamEvent.ServerReady());

            _readerTask = Task.Factory.StartNew(
                () => ReadLoopAsync(videoStream, sessionCt),
                sessionCt,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
        }
        catch
        {
            await CleanupSessionResourcesAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Sends a scrcpy <c>SET_DISPLAY_POWER</c> control message to toggle the device screen state.
    /// </summary>
    public async Task SetDisplayPowerAsync(bool screenOn, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        NetworkStream? controlStream = _controlStream;
        if (controlStream is null)
        {
            return;
        }

        byte[] msg = ScrcpyFrameParser.BuildSetDisplayPowerMessage(screenOn);
        await _controlWriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await controlStream.WriteAsync(msg, ct).ConfigureAwait(false);
            await controlStream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _controlWriteLock.Release();
        }
    }

    private async Task<NetworkStream> ConnectAndReadHeadersWithRetryAsync(int localPort, CancellationToken ct)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        Exception? lastTransientError = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (_serverTask is { IsCompleted: true } completedServer)
            {
                if (completedServer.IsFaulted)
                {
                    Exception ex = completedServer.Exception?.GetBaseException()
                        ?? new InvalidOperationException("scrcpy server launch failed.");
                    _stateMachine.Apply(new StreamEvent.FatalError(ex.Message));
                    throw ex;
                }

                if (completedServer.IsCompletedSuccessfully && completedServer.Result.ExitCode != 0)
                {
                    string err = string.IsNullOrWhiteSpace(completedServer.Result.StdErr)
                        ? $"scrcpy server exited with code {completedServer.Result.ExitCode}."
                        : completedServer.Result.StdErr.Trim();
                    _stateMachine.Apply(new StreamEvent.FatalError(err));
                    throw new InvalidOperationException(err);
                }
            }

            TcpClient? videoClient = null;
            TcpClient? controlClient = null;
            try
            {
                videoClient = new TcpClient { NoDelay = true };
                await videoClient.ConnectAsync("127.0.0.1", localPort, ct).ConfigureAwait(false);

                controlClient = new TcpClient { NoDelay = true };
                await controlClient.ConnectAsync("127.0.0.1", localPort, ct).ConfigureAwait(false);

                NetworkStream videoStream = videoClient.GetStream();

                byte[] devBuf = new byte[ScrcpyFrameParser.DeviceHeaderSize];
                await videoStream.ReadExactlyAsync(devBuf, ct).ConfigureAwait(false);
                if (ScrcpyFrameParser.TryParseDeviceHeader(devBuf, out string devName))
                {
                    DeviceName = devName;
                }

                byte[] metaBuf = new byte[ScrcpyFrameParser.VideoMetaSize];
                await videoStream.ReadExactlyAsync(metaBuf, ct).ConfigureAwait(false);
                if (!ScrcpyFrameParser.TryParseVideoStreamHeader(metaBuf, out ScrcpyVideoStreamHeader meta))
                {
                    _stateMachine.Apply(new StreamEvent.FatalError("Invalid scrcpy video header"));
                    throw new InvalidDataException("Invalid scrcpy video stream metadata header.");
                }

                VideoMeta = meta;
                _videoSocket = videoClient;
                _controlSocket = controlClient;
                _controlStream = controlClient.GetStream();
                return videoStream;
            }
            catch (Exception ex) when (ex is SocketException or IOException or EndOfStreamException)
            {
                lastTransientError = ex;
                controlClient?.Dispose();
                videoClient?.Dispose();

                if (Stopwatch.GetElapsedTime(startTimestamp) >= ConnectRetryTimeout)
                {
                    string message = $"Timed out connecting to scrcpy server on 127.0.0.1:{localPort}: {lastTransientError.Message}";
                    _stateMachine.Apply(new StreamEvent.FatalError(message));
                    throw new TimeoutException(message, lastTransientError);
                }

                await Task.Delay(ConnectRetryInterval, ct).ConfigureAwait(false);
            }
            catch
            {
                controlClient?.Dispose();
                videoClient?.Dispose();
                throw;
            }
        }
    }

    private async Task ReadLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] hdrBuf = new byte[ScrcpyFrameParser.PacketHeaderSize];
        byte[] frameBuf = new byte[ScrcpyFrameParser.MaxFrameBytes];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                long t0 = Stopwatch.GetTimestamp();
                await stream.ReadExactlyAsync(hdrBuf, ct).ConfigureAwait(false);

                if (ScrcpyFrameParser.TryParsePacketHeader(hdrBuf, out ScrcpyPacketMeta meta) != FrameParseStatus.Ok)
                {
                    _stateMachine.Apply(new StreamEvent.FatalError("Invalid packet header"));
                    break;
                }

                await stream.ReadExactlyAsync(frameBuf.AsMemory(0, meta.PacketSize), ct).ConfigureAwait(false);
                double readMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

                _mailbox.PublishFrame(frameBuf.AsSpan(0, meta.PacketSize), meta, readMs);
                if (_stateMachine.CurrentState == StreamState.StartingSession)
                {
                    _stateMachine.Apply(new StreamEvent.FirstFrameReceived());
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during cancellation/disposal.
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException)
        {
            _stateMachine.Apply(new StreamEvent.SocketDisconnected(ex.Message));
        }
    }

    private async Task CleanupSessionResourcesAsync()
    {
        _cts?.Cancel();

        if (_readerTask is not null)
        {
            try
            {
                await _readerTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Expected on teardown.
            }
            _readerTask = null;
        }

        if (_serverTask is not null)
        {
            try
            {
                await _serverTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
            {
                // Expected when adb shell process is terminated on teardown.
            }
            _serverTask = null;
        }

        _controlStream?.Dispose();
        _controlStream = null;
        _controlSocket?.Dispose();
        _controlSocket = null;
        _videoSocket?.Dispose();
        _videoSocket = null;
        _cts?.Dispose();
        _cts = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await CleanupSessionResourcesAsync().ConfigureAwait(false);
        _controlWriteLock.Dispose();
        _stateMachine.Apply(new StreamEvent.StopRequested());
    }
}
