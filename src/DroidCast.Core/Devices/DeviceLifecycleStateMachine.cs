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

    /// <summary>
    /// Applies a <see cref="DeviceEvent"/> to the current state and returns the resulting transition.
    /// </summary>
    public TransitionResult<DeviceConnectionState> Apply(DeviceEvent ev)
    {
        Guard.AgainstNull(ev, nameof(ev));

        TransitionResult<DeviceConnectionState> result = ev switch
        {
            DeviceEvent.UsbAttached { Authorized: true, Serial: var s } =>
                new(DeviceConnectionState.UsbConnected, DeviceAction.StartMirroring, $"USB connected: {s}"),

            DeviceEvent.UsbAttached { Authorized: false } =>
                new(DeviceConnectionState.Unauthorized, DeviceAction.StopMirroring, "Tap Allow USB Debugging on your phone"),

            DeviceEvent.UsbDetached =>
                CurrentState == DeviceConnectionState.WirelessConnected
                    ? new(DeviceConnectionState.WirelessConnected, DeviceAction.None, "USB detached; staying on Wi-Fi")
                    : new(DeviceConnectionState.Disconnected, DeviceAction.StopMirroring, "Device disconnected"),

            DeviceEvent.PairRequested { Endpoint: var ep } =>
                new(DeviceConnectionState.WirelessPairing, DeviceAction.InitiatePairing, $"Pairing with {ep}..."),

            DeviceEvent.PairSucceeded =>
                new(DeviceConnectionState.WirelessConnecting, DeviceAction.None, "Paired; connecting wirelessly..."),

            DeviceEvent.PairFailed { Reason: var r } =>
                new(DeviceConnectionState.Disconnected, DeviceAction.None, $"Pairing failed: {r}"),

            DeviceEvent.WirelessHandoffRequested { Ip: var ip, Port: var p } =>
                new(DeviceConnectionState.WirelessConnecting, DeviceAction.InitiateWirelessHandoff, $"Switching to {ip}:{p}..."),

            DeviceEvent.WirelessConnected { Endpoint: var ep } =>
                new(DeviceConnectionState.WirelessConnected, DeviceAction.StartMirroring, $"Wireless connected: {ep}"),

            DeviceEvent.WirelessDisconnected { Reason: var r } =>
                new(DeviceConnectionState.Offline, DeviceAction.StopMirroring, $"Wireless lost: {r}"),

            DeviceEvent.TimeoutElapsed =>
                CurrentState is DeviceConnectionState.WirelessConnecting or DeviceConnectionState.WirelessPairing
                    ? new(DeviceConnectionState.Offline, DeviceAction.StopMirroring, "Wireless connection timed out")
                    : new(CurrentState, DeviceAction.None, "Idle"),

            _ => new(CurrentState, DeviceAction.None, "Unhandled event")
        };

        CurrentState = result.NextState;
        return result;
    }
}
