using DroidCast.Core.Contracts;
using DroidCast.Core.Devices;
using DroidCast.Core.Streaming;
using FsCheck.Xunit;
using Xunit;

namespace DroidCast.Tests.StateMachines;

public sealed class StateMachinePropertyTests
{
    public enum FuzzDeviceEventKind
    {
        UsbAttachedAuth,
        UsbAttachedUnauth,
        UsbDetached,
        PairRequested,
        PairSucceeded,
        PairFailed,
        WirelessRequested,
        WirelessConnected,
        WirelessDisconnected,
        Timeout
    }

    public enum FuzzStreamEventKind
    {
        StartRequested,
        ServerReady,
        FirstFrameReceived,
        SocketDisconnected,
        RetryRequested,
        StopRequested,
        FatalError
    }

    [Property(MaxTest = 500)]
    public bool DeviceLifecycle_NeverThrows_AndNeverLeavesDefinedEnum(FuzzDeviceEventKind[]? sequence)
    {
        var sm = new DeviceLifecycleStateMachine();
        foreach (var kind in sequence ?? [])
        {
            var previousState = sm.CurrentState;
            DeviceEvent ev = kind switch
            {
                FuzzDeviceEventKind.UsbAttachedAuth => new DeviceEvent.UsbAttached("8310cce2", true),
                FuzzDeviceEventKind.UsbAttachedUnauth => new DeviceEvent.UsbAttached("8310cce2", false),
                FuzzDeviceEventKind.UsbDetached => new DeviceEvent.UsbDetached("8310cce2"),
                FuzzDeviceEventKind.PairRequested => new DeviceEvent.PairRequested("192.168.1.10:37111", "123456"),
                FuzzDeviceEventKind.PairSucceeded => new DeviceEvent.PairSucceeded(),
                FuzzDeviceEventKind.PairFailed => new DeviceEvent.PairFailed("bad code"),
                FuzzDeviceEventKind.WirelessRequested => new DeviceEvent.WirelessHandoffRequested("192.168.1.10", 5555),
                FuzzDeviceEventKind.WirelessConnected => new DeviceEvent.WirelessConnected("192.168.1.10:5555"),
                FuzzDeviceEventKind.WirelessDisconnected => new DeviceEvent.WirelessDisconnected("drop"),
                _ => new DeviceEvent.TimeoutElapsed()
            };

            var res = sm.Apply(ev);
            if (!Enum.IsDefined(res.NextState) || !Enum.IsDefined(res.Action) || res.StatusMessage is null)
            {
                return false;
            }

            if (previousState == DeviceConnectionState.UsbConnected &&
                kind is FuzzDeviceEventKind.PairFailed or FuzzDeviceEventKind.WirelessDisconnected &&
                res.NextState != DeviceConnectionState.UsbConnected)
            {
                return false;
            }

            if (previousState is DeviceConnectionState.WirelessConnected or DeviceConnectionState.WirelessConnecting or DeviceConnectionState.WirelessPairing &&
                kind == FuzzDeviceEventKind.UsbDetached &&
                (res.NextState != previousState || res.Action != DeviceAction.None))
            {
                return false;
            }

            if (previousState == DeviceConnectionState.WirelessConnected &&
                kind == FuzzDeviceEventKind.WirelessConnected &&
                res.Action != DeviceAction.None)
            {
                return false;
            }
        }

        return Enum.IsDefined(sm.CurrentState);
    }

