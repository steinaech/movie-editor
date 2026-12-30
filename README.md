# movie-editor

A lightweight, classic **Windows Movie Maker**–style desktop video editor for Windows built with .NET 10, WPF, FFmpeg, and NAudio — with backward compatibility for legacy Windows Movie Maker project files.

## What It Is

- **Classic Movie Maker workflow**: Calm, focused interface with a media collection, live preview, and a familiar timeline (`Video`, `Transition`, `Effects`, `Audio`, `Audio/Music`, and `Title Overlay` tracks) — no accounts, cloud lock-in, templates, or bloat.
- **Backward compatibility with Windows Movie Maker**: Opens both **Windows Live Movie Maker (`.wlmp`)** and **classic Windows Movie Maker 2.x/6.0 (`.mswmm`)** project files via **File → Open Project…**, **File → Import Windows Movie Maker Project…**, or drag-and-drop. Automatically locates moved media files in the project's folder and preserves trims, titles, solid color cards, audio tracks, transitions, and mapped effects without modifying the original project file.
- **Modern format support**: Plays and edits H.264, HEVC, AV1, VP9, WMV, AVI (including legacy ADPCM/XVID), VFR, HDR10, rotated phone videos, still images, and standalone audio.
- **Editing & finishing**: Trim, ripple trim, slip with live in/out preview, split, snap, reorder, gap closing, multi-track audio mixing, titles, 5 data-driven transitions, 10 data-driven effects on a dedicated Effects track, undo/redo, autosave recovery, and one-click MP4 export (H.264/HEVC with automatic NVENC-to-software fallback).

## Running & Building

Requires the **.NET 10 SDK** (Windows) and **FFmpeg shared DLLs** (`avcodec`, `avformat`, `avutil`, `swscale`, `swresample` in `FFMPEG_ROOT`, `%LOCALAPPDATA%\Programs\ffmpeg-shared`, or `PATH`).

```powershell
# Build & run tests
dotnet test -c Release

# Build release app to ./bin/movie-editor.exe
dotnet publish src/MovieEditor.App/MovieEditor.App.csproj -c Release --no-self-contained -o bin
```

## Documentation

- [Architecture](docs/ARCHITECTURE.md)
- [Changelog](docs/CHANGELOG.md)
- [Technical Debt](docs/TECH_DEBT.md)
