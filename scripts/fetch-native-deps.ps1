param(
    [string]$OutDir = "$PSScriptRoot\..\native-deps"
)

$ErrorActionPreference = "Stop"

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# 1. Stage scrcpy-server v2.7
$scrcpyUrl = "https://github.com/Genymobile/scrcpy/releases/download/v2.7/scrcpy-server-v2.7"
$scrcpyDst = Join-Path $OutDir "scrcpy-server"
if (-not (Test-Path $scrcpyDst)) {
    Write-Host "Downloading scrcpy-server v2.7..."
    Invoke-WebRequest -Uri $scrcpyUrl -OutFile $scrcpyDst
}
Write-Host "Staged scrcpy-server at $scrcpyDst"

# 2. FFmpeg 7.x shared x64 DLL staging directory
$ffmpegDir = Join-Path $OutDir "ffmpeg"
New-Item -ItemType Directory -Force -Path $ffmpegDir | Out-Null

$avcodecDll = Get-ChildItem -Path $ffmpegDir -Filter "avcodec-*.dll" -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $avcodecDll) {
    Write-Warning @"
FFmpeg 7.x shared x64 DLLs (avcodec-61.dll, avutil-59.dll, swscale-8.dll, etc.) are not yet staged in:
  $ffmpegDir
Download FFmpeg 7.x shared x64 release binaries (e.g., BtbN/FFmpeg-Builds win64-gpl-shared-7.x) and extract the bin\*.dll files into '$ffmpegDir' or alongside DroidCast.App.exe.
"@
}
else {
    Write-Host "Detected FFmpeg shared DLLs in $ffmpegDir ($($avcodecDll.Name))"
}