    [Property(MaxTest = 500)]
    public bool StreamSession_StopAlwaysReturnsIdle_AndNeverThrows(FuzzStreamEventKind[]? sequence)
    {
        var sm = new StreamSessionStateMachine();
        foreach (var kind in sequence ?? [])
        {
            var previousState = sm.CurrentState;
            StreamEvent ev = kind switch
            {
                FuzzStreamEventKind.StartRequested => new StreamEvent.StartRequested(60, 12_000_000),
                FuzzStreamEventKind.ServerReady => new StreamEvent.ServerReady(),
                FuzzStreamEventKind.FirstFrameReceived => new StreamEvent.FirstFrameReceived(),
                FuzzStreamEventKind.SocketDisconnected => new StreamEvent.SocketDisconnected("eof"),
                FuzzStreamEventKind.RetryRequested => new StreamEvent.RetryRequested(),
                FuzzStreamEventKind.StopRequested => new StreamEvent.StopRequested(),
                _ => new StreamEvent.FatalError("corrupt stream")
            };

            var res = sm.Apply(ev);
            if (!Enum.IsDefined(res.NextState) || !Enum.IsDefined(res.Action) || res.StatusMessage is null)
            {
                return false;
            }

            if (kind == FuzzStreamEventKind.StopRequested && res.NextState != StreamState.Idle)
            {
                return false;
            }

            if (previousState == StreamState.Idle &&
                kind == FuzzStreamEventKind.FatalError &&
                (res.NextState != StreamState.Idle || res.Action != StreamAction.None))
            {
                return false;
            }

            if (previousState == StreamState.PushingServer &&
                kind == FuzzStreamEventKind.SocketDisconnected &&
                (res.NextState != StreamState.Reconnecting || res.Action != StreamAction.ScheduleReconnect))
            {
                return false;
            }
        }

        return Enum.IsDefined(sm.CurrentState);
    }

