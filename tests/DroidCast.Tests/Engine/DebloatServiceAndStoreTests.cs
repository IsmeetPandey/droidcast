using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using DroidCast.Core.Contracts;
using DroidCast.Core.Debloat;
using DroidCast.Core.Protocol;
using DroidCast.Engine.Adb;
using DroidCast.Engine.Debloat;
using DroidCast.Engine.Storage;
using Xunit;

namespace DroidCast.Tests.Engine;

public sealed class DebloatServiceAndStoreTests : IDisposable
{
    private readonly string _tempDir;

    public DebloatServiceAndStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"droidcast-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SafeUninstallAsync_WritesBackupBeforeRunningAdb_AndBlocksCriticalPackage()
    {
        string historyPath = Path.Combine(_tempDir, "debloat-history.json");
        using var historyStore = new DebloatHistoryStore(historyPath);

        IReadOnlyList<DebloatHistoryEntry>? snapshotDuringAdb = null;
        var fakeAdb = new FakeAdbClient(async (_, _) =>
        {
            snapshotDuringAdb = await historyStore.LoadAsync();
            return new AdbCommandResult(0, "Success", string.Empty);
        });

        var service = new DebloatService(fakeAdb, historyStore);

        DebloatActionResult blockedResult = await service.SafeUninstallAsync("OP12SERIAL", "com.oplus.deepthinker");
        Assert.False(blockedResult.Succeeded);
        Assert.Equal(DebloatRiskLevel.CriticalBootloop, blockedResult.Decision?.Risk);
        Assert.Empty(fakeAdb.ShellCommands);
        Assert.Empty(await historyStore.LoadAsync());

        DebloatActionResult allowedResult = await service.SafeUninstallAsync("OP12SERIAL", "com.heytap.browser");
        Assert.True(allowedResult.Succeeded);
        Assert.Equal(DebloatRiskLevel.Safe, allowedResult.Decision?.Risk);

        Assert.Single(fakeAdb.ShellCommands);
        Assert.Equal(("OP12SERIAL", "pm uninstall --user 0 com.heytap.browser"), fakeAdb.ShellCommands[0]);

        Assert.NotNull(snapshotDuringAdb);
        Assert.Single(snapshotDuringAdb);
        Assert.Equal("com.heytap.browser", snapshotDuringAdb[0].PackageName);
        Assert.Equal("OP12SERIAL", snapshotDuringAdb[0].Serial);

        IReadOnlyList<DebloatHistoryEntry> persisted = await historyStore.LoadAsync();
        Assert.Single(persisted);
        Assert.Equal("OP12SERIAL", persisted[0].Serial);
        Assert.Equal("com.heytap.browser", persisted[0].PackageName);
    }

    [Fact]
    public async Task SafeUninstallAsync_AbortsUninstall_WhenBackupWriteFails()
    {
        string directoryAsFilePath = Path.Combine(_tempDir, "history-dir-collision");
        Directory.CreateDirectory(directoryAsFilePath);

        using var historyStore = new DebloatHistoryStore(directoryAsFilePath);
        var fakeAdb = new FakeAdbClient((_, _) => Task.FromResult(new AdbCommandResult(0, "Success", string.Empty)));
        var service = new DebloatService(fakeAdb, historyStore);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            service.SafeUninstallAsync("OP12SERIAL", "com.heytap.browser"));

        Assert.Empty(fakeAdb.ShellCommands);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public async Task RestoreAsync_RejectsInvalidPackage_AndRunsInstallExisting()
    {
        string historyPath = Path.Combine(_tempDir, "debloat-history.json");
        using var historyStore = new DebloatHistoryStore(historyPath);
        var fakeAdb = new FakeAdbClient((_, _) => Task.FromResult(new AdbCommandResult(0, "Package com.heytap.browser installed for user: 0", string.Empty)));
        var service = new DebloatService(fakeAdb, historyStore);

        DebloatActionResult rejected = await service.RestoreAsync("OP12SERIAL", "com.heytap.browser; rm -rf /");
        Assert.False(rejected.Succeeded);
        Assert.Empty(fakeAdb.ShellCommands);

        DebloatActionResult restored = await service.RestoreAsync("OP12SERIAL", "com.heytap.browser");
        Assert.True(restored.Succeeded);
        Assert.Single(fakeAdb.ShellCommands);
        Assert.Equal(("OP12SERIAL", "cmd package install-existing --user 0 com.heytap.browser"), fakeAdb.ShellCommands[0]);
    }

