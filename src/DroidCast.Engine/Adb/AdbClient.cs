using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DroidCast.Core.Contracts;
using DroidCast.Core.Protocol;

namespace DroidCast.Engine.Adb;

/// <summary>
/// Production ADB client using <c>adb.exe</c> process execution and ADB server TCP framing.
/// </summary>
public sealed partial class AdbClient : IAdbClient
{
    private const int DefaultAdbServerPort = 5037;
    private const string TrackDevicesRequest = "0012host:track-devices";
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(30);

    private readonly string _adbPath;
    private readonly int _adbServerPort;

    public AdbClient(string? adbExecutablePath = null, int adbServerPort = DefaultAdbServerPort)
    {
        Guard.InRange(adbServerPort, 1, 65535);
        _adbPath = string.IsNullOrWhiteSpace(adbExecutablePath)
            ? ResolveAdbExecutablePath()
            : adbExecutablePath;
        _adbServerPort = adbServerPort;
    }

    [GeneratedRegex(@"inet\s+(\d+\.\d+\.\d+\.\d+)/", RegexOptions.CultureInvariant)]
    private static partial Regex WlanIpv4Regex();

    public static string ResolveAdbExecutablePath()
    {
        string bundledPath = Path.Combine(AppContext.BaseDirectory, "adb.exe");
        if (File.Exists(bundledPath))
        {
            return bundledPath;
        }

        string? androidHome = Environment.GetEnvironmentVariable("ANDROID_HOME");
        if (!string.IsNullOrWhiteSpace(androidHome))
        {
            string androidHomeAdb = Path.Combine(androidHome, "platform-tools", "adb.exe");
            if (File.Exists(androidHomeAdb))
            {
                return androidHomeAdb;
            }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string sdkAdb = Path.Combine(localAppData, "Android", "Sdk", "platform-tools", "adb.exe");
            if (File.Exists(sdkAdb))
            {
                return sdkAdb;
            }
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string toolsAdb = Path.Combine(userProfile, "tools", "platform-tools", "adb.exe");
            if (File.Exists(toolsAdb))
            {
                return toolsAdb;
            }
        }

        return "adb.exe";
    }

