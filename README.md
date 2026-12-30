# movie-editor

A lightweight, classic **Windows Movie Maker**–style desktop video editor for Windows built with .NET 10, WPF, FFmpeg, and NAudio — with backward compatibility for legacy Windows Movie Maker project files.

## What It Is

- **Classic Movie Maker workflow**: Calm, focused interface with a media collection, live preview, and a familiar timeline (`Video`, `Transition`, `Effects`, `Audio`, `Audio/Music`, and `Title Overlay` tracks) — no accounts, cloud lock-in, templates, or bloat.
- **Backward compatibility with Windows Movie Maker**: Opens both **Windows Live Movie Maker (`.wlmp`)** and **classic Windows Movie Maker 2.x/6.0 (`.mswmm`)** project files via **File → Open Project…**, **File → Import Windows Movie Maker Project…**, or drag-and-drop. Automatically locates moved media files in the project's folder and preserves trims, titles, solid color cards, audio tracks, transitions, and mapped effects without modifying the original project file.
- **Modern format support**: Plays and edits H.264, HEVC, AV1, VP9, WMV, AVI (including legacy ADPCM/XVID), VFR, HDR10, rotated phone videos, still images, and standalone audio.
- **Editing & finishing**: Trim, ripple trim, slip with live in/out preview, split, snap, reorder, gap closing, multi-track audio mixing, titles, **65 data-driven transitions** (all 63 classic Windows Movie Maker 6.0 transitions + extras), **51 data-driven effects** (all 47 classic Windows Movie Maker 6.0 visual effects + extras) on a stacked Effects track, undo/redo, autosave recovery, and one-click MP4 export (H.264/HEVC with automatic NVENC-to-software fallback).

## Build Instructions

### Prerequisites (Windows)

1. **.NET 10 SDK** (`net10.0-windows`):
   - Install from [dotnet.microsoft.com](https://dotnet.microsoft.com/download/dotnet/10.0) or via WinGet (`winget install Microsoft.DotNet.SDK.10`).
   - If installed per-user without admin rights (e.g. `%LOCALAPPDATA%\Microsoft\dotnet`), set `DOTNET_ROOT` in your shell before running `dotnet`:
     ```powershell
     $env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"
     $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
     ```
2. **FFmpeg 9.x Shared Libraries** (`avcodec`, `avformat`, `avutil`, `swscale`, `swresample`):
   - Download a **shared** build (e.g. `Gyan.FFmpeg.Shared`).
   - Place the `bin/` folder (containing the `.dll` files) in any location auto-discovered by `FFmpegLoader`:
     - `FFMPEG_ROOT` environment variable
     - `%LOCALAPPDATA%\Programs\ffmpeg-shared\...\bin`
     - Next to `movie-editor.exe`
     - Anywhere on `PATH`
   - For running the full test suite (which generates synthetic clips and verifies exports), `ffmpeg.exe` and `ffprobe.exe` should also be on `PATH`.

### Build & Run

From the repository root:

```powershell
# 1. Restore and build the full solution (Release)
dotnet build MovieEditor.sln -c Release

# 2. Publish a clean executable to .\bin\movie-editor.exe
dotnet publish src/MovieEditor.App/MovieEditor.App.csproj -c Release --no-self-contained -o bin /p:DebugType=None /p:DebugSymbols=false

# 3. Launch the app
.\bin\movie-editor.exe

# Optional: open a project or legacy Movie Maker file directly
.\bin\movie-editor.exe "path\to\project.meproj"
.\bin\movie-editor.exe "path\to\My Movie.wlmp"
```

### Run Tests

```powershell
# Run all unit, media, rendering, export, and Movie Maker import tests
dotnet test tests/MovieEditor.Tests/MovieEditor.Tests.csproj -c Release

# Run the built-in WPF smoke test
.\bin\movie-editor.exe --smoke-test
```

## Documentation

- [Architecture](docs/ARCHITECTURE.md)
- [Changelog](docs/CHANGELOG.md)
- [Technical Debt](docs/TECH_DEBT.md)