    [Fact]
    public async Task DeviceStore_UpsertsAtomically_WithoutLeavingTempFiles()
    {
        string storePath = Path.Combine(_tempDir, "devices.json");
        using var store = new DeviceStore(storePath);

        await store.UpsertAsync(new SavedDeviceRecord("SER1", "OnePlus 12", "192.168.1.10", 5555));
        await store.UpsertAsync(new SavedDeviceRecord("SER1", "OnePlus 12", "192.168.1.42", 5555));

        IReadOnlyList<SavedDeviceRecord> loaded = await store.LoadAsync();
        Assert.Single(loaded);
        Assert.Equal("SER1", loaded[0].Serial);
        Assert.Equal("OnePlus 12", loaded[0].Model);
        Assert.Equal("192.168.1.42", loaded[0].LastIp);
        Assert.Equal(5555, loaded[0].Port);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public async Task ListUserZeroPackagesAsync_ParsesAndSortsPackageNames_SkippingNonPackageLines()
    {
        string historyPath = Path.Combine(_tempDir, "debloat-history.json");
        using var historyStore = new DebloatHistoryStore(historyPath);
        var fakeAdb = new FakeAdbClient((_, _) =>
            Task.FromResult(new AdbCommandResult(0, "WARNING: ignored line\r\npackage:com.z.app\r\n\r\npackage:com.a.app\n", string.Empty)));
        var service = new DebloatService(fakeAdb, historyStore);

        IReadOnlyList<string> packages = await service.ListUserZeroPackagesAsync("OP12SERIAL");

        Assert.Equal(["com.a.app", "com.z.app"], packages);
        Assert.Single(fakeAdb.ShellCommands);
        Assert.Equal(("OP12SERIAL", "pm list packages --user 0"), fakeAdb.ShellCommands[0]);
    }

    [Fact]
    public void Stores_DefaultConstructorsUseLocalAppData_AndRejectExplicitWhitespace()
    {
        using var defaultDeviceStore = new DeviceStore();
        using var defaultHistoryStore = new DebloatHistoryStore();

        Assert.EndsWith(
            Path.Combine("DroidCast", "devices.json"),
            defaultDeviceStore.FilePath,
            StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(
            Path.Combine("DroidCast", "debloat_history.json"),
            defaultHistoryStore.FilePath,
            StringComparison.OrdinalIgnoreCase);

        Assert.Throws<ContractViolationException>(() => new DeviceStore("   "));
        Assert.Throws<ContractViolationException>(() => new DebloatHistoryStore("   "));
    }

    [Fact]
    public async Task AdbClient_TrackDevicesAsync_ParsesLoopbackStreamFrames()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient serverClient = await listener.AcceptTcpClientAsync();
            await using NetworkStream stream = serverClient.GetStream();

            byte[] reqBuf = new byte[22];
            int total = 0;
            while (total < reqBuf.Length)
            {
                int read = await stream.ReadAsync(reqBuf.AsMemory(total, reqBuf.Length - total));
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            Assert.Equal("0012host:track-devices", Encoding.ASCII.GetString(reqBuf, 0, total));

            await stream.WriteAsync("OKAY"u8.ToArray());

            byte[] payload1 = Encoding.UTF8.GetBytes("8310cce2\tdevice");
            byte[] frame1Header = Encoding.ASCII.GetBytes(payload1.Length.ToString("x4"));
            await stream.WriteAsync(frame1Header);
            await stream.WriteAsync(payload1);

            await stream.WriteAsync("0000"u8.ToArray());
            await stream.FlushAsync();
        });

        var client = new AdbClient(adbServerPort: port);
        var batches = new List<IReadOnlyList<AdbDeviceRecord>>();

        await foreach (IReadOnlyList<AdbDeviceRecord> batch in client.TrackDevicesAsync())
        {
            batches.Add(batch);
        }

        await serverTask;

        Assert.Equal(2, batches.Count);
        Assert.Single(batches[0]);
        Assert.Equal(new AdbDeviceRecord("8310cce2", "device"), batches[0][0]);
        Assert.Empty(batches[1]);
    }