    public async IAsyncEnumerable<IReadOnlyList<AdbDeviceRecord>> TrackDevicesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_adbServerPort == DefaultAdbServerPort)
        {
            AdbCommandResult startResult = await RunAsync(["start-server"], cancellationToken).ConfigureAwait(false);
            if (startResult.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Failed to start ADB server (exit {startResult.ExitCode}): {startResult.StdErr.Trim()}");
            }
        }

        using var tcpClient = new TcpClient();
        await tcpClient.ConnectAsync(IPAddress.Loopback, _adbServerPort, cancellationToken).ConfigureAwait(false);
        await using NetworkStream stream = tcpClient.GetStream();

        byte[] requestBytes = Encoding.ASCII.GetBytes(TrackDevicesRequest);
        await stream.WriteAsync(requestBytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        byte[] statusBytes = new byte[4];
        if (!await TryReadExactAsync(stream, statusBytes, cancellationToken).ConfigureAwait(false))
        {
            throw new EndOfStreamException("ADB server closed the connection before sending status.");
        }

        string status = Encoding.ASCII.GetString(statusBytes);
        if (string.Equals(status, "FAIL", StringComparison.Ordinal))
        {
            string failureMessage = await ReadFramedStringAsync(stream, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException($"ADB track-devices failed: {failureMessage}");
        }

        if (!string.Equals(status, "OKAY", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Unexpected ADB status response '{status}'.");
        }

        byte[] headerBuffer = new byte[4];
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!await TryReadExactAsync(stream, headerBuffer, cancellationToken).ConfigureAwait(false))
            {
                yield break;
            }

            if (!AdbFramingParser.TryParseHexLengthPrefix(headerBuffer, out int payloadLength))
            {
                throw new InvalidDataException("Invalid 4-byte hex length prefix received from ADB track-devices.");
            }

            if (payloadLength == 0)
            {
                yield return Array.Empty<AdbDeviceRecord>();
                continue;
            }

            byte[] payload = new byte[payloadLength];
            if (!await TryReadExactAsync(stream, payload, cancellationToken).ConfigureAwait(false))
            {
                throw new EndOfStreamException("ADB track-devices stream ended mid-frame.");
            }

            yield return AdbFramingParser.ParseTrackDevicesPayload(payload);
        }
    }

    public async Task<AdbCommandResult> RunAsync(
        IReadOnlyList<string> args,
        CancellationToken cancellationToken = default)
    {
        Guard.AgainstNull(args);

        using CancellationTokenSource? timeoutCts = cancellationToken == CancellationToken.None
            ? new CancellationTokenSource(DefaultCommandTimeout)
            : null;
        CancellationToken effectiveCt = timeoutCts?.Token ?? cancellationToken;

        var startInfo = new ProcessStartInfo
        {
            FileName = _adbPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (string arg in args)
        {
            Guard.AgainstNull(arg, nameof(args));
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start ADB process '{_adbPath}'.");

        Task<string> stdOutTask = process.StandardOutput.ReadToEndAsync(effectiveCt);
        Task<string> stdErrTask = process.StandardError.ReadToEndAsync(effectiveCt);

        try
        {
            await process.WaitForExitAsync(effectiveCt).ConfigureAwait(false);

            string stdOut = await stdOutTask.ConfigureAwait(false);
            string stdErr = await stdErrTask.ConfigureAwait(false);

            return new AdbCommandResult(process.ExitCode, stdOut, stdErr);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(1000);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Process already exited or could not be terminated.
            }

            await ObserveStreamReadAsync(stdOutTask).ConfigureAwait(false);
            await ObserveStreamReadAsync(stdErrTask).ConfigureAwait(false);
            throw;
        }
    }

    public Task<AdbCommandResult> ShellAsync(
        string serial,
        string command,
        CancellationToken cancellationToken = default)
    {
        Guard.Requires(!string.IsNullOrWhiteSpace(serial), "Device serial cannot be empty.");
        Guard.Requires(!string.IsNullOrWhiteSpace(command), "Shell command cannot be empty.");

        return RunAsync(["-s", serial, "shell", command], cancellationToken);
    }

    public Task<AdbCommandResult> EnableTcpIpAsync(
        string serial,
        int port = 5555,
        CancellationToken cancellationToken = default)
    {
        Guard.Requires(!string.IsNullOrWhiteSpace(serial), "Device serial cannot be empty.");
        Guard.InRange(port, 1, 65535);

        return RunAsync(
            ["-s", serial, "tcpip", port.ToString(CultureInfo.InvariantCulture)],
            cancellationToken);
    }

    public async Task<string?> GetWlanIpAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        Guard.Requires(!string.IsNullOrWhiteSpace(serial), "Device serial cannot be empty.");

        AdbCommandResult result = await ShellAsync(serial, "ip -f inet addr show wlan0", cancellationToken)
            .ConfigureAwait(false);

        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
        {
            return null;
        }

        Match match = WlanIpv4Regex().Match(result.StdOut);
        return match.Success ? match.Groups[1].Value : null;
    }

    public Task<AdbCommandResult> PairAsync(
        string hostPort,
        string pairingCode,
        CancellationToken cancellationToken = default)
    {
        Guard.Requires(!string.IsNullOrWhiteSpace(hostPort), "Host:port endpoint cannot be empty.");
        Guard.Requires(!string.IsNullOrWhiteSpace(pairingCode), "Pairing code cannot be empty.");

        return RunAsync(["pair", hostPort, pairingCode], cancellationToken);
    }

    public Task<AdbCommandResult> ConnectAsync(
        string hostPort,
        CancellationToken cancellationToken = default)
    {
        Guard.Requires(!string.IsNullOrWhiteSpace(hostPort), "Host:port endpoint cannot be empty.");

        return RunAsync(["connect", hostPort], cancellationToken);
    }

    public async Task<bool> PushIfChangedAsync(
        string serial,
        string localPath,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        Guard.Requires(!string.IsNullOrWhiteSpace(serial), "Device serial cannot be empty.");
        Guard.Requires(!string.IsNullOrWhiteSpace(localPath), "Local file path cannot be empty.");
        Guard.Requires(!string.IsNullOrWhiteSpace(remotePath), "Remote file path cannot be empty.");
        Guard.Requires(
            remotePath.IndexOfAny(['\'', '"', '\r', '\n', '\0']) < 0,
            "Remote file path contains unsupported characters.");

        if (!File.Exists(localPath))
        {
            throw new FileNotFoundException("Local file to push was not found.", localPath);
        }

        string localHashHex;
        using (FileStream fs = File.OpenRead(localPath))
        {
            byte[] hashBytes = await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
            localHashHex = Convert.ToHexString(hashBytes);
        }

        AdbCommandResult remoteHashResult = await ShellAsync(
            serial,
            $"sha256sum '{remotePath}'",
            cancellationToken).ConfigureAwait(false);

        if (remoteHashResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(remoteHashResult.StdOut))
        {
            string remoteHashToken = remoteHashResult.StdOut
                .Trim()
                .Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0];

            if (string.Equals(remoteHashToken, localHashHex, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        AdbCommandResult pushResult = await RunAsync(
            ["-s", serial, "push", localPath, remotePath],
            cancellationToken).ConfigureAwait(false);

        if (pushResult.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Failed to push '{localPath}' to '{remotePath}' (exit {pushResult.ExitCode}): {pushResult.StdErr.Trim()}");
        }

        return true;
    }

    public Task<AdbCommandResult> ForwardTcpAsync(
        string serial,
        int localPort,
        string remote,
        CancellationToken cancellationToken = default)
    {
        Guard.Requires(!string.IsNullOrWhiteSpace(serial), "Device serial cannot be empty.");
        Guard.InRange(localPort, 1, 65535);
        Guard.Requires(!string.IsNullOrWhiteSpace(remote), "Remote forward target cannot be empty.");

        return RunAsync(
            ["-s", serial, "forward", $"tcp:{localPort.ToString(CultureInfo.InvariantCulture)}", remote],
            cancellationToken);
    }

    private static async Task ObserveStreamReadAsync(Task<string> task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Stream read aborted during process cancellation or teardown.
        }
    }

    private static async Task<string> ReadFramedStringAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        byte[] lengthHeader = new byte[4];
        if (!await TryReadExactAsync(stream, lengthHeader, cancellationToken).ConfigureAwait(false))
        {
            return string.Empty;
        }

        if (!AdbFramingParser.TryParseHexLengthPrefix(lengthHeader, out int length) || length == 0)
        {
            return string.Empty;
        }

        byte[] payload = new byte[length];
        if (!await TryReadExactAsync(stream, payload, cancellationToken).ConfigureAwait(false))
        {
            return string.Empty;
        }

        return Encoding.UTF8.GetString(payload);
    }

    private static async Task<bool> TryReadExactAsync(
        NetworkStream stream,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = await stream.ReadAsync(
                buffer.AsMemory(totalRead, buffer.Length - totalRead),
                cancellationToken).ConfigureAwait(false);

            if (read == 0)
            {
                if (totalRead == 0)
                {
                    return false;
                }

                throw new EndOfStreamException("Stream ended unexpectedly while reading ADB frame.");
            }

            totalRead += read;
        }

        return true;
    }
}
