using System.Runtime.CompilerServices;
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
        var historyStore = new DebloatHistoryStore(historyPath);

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

        var historyStore = new DebloatHistoryStore(directoryAsFilePath);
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
        var historyStore = new DebloatHistoryStore(historyPath);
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
        var store = new DeviceStore(storePath);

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
    public async Task ListUserZeroPackagesAsync_ParsesAndSortsPackageNames()
    {
        string historyPath = Path.Combine(_tempDir, "debloat-history.json");
        var historyStore = new DebloatHistoryStore(historyPath);
        var fakeAdb = new FakeAdbClient((_, _) =>
            Task.FromResult(new AdbCommandResult(0, "package:com.z.app\r\n\r\npackage:com.a.app\n", string.Empty)));
        var service = new DebloatService(fakeAdb, historyStore);

        IReadOnlyList<string> packages = await service.ListUserZeroPackagesAsync("OP12SERIAL");

        Assert.Equal(["com.a.app", "com.z.app"], packages);
        Assert.Single(fakeAdb.ShellCommands);
        Assert.Equal(("OP12SERIAL", "pm list packages --user 0"), fakeAdb.ShellCommands[0]);
    }

    [Fact]
    public void Stores_DefaultConstructorsUseLocalAppData_AndRejectExplicitWhitespace()
    {
        var defaultDeviceStore = new DeviceStore();
        var defaultHistoryStore = new DebloatHistoryStore();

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