    [Fact]
    public async Task Stores_QuarantineCorruptAndEmptyJson_AndFilterNullEntries()
    {
        string deviceCorruptPath = Path.Combine(_tempDir, "devices-corrupt.json");
        await File.WriteAllTextAsync(deviceCorruptPath, "{not-valid-json");
        using var deviceStore = new DeviceStore(deviceCorruptPath);

        IReadOnlyList<SavedDeviceRecord> recoveredDevices = await deviceStore.LoadAsync();
        Assert.Empty(recoveredDevices);
        Assert.Single(Directory.GetFiles(_tempDir, "devices-corrupt.json.corrupt.*"));

        string deviceEmptyPath = Path.Combine(_tempDir, "devices-empty.json");
        await File.WriteAllBytesAsync(deviceEmptyPath, []);
        using var emptyDeviceStore = new DeviceStore(deviceEmptyPath);

        Assert.Empty(await emptyDeviceStore.LoadAsync());
        Assert.Single(Directory.GetFiles(_tempDir, "devices-empty.json.corrupt.*"));

        string historyCorruptPath = Path.Combine(_tempDir, "history-corrupt.json");
        await File.WriteAllTextAsync(historyCorruptPath, "[null, {\"Serial\":\"S1\",\"PackageName\":\"com.example.app\",\"TimestampUtc\":\"2026-01-01T00:00:00Z\"}]");
        using var historyStore = new DebloatHistoryStore(historyCorruptPath);

        IReadOnlyList<DebloatHistoryEntry> filtered = await historyStore.LoadAsync();
        Assert.Single(filtered);
        Assert.Equal("com.example.app", filtered[0].PackageName);

        await File.WriteAllTextAsync(historyCorruptPath, "corrupt!");
        Assert.Empty(await historyStore.LoadAsync());
        Assert.Single(Directory.GetFiles(_tempDir, "history-corrupt.json.corrupt.*"));
    }

    [Fact]
    public async Task DeviceStore_ConcurrentUpserts_SerializeSafelyWithoutTempFiles()
    {
        string storePath = Path.Combine(_tempDir, "concurrent-devices.json");
        using var store = new DeviceStore(storePath);

        Task[] tasks = Enumerable.Range(1, 10)
            .Select(i => store.UpsertAsync(new SavedDeviceRecord($"SER{i}", $"Model {i}", $"192.168.1.{i}", 5555)))
            .ToArray();

        await Task.WhenAll(tasks);

        IReadOnlyList<SavedDeviceRecord> loaded = await store.LoadAsync();
        Assert.Equal(10, loaded.Count);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public async Task DebloatService_TreatsZeroExitWithFailureOutputAsFailed()
    {
        string historyPath = Path.Combine(_tempDir, "debloat-failure.json");
        using var historyStore = new DebloatHistoryStore(historyPath);
        var fakeAdb = new FakeAdbClient((_, _) =>
            Task.FromResult(new AdbCommandResult(0, "Failure [DELETE_FAILED_INTERNAL_ERROR]", "Exception occurred")));
        var service = new DebloatService(fakeAdb, historyStore);

        DebloatActionResult uninstallResult = await service.SafeUninstallAsync("OP12SERIAL", "com.heytap.browser");
        Assert.False(uninstallResult.Succeeded);
        Assert.Contains("Exception occurred", uninstallResult.Message, StringComparison.Ordinal);
        Assert.Contains("DELETE_FAILED_INTERNAL_ERROR", uninstallResult.Message, StringComparison.Ordinal);

        DebloatActionResult restoreResult = await service.RestoreAsync("OP12SERIAL", "com.heytap.browser");
        Assert.False(restoreResult.Succeeded);
    }

    private sealed class FakeAdbClient : IAdbClient
    {
        private readonly Func<string, string, Task<AdbCommandResult>> _onShell;

        public FakeAdbClient(Func<string, string, Task<AdbCommandResult>> onShell)
        {
            _onShell = onShell;
        }

        public List<(string Serial, string Command)> ShellCommands { get; } = new();

        public async IAsyncEnumerable<IReadOnlyList<AdbDeviceRecord>> TrackDevicesAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<AdbCommandResult> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty));

        public async Task<AdbCommandResult> ShellAsync(string serial, string command, CancellationToken cancellationToken = default)
        {
            ShellCommands.Add((serial, command));
            return await _onShell(serial, command);
        }

        public Task<AdbCommandResult> EnableTcpIpAsync(string serial, int port = 5555, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty));

        public Task<string?> GetWlanIpAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("192.168.1.42");

        public Task<AdbCommandResult> PairAsync(string hostPort, string pairingCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty));

        public Task<AdbCommandResult> ConnectAsync(string hostPort, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty));

        public Task<bool> PushIfChangedAsync(string serial, string localPath, string remotePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<AdbCommandResult> ForwardTcpAsync(string serial, int localPort, string remote, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty));
    }
}