    [Fact]
    public void UsbAttached_Unauthorized_PromptsUser()
    {
        var sm = new DeviceLifecycleStateMachine();

        var res = sm.Apply(new DeviceEvent.UsbAttached("8310cce2", false));

        Assert.Equal(DeviceConnectionState.Unauthorized, res.NextState);
        Assert.Equal(DeviceAction.StopMirroring, res.Action);
        Assert.Equal("8310cce2", sm.ActiveSerial);
        Assert.Contains("Allow USB Debugging", res.StatusMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(DeviceConnectionState.WirelessConnected)]
    [InlineData(DeviceConnectionState.WirelessConnecting)]
    [InlineData(DeviceConnectionState.WirelessPairing)]
    public void UsbDetached_DuringWirelessStates_PreservesStateWithNoAction(DeviceConnectionState wirelessState)
    {
        var sm = new DeviceLifecycleStateMachine();
        sm.Apply(new DeviceEvent.UsbAttached("8310cce2", true));

        switch (wirelessState)
        {
            case DeviceConnectionState.WirelessPairing:
                sm.Apply(new DeviceEvent.PairRequested("192.168.1.10:37111", "123456"));
                break;
            case DeviceConnectionState.WirelessConnecting:
                sm.Apply(new DeviceEvent.WirelessHandoffRequested("192.168.1.10", 5555));
                break;
            case DeviceConnectionState.WirelessConnected:
                sm.Apply(new DeviceEvent.WirelessHandoffRequested("192.168.1.10", 5555));
                sm.Apply(new DeviceEvent.WirelessConnected("192.168.1.10:5555"));
                break;
        }

        var res = sm.Apply(new DeviceEvent.UsbDetached("8310cce2"));

        Assert.Equal(wirelessState, res.NextState);
        Assert.Equal(wirelessState, sm.CurrentState);
        Assert.Equal(DeviceAction.None, res.Action);
        Assert.Null(sm.ActiveSerial);
    }

    [Fact]
    public void UsbDetached_DifferentSerial_DoesNotTearDownActiveUsbConnection()
    {
        var sm = new DeviceLifecycleStateMachine();
        sm.Apply(new DeviceEvent.UsbAttached("8310cce2", true));

        var res = sm.Apply(new DeviceEvent.UsbDetached("other-serial"));

        Assert.Equal(DeviceConnectionState.UsbConnected, res.NextState);
        Assert.Equal(DeviceAction.None, res.Action);
        Assert.Equal("8310cce2", sm.ActiveSerial);

        var activeDetach = sm.Apply(new DeviceEvent.UsbDetached("8310cce2"));
        Assert.Equal(DeviceConnectionState.Disconnected, activeDetach.NextState);
        Assert.Equal(DeviceAction.StopMirroring, activeDetach.Action);
        Assert.Null(sm.ActiveSerial);
    }

    [Fact]
    public void PairingTransitions_RequireWirelessPairingState()
    {
        var sm = new DeviceLifecycleStateMachine();
        sm.Apply(new DeviceEvent.UsbAttached("8310cce2", true));

        var spuriousSuccess = sm.Apply(new DeviceEvent.PairSucceeded());
        Assert.Equal(DeviceConnectionState.UsbConnected, spuriousSuccess.NextState);
        Assert.Equal(DeviceAction.None, spuriousSuccess.Action);

        var spuriousFailure = sm.Apply(new DeviceEvent.PairFailed("stale"));
        Assert.Equal(DeviceConnectionState.UsbConnected, spuriousFailure.NextState);
        Assert.Equal(DeviceAction.None, spuriousFailure.Action);

        var pairing = sm.Apply(new DeviceEvent.PairRequested("192.168.1.10:37111", "123456"));
        Assert.Equal(DeviceConnectionState.WirelessPairing, pairing.NextState);
        Assert.Equal(DeviceAction.InitiatePairing, pairing.Action);

        var paired = sm.Apply(new DeviceEvent.PairSucceeded());
        Assert.Equal(DeviceConnectionState.WirelessConnecting, paired.NextState);
        Assert.Equal(DeviceAction.None, paired.Action);

        var rePair = sm.Apply(new DeviceEvent.PairRequested("192.168.1.10:37111", "654321"));
        Assert.Equal(DeviceConnectionState.WirelessPairing, rePair.NextState);

        var failed = sm.Apply(new DeviceEvent.PairFailed("wrong code"));
        Assert.Equal(DeviceConnectionState.Disconnected, failed.NextState);
        Assert.Equal(DeviceAction.None, failed.Action);
    }

    [Fact]
    public void WirelessTransitions_EnforceStateGuardsAndIdempotency()
    {
        var sm = new DeviceLifecycleStateMachine();
        sm.Apply(new DeviceEvent.UsbAttached("8310cce2", true));

        var ignoredDisconnect = sm.Apply(new DeviceEvent.WirelessDisconnected("stale"));
        Assert.Equal(DeviceConnectionState.UsbConnected, ignoredDisconnect.NextState);
        Assert.Equal(DeviceAction.None, ignoredDisconnect.Action);

        var connected = sm.Apply(new DeviceEvent.WirelessConnected("192.168.1.10:5555"));
        Assert.Equal(DeviceConnectionState.WirelessConnected, connected.NextState);
        Assert.Equal(DeviceAction.StartMirroring, connected.Action);

        var duplicateConnect = sm.Apply(new DeviceEvent.WirelessConnected("192.168.1.10:5555"));
        Assert.Equal(DeviceConnectionState.WirelessConnected, duplicateConnect.NextState);
        Assert.Equal(DeviceAction.None, duplicateConnect.Action);

        var lost = sm.Apply(new DeviceEvent.WirelessDisconnected("timeout"));
        Assert.Equal(DeviceConnectionState.Offline, lost.NextState);
        Assert.Equal(DeviceAction.StopMirroring, lost.Action);
    }

    [Fact]
    public void TimeoutElapsed_MovesPairingOrConnectingToOffline_OtherwiseNoOp()
    {
        var sm = new DeviceLifecycleStateMachine();

        var idleTimeout = sm.Apply(new DeviceEvent.TimeoutElapsed());
        Assert.Equal(DeviceConnectionState.Disconnected, idleTimeout.NextState);
        Assert.Equal(DeviceAction.None, idleTimeout.Action);

        sm.Apply(new DeviceEvent.WirelessHandoffRequested("192.168.1.10", 5555));
        var connectingTimeout = sm.Apply(new DeviceEvent.TimeoutElapsed());
        Assert.Equal(DeviceConnectionState.Offline, connectingTimeout.NextState);
        Assert.Equal(DeviceAction.StopMirroring, connectingTimeout.Action);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void WirelessHandoffRequested_InvalidPort_ThrowsContractViolationException(int invalidPort)
    {
        var sm = new DeviceLifecycleStateMachine();

        Assert.Throws<ContractViolationException>(() =>
            sm.Apply(new DeviceEvent.WirelessHandoffRequested("192.168.1.10", invalidPort)));
    }

    [Fact]
    public void StreamSession_ValidTransitions_ReachLiveAndReconnect()
    {
        var sm = new StreamSessionStateMachine();
        Assert.Equal(StreamState.Idle, sm.CurrentState);

        var pushing = sm.Apply(new StreamEvent.StartRequested(60, 12_000_000));
        Assert.Equal(StreamState.PushingServer, pushing.NextState);
        Assert.Equal(StreamAction.PushAndLaunchServer, pushing.Action);

        var starting = sm.Apply(new StreamEvent.ServerReady());
        Assert.Equal(StreamState.StartingSession, starting.NextState);
        Assert.Equal(StreamAction.OpenVideoPipeline, starting.Action);

        var live = sm.Apply(new StreamEvent.FirstFrameReceived());
        Assert.Equal(StreamState.Live, live.NextState);
        Assert.Equal(StreamAction.None, live.Action);

        var reconnecting = sm.Apply(new StreamEvent.SocketDisconnected("eof"));
        Assert.Equal(StreamState.Reconnecting, reconnecting.NextState);
        Assert.Equal(StreamAction.ScheduleReconnect, reconnecting.Action);

        var retrying = sm.Apply(new StreamEvent.RetryRequested());
        Assert.Equal(StreamState.PushingServer, retrying.NextState);
        Assert.Equal(StreamAction.PushAndLaunchServer, retrying.Action);
    }

    [Fact]
    public void StreamSession_SocketDisconnectedFromPushingServer_SchedulesReconnect()
    {
        var sm = new StreamSessionStateMachine();
        sm.Apply(new StreamEvent.StartRequested(60, 12_000_000));

        var res = sm.Apply(new StreamEvent.SocketDisconnected("adb reset"));

        Assert.Equal(StreamState.Reconnecting, res.NextState);
        Assert.Equal(StreamAction.ScheduleReconnect, res.Action);
    }

    [Fact]
    public void StreamSession_FatalErrorInIdle_RemainsIdleWithNoAction()
    {
        var sm = new StreamSessionStateMachine();

        var idleFatal = sm.Apply(new StreamEvent.FatalError("late callback"));
        Assert.Equal(StreamState.Idle, idleFatal.NextState);
        Assert.Equal(StreamAction.None, idleFatal.Action);

        sm.Apply(new StreamEvent.StartRequested(60, 12_000_000));
        var activeFatal = sm.Apply(new StreamEvent.FatalError("decoder lost"));
        Assert.Equal(StreamState.Faulted, activeFatal.NextState);
        Assert.Equal(StreamAction.Teardown, activeFatal.Action);
    }

    [Theory]
    [InlineData(0, 12_000_000)]
    [InlineData(241, 12_000_000)]
    [InlineData(60, 0)]
    [InlineData(60, -100)]
    public void StreamSession_InvalidStartParameters_ThrowsContractViolationException(int maxFps, int bitRate)
    {
        var sm = new StreamSessionStateMachine();

        Assert.Throws<ContractViolationException>(() =>
            sm.Apply(new StreamEvent.StartRequested(maxFps, bitRate)));
    }

    [Fact]
    public void Apply_NullEvent_ThrowsContractViolationException()
    {
        var deviceSm = new DeviceLifecycleStateMachine();
        var streamSm = new StreamSessionStateMachine();

        Assert.Throws<ContractViolationException>(() => deviceSm.Apply(null!));
        Assert.Throws<ContractViolationException>(() => streamSm.Apply(null!));
    }
}
