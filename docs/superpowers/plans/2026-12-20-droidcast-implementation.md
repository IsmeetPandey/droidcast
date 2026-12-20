# DroidCast Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build DroidCast, an ultra-lightweight native Windows 10/11 (x64) 60 FPS Android screencast and plug-and-play wired/wireless ADB + safe debloat desktop app, backed by a contract-verified pure core, D3D11VA hardware decoding, and a thin WPF shell.

**Architecture:** DroidCast is split into three strictly acyclic layers: `DroidCast.Core` (pure, side-effect-free state machines, ADB/scrcpy protocol parsers, bootloop safety guard, and latency bottleneck analyzer enforced by runtime `Guard` contracts), `DroidCast.Engine` (event-driven `adb.exe` / TCP `5037` client, atomic JSON persistence, 2-buffer 1-frame latest-wins `LatestFrameMailbox`, `ScrcpySessionHost`, and `FFmpeg.AutoGen` D3D11VA -> `IDXGISwapChain1` flip-discard pipeline), and `DroidCast.App` (thin WPF shell with native `VideoHwndHost`, auto-hiding micro-bar, `Ctrl+D` ADB/debloat drawer, `Ctrl+O` phone screen-off, `F11` fullscreen, `Alt+H` bar hide, and `F12` diagnostics HUD).

**Architecture Diagram:**

```mermaid
graph TD
    subgraph "DroidCast.App (WPF + Native HWND)"
        MW["MainWindow (Micro-Bar, Ctrl+D Drawer, F12 HUD)"]
        VM["MainViewModel"]
        VHH["VideoHwndHost : HwndHost"]
        MW --> VM
        MW --> VHH
    end

    subgraph "DroidCast.Engine (Media, Socket & ADB I/O)"
        ADB["AdbClient : IAdbClient"]
        SSH["ScrcpySessionHost"]
        MBOX["LatestFrameMailbox (2-Buffer Latest-Wins)"]
        D3D["D3D11VideoPipeline (FFmpeg D3D11VA -> DXGI Flip)"]
        DEB["DebloatService"]
        STORES["DeviceStore & DebloatHistoryStore"]
        SSH --> MBOX
        MBOX --> D3D
        D3D --> VHH
        DEB --> ADB
        DEB --> STORES
    end

    subgraph "DroidCast.Core (Pure, Contract-Verified)"
        GUARD["Contracts.Guard"]
        DLSM["DeviceLifecycleStateMachine"]
        SSSM["StreamSessionStateMachine"]
        ADBP["AdbFramingParser"]
        SCRP["ScrcpyFrameParser"]
        DSG["DebloatSafetyGuard"]
        LBA["LatencyBudgetAnalyzer"]
    end

    ADB --> ADBP
    ADB --> DLSM
    SSH --> SSSM
    SSH --> SCRP
    D3D --> LBA
    DEB --> DSG
```

**Tech Stack:** C# / .NET 10 (`net10.0` for Core, `net10.0-windows` for Engine/App/Tests), `Vortice.Direct3D11` (`3.6.2`), `Vortice.DXGI` (`3.6.2`), `FFmpeg.AutoGen` (`7.0.0`), `xunit` (`2.9.3`), `FsCheck.Xunit` (`2.16.6`), `adb.exe`, `scrcpy-server` (`2.7`).

