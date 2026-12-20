using DroidCast.Core.Contracts;

namespace DroidCast.Core.Streaming;

public enum StreamState
{
    Idle,
    PushingServer,
    StartingSession,
    Live,
    Reconnecting,
    Faulted
}

public enum StreamAction
{
    None,
    PushAndLaunchServer,
    OpenVideoPipeline,
    ScheduleReconnect,
    Teardown
}

public readonly record struct StreamTransitionResult(
    StreamState NextState,
    StreamAction Action,
    string StatusMessage);

public abstract record StreamEvent
{
    public sealed record StartRequested(int MaxFps, int BitRate) : StreamEvent;
    public sealed record ServerReady() : StreamEvent;
    public sealed record FirstFrameReceived() : StreamEvent;
    public sealed record SocketDisconnected(string Reason) : StreamEvent;
    public sealed record RetryRequested() : StreamEvent;
    public sealed record StopRequested() : StreamEvent;
    public sealed record FatalError(string Reason) : StreamEvent;
}

/// <summary>
/// Pure state machine governing scrcpy stream startup, live playback, reconnect, and teardown.
/// </summary>
public sealed class StreamSessionStateMachine
{
    public StreamState CurrentState { get; private set; } = StreamState.Idle;

    /// <summary>
    /// Applies a <see cref="StreamEvent"/> to the current state and returns the resulting transition.
    /// </summary>
    public StreamTransitionResult Apply(StreamEvent ev)
    {
        Guard.AgainstNull(ev, nameof(ev));

        if (ev is StreamEvent.StartRequested start)
        {
            Guard.InRange(start.MaxFps, 1, 240, nameof(ev));
            Guard.Requires(start.BitRate > 0, "BitRate must be greater than zero.");
        }

        StreamTransitionResult result = ev switch
        {
            StreamEvent.StopRequested =>
                new(StreamState.Idle, StreamAction.Teardown, "Stream stopped"),

            StreamEvent.FatalError { Reason: var r } when CurrentState != StreamState.Idle =>
                new(StreamState.Faulted, StreamAction.Teardown, $"Stream fault: {r}"),

            StreamEvent.StartRequested when CurrentState is StreamState.Idle or StreamState.Faulted or StreamState.Reconnecting =>
                new(StreamState.PushingServer, StreamAction.PushAndLaunchServer, "Pushing scrcpy server..."),

            StreamEvent.ServerReady when CurrentState == StreamState.PushingServer =>
                new(StreamState.StartingSession, StreamAction.OpenVideoPipeline, "Starting 60 FPS video pipeline..."),

            StreamEvent.FirstFrameReceived when CurrentState == StreamState.StartingSession =>
                new(StreamState.Live, StreamAction.None, "Live 60 FPS"),

            StreamEvent.SocketDisconnected { Reason: var r } when CurrentState is StreamState.Live or StreamState.StartingSession or StreamState.PushingServer =>
                new(StreamState.Reconnecting, StreamAction.ScheduleReconnect, $"Reconnecting ({r})..."),

            StreamEvent.RetryRequested when CurrentState == StreamState.Reconnecting =>
                new(StreamState.PushingServer, StreamAction.PushAndLaunchServer, "Retrying stream..."),

            _ => new(CurrentState, StreamAction.None, $"State unchanged ({CurrentState})")
        };

        CurrentState = result.NextState;
        return result;
    }
}
