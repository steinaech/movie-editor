# Handoff: simple movie editor

Written 2026-12-29. **No code exists yet.** This is the plan for whoever builds it.

## Goal

A Windows desktop video editor with the layout and calm of Windows Movie Maker 6, that opens modern video and saves MP4.

The user likes Movie Maker because it is "clean and easy to use", hates Clipchamp, and finds Kdenlive fine but too close
to Premiere. They want "something that just works". When a choice is unclear, pick what Movie Maker 6 did, except where
this document says otherwise.

Never add: accounts, cloud, templates, stickers, stock media, AI features, ads or telemetry.

## What the user asked for

1. A basic timeline layout with audio, like the screenshots.
2. Drag the start and end of a clip to trim it.
3. Easily delete the space between two clips.
4. Split clips.
5. Pan a clip inside its slot (editors call this a *slip edit*). Their example: a clip should be exactly 3 seconds, and
   they want to change which 3 seconds of the footage show, without anything else on the timeline moving.
6. Import and export.
7. "Whatever I'm probably not thinking of." See "Added by us" below.

Everything not in this list is our proposal, and the user can overrule it.

## Layout

Reference: `docs/reference/movie-maker-timeline.png` and `docs/reference/movie-maker-effects.png`.

- **Top:** menu bar, then a short toolbar: Import Media, Undo, Redo, Save Movie.
- **Left:** a narrow list (Imported media, Transitions, Effects) beside a grid of thumbnails.
- **Right:** preview, with a seek bar, time / total time, previous frame, play, next frame, and Split.
- **Bottom:** timeline with a time ruler, playhead, zoom in, zoom out and zoom to fit.
- **Tracks, top to bottom:** Video, Transition, Audio (the video's own sound, with waveform), Audio/Music (with
  waveform), Title Overlay. The Video track expands and collapses to show Transition and Audio.

Match the arrangement, not the 2006 colors and gradients. Hide Effects until it does something (milestone 5).

## How editing behaves

These rules are the product. Get them right before adding features.

| Action | Input | Result |
|---|---|---|
| Trim | Drag a clip's start or end | Only that edge moves. Other clips stay put, so shortening leaves a gap. Lengthening stops at the neighboring clip or the end of the footage. |
| Trim and close up | Shift + drag an edge | Same, but later clips move so that no gap opens. |
| **Slip (pan)** | Alt + drag inside a clip, or the Slip button | The clip's position and length do not change. Only the part of the footage it shows changes. Stops at either end of the footage. |
| Close a gap | Click the gap, press Delete. Also on right-click | Later video clips move left by exactly the gap. |
| Close all gaps | Clip menu | Every gap on the Video track closes. One undo step. |
| Split | S, or the Split button | Cuts the selected clip at the playhead, or the video clip under it if none is selected. |
| Delete | Delete | Removes the clip and leaves a gap. |
| Delete and close up | Shift + Delete | Removes the clip and closes the space. |
| Move | Drag a clip | Snaps to clip edges, the playhead and zero. Hold Ctrl to turn snapping off. |
| Reorder | Drop a clip on the join between two others | Inserts it there and moves later clips right. |
| Crossfade | Drag a clip so that it overlaps its neighbor | The overlap becomes the crossfade, as in Movie Maker. Its length shows on the Transition track. |
| Set exact length | Type a number, such as `3`, in the clip's length box | Moves the end edge, with the same limits as a trim. |

Details that matter:

- **Slip feedback:** while slipping, the preview shows the clip's new first and last frames side by side, with their
  times in the source. The clip's thumbnails and waveform slide inside the fixed clip. Without this, slipping is guesswork.
- **Footage limits:** slipping needs unused footage. If the clip already uses all of it, say so in the status bar
  instead of ignoring the drag.
- **Linked sound:** a video clip and its own sound trim, split, slip and move together. "Unlink audio" is on the
  right-click menu.
- **Closing up:** the video's sound moves with it. Titles that start at or after the edit move by the same amount, so that they
  stay over the right shot. Music does not move.
