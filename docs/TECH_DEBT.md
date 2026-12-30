# Technical Debt

Tracked trade-offs and optional future improvements:

1. **FFmpeg shared library license**: Local development uses `Gyan.FFmpeg.Shared` full build (GPL, includes `libx264`/`libx265`). If distributed to others, switch to an LGPL FFmpeg build or ship under GPL terms.
2. **NVIDIA NVENC driver version**: FFmpeg 9.1 requires NVENC API 13.1 (NVIDIA driver 610+). On this PC (NVENC 13.0), `VideoExporter` probes `h264_nvenc` / `hevc_nvenc` and automatically falls back to `libx264` / `libx265` seamlessly. Updating the NVIDIA driver will activate NVENC automatically with no code changes.
3. **HDR gamut conversion**: `ClipDecoder` applies perceptual PQ/HLG-to-SDR tone mapping via LUT; adding full BT.2020 → BT.709 3x3 chroma matrix conversion or `libplacebo` can further refine saturated HDR reds/greens if needed.
4. **Hardware-accelerated decode (D3D11VA/CUDA)**: Multithreaded CPU decode already meets the `< 150 ms` 1080p seek target (`~41 ms` exact, `~19 ms` FastPreview). Hardware decoding can be added if 4K 60fps HEVC/AV1 timelines need extra headroom.
5. **Legacy `.mswmm` titles/transitions**: `MovieMakerImporter` extracts `Producer.Dat` XML and imports video/image/audio clips, trims, volume/mute, and fades from classic `.mswmm` files; XP/Vista-specific DirectShow transition/title GUID blobs can be mapped later if encountered.
6. **Optional future polish**: speed change, narration recording, extra video tracks, or additional custom transitions/effects if wanted later.
