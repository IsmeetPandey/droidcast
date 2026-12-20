using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using DroidCast.Core.Devices;
using DroidCast.Core.Diagnostics;
using DroidCast.Core.Protocol;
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
    private readonly LatestFrameMailbox _mailbox;
    private readonly D3D11VideoPipeline _pipeline;
    private readonly DeviceLifecycleStateMachine _lifecycle;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly ICollectionView _packagesView;

    private CancellationTokenSource? _appCts;
    private ScrcpySessionHost? _sessionHost;
    private string? _activeSessionSerial;
    private Task? _renderTask;
    private Task? _deviceTrackerTask;
    private DispatcherTimer? _diagTimer;
    private bool _pipelineInitialized;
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
        _mailbox = new LatestFrameMailbox();
        _pipeline = new D3D11VideoPipeline();
        _lifecycle = new DeviceLifecycleStateMachine();

        _packagesView = CollectionViewSource.GetDefaultView(_viewModel.Packages);
        _packagesView.Filter = FilterPackageItem;
        PackageListBox.ItemsSource = _packagesView;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        VideoHost.Resized += OnVideoHostResized;

        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;
        LocationChanged += (_, _) => SyncDiagnosticsPopup();
        SizeChanged += (_, _) => SyncDiagnosticsPopup();
        StateChanged += (_, _) => SyncDiagnosticsPopup();
        Activated += (_, _) => SyncDiagnosticsPopup();
        Deactivated += (_, _) => SyncDiagnosticsPopup();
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
        }
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        _appCts = new CancellationTokenSource();

        try
        {
            int initialWidth = Math.Max(1, (int)Math.Ceiling(VideoHost.ActualWidth));
            int initialHeight = Math.Max(1, (int)Math.Ceiling(VideoHost.ActualHeight));
            _pipeline.Initialize(VideoHost.Handle, initialWidth, initialHeight);
            _pipelineInitialized = true;

            _renderTask = Task.Factory.StartNew(
                () => RunRenderLoop(_appCts.Token),
                _appCts.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            _viewModel.StatusText =
                $"Video pipeline unavailable: {ex.Message} (run scripts/fetch-native-deps.ps1)";
        }

        _diagTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _diagTimer.Tick += (_, _) => RefreshDiagnosticsHud();
        _diagTimer.Start();

        SyncDiagnosticsPopup();
        _deviceTrackerTask = RunDeviceTrackingLoopAsync(_appCts.Token);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _pipelineInitialized = false;
        _diagTimer?.Stop();
        DiagnosticsPopup.IsOpen = false;

        _appCts?.Cancel();

        ScrcpySessionHost? host = Interlocked.Exchange(ref _sessionHost, null);
        if (host is not null)
        {
            try
            {
                Task.Run(async () => await host.DisposeAsync().ConfigureAwait(false))
                    .Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is AggregateException or OperationCanceledException or ObjectDisposedException)
            {
                // Best-effort bounded teardown on window close.
            }
        }

        WaitBounded(_renderTask);
        WaitBounded(_deviceTrackerTask);

        _pipeline.Dispose();
        _deviceStore.Dispose();
        _historyStore.Dispose();
        _sessionGate.Dispose();
        _appCts?.Dispose();
        _appCts = null;
    }

    private static void WaitBounded(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            task.Wait(TimeSpan.FromSeconds(1));
        }
        catch (Exception ex) when (ex is AggregateException or OperationCanceledException)
        {
            // Expected during cancellation teardown.
        }
    }

    private void OnVideoHostResized(int width, int height)
    {
        if (_pipelineInitialized)
        {
            _pipeline.Resize(width, height);
        }
    }

    private void RunRenderLoop(CancellationToken ct)
    {
        byte[] frameBuffer = new byte[ScrcpyFrameParser.MaxFrameBytes];

        while (!ct.IsCancellationRequested)
        {
            if (_mailbox.TryTakeLatest(frameBuffer, out ScrcpyPacketMeta meta, out int length, out double socketReadMs))
            {
                _pipeline.DecodeAndPresent(
                    frameBuffer.AsSpan(0, length),
                    meta,
                    socketReadMs,
                    _mailbox.DroppedOverwriteCount);
            }
            else
            {
                Thread.Sleep(1);
            }
        }
    }

    private void RefreshDiagnosticsHud()
    {
        FrameTimingSnapshot snapshot = _pipeline.LastSnapshot;
        BottleneckStage bottleneck = LatencyBudgetAnalyzer.ClassifyBottleneck(in snapshot);

        _viewModel.DiagnosticsText = string.Create(
            CultureInfo.InvariantCulture,
            $"FPS {snapshot.RenderFps:F1} (Cap {snapshot.CaptureFps:F1}) | Read {snapshot.SocketReadMs:F2} ms | Dec {snapshot.DecodeMs:F2} ms | Pres {snapshot.PresentMs:F2} ms | Drops {snapshot.MailboxDrops} | Err {snapshot.DecodeErrors} | Bottleneck {bottleneck}");
    }

    private void SyncDiagnosticsPopup()
    {
        bool shouldShow = _viewModel.IsDiagnosticsVisible &&
                          IsLoaded &&
                          WindowState != WindowState.Minimized &&
                          IsActive;

        if (!shouldShow)
        {
            DiagnosticsPopup.IsOpen = false;
            return;
        }

        DiagnosticsPopup.IsOpen = true;
        double offset = DiagnosticsPopup.HorizontalOffset;
        DiagnosticsPopup.HorizontalOffset = offset + 0.1;
        DiagnosticsPopup.HorizontalOffset = offset;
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
                            _ = TryAutoReconnectLastWirelessAsync(ct);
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

        if (!string.IsNullOrEmpty(onlineWireless.Serial) &&
            (_lifecycle.CurrentState is DeviceConnectionState.WirelessConnecting or DeviceConnectionState.WirelessPairing or DeviceConnectionState.WirelessConnected ||
             string.IsNullOrEmpty(onlineUsb.Serial)))
        {
            targetSerial = onlineWireless.Serial;
            if (!string.Equals(_activeSessionSerial, targetSerial, StringComparison.Ordinal) ||
                _lifecycle.CurrentState != DeviceConnectionState.WirelessConnected)
            {
                transition = _lifecycle.Apply(new DeviceEvent.WirelessConnected(targetSerial));
            }
        }
        else if (!string.IsNullOrEmpty(onlineUsb.Serial))
        {
            targetSerial = onlineUsb.Serial;
            bool keepPendingWirelessHandoff =
                _lifecycle.CurrentState == DeviceConnectionState.WirelessConnecting &&
                string.Equals(_activeSessionSerial, targetSerial, StringComparison.Ordinal);

            if (!keepPendingWirelessHandoff &&
                (!string.Equals(_activeSessionSerial, targetSerial, StringComparison.Ordinal) ||
                 _lifecycle.CurrentState != DeviceConnectionState.UsbConnected))
            {
                transition = _lifecycle.Apply(new DeviceEvent.UsbAttached(targetSerial, Authorized: true));
            }
        }
        else if (!string.IsNullOrEmpty(unauthorizedUsb.Serial))
        {
            if (_lifecycle.CurrentState != DeviceConnectionState.Unauthorized)
            {
                transition = _lifecycle.Apply(new DeviceEvent.UsbAttached(unauthorizedUsb.Serial, Authorized: false));
            }
        }
        else if (_lifecycle.CurrentState is DeviceConnectionState.UsbConnected or DeviceConnectionState.Unauthorized)
        {
            string detachedSerial = _activeSessionSerial ?? _lifecycle.ActiveSerial ?? string.Empty;
            transition = _lifecycle.Apply(new DeviceEvent.UsbDetached(detachedSerial));
        }
        else if (_lifecycle.CurrentState == DeviceConnectionState.WirelessConnected)
        {
            transition = _lifecycle.Apply(new DeviceEvent.WirelessDisconnected("Device disconnected"));
        }

        if (transition is null)
        {
            return;
        }

        TransitionResult<DeviceConnectionState> result = transition.Value;
        await UpdateUiAsync(() =>
        {
            _viewModel.StatusText = result.StatusMessage;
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

    private async Task StartMirroringSessionAsync(string serial, CancellationToken ct)
    {
        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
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

            var host = new ScrcpySessionHost(_adb, _mailbox);
            try
            {
                await host.StartAsync(serial, serverPath, DefaultScrcpyPort, ct: ct).ConfigureAwait(false);
                _sessionHost = host;
                _activeSessionSerial = serial;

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
                    string label = string.IsNullOrWhiteSpace(host.DeviceName) ? serial : $"{host.DeviceName} ({serial})";
                    _viewModel.StatusText = $"Mirroring {label}";
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await host.DisposeAsync().ConfigureAwait(false);
                _activeSessionSerial = null;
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
        _activeSessionSerial = null;

        if (existing is not null)
        {
            await existing.DisposeAsync().ConfigureAwait(false);
        }

        await UpdateUiAsync(() =>
        {
            _viewModel.ActiveSerial = null;
            _viewModel.IsPhoneScreenOff = false;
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
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = _preFullscreenWindowStyle;
            WindowState = _preFullscreenWindowState;
        }
    }

    private async void OnGoWirelessClick(object sender, RoutedEventArgs e)
    {
        string? serial = _viewModel.ActiveSerial;
        if (string.IsNullOrWhiteSpace(serial) || IsWirelessSerial(serial))
        {
            _viewModel.StatusText = string.IsNullOrWhiteSpace(serial)
                ? "Connect a USB device first before switching to wireless."
                : $"Already connected wirelessly ({serial}).";
            return;
        }

        CancellationToken ct = _appCts?.Token ?? CancellationToken.None;
        try
        {
            string? ip = await _adb.GetWlanIpAsync(serial, ct).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(ip))
            {
                _viewModel.StatusText = "Unable to detect device wlan0 IP. Connect phone to Wi-Fi.";
                return;
            }

            TransitionResult<DeviceConnectionState> handoff =
                _lifecycle.Apply(new DeviceEvent.WirelessHandoffRequested(ip, DefaultWirelessPort));
            _viewModel.StatusText = handoff.StatusMessage;

            AdbCommandResult tcpipResult = await _adb.EnableTcpIpAsync(serial, DefaultWirelessPort, ct).ConfigureAwait(true);
            if (tcpipResult.ExitCode != 0)
            {
                _lifecycle.Apply(new DeviceEvent.WirelessDisconnected(tcpipResult.StdErr));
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
                _lifecycle.Apply(new DeviceEvent.WirelessDisconnected(connectResult.StdOut));
                _viewModel.StatusText = $"Wireless connect failed: {FormatCommandOutput(connectResult)}";
                return;
            }

            string model = string.IsNullOrWhiteSpace(_sessionHost?.DeviceName) ? serial : _sessionHost.DeviceName;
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
    }

    private async void OnTogglePhoneScreenClick(object sender, RoutedEventArgs e) =>
        await TogglePhoneScreenPowerAsync().ConfigureAwait(true);

    private void OnToggleDrawerClick(object sender, RoutedEventArgs e) =>
        _viewModel.ToggleDrawer();

    private async Task TogglePhoneScreenPowerAsync()
    {
        _viewModel.TogglePhoneScreenOff();
        bool screenOn = !_viewModel.IsPhoneScreenOff;

        ScrcpySessionHost? host = _sessionHost;
        if (host is null)
        {
            return;
        }

        try
        {
            await host.SetDisplayPowerAsync(screenOn, _appCts?.Token ?? CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on teardown.
        }
        catch (Exception ex)
        {
            _viewModel.StatusText = $"Screen power command failed: {ex.Message}";
        }
    }

    private async void OnPairAndConnectClick(object sender, RoutedEventArgs e)
    {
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

        CancellationToken ct = _appCts?.Token ?? CancellationToken.None;
        try
        {
            TransitionResult<DeviceConnectionState> pairingState =
                _lifecycle.Apply(new DeviceEvent.PairRequested(pairEndpoint, pairingCode));
            _viewModel.StatusText = pairingState.StatusMessage;

            AdbCommandResult pairResult = await _adb.PairAsync(pairEndpoint, pairingCode, ct).ConfigureAwait(true);
            ShellOutputBox.Text = FormatCommandOutput(pairResult);

            if (pairResult.ExitCode != 0 ||
                pairResult.StdOut.Contains("Failed", StringComparison.OrdinalIgnoreCase))
            {
                TransitionResult<DeviceConnectionState> failed =
                    _lifecycle.Apply(new DeviceEvent.PairFailed(FormatCommandOutput(pairResult)));
                _viewModel.StatusText = failed.StatusMessage;
                return;
            }

            TransitionResult<DeviceConnectionState> paired = _lifecycle.Apply(new DeviceEvent.PairSucceeded());
            _viewModel.StatusText = paired.StatusMessage;

            AdbCommandResult connectResult = await _adb.ConnectAsync(connectEndpoint, ct).ConfigureAwait(true);
            ShellOutputBox.Text = $"{ShellOutputBox.Text}{Environment.NewLine}{FormatCommandOutput(connectResult)}".Trim();

            if (connectResult.ExitCode != 0 ||
                connectResult.StdOut.Contains("unable", StringComparison.OrdinalIgnoreCase) ||
                connectResult.StdOut.Contains("failed", StringComparison.OrdinalIgnoreCase))
            {
                TransitionResult<DeviceConnectionState> disconnected =
                    _lifecycle.Apply(new DeviceEvent.WirelessDisconnected(FormatCommandOutput(connectResult)));
                _viewModel.StatusText = disconnected.StatusMessage;
                return;
            }

            if (TrySplitHostPort(connectEndpoint, out string ip, out int port))
            {
                await _deviceStore.UpsertAsync(new SavedDeviceRecord(connectEndpoint, connectEndpoint, ip, port), ct)
                    .ConfigureAwait(true);
            }

            TransitionResult<DeviceConnectionState> connected =
                _lifecycle.Apply(new DeviceEvent.WirelessConnected(connectEndpoint));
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
        string? serial = _viewModel.ActiveSerial;
        if (string.IsNullOrWhiteSpace(serial))
        {
            ShellOutputBox.Text = "Connect a device before loading packages.";
            return;
        }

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
    }

    private async void OnSafeUninstallClick(object sender, RoutedEventArgs e)
    {
        string? serial = _viewModel.ActiveSerial;
        string packageName = GetSelectedPackageName();
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(packageName))
        {
            ShellOutputBox.Text = "Connect a device and select or enter a package name.";
            return;
        }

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
    }

    private async void OnRestorePackageClick(object sender, RoutedEventArgs e)
    {
        string? serial = _viewModel.ActiveSerial;
        string packageName = GetSelectedPackageName();
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(packageName))
        {
            ShellOutputBox.Text = "Connect a device and select or enter a package name.";
            return;
        }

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

    private Task UpdateUiAsync(Action action) =>
        Dispatcher.InvokeAsync(action).Task;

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
