using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DroidCast.Core.Devices;
using DroidCast.Core.Diagnostics;
using DroidCast.Core.Protocol;
using DroidCast.Core.Streaming;
using DroidCast.Engine.Adb;
using DroidCast.Engine.Debloat;
using DroidCast.Engine.Storage;
using DroidCast.Engine.Streaming;
using DroidCast.Engine.Video;

namespace DroidCast.App;

/// <summary>
/// Thin WPF shell hosting the Win32 D3D11/DXGI video surface, shortcuts, and ADB/Debloat drawer.
/// </summary>
public partial class MainWindow : Window
{
    private const int DefaultWirelessPort = 5555;
    private const int DefaultScrcpyPort = 27183;

    private readonly MainViewModel _viewModel;
    private readonly IAdbClient _adb;
    private readonly DeviceStore _deviceStore;
    private readonly DebloatHistoryStore _historyStore;
    private readonly DebloatService _debloatService;
    private readonly OrderedPacketQueue _packetQueue;
    private readonly D3D11VideoPipeline _pipeline;
    private readonly DeviceLifecycleStateMachine _lifecycle;
    private readonly FramePacingPredictor _pacingPredictor = new();
    private readonly object _lifecycleLock = new();
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly ICollectionView _packagesView;

    private CancellationTokenSource? _appCts;
    private CancellationTokenSource? _disconnectDebounceCts;
    private ScrcpySessionHost? _sessionHost;
    private string? _activeSessionSerial;
    private Task? _renderTask;
    private Task? _deviceTrackerTask;
    private Task? _reconnectTask;
    private DispatcherTimer? _diagTimer;
    private DispatcherTimer? _cursorIdleTimer;
    private bool _pipelineInitialized;
    private string? _pipelineUnavailableStatus;
    private bool _isWirelessActionRunning;
    private bool _isPackageActionRunning;
    private int _isReconnecting;
    private int _closed;
    private WindowState _preFullscreenWindowState = WindowState.Normal;
    private WindowStyle _preFullscreenWindowStyle = WindowStyle.SingleBorderWindow;

    public MainWindow()
        : this(new MainViewModel())
    {
    }

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();

        _viewModel = viewModel;
        DataContext = _viewModel;

        _adb = new AdbClient();
        _deviceStore = new DeviceStore();
        _historyStore = new DebloatHistoryStore();
        _debloatService = new DebloatService(_adb, _historyStore);
        _packetQueue = new OrderedPacketQueue(capacity: 12);
        _pipeline = new D3D11VideoPipeline();
        _lifecycle = new DeviceLifecycleStateMachine();

