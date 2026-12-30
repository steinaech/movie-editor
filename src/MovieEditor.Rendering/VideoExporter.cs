using System.Diagnostics;
using FFmpeg.AutoGen;
using MovieEditor.Core;
using MovieEditor.Media;

namespace MovieEditor.Rendering;

public enum ExportCodec
{
    H264,
    Hevc
}

public enum ExportQuality
{
    High,
    Standard,
    Smaller
}

public sealed class ExportOptions
{
    public required string OutputPath { get; init; }
    public ExportCodec Codec { get; init; } = ExportCodec.H264;
    public int Width { get; init; }
    public int Height { get; init; }
    public FrameRate FrameRate { get; init; } = FrameRate.Fps30;
    public ExportQuality Quality { get; init; } = ExportQuality.Standard;
    public bool PreferHardwareEncoder { get; init; } = true;
}

public readonly record struct ExportProgress(
    long FramesCompleted,
    long TotalFrames,
    double Fraction,
    TimeSpan Elapsed,
    TimeSpan EstimatedRemaining,
    string EncoderUsed,
    string StatusMessage);

public sealed record ExportResult(
    string OutputPath,
    string VideoEncoderUsed,
    long FramesEncoded,
    TimeSpan Elapsed);

/// <summary>
/// Exports a Project to MP4 (H.264 or HEVC + AAC) using the exact same TimelineRenderer as preview.
/// - Tries NVIDIA hardware encoder (h264_nvenc / hevc_nvenc) first and automatically falls back to libx264 / libx265.
/// - Writes to a temporary file and atomically renames on completion; deletes temp file on cancel or error.
/// - Refuses to overwrite any source media file referenced by the project.
/// </summary>
public sealed unsafe class VideoExporter
{
    public static void ValidateNotOverwritingSource(Project project, string outputPath)
    {
        string normalizedOut = Path.GetFullPath(outputPath);
        foreach (var media in project.Media)
        {
            if (string.IsNullOrWhiteSpace(media.FilePath)) continue;
            try
            {
                string normalizedSrc = Path.GetFullPath(media.FilePath);
                if (string.Equals(normalizedOut, normalizedSrc, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Cannot overwrite source media file '{media.DisplayName}' ({normalizedSrc}). Choose a different output filename.");
                }
            }
            catch (InvalidOperationException) { throw; }
            catch { }
        }
    }

    public ExportResult Export(
        Project project,
        ExportOptions options,
        IProgress<ExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        FFmpegLoader.EnsureInitialized();

        long totalDurationFlicks = project.GetTotalDuration();
        if (totalDurationFlicks <= 0)
            throw new InvalidOperationException("Cannot export an empty timeline.");

        ValidateNotOverwritingSource(project, options.OutputPath);

        string fullOutputPath = Path.GetFullPath(options.OutputPath);
        string? outDir = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        string tempPath = Path.Combine(
            outDir ?? Path.GetTempPath(),
            $".{Path.GetFileNameWithoutExtension(fullOutputPath)}.{Guid.NewGuid():N}.tmp.mp4");

        int width = (options.Width > 0 ? options.Width : project.Width) & ~1;
        int height = (options.Height > 0 ? options.Height : project.Height) & ~1;
        FrameRate fps = options.FrameRate.Value > 0 ? options.FrameRate : project.FrameRate;
        long totalFrames = Math.Max(1, fps.FlicksToFrameIndex(totalDurationFlicks));
        int sampleRate = project.AudioSampleRate > 0 ? project.AudioSampleRate : 48_000;
        int channels = project.AudioChannels > 0 ? project.AudioChannels : 2;

        var sw = Stopwatch.StartNew();
        using var renderer = new TimelineRenderer(project, previewMaxHeight: null, overrideWidth: width, overrideHeight: height);
        renderer.ResetAudioCursor(0);

        AVFormatContext* outFmt = null;
        AVCodecContext* vEncCtx = null;
        AVCodecContext* aEncCtx = null;
        SwsContext* bgraToYuv = null;
        SwrContext* audioSwr = null;
        AVFrame* yuvFrame = null;
        AVFrame* audioFrame = null;
        AVPacket* pkt = null;
        bool headerWritten = false;
        string encoderUsed = "";

        try
        {
            int ret = ffmpeg.avformat_alloc_output_context2(&outFmt, null, "mp4", tempPath);
            FFmpegLoader.ThrowIfError(ret, "avformat_alloc_output_context2");

            // 1. Open video encoder (try NVENC first if preferred, fall back to libx264 / libx265)
            AVStream* vStream = ffmpeg.avformat_new_stream(outFmt, null);
            if (vStream == null) throw new InvalidOperationException("Failed to allocate video stream.");

            vEncCtx = OpenVideoEncoder(options, width, height, fps, outFmt, out encoderUsed);
            vStream->time_base = vEncCtx->time_base;
            vStream->avg_frame_rate = new AVRational { num = fps.Numerator, den = fps.Denominator };
            ret = ffmpeg.avcodec_parameters_from_context(vStream->codecpar, vEncCtx);
            FFmpegLoader.ThrowIfError(ret, "avcodec_parameters_from_context(video)");

            // 2. Open AAC audio encoder
            AVStream* aStream = ffmpeg.avformat_new_stream(outFmt, null);
            if (aStream == null) throw new InvalidOperationException("Failed to allocate audio stream.");

            aEncCtx = OpenAacEncoder(sampleRate, channels, outFmt);
            aStream->time_base = aEncCtx->time_base;
            ret = ffmpeg.avcodec_parameters_from_context(aStream->codecpar, aEncCtx);
            FFmpegLoader.ThrowIfError(ret, "avcodec_parameters_from_context(audio)");

            // 3. Open output file and write MP4 header with faststart
            if ((outFmt->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
            {
                ret = ffmpeg.avio_open(&outFmt->pb, tempPath, ffmpeg.AVIO_FLAG_WRITE);
                FFmpegLoader.ThrowIfError(ret, $"avio_open({tempPath})");
            }

            AVDictionary* muxOpts = null;
            ffmpeg.av_dict_set(&muxOpts, "movflags", "+faststart", 0);
            ret = ffmpeg.avformat_write_header(outFmt, &muxOpts);
            ffmpeg.av_dict_free(&muxOpts);
            FFmpegLoader.ThrowIfError(ret, "avformat_write_header");
            headerWritten = true;

            // 4. Allocate conversion & frame buffers
            bgraToYuv = ffmpeg.sws_getContext(
                width, height, AVPixelFormat.AV_PIX_FMT_BGRA,
                width, height, AVPixelFormat.AV_PIX_FMT_YUV420P,
                (int)SwsFlags.SWS_BILINEAR,
                null, null, null);
            if (bgraToYuv == null) throw new InvalidOperationException("Failed to create BGRA->YUV420P SwsContext.");

            yuvFrame = ffmpeg.av_frame_alloc();
            yuvFrame->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
            yuvFrame->width = width;
            yuvFrame->height = height;
            ret = ffmpeg.av_frame_get_buffer(yuvFrame, 32);
            FFmpegLoader.ThrowIfError(ret, "av_frame_get_buffer(video)");

            int aacFrameSize = aEncCtx->frame_size > 0 ? aEncCtx->frame_size : 1024;
            audioFrame = ffmpeg.av_frame_alloc();
            audioFrame->format = (int)aEncCtx->sample_fmt;
            audioFrame->sample_rate = sampleRate;
            audioFrame->nb_samples = aacFrameSize;
            ffmpeg.av_channel_layout_copy(&audioFrame->ch_layout, &aEncCtx->ch_layout);
            ret = ffmpeg.av_frame_get_buffer(audioFrame, 0);
            FFmpegLoader.ThrowIfError(ret, "av_frame_get_buffer(audio)");

            // Interleaved float -> encoder's planar float (FLTP)
            SwrContext* swr = null;
            ret = ffmpeg.swr_alloc_set_opts2(
                &swr,
                &aEncCtx->ch_layout,
                aEncCtx->sample_fmt,
                sampleRate,
                &aEncCtx->ch_layout,
                AVSampleFormat.AV_SAMPLE_FMT_FLT,
                sampleRate,
                0,
                null);
            FFmpegLoader.ThrowIfError(ret, "swr_alloc_set_opts2(export)");
            ret = ffmpeg.swr_init(swr);
            FFmpegLoader.ThrowIfError(ret, "swr_init(export)");
            audioSwr = swr;

            pkt = ffmpeg.av_packet_alloc();

            float[] pcmChunk = new float[aacFrameSize * channels];
            long totalAudioSamples = Flicks.ToAudioSamples(totalDurationFlicks, sampleRate);
            long encodedAudioSamples = 0;

            // 5. Interleaved video + audio encode loop
            for (long frameIdx = 0; frameIdx < totalFrames; frameIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                long frameTimeFlicks = fps.FrameToFlicks(frameIdx);
                VideoFrame? vf = renderer.RenderVideoFrameAt(frameTimeFlicks, SeekMode.Exact);
                if (vf is null)
                {
                    vf = renderer.FramePool.Rent();
                    vf.ClearBlack();
                }

                try
                {
                    ret = ffmpeg.av_frame_make_writable(yuvFrame);
                    FFmpegLoader.ThrowIfError(ret, "av_frame_make_writable(video)");

                    fixed (byte* srcPtr = vf.Data)
                    {
                        byte*[] srcData = [srcPtr, null, null, null];
                        int[] srcStride = [vf.Stride, 0, 0, 0];
                        ffmpeg.sws_scale(bgraToYuv, srcData, srcStride, 0, height, yuvFrame->data, yuvFrame->linesize);
                    }

                    yuvFrame->pts = frameIdx;
                    EncodeAndWriteFrame(vEncCtx, yuvFrame, vStream, outFmt, pkt);
                }
                finally
                {
                    renderer.FramePool.Return(vf);
                }

                // Keep audio interleaved up to current video time
                double videoSec = Flicks.ToSeconds(frameTimeFlicks + fps.FlicksPerFrame);
                long targetAudioSample = Math.Min(totalAudioSamples, (long)Math.Ceiling(videoSec * sampleRate));

                while (encodedAudioSamples < targetAudioSample)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    int samplesNeeded = (int)Math.Min(aacFrameSize, totalAudioSamples - encodedAudioSamples);
                    Array.Clear(pcmChunk, 0, pcmChunk.Length);
                    renderer.ReadAudioFrames(pcmChunk, 0, samplesNeeded);

                    EncodeAudioChunk(aEncCtx, audioSwr, audioFrame, aStream, outFmt, pkt, pcmChunk, aacFrameSize, encodedAudioSamples);
                    encodedAudioSamples += aacFrameSize;
                }

                // Report progress cleanly
                if (progress is not null && (frameIdx % 4 == 0 || frameIdx == totalFrames - 1))
                {
                    double frac = (double)(frameIdx + 1) / totalFrames;
                    TimeSpan elapsed = sw.Elapsed;
                    TimeSpan eta = frac > 0.01
                        ? TimeSpan.FromSeconds(elapsed.TotalSeconds * (1.0 - frac) / frac)
                        : TimeSpan.Zero;
                    progress.Report(new ExportProgress(
                        frameIdx + 1, totalFrames, frac, elapsed, eta, encoderUsed,
                        $"Encoding with {encoderUsed} ({frameIdx + 1} / {totalFrames} frames)..."));
                }
            }

            // Encode any remaining audio tail
            while (encodedAudioSamples < totalAudioSamples)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int samplesNeeded = (int)Math.Min(aacFrameSize, totalAudioSamples - encodedAudioSamples);
                Array.Clear(pcmChunk, 0, pcmChunk.Length);
                renderer.ReadAudioFrames(pcmChunk, 0, samplesNeeded);
                EncodeAudioChunk(aEncCtx, audioSwr, audioFrame, aStream, outFmt, pkt, pcmChunk, aacFrameSize, encodedAudioSamples);
                encodedAudioSamples += aacFrameSize;
            }

            // 6. Flush both encoders
            EncodeAndWriteFrame(vEncCtx, null, vStream, outFmt, pkt);
            EncodeAndWriteFrame(aEncCtx, null, aStream, outFmt, pkt);

            // 7. Write MP4 trailer and close file BEFORE atomic rename
            ret = ffmpeg.av_write_trailer(outFmt);
            FFmpegLoader.ThrowIfError(ret, "av_write_trailer");

            if (outFmt->pb != null)
            {
                ffmpeg.avio_closep(&outFmt->pb);
            }

            // Atomically move temp file to final output path!
            File.Move(tempPath, fullOutputPath, overwrite: true);

            sw.Stop();
            progress?.Report(new ExportProgress(totalFrames, totalFrames, 1.0, sw.Elapsed, TimeSpan.Zero, encoderUsed, "Export complete."));
            return new ExportResult(fullOutputPath, encoderUsed, totalFrames, sw.Elapsed);
        }
        catch
        {
            if (outFmt != null && outFmt->pb != null)
            {
                if (headerWritten)
                {
                    try { ffmpeg.av_write_trailer(outFmt); } catch { }
                }
                ffmpeg.avio_closep(&outFmt->pb);
            }
            TryDeleteFile(tempPath);
            throw;
        }
        finally
        {
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (yuvFrame != null) ffmpeg.av_frame_free(&yuvFrame);
            if (audioFrame != null) ffmpeg.av_frame_free(&audioFrame);
            if (bgraToYuv != null) ffmpeg.sws_freeContext(bgraToYuv);
            if (audioSwr != null) ffmpeg.swr_free(&audioSwr);
            if (vEncCtx != null) ffmpeg.avcodec_free_context(&vEncCtx);
            if (aEncCtx != null) ffmpeg.avcodec_free_context(&aEncCtx);
            if (outFmt != null)
            {
                if (outFmt->pb != null) ffmpeg.avio_closep(&outFmt->pb);
                ffmpeg.avformat_free_context(outFmt);
            }
        }
    }

    private static AVCodecContext* OpenVideoEncoder(
        ExportOptions options, int width, int height, FrameRate fps, AVFormatContext* outFmt, out string encoderName)
    {
        encoderName = string.Empty;
        var candidates = new List<string>();
        if (options.Codec == ExportCodec.Hevc)
        {
            if (options.PreferHardwareEncoder) candidates.Add("hevc_nvenc");
            candidates.Add("libx265");
        }
        else
        {
            if (options.PreferHardwareEncoder) candidates.Add("h264_nvenc");
            candidates.Add("libx264");
        }

        Exception? lastEx = null;
        foreach (string name in candidates)
        {
            AVCodec* codec = ffmpeg.avcodec_find_encoder_by_name(name);
            if (codec == null) continue;

            AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
            if (ctx == null) continue;

            try
            {
                ctx->width = width;
                ctx->height = height;
                ctx->time_base = new AVRational { num = fps.Denominator, den = fps.Numerator };
                ctx->framerate = new AVRational { num = fps.Numerator, den = fps.Denominator };
                ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
                ctx->gop_size = Math.Clamp((int)Math.Round(fps.Value * 2.0), 24, 120);
                ctx->max_b_frames = 2;

                if ((outFmt->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
                    ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;

                AVDictionary* encOpts = null;
                bool isNvenc = name.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase);

                if (isNvenc)
                {
                    string cq = options.Quality switch
                    {
                        ExportQuality.High => "19",
                        ExportQuality.Smaller => "28",
                        _ => "23"
                    };
                    ffmpeg.av_dict_set(&encOpts, "preset", "p4", 0);
                    ffmpeg.av_dict_set(&encOpts, "rc", "vbr", 0);
                    ffmpeg.av_dict_set(&encOpts, "cq", cq, 0);
                    ctx->bit_rate = 0;
                }
                else
                {
                    string crf = options.Quality switch
                    {
                        ExportQuality.High => options.Codec == ExportCodec.Hevc ? "20" : "18",
                        ExportQuality.Smaller => options.Codec == ExportCodec.Hevc ? "28" : "26",
                        _ => options.Codec == ExportCodec.Hevc ? "24" : "21"
                    };
                    ffmpeg.av_dict_set(&encOpts, "preset", "medium", 0);
                    ffmpeg.av_dict_set(&encOpts, "crf", crf, 0);
                }

                int ret = ffmpeg.avcodec_open2(ctx, codec, &encOpts);
                ffmpeg.av_dict_free(&encOpts);
                if (ret == 0)
                {
                    encoderName = name;
                    return ctx;
                }

                lastEx = new InvalidOperationException($"{name}: {FFmpegLoader.GetErrorMessage(ret)}");
                ffmpeg.avcodec_free_context(&ctx);
            }
            catch (Exception ex)
            {
                lastEx = ex;
                if (ctx != null) ffmpeg.avcodec_free_context(&ctx);
            }
        }

        throw new InvalidOperationException($"Could not open any video encoder ({string.Join(", ", candidates)}): {lastEx?.Message}");
    }

    private static AVCodecContext* OpenAacEncoder(int sampleRate, int channels, AVFormatContext* outFmt)
    {
        AVCodec* codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_AAC);
        if (codec == null) throw new InvalidOperationException("AAC audio encoder not found.");

        AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
        if (ctx == null) throw new OutOfMemoryException("Failed to allocate AAC encoder context.");

        try
        {
            ctx->sample_rate = sampleRate;
            ctx->sample_fmt = AVSampleFormat.AV_SAMPLE_FMT_FLTP;
            ctx->bit_rate = 192_000;
            ctx->time_base = new AVRational { num = 1, den = sampleRate };
            ffmpeg.av_channel_layout_default(&ctx->ch_layout, channels);

            if ((outFmt->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
                ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;

            int ret = ffmpeg.avcodec_open2(ctx, codec, null);
            FFmpegLoader.ThrowIfError(ret, "avcodec_open2(aac)");
            return ctx;
        }
        catch
        {
            ffmpeg.avcodec_free_context(&ctx);
            throw;
        }
    }

    private static void EncodeAudioChunk(
        AVCodecContext* aEncCtx,
        SwrContext* swr,
        AVFrame* audioFrame,
        AVStream* aStream,
        AVFormatContext* outFmt,
        AVPacket* pkt,
        float[] interleavedPcm,
        int nbSamples,
        long ptsSamples)
    {
        int ret = ffmpeg.av_frame_make_writable(audioFrame);
        FFmpegLoader.ThrowIfError(ret, "av_frame_make_writable(audio)");

        fixed (float* inPtr = interleavedPcm)
        {
            byte* inBytes = (byte*)inPtr;
            int converted = ffmpeg.swr_convert(swr, audioFrame->extended_data, nbSamples, &inBytes, nbSamples);
            FFmpegLoader.ThrowIfError(converted, "swr_convert(export)");
        }

        audioFrame->nb_samples = nbSamples;
        audioFrame->pts = ptsSamples;
        EncodeAndWriteFrame(aEncCtx, audioFrame, aStream, outFmt, pkt);
    }

    private static void EncodeAndWriteFrame(
        AVCodecContext* encCtx,
        AVFrame* frame,
        AVStream* stream,
        AVFormatContext* outFmt,
        AVPacket* pkt)
    {
        int ret = ffmpeg.avcodec_send_frame(encCtx, frame);
        FFmpegLoader.ThrowIfError(ret, "avcodec_send_frame");

        while (true)
        {
            ret = ffmpeg.avcodec_receive_packet(encCtx, pkt);
            if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF)
                break;
            FFmpegLoader.ThrowIfError(ret, "avcodec_receive_packet");

            ffmpeg.av_packet_rescale_ts(pkt, encCtx->time_base, stream->time_base);
            pkt->stream_index = stream->index;

            int writeRet = ffmpeg.av_interleaved_write_frame(outFmt, pkt);
            ffmpeg.av_packet_unref(pkt);
            FFmpegLoader.ThrowIfError(writeRet, "av_interleaved_write_frame");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
