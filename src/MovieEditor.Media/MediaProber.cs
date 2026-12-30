using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using MovieEditor.Core;

namespace MovieEditor.Media;

/// <summary>
/// Probes video, audio, and still-image files using FFmpeg to produce accurate MediaItem metadata.
/// </summary>
public static unsafe class MediaProber
{
    private static readonly HashSet<string> StillImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".tif", ".tiff"
    };

    public static bool IsStillImageExtension(string filePath) =>
        StillImageExtensions.Contains(Path.GetExtension(filePath));

    public static MediaItem Probe(string filePath, string? id = null)
    {
        FFmpegLoader.EnsureInitialized();

        if (!File.Exists(filePath))
            throw new FileNotFoundException($"Media file not found: {filePath}", filePath);

        bool isStillImage = IsStillImageExtension(filePath);

        AVFormatContext* formatCtx = null;
        try
        {
            int ret = ffmpeg.avformat_open_input(&formatCtx, filePath, null, null);
            FFmpegLoader.ThrowIfError(ret, $"avformat_open_input({filePath})");

            ret = ffmpeg.avformat_find_stream_info(formatCtx, null);
            FFmpegLoader.ThrowIfError(ret, $"avformat_find_stream_info({filePath})");

            int videoIdx = ffmpeg.av_find_best_stream(formatCtx, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            int audioIdx = isStillImage
                ? -1
                : ffmpeg.av_find_best_stream(formatCtx, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);

            bool hasVideo = videoIdx >= 0;
            bool hasAudio = audioIdx >= 0;

            // Also detect single-frame attached pictures in pure audio files (MP3/M4A cover art)
            if (hasVideo && hasAudio && !isStillImage)
            {
                AVStream* vs = formatCtx->streams[videoIdx];
                if ((vs->disposition & ffmpeg.AV_DISPOSITION_ATTACHED_PIC) != 0)
                {
                    hasVideo = false;
                    videoIdx = -1;
                }
            }

            int width = 0;
            int height = 0;
            int rotation = 0;
            FrameRate frameRate = FrameRate.Fps30;
            string videoCodec = string.Empty;
            bool isHdr = false;
            long videoDurationFlicks = 0;

            if (hasVideo)
            {
                AVStream* vStream = formatCtx->streams[videoIdx];
                AVCodecParameters* vPar = vStream->codecpar;

                rotation = GetDisplayRotationDegrees(vStream);
                width = vPar->width;
                height = vPar->height;
                if (rotation is 90 or 270)
                {
                    (width, height) = (height, width);
                }

                if (!isStillImage)
                {
                    AVRational fr = vStream->avg_frame_rate;
                    if (fr.num <= 0 || fr.den <= 0)
                        fr = vStream->r_frame_rate;
                    if (fr.num > 0 && fr.den > 0)
                        frameRate = NormalizeFrameRate(fr);
                }

                var codecDesc = ffmpeg.avcodec_descriptor_get(vPar->codec_id);
                videoCodec = codecDesc != null
                    ? Marshal.PtrToStringUTF8((IntPtr)codecDesc->name) ?? vPar->codec_id.ToString()
                    : vPar->codec_id.ToString();

                isHdr = vPar->color_trc == AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084
                     || vPar->color_trc == AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67;

                if (!isStillImage && vStream->duration != ffmpeg.AV_NOPTS_VALUE && vStream->duration > 0 && vStream->time_base.den > 0)
                {
                    videoDurationFlicks = Flicks.FromRational(vStream->duration, vStream->time_base.num, vStream->time_base.den);
                }
            }

            int sampleRate = 0;
            int channels = 0;
            string audioCodec = string.Empty;
            long audioDurationFlicks = 0;

            if (hasAudio)
            {
                AVStream* aStream = formatCtx->streams[audioIdx];
                AVCodecParameters* aPar = aStream->codecpar;
                sampleRate = aPar->sample_rate;
                channels = aPar->ch_layout.nb_channels;

                var codecDesc = ffmpeg.avcodec_descriptor_get(aPar->codec_id);
                audioCodec = codecDesc != null
                    ? Marshal.PtrToStringUTF8((IntPtr)codecDesc->name) ?? aPar->codec_id.ToString()
                    : aPar->codec_id.ToString();

                if (aStream->duration != ffmpeg.AV_NOPTS_VALUE && aStream->duration > 0 && aStream->time_base.den > 0)
                {
                    audioDurationFlicks = Flicks.FromRational(aStream->duration, aStream->time_base.num, aStream->time_base.den);
                }
            }

            long containerDurationFlicks = 0;
            if (!isStillImage && formatCtx->duration != ffmpeg.AV_NOPTS_VALUE && formatCtx->duration > 0)
            {
                containerDurationFlicks = Flicks.FromRational(formatCtx->duration, 1, ffmpeg.AV_TIME_BASE);
            }

            long durationFlicks = isStillImage
                ? Project.DefaultStillImageDuration
                : (containerDurationFlicks > 0
                    ? containerDurationFlicks
                    : Math.Max(videoDurationFlicks, audioDurationFlicks));

            return new MediaItem
            {
                Id = id ?? $"media-{Guid.NewGuid():N}",
                FilePath = Path.GetFullPath(filePath),
                DisplayName = Path.GetFileNameWithoutExtension(filePath),
                DurationFlicks = durationFlicks,
                Width = width,
                Height = height,
                RotationDegrees = rotation,
                FrameRate = frameRate,
                HasVideo = hasVideo,
                HasAudio = hasAudio,
                AudioSampleRate = sampleRate,
                AudioChannels = channels,
                VideoCodec = isStillImage ? $"image ({videoCodec})" : videoCodec,
                AudioCodec = audioCodec,
                IsHdr = isHdr,
                IsStillImage = isStillImage,
                IsMissing = false
            };
        }
        finally
        {
            if (formatCtx != null)
            {
                ffmpeg.avformat_close_input(&formatCtx);
            }
        }
    }

    private static FrameRate NormalizeFrameRate(AVRational fr)
    {
        double v = (double)fr.num / fr.den;
        // Snap VFR/phone slightly-off averages (e.g. 29.968 or 59.93) to exact standard rates when very close
        if (Math.Abs(v - 23.976023976) < 0.03) return FrameRate.Fps23976;
        if (Math.Abs(v - 29.97002997) < 0.03) return FrameRate.Fps2997;
        if (Math.Abs(v - 59.94005994) < 0.05) return FrameRate.Fps5994;
        if (Math.Abs(v - 24.0) < 0.03) return FrameRate.Fps24;
        if (Math.Abs(v - 25.0) < 0.03) return FrameRate.Fps25;
        if (Math.Abs(v - 30.0) < 0.05) return FrameRate.Fps30;
        if (Math.Abs(v - 50.0) < 0.05) return FrameRate.Fps50;
        if (Math.Abs(v - 60.0) < 0.05) return FrameRate.Fps60;
        // Cap absurd container tbr (like 90000/1) to 30 fps
        if (v < 1.0 || v > 240.0) return FrameRate.Fps30;
        return new FrameRate(fr.num, fr.den);
    }

    public static int GetDisplayRotationDegrees(AVStream* stream)
    {
        if (stream == null || stream->codecpar == null) return 0;

        AVPacketSideData* sideData = ffmpeg.av_packet_side_data_get(
            stream->codecpar->coded_side_data,
            stream->codecpar->nb_coded_side_data,
            AVPacketSideDataType.AV_PKT_DATA_DISPLAYMATRIX);

        if (sideData != null && sideData->data != null && sideData->size >= 9 * sizeof(int))
        {
            int_array9 matrix = *(int_array9*)sideData->data;
            double ccw = ffmpeg.av_display_rotation_get(in matrix);
            if (!double.IsNaN(ccw) && !double.IsInfinity(ccw))
            {
                int cw = ((int)Math.Round(-ccw) % 360 + 360) % 360;
                int snapped = ((cw + 45) / 90 * 90) % 360;
                return snapped;
            }
        }

        AVDictionaryEntry* tag = ffmpeg.av_dict_get(stream->metadata, "rotate", null, 0);
        if (tag != null && tag->value != null)
        {
            string? val = Marshal.PtrToStringUTF8((IntPtr)tag->value);
            if (int.TryParse(val, out int deg))
            {
                return (((deg % 360) + 360) % 360 + 45) / 90 * 90 % 360;
            }
        }

        return 0;
    }
}