- **Undo:** every action is undoable, and one drag is one undo step. Escape cancels a drag in progress.
- **Discoverability:** every modifier-key action also has a visible button or menu item.

## Added by us

Needed in the first usable version:

- Undo and redo; save and open projects; autosave, and an offer to recover after a crash.
- Volume, mute, fade in and fade out per clip.
- Titles: text, font, size, color, position, fade.
- Still pictures as clips, with a default length of 5 seconds.
- Drag files from Explorer into the media area or straight onto the timeline.
- Missing files: if a source file was moved, show which one and let the user find it. Never drop the clip.
- Phone video: respect rotation, handle variable frame rate, and convert HDR to normal color so that it isn't washed out.
- Mixed shapes: fit with black bars by default, with a per-clip "fill and crop" choice. The first clip added sets the
  project's size and frame rate, and both can be changed.
- Keyboard: Space plays, Left/Right step a frame, Home/End jump, Ctrl+Z/Y, Ctrl+S. All shortcuts can be remapped.
- Accessibility: everything reachable by keyboard, names for screen readers, strong contrast, nothing shown by color alone.

Later, only if wanted: more transitions, the Effects list, speed change, narration recording, extra video tracks.

## Recommended technology

**C# with WPF on .NET 10, with FFmpeg's libraries loaded inside the app.** This has been chosen on paper and not tested.

- FFmpeg opens nearly everything, including the user's old WMV and AVI files as well as H.264, HEVC, AV1 and VP9.
- One decoder and one compositor for both preview and export means that the saved movie matches the preview.
- WPF is a native Windows interface with text, input and accessibility support built in.

Considered and not chosen:

- **Browser technology (Electron or WebView2 with WebCodecs):** pleasant to build in, but it can't open WMV or many AVI
  files, so those would have to be converted on import.
- **libmpv:** excellent for playing one file, but a poor fit for crossfades, titles and mixed music.
- **Driving `ffmpeg.exe` for the preview:** too slow for scrubbing. It's fine for tests.

### Needs the user's approval before installing

| Item | Why |
|---|---|
| .NET 10 SDK | Not installed. Only the runtimes are (desktop runtime 10.0.16 is present). |
| FFmpeg shared libraries (DLLs) | The installed FFmpeg 9.1 has the programs but no DLLs. |
| FFmpeg.AutoGen | Lets C# call FFmpeg. Its version must match the DLLs' major version. Check that before choosing either. |
| NAudio | Sound output. Replaces hand-written Windows audio code. |

If the app will ever be given to others, check the FFmpeg build's license: builds with libx264 are GPL.

### This PC

Ryzen 9 5900X, 64 GB RAM, RTX 3060 Ti, Windows 10 Pro 19045. FFmpeg lists the NVIDIA encoders `h264_nvenc` and
`hevc_nvenc`, but they haven't been tried.

## Architecture

Keep four parts separate, so that the editing rules can be tested without a window:

1. **Project model and edit commands.** Plain C#, with no WPF or FFmpeg. Every edit is a command that can be undone.
2. **Media engine.** Probing, decoding, frame cache, thumbnails, waveforms.
3. **Renderer.** "Give me the picture and sound at time T", used by both preview and export.
4. **Interface.** WPF. Draw the timeline as one custom control, not as one WPF element per thumbnail.

### Clip model

```json
{
  "id": "clip-1",
  "mediaId": "media-1",
  "timelineStart": 0,
  "duration": 2116800000,
  "sourceStart": 7056000000,
  "linkedClipId": "clip-2",
  "volume": 1.0
}
```

- **Trim the end** changes `duration`. **Trim the start** changes `timelineStart`, `sourceStart` and `duration`.
- **Slip changes only `sourceStart`.** Its limits are `0` and `media duration - clip duration`.
- **Split** makes two clips whose source ranges meet exactly.
- Store time as whole numbers, never floating point, or cuts drift. The example uses 1/705,600,000 second units
  ("flicks"), which hold the common frame rates exactly, 29.97 included. It is a 3-second clip, starting 10 seconds into its source.