**Spec:** [2026-12-20-droidcast-design.md](file:///C:/Users/IP/.gemini/antigravity/scratch/droidcast/docs/superpowers/specs/2026-12-20-droidcast-design.md)

**Tier:** Tier 3 Architectural

## Global Constraints

- Target OS: Windows 10/11 x64 (`net10.0-windows` for Engine/App/Tests, `net10.0` for Core).
- `DroidCast.Core` MUST have zero I/O, socket, process, Win32, DirectX, or WPF references (`TreatWarningsAsErrors` enabled).
- `LatestFrameMailbox` MUST hold at most 1 unread frame using 2 preallocated buffers (zero unbounded queues).
- `DebloatSafetyGuard` MUST reject invalid package names and all bootloop-critical packages in its `FrozenSet<string>` blocklist before any ADB shell command runs.
- `DebloatService` MUST atomically persist to `%LocalAppData%\DroidCast\debloat_history.json` *before* running `pm uninstall --user 0`.
- Zero placeholders (`TODO`, `TBD`, bare stubs) anywhere in code or tests.

---

### Task 1: Solution Scaffolding, .NET 10 SDK Bootstrap, & Core Contracts (`Guard`)

**Files:**
- Create: `.gitignore`
- Create: `Directory.Build.props`
- Create: `DroidCast.sln`
- Create: `src/DroidCast.Core/DroidCast.Core.csproj`
- Create: `src/DroidCast.Engine/DroidCast.Engine.csproj`
- Create: `src/DroidCast.App/DroidCast.App.csproj`
- Create: `tests/DroidCast.Tests/DroidCast.Tests.csproj`
- Create: `src/DroidCast.Core/Contracts/Guard.cs`
- Test: `tests/DroidCast.Tests/Contracts/GuardTests.cs`

**Interfaces:**
- Consumes: .NET 10 SDK (`choco install dotnet-sdk -y`), `xunit`, `FsCheck.Xunit`
- Produces:
  - `DroidCast.Core.Contracts.ContractViolationException : Exception`
  - `Guard.AgainstNull<T>(T? value, string paramName) where T : class` -> `T`
  - `Guard.Requires(bool condition, string message)` -> `void`
  - `Guard.InRange<T>(T value, T minInclusive, T maxInclusive, string paramName) where T : IComparable<T>` -> `T`

- [ ] **Step 1: Install .NET 10 SDK and scaffold `.gitignore`, `Directory.Build.props`, `.csproj` files, and `DroidCast.sln`**

Run:
```powershell
choco install dotnet-sdk -y
dotnet --version
```

Create `.gitignore`:
```gitignore
bin/
obj/
.vs/
*.user
*.suo
native-deps/
```

Create `Directory.Build.props`:
```xml
<Project>
  <PropertyGroup>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <LangVersion>latest</LangVersion>
  </PropertyGroup>
</Project>
```

Create `src/DroidCast.Core/DroidCast.Core.csproj`:
```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
</Project>
```

Create `src/DroidCast.Engine/DroidCast.Engine.csproj`:
```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0-windows</TargetFramework>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\DroidCast.Core\DroidCast.Core.csproj" />
    <PackageReference Include="Vortice.Direct3D11" Version="3.6.2" />
    <PackageReference Include="Vortice.DXGI" Version="3.6.2" />
    <PackageReference Include="FFmpeg.AutoGen" Version="7.0.0" />
  </ItemGroup>
</Project>
```

Create `src/DroidCast.App/DroidCast.App.csproj`:
```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <UseWPF>true</UseWPF>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\DroidCast.Core\DroidCast.Core.csproj" />
    <ProjectReference Include="..\DroidCast.Engine\DroidCast.Engine.csproj" />
  </ItemGroup>
</Project>
```

Create `tests/DroidCast.Tests/DroidCast.Tests.csproj`:
```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0-windows</TargetFramework>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.12.0" />
    <PackageReference Include="xunit" Version="2.9.3" />
    <PackageReference Include="xunit.runner.visualstudio" Version="2.8.2" />
    <PackageReference Include="FsCheck.Xunit" Version="2.16.6" />
    <ProjectReference Include="..\..\src\DroidCast.Core\DroidCast.Core.csproj" />
    <ProjectReference Include="..\..\src\DroidCast.Engine\DroidCast.Engine.csproj" />
    <ProjectReference Include="..\..\src\DroidCast.App\DroidCast.App.csproj" />
  </ItemGroup>
</Project>
```

Run:
```powershell
dotnet new sln -n DroidCast
dotnet sln add src/DroidCast.Core/DroidCast.Core.csproj src/DroidCast.Engine/DroidCast.Engine.csproj src/DroidCast.App/DroidCast.App.csproj tests/DroidCast.Tests/DroidCast.Tests.csproj
```

- [ ] **Step 2: Write the failing test for `Guard`**

Create `tests/DroidCast.Tests/Contracts/GuardTests.cs`:
```csharp
using DroidCast.Core.Contracts;
using FsCheck.Xunit;
using Xunit;

namespace DroidCast.Tests.Contracts;

public sealed class GuardTests
{
    [Fact]
    public void AgainstNull_ThrowsContractViolationException_WhenNull()
    {
        string? input = null;
        var ex = Assert.Throws<ContractViolationException>(() => Guard.AgainstNull(input, nameof(input)));
        Assert.Contains("input", ex.Message);
    }

    [Fact]
    public void AgainstNull_ReturnsValue_WhenNonNull()
    {
        Assert.Equal("droidcast", Guard.AgainstNull("droidcast", "value"));
    }

    [Fact]
    public void Requires_ThrowsContractViolationException_WhenFalse()
    {
        var ex = Assert.Throws<ContractViolationException>(() => Guard.Requires(false, "port must be positive"));
        Assert.Equal("port must be positive", ex.Message);
    }

    [Property(MaxTest = 200)]
    public bool InRange_MatchesIntervalComparison(int value, int a, int b)
    {
        int min = Math.Min(a, b);
        int max = Math.Max(a, b);
        bool expectedValid = value >= min && value <= max;
        try
        {
            int actual = Guard.InRange(value, min, max, nameof(value));
            return expectedValid && actual == value;
        }
        catch (ContractViolationException)
        {
            return !expectedValid;
        }
    }
}
```

- [ ] **Step 3: Run test to verify it fails**

Run: `dotnet test tests/DroidCast.Tests/DroidCast.Tests.csproj --filter GuardTests`
Expected: FAIL with compile error (`The type or namespace name 'Contracts' does not exist in the namespace 'DroidCast.Core'`).

- [ ] **Step 4: Write `Guard.cs` and verify tests pass**

Create `src/DroidCast.Core/Contracts/Guard.cs`:
```csharp
namespace DroidCast.Core.Contracts;

public sealed class ContractViolationException : InvalidOperationException
{
    public ContractViolationException(string message) : base(message) { }
}

public static class Guard
{
    public static T AgainstNull<T>(T? value, string paramName) where T : class
    {
        if (value is null)
        {
            throw new ContractViolationException($"Contract violation: '{paramName}' must not be null.");
        }
        return value;
    }

    public static void Requires(bool condition, string message)
    {
        if (!condition)
        {
            throw new ContractViolationException(message);
        }
    }

    public static T InRange<T>(T value, T minInclusive, T maxInclusive, string paramName)
        where T : IComparable<T>
    {
        if (value.CompareTo(minInclusive) < 0 || value.CompareTo(maxInclusive) > 0)
        {
            throw new ContractViolationException(
                $"Contract violation: '{paramName}' ({value}) must be in [{minInclusive}, {maxInclusive}].");
        }
        return value;
    }
}
```

Run: `dotnet test tests/DroidCast.Tests/DroidCast.Tests.csproj --filter GuardTests`
Expected: PASS (all unit + 200-iteration FsCheck property tests green).

- [ ] **Step 5: Commit**

```bash
git add .gitignore Directory.Build.props DroidCast.sln src/DroidCast.Core/Contracts/ src/DroidCast.Core/DroidCast.Core.csproj src/DroidCast.Engine/DroidCast.Engine.csproj src/DroidCast.App/DroidCast.App.csproj tests/DroidCast.Tests/
git commit -m "chore: scaffold solution, Directory.Build.props, and Core Guard contracts"
```

---

### Task 2: Pure State Machines & Latency Analyzer (`DroidCast.Core`)

**Files:**
- Create: `src/DroidCast.Core/Devices/DeviceLifecycleStateMachine.cs`
- Create: `src/DroidCast.Core/Streaming/StreamSessionStateMachine.cs`
- Create: `src/DroidCast.Core/Diagnostics/LatencyBudgetAnalyzer.cs`
- Test: `tests/DroidCast.Tests/StateMachines/StateMachinePropertyTests.cs`
- Test: `tests/DroidCast.Tests/Diagnostics/LatencyBudgetAnalyzerTests.cs`

**Interfaces:**
- Consumes: `DroidCast.Core.Contracts.Guard`
- Produces:
  - `DeviceConnectionState`: `Disconnected | Unauthorized | UsbConnected | WirelessPairing | WirelessConnecting | WirelessConnected | Offline`
  - `DeviceLifecycleStateMachine.Apply(DeviceEvent ev)` -> `TransitionResult<DeviceConnectionState>`
  - `StreamState`: `Idle | PushingServer | StartingSession | Live | Reconnecting | Faulted`
  - `StreamSessionStateMachine.Apply(StreamEvent ev)` -> `TransitionResult<StreamState>`
  - `LatencyBudgetAnalyzer.ClassifyBottleneck(in FrameTimingSnapshot snapshot)` -> `BottleneckStage`

- [ ] **Step 1: Write failing unit & FsCheck property tests**

Create `tests/DroidCast.Tests/StateMachines/StateMachinePropertyTests.cs`:
```csharp
using DroidCast.Core.Devices;
using DroidCast.Core.Streaming;
using FsCheck.Xunit;
using Xunit;

namespace DroidCast.Tests.StateMachines;

public sealed class StateMachinePropertyTests
{
    public enum FuzzDeviceEventKind
    {
        UsbAttachedAuth, UsbAttachedUnauth, UsbDetached,
        PairRequested, PairSucceeded, PairFailed,
        WirelessRequested, WirelessConnected, WirelessDisconnected, Timeout
    }

    public enum FuzzStreamEventKind
    {
        StartRequested, ServerReady, FirstFrameReceived,
        SocketDisconnected, RetryRequested, StopRequested, FatalError
    }

    [Property(MaxTest = 500)]
    public bool DeviceLifecycle_NeverThrows_AndNeverLeavesDefinedEnum(FuzzDeviceEventKind[] sequence)
    {
        var sm = new DeviceLifecycleStateMachine();
        foreach (var kind in sequence)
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
            if (!Enum.IsDefined(res.NextState)) return false;
        }
        return true;
    }

    [Property(MaxTest = 500)]
    public bool StreamSession_StopAlwaysReturnsIdle_AndNeverThrows(FuzzStreamEventKind[] sequence)
    {
        var sm = new StreamSessionStateMachine();
        foreach (var kind in sequence)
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
            if (!Enum.IsDefined(res.NextState)) return false;
            if (kind == FuzzStreamEventKind.StopRequested && res.NextState != StreamState.Idle) return false;
        }
        return true;
    }

    [Fact]
    public void UsbAttached_Unauthorized_PromptsUser()
    {
        var sm = new DeviceLifecycleStateMachine();
        var res = sm.Apply(new DeviceEvent.UsbAttached("8310cce2", false));
        Assert.Equal(DeviceConnectionState.Unauthorized, res.NextState);
        Assert.Contains("Allow USB Debugging", res.StatusMessage);
    }
}
```

Create `tests/DroidCast.Tests/Diagnostics/LatencyBudgetAnalyzerTests.cs`:
```csharp
using DroidCast.Core.Diagnostics;
using Xunit;

namespace DroidCast.Tests.Diagnostics;

public sealed class LatencyBudgetAnalyzerTests
{
    [Fact]
    public void ClassifyBottleneck_ReturnsNone_WhenWithin16MsBudget()
    {
        var snap = new FrameTimingSnapshot(60.0, 60.0, 1.8, 2.4, 0.9, 0, 0);
        Assert.Equal(BottleneckStage.None, LatencyBudgetAnalyzer.ClassifyBottleneck(in snap));
    }

    [Fact]
    public void ClassifyBottleneck_IdentifiesDominantSlowStage()
    {
        var snap = new FrameTimingSnapshot(60.0, 42.0, 2.0, 18.5, 1.2, 2, 0);
        Assert.Equal(BottleneckStage.WindowsD3D11Decode, LatencyBudgetAnalyzer.ClassifyBottleneck(in snap));
    }

    [Fact]
    public void ClassifyBottleneck_IdentifiesPhoneEncoder_WhenCaptureFpsDrops()
    {
        var snap = new FrameTimingSnapshot(38.0, 38.0, 1.5, 2.1, 0.8, 0, 0);
        Assert.Equal(BottleneckStage.PhoneEncoder, LatencyBudgetAnalyzer.ClassifyBottleneck(in snap));
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/DroidCast.Tests/DroidCast.Tests.csproj --filter "StateMachinePropertyTests|LatencyBudgetAnalyzerTests"`
Expected: FAIL with compile errors.

- [ ] **Step 3: Implement `DeviceLifecycleStateMachine.cs`, `StreamSessionStateMachine.cs`, and `LatencyBudgetAnalyzer.cs`**

Create `src/DroidCast.Core/Devices/DeviceLifecycleStateMachine.cs`:
```csharp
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

public sealed class DeviceLifecycleStateMachine
{
    public DeviceConnectionState CurrentState { get; private set; } = DeviceConnectionState.Disconnected;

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
```

Create `src/DroidCast.Core/Streaming/StreamSessionStateMachine.cs`:
```csharp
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

public sealed class StreamSessionStateMachine
{
    public StreamState CurrentState { get; private set; } = StreamState.Idle;

    public StreamTransitionResult Apply(StreamEvent ev)
    {
        Guard.AgainstNull(ev, nameof(ev));

        StreamTransitionResult res = ev switch
        {
            StreamEvent.StopRequested =>
                new(StreamState.Idle, StreamAction.Teardown, "Stream stopped"),

            StreamEvent.FatalError { Reason: var r } =>
                new(StreamState.Faulted, StreamAction.Teardown, $"Stream fault: {r}"),

            StreamEvent.StartRequested when CurrentState is StreamState.Idle or StreamState.Faulted or StreamState.Reconnecting =>
                new(StreamState.PushingServer, StreamAction.PushAndLaunchServer, "Pushing scrcpy server..."),

            StreamEvent.ServerReady when CurrentState == StreamState.PushingServer =>
                new(StreamState.StartingSession, StreamAction.OpenVideoPipeline, "Starting 60 FPS video pipeline..."),

            StreamEvent.FirstFrameReceived when CurrentState == StreamState.StartingSession =>
                new(StreamState.Live, StreamAction.None, "Live 60 FPS"),

            StreamEvent.SocketDisconnected { Reason: var r } when CurrentState is StreamState.Live or StreamState.StartingSession =>
                new(StreamState.Reconnecting, StreamAction.ScheduleReconnect, $"Reconnecting ({r})..."),

            StreamEvent.RetryRequested when CurrentState == StreamState.Reconnecting =>
                new(StreamState.PushingServer, StreamAction.PushAndLaunchServer, "Retrying stream..."),

            _ => new(CurrentState, StreamAction.None, $"State unchanged ({CurrentState})")
        };

        CurrentState = res.NextState;
        return res;
    }
}
```

Create `src/DroidCast.Core/Diagnostics/LatencyBudgetAnalyzer.cs`:
```csharp
namespace DroidCast.Core.Diagnostics;

public enum BottleneckStage
{
    None,
    PhoneEncoder,
    AdbSocket,
    WindowsD3D11Decode,
    WindowsDxgiPresent
}

public readonly record struct FrameTimingSnapshot(
    double CaptureFps,
    double RenderFps,
    double SocketReadMs,
    double DecodeMs,
    double PresentMs,
    long MailboxDrops,
    long DecodeErrors);

public static class LatencyBudgetAnalyzer
{
    private const double FrameBudgetMs = 16.67;

    public static BottleneckStage ClassifyBottleneck(in FrameTimingSnapshot snapshot)
    {
        double totalHostMs = snapshot.SocketReadMs + snapshot.DecodeMs + snapshot.PresentMs;
        if (snapshot.CaptureFps > 0 && snapshot.CaptureFps < 50.0 && totalHostMs < FrameBudgetMs)
        {
            return BottleneckStage.PhoneEncoder;
        }

        if (totalHostMs <= FrameBudgetMs && snapshot.MailboxDrops == 0)
        {
            return BottleneckStage.None;
        }

        if (snapshot.SocketReadMs >= snapshot.DecodeMs && snapshot.SocketReadMs >= snapshot.PresentMs)
        {
            return BottleneckStage.AdbSocket;
        }

        if (snapshot.DecodeMs >= snapshot.PresentMs)
        {
            return BottleneckStage.WindowsD3D11Decode;
        }

        return BottleneckStage.WindowsDxgiPresent;
    }
}
```

- [ ] **Step 4: Run tests to verify they pass and commit**

Run: `dotnet test tests/DroidCast.Tests/DroidCast.Tests.csproj --filter "StateMachinePropertyTests|LatencyBudgetAnalyzerTests"`
Expected: PASS.

```bash
git add src/DroidCast.Core/Devices/ src/DroidCast.Core/Streaming/ src/DroidCast.Core/Diagnostics/ tests/DroidCast.Tests/StateMachines/ tests/DroidCast.Tests/Diagnostics/
git commit -m "feat(core): add DeviceLifecycle, StreamSession state machines, and LatencyBudgetAnalyzer"
```

---

### Task 3: Protocol Parsers & Bootloop-Safe Debloat Guard (`DroidCast.Core`)

**Files:**
- Create: `src/DroidCast.Core/Protocol/AdbFramingParser.cs`
- Create: `src/DroidCast.Core/Protocol/ScrcpyFrameParser.cs`
- Create: `src/DroidCast.Core/Debloat/DebloatSafetyGuard.cs`
- Test: `tests/DroidCast.Tests/Protocol/AdbFramingParserTests.cs`
- Test: `tests/DroidCast.Tests/Protocol/ScrcpyFrameParserTests.cs`
- Test: `tests/DroidCast.Tests/Debloat/DebloatSafetyGuardTests.cs`

**Interfaces:**
- Consumes: `DroidCast.Core.Contracts.Guard`
- Produces:
  - `AdbFramingParser`: `TryParseHexLengthPrefix(ReadOnlySpan<byte>, out int)`, `ParseTrackDevicesPayload(ReadOnlySpan<byte>)`
  - `ScrcpyFrameParser`: `DeviceHeaderSize=64`, `VideoMetaSize=12`, `PacketHeaderSize=12`, `MaxFrameBytes=16*1024*1024`, `TryParseDeviceHeader`, `TryParseVideoStreamHeader`, `TryParsePacketHeader`, `BuildSetDisplayPowerMessage`
  - `DebloatSafetyGuard`: `IsValidPackageName`, `EvaluateUninstall`

- [ ] **Step 1: Write failing protocol & safety guard tests**

Create `tests/DroidCast.Tests/Protocol/AdbFramingParserTests.cs`:
```csharp
using System.Text;
using DroidCast.Core.Protocol;
using FsCheck.Xunit;
using Xunit;

namespace DroidCast.Tests.Protocol;

public sealed class AdbFramingParserTests
{
    [Theory]
    [InlineData("001A", true, 26)]
    [InlineData("0000", true, 0)]
    [InlineData("FFFF", true, 65535)]
    [InlineData("ZZZZ", false, 0)]
    [InlineData("12", false, 0)]
    public void TryParseHexLengthPrefix_Validates4HexDigits(string text, bool expectedOk, int expectedLen)
    {
        bool ok = AdbFramingParser.TryParseHexLengthPrefix(Encoding.ASCII.GetBytes(text), out int len);
        Assert.Equal(expectedOk, ok);
        if (expectedOk) Assert.Equal(expectedLen, len);
    }

    [Fact]
    public void ParseTrackDevicesPayload_ParsesCrLfAndLfLines()
    {
        var raw = Encoding.UTF8.GetBytes("8310cce2\tdevice\r\n192.168.1.5:5555\tunauthorized\n");
        var list = AdbFramingParser.ParseTrackDevicesPayload(raw);
        Assert.Equal(2, list.Count);
        Assert.Equal("8310cce2", list[0].Serial);
        Assert.Equal("device", list[0].State);
        Assert.Equal("192.168.1.5:5555", list[1].Serial);
        Assert.Equal("unauthorized", list[1].State);
    }

    [Property(MaxTest = 500)]
    public bool TryParseHexLengthPrefix_NeverThrowsOnArbitraryBytes(byte[] bytes)
    {
        if (bytes is null) return true;
        bool ok = AdbFramingParser.TryParseHexLengthPrefix(bytes, out int len);
        return !ok || (len >= 0 && len <= 65535);
    }
}
```

Create `tests/DroidCast.Tests/Protocol/ScrcpyFrameParserTests.cs`:
```csharp
using System.Buffers.Binary;
using DroidCast.Core.Protocol;
using FsCheck.Xunit;
using Xunit;

namespace DroidCast.Tests.Protocol;

public sealed class ScrcpyFrameParserTests
{
    [Fact]
    public void TryParseVideoStreamHeader_ReadsCodecAndDimensions()
    {
        byte[] buf = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 0x68323634); // h264
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(4, 4), 1080);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(8, 4), 2400);

        Assert.True(ScrcpyFrameParser.TryParseVideoStreamHeader(buf, out var header));
        Assert.Equal(1080, header.Width);
        Assert.Equal(2400, header.Height);
    }

    [Fact]
    public void TryParsePacketHeader_RejectsZeroOrOversizedPackets()
    {
        byte[] buf = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), (uint)(ScrcpyFrameParser.MaxFrameBytes + 1));
        var status = ScrcpyFrameParser.TryParsePacketHeader(buf, out _);
        Assert.Equal(FrameParseStatus.InvalidSize, status);
    }

    [Fact]
    public void BuildSetDisplayPowerMessage_UsesScrcpyControlType10()
    {
        Assert.Equal(new byte[] { 10, 0 }, ScrcpyFrameParser.BuildSetDisplayPowerMessage(false));
        Assert.Equal(new byte[] { 10, 2 }, ScrcpyFrameParser.BuildSetDisplayPowerMessage(true));
    }

    [Property(MaxTest = 500)]
    public bool TryParsePacketHeader_EnforcesSizeBounds(byte[] headerBytes)
    {
        if (headerBytes is null) return true;
        var status = ScrcpyFrameParser.TryParsePacketHeader(headerBytes, out var meta);
        return status != FrameParseStatus.Ok || (meta.PacketSize > 0 && meta.PacketSize <= ScrcpyFrameParser.MaxFrameBytes);
    }
}
```

Create `tests/DroidCast.Tests/Debloat/DebloatSafetyGuardTests.cs`:
```csharp
using DroidCast.Core.Debloat;
using Xunit;

namespace DroidCast.Tests.Debloat;

public sealed class DebloatSafetyGuardTests
{
    [Theory]
    [InlineData("android")]
    [InlineData("com.android.systemui")]
    [InlineData("com.oplus.deepthinker")]
    [InlineData("com.android.carrierconfig")]
    [InlineData("com.qualcomm.qti.ims")]
    public void EvaluateUninstall_BlocksBootloopCriticalPackages(string pkg)
    {
        var decision = DebloatSafetyGuard.EvaluateUninstall(pkg);
        Assert.False(decision.Allowed);
        Assert.Equal(DebloatRiskLevel.CriticalBootloop, decision.Risk);
    }

    [Theory]
    [InlineData("com.heytap.market; rm -rf /")]
    [InlineData("com.app | cat")]
    [InlineData("")]
    public void EvaluateUninstall_RejectsShellInjectionOrEmptyNames(string pkg)
    {
        var decision = DebloatSafetyGuard.EvaluateUninstall(pkg);
        Assert.False(decision.Allowed);
    }

    [Fact]
    public void EvaluateUninstall_AllowsSafeBloatwarePackage()
    {
        var decision = DebloatSafetyGuard.EvaluateUninstall("com.heytap.browser");
        Assert.True(decision.Allowed);
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/DroidCast.Tests/DroidCast.Tests.csproj --filter "AdbFramingParserTests|ScrcpyFrameParserTests|DebloatSafetyGuardTests"`
Expected: FAIL with compile errors.

- [ ] **Step 3: Implement `AdbFramingParser.cs`, `ScrcpyFrameParser.cs`, and `DebloatSafetyGuard.cs`**

Create `src/DroidCast.Core/Protocol/AdbFramingParser.cs`:
```csharp
using System.Globalization;
using System.Text;

namespace DroidCast.Core.Protocol;

public readonly record struct AdbDeviceRecord(string Serial, string State);

public static class AdbFramingParser
{
    public static bool TryParseHexLengthPrefix(ReadOnlySpan<byte> header4, out int payloadLength)
    {
        payloadLength = 0;
        if (header4.Length < 4) return false;

        Span<char> chars = stackalloc char[4];
        for (int i = 0; i < 4; i++)
        {
            byte b = header4[i];
            bool isHex = (b >= (byte)'0' && b <= (byte)'9') ||
                         (b >= (byte)'a' && b <= (byte)'f') ||
                         (b >= (byte)'A' && b <= (byte)'F');
            if (!isHex) return false;
            chars[i] = (char)b;
        }

        return int.TryParse(chars, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out payloadLength)
               && payloadLength >= 0 && payloadLength <= 65536;
    }

    public static IReadOnlyList<AdbDeviceRecord> ParseTrackDevicesPayload(ReadOnlySpan<byte> utf8Payload)
    {
        if (utf8Payload.IsEmpty) return Array.Empty<AdbDeviceRecord>();
        string text = Encoding.UTF8.GetString(utf8Payload);
        var result = new List<AdbDeviceRecord>();
        foreach (string rawLine in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            int tab = rawLine.IndexOf('\t');
            if (tab <= 0 || tab == rawLine.Length - 1) continue;
            result.Add(new AdbDeviceRecord(rawLine[..tab].Trim(), rawLine[(tab + 1)..].Trim()));
        }
        return result;
    }
}
```

Create `src/DroidCast.Core/Protocol/ScrcpyFrameParser.cs`:
```csharp
using System.Buffers.Binary;
using System.Text;

namespace DroidCast.Core.Protocol;

public enum FrameParseStatus
{
    Ok,
    TruncatedHeader,
    InvalidSize
}

public readonly record struct ScrcpyVideoStreamHeader(uint CodecId, int Width, int Height);

public readonly record struct ScrcpyPacketMeta(ulong PtsUs, bool IsConfigPacket, bool IsKeyFrame, int PacketSize);

public static class ScrcpyFrameParser
{
    public const int DeviceHeaderSize = 64;
    public const int VideoMetaSize = 12;
    public const int PacketHeaderSize = 12;
    public const int MaxFrameBytes = 16 * 1024 * 1024;
    public const uint CodecH264 = 0x68323634;
    public const uint CodecH265 = 0x68323635;

    public static bool TryParseDeviceHeader(ReadOnlySpan<byte> buffer64, out string deviceName)
    {
        deviceName = string.Empty;
        if (buffer64.Length < DeviceHeaderSize) return false;
        int nul = buffer64[..DeviceHeaderSize].IndexOf((byte)0);
        ReadOnlySpan<byte> slice = nul >= 0 ? buffer64[..nul] : buffer64[..DeviceHeaderSize];
        deviceName = Encoding.UTF8.GetString(slice).Trim();
        return !string.IsNullOrEmpty(deviceName);
    }

    public static bool TryParseVideoStreamHeader(ReadOnlySpan<byte> buffer12, out ScrcpyVideoStreamHeader header)
    {
        header = default;
        if (buffer12.Length < VideoMetaSize) return false;
        uint codec = BinaryPrimitives.ReadUInt32BigEndian(buffer12[..4]);
        int width = BinaryPrimitives.ReadInt32BigEndian(buffer12.Slice(4, 4));
        int height = BinaryPrimitives.ReadInt32BigEndian(buffer12.Slice(8, 4));
        if ((codec != CodecH264 && codec != CodecH265) || width <= 0 || width > 8192 || height <= 0 || height > 8192)
        {
            return false;
        }
        header = new ScrcpyVideoStreamHeader(codec, width, height);
        return true;
    }

    public static FrameParseStatus TryParsePacketHeader(ReadOnlySpan<byte> header12, out ScrcpyPacketMeta meta)
    {
        meta = default;
        if (header12.Length < PacketHeaderSize) return FrameParseStatus.TruncatedHeader;

        ulong ptsAndFlags = BinaryPrimitives.ReadUInt64BigEndian(header12[..8]);
        uint sizeRaw = BinaryPrimitives.ReadUInt32BigEndian(header12.Slice(8, 4));
        if (sizeRaw == 0 || sizeRaw > MaxFrameBytes) return FrameParseStatus.InvalidSize;

        bool isConfig = (ptsAndFlags & (1UL << 63)) != 0;
        bool isKey = (ptsAndFlags & (1UL << 62)) != 0;
        ulong ptsUs = ptsAndFlags & 0x3FFF_FFFF_FFFF_FFFFUL;
        meta = new ScrcpyPacketMeta(ptsUs, isConfig, isKey, (int)sizeRaw);
        return FrameParseStatus.Ok;
    }

    public static byte[] BuildSetDisplayPowerMessage(bool screenOn) =>
        new byte[] { 10, screenOn ? (byte)2 : (byte)0 };
}
```

Create `src/DroidCast.Core/Debloat/DebloatSafetyGuard.cs`:
```csharp
using System.Collections.Frozen;

namespace DroidCast.Core.Debloat;

public enum DebloatRiskLevel
{
    Safe,
    Caution,
    CriticalBootloop
}

public readonly record struct DebloatDecision(bool Allowed, string Reason, DebloatRiskLevel Risk);

public static class DebloatSafetyGuard
{
    private static readonly FrozenSet<string> CriticalPackages = new[]
    {
        "android",
        "com.android.systemui",
        "com.android.settings",
        "com.android.phone",
        "com.android.providers.telephony",
        "com.android.providers.settings",
        "com.android.carrierconfig",
        "com.oplus.deepthinker",
        "com.oplus.athena",
        "com.oplus.powermonitor",
        "com.oplus.smartengine",
        "com.oplus.safecenter",
        "com.qualcomm.qti.ims",
        "org.codeaurora.ims"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsValidPackageName(string? packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName)) return false;
        string trimmed = packageName.Trim();
        if (trimmed.Length > 256 || !trimmed.Contains('.')) return false;
        foreach (char c in trimmed)
        {
            if (!(char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-'))
            {
                return false;
            }
        }
        return true;
    }

    public static DebloatDecision EvaluateUninstall(string? packageName)
    {
        if (string.Equals(packageName?.Trim(), "android", StringComparison.OrdinalIgnoreCase))
        {
            return new DebloatDecision(false, "Core Android framework package cannot be uninstalled.", DebloatRiskLevel.CriticalBootloop);
        }

        if (!IsValidPackageName(packageName))
        {
            return new DebloatDecision(false, "Invalid or unsafe Android package identifier.", DebloatRiskLevel.CriticalBootloop);
        }

        string pkg = packageName!.Trim();
        if (CriticalPackages.Contains(pkg))
        {
            return new DebloatDecision(false, $"Blocked: '{pkg}' is bootloop-critical.", DebloatRiskLevel.CriticalBootloop);
        }

        return new DebloatDecision(true, "Safe for User-0 uninstall with automatic restore snapshot.", DebloatRiskLevel.Safe);
    }
}
```

- [ ] **Step 4: Run tests to verify they pass and commit**

Run: `dotnet test tests/DroidCast.Tests/DroidCast.Tests.csproj --filter "AdbFramingParserTests|ScrcpyFrameParserTests|DebloatSafetyGuardTests"`
Expected: PASS.

```bash
git add src/DroidCast.Core/Protocol/ src/DroidCast.Core/Debloat/ tests/DroidCast.Tests/Protocol/ tests/DroidCast.Tests/Debloat/
git commit -m "feat(core): add AdbFramingParser, ScrcpyFrameParser, and DebloatSafetyGuard"
```

---

### Task 4: Engine ADB Client, Atomic JSON Stores, & Safe Debloat Service (`DroidCast.Engine`)

**Files:**
- Create: `src/DroidCast.Engine/Adb/IAdbClient.cs`
- Create: `src/DroidCast.Engine/Adb/AdbClient.cs`
- Create: `src/DroidCast.Engine/Storage/DeviceStore.cs`
- Create: `src/DroidCast.Engine/Storage/DebloatHistoryStore.cs`
- Create: `src/DroidCast.Engine/Debloat/DebloatService.cs`
- Test: `tests/DroidCast.Tests/Engine/DebloatServiceAndStoreTests.cs`

**Interfaces:**
- Consumes: `DroidCast.Core.Contracts.Guard`, `DroidCast.Core.Debloat.DebloatSafetyGuard`, `DroidCast.Core.Protocol.AdbFramingParser`
- Produces:
  - `IAdbClient` (`TrackDevicesAsync`, `RunAsync`, `ShellAsync`, `EnableTcpIpAsync`, `GetWlanIpAsync`, `PairAsync`, `ConnectAsync`, `PushIfChangedAsync`, `ForwardTcpAsync`)
  - `DeviceStore` (`LoadAsync`, `UpsertAsync`)
  - `DebloatHistoryStore` (`LoadAsync`, `AppendAsync`)
  - `DebloatService` (`ListUserZeroPackagesAsync`, `SafeUninstallAsync`, `RestoreAsync`)

- [ ] **Step 1: Write failing tests proving backup-before-uninstall and atomic JSON persistence**

Create `tests/DroidCast.Tests/Engine/DebloatServiceAndStoreTests.cs`:
```csharp
using DroidCast.Core.Debloat;
using DroidCast.Core.Protocol;
using DroidCast.Engine.Adb;
using DroidCast.Engine.Debloat;
using DroidCast.Engine.Storage;
using Xunit;

namespace DroidCast.Tests.Engine;

public sealed class DebloatServiceAndStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"droidcast-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task SafeUninstallAsync_WritesBackupBeforeRunningAdb_AndBlocksCriticalPackage()
    {
        Directory.CreateDirectory(_tempDir);
        var historyPath = Path.Combine(_tempDir, "debloat_history.json");
        var store = new DebloatHistoryStore(historyPath);
        var fakeAdb = new RecordingAdbClient();
        var svc = new DebloatService(fakeAdb, store);

        var blocked = await svc.SafeUninstallAsync("8310cce2", "com.oplus.deepthinker", CancellationToken.None);
        Assert.False(blocked.Allowed);
        Assert.Empty(fakeAdb.ShellCommands);

        var allowed = await svc.SafeUninstallAsync("8310cce2", "com.heytap.browser", CancellationToken.None);
        Assert.True(allowed.Allowed);
        Assert.Single(fakeAdb.ShellCommands);
        Assert.Contains("pm uninstall --user 0 com.heytap.browser", fakeAdb.ShellCommands[0]);

        var history = await store.LoadAsync(CancellationToken.None);
        Assert.Single(history);
        Assert.Equal("com.heytap.browser", history[0].PackageName);
    }

    [Fact]
    public async Task DeviceStore_UpsertsAtomically_WithoutLeavingTempFiles()
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Combine(_tempDir, "devices.json");
        var store = new DeviceStore(path);

        await store.UpsertAsync(new SavedDeviceRecord("8310cce2", "CPH2095", "192.168.1.44", 5555), CancellationToken.None);
        await store.UpsertAsync(new SavedDeviceRecord("8310cce2", "CPH2095", "192.168.1.99", 5555), CancellationToken.None);

        var items = await store.LoadAsync(CancellationToken.None);
        Assert.Single(items);
        Assert.Equal("192.168.1.99", items[0].LastIp);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    private sealed class RecordingAdbClient : IAdbClient
    {
        public List<string> ShellCommands { get; } = new();
        public async IAsyncEnumerable<IReadOnlyList<AdbDeviceRecord>> TrackDevicesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task<AdbCommandResult> RunAsync(string? serial, IReadOnlyList<string> args, CancellationToken ct)
            => Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty));
        public Task<string> ShellAsync(string serial, string shellCmd, CancellationToken ct)
        {
            ShellCommands.Add(shellCmd);
            return Task.FromResult("Success");
        }
        public Task<bool> EnableTcpIpAsync(string serial, int port, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> GetWlanIpAsync(string serial, CancellationToken ct) => Task.FromResult<string?>("192.168.1.44");
        public Task<bool> PairAsync(string endpoint, string pairingCode, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ConnectAsync(string endpoint, TimeSpan timeout, CancellationToken ct) => Task.FromResult(true);
        public Task PushIfChangedAsync(string serial, string localPath, string remotePath, CancellationToken ct) => Task.CompletedTask;
        public Task ForwardTcpAsync(string serial, int localPort, string remoteAbstract, CancellationToken ct) => Task.CompletedTask;
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/DroidCast.Tests/DroidCast.Tests.csproj --filter DebloatServiceAndStoreTests`
Expected: FAIL with compile errors.

- [ ] **Step 3: Implement `IAdbClient`, `AdbClient`, `DeviceStore`, `DebloatHistoryStore`, and `DebloatService`**

Create `src/DroidCast.Engine/Adb/IAdbClient.cs`:
```csharp
using DroidCast.Core.Protocol;

namespace DroidCast.Engine.Adb;

public sealed record AdbCommandResult(int ExitCode, string StdOut, string StdErr);

public interface IAdbClient
{
    IAsyncEnumerable<IReadOnlyList<AdbDeviceRecord>> TrackDevicesAsync(CancellationToken ct);
    Task<AdbCommandResult> RunAsync(string? serial, IReadOnlyList<string> args, CancellationToken ct);
    Task<string> ShellAsync(string serial, string shellCmd, CancellationToken ct);
    Task<bool> EnableTcpIpAsync(string serial, int port, CancellationToken ct);
    Task<string?> GetWlanIpAsync(string serial, CancellationToken ct);
    Task<bool> PairAsync(string endpoint, string pairingCode, CancellationToken ct);
    Task<bool> ConnectAsync(string endpoint, TimeSpan timeout, CancellationToken ct);
    Task PushIfChangedAsync(string serial, string localPath, string remotePath, CancellationToken ct);
    Task ForwardTcpAsync(string serial, int localPort, string remoteAbstract, CancellationToken ct);
}
```

Create `src/DroidCast.Engine/Adb/AdbClient.cs`:
```csharp
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DroidCast.Core.Contracts;
using DroidCast.Core.Protocol;

namespace DroidCast.Engine.Adb;

public sealed partial class AdbClient : IAdbClient
{
    private readonly string _adbPath;

    public AdbClient(string? adbPath = null)
    {
        _adbPath = adbPath ?? ResolveAdbPath();
    }

    public static string ResolveAdbPath()
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "adb.exe");
        if (File.Exists(bundled)) return bundled;
        const string local = @"C:\Users\IP\tools\platform-tools\adb.exe";
        return File.Exists(local) ? local : "adb.exe";
    }

    public async IAsyncEnumerable<IReadOnlyList<AdbDeviceRecord>> TrackDevicesAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        await RunAsync(null, new[] { "start-server" }, ct);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", 5037, ct);
        NetworkStream stream = tcp.GetStream();

        const string req = "host:track-devices";
        byte[] packet = Encoding.ASCII.GetBytes($"{req.Length:x4}{req}");
        await stream.WriteAsync(packet, ct);

        byte[] status = new byte[4];
        await ReadExactAsync(stream, status, ct);
        if (Encoding.ASCII.GetString(status) != "OKAY")
        {
            throw new InvalidOperationException("ADB server rejected host:track-devices.");
        }

        byte[] lenBuf = new byte[4];
        while (!ct.IsCancellationRequested)
        {
            await ReadExactAsync(stream, lenBuf, ct);
            if (!AdbFramingParser.TryParseHexLengthPrefix(lenBuf, out int len))
            {
                throw new InvalidDataException("Invalid ADB track-devices length prefix.");
            }

            if (len == 0)
            {
                yield return Array.Empty<AdbDeviceRecord>();
                continue;
            }

            byte[] payload = new byte[len];
            await ReadExactAsync(stream, payload, ct);
            yield return AdbFramingParser.ParseTrackDevicesPayload(payload);
        }
    }

    public async Task<AdbCommandResult> RunAsync(string? serial, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(_adbPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (!string.IsNullOrWhiteSpace(serial))
        {
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add(serial);
        }
        foreach (string a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start adb.exe.");
        Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return new AdbCommandResult(proc.ExitCode, await outTask, await errTask);
    }

    public async Task<string> ShellAsync(string serial, string shellCmd, CancellationToken ct)
    {
        var res = await RunAsync(serial, new[] { "shell", shellCmd }, ct);
        return string.IsNullOrWhiteSpace(res.StdOut) ? res.StdErr : res.StdOut;
    }

    public async Task<bool> EnableTcpIpAsync(string serial, int port, CancellationToken ct)
    {
        Guard.InRange(port, 1024, 65535, nameof(port));
        var res = await RunAsync(serial, new[] { "tcpip", port.ToString() }, ct);
        return res.ExitCode == 0;
    }

    public async Task<string?> GetWlanIpAsync(string serial, CancellationToken ct)
    {
        string raw = await ShellAsync(serial, "ip -f inet addr show wlan0", ct);
        var match = InetRegex().Match(raw);
        return match.Success ? match.Groups[1].Value : null;
    }

    public async Task<bool> PairAsync(string endpoint, string pairingCode, CancellationToken ct)
    {
        var res = await RunAsync(null, new[] { "pair", endpoint, pairingCode }, ct);
        return res.ExitCode == 0 && res.StdOut.Contains("Successfully paired", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> ConnectAsync(string endpoint, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            var res = await RunAsync(null, new[] { "connect", endpoint }, linked.Token);
            return res.StdOut.Contains("connected to", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public async Task PushIfChangedAsync(string serial, string localPath, string remotePath, CancellationToken ct)
    {
        Guard.Requires(File.Exists(localPath), $"Missing server binary: {localPath}");
        byte[] hashBytes = await SHA256.HashDataAsync(File.OpenRead(localPath), ct);
        string localHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
        string remoteCheck = await ShellAsync(serial, $"sha256sum {remotePath} 2>/dev/null || true", ct);
        if (remoteCheck.StartsWith(localHash, StringComparison.OrdinalIgnoreCase)) return;

        var res = await RunAsync(serial, new[] { "push", localPath, remotePath }, ct);
        Guard.Requires(res.ExitCode == 0, $"adb push failed: {res.StdErr}");
    }

    public async Task ForwardTcpAsync(string serial, int localPort, string remoteAbstract, CancellationToken ct)
    {
        var res = await RunAsync(serial, new[] { "forward", $"tcp:{localPort}", $"localabstract:{remoteAbstract}" }, ct);
        Guard.Requires(res.ExitCode == 0, $"adb forward failed: {res.StdErr}");
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (n == 0) throw new EndOfStreamException("ADB stream closed unexpectedly.");
            offset += n;
        }
    }

    [GeneratedRegex(@"inet\s+(\d+\.\d+\.\d+\.\d+)/", RegexOptions.CultureInvariant)]
    private static partial Regex InetRegex();
}
```

Create `src/DroidCast.Engine/Storage/DeviceStore.cs`:
```csharp
using System.Text.Json;

namespace DroidCast.Engine.Storage;

public sealed record SavedDeviceRecord(string Serial, string Model, string LastIp, int Port);

public sealed class DeviceStore
{
    private readonly string _filePath;

    public DeviceStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DroidCast",
            "devices.json");
    }

    public async Task<IReadOnlyList<SavedDeviceRecord>> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath)) return Array.Empty<SavedDeviceRecord>();
        await using var fs = File.OpenRead(_filePath);
        return await JsonSerializer.DeserializeAsync<List<SavedDeviceRecord>>(fs, cancellationToken: ct)
               ?? new List<SavedDeviceRecord>();
    }

    public async Task UpsertAsync(SavedDeviceRecord record, CancellationToken ct)
    {
        var list = (await LoadAsync(ct)).Where(d => d.Serial != record.Serial).ToList();
        list.Add(record);
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        string tmp = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        await using (var fs = File.Create(tmp))
        {
            await JsonSerializer.SerializeAsync(fs, list, cancellationToken: ct);
        }
        File.Move(tmp, _filePath, overwrite: true);
    }
}
```

Create `src/DroidCast.Engine/Storage/DebloatHistoryStore.cs`:
```csharp
using System.Text.Json;

namespace DroidCast.Engine.Storage;

public sealed record DebloatHistoryEntry(string Serial, string PackageName, DateTimeOffset TimestampUtc);

public sealed class DebloatHistoryStore
{
    private readonly string _filePath;

    public DebloatHistoryStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DroidCast",
            "debloat_history.json");
    }

    public async Task<IReadOnlyList<DebloatHistoryEntry>> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath)) return Array.Empty<DebloatHistoryEntry>();
        await using var fs = File.OpenRead(_filePath);
        return await JsonSerializer.DeserializeAsync<List<DebloatHistoryEntry>>(fs, cancellationToken: ct)
               ?? new List<DebloatHistoryEntry>();
    }

    public async Task AppendAsync(DebloatHistoryEntry entry, CancellationToken ct)
    {
        var list = (await LoadAsync(ct)).ToList();
        list.Add(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        string tmp = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        await using (var fs = File.Create(tmp))
        {
            await JsonSerializer.SerializeAsync(fs, list, cancellationToken: ct);
        }
        File.Move(tmp, _filePath, overwrite: true);
    }
}
```

Create `src/DroidCast.Engine/Debloat/DebloatService.cs`:
```csharp
using DroidCast.Core.Contracts;
using DroidCast.Core.Debloat;
using DroidCast.Engine.Adb;
using DroidCast.Engine.Storage;

namespace DroidCast.Engine.Debloat;

public sealed class DebloatService
{
    private readonly IAdbClient _adb;
    private readonly DebloatHistoryStore _history;

    public DebloatService(IAdbClient adb, DebloatHistoryStore history)
    {
        _adb = Guard.AgainstNull(adb, nameof(adb));
        _history = Guard.AgainstNull(history, nameof(history));
    }

    public async Task<IReadOnlyList<string>> ListUserZeroPackagesAsync(string serial, CancellationToken ct)
    {
        string raw = await _adb.ShellAsync(serial, "pm list packages --user 0", ct);
        return raw.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                  .Select(line => line.StartsWith("package:", StringComparison.Ordinal) ? line[8..].Trim() : line.Trim())
                  .Where(p => !string.IsNullOrEmpty(p))
                  .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                  .ToArray();
    }

    public async Task<DebloatDecision> SafeUninstallAsync(string serial, string packageName, CancellationToken ct)
    {
        var decision = DebloatSafetyGuard.EvaluateUninstall(packageName);
        if (!decision.Allowed) return decision;

        string pkg = packageName.Trim();
        await _history.AppendAsync(new DebloatHistoryEntry(serial, pkg, DateTimeOffset.UtcNow), ct);
        await _adb.ShellAsync(serial, $"pm uninstall --user 0 {pkg}", ct);
        return decision;
    }

    public async Task RestoreAsync(string serial, string packageName, CancellationToken ct)
    {
        Guard.Requires(DebloatSafetyGuard.IsValidPackageName(packageName), $"Invalid package '{packageName}'.");
        await _adb.ShellAsync(serial, $"cmd package install-existing --user 0 {packageName.Trim()}", ct);
    }
}
```

- [ ] **Step 4: Run tests to verify they pass and commit**

Run: `dotnet test tests/DroidCast.Tests/DroidCast.Tests.csproj --filter DebloatServiceAndStoreTests`
Expected: PASS.

```bash
git add src/DroidCast.Engine/Adb/ src/DroidCast.Engine/Storage/ src/DroidCast.Engine/Debloat/ tests/DroidCast.Tests/Engine/DebloatServiceAndStoreTests.cs
git commit -m "feat(engine): add AdbClient, atomic JSON stores, and safe DebloatService"
```

---

### Task 5: `LatestFrameMailbox`, `ScrcpySessionHost`, & `D3D11VideoPipeline` (`DroidCast.Engine`)

**Files:**
- Create: `src/DroidCast.Engine/Streaming/LatestFrameMailbox.cs`
- Create: `src/DroidCast.Engine/Streaming/ScrcpySessionHost.cs`
- Create: `src/DroidCast.Engine/Video/D3D11VideoPipeline.cs`
- Create: `scripts/fetch-native-deps.ps1`
- Test: `tests/DroidCast.Tests/Engine/LatestFrameMailboxTests.cs`

**Interfaces:**
- Consumes: `ScrcpyFrameParser`, `StreamSessionStateMachine`, `LatencyBudgetAnalyzer`, `IAdbClient`, `Guard`
- Produces:
  - `LatestFrameMailbox` (`PublishFrame`, `TryTakeLatest`, `DroppedOverwriteCount`)
  - `ScrcpySessionHost` (`StartAsync`, `SetDisplayPowerAsync`, `DisposeAsync`)
  - `D3D11VideoPipeline` (`Initialize(nint hwnd, int width, int height)`, `DecodeAndPresent(ReadOnlySpan<byte> nal, ScrcpyPacketMeta meta, double socketReadMs, long mailboxOverwrites)`, `Resize(int width, int height)`, `LastSnapshot`)

- [ ] **Step 1: Write failing tests for `LatestFrameMailbox`**

Create `tests/DroidCast.Tests/Engine/LatestFrameMailboxTests.cs`:
```csharp
using DroidCast.Core.Contracts;
using DroidCast.Core.Protocol;
using DroidCast.Engine.Streaming;
using Xunit;

namespace DroidCast.Tests.Engine;

public sealed class LatestFrameMailboxTests
{
    [Fact]
    public void PublishFrame_OverwritesUnconsumedFrame_AndTracksDropCount()
    {
        var mailbox = new LatestFrameMailbox(maxFrameBytes: 1024);
        var h1 = new ScrcpyPacketMeta(100, false, true, 4);
        var h2 = new ScrcpyPacketMeta(200, false, false, 4);

        mailbox.PublishFrame(new byte[] { 1, 2, 3, 4 }, h1, 1.0);
        mailbox.PublishFrame(new byte[] { 5, 6, 7, 8 }, h2, 1.2);

        Assert.Equal(1, mailbox.DroppedOverwriteCount);

        byte[] dest = new byte[1024];
        bool took = mailbox.TryTakeLatest(dest, out ScrcpyPacketMeta outMeta, out int outLen, out double readMs);
        Assert.True(took);
        Assert.Equal(200UL, outMeta.PtsUs);
        Assert.Equal(4, outLen);
        Assert.Equal(1.2, readMs);
        Assert.Equal(new byte[] { 5, 6, 7, 8 }, dest[..4]);

        Assert.False(mailbox.TryTakeLatest(dest, out _, out _, out _));
    }

    [Fact]
    public void PublishFrame_RejectsOversizedPayload()
    {
        var mailbox = new LatestFrameMailbox(maxFrameBytes: 64);
        var meta = new ScrcpyPacketMeta(100, false, false, 65);
        Assert.Throws<ContractViolationException>(() => mailbox.PublishFrame(new byte[65], meta, 0.5));
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/DroidCast.Tests/DroidCast.Tests.csproj --filter LatestFrameMailboxTests`
Expected: FAIL with compile error.

- [ ] **Step 3: Implement `LatestFrameMailbox`, `ScrcpySessionHost`, `D3D11VideoPipeline`, and `scripts/fetch-native-deps.ps1`**

Create `src/DroidCast.Engine/Streaming/LatestFrameMailbox.cs`:
```csharp
using DroidCast.Core.Contracts;
using DroidCast.Core.Protocol;

namespace DroidCast.Engine.Streaming;

public sealed class LatestFrameMailbox
{
    private readonly byte[][] _slots;
    private readonly ScrcpyPacketMeta[] _metas = new ScrcpyPacketMeta[2];
    private readonly int[] _lengths = new int[2];
    private readonly double[] _readMs = new double[2];
    private readonly object _gate = new();
    private int _writeIndex;
    private int _readyIndex = -1;
    private long _droppedOverwrites;

    public LatestFrameMailbox(int maxFrameBytes = ScrcpyFrameParser.MaxFrameBytes)
    {
        Guard.InRange(maxFrameBytes, 1, ScrcpyFrameParser.MaxFrameBytes, nameof(maxFrameBytes));
        MaxFrameBytes = maxFrameBytes;
        _slots = new[] { new byte[maxFrameBytes], new byte[maxFrameBytes] };
    }

    public int MaxFrameBytes { get; }
    public long DroppedOverwriteCount => Interlocked.Read(ref _droppedOverwrites);

    public void PublishFrame(ReadOnlySpan<byte> payload, ScrcpyPacketMeta meta, double socketReadMs)
    {
        Guard.Requires(payload.Length > 0 && payload.Length <= MaxFrameBytes,
            $"Frame size {payload.Length} exceeds mailbox bound {MaxFrameBytes}.");

        lock (_gate)
        {
            if (_readyIndex >= 0) Interlocked.Increment(ref _droppedOverwrites);
            payload.CopyTo(_slots[_writeIndex]);
            _metas[_writeIndex] = meta;
            _lengths[_writeIndex] = payload.Length;
            _readMs[_writeIndex] = socketReadMs;
            _readyIndex = _writeIndex;
            _writeIndex = 1 - _writeIndex;
        }
    }

    public bool TryTakeLatest(Span<byte> destination, out ScrcpyPacketMeta meta, out int length, out double socketReadMs)
    {
        lock (_gate)
        {
            if (_readyIndex < 0)
            {
                meta = default;
                length = 0;
                socketReadMs = 0;
                return false;
            }

            int idx = _readyIndex;
            _readyIndex = -1;
            length = _lengths[idx];
            Guard.Requires(destination.Length >= length, "Destination span is smaller than frame length.");
            _slots[idx].AsSpan(0, length).CopyTo(destination);
            meta = _metas[idx];
            socketReadMs = _readMs[idx];
            return true;
        }
    }
}
```

Create `src/DroidCast.Engine/Streaming/ScrcpySessionHost.cs`:
```csharp
using System.Diagnostics;
using System.Net.Sockets;
using DroidCast.Core.Contracts;
using DroidCast.Core.Protocol;
using DroidCast.Core.Streaming;
using DroidCast.Engine.Adb;

namespace DroidCast.Engine.Streaming;

public sealed class ScrcpySessionHost : IAsyncDisposable
{
    private readonly IAdbClient _adb;
    private readonly LatestFrameMailbox _mailbox;
    private readonly StreamSessionStateMachine _stateMachine = new();
    private TcpClient? _videoSocket;
    private TcpClient? _controlSocket;
    private NetworkStream? _controlStream;
    private CancellationTokenSource? _cts;
    private Task? _readerTask;

    public ScrcpySessionHost(IAdbClient adb, LatestFrameMailbox mailbox)
    {
        _adb = Guard.AgainstNull(adb, nameof(adb));
        _mailbox = Guard.AgainstNull(mailbox, nameof(mailbox));
    }

    public StreamState State => _stateMachine.CurrentState;
    public ScrcpyVideoStreamHeader VideoMeta { get; private set; }
    public string DeviceName { get; private set; } = string.Empty;

    public async Task StartAsync(
        string serial,
        string localServerJarPath,
        int localPort = 27183,
        int maxFps = 60,
        int bitRate = 12_000_000,
        CancellationToken ct = default)
    {
        _stateMachine.Apply(new StreamEvent.StartRequested(maxFps, bitRate));
        await _adb.PushIfChangedAsync(serial, localServerJarPath, "/data/local/tmp/droidcast-server.jar", ct);
        await _adb.ForwardTcpAsync(serial, localPort, "scrcpy", ct);

        _ = _adb.ShellAsync(
            serial,
            $"CLASSPATH=/data/local/tmp/droidcast-server.jar app_process / com.genymobile.scrcpy.Server 2.7 tunnel_forward=true max_fps={maxFps} video_bit_rate={bitRate} video_codec=h264 audio=false control=true send_frame_meta=true send_dummy_byte=false power_off_on_close=false",
            ct);

        _videoSocket = new TcpClient { NoDelay = true };
        await _videoSocket.ConnectAsync("127.0.0.1", localPort, ct);
        _controlSocket = new TcpClient { NoDelay = true };
        await _controlSocket.ConnectAsync("127.0.0.1", localPort, ct);
        _controlStream = _controlSocket.GetStream();

        NetworkStream videoStream = _videoSocket.GetStream();
        byte[] devBuf = new byte[ScrcpyFrameParser.DeviceHeaderSize];
        await videoStream.ReadExactlyAsync(devBuf, ct);
        if (ScrcpyFrameParser.TryParseDeviceHeader(devBuf, out string devName)) DeviceName = devName;

        byte[] metaBuf = new byte[ScrcpyFrameParser.VideoMetaSize];
        await videoStream.ReadExactlyAsync(metaBuf, ct);
        if (!ScrcpyFrameParser.TryParseVideoStreamHeader(metaBuf, out var meta))
        {
            _stateMachine.Apply(new StreamEvent.FatalError("Invalid scrcpy video header"));
            throw new InvalidDataException("Invalid scrcpy video stream metadata header.");
        }
        VideoMeta = meta;
        _stateMachine.Apply(new StreamEvent.ServerReady());

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _readerTask = Task.Factory.StartNew(
            () => ReadLoopAsync(videoStream, _cts.Token),
            _cts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    public async Task SetDisplayPowerAsync(bool screenOn, CancellationToken ct)
    {
        if (_controlStream is null) return;
        byte[] msg = ScrcpyFrameParser.BuildSetDisplayPowerMessage(screenOn);
        await _controlStream.WriteAsync(msg, ct);
    }

    private async Task ReadLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] hdrBuf = new byte[ScrcpyFrameParser.PacketHeaderSize];
        byte[] frameBuf = new byte[ScrcpyFrameParser.MaxFrameBytes];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                long t0 = Stopwatch.GetTimestamp();
                await stream.ReadExactlyAsync(hdrBuf, ct);
                if (ScrcpyFrameParser.TryParsePacketHeader(hdrBuf, out var meta) != FrameParseStatus.Ok)
                {
                    _stateMachine.Apply(new StreamEvent.FatalError("Invalid packet header"));
                    break;
                }

                await stream.ReadExactlyAsync(frameBuf.AsMemory(0, meta.PacketSize), ct);
                double readMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                _mailbox.PublishFrame(frameBuf.AsSpan(0, meta.PacketSize), meta, readMs);
                if (_stateMachine.CurrentState == StreamState.StartingSession)
                {
                    _stateMachine.Apply(new StreamEvent.FirstFrameReceived());
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException ex)
        {
            _stateMachine.Apply(new StreamEvent.SocketDisconnected(ex.Message));
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        if (_readerTask is not null)
        {
            try { await _readerTask; } catch { /* expected on cancel */ }
        }
        _controlStream?.Dispose();
        _controlSocket?.Dispose();
        _videoSocket?.Dispose();
        _cts?.Dispose();
        _stateMachine.Apply(new StreamEvent.StopRequested());
    }
}
```

Create `src/DroidCast.Engine/Video/D3D11VideoPipeline.cs`:
```csharp
using System.Diagnostics;
using System.Runtime.InteropServices;
using DroidCast.Core.Contracts;
using DroidCast.Core.Diagnostics;
using DroidCast.Core.Protocol;
using FFmpeg.AutoGen;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;

namespace DroidCast.Engine.Video;

public sealed unsafe class D3D11VideoPipeline : IDisposable
{
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private ID3D11VideoDevice? _videoDevice;
    private ID3D11VideoContext? _videoContext;
    private ID3D11VideoProcessorEnumerator? _vpEnum;
    private ID3D11VideoProcessor? _videoProcessor;
    private IDXGISwapChain1? _swapChain;
    private bool _allowTearing;
    private int _width;
    private int _height;
    private long _decodeErrors;

    private AVBufferRef* _hwDeviceCtx;
    private AVCodecContext* _codecCtx;
    private AVFrame* _frame;
    private AVPacket* _packet;

    public FrameTimingSnapshot LastSnapshot { get; private set; }

    public void Initialize(nint hwnd, int width, int height)
    {
        Guard.Requires(hwnd != nint.Zero, "HWND must be non-zero.");
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);

        D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 },
            out _device,
            out _context).CheckError();

        using (var mt = _device!.QueryInterface<ID3D11Multithread>())
        {
            mt.SetMultithreadProtected(true);
        }

        _videoDevice = _device.QueryInterface<ID3D11VideoDevice>();
        _videoContext = _context!.QueryInterface<ID3D11VideoContext>();

        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory2 = adapter.GetParent<IDXGIFactory2>();
        using var factory5 = factory2.QueryInterfaceOrNull<IDXGIFactory5>();
        _allowTearing = factory5 is not null && factory5.PresentAllowTearing;

        var scDesc = new SwapChainDescription1
        {
            Width = (uint)_width,
            Height = (uint)_height,
            Format = Format.B8G8R8A8_UNorm,
            BufferCount = 2,
            BufferUsage = Usage.RenderTargetOutput,
            SampleDescription = new SampleDescription(1, 0),
            SwapEffect = SwapEffect.FlipDiscard,
            Flags = _allowTearing ? SwapChainFlags.AllowTearing : SwapChainFlags.None
        };
        _swapChain = factory2.CreateSwapChainForHwnd(_device, hwnd, scDesc);
        factory2.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAltEnter);

        InitializeVideoProcessor(_width, _height);
        InitializeFFmpegD3D11VA();
    }

    private void InitializeVideoProcessor(int w, int h)
    {
        var contentDesc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)w,
            InputHeight = (uint)h,
            OutputWidth = (uint)w,
            OutputHeight = (uint)h,
            Usage = VideoUsage.PlaybackNormal
        };
        _vpEnum?.Dispose();
        _videoProcessor?.Dispose();
        _vpEnum = _videoDevice!.CreateVideoProcessorEnumerator(contentDesc);
        _videoProcessor = _videoDevice.CreateVideoProcessor(_vpEnum, 0);
    }

    private void InitializeFFmpegD3D11VA()
    {
        _hwDeviceCtx = ffmpeg.av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
        Guard.Requires(_hwDeviceCtx != null, "av_hwdevice_ctx_alloc failed.");

        var hwCtx = (AVHWDeviceContext*)_hwDeviceCtx->data;
        var d3dCtx = (AVD3D11VADeviceContext*)hwCtx->hwctx;
        Marshal.AddRef(_device!.NativePointer);
        Marshal.AddRef(_context!.NativePointer);
        Marshal.AddRef(_videoDevice!.NativePointer);
        Marshal.AddRef(_videoContext!.NativePointer);
        d3dCtx->device = (ID3D11Device*)_device.NativePointer;
        d3dCtx->device_context = (ID3D11DeviceContext*)_context.NativePointer;
        d3dCtx->video_device = (ID3D11VideoDevice*)_videoDevice.NativePointer;
        d3dCtx->video_context = (ID3D11VideoContext*)_videoContext.NativePointer;

        Guard.Requires(ffmpeg.av_hwdevice_ctx_init(_hwDeviceCtx) >= 0, "av_hwdevice_ctx_init failed.");

        AVCodec* codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_H264);
        Guard.Requires(codec != null, "H.264 decoder not found.");
        _codecCtx = ffmpeg.avcodec_alloc_context3(codec);
        _codecCtx->hw_device_ctx = ffmpeg.av_buffer_ref(_hwDeviceCtx);
        _codecCtx->get_format = (AVCodecContext_get_format_func)SelectD3D11Format;
        Guard.Requires(ffmpeg.avcodec_open2(_codecCtx, codec, null) >= 0, "avcodec_open2 failed.");

        _frame = ffmpeg.av_frame_alloc();
        _packet = ffmpeg.av_packet_alloc();
    }

    private static AVPixelFormat SelectD3D11Format(AVCodecContext* ctx, AVPixelFormat* pixFmts)
    {
        for (AVPixelFormat* p = pixFmts; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
        {
            if (*p == AVPixelFormat.AV_PIX_FMT_D3D11) return *p;
        }
        return AVPixelFormat.AV_PIX_FMT_NONE;
    }

    public void DecodeAndPresent(ReadOnlySpan<byte> nal, ScrcpyPacketMeta meta, double socketReadMs, long mailboxOverwrites)
    {
        if (_codecCtx == null || _swapChain is null) return;

        long t0 = Stopwatch.GetTimestamp();
        fixed (byte* ptr = nal)
        {
            _packet->data = ptr;
            _packet->size = nal.Length;
            _packet->pts = meta.IsConfigPacket ? ffmpeg.AV_NOPTS_VALUE : (long)meta.PtsUs;
            if (ffmpeg.avcodec_send_packet(_codecCtx, _packet) < 0)
            {
                Interlocked.Increment(ref _decodeErrors);
                return;
            }
        }

        while (ffmpeg.avcodec_receive_frame(_codecCtx, _frame) == 0)
        {
            long t1 = Stopwatch.GetTimestamp();
            try
            {
                PresentD3D11Frame(_frame);
            }
            finally
            {
                ffmpeg.av_frame_unref(_frame);
            }
            long t2 = Stopwatch.GetTimestamp();

            double decodeMs = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
            double presentMs = Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;
            LastSnapshot = new FrameTimingSnapshot(60.0, 60.0, socketReadMs, decodeMs, presentMs, mailboxOverwrites, Interlocked.Read(ref _decodeErrors));
        }
    }

    private void PresentD3D11Frame(AVFrame* frame)
    {
        nint texPtr = (nint)frame->data[0];
        uint arraySlice = (uint)(nint)frame->data[1];
        if (texPtr == nint.Zero) return;

        Marshal.AddRef(texPtr);
        using var inputTex = new ID3D11Texture2D(texPtr);
        using var backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);

        var inDesc = new VideoProcessorInputViewDescription
        {
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { ArraySlice = arraySlice }
        };
        var outDesc = new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2D
        };

        using var inView = _videoDevice!.CreateVideoProcessorInputView(inputTex, _vpEnum!, inDesc);
        using var outView = _videoDevice.CreateVideoProcessorOutputView(backBuffer, _vpEnum!, outDesc);
        var stream = new VideoProcessorStream { Enable = true, InputSurface = inView };
        _videoContext!.VideoProcessorBlt(_videoProcessor!, outView, 0, 1, new[] { stream });

        var presentFlags = _allowTearing ? PresentFlags.AllowTearing : PresentFlags.None;
        var res = _swapChain.Present(0, presentFlags);
        if (res == ResultCode.DeviceRemoved || res == ResultCode.DeviceReset)
        {
            throw new InvalidOperationException("D3D11 device lost; reinitialization required.");
        }
    }

    public void Resize(int width, int height)
    {
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);
        _swapChain?.ResizeBuffers(2, (uint)_width, (uint)_height, Format.B8G8R8A8_UNorm,
            _allowTearing ? SwapChainFlags.AllowTearing : SwapChainFlags.None);
        InitializeVideoProcessor(_width, _height);
    }

    public void Dispose()
    {
        if (_packet != null) { fixed (AVPacket** p = &_packet) ffmpeg.av_packet_free(p); }
        if (_frame != null) { fixed (AVFrame** f = &_frame) ffmpeg.av_frame_free(f); }
        if (_codecCtx != null) { fixed (AVCodecContext** c = &_codecCtx) ffmpeg.avcodec_free_context(c); }
        if (_hwDeviceCtx != null) { fixed (AVBufferRef** h = &_hwDeviceCtx) ffmpeg.av_buffer_unref(h); }
        _swapChain?.Dispose();
        _videoProcessor?.Dispose();
        _vpEnum?.Dispose();
        _videoContext?.Dispose();
        _videoDevice?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }
}
```

Create `scripts/fetch-native-deps.ps1`:
```powershell
param([string]$OutDir = "$PSScriptRoot\..\native-deps")
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$scrcpyUrl = "https://github.com/Genymobile/scrcpy/releases/download/v2.7/scrcpy-server-v2.7"
$scrcpyDst = Join-Path $OutDir "scrcpy-server"
if (-not (Test-Path $scrcpyDst)) {
    Invoke-WebRequest -Uri $scrcpyUrl -OutFile $scrcpyDst
}
Write-Host "Staged scrcpy-server at $scrcpyDst"
```

- [ ] **Step 4: Run tests to verify they pass and commit**

Run: `dotnet test tests/DroidCast.Tests/DroidCast.Tests.csproj --filter LatestFrameMailboxTests`
Expected: PASS.

```bash
git add src/DroidCast.Engine/Streaming/ src/DroidCast.Engine/Video/ scripts/fetch-native-deps.ps1 tests/DroidCast.Tests/Engine/LatestFrameMailboxTests.cs
git commit -m "feat(engine): add LatestFrameMailbox, ScrcpySessionHost, and D3D11VideoPipeline"
```

---

### Task 6: Thin WPF Shell (`VideoHwndHost`, `MainWindow`, `MainViewModel`), Live Wiring, CI & Open-Source Docs

**Files:**
- Create: `src/DroidCast.App/App.xaml`
- Create: `src/DroidCast.App/App.xaml.cs`
- Create: `src/DroidCast.App/Video/VideoHwndHost.cs`
- Create: `src/DroidCast.App/MainViewModel.cs`
- Create: `src/DroidCast.App/MainWindow.xaml`
- Create: `src/DroidCast.App/MainWindow.xaml.cs`
- Create: `.github/workflows/ci.yml`
- Create: `LICENSE`
- Create: `README.md`
- Test: `tests/DroidCast.Tests/App/MainViewModelTests.cs`

**Interfaces:**
- Consumes: `DeviceLifecycleStateMachine`, `LatencyBudgetAnalyzer`, `IAdbClient`, `DebloatService`, `DeviceStore`, `LatestFrameMailbox`, `ScrcpySessionHost`, `D3D11VideoPipeline`
- Produces: `DroidCast.App.exe` + `MainViewModel` (`ToggleDrawer`, `ToggleMicroBar`, `ToggleFullscreen`, `TogglePhoneScreenOff`, `ToggleDiagnosticsHud`) + CI pipeline

- [ ] **Step 1: Write failing test for `MainViewModel`**

Create `tests/DroidCast.Tests/App/MainViewModelTests.cs`:
```csharp
using DroidCast.App;
using Xunit;

namespace DroidCast.Tests.App;

public sealed class MainViewModelTests
{
    [Fact]
    public void ShortcutToggles_FlipExpectedVisibilityAndPowerStates()
    {
        var vm = new MainViewModel();

        Assert.False(vm.IsDrawerOpen);
        vm.ToggleDrawer();
        Assert.True(vm.IsDrawerOpen);

        Assert.True(vm.IsMicroBarVisible);
        vm.ToggleMicroBar();
        Assert.False(vm.IsMicroBarVisible);

        Assert.False(vm.IsFullscreen);
        vm.ToggleFullscreen();
        Assert.True(vm.IsFullscreen);

        Assert.False(vm.IsPhoneScreenOff);
        vm.TogglePhoneScreenOff();
        Assert.True(vm.IsPhoneScreenOff);

        Assert.False(vm.IsDiagnosticsVisible);
        vm.ToggleDiagnosticsHud();
        Assert.True(vm.IsDiagnosticsVisible);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/DroidCast.Tests/DroidCast.Tests.csproj --filter MainViewModelTests`
Expected: FAIL with compile error.

- [ ] **Step 3: Implement `VideoHwndHost`, `MainViewModel`, `MainWindow`, `App`, CI, `LICENSE`, and `README.md`**

Create `src/DroidCast.App/Video/VideoHwndHost.cs`:
```csharp
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DroidCast.App.Video;

public sealed class VideoHwndHost : HwndHost
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WmSize = 0x0005;
    private nint _hwnd;

    public nint VideoHandle => _hwnd;
    public event Action<int, int>? Resized;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _hwnd = CreateWindowExW(
            0, "static", string.Empty, WsChild | WsVisible,
            0, 0, Math.Max(1, (int)ActualWidth), Math.Max(1, (int)ActualHeight),
            hwndParent.Handle, 0, 0, 0);
        return new HandleRef(this, _hwnd);
    }

    protected override nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmSize)
        {
            int w = (int)((long)lParam & 0xFFFF);
            int h = (int)(((long)lParam >> 16) & 0xFFFF);
            if (w > 0 && h > 0) Resized?.Invoke(w, h);
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (hwnd.Handle != 0) DestroyWindow(hwnd.Handle);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, nint hwndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(nint hwnd);
}
```

Create `src/DroidCast.App/MainViewModel.cs`:
```csharp
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DroidCast.App;

public sealed class MainViewModel : INotifyPropertyChanged
{
    private bool _isDrawerOpen;
    private bool _isMicroBarVisible = true;
    private bool _isFullscreen;
    private bool _isPhoneScreenOff;
    private bool _isDiagnosticsVisible;
    private string _statusText = "Waiting for USB or Wi-Fi ADB device...";
    private string _diagnosticsText = "FPS: -- | Host: -- ms | Bottleneck: None";
    private string _activeSerial = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsDrawerOpen { get => _isDrawerOpen; private set => SetField(ref _isDrawerOpen, value); }
    public bool IsMicroBarVisible { get => _isMicroBarVisible; private set => SetField(ref _isMicroBarVisible, value); }
    public bool IsFullscreen { get => _isFullscreen; private set => SetField(ref _isFullscreen, value); }
    public bool IsPhoneScreenOff { get => _isPhoneScreenOff; private set => SetField(ref _isPhoneScreenOff, value); }
    public bool IsDiagnosticsVisible { get => _isDiagnosticsVisible; private set => SetField(ref _isDiagnosticsVisible, value); }
    public string StatusText { get => _statusText; set => SetField(ref _statusText, value); }
    public string DiagnosticsText { get => _diagnosticsText; set => SetField(ref _diagnosticsText, value); }
    public string ActiveSerial { get => _activeSerial; set => SetField(ref _activeSerial, value); }
    public ObservableCollection<string> Packages { get; } = new();

    public void ToggleDrawer() => IsDrawerOpen = !IsDrawerOpen;
    public void ToggleMicroBar() => IsMicroBarVisible = !IsMicroBarVisible;
    public void ToggleFullscreen() => IsFullscreen = !IsFullscreen;
    public void TogglePhoneScreenOff() => IsPhoneScreenOff = !IsPhoneScreenOff;
    public void ToggleDiagnosticsHud() => IsDiagnosticsVisible = !IsDiagnosticsVisible;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
```

Create `src/DroidCast.App/App.xaml` and `src/DroidCast.App/App.xaml.cs`:
```xml
<Application x:Class="DroidCast.App.App"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             StartupUri="MainWindow.xaml">
</Application>
```
```csharp
using System.Windows;

namespace DroidCast.App;

public partial class App : Application { }
```

Create `src/DroidCast.App/MainWindow.xaml`:
```xml
<Window x:Class="DroidCast.App.MainWindow"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:video="clr-namespace:DroidCast.App.Video"
        Title="DroidCast" Height="760" Width="1180" Background="#0F1115"
        KeyDown="Window_KeyDown" Closed="Window_Closed">
    <Window.Resources>
        <BooleanToVisibilityConverter x:Key="BoolToVis" />
    </Window.Resources>
    <DockPanel>
        <Border DockPanel.Dock="Top" Background="#171A21" Padding="10,6"
                Visibility="{Binding IsMicroBarVisible, Converter={StaticResource BoolToVis}}">
            <DockPanel>
                <TextBlock Text="{Binding StatusText}" Foreground="#E2E8F0" VerticalAlignment="Center" />
                <StackPanel Orientation="Horizontal" DockPanel.Dock="Right" HorizontalAlignment="Right">
                    <Button Content="Go Wireless" Click="GoWireless_Click" Margin="0,0,8,0" Padding="10,4" />
                    <Button Content="Screen Off (Ctrl+O)" Click="ScreenOff_Click" Margin="0,0,8,0" Padding="10,4" />
                    <Button Content="ADB Drawer (Ctrl+D)" Click="Drawer_Click" Padding="10,4" />
                </StackPanel>
            </DockPanel>
        </Border>

        <Grid>
            <Grid.ColumnDefinitions>
                <ColumnDefinition Width="*" />
                <ColumnDefinition Width="Auto" />
            </Grid.ColumnDefinitions>

            <video:VideoHwndHost x:Name="VideoHost" Grid.Column="0" />

            <Border Grid.Column="0" HorizontalAlignment="Left" VerticalAlignment="Top" Margin="12"
                    Background="#CC0F1115" CornerRadius="6" Padding="10,6"
                    Visibility="{Binding IsDiagnosticsVisible, Converter={StaticResource BoolToVis}}">
                <TextBlock Text="{Binding DiagnosticsText}" Foreground="#38BDF8" FontFamily="Consolas" FontSize="12" />
            </Border>

            <Border Grid.Column="1" Width="360" Background="#171A21" Padding="12"
                    Visibility="{Binding IsDrawerOpen, Converter={StaticResource BoolToVis}}">
                <StackPanel>
                    <TextBlock Text="ADB &amp; Safe Debloat" Foreground="#F8FAFC" FontWeight="SemiBold" FontSize="14" Margin="0,0,0,10" />
                    <TextBox x:Name="AdbCommandBox" Margin="0,0,0,8" />
                    <Button Content="Run ADB Command" Click="RunAdb_Click" Margin="0,0,0,8" Padding="8,4" />
                    <TextBox x:Name="AdbOutputBox" Height="160" IsReadOnly="True" TextWrapping="Wrap"
                             VerticalScrollBarVisibility="Auto" Background="#0F1115" Foreground="#CBD5E1" FontFamily="Consolas" Margin="0,0,0,10" />
                    <StackPanel Orientation="Horizontal" Margin="0,0,0,8">
                        <Button Content="Load Packages" Click="LoadPackages_Click" Margin="0,0,8,0" Padding="8,4" />
                        <Button Content="Safe Uninstall" Click="UninstallSelected_Click" Margin="0,0,8,0" Padding="8,4" />
                        <Button Content="Restore" Click="RestoreSelected_Click" Padding="8,4" />
                    </StackPanel>
                    <ListBox x:Name="PackageListBox" ItemsSource="{Binding Packages}" Height="240"
                             Background="#0F1115" Foreground="#CBD5E1" FontFamily="Consolas" />
                </StackPanel>
            </Border>
        </Grid>
    </DockPanel>
</Window>
```

Create `src/DroidCast.App/MainWindow.xaml.cs`:
```csharp
using System.Windows;
using System.Windows.Input;
using DroidCast.Core.Devices;
using DroidCast.Core.Diagnostics;
using DroidCast.Core.Protocol;
using DroidCast.Engine.Adb;
using DroidCast.Engine.Debloat;
using DroidCast.Engine.Storage;
using DroidCast.Engine.Streaming;
using DroidCast.Engine.Video;

namespace DroidCast.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly AdbClient _adb = new();
    private readonly DeviceStore _deviceStore = new();
    private readonly DebloatService _debloat;
    private readonly DeviceLifecycleStateMachine _lifecycle = new();
    private readonly LatestFrameMailbox _mailbox = new();
    private readonly D3D11VideoPipeline _pipeline = new();
    private readonly CancellationTokenSource _appCts = new();
    private ScrcpySessionHost? _session;
    private Task? _renderTask;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        _debloat = new DebloatService(_adb, new DebloatHistoryStore());
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        VideoHost.Resized += (w, h) => _pipeline.Resize(w, h);
        _pipeline.Initialize(VideoHost.VideoHandle, Math.Max(1, (int)VideoHost.ActualWidth), Math.Max(1, (int)VideoHost.ActualHeight));
        _renderTask = Task.Factory.StartNew(RenderLoop, _appCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await foreach (var devices in _adb.TrackDevicesAsync(_appCts.Token))
            {
                await HandleDeviceListAsync(devices);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _vm.StatusText = $"ADB watcher error: {ex.Message}";
        }
    }

    private async Task HandleDeviceListAsync(IReadOnlyList<AdbDeviceRecord> devices)
    {
        var first = devices.FirstOrDefault();
        if (first == default)
        {
            var res = _lifecycle.Apply(new DeviceEvent.UsbDetached(_vm.ActiveSerial));
            _vm.StatusText = res.StatusMessage;
            _vm.ActiveSerial = string.Empty;
            if (_session is not null) { await _session.DisposeAsync(); _session = null; }
            return;
        }

        bool authorized = string.Equals(first.State, "device", StringComparison.OrdinalIgnoreCase);
        var transition = _lifecycle.Apply(new DeviceEvent.UsbAttached(first.Serial, authorized));
        _vm.StatusText = transition.StatusMessage;
        _vm.ActiveSerial = first.Serial;

        if (transition.Action == DeviceAction.StartMirroring && _session is null)
        {
            string jar = Path.Combine(AppContext.BaseDirectory, "scrcpy-server");
            if (File.Exists(jar))
            {
                _session = new ScrcpySessionHost(_adb, _mailbox);
                await _session.StartAsync(first.Serial, jar, ct: _appCts.Token);
            }
        }
    }

    private void RenderLoop()
    {
        byte[] frameBuf = new byte[ScrcpyFrameParser.MaxFrameBytes];
        while (!_appCts.IsCancellationRequested)
        {
            if (_mailbox.TryTakeLatest(frameBuf, out var meta, out int len, out double readMs))
            {
                _pipeline.DecodeAndPresent(frameBuf.AsSpan(0, len), meta, readMs, _mailbox.DroppedOverwriteCount);
                var snap = _pipeline.LastSnapshot;
                var stage = LatencyBudgetAnalyzer.ClassifyBottleneck(in snap);
                Dispatcher.BeginInvoke(() =>
                    _vm.DiagnosticsText = $"FPS: {snap.RenderFps:F0} | Read: {snap.SocketReadMs:F1}ms | Dec: {snap.DecodeMs:F1}ms | Drops: {snap.MailboxDrops} | Bottleneck: {stage}");
            }
            else
            {
                Thread.Sleep(1);
            }
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.D && Keyboard.Modifiers == ModifierKeys.Control) _vm.ToggleDrawer();
        else if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control) ScreenOff_Click(sender, e);
        else if (e.Key == Key.H && Keyboard.Modifiers == ModifierKeys.Alt) _vm.ToggleMicroBar();
        else if (e.Key == Key.F11)
        {
            _vm.ToggleFullscreen();
            WindowStyle = _vm.IsFullscreen ? WindowStyle.None : WindowStyle.SingleBorderWindow;
            WindowState = _vm.IsFullscreen ? WindowState.Maximized : WindowState.Normal;
        }
        else if (e.Key == Key.F12) _vm.ToggleDiagnosticsHud();
    }

    private void Drawer_Click(object sender, RoutedEventArgs e) => _vm.ToggleDrawer();

    private async void ScreenOff_Click(object sender, RoutedEventArgs e)
    {
        _vm.TogglePhoneScreenOff();
        if (_session is not null) await _session.SetDisplayPowerAsync(!_vm.IsPhoneScreenOff, _appCts.Token);
    }

    private async void GoWireless_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_vm.ActiveSerial)) return;
        string? ip = await _adb.GetWlanIpAsync(_vm.ActiveSerial, _appCts.Token);
        if (ip is null) { _vm.StatusText = "No Wi-Fi IP found on phone."; return; }
        await _adb.EnableTcpIpAsync(_vm.ActiveSerial, 5555, _appCts.Token);
        bool ok = await _adb.ConnectAsync($"{ip}:5555", TimeSpan.FromSeconds(3), _appCts.Token);
        if (ok) await _deviceStore.UpsertAsync(new SavedDeviceRecord(_vm.ActiveSerial, "Android", ip, 5555), _appCts.Token);
        _vm.StatusText = ok ? $"Wireless ready: {ip}:5555" : $"Failed to connect {ip}:5555";
    }

    private async void RunAdb_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(AdbCommandBox.Text) || string.IsNullOrEmpty(_vm.ActiveSerial)) return;
        AdbOutputBox.Text = await _adb.ShellAsync(_vm.ActiveSerial, AdbCommandBox.Text, _appCts.Token);
    }

    private async void LoadPackages_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_vm.ActiveSerial)) return;
        var pkgs = await _debloat.ListUserZeroPackagesAsync(_vm.ActiveSerial, _appCts.Token);
        _vm.Packages.Clear();
        foreach (string p in pkgs) _vm.Packages.Add(p);
    }

    private async void UninstallSelected_Click(object sender, RoutedEventArgs e)
    {
        if (PackageListBox.SelectedItem is not string pkg || string.IsNullOrEmpty(_vm.ActiveSerial)) return;
        var decision = await _debloat.SafeUninstallAsync(_vm.ActiveSerial, pkg, _appCts.Token);
        AdbOutputBox.Text = decision.Allowed ? $"Uninstalled {pkg} (backup saved)" : decision.Reason;
    }

    private async void RestoreSelected_Click(object sender, RoutedEventArgs e)
    {
        if (PackageListBox.SelectedItem is not string pkg || string.IsNullOrEmpty(_vm.ActiveSerial)) return;
        await _debloat.RestoreAsync(_vm.ActiveSerial, pkg, _appCts.Token);
        AdbOutputBox.Text = $"Restored {pkg}";
    }

    private async void Window_Closed(object? sender, EventArgs e)
    {
        _appCts.Cancel();
        if (_session is not null) await _session.DisposeAsync();
        if (_renderTask is not null) { try { await _renderTask; } catch { } }
        _pipeline.Dispose();
    }
}
```

Create `.github/workflows/ci.yml`:
```yaml
name: DroidCast CI
on:
  push:
    branches: [ main ]
  pull_request:
    branches: [ main ]

jobs:
  build-and-test:
    runs-on: windows-latest
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '10.0.x'
      - run: dotnet restore DroidCast.sln
      - run: dotnet build DroidCast.sln -c Release --no-restore
      - run: dotnet test tests/DroidCast.Tests/DroidCast.Tests.csproj -c Release --no-build --verbosity normal
```

Create `LICENSE` (MIT License) and `README.md` documenting plug-and-play USB/Wi-Fi mirroring, `scripts/fetch-native-deps.ps1`, shortcuts (`Ctrl+D`, `Ctrl+O`, `F11`, `Alt+H`, `F12`), and the contract-verified architecture.

- [ ] **Step 4: Run full test suite & Release build, then commit**

Run:
```powershell
dotnet test tests/DroidCast.Tests/DroidCast.Tests.csproj -c Release
dotnet build DroidCast.sln -c Release
```
Expected: PASS (0 warnings, 0 errors, all unit & FsCheck tests green).

```bash
git add src/DroidCast.App/ tests/DroidCast.Tests/App/ .github/workflows/ci.yml LICENSE README.md
git commit -m "feat(app): add WPF shell, VideoHwndHost, live pipeline wiring, docs, and CI"
```
