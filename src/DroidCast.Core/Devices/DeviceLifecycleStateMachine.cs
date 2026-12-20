using DroidCast.Core.Contracts;

namespace DroidCast.Core.Devices;

public enum DeviceConnectionState
{
    Disconnected,
    Unauthorized,
    UsbConnected,
    WirelessPairing,
    WirelessConnecting,
    WirelessConnected,
    Offline
}

public enum DeviceAction
{
    None,
    StartMirroring,
    StopMirroring,
    InitiateWirelessHandoff,
    InitiatePairing
}

public readonly record struct TransitionResult<TState>(
    TState NextState,
    DeviceAction Action,
    string StatusMessage);

public abstract record DeviceEvent
{
    public sealed record UsbAttached(string Serial, bool Authorized) : DeviceEvent;
    public sealed record UsbDetached(string Serial) : DeviceEvent;
    public sealed record PairRequested(string Endpoint, string PairingCode) : DeviceEvent;
    public sealed record PairSucceeded() : DeviceEvent;
    public sealed record PairFailed(string Reason) : DeviceEvent;
    public sealed record WirelessHandoffRequested(string Ip, int Port) : DeviceEvent;
    public sealed record WirelessConnected(string Endpoint) : DeviceEvent;
    public sealed record WirelessDisconnected(string Reason) : DeviceEvent;
    public sealed record TimeoutElapsed() : DeviceEvent;
}

/// <summary>
/// Pure state machine governing USB and wireless ADB device connection lifecycle.
/// </summary>
public sealed class DeviceLifecycleStateMachine
{
    public DeviceConnectionState CurrentState { get; private set; } = DeviceConnectionState.Disconnected;

    public string? ActiveSerial { get; private set; }

    /// <summary>
    /// Applies a <see cref="DeviceEvent"/> to the current state and returns the resulting transition.
    /// </summary>
    public TransitionResult<DeviceConnectionState> Apply(DeviceEvent ev)
    {
        Guard.AgainstNull(ev, nameof(ev));

        if (ev is DeviceEvent.WirelessHandoffRequested handoff)
        {
            Guard.InRange(handoff.Port, 1, 65535, nameof(ev));
        }

        TransitionResult<DeviceConnectionState> result = ev switch
        {
            DeviceEvent.UsbAttached { Authorized: true, Serial: var s } =>
                HandleUsbAttached(s, authorized: true),

            DeviceEvent.UsbAttached { Authorized: false, Serial: var s } =>
                HandleUsbAttached(s, authorized: false),

            DeviceEvent.UsbDetached { Serial: var s } =>
                HandleUsbDetached(s),

            DeviceEvent.PairRequested { Endpoint: var ep } =>
                new(DeviceConnectionState.WirelessPairing, DeviceAction.InitiatePairing, $"Pairing with {ep}..."),

            DeviceEvent.PairSucceeded when CurrentState == DeviceConnectionState.WirelessPairing =>
                new(DeviceConnectionState.WirelessConnecting, DeviceAction.None, "Paired; connecting wirelessly..."),

            DeviceEvent.PairFailed { Reason: var r } when CurrentState == DeviceConnectionState.WirelessPairing =>
                new(DeviceConnectionState.Disconnected, DeviceAction.None, $"Pairing failed: {r}"),

            DeviceEvent.WirelessHandoffRequested { Ip: var ip, Port: var p } =>
                new(DeviceConnectionState.WirelessConnecting, DeviceAction.InitiateWirelessHandoff, $"Switching to {ip}:{p}..."),

            DeviceEvent.WirelessConnected { Endpoint: var ep } =>
                CurrentState == DeviceConnectionState.WirelessConnected
                    ? new(DeviceConnectionState.WirelessConnected, DeviceAction.None, $"Wireless connected: {ep}")
                    : new(DeviceConnectionState.WirelessConnected, DeviceAction.StartMirroring, $"Wireless connected: {ep}"),

            DeviceEvent.WirelessDisconnected { Reason: var r } when CurrentState is DeviceConnectionState.WirelessConnected or DeviceConnectionState.WirelessConnecting =>
                new(DeviceConnectionState.Offline, DeviceAction.StopMirroring, $"Wireless lost: {r}"),

            DeviceEvent.TimeoutElapsed =>
                CurrentState is DeviceConnectionState.WirelessConnecting or DeviceConnectionState.WirelessPairing
                    ? new(DeviceConnectionState.Offline, DeviceAction.StopMirroring, "Wireless connection timed out")
                    : new(CurrentState, DeviceAction.None, "Idle"),

            _ => new(CurrentState, DeviceAction.None, $"State unchanged ({CurrentState})")
        };

        CurrentState = result.NextState;
        return result;
    }

    private TransitionResult<DeviceConnectionState> HandleUsbAttached(string serial, bool authorized)
    {
        ActiveSerial = serial;
        return authorized
            ? new(DeviceConnectionState.UsbConnected, DeviceAction.StartMirroring, $"USB connected: {serial}")
            : new(DeviceConnectionState.Unauthorized, DeviceAction.StopMirroring, "Tap Allow USB Debugging on your phone");
    }

    private TransitionResult<DeviceConnectionState> HandleUsbDetached(string serial)
    {
        bool matchesActive = ActiveSerial is null || string.Equals(serial, ActiveSerial, StringComparison.Ordinal);

        if (CurrentState is DeviceConnectionState.WirelessConnected or DeviceConnectionState.WirelessConnecting or DeviceConnectionState.WirelessPairing)
        {
            if (matchesActive)
            {
                ActiveSerial = null;
            }

            return new(CurrentState, DeviceAction.None, $"USB detached; staying in {CurrentState}");
        }

        if (!matchesActive)
        {
            return new(CurrentState, DeviceAction.None, $"Ignored USB detach for {serial}");
        }

        ActiveSerial = null;
        return new(DeviceConnectionState.Disconnected, DeviceAction.StopMirroring, "Device disconnected");
    }
}
