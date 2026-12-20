using DroidCast.Core.Protocol;

namespace DroidCast.Engine.Adb;

/// <summary>
/// Result of executing an ADB CLI command.
/// </summary>
public sealed record AdbCommandResult(int ExitCode, string StdOut, string StdErr);

/// <summary>
/// Abstraction over ADB CLI and ADB server socket operations.
/// </summary>
public interface IAdbClient
{
    /// <summary>
    /// Streams live device attachment and state updates via <c>host:track-devices</c>.
    /// </summary>
    IAsyncEnumerable<IReadOnlyList<AdbDeviceRecord>> TrackDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes <c>adb.exe</c> with the provided argument list.
    /// </summary>
    Task<AdbCommandResult> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes an <c>adb -s &lt;serial&gt; shell &lt;command&gt;</c> invocation.
    /// </summary>
    Task<AdbCommandResult> ShellAsync(string serial, string command, CancellationToken cancellationToken = default);

    /// <summary>
    /// Switches the target USB device's ADB daemon to listen on TCP port <paramref name="port"/>.
    /// </summary>
    Task<AdbCommandResult> EnableTcpIpAsync(string serial, int port = 5555, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the device's <c>wlan0</c> IPv4 address if connected to Wi-Fi.
    /// </summary>
    Task<string?> GetWlanIpAsync(string serial, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pairs with an Android 11+ wireless debugging endpoint using a 6-digit pairing code.
    /// </summary>
    Task<AdbCommandResult> PairAsync(string hostPort, string pairingCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Connects ADB to a wireless <c>host:port</c> endpoint.
    /// </summary>
    Task<AdbCommandResult> ConnectAsync(string hostPort, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pushes <paramref name="localPath"/> to <paramref name="remotePath"/> only when the SHA-256 digest differs.
    /// </summary>
    Task<bool> PushIfChangedAsync(string serial, string localPath, string remotePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates an ADB TCP port forward from <c>tcp:&lt;localPort&gt;</c> to <paramref name="remote"/>.
    /// </summary>
    Task<AdbCommandResult> ForwardTcpAsync(string serial, int localPort, string remote, CancellationToken cancellationToken = default);
}
