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
        }

        return Enum.IsDefined(sm.CurrentState);
    }

    [Property(MaxTest = 500)]
    public bool StreamSession_StopAlwaysReturnsIdle_AndNeverThrows(FuzzStreamEventKind[]? sequence)
    {
        var sm = new StreamSessionStateMachine();
        foreach (var kind in sequence ?? [])
        {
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
        Assert.Contains("Allow USB Debugging", res.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void UsbDetached_WhenWirelessConnected_StaysWirelessConnected()
    {
        var sm = new DeviceLifecycleStateMachine();
        sm.Apply(new DeviceEvent.UsbAttached("8310cce2", true));
        sm.Apply(new DeviceEvent.WirelessHandoffRequested("192.168.1.10", 5555));
        sm.Apply(new DeviceEvent.WirelessConnected("192.168.1.10:5555"));

        var res = sm.Apply(new DeviceEvent.UsbDetached("8310cce2"));

        Assert.Equal(DeviceConnectionState.WirelessConnected, res.NextState);
        Assert.Equal(DeviceConnectionState.WirelessConnected, sm.CurrentState);
        Assert.Equal(DeviceAction.None, res.Action);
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
    public void Apply_NullEvent_ThrowsContractViolationException()
    {
        var deviceSm = new DeviceLifecycleStateMachine();
        var streamSm = new StreamSessionStateMachine();

        Assert.Throws<ContractViolationException>(() => deviceSm.Apply(null!));
        Assert.Throws<ContractViolationException>(() => streamSm.Apply(null!));
    }
}