- Timeline edges snap to whole project frames.
- The project file is JSON with a `version` number and migrations. It stores references to media, relative and absolute,
  and never the media itself.

### Playback

- **Sound is the clock.** Video follows it, and drops frames if it falls behind. Sound must never stutter.
- Open and pre-roll the next clip before each cut, so that playback doesn't hitch there.
- Seeking lands on the nearest keyframe and decodes forward to the exact frame. While scrubbing, drop outdated requests
  and always show the newest one.
- Decode, thumbnails and waveforms run off the interface thread. Cache thumbnails and waveforms on disk.

### Export

- "Save Movie" offers one obvious default: MP4, H.264 with AAC, at the project's size and frame rate. Under "More options":
  HEVC, size and quality.
- Try the NVIDIA encoder and fall back to a software one if it fails.
- Show progress, time left and Cancel. Write to a temporary file and rename it when finished. Never overwrite a source file.

## Order of work

Each milestone ends with the user trying it.

1. **Prove the preview.** Two clips of different formats, one cut, with sound, play, pause and scrub. Nothing else. This is
   the riskiest part, so if it can't be made smooth, revisit the technology here.
   *Done when:* the cut plays without a hitch, sound stays within 40 ms of picture over 10 minutes, and a paused seek in 1080p
   H.264 usually shows its frame within 150 ms. These numbers are our targets, not the user's.
2. **Editing.** The model, commands, undo and timeline, with every row of the editing table except crossfade. Import, save
   and open.
3. **Export** to MP4, matching the preview. *This is the first version that is useful for real work.*
4. **Finish the basics.** Crossfades, music track, volume and fades, titles, pictures, autosave, missing files.
5. **Polish.** Effects and more transitions, if the user still wants them.

## Testing

- **Unit tests on the model:** each editing rule, including limits, undo, and the rule that slip changes nothing but
  `sourceStart`. Include 29.97 fps, and splitting at a clip's very first and last frame.
- **Save data:** save, reopen and compare. Test every migration, and recovery after a forced close.
- **Export:** check length, frame count, and sound and picture sync with `ffprobe`. Compare frames on both sides of each cut
  with the preview.
- **Formats:** H.264, HEVC, AV1, VP9, WMV and an old AVI; variable frame rate; rotated phone video; video without sound.

Make small test clips with FFmpeg instead of storing videos in the project, for example:

```
ffmpeg -f lavfi -i testsrc2=size=1280x720:rate=30 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 4 -pix_fmt yuv420p -c:v libx264 -c:a aac h264.mp4
```

Run anything with a window on a hidden desktop, using `~/.claude/scripts/unseen.ps1`, unless the user asks to see it.

## Project files

The user's standing rules ask for `docs/ARCHITECTURE.md`, `docs/CHANGELOG.md` and `docs/TECH_DEBT.md`, kept up to date. Create
them with the first code. Don't commit, push or create branches unless asked. This folder is not a git repository yet.

## Why not just patch Movie Maker 6

It was tried on 2026-12-29 and it failed:

- The 64-bit LAV filters were registered. DirectShow then opened H.264, HEVC and AV1 MP4s in a 64-bit test program.
- Movie Maker 6 still said that each "could not be imported", also when they were renamed to `.avi` and `.mpg`. A WMV imported normally.
- The exact reason inside Movie Maker was not found. Don't spend more time on it unless the user asks.

**Nothing is left over on this PC.** The filters were unregistered the same day, and the registry sections backed up
beforehand match their earlier state. K-Lite's normal 32-bit filters are still registered.

## Questions for the user

Work can start with the defaults.

1. **Is it OK to install the four items under "Needs the user's approval"?** This is the only one that blocks work.
2. Should trimming leave a gap? Default: yes, with Shift to close up. Movie Maker always closed up, but the user asked that other
   clips not move.
3. Should music stay put when a gap is closed? Default: yes.
4. What is the app called? Default: the working name `movie-editor`.