        _packagesView = CollectionViewSource.GetDefaultView(_viewModel.Packages);
        _packagesView.Filter = FilterPackageItem;
        PackageListBox.ItemsSource = _packagesView;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        VideoHost.Resized += OnVideoHostResized;
        VideoHost.Clicked += OnVideoHostClicked;

        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;
        LocationChanged += (_, _) => SyncDiagnosticsPopup();
        SizeChanged += (_, _) => SyncDiagnosticsPopup();
        VideoViewport.SizeChanged += (_, _) => SyncDiagnosticsPopup();
        StateChanged += (_, _) => SyncDiagnosticsPopup();
        Activated += (_, _) => SyncDiagnosticsPopup();
        Deactivated += (_, _) =>
        {
            VideoHost.SetCursorHidden(false);
            SyncDiagnosticsPopup();
        };
        MouseMove += (_, _) => VideoHost.NotifyMouseActivity();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsDiagnosticsVisible))
        {
            SyncDiagnosticsPopup();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsFullscreen))
        {
            ApplyFullscreenWindowChrome(_viewModel.IsFullscreen);
            SyncDiagnosticsPopup();
        }
        else if (e.PropertyName == nameof(MainViewModel.ActiveSerial) &&
                 string.IsNullOrEmpty(_viewModel.ActiveSerial))
        {
            _viewModel.Packages.Clear();
        }
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        _appCts = new CancellationTokenSource();

        try
        {
            if (VideoHost.Handle == nint.Zero)
            {
                throw new InvalidOperationException("Video host HWND was not created.");
            }

            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            int initialWidth = Math.Max(1, (int)Math.Ceiling(VideoHost.ActualWidth * dpi.DpiScaleX));
            int initialHeight = Math.Max(1, (int)Math.Ceiling(VideoHost.ActualHeight * dpi.DpiScaleY));
            _pipeline.Initialize(VideoHost.Handle, initialWidth, initialHeight);
            _pipelineInitialized = true;
            _pipelineUnavailableStatus = null;

            _renderTask = Task.Factory.StartNew(
                () => RunRenderLoop(_appCts.Token),
                _appCts.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            _pipelineUnavailableStatus =
                $"Video pipeline unavailable: {ex.Message} (run scripts/fetch-native-deps.ps1)";
            _viewModel.StatusText = _pipelineUnavailableStatus;
        }

        _diagTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _diagTimer.Tick += (_, _) => RefreshDiagnosticsHud();
        if (_viewModel.IsDiagnosticsVisible)
        {
            _diagTimer.Start();
        }

        _cursorIdleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _cursorIdleTimer.Tick += (_, _) =>
        {
            bool shouldHide = IsActive &&
                              WindowState != WindowState.Minimized &&
                              !_viewModel.IsDrawerOpen &&
                              Environment.TickCount64 - VideoHost.LastMouseActivityTick >= 2000;
            VideoHost.SetCursorHidden(shouldHide);

            // Proactive stall prediction: with 16.6ms frame-repeat enabled, >2.5s silence indicates a dead socket.
            ScrcpySessionHost? host = _sessionHost;
            string? serial;
            lock (_lifecycleLock)
            {
                serial = _activeSessionSerial;
            }
            if (host is not null &&
                !string.IsNullOrEmpty(serial) &&
                host.State == DroidCast.Core.Streaming.StreamState.Live &&
                host.SecondsSinceLastPacket > 2.5)
            {
                _ = HandleSessionEndedAsync(serial, "Signal stall predicted");
            }
        };
        _cursorIdleTimer.Start();

        SyncDiagnosticsPopup();
        _deviceTrackerTask = RunDeviceTrackingLoopAsync(_appCts.Token);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _pipelineInitialized = false;
        _diagTimer?.Stop();
        _cursorIdleTimer?.Stop();
        VideoHost.SetCursorHidden(false);
        DiagnosticsPopup.IsOpen = false;
        ExitFullscreenPopup.IsOpen = false;

        _appCts?.Cancel();
        CancelPendingDisconnectDebounce();

        var activeTasks = new List<Task>(3);
        if (_renderTask is not null)
        {
            activeTasks.Add(_renderTask);
        }

        if (_deviceTrackerTask is not null)
        {
            activeTasks.Add(_deviceTrackerTask);
        }

        Task? reconnectTask = Volatile.Read(ref _reconnectTask);
        if (reconnectTask is not null)
        {
            activeTasks.Add(reconnectTask);
        }

        _ = Task.WhenAll(activeTasks).ContinueWith(
            async completed =>
            {
                _ = completed.Exception;

                ScrcpySessionHost? host = Interlocked.Exchange(ref _sessionHost, null);
                if (host is not null)
                {
                    try
                    {
                        await host.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort teardown on window close.
                    }
                }

                _pipeline.Dispose();
                _packetQueue.Dispose();
                _deviceStore.Dispose();
                _historyStore.Dispose();
                _sessionGate.Dispose();
                Interlocked.Exchange(ref _appCts, null)?.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default).Unwrap();
    }

    private void OnVideoHostResized(int width, int height)
    {
        if (!_pipelineInitialized)
        {
            return;
        }

        try
        {
            _pipeline.Resize(width, height);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _viewModel.StatusText = $"Video resize failed: {ex.Message}";
        }
    }

    private void OnVideoHostClicked()
    {
        Keyboard.ClearFocus();
        Focus();
    }

    private void RunRenderLoop(CancellationToken ct)
    {
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
        byte[] frameBuffer = new byte[ScrcpyFrameParser.MaxFrameBytes];
        bool renderErrorSurfaced = false;

        while (!ct.IsCancellationRequested)
        {
            if (_packetQueue.WaitTake(frameBuffer, out ScrcpyPacketMeta meta, out int length, out double socketReadMs, out bool hasMore, ct))
            {
                _pacingPredictor.ObserveArrival(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);
                try
                {
                    _pipeline.DecodeAndPresent(
                        frameBuffer.AsSpan(0, length),
                        meta,
                        socketReadMs,
                        _packetQueue.DroppedPacketCount,
                        present: !hasMore);
                    renderErrorSurfaced = false;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!renderErrorSurfaced)
                    {
                        renderErrorSurfaced = true;
                        _ = UpdateUiAsync(() =>
                        {
                            _viewModel.StatusText = $"Video render error: {ex.Message}";
                        });
                    }

                    Thread.Sleep(10);
                }
            }
        }
    }

    private void RefreshDiagnosticsHud()
    {
        FrameTimingSnapshot snapshot = _pipeline.LastSnapshot;
        BottleneckStage bottleneck = LatencyBudgetAnalyzer.ClassifyBottleneck(in snapshot);

        _viewModel.DiagnosticsText = string.Create(
            CultureInfo.InvariantCulture,
            $"FPS {snapshot.RenderFps:F1} (Cap {snapshot.CaptureFps:F1}) | Read {snapshot.SocketReadMs:F2} ms | Dec {snapshot.DecodeMs:F2} ms | Jitter {_pacingPredictor.EstimatedJitterMs:F2} ms | Drops {snapshot.MailboxDrops} | Err {snapshot.DecodeErrors} | {bottleneck}");
    }

    private void SyncDiagnosticsPopup()
    {
        bool shouldShow = _viewModel.IsDiagnosticsVisible &&
                          IsLoaded &&
                          WindowState != WindowState.Minimized &&
                          IsActive;

        if (_diagTimer is not null)
        {
            if (shouldShow && !_diagTimer.IsEnabled)
            {
                _diagTimer.Start();
            }
            else if (!shouldShow && _diagTimer.IsEnabled)
            {
                _diagTimer.Stop();
            }
        }

        if (!shouldShow)
        {
            DiagnosticsPopup.IsOpen = false;
        }
        else
        {
            DiagnosticsPopup.IsOpen = true;
            double offset = DiagnosticsPopup.HorizontalOffset;
            DiagnosticsPopup.HorizontalOffset = offset + 0.1;
            DiagnosticsPopup.HorizontalOffset = offset;
        }

        bool showExitFullscreen = _viewModel.IsFullscreen &&
                                  IsLoaded &&
                                  WindowState != WindowState.Minimized &&
                                  IsActive;
        ExitFullscreenPopup.IsOpen = showExitFullscreen;
    }

    private async Task RunDeviceTrackingLoopAsync(CancellationToken ct)
    {
        bool autoReconnectAttempted = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (IReadOnlyList<AdbDeviceRecord> devices in _adb.TrackDevicesAsync(ct).ConfigureAwait(false))
                {
                    if (!autoReconnectAttempted)
                    {
                        autoReconnectAttempted = true;
                        bool hasUsbDevice = devices.Any(d =>
                            string.Equals(d.State, "device", StringComparison.OrdinalIgnoreCase) &&
                            !IsWirelessSerial(d.Serial));

                        if (!hasUsbDevice)
                        {
                            Volatile.Write(ref _reconnectTask, TryAutoReconnectLastWirelessAsync(ct));
                        }
                    }

                    await ReconcileTrackedDevicesAsync(devices, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                await UpdateUiAsync(() =>
                {
                    _viewModel.StatusText = $"ADB tracking interrupted: {ex.Message}";
                }).ConfigureAwait(false);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task TryAutoReconnectLastWirelessAsync(CancellationToken ct)
    {
        try
        {
            IReadOnlyList<SavedDeviceRecord> savedDevices = await _deviceStore.LoadAsync(ct).ConfigureAwait(false);
            if (savedDevices.Count == 0)
            {
                return;
            }

            SavedDeviceRecord last = savedDevices[^1];
            if (string.IsNullOrWhiteSpace(last.LastIp))
            {
                return;
            }

            string endpoint = string.Create(CultureInfo.InvariantCulture, $"{last.LastIp}:{last.Port}");
            await UpdateUiAsync(() =>
            {
                _viewModel.StatusText = $"Auto-reconnecting to {endpoint}...";
            }).ConfigureAwait(false);

            await _adb.ConnectAsync(endpoint, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Expected on shutdown.
        }
        catch (Exception ex)
        {
            await UpdateUiAsync(() =>
            {
                _viewModel.StatusText = $"Wireless auto-reconnect skipped: {ex.Message}";
            }).ConfigureAwait(false);
        }
    }

    private async Task ReconcileTrackedDevicesAsync(IReadOnlyList<AdbDeviceRecord> devices, CancellationToken ct)
    {
        AdbDeviceRecord onlineUsb = devices.FirstOrDefault(d =>
            string.Equals(d.State, "device", StringComparison.OrdinalIgnoreCase) &&
            !IsWirelessSerial(d.Serial));

        AdbDeviceRecord onlineWireless = devices.FirstOrDefault(d =>
            string.Equals(d.State, "device", StringComparison.OrdinalIgnoreCase) &&
            IsWirelessSerial(d.Serial));

        AdbDeviceRecord unauthorizedUsb = devices.FirstOrDefault(d =>
            string.Equals(d.State, "unauthorized", StringComparison.OrdinalIgnoreCase) &&
            !IsWirelessSerial(d.Serial));

        TransitionResult<DeviceConnectionState>? transition = null;
        string? targetSerial = null;
        bool scheduleDisconnectDebounce = false;

        lock (_lifecycleLock)
        {
            if (!string.IsNullOrEmpty(onlineWireless.Serial) &&
                (_lifecycle.CurrentState is DeviceConnectionState.WirelessConnecting or DeviceConnectionState.WirelessPairing or DeviceConnectionState.WirelessConnected ||
                 string.IsNullOrEmpty(onlineUsb.Serial)))
            {
                CancelPendingDisconnectDebounce();
                targetSerial = onlineWireless.Serial;
                if (!string.Equals(_activeSessionSerial, targetSerial, StringComparison.Ordinal) ||
                    _lifecycle.CurrentState != DeviceConnectionState.WirelessConnected)
                {
                    transition = _lifecycle.Apply(new DeviceEvent.WirelessConnected(targetSerial));
                }
            }
            else if (!string.IsNullOrEmpty(onlineUsb.Serial))
            {
                CancelPendingDisconnectDebounce();
                targetSerial = onlineUsb.Serial;
                bool keepPendingWirelessHandoff =
                    _lifecycle.CurrentState is DeviceConnectionState.WirelessConnecting or DeviceConnectionState.WirelessPairing &&
                    (_activeSessionSerial is null ||
                     string.Equals(_activeSessionSerial, targetSerial, StringComparison.Ordinal));

                if (!keepPendingWirelessHandoff &&
                    (!string.Equals(_activeSessionSerial, targetSerial, StringComparison.Ordinal) ||
                     _lifecycle.CurrentState != DeviceConnectionState.UsbConnected))
                {
                    transition = _lifecycle.Apply(new DeviceEvent.UsbAttached(targetSerial, Authorized: true));
                }
            }
            else if (!string.IsNullOrEmpty(unauthorizedUsb.Serial))
            {
                CancelPendingDisconnectDebounce();
                if (_lifecycle.CurrentState != DeviceConnectionState.Unauthorized)
                {
                    transition = _lifecycle.Apply(new DeviceEvent.UsbAttached(unauthorizedUsb.Serial, Authorized: false));
                }
            }
            else if (_lifecycle.CurrentState is DeviceConnectionState.UsbConnected or DeviceConnectionState.Unauthorized or DeviceConnectionState.WirelessConnected)
            {
                scheduleDisconnectDebounce = true;
            }
        }

        if (scheduleDisconnectDebounce)
        {
            ScheduleDebouncedDisconnect(ct);
            return;
        }

        if (transition is null)
        {
            return;
        }

        TransitionResult<DeviceConnectionState> result = transition.Value;
        await UpdateUiAsync(() =>
        {
            if (_pipelineInitialized || result.Action != DeviceAction.StartMirroring)
            {
                _viewModel.StatusText = result.StatusMessage;
            }
            else if (_pipelineUnavailableStatus is not null)
            {
                _viewModel.StatusText = _pipelineUnavailableStatus;
            }
        }).ConfigureAwait(false);

        if (result.Action == DeviceAction.StartMirroring && !string.IsNullOrEmpty(targetSerial))
        {
            await StartMirroringSessionAsync(targetSerial, ct).ConfigureAwait(false);
        }
        else if (result.Action == DeviceAction.StopMirroring)
        {
            await StopMirroringSessionAsync().ConfigureAwait(false);
        }
    }

    private void CancelPendingDisconnectDebounce()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _disconnectDebounceCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void ScheduleDebouncedDisconnect(CancellationToken appCt)
    {
        var newCts = CancellationTokenSource.CreateLinkedTokenSource(appCt);
        CancellationTokenSource? previous = Interlocked.Exchange(ref _disconnectDebounceCts, newCts);
        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }

        CancellationToken token = newCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(5000), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            TransitionResult<DeviceConnectionState>? transition = null;
            lock (_lifecycleLock)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                if (_lifecycle.CurrentState is DeviceConnectionState.UsbConnected or DeviceConnectionState.Unauthorized)
                {
                    string detachedSerial = _activeSessionSerial ?? _lifecycle.ActiveSerial ?? string.Empty;
                    transition = _lifecycle.Apply(new DeviceEvent.UsbDetached(detachedSerial));
                }
                else if (_lifecycle.CurrentState == DeviceConnectionState.WirelessConnected)
                {
                    transition = _lifecycle.Apply(new DeviceEvent.WirelessDisconnected("Device disconnected"));
                }
            }

            if (transition is null)
            {
                return;
            }

            await UpdateUiAsync(() => _viewModel.StatusText = transition.Value.StatusMessage).ConfigureAwait(false);
            if (transition.Value.Action == DeviceAction.StopMirroring)
            {
                await StopMirroringSessionAsync().ConfigureAwait(false);
            }
        }, token);
    }

    private async Task StartMirroringSessionAsync(string serial, CancellationToken ct)
    {
        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_lifecycleLock)
            {
                if (string.Equals(_activeSessionSerial, serial, StringComparison.Ordinal) && _sessionHost is not null)
                {
                    return;
                }
            }

            await StopMirroringSessionUnlockedAsync().ConfigureAwait(false);

            string serverPath = ResolveScrcpyServerPath();
            if (!File.Exists(serverPath))
            {
                await UpdateUiAsync(() =>
                {
                    _viewModel.ActiveSerial = serial;
                    _viewModel.StatusText =
                        $"Connected ({serial}), missing scrcpy-server. Run scripts/fetch-native-deps.ps1.";
                }).ConfigureAwait(false);
                return;
            }

            StreamProfile profile = await DetectStreamProfileAsync(serial, ct).ConfigureAwait(false);
            var host = new ScrcpySessionHost(_adb, _packetQueue);
            try
            {
                _packetQueue.Clear();
                try
                {
                    await host.StartAsync(
                        serial,
                        serverPath,
                        DefaultScrcpyPort,
                        maxFps: profile.MaxFps,
                        bitRate: profile.BitRate,
                        maxSize: profile.MaxSize,
                        enableAudio: true,
                        videoCodec: profile.PreferredCodec,
                        onVideoHeaderReady: meta =>
                        {
                            if (_pipelineInitialized)
                            {
                                _pipeline.ConfigureCodec(meta.CodecId);
                            }
                        },
                        ct: ct).ConfigureAwait(false);
                }
                catch (Exception) when (!ct.IsCancellationRequested && profile.PreferredCodec != "h264")
                {
                    await host.DisposeAsync().ConfigureAwait(false);
                    host = new ScrcpySessionHost(_adb, _packetQueue);
                    _packetQueue.Clear();
                    await host.StartAsync(
                        serial,
                        serverPath,
                        DefaultScrcpyPort,
                        maxFps: profile.MaxFps,
                        bitRate: profile.BitRate,
                        maxSize: profile.MaxSize,
                        enableAudio: true,
                        videoCodec: "h264",
                        onVideoHeaderReady: meta =>
                        {
                            if (_pipelineInitialized)
                            {
                                _pipeline.ConfigureCodec(meta.CodecId);
                            }
                        },
                        ct: ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                host.SessionEnded += reason => _ = HandleSessionEndedAsync(serial, reason);
                _sessionHost = host;
                lock (_lifecycleLock)
                {
                    _activeSessionSerial = serial;
                }

                if (TrySplitHostPort(serial, out string ip, out int port))
                {
                    string model = string.IsNullOrWhiteSpace(host.DeviceName) ? serial : host.DeviceName;
                    await _deviceStore.UpsertAsync(new SavedDeviceRecord(serial, model, ip, port), ct)
                        .ConfigureAwait(false);
                }

                await UpdateUiAsync(() =>
                {
                    _viewModel.ActiveSerial = serial;
                    _viewModel.IsPhoneScreenOff = false;
                    if (_pipelineInitialized)
                    {
                        string label = string.IsNullOrWhiteSpace(host.DeviceName) ? serial : $"{host.DeviceName} ({serial})";
                        _viewModel.StatusText = $"Mirroring {label}";
                    }
                    else if (_pipelineUnavailableStatus is not null)
                    {
                        _viewModel.StatusText = _pipelineUnavailableStatus;
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await host.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await host.DisposeAsync().ConfigureAwait(false);
                lock (_lifecycleLock)
                {
                    _activeSessionSerial = null;
                }

                await UpdateUiAsync(() =>
                {
                    _viewModel.ActiveSerial = serial;
                    _viewModel.StatusText = $"Stream start failed for {serial}: {ex.Message}";
                }).ConfigureAwait(false);
            }
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task StopMirroringSessionAsync()
    {
        await _sessionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopMirroringSessionUnlockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task StopMirroringSessionUnlockedAsync()
    {
        ScrcpySessionHost? existing = Interlocked.Exchange(ref _sessionHost, null);
        lock (_lifecycleLock)
        {
            _activeSessionSerial = null;
        }

        if (existing is not null)
        {
            await existing.DisposeAsync().ConfigureAwait(false);
        }

        await UpdateUiAsync(() =>
        {
            _viewModel.ActiveSerial = null;
            _viewModel.IsPhoneScreenOff = false;
            _viewModel.Packages.Clear();
        }).ConfigureAwait(false);
    }

    private async void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        ModifierKeys modifiers = Keyboard.Modifiers;

        if (modifiers == ModifierKeys.Alt && key == Key.H)
        {
            _viewModel.ToggleMicroBar();
            e.Handled = true;
            return;
        }

        if (modifiers == ModifierKeys.None && key == Key.F11)
        {
            _viewModel.ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (modifiers == ModifierKeys.None && key == Key.Escape && _viewModel.IsFullscreen)
        {
            _viewModel.ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (modifiers == ModifierKeys.None && key == Key.F12)
        {
            _viewModel.ToggleDiagnostics();
            e.Handled = true;
            return;
        }

        if (modifiers == ModifierKeys.Control && key == Key.D)
        {
            _viewModel.ToggleDrawer();
            e.Handled = true;
            return;
        }

        if (modifiers == ModifierKeys.Control && key == Key.O)
        {
            e.Handled = true;
            await TogglePhoneScreenPowerAsync().ConfigureAwait(true);
        }
    }

    private void ApplyFullscreenWindowChrome(bool fullscreen)
    {
        if (fullscreen)
        {
            _preFullscreenWindowState = WindowState;
            _preFullscreenWindowStyle = WindowStyle;
            if (WindowState == WindowState.Maximized)
            {
                // Force WPF to recalculate full-monitor work area so taskbar is covered.
                WindowState = WindowState.Normal;
            }
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            _pipeline.SetAspectFill(true);
        }
        else
        {
            _pipeline.SetAspectFill(false);
            WindowStyle = _preFullscreenWindowStyle;
            WindowState = _preFullscreenWindowState;
        }
    }

    private void OnToggleFullscreenClick(object sender, RoutedEventArgs e) =>
        _viewModel.ToggleFullscreen();

    private async void OnGoWirelessClick(object sender, RoutedEventArgs e)
    {
        if (_isWirelessActionRunning)
        {
            return;
        }

        string? serial = _viewModel.ActiveSerial;
        if (string.IsNullOrWhiteSpace(serial) || IsWirelessSerial(serial))
        {
            _viewModel.StatusText = string.IsNullOrWhiteSpace(serial)
                ? "Connect a USB device first before switching to wireless."
                : $"Already connected wirelessly ({serial}).";
            return;
        }

        _isWirelessActionRunning = true;
        CancellationToken ct = _appCts?.Token ?? CancellationToken.None;
        try
        {
            string? ip = await _adb.GetWlanIpAsync(serial, ct).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(ip))
            {
                _viewModel.StatusText = "Unable to detect device wlan0 IP. Connect phone to Wi-Fi.";
                return;
            }

            TransitionResult<DeviceConnectionState> handoff;
            lock (_lifecycleLock)
            {
                handoff = _lifecycle.Apply(new DeviceEvent.WirelessHandoffRequested(ip, DefaultWirelessPort));
            }

            _viewModel.StatusText = handoff.StatusMessage;

            AdbCommandResult tcpipResult = await _adb.EnableTcpIpAsync(serial, DefaultWirelessPort, ct).ConfigureAwait(true);
            if (tcpipResult.ExitCode != 0)
            {
                lock (_lifecycleLock)
                {
                    _lifecycle.Apply(new DeviceEvent.WirelessDisconnected(tcpipResult.StdErr));
                }

                _viewModel.StatusText = $"Failed to enable TCP/IP mode: {tcpipResult.StdErr.Trim()}";
                return;
            }

            await Task.Delay(500, ct).ConfigureAwait(true);

            string endpoint = string.Create(CultureInfo.InvariantCulture, $"{ip}:{DefaultWirelessPort}");
            AdbCommandResult connectResult = await _adb.ConnectAsync(endpoint, ct).ConfigureAwait(true);
            if (connectResult.ExitCode != 0 ||
                connectResult.StdOut.Contains("unable", StringComparison.OrdinalIgnoreCase) ||
                connectResult.StdOut.Contains("failed", StringComparison.OrdinalIgnoreCase))
            {
                lock (_lifecycleLock)
                {
                    _lifecycle.Apply(new DeviceEvent.WirelessDisconnected(connectResult.StdOut));
                }

                _viewModel.StatusText = $"Wireless connect failed: {FormatCommandOutput(connectResult)}";
                return;
            }

            ScrcpySessionHost? host = _sessionHost;
            string model = string.IsNullOrWhiteSpace(host?.DeviceName) ? serial : host.DeviceName;
            await _deviceStore.UpsertAsync(new SavedDeviceRecord(serial, model, ip, DefaultWirelessPort), ct)
                .ConfigureAwait(true);

            _viewModel.StatusText = $"Wireless ready at {endpoint}. You can unplug USB.";
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on teardown.
        }
        catch (Exception ex)
        {
            _viewModel.StatusText = $"Wireless handoff failed: {ex.Message}";
        }
        finally
        {
            _isWirelessActionRunning = false;
        }
    }

    private async void OnTogglePhoneScreenClick(object sender, RoutedEventArgs e) =>
        await TogglePhoneScreenPowerAsync().ConfigureAwait(true);

    private void OnToggleDrawerClick(object sender, RoutedEventArgs e) =>
        _viewModel.ToggleDrawer();

    private async Task TogglePhoneScreenPowerAsync()
    {
        ScrcpySessionHost? host = _sessionHost;
        if (host is null)
        {
            _viewModel.StatusText = "Connect a mirroring session before toggling phone screen power.";
            return;
        }

        bool previousState = _viewModel.IsPhoneScreenOff;
        _viewModel.TogglePhoneScreenOff();
        bool screenOn = !_viewModel.IsPhoneScreenOff;

        try
        {
            await host.SetDisplayPowerAsync(screenOn, _appCts?.Token ?? CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            _viewModel.IsPhoneScreenOff = previousState;
        }
        catch (Exception ex)
        {
            _viewModel.IsPhoneScreenOff = previousState;
            _viewModel.StatusText = $"Screen power command failed: {ex.Message}";
        }
    }

    private async void OnPairAndConnectClick(object sender, RoutedEventArgs e)
    {
        if (_isWirelessActionRunning)
        {
            return;
        }

        string pairEndpoint = PairEndpointBox.Text.Trim();
        string pairingCode = PairingCodeBox.Text.Trim();
        string connectEndpoint = ConnectEndpointBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(pairEndpoint) || string.IsNullOrWhiteSpace(pairingCode))
        {
            ShellOutputBox.Text = "Enter both Pair IP:Port and the 6-digit pairing code.";
            return;
        }

        if (string.IsNullOrWhiteSpace(connectEndpoint))
        {
            connectEndpoint = pairEndpoint;
        }

        _isWirelessActionRunning = true;
        CancellationToken ct = _appCts?.Token ?? CancellationToken.None;
        try
        {
            TransitionResult<DeviceConnectionState> pairingState;
            lock (_lifecycleLock)
            {
                pairingState = _lifecycle.Apply(new DeviceEvent.PairRequested(pairEndpoint, pairingCode));
            }

            _viewModel.StatusText = pairingState.StatusMessage;

            AdbCommandResult pairResult = await _adb.PairAsync(pairEndpoint, pairingCode, ct).ConfigureAwait(true);
            ShellOutputBox.Text = FormatCommandOutput(pairResult);

            if (pairResult.ExitCode != 0 ||
                pairResult.StdOut.Contains("Failed", StringComparison.OrdinalIgnoreCase))
            {
                TransitionResult<DeviceConnectionState> failed;
                lock (_lifecycleLock)
                {
                    failed = _lifecycle.Apply(new DeviceEvent.PairFailed(FormatCommandOutput(pairResult)));
                }

                _viewModel.StatusText = failed.StatusMessage;
                return;
            }

            TransitionResult<DeviceConnectionState> paired;
            lock (_lifecycleLock)
            {
                paired = _lifecycle.Apply(new DeviceEvent.PairSucceeded());
            }

            _viewModel.StatusText = paired.StatusMessage;

            AdbCommandResult connectResult = await _adb.ConnectAsync(connectEndpoint, ct).ConfigureAwait(true);
            ShellOutputBox.Text = $"{ShellOutputBox.Text}{Environment.NewLine}{FormatCommandOutput(connectResult)}".Trim();

            if (connectResult.ExitCode != 0 ||
                connectResult.StdOut.Contains("unable", StringComparison.OrdinalIgnoreCase) ||
                connectResult.StdOut.Contains("failed", StringComparison.OrdinalIgnoreCase))
            {
                TransitionResult<DeviceConnectionState> disconnected;
                lock (_lifecycleLock)
                {
                    disconnected = _lifecycle.Apply(new DeviceEvent.WirelessDisconnected(FormatCommandOutput(connectResult)));
                }

                _viewModel.StatusText = disconnected.StatusMessage;
                return;
            }

            if (TrySplitHostPort(connectEndpoint, out string ip, out int port))
            {
                await _deviceStore.UpsertAsync(new SavedDeviceRecord(connectEndpoint, connectEndpoint, ip, port), ct)
                    .ConfigureAwait(true);
            }

            TransitionResult<DeviceConnectionState> connected;
            lock (_lifecycleLock)
            {
                connected = _lifecycle.Apply(new DeviceEvent.WirelessConnected(connectEndpoint));
            }

            _viewModel.StatusText = connected.StatusMessage;

            if (connected.Action == DeviceAction.StartMirroring)
            {
                await StartMirroringSessionAsync(connectEndpoint, ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on teardown.
        }
        catch (Exception ex)
        {
            _viewModel.StatusText = $"Pair/connect failed: {ex.Message}";
            ShellOutputBox.Text = ex.Message;
        }
        finally
        {
            _isWirelessActionRunning = false;
        }
    }

    private async void OnShellCommandBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ExecuteShellCommandAsync().ConfigureAwait(true);
        }
    }

    private async void OnRunShellClick(object sender, RoutedEventArgs e) =>
        await ExecuteShellCommandAsync().ConfigureAwait(true);

    private async Task ExecuteShellCommandAsync()
    {
        string? serial = _viewModel.ActiveSerial;
        string command = ShellCommandBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(serial))
        {
            ShellOutputBox.Text = "No active ADB device connected.";
            return;
        }

        if (string.IsNullOrWhiteSpace(command))
        {
            ShellOutputBox.Text = "Enter an ADB shell command.";
            return;
        }

        try
        {
            AdbCommandResult result = await _adb.ShellAsync(serial, command, _appCts?.Token ?? CancellationToken.None)
                .ConfigureAwait(true);
            string output = FormatCommandOutput(result);
            ShellOutputBox.Text = string.IsNullOrWhiteSpace(output)
                ? $"[exit {result.ExitCode}]"
                : $"[exit {result.ExitCode}]{Environment.NewLine}{output}";
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on teardown.
        }
        catch (Exception ex)
        {
            ShellOutputBox.Text = ex.Message;
        }
    }

    private async void OnLoadPackagesClick(object sender, RoutedEventArgs e) =>
        await LoadUserZeroPackagesAsync().ConfigureAwait(true);

    private async Task LoadUserZeroPackagesAsync()
    {
        if (_isPackageActionRunning)
        {
            return;
        }

        string? serial = _viewModel.ActiveSerial;
        if (string.IsNullOrWhiteSpace(serial))
        {
            ShellOutputBox.Text = "Connect a device before loading packages.";
            return;
        }

        _isPackageActionRunning = true;
        try
        {
            IReadOnlyList<string> packages = await _debloatService
                .ListUserZeroPackagesAsync(serial, _appCts?.Token ?? CancellationToken.None)
                .ConfigureAwait(true);

            _viewModel.Packages.Clear();
            foreach (string pkg in packages)
            {
                _viewModel.Packages.Add(pkg);
            }

            _packagesView.Refresh();
            ShellOutputBox.Text = $"Loaded {packages.Count} user-0 packages from {serial}.";
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on teardown.
        }
        catch (Exception ex)
        {
            ShellOutputBox.Text = $"Failed to load packages: {ex.Message}";
        }
        finally
        {
            _isPackageActionRunning = false;
        }
    }

    private async void OnSafeUninstallClick(object sender, RoutedEventArgs e)
    {
        if (_isPackageActionRunning)
        {
            return;
        }

        string? serial = _viewModel.ActiveSerial;
        string packageName = GetSelectedPackageName();
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(packageName))
        {
            ShellOutputBox.Text = "Connect a device and select or enter a package name.";
            return;
        }

        _isPackageActionRunning = true;
        try
        {
            DebloatActionResult result = await _debloatService
                .SafeUninstallAsync(serial, packageName, _appCts?.Token ?? CancellationToken.None)
                .ConfigureAwait(true);

            ShellOutputBox.Text = result.Message;
            _viewModel.StatusText = result.Message;

            if (result.Succeeded)
            {
                _viewModel.Packages.Remove(packageName);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on teardown.
        }
        catch (Exception ex)
        {
            ShellOutputBox.Text = $"Safe uninstall failed: {ex.Message}";
        }
        finally
        {
            _isPackageActionRunning = false;
        }
    }

    private async void OnRestorePackageClick(object sender, RoutedEventArgs e)
    {
        if (_isPackageActionRunning)
        {
            return;
        }

        string? serial = _viewModel.ActiveSerial;
        string packageName = GetSelectedPackageName();
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(packageName))
        {
            ShellOutputBox.Text = "Connect a device and select or enter a package name.";
            return;
        }

        _isPackageActionRunning = true;
        try
        {
            DebloatActionResult result = await _debloatService
                .RestoreAsync(serial, packageName, _appCts?.Token ?? CancellationToken.None)
                .ConfigureAwait(true);

            ShellOutputBox.Text = result.Message;
            _viewModel.StatusText = result.Message;

            if (result.Succeeded && !_viewModel.Packages.Contains(packageName))
            {
                _viewModel.Packages.Add(packageName);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on teardown.
        }
        catch (Exception ex)
        {
            ShellOutputBox.Text = $"Restore failed: {ex.Message}";
        }
        finally
        {
            _isPackageActionRunning = false;
        }
    }

    private void OnPackageFilterTextChanged(object sender, TextChangedEventArgs e) =>
        _packagesView.Refresh();

    private void OnPackageListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PackageListBox.SelectedItem is string selected)
        {
            PackageNameBox.Text = selected;
        }
    }

    private bool FilterPackageItem(object item)
    {
        if (item is not string packageName)
        {
            return false;
        }

        string filter = PackageFilterBox.Text.Trim();
        return string.IsNullOrEmpty(filter) ||
               packageName.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private string GetSelectedPackageName()
    {
        string typed = PackageNameBox.Text.Trim();
        if (!string.IsNullOrEmpty(typed))
        {
            return typed;
        }

        return PackageListBox.SelectedItem as string ?? string.Empty;
    }

    private Task UpdateUiAsync(Action action)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return Task.CompletedTask;
        }

        CancellationToken token;
        try
        {
            token = _appCts?.Token ?? CancellationToken.None;
        }
        catch (ObjectDisposedException)
        {
            return Task.CompletedTask;
        }

        if (token.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        return UpdateUiCoreAsync(action, token);
    }

    private async Task UpdateUiCoreAsync(Action action, CancellationToken token)
    {
        try
        {
            await Dispatcher.InvokeAsync(action, DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Window is shutting down.
        }
    }

    private static bool IsWirelessSerial(string serial) =>
        serial.Contains(':', StringComparison.Ordinal);

    private static bool TrySplitHostPort(string endpoint, out string ip, out int port)
    {
        int colonIndex = endpoint.LastIndexOf(':');
        if (colonIndex <= 0 || colonIndex >= endpoint.Length - 1)
        {
            ip = string.Empty;
            port = 0;
            return false;
        }

        ip = endpoint[..colonIndex];
        return int.TryParse(endpoint[(colonIndex + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port) &&
               port is >= 1 and <= 65535;
    }

    private static string FormatCommandOutput(AdbCommandResult result)
    {
        string stdOut = result.StdOut.Trim();
        string stdErr = result.StdErr.Trim();

        if (!string.IsNullOrEmpty(stdOut) && !string.IsNullOrEmpty(stdErr))
        {
            return $"{stdOut}{Environment.NewLine}{stdErr}";
        }

        return !string.IsNullOrEmpty(stdOut) ? stdOut : stdErr;
    }

    private async Task HandleSessionEndedAsync(string serial, string reason)
    {
        CancellationToken ct = _appCts?.Token ?? CancellationToken.None;
        if (ct.IsCancellationRequested || Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _isReconnecting, 1, 0) != 0)
        {
            return;
        }

        try
        {
            string? currentSerial;
            lock (_lifecycleLock)
            {
                currentSerial = _activeSessionSerial;
            }

            if (!string.Equals(currentSerial, serial, StringComparison.Ordinal))
            {
                return;
            }

            await UpdateUiAsync(() => _viewModel.StatusText = $"Stream interrupted ({reason}); reconnecting...").ConfigureAwait(false);
            for (int attempt = 1; attempt <= 10 && !ct.IsCancellationRequested; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(attempt == 1 ? 600 : 1500), ct).ConfigureAwait(false);

                bool stillConnected;
                lock (_lifecycleLock)
                {
                    stillConnected =
                        (_activeSessionSerial is null || string.Equals(_activeSessionSerial, serial, StringComparison.Ordinal)) &&
                        _lifecycle.CurrentState is DeviceConnectionState.UsbConnected or DeviceConnectionState.WirelessConnected;
                }

                if (!stillConnected || ct.IsCancellationRequested)
                {
                    return;
                }

                if (IsWirelessSerial(serial))
                {
                    _ = await _adb.ConnectAsync(serial, ct).ConfigureAwait(false);
                }

                await StopMirroringSessionAsync().ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                await StartMirroringSessionAsync(serial, ct).ConfigureAwait(false);

                bool live;
                lock (_lifecycleLock)
                {
                    live = string.Equals(_activeSessionSerial, serial, StringComparison.Ordinal) &&
                           _sessionHost is not null;
                }

                if (live)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            await UpdateUiAsync(() => _viewModel.StatusText = $"Reconnect pending ({ex.Message})").ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _isReconnecting, 0);
        }
    }

    private async Task<StreamProfile> DetectStreamProfileAsync(string serial, CancellationToken ct)
    {
        bool isWireless = serial.Contains(':', StringComparison.Ordinal);
        try
        {
            AdbCommandResult res = await _adb.ShellAsync(
                serial,
                "getprop ro.board.platform; getprop ro.soc.model; nproc",
                ct).ConfigureAwait(false);
            string[] lines = res.StdOut.Split(['\r', '\n'], StringSplitOptions.None);
            string? board = lines.Length > 0 ? lines[0].Trim() : null;
            string? soc = lines.Length > 1 ? lines[1].Trim() : null;
            int cores = lines.Length > 2 && int.TryParse(lines[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                ? parsed
                : 8;
            return StreamProfileSelector.Select(board, soc, cores, isWireless);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return StreamProfileSelector.Select(null, null, 4, isWireless);
        }
    }

    private static string ResolveScrcpyServerPath()
    {
        string appBase = Path.Combine(AppContext.BaseDirectory, "scrcpy-server");
        if (File.Exists(appBase))
        {
            return appBase;
        }

        string appNative = Path.Combine(AppContext.BaseDirectory, "native-deps", "scrcpy-server");
        if (File.Exists(appNative))
        {
            return appNative;
        }

        string cwdNative = Path.Combine(Environment.CurrentDirectory, "native-deps", "scrcpy-server");
        if (File.Exists(cwdNative))
        {
            return cwdNative;
        }

        DirectoryInfo? probe = new DirectoryInfo(AppContext.BaseDirectory);
        for (int depth = 0; depth < 6 && probe is not null; depth++)
        {
            string candidate = Path.Combine(probe.FullName, "native-deps", "scrcpy-server");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            probe = probe.Parent;
        }

        return appBase;
    }
}
