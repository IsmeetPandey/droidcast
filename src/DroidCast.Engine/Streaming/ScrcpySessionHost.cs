using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using DroidCast.Core.Contracts;
using DroidCast.Core.Protocol;
using DroidCast.Core.Streaming;
using DroidCast.Engine.Adb;
using DroidCast.Engine.Audio;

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
    private static readonly TimeSpan ForwardRemoveTimeout = TimeSpan.FromSeconds(2);

    private readonly IAdbClient _adb;
    private readonly LatestFrameMailbox? _mailbox;
    private readonly OrderedPacketQueue? _packetQueue;
    private readonly StreamSessionStateMachine _stateMachine = new();
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _controlWriteLock = new(1, 1);
    private readonly SemaphoreSlim _cleanupLock = new(1, 1);

    private TcpClient? _videoSocket;
    private TcpClient? _audioSocket;
    private TcpClient? _controlSocket;
    private NetworkStream? _controlStream;
    private WinmmPcmPlayer? _audioPlayer;
    private OpusAudioDecoder? _opusDecoder;
    private uint _audioCodecId;
    private CancellationTokenSource? _cts;
    private Task<AdbCommandResult>? _serverTask;
    private Task? _readerTask;
    private Task? _audioReaderTask;
    private string _serial = string.Empty;
    private int _localPort;
    private bool _forwardCreated;
    private long _lastPacketTimestamp;
    private int _disposed;

    public ScrcpySessionHost(IAdbClient adb, LatestFrameMailbox mailbox)
    {
        _adb = Guard.AgainstNull(adb, nameof(adb));
        _mailbox = Guard.AgainstNull(mailbox, nameof(mailbox));
    }

    public ScrcpySessionHost(IAdbClient adb, OrderedPacketQueue packetQueue)
    {
        _adb = Guard.AgainstNull(adb, nameof(adb));
        _packetQueue = Guard.AgainstNull(packetQueue, nameof(packetQueue));
    }

    public StreamState State
    {
        get
        {
            lock (_stateLock)
            {
                return _stateMachine.CurrentState;
            }
        }
    }

    public ScrcpyVideoStreamHeader VideoMeta { get; private set; }
    public string DeviceName { get; private set; } = string.Empty;
    public event Action<string>? SessionEnded;

    public double SecondsSinceLastPacket
    {
        get
        {
            long last = Volatile.Read(ref _lastPacketTimestamp);
            return last == 0 ? 0.0 : Stopwatch.GetElapsedTime(last).TotalSeconds;
        }
    }

    /// <summary>
    /// Pushes <c>scrcpy-server</c> if needed, forwards TCP port <paramref name="localPort"/>, starts the server,
    /// performs the scrcpy video/control handshake, and begins streaming packets into <see cref="LatestFrameMailbox"/>.
    /// </summary>
    public async Task StartAsync(
        string serial,
        string localServerJarPath,
        int localPort = 27183,
        int maxFps = 90,
        int bitRate = 4_500_000,
        int maxSize = 864,
        bool enableAudio = false,
        string videoCodec = "h265",
        Action<ScrcpyVideoStreamHeader>? onVideoHeaderReady = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Guard.Requires(_cts is null, "Scrcpy session has already been started.");
        Guard.Requires(!string.IsNullOrWhiteSpace(serial), "Device serial cannot be empty.");
        Guard.Requires(!string.IsNullOrWhiteSpace(localServerJarPath), "Local server JAR path cannot be empty.");
        Guard.InRange(localPort, 1, 65535);
        Guard.InRange(maxFps, 1, 240);
        Guard.Requires(bitRate > 0, "BitRate must be greater than zero.");

        ApplyState(new StreamEvent.StartRequested(maxFps, bitRate));

        _serial = serial;
        _localPort = localPort;
        _forwardCreated = false;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _cts = cts;
        CancellationToken sessionCt = cts.Token;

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
                ApplyState(new StreamEvent.FatalError(reason));
                throw new InvalidOperationException(reason);
            }

            _forwardCreated = true;

            string audioArgs = enableAudio ? "audio=true audio_codec=opus" : "audio=false";
            string serverCommand = string.Create(
                CultureInfo.InvariantCulture,
                $"CLASSPATH={RemoteServerPath} app_process / com.genymobile.scrcpy.Server 2.7 tunnel_forward=true max_size={maxSize} max_fps={maxFps} video_bit_rate={bitRate} video_codec={videoCodec} video_codec_options=i-frame-interval=2,repeat-previous-frame-after:long=16600 {audioArgs} control=true stay_awake=true send_frame_meta=true send_dummy_byte=false power_off_on_close=false");

            _serverTask = _adb.ShellAsync(serial, serverCommand, sessionCt);

            (NetworkStream videoStream, NetworkStream? audioStream) =
                await ConnectAndReadHeadersWithRetryAsync(localPort, enableAudio, sessionCt)
                    .ConfigureAwait(false);

            onVideoHeaderReady?.Invoke(VideoMeta);
            ApplyState(new StreamEvent.ServerReady());

            _readerTask = Task.Factory.StartNew(
                () => ReadLoopAsync(videoStream, sessionCt),
                sessionCt,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();

            if (audioStream is not null)
            {
                _audioReaderTask = Task.Factory.StartNew(
                    () => ReadAudioLoopAsync(audioStream, sessionCt),
                    sessionCt,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default).Unwrap();
            }
        }
        catch (OperationCanceledException)
        {
            ApplyState(new StreamEvent.StopRequested());
            await CleanupSessionResourcesAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            if (State != StreamState.Faulted)
            {
                ApplyState(new StreamEvent.FatalError(ex.Message));
            }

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

        byte[] msg = ScrcpyFrameParser.BuildSetDisplayPowerMessage(screenOn);
        try
        {
            await _controlWriteLock.WaitAsync(ct).ConfigureAwait(false);
            try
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

                await controlStream.WriteAsync(msg, ct).ConfigureAwait(false);
                await controlStream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _controlWriteLock.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Expected if session is concurrently disposed during shutdown.
        }
    }

    private StreamTransitionResult ApplyState(StreamEvent ev)
    {
        lock (_stateLock)
        {
            return _stateMachine.Apply(ev);
        }
    }

    private async Task<(NetworkStream VideoStream, NetworkStream? AudioStream)> ConnectAndReadHeadersWithRetryAsync(
        int localPort,
        bool enableAudio,
        CancellationToken ct)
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
                    ApplyState(new StreamEvent.FatalError(ex.Message));
                    throw ex;
                }

                if (completedServer.IsCompletedSuccessfully && completedServer.Result.ExitCode != 0)
                {
                    string err = string.IsNullOrWhiteSpace(completedServer.Result.StdErr)
                        ? $"scrcpy server exited with code {completedServer.Result.ExitCode}."
                        : completedServer.Result.StdErr.Trim();
                    ApplyState(new StreamEvent.FatalError(err));
                    throw new InvalidOperationException(err);
                }
            }

            TcpClient? videoClient = null;
            TcpClient? audioClient = null;
            TcpClient? controlClient = null;
            try
            {
                videoClient = new TcpClient { NoDelay = true };
                videoClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                await videoClient.ConnectAsync("127.0.0.1", localPort, ct).ConfigureAwait(false);

                if (enableAudio)
                {
                    audioClient = new TcpClient { NoDelay = true };
                    audioClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                    await audioClient.ConnectAsync("127.0.0.1", localPort, ct).ConfigureAwait(false);
                }

                controlClient = new TcpClient { NoDelay = true };
                controlClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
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
                    ApplyState(new StreamEvent.FatalError("Invalid scrcpy video header"));
                    throw new InvalidDataException("Invalid scrcpy video stream metadata header.");
                }

                NetworkStream? audioStream = null;
                if (audioClient is not null)
                {
                    audioStream = audioClient.GetStream();
                    byte[] audioHdr = new byte[4];
                    await audioStream.ReadExactlyAsync(audioHdr, ct).ConfigureAwait(false);
                    if (ScrcpyFrameParser.TryParseAudioCodecHeader(audioHdr, out uint audioCodecId))
                    {
                        _audioCodecId = audioCodecId;
                        _opusDecoder = audioCodecId == ScrcpyFrameParser.CodecAudioOpus ? new OpusAudioDecoder() : null;
                        _audioPlayer = new WinmmPcmPlayer();
                    }
                    else
                    {
                        audioClient.Dispose();
                        audioClient = null;
                        audioStream = null;
                    }
                }

                VideoMeta = meta;
                _videoSocket = videoClient;
                _audioSocket = audioClient;
                _controlSocket = controlClient;
                _controlStream = controlClient.GetStream();
                return (videoStream, audioStream);
            }
            catch (Exception ex) when (ex is SocketException or IOException or EndOfStreamException)
            {
                lastTransientError = ex;
                controlClient?.Dispose();
                audioClient?.Dispose();
                videoClient?.Dispose();

                if (Stopwatch.GetElapsedTime(startTimestamp) >= ConnectRetryTimeout)
                {
                    string message = $"Timed out connecting to scrcpy server on 127.0.0.1:{localPort}: {lastTransientError.Message}";
                    ApplyState(new StreamEvent.FatalError(message));
                    throw new TimeoutException(message, lastTransientError);
                }

                await Task.Delay(ConnectRetryInterval, ct).ConfigureAwait(false);
            }
            catch
            {
                controlClient?.Dispose();
                audioClient?.Dispose();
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
                    ApplyState(new StreamEvent.FatalError("Invalid packet header"));
                    SessionEnded?.Invoke("Invalid packet header");
                    break;
                }

                await stream.ReadExactlyAsync(frameBuf.AsMemory(0, meta.PacketSize), ct).ConfigureAwait(false);
                long nowTicks = Stopwatch.GetTimestamp();
                Volatile.Write(ref _lastPacketTimestamp, nowTicks);
                double readMs = Stopwatch.GetElapsedTime(t0, nowTicks).TotalMilliseconds;

                ReadOnlySpan<byte> payload = frameBuf.AsSpan(0, meta.PacketSize);
                if (_packetQueue is not null)
                {
                    _packetQueue.Enqueue(payload, meta, readMs);
                }
                else
                {
                    _mailbox!.PublishFrame(payload, meta, readMs);
                }
                if (State == StreamState.StartingSession)
                {
                    ApplyState(new StreamEvent.FirstFrameReceived());
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during cancellation/disposal.
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException)
        {
            ApplyState(new StreamEvent.SocketDisconnected(ex.Message));
            if (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                SessionEnded?.Invoke(ex.Message);
            }
        }
        catch (Exception ex)
        {
            ApplyState(new StreamEvent.FatalError(ex.Message));
            if (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                SessionEnded?.Invoke(ex.Message);
            }
        }
    }

    private async Task ReadAudioLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] hdrBuf = new byte[ScrcpyFrameParser.PacketHeaderSize];
        byte[] pcmBuf = new byte[65536];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await stream.ReadExactlyAsync(hdrBuf, ct).ConfigureAwait(false);
                if (ScrcpyFrameParser.TryParsePacketHeader(hdrBuf, out ScrcpyPacketMeta meta) != FrameParseStatus.Ok)
                {
                    break;
                }

                if (meta.PacketSize > pcmBuf.Length)
                {
                    pcmBuf = new byte[meta.PacketSize];
                }

                await stream.ReadExactlyAsync(pcmBuf.AsMemory(0, meta.PacketSize), ct).ConfigureAwait(false);
                if (!meta.IsConfigPacket)
                {
                    ReadOnlySpan<byte> payload = pcmBuf.AsSpan(0, meta.PacketSize);
                    if (_audioCodecId == ScrcpyFrameParser.CodecAudioOpus && _opusDecoder is not null)
                    {
                        ReadOnlySpan<byte> decoded = _opusDecoder.DecodeToPcm16(payload, meta.IsConfigPacket);
                        if (!decoded.IsEmpty)
                        {
                            _audioPlayer?.Write(decoded);
                        }
                    }
                    else
                    {
                        _audioPlayer?.Write(payload);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException)
        {
        }
    }

    private async Task CleanupSessionResourcesAsync()
    {
        await _cleanupLock.WaitAsync().ConfigureAwait(false);
        try
        {
            CancellationTokenSource? cts = Interlocked.Exchange(ref _cts, null);
            try
            {
                cts?.Cancel();

                Interlocked.Exchange(ref _controlStream, null)?.Dispose();
                Interlocked.Exchange(ref _controlSocket, null)?.Dispose();
                Interlocked.Exchange(ref _audioSocket, null)?.Dispose();
                Interlocked.Exchange(ref _videoSocket, null)?.Dispose();

                Task? readerTask = Interlocked.Exchange(ref _readerTask, null);
                if (readerTask is not null)
                {
                    try
                    {
                        await readerTask.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
                    {
                        // Expected on teardown.
                    }
                }

                Task? audioTask = Interlocked.Exchange(ref _audioReaderTask, null);
                if (audioTask is not null)
                {
                    try
                    {
                        await audioTask.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
                    {
                        // Expected on teardown.
                    }
                }

                Interlocked.Exchange(ref _audioPlayer, null)?.Dispose();
                Interlocked.Exchange(ref _opusDecoder, null)?.Dispose();

                Task<AdbCommandResult>? serverTask = Interlocked.Exchange(ref _serverTask, null);
                if (serverTask is not null)
                {
                    try
                    {
                        await serverTask.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
                    {
                        // Expected when adb shell process is terminated on teardown.
                    }
                }

                if (_forwardCreated && !string.IsNullOrEmpty(_serial))
                {
                    _forwardCreated = false;
                    try
                    {
                        using var removeCts = new CancellationTokenSource(ForwardRemoveTimeout);
                        await _adb.RunAsync(
                            ["-s", _serial, "forward", "--remove", $"tcp:{_localPort.ToString(CultureInfo.InvariantCulture)}"],
                            removeCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
                    {
                        // Best-effort forward cleanup on teardown.
                    }
                }
            }
            finally
            {
                cts?.Dispose();
            }
        }
        finally
        {
            _cleanupLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await CleanupSessionResourcesAsync().ConfigureAwait(false);
        _controlWriteLock.Dispose();
        ApplyState(new StreamEvent.StopRequested());
    }
}
