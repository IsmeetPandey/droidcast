# DroidCast

Low-latency Windows 11 Android screen mirroring and safe ADB management shell built with .NET 10, WPF, FFmpeg D3D11VA hardware decoding, and DXGI `FlipDiscard` presentation.

## Setup

### Prerequisites
- Windows 10/11 (x64) with a Direct3D 11.1+ GPU
- [.NET 10 SDK](https://dotnet.microsoft.com/)
- Android Debug Bridge (`adb.exe`) on `PATH`, in `%ANDROID_HOME%\platform-tools`, or alongside `DroidCast.App.exe`

### Fetch Native Dependencies
Run the staging script to download `scrcpy-server` v2.7 and prepare the FFmpeg 7.x DLL folder:

```powershell
.\scripts\fetch-native-deps.ps1
```

Then place FFmpeg 7.x shared x64 DLLs (`avcodec-61.dll`, `avutil-59.dll`, `swscale-8.dll`, etc., e.g. from `BtbN/FFmpeg-Builds` `win64-gpl-shared-7.x`) into `native-deps\ffmpeg\` or alongside `DroidCast.App.exe`.

### Build & Run
```powershell
dotnet build DroidCast.sln -c Release
dotnet run --project src/DroidCast.App/DroidCast.App.csproj -c Release
```

Pass `--diag` to open the live latency diagnostics HUD on startup:

```powershell
dotnet run --project src/DroidCast.App/DroidCast.App.csproj -c Release -- --diag
```

## Keyboard Shortcuts
- `Alt+H` — Toggle top Micro-Bar visibility
- `F11` — Toggle borderless fullscreen (auto-hides Micro-Bar)
- `F12` — Toggle Diagnostics HUD overlay (`FPS`, `Read ms`, `Dec ms`, `Pres ms`, `Drops`, `Bottleneck`)
- `Ctrl+D` — Toggle collapsible ADB & Safe Debloat Drawer
- `Ctrl+O` — Toggle phone display power (`SET_DISPLAY_POWER` screen off while mirroring)

## Architecture
- `src/DroidCast.Core` — Pure contracts, binary `scrcpy` & `adb` protocol parsers, `DeviceLifecycleStateMachine`, `StreamSessionStateMachine`, `DebloatSafetyGuard`, and `LatencyBudgetAnalyzer`.
- `src/DroidCast.Engine` — `AdbClient` (`host:track-devices`, wireless pair/connect, SHA-256 `PushIfChangedAsync`), `LatestFrameMailbox` (zero-allocation double buffer + config slot), `ScrcpySessionHost`, `D3D11VideoPipeline` (FFmpeg D3D11VA + DXGI `FlipDiscard` swapchain), `DebloatService`, `DeviceStore`, and `DebloatHistoryStore`.
- `src/DroidCast.App` — Thin WPF shell (`MainWindow`, `MainViewModel`, `VideoHwndHost`) wiring device tracking, wireless pairing/handoff, quick ADB shell, and safety-guarded debloat/restore.
- `tests/DroidCast.Tests` — Unit, state-machine property (`FsCheck`), loopback protocol, and view-model tests.
