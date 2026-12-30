# Changelog

## 0.1.0 — Milestones 1–4 Complete

### Milestone 1: Preview Engine
- Set up four-layer .NET 10 solution (`Core`, `Media`, `Rendering`, `App`) plus `Tests`.
- Implemented exact integer `Flicks` timebase (`1 / 705,600,000` s) and rational `FrameRate`.
- Implemented FFmpeg 9.1 shared library loader, `MediaProber`, and multithreaded `ClipDecoder` with independent video/audio queues, BGRA32 letterbox scaling, and 48 kHz stereo float resampling.
- Implemented `TimelineRenderer` with next-clip pre-rolling and `PlaybackEngine` driven by an MTA-hosted `WaveOutEvent` audio master clock (fixing NAudio's `WaveBuffer` `ArrayTypeMismatchException` and STA/WASAPI stalls).
- Implemented cancellable two-stage scrubbing (`FastPreview` while dragging → `Exact` on settle), `AVDISCARD_NONREF` fast-skipping, 720p preview canvas scaling, and an exact-frame LRU cache.

### Milestone 2: Editing, Timeline & Projects
- Implemented all core editing rules as atomic, undoable commands on `UndoStack`: Trim Start/End, Shift+Drag Ripple Trim, Slip (changing only `sourceStart` with footage limits), Split (including 29.97 fps & first/last-frame guards), Delete, Shift+Delete Close Up, Clickable Gap Close, Close All Gaps (1 undo step), Move with Snapping (`Ctrl` disables), Reorder on clip join (both forward and backward), Set Exact Length, Linked Audio & Unlink Audio, and Escape-to-cancel drags.
- Built single-control custom WPF `TimelineControl` with Movie Maker 6's 5-track layout (expandable Video, Transition, Audio, Audio/Music, Title Overlay), sliding filmstrip thumbnails & audio waveforms during Slip, snap guides, reorder indicator, zoom in/out/fit, and right-click context menus.
- Implemented live side-by-side Slip preview showing new first and last frames with source timecodes.
- Implemented versioned JSON project save/open (`ProjectSerializer`) with `v0 → v1` migration, relative + absolute media paths, and atomic temp-file writes.
- Implemented Explorer drag-and-drop into the media grid or directly onto timeline tracks, remappable keyboard shortcuts (`ShortcutsDialog`), and Project Settings (`ProjectSettingsDialog`).

### Milestone 3: MP4 Export
- Implemented `VideoExporter` sharing `TimelineRenderer` and `FrameCompositor` with preview.
- Added `ExportDialog` ("Save Movie") with one-click H.264/AAC MP4 default and collapsible "More options" (HEVC, resolution, quality, NVENC hardware encoding with automatic software fallback).
- Added progress, ETA, Cancel (cleaning up temp files), atomic temp-file rename, and source-file overwrite protection.

### Milestone 4: Crossfades, Music, Titles, Pictures, Autosave & Missing Media
- Implemented Movie Maker-style overlap Crossfades on Video + Transition track with blended video and ramped audio in both preview and export.
- Implemented multi-track audio mixing (Video Audio + Audio/Music) with per-clip Volume, Mute, Fade In, and Fade Out.
- Implemented TrueType Title Overlays (`TitleEditorDialog` + `FrameCompositor.DrawTitleOverlay`) with text, font, size, color, position, bold, backdrop, and fades; titles shift automatically on ripple/close-up while Music stays put.
- Added still picture clips (5-second default, unlimited trim), Fill & Crop mode, perceptual HDR-to-SDR tone mapping (PQ/HLG), disk-cached thumbnails & waveforms (`MediaAssetCache`), periodic autosave & crash recovery (`AutosaveManager`), and missing-media placeholders + relinking without dropping clips.

## 0.2.0 — Transitions, Data-Driven Effects & Legacy Movie Maker Import

### Milestone 5: Transitions & Effects
- Added 4 new transitions alongside Crossfade (**Fade Through Black**, **Wipe Left**, **Wipe Down**, **Slide Left**), selectable via drag-and-drop or double-click from the **Transitions** gallery (with live preview thumbnails) or by right-clicking any transition bar on the Transition track.
- Unhid the **Effects** collection and added 10 stackable real-time video effects (**Black and White**, **Sepia**, **Brightness Increase/Decrease**, **Contrast Increase**, **Saturation Increase**, **Blur**, **Film Grain**, **Vignette**, **Mirror Horizontal**) rendered identically in both live preview and MP4 export, with live preview tiles, drag-and-drop/double-click application, timeline `★` badges, right-click toggling, and full undo/redo & JSON persistence.
- Added a dedicated **Effects** track (`TrackKind.Effect`) inside the expandable Video section (`Video` → `Transition` → `Effects` → `Audio`) so effects can be independently positioned, trimmed, split, faded in/out, bypassed, and moved on the timeline.
- Made all 10 effects data-driven (`EffectCatalog` + `EffectConfig` parameter schemas) with adjustable variables (e.g. Film Grain Intensity, Grain Size & Monochrome; Blur Radius; Vignette Darkness & Radius; Grayscale/Sepia Strength; Brightness/Contrast/Saturation Amount; Mirror Horizontal/Vertical), live inline parameter slider in the clip inspector, and `EffectEditorDialog` with real-time preview.
- Made all 5 transitions data-driven (`TransitionCatalog` + `TransitionConfig` parameter schemas) with selectable transition bars on the Transition track, live inline Transition inspector (Type, Length, primary parameter slider, Remove), and `TransitionEditorDialog` (`Smooth Easing`, `Black Hold`, `Edge Softness`, `Push Outgoing Clip`, `Reverse` direction).
- Fixed transitions with per-clip effects: Effects-track clips belonging to the outgoing or incoming video clip are now applied to each clip's frame **before** blending the transition (while global spanning effects apply after), and moving a video clip to overlap its neighbor moves its aligned effect clips with it — so e.g. Sepia smoothly crossfades/wipes/slides into Film Grain without popping.

### Legacy Windows Movie Maker Compatibility & UI Polish
- Renamed the top toolbar **Save Movie** button to **Export** (`File → Export (MP4)...`).
- Added `MovieMakerImporter` supporting both **Windows Live Movie Maker (`.wlmp`)** and **classic Windows Movie Maker 2.x/6.0 (`.mswmm`)** via a built-in managed OLE2 Compound Binary File reader (`Producer.Dat` stream extraction).
- Supported opening `.wlmp` and `.mswmm` files from `File → Open Project...`, `File → Import Windows Movie Maker Project...`, drag-and-drop onto the window, or command-line argument — automatically locating moved media files next to the project file, refining stream metadata via FFmpeg, and supporting solid-color Movie Maker title cards (`TitleStyle.BackgroundColorHex`).
- Fixed clicking/garbled audio on mono AVI / ADPCM streams with unspecified channel layouts (`ClipDecoder.InitResampler` now preserves `nb_channels = 1` instead of forcing stereo `2`).

## 0.3.0 — Full Classic Windows Movie Maker 6.0 Transitions & Effects Catalog
- Ported all **63 classic Windows Movie Maker 6.0 transitions** (65 total presets across 35 data-driven engines in `ClassicTransitionKernels.cs`): Dissolve (Standard/Rough/Vertical), Pixelate Transition, Bars, Checkerboard Across, Narrow/Normal/Wide Wipes, Reveals, Splits, Diagonals (Down Right / Box Out / Cross Out), Bow Ties, Filled Vs, Zig Zags, 4-Corner Insets, Rectangle, Diamond, Circle/Circles/Iris, Eye, Star/Stars, Heart, Keyhole, Wheel (4 Spokes), Sweeps, Fans & Swinging Door, Slide / Slide Up Center, Shrink In, Spin, 3D Flip, Roll, Page Curl (Up Right / Up Left), Shatter (In / Right / Up Left / Up Right), and Whirlwind / Whirlwind from top.
- Ported all **47 classic Windows Movie Maker 6.0 visual effects** (51 total presets across 24 data-driven engines in `ClassicEffectKernels.cs`): Film Age (Old / Older / Oldest), Pixelate, Posterize, Threshold, Edge Detection, Watercolor (O(1) integral-image Kuwahara), Sharpen, Hue Cycle, 3D Ripple, Dream, Pop Art, Fade In/Out (Black/White), Mirror Horizontal/Vertical, Rotate 90/180/270, Spin 360, Ease In/Out, and all 19 Pan & Zoom / Ken Burns presets — every single one data-driven with adjustable sliders and live preview.
- Added instant search/filter boxes and async thumbnail rendering to the **Transitions (65)** and **Effects (51)** galleries, categorized right-click menus, and classic WMM 6.0 GUID/template mapping in `MovieMakerImporter`.
- Added automatic stacked vertical sub-lanes on the **Effects** track so overlapping/multiple effects on the same clip are each individually visible, clickable, draggable, and trimmable, plus an **Applied FX** chips bar in the clip inspector (click to select/tweak, double-click to edit, `×` to remove, or `Clear FX`) and a video-clip `★ N fx` badge.
- Added undoable removal of imported media from the project (`Remove` button, right-click → `Remove from Project`, or `Delete` key while the Imported Media bin is focused), with confirmation if clips on the timeline reference it.
