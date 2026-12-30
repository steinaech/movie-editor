# Architecture

`movie-editor` is a Windows desktop video editor modeled on the layout and calm of Windows Movie Maker 6, built on **.NET 10 + WPF**, **FFmpeg 9.1 shared libraries** (`FFmpeg.AutoGen`), and **NAudio**.

## Four-Layer Architecture

1. **`src/MovieEditor.Core`** (`net10.0`, zero WPF, zero FFmpeg)
   - `Flicks` (`1 / 705,600,000` s integer timebase) and rational `FrameRate` (`23.976`, `24`, `25`, `29.97`, `30`, `50`, `59.94`, `60`).
   - `Project`, `MediaItem`, `Clip`, `TitleStyle`, `EffectModel` (`EffectCatalog`, `EffectConfig`), `TransitionModel` (`TransitionCatalog`, `TransitionConfig`), `CrossfadeRegion`, `TimelineGap`.
   - `TimelineEditRules` & `EditCommands` (`SnapshotEditCommand` + `UndoStack`): Trim Start/End, Ripple Trim, Slip (changing only `sourceStart`), Split, Delete, Delete & Close Up, Close Gap, Close All Gaps (1 undo step), Move + Snap, Reorder, Crossfade overlap clamping, Unlink Audio, and Property edits.
   - `ProjectSerializer`: versioned JSON (`version: 1`) with `MigrateToLatest` schema migrations, relative + absolute media path resolution, missing-file preservation, and atomic temp-file writes.
   - `MovieMakerImporter`: imports legacy Windows Live Movie Maker (`.wlmp` XML) and classic Windows Movie Maker 2.x/6.0 (`.mswmm` OLE2 Compound Binary File containing `Producer.Dat` UTF-16LE XML), automatically resolving moved media files located next to the project file and mapping clips, trims, audio/music, solid title cards, text overlays, transitions, and effects.
   - `AutosaveManager` (periodic recovery file & unclean-exit restoration) and `ShortcutConfig` (remappable keyboard shortcuts).

2. **`src/MovieEditor.Media`** (`net10.0`, `FFmpeg.AutoGen`)
   - `FFmpegLoader`: discovers FFmpeg shared DLLs (`FFMPEG_ROOT`, app directory, `%LOCALAPPDATA%\Programs\ffmpeg-shared`, WinGet packages, or `PATH`).
   - `MediaProber`: probes video, audio, and still images (`.png`/`.jpg`/`.bmp`/`.webp`, 5s default), extracting exact duration in flicks, rational frame rate, display rotation (`AV_PKT_DATA_DISPLAYMATRIX`), and HDR transfer characteristics (`SMPTE2084` / `ARIB_STD_B67`).
   - `ClipDecoder`: isolated per-clip FFmpeg demuxer + video/audio decoder with separate packet queues, multithreaded decode, `SwsContext` BGRA32 scaling (aspect-fit letterboxing or center `FillAndCrop`), 90/180/270° rotation, perceptual HDR-to-SDR tone mapping, cached still-image frame serving, `SwrContext` 48 kHz float audio resampling, mid-decode seek cancellation, `AVDISCARD_NONREF` fast-skipping, and `FastPreview` scrub mode.
   - `MediaAssetCache`: off-UI-thread, disk-cached (`%LOCALAPPDATA%\movie-editor\cache`) media thumbnails, timeline filmstrips, and 50 Hz audio peak waveforms.

3. **`src/MovieEditor.Rendering`** (`net10.0`, `NAudio`, `System.Drawing.Common`)
   - `FrameCompositor`, `ClassicEffectKernels`, `ClassicTransitionKernels`: pixel-identical BGRA32 operations shared by preview and export — 35 data-driven transition engines covering all 63 classic Windows Movie Maker 6.0 transitions (fades, dissolves, pixelate, bars, checkerboard, SMPTE wipes/shapes/radial/fan, slide, shrink, spin, 3D flip, roll, page curl, shatter, whirlwind) and 24 data-driven effect engines covering 51 classic WMM 6.0 presets (color, Film Age Old/Older/Oldest, Pixelate, Posterize, Threshold, Edge Detection, Watercolor, Sharpen, Hue Cycle, 3D Ripple, Dream, Pop Art, Fade Black/White, Mirror, Rotate/Spin 360, and all 19 Pan & Zoom presets), plus fade in/out ramps, TrueType Title Overlays (with optional solid color card backgrounds), missing-media placeholders, and side-by-side Slip In/Out preview frames.
   - `TimelineRenderer`: unified "picture and sound at time T" renderer for both live preview (optional 720p preview cap + 24-frame exact LRU cache + next-clip pre-rolling) and full-resolution export. Multi-track audio mixer mixes Video Audio (including crossfade ramps) and Audio/Music with per-clip volume, mute, and fades.
   - `PlaybackEngine`: audio-clock-driven playback via NAudio `WaveOutEvent` owned exclusively on a dedicated MTA thread (routing through the Windows WASAPI audio engine with zero COM STA apartment contention and element-indexed `WaveBuffer` reading). Video tracks the hardware audio clock and drops late frames rather than stalling sound. Paused scrubbing supports cancellable two-stage `FastPreview → Exact` refinement and live side-by-side Slip previews.
   - `VideoExporter`: MP4 exporter using the exact same `TimelineRenderer` as preview. Tries NVIDIA hardware encoding (`h264_nvenc` / `hevc_nvenc`) first with automatic fallback to `libx264` / `libx265`, AAC 48 kHz stereo audio, `+faststart`, progress/ETA/Cancel, atomic temp-file rename, and source-file overwrite protection.

4. **`src/MovieEditor.App`** (`net10.0-windows`, WPF)
   - `MainWindow`: Movie Maker 6 spatial layout (Menu bar, short Toolbar with `Import Media`, `Undo`, `Redo`, `Export`, Collections list `[Imported media, Transitions, Effects]`, Thumbnail/Gallery grid, Preview + Transport + Split, Clip/Effect/Transition Inspector strip, and Status bar).
   - `TimelineControl`: single custom WPF `FrameworkElement` drawn in one `OnRender(DrawingContext)` pass with 6 tracks (expandable Video containing Transition, Effects, and Audio; plus Audio/Music and Title Overlay), selectable transition bars, sliding filmstrips & waveforms during Slip, clickable gaps, snap guides, reorder insertion indicator, Escape-to-cancel drag, and context menus.
   - Dialogs: `ExportDialog` (Export MP4 + collapsible More options), `TitleEditorDialog`, `EffectEditorDialog` (dynamically built from `EffectCatalog`), `TransitionEditorDialog` (dynamically built from `TransitionCatalog` with live preview), `ProjectSettingsDialog`, `ShortcutsDialog`.

5. **`tests/MovieEditor.Tests`** (`net10.0`, xUnit)
   - Pure-C# unit tests for every editing rule (including 29.97 fps and first/last-frame split guards), JSON round-trip, schema migration, autosave crash recovery, and shortcut remapping.
   - Integration tests with FFmpeg-generated media verifying H.264, HEVC, AV1, VP9, WMV, AVI, VFR, HDR10 PQ, rotated phone video, silent video, still images, Fill & Crop, real hardware-audio playback from an STA thread, 1080p seek/scrub latency, disk-cached thumbs/waveforms, side-by-side Slip preview, and `ffprobe` + pixel-accurate MP4 export verification.
