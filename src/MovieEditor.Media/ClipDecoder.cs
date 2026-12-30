using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using MovieEditor.Core;

namespace MovieEditor.Media;

public enum SeekMode
{
    Exact,
    FastPreview
}

/// <summary>
/// Isolated FFmpeg demuxer + video/audio decoder for a single clip.
/// Supports multithreaded decoding, independent video/audio packet queues,
/// rotation + aspect-fit BGRA32 conversion, 48 kHz stereo float resampling,
/// and exact keyframe-backward + forward-step seeking.
/// </summary>
public sealed unsafe class ClipDecoder : IDisposable
{
    private const int MaxQueuedPacketsPerStream = 400;

    private readonly object _sync = new();
    private readonly string _filePath;
    private readonly int _targetWidth;
    private readonly int _targetHeight;
    private readonly bool _fillAndCrop;
    private readonly int _outSampleRate;
    private readonly int _outChannels;

    private AVFormatContext* _formatCtx;
    private AVCodecContext* _videoCodecCtx;
    private AVCodecContext* _audioCodecCtx;
    private SwsContext* _swsCtx;
    private SwrContext* _swrCtx;

    private AVFrame* _videoRawFrame;
    private AVFrame* _videoBestFrame;
    private AVFrame* _videoPendingFrame;
    private bool _hasPendingVideoFrame;

    private AVFrame* _audioRawFrame;
    private AVPacket* _readPacket;

    private int _videoStreamIndex = -1;
    private int _audioStreamIndex = -1;
    private AVRational _videoTimeBase;
    private AVRational _audioTimeBase;
    private long _baseTimeFlicks;
    private long _defaultFrameDurationFlicks;
    private int _rotationDegrees;

    private readonly Queue<IntPtr> _videoPackets = new();
    private readonly Queue<IntPtr> _audioPackets = new();
    private bool _demuxEof;
    private bool _videoEof;
    private bool _audioEof;
    private bool _videoFlushSent;
    private bool _audioFlushSent;

    private long _lastDecodedVideoPtsFlicks = long.MinValue;
    private long _audioTrimUntilFlicks;
    private bool _audioNeedsTrim;

    // Resampled interleaved stereo float buffer
    private float[] _audioResidual = new float[16384];
    private int _audioResidualOffset;
    private int _audioResidualCount;
    private long _audioResidualStartPtsFlicks;
    private long _audioNextExpectedPtsFlicks;
    private bool _audioPtsInitialized;

    // Cached Sws parameters to avoid reallocating SwsContext on every frame
    private int _swsSrcW;
    private int _swsSrcH;
    private AVPixelFormat _swsSrcFmt = AVPixelFormat.AV_PIX_FMT_NONE;
    private int _swsDstW;
    private int _swsDstH;
    private byte[]? _rotationScratch;
    private byte[]? _stillImageBgra;
    private bool _isStillImage;
    private bool _isHdrStream;

    private static readonly byte[] PqToSdrLut = BuildPqToSdrLut();
    private static readonly byte[] HlgToSdrLut = BuildHlgToSdrLut();

    private bool _disposed;

    public string FilePath => _filePath;
    public bool HasVideo => _videoStreamIndex >= 0;
    public bool HasAudio => _audioStreamIndex >= 0;
    public int RotationDegrees => _rotationDegrees;
    public bool IsStillImage => _isStillImage;
    public bool IsHdr => _isHdrStream;
    public long DurationFlicks { get; private set; }
    public FrameRate VideoFrameRate { get; private set; } = FrameRate.Fps30;

    public ClipDecoder(
        string filePath,
        int targetWidth,
        int targetHeight,
        bool fillAndCrop = false,
        int outSampleRate = 48_000,
        int outChannels = 2)
    {
        FFmpegLoader.EnsureInitialized();

        _filePath = filePath;
        _targetWidth = targetWidth;
        _targetHeight = targetHeight;
        _fillAndCrop = fillAndCrop;
        _outSampleRate = outSampleRate;
        _outChannels = outChannels;

        Open();
    }

    private void Open()
    {
        _isStillImage = MediaProber.IsStillImageExtension(_filePath);

        AVFormatContext* fmt = null;
        int ret = ffmpeg.avformat_open_input(&fmt, _filePath, null, null);
        FFmpegLoader.ThrowIfError(ret, $"avformat_open_input({_filePath})");
        _formatCtx = fmt;

        ret = ffmpeg.avformat_find_stream_info(_formatCtx, null);
        FFmpegLoader.ThrowIfError(ret, $"avformat_find_stream_info({_filePath})");

        if (_formatCtx->start_time != ffmpeg.AV_NOPTS_VALUE && _formatCtx->start_time > ffmpeg.AV_TIME_BASE / 10)
        {
            _baseTimeFlicks = Flicks.FromRational(_formatCtx->start_time, 1, ffmpeg.AV_TIME_BASE);
        }

        if (_isStillImage)
        {
            DurationFlicks = Project.DefaultStillImageDuration;
        }
        else if (_formatCtx->duration != ffmpeg.AV_NOPTS_VALUE && _formatCtx->duration > 0)
        {
            DurationFlicks = Flicks.FromRational(_formatCtx->duration, 1, ffmpeg.AV_TIME_BASE);
        }

        _videoStreamIndex = ffmpeg.av_find_best_stream(_formatCtx, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
        _audioStreamIndex = _isStillImage
            ? -1
            : ffmpeg.av_find_best_stream(_formatCtx, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);

        if (_videoStreamIndex >= 0 && _audioStreamIndex >= 0 && !_isStillImage)
        {
            if ((_formatCtx->streams[_videoStreamIndex]->disposition & ffmpeg.AV_DISPOSITION_ATTACHED_PIC) != 0)
                _videoStreamIndex = -1;
        }

        if (_videoStreamIndex >= 0)
        {
            AVStream* vStream = _formatCtx->streams[_videoStreamIndex];
            _videoTimeBase = vStream->time_base;
            _rotationDegrees = MediaProber.GetDisplayRotationDegrees(vStream);
            _isHdrStream = vStream->codecpar->color_trc == AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084
                        || vStream->codecpar->color_trc == AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67;

            if (!_isStillImage)
            {
                AVRational fr = vStream->avg_frame_rate;
                if (fr.num <= 0 || fr.den <= 0) fr = vStream->r_frame_rate;
                if (fr.num > 0 && fr.den > 0 && (double)fr.num / fr.den is >= 1.0 and <= 240.0)
                    VideoFrameRate = new FrameRate(fr.num, fr.den);
            }
            _defaultFrameDurationFlicks = VideoFrameRate.FlicksPerFrame;

            if (DurationFlicks <= 0 && vStream->duration != ffmpeg.AV_NOPTS_VALUE && vStream->duration > 0)
            {
                DurationFlicks = Flicks.FromRational(vStream->duration, _videoTimeBase.num, _videoTimeBase.den);
            }

            AVCodec* vCodec = ffmpeg.avcodec_find_decoder(vStream->codecpar->codec_id);
            if (vCodec == null)
                throw new InvalidOperationException($"No video decoder found for codec {vStream->codecpar->codec_id}.");

            _videoCodecCtx = ffmpeg.avcodec_alloc_context3(vCodec);
            if (_videoCodecCtx == null)
                throw new OutOfMemoryException("Failed to allocate video AVCodecContext.");

            ret = ffmpeg.avcodec_parameters_to_context(_videoCodecCtx, vStream->codecpar);
            FFmpegLoader.ThrowIfError(ret, "avcodec_parameters_to_context(video)");

            // Cap thread count at 4-6 so frame-threading pipeline delay stays low during seeks
            // while still getting strong multicore throughput on 1080p/4K H.264/HEVC/AV1.
            _videoCodecCtx->thread_count = Math.Clamp(Environment.ProcessorCount / 3, 2, 6);
            _videoCodecCtx->thread_type = ffmpeg.FF_THREAD_FRAME | ffmpeg.FF_THREAD_SLICE;

            ret = ffmpeg.avcodec_open2(_videoCodecCtx, vCodec, null);
            FFmpegLoader.ThrowIfError(ret, "avcodec_open2(video)");
        }

        if (_audioStreamIndex >= 0)
        {
            AVStream* aStream = _formatCtx->streams[_audioStreamIndex];
            _audioTimeBase = aStream->time_base;

            AVCodec* aCodec = ffmpeg.avcodec_find_decoder(aStream->codecpar->codec_id);
            if (aCodec != null)
            {
                _audioCodecCtx = ffmpeg.avcodec_alloc_context3(aCodec);
                if (_audioCodecCtx == null)
                    throw new OutOfMemoryException("Failed to allocate audio AVCodecContext.");

                ret = ffmpeg.avcodec_parameters_to_context(_audioCodecCtx, aStream->codecpar);
                FFmpegLoader.ThrowIfError(ret, "avcodec_parameters_to_context(audio)");

                ret = ffmpeg.avcodec_open2(_audioCodecCtx, aCodec, null);
                FFmpegLoader.ThrowIfError(ret, "avcodec_open2(audio)");

                InitResampler();
            }
            else
            {
                _audioStreamIndex = -1;
            }
        }

        _videoRawFrame = ffmpeg.av_frame_alloc();
        _videoBestFrame = ffmpeg.av_frame_alloc();
        _videoPendingFrame = ffmpeg.av_frame_alloc();
        _audioRawFrame = ffmpeg.av_frame_alloc();
        _readPacket = ffmpeg.av_packet_alloc();

        if (_isStillImage && _videoStreamIndex >= 0)
        {
            // Decode the single image frame once and cache its BGRA pixels for unlimited reuse
            AVFrame* raw = DecodeNextRawVideoFrame();
            if (raw != null)
            {
                var tmp = new VideoFrame(_targetWidth, _targetHeight);
                ConvertFrameToBgra(raw, 0, tmp);
                _stillImageBgra = tmp.Data;
                ffmpeg.av_frame_unref(raw);
            }
        }
    }

    private void InitResampler()
    {
        if (_audioCodecCtx == null) return;

        AVChannelLayout outLayout = default;
        ffmpeg.av_channel_layout_default(&outLayout, _outChannels);

        AVChannelLayout inLayout = _audioCodecCtx->ch_layout;
        bool allocatedDefaultIn = false;
        if (inLayout.nb_channels <= 0 || inLayout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
        {
            // Preserve the actual channel count (e.g. mono AVI/ADPCM streams with unspecified layout)
            // instead of forcing stereo, which would read past mono frame buffers and cause loud clicks.
            int ch = inLayout.nb_channels > 0 ? inLayout.nb_channels : 2;
            inLayout = default;
            ffmpeg.av_channel_layout_default(&inLayout, ch);
            allocatedDefaultIn = true;
        }

        try
        {
            SwrContext* swr = null;
            int ret = ffmpeg.swr_alloc_set_opts2(
                &swr,
                &outLayout,
                AVSampleFormat.AV_SAMPLE_FMT_FLT,
                _outSampleRate,
                &inLayout,
                _audioCodecCtx->sample_fmt,
                _audioCodecCtx->sample_rate > 0 ? _audioCodecCtx->sample_rate : _outSampleRate,
                0,
                null);
            FFmpegLoader.ThrowIfError(ret, "swr_alloc_set_opts2");

            ret = ffmpeg.swr_init(swr);
            if (ret < 0)
            {
                ffmpeg.swr_free(&swr);
                FFmpegLoader.ThrowIfError(ret, "swr_init");
            }

            _swrCtx = swr;
        }
        finally
        {
            ffmpeg.av_channel_layout_uninit(&outLayout);
            if (allocatedDefaultIn)
            {
                ffmpeg.av_channel_layout_uninit(&inLayout);
            }
        }
    }

    /// <summary>
    /// Seeks to targetSourceFlicks, returning the video frame at or immediately preceding targetSourceFlicks.
    /// In FastPreview mode (used while actively dragging the scrub bar), lands rapidly on the nearest keyframe
    /// or within a tight 15 ms decode budget for instant feedback.
    /// In Exact mode, uses AVDISCARD_NONREF far from target and switches to exact decode near target.
    /// Supports instant cancellation via shouldAbort when a newer scrub target arrives.
    /// </summary>
    public VideoFrame? SeekToSourceTime(
        long targetSourceFlicks,
        VideoFramePool framePool,
        SeekMode mode = SeekMode.Exact,
        Func<bool>? shouldAbort = null)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (shouldAbort?.Invoke() == true)
                return null;

            if (targetSourceFlicks < 0) targetSourceFlicks = 0;

            if (_videoStreamIndex < 0)
            {
                SeekContainerOnly(targetSourceFlicks);
                return null;
            }

            if (_isStillImage)
            {
                _lastDecodedVideoPtsFlicks = targetSourceFlicks;
                return MakeStillImageFrame(targetSourceFlicks, framePool);
            }

            // Fast path: if stepping forward slightly (e.g. next frame or gentle forward scrub),
            // decode forward without resetting to the preceding keyframe.
            bool canStepForward =
                _lastDecodedVideoPtsFlicks != long.MinValue &&
                targetSourceFlicks > _lastDecodedVideoPtsFlicks &&
                (targetSourceFlicks - _lastDecodedVideoPtsFlicks) <= Flicks.FromSeconds(0.75) &&
                !_videoEof;

            if (canStepForward && _hasPendingVideoFrame)
            {
                long pendingPts = GetVideoFramePtsFlicks(_videoPendingFrame);
                if (targetSourceFlicks < pendingPts)
                {
                    canStepForward = false;
                }
            }

            if (!canStepForward)
            {
                SeekContainerOnly(targetSourceFlicks);
            }
            else
            {
                _audioTrimUntilFlicks = targetSourceFlicks;
                _audioNeedsTrim = true;
                ClearAudioResidual();
            }

            if (shouldAbort?.Invoke() == true)
                return null;

            // Decode video frames forward WITHOUT running sws_scale on intermediate skipped frames.
            bool hasBest = false;
            long bestPts = long.MinValue;
            long halfFrame = Math.Max(1, _defaultFrameDurationFlicks / 4);
            long nonRefCutoff = targetSourceFlicks - Flicks.FromMilliseconds(250);
            var fastBudgetSw = mode == SeekMode.FastPreview ? System.Diagnostics.Stopwatch.StartNew() : null;

            try
            {
                if (mode == SeekMode.Exact && !canStepForward && nonRefCutoff > 0 && _videoCodecCtx != null)
                {
                    _videoCodecCtx->skip_frame = AVDiscard.AVDISCARD_NONREF;
                }

                while (true)
                {
                    if (shouldAbort?.Invoke() == true)
                    {
                        ffmpeg.av_frame_unref(_videoBestFrame);
                        return null;
                    }

                    AVFrame* raw = DecodeNextRawVideoFrame();
                    if (raw == null)
                        break;

                    long pts = GetVideoFramePtsFlicks(raw);

                    // Restore full frame decode once we are close to the target timestamp
                    if (_videoCodecCtx != null && _videoCodecCtx->skip_frame != AVDiscard.AVDISCARD_DEFAULT && pts >= nonRefCutoff)
                    {
                        _videoCodecCtx->skip_frame = AVDiscard.AVDISCARD_DEFAULT;
                    }

                    if (pts <= targetSourceFlicks + halfFrame)
                    {
                        ffmpeg.av_frame_unref(_videoBestFrame);
                        ffmpeg.av_frame_move_ref(_videoBestFrame, raw);
                        hasBest = true;
                        bestPts = pts;

                        // Exact hit within tolerance
                        if (targetSourceFlicks - pts <= halfFrame)
                        {
                            break;
                        }

                        // During active scrub dragging, stop as soon as we have a frame and spent >= 15 ms
                        // so scrubbing stays silky smooth even on long-GOP 4K/HEVC/AV1 footage.
                        if (fastBudgetSw is not null && fastBudgetSw.ElapsedMilliseconds >= 15)
                        {
                            break;
                        }
                    }
                    else
                    {
                        if (!hasBest)
                        {
                            ffmpeg.av_frame_unref(_videoBestFrame);
                            ffmpeg.av_frame_move_ref(_videoBestFrame, raw);
                            hasBest = true;
                            bestPts = pts;
                        }
                        else
                        {
                            ffmpeg.av_frame_unref(_videoPendingFrame);
                            ffmpeg.av_frame_move_ref(_videoPendingFrame, raw);
                            _hasPendingVideoFrame = true;
                        }
                        break;
                    }
                }
            }
            finally
            {
                if (_videoCodecCtx != null)
                {
                    _videoCodecCtx->skip_frame = AVDiscard.AVDISCARD_DEFAULT;
                }
            }

            if (!hasBest || shouldAbort?.Invoke() == true)
            {
                ffmpeg.av_frame_unref(_videoBestFrame);
                return null;
            }

            _lastDecodedVideoPtsFlicks = bestPts;
            VideoFrame output = framePool.Rent();
            ConvertFrameToBgra(_videoBestFrame, bestPts, output);
            ffmpeg.av_frame_unref(_videoBestFrame);
            return output;
        }
    }

    private void SeekContainerOnly(long targetSourceFlicks)
    {
        ClearQueuesAndFlushCodecs();

        long absFlicks = targetSourceFlicks + _baseTimeFlicks;
        int ret;
        if (_videoStreamIndex >= 0 && _videoTimeBase.num > 0)
        {
            long streamTs = FlicksToStreamTs(absFlicks, _videoTimeBase);
            ret = ffmpeg.av_seek_frame(_formatCtx, _videoStreamIndex, streamTs, ffmpeg.AVSEEK_FLAG_BACKWARD);
        }
        else
        {
            long us = (long)((Int128)absFlicks * ffmpeg.AV_TIME_BASE / Flicks.PerSecond);
            ret = ffmpeg.av_seek_frame(_formatCtx, -1, us, ffmpeg.AVSEEK_FLAG_BACKWARD);
        }

        if (ret < 0)
        {
            // Fallback to container-level byte/time seek at 0 if stream seek failed
            long us = (long)((Int128)absFlicks * ffmpeg.AV_TIME_BASE / Flicks.PerSecond);
            ffmpeg.av_seek_frame(_formatCtx, -1, Math.Max(0, us), ffmpeg.AVSEEK_FLAG_BACKWARD);
        }

        _audioTrimUntilFlicks = targetSourceFlicks;
        _audioNeedsTrim = true;
        _audioPtsInitialized = false;
        _audioNextExpectedPtsFlicks = targetSourceFlicks;
        _lastDecodedVideoPtsFlicks = long.MinValue;
    }

    /// <summary>
    /// Decodes the next video frame in stream order. Returns null on EOF.
    /// </summary>
    public VideoFrame? DecodeNextVideoFrame(VideoFramePool framePool)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_videoStreamIndex < 0) return null;

            AVFrame* raw = DecodeNextRawVideoFrame();
            if (raw == null) return null;

            long pts = GetVideoFramePtsFlicks(raw);
            _lastDecodedVideoPtsFlicks = pts;

            VideoFrame output = framePool.Rent();
            ConvertFrameToBgra(raw, pts, output);
            ffmpeg.av_frame_unref(raw);
            return output;
        }
    }

    /// <summary>
    /// Skips decoding/scaling of video frames while advancing until the frame closest to targetSourceFlicks.
    /// Used during playback when video falls behind the audio clock (drops frames without scaling them!).
    /// </summary>
    public VideoFrame? DecodeVideoFrameCatchingUp(long targetSourceFlicks, VideoFramePool framePool, out int droppedCount)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            droppedCount = 0;
            if (_videoStreamIndex < 0) return null;

            if (_isStillImage)
            {
                long nextPts = _lastDecodedVideoPtsFlicks == long.MinValue
                    ? Math.Max(0, targetSourceFlicks)
                    : Math.Max(targetSourceFlicks, _lastDecodedVideoPtsFlicks + _defaultFrameDurationFlicks);
                _lastDecodedVideoPtsFlicks = nextPts;
                return MakeStillImageFrame(nextPts, framePool);
            }

            AVFrame* raw = DecodeNextRawVideoFrame();
            if (raw == null) return null;

            long pts = GetVideoFramePtsFlicks(raw);

            // If this frame is already noticeably behind the audio clock (> 1 frame or 28 ms late), drop and keep decoding
            long maxLag = Math.Min(_defaultFrameDurationFlicks, Flicks.FromMilliseconds(28));
            long dropThreshold = targetSourceFlicks - maxLag;
            while (pts < dropThreshold)
            {
                ffmpeg.av_frame_unref(_videoBestFrame);
                ffmpeg.av_frame_move_ref(_videoBestFrame, raw);

                AVFrame* next = DecodeNextRawVideoFrame();
                if (next == null)
                {
                    // Reached EOF; show the last valid frame we had
                    _lastDecodedVideoPtsFlicks = pts;
                    VideoFrame lastOut = framePool.Rent();
                    ConvertFrameToBgra(_videoBestFrame, pts, lastOut);
                    ffmpeg.av_frame_unref(_videoBestFrame);
                    return lastOut;
                }

                droppedCount++;
                raw = next;
                pts = GetVideoFramePtsFlicks(raw);
            }

            ffmpeg.av_frame_unref(_videoBestFrame);
            _lastDecodedVideoPtsFlicks = pts;
            VideoFrame output = framePool.Rent();
            ConvertFrameToBgra(raw, pts, output);
            ffmpeg.av_frame_unref(raw);
            return output;
        }
    }

    /// <summary>
    /// Reads up to requestedFrames (stereo frame pairs, NOT float count) of 48 kHz interleaved float audio.
    /// Returns the number of audio frames read (0 on EOF or if clip has no audio).
    /// </summary>
    public int ReadAudioFrames(float[] destInterleaved, int destFloatOffset, int requestedAudioFrames, out long startPtsFlicks)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            startPtsFlicks = _audioNextExpectedPtsFlicks;

            if (_audioStreamIndex < 0 || _audioCodecCtx == null || _swrCtx == null)
                return 0;

            int framesCopied = 0;
            bool capturedStartPts = false;

            while (framesCopied < requestedAudioFrames)
            {
                if (_audioResidualCount > 0)
                {
                    if (!capturedStartPts)
                    {
                        startPtsFlicks = _audioResidualStartPtsFlicks;
                        capturedStartPts = true;
                    }

                    int availableFrames = _audioResidualCount / _outChannels;
                    int toCopyFrames = Math.Min(availableFrames, requestedAudioFrames - framesCopied);
                    int toCopyFloats = toCopyFrames * _outChannels;

                    Array.Copy(_audioResidual, _audioResidualOffset, destInterleaved, destFloatOffset + framesCopied * _outChannels, toCopyFloats);
                    _audioResidualOffset += toCopyFloats;
                    _audioResidualCount -= toCopyFloats;
                    _audioResidualStartPtsFlicks += Flicks.FromAudioSamples(toCopyFrames, _outSampleRate);
                    framesCopied += toCopyFrames;

                    if (_audioResidualCount == 0)
                    {
                        _audioResidualOffset = 0;
                    }
                    continue;
                }

                if (!DecodeNextAudioPacketToResidual())
                {
                    break;
                }
            }

            if (framesCopied > 0)
            {
                _audioNextExpectedPtsFlicks = startPtsFlicks + Flicks.FromAudioSamples(framesCopied, _outSampleRate);
            }

            return framesCopied;
        }
    }

    private AVFrame* DecodeNextRawVideoFrame()
    {
        if (_hasPendingVideoFrame)
        {
            _hasPendingVideoFrame = false;
            ffmpeg.av_frame_unref(_videoRawFrame);
            ffmpeg.av_frame_move_ref(_videoRawFrame, _videoPendingFrame);
            return _videoRawFrame;
        }

        if (_videoEof || _videoCodecCtx == null)
            return null;

        while (true)
        {
            int ret = ffmpeg.avcodec_receive_frame(_videoCodecCtx, _videoRawFrame);
            if (ret == 0)
                return _videoRawFrame;

            if (ret == ffmpeg.AVERROR_EOF)
            {
                _videoEof = true;
                return null;
            }

            if (ret != ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                // Transient decode error on damaged packet; try next packet
                if (_videoFlushSent)
                {
                    _videoEof = true;
                    return null;
                }
            }

            AVPacket* pkt = DequeuePacket(_videoPackets, isVideo: true);
            if (pkt == null)
            {
                if (!_videoFlushSent)
                {
                    ffmpeg.avcodec_send_packet(_videoCodecCtx, null);
                    _videoFlushSent = true;
                    continue;
                }
                _videoEof = true;
                return null;
            }

            int sendRet = ffmpeg.avcodec_send_packet(_videoCodecCtx, pkt);
            ffmpeg.av_packet_free(&pkt);
            if (sendRet < 0 && sendRet != ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                // Skip invalid packet and keep decoding
                continue;
            }
        }
    }

    private bool DecodeNextAudioPacketToResidual()
    {
        if (_audioEof || _audioCodecCtx == null || _swrCtx == null)
            return false;

        while (true)
        {
            int ret = ffmpeg.avcodec_receive_frame(_audioCodecCtx, _audioRawFrame);
            if (ret == 0)
            {
                int convertedFrames = ResampleFrameToResidual(_audioRawFrame);
                ffmpeg.av_frame_unref(_audioRawFrame);
                if (convertedFrames > 0)
                    return true;
                continue;
            }

            if (ret == ffmpeg.AVERROR_EOF)
            {
                _audioEof = true;
                return false;
            }

            if (ret != ffmpeg.AVERROR(ffmpeg.EAGAIN) && _audioFlushSent)
            {
                _audioEof = true;
                return false;
            }

            AVPacket* pkt = DequeuePacket(_audioPackets, isVideo: false);
            if (pkt == null)
            {
                if (!_audioFlushSent)
                {
                    ffmpeg.avcodec_send_packet(_audioCodecCtx, null);
                    _audioFlushSent = true;
                    continue;
                }
                _audioEof = true;
                return false;
            }

            int sendRet = ffmpeg.avcodec_send_packet(_audioCodecCtx, pkt);
            ffmpeg.av_packet_free(&pkt);
            if (sendRet < 0 && sendRet != ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                continue;
            }
        }
    }

    private int ResampleFrameToResidual(AVFrame* frame)
    {
        long pts = frame->best_effort_timestamp;
        if (pts == ffmpeg.AV_NOPTS_VALUE) pts = frame->pts;

        long framePtsFlicks;
        if (pts != ffmpeg.AV_NOPTS_VALUE && _audioTimeBase.den > 0)
        {
            framePtsFlicks = Flicks.FromRational(pts, _audioTimeBase.num, _audioTimeBase.den) - _baseTimeFlicks;
        }
        else
        {
            framePtsFlicks = _audioPtsInitialized ? _audioNextExpectedPtsFlicks : 0;
        }

        int inSampleRate = frame->sample_rate > 0 ? frame->sample_rate : _audioCodecCtx->sample_rate;
        if (inSampleRate <= 0) inSampleRate = _outSampleRate;

        long delay = ffmpeg.swr_get_delay(_swrCtx, inSampleRate);
        int maxOutSamples = (int)ffmpeg.av_rescale_rnd(
            delay + frame->nb_samples,
            _outSampleRate,
            inSampleRate,
            AVRounding.AV_ROUND_UP);

        int neededFloats = maxOutSamples * _outChannels;
        if (_audioResidual.Length < neededFloats)
        {
            _audioResidual = new float[Math.Max(neededFloats, _audioResidual.Length * 2)];
        }

        int convertedSamples;
        fixed (float* outPtr = _audioResidual)
        {
            byte* outBytePtr = (byte*)outPtr;
            convertedSamples = ffmpeg.swr_convert(
                _swrCtx,
                &outBytePtr,
                maxOutSamples,
                frame->extended_data,
                frame->nb_samples);
        }

        if (convertedSamples <= 0)
            return 0;

        int totalFloats = convertedSamples * _outChannels;
        int startFrameOffset = 0;

        // Trim any decoded audio samples strictly before the seek target
        if (_audioNeedsTrim)
        {
            long frameEndFlicks = framePtsFlicks + Flicks.FromAudioSamples(convertedSamples, _outSampleRate);
            if (frameEndFlicks <= _audioTrimUntilFlicks)
            {
                return 0;
            }

            if (framePtsFlicks < _audioTrimUntilFlicks)
            {
                long skipFlicks = _audioTrimUntilFlicks - framePtsFlicks;
                startFrameOffset = (int)Math.Clamp(Flicks.ToAudioSamples(skipFlicks, _outSampleRate), 0, convertedSamples);
                framePtsFlicks += Flicks.FromAudioSamples(startFrameOffset, _outSampleRate);
            }

            _audioNeedsTrim = false;
        }

        int remainingFrames = convertedSamples - startFrameOffset;
        if (remainingFrames <= 0)
            return 0;

        _audioResidualOffset = startFrameOffset * _outChannels;
        _audioResidualCount = remainingFrames * _outChannels;
        _audioResidualStartPtsFlicks = framePtsFlicks;
        _audioPtsInitialized = true;

        return remainingFrames;
    }

    private AVPacket* DequeuePacket(Queue<IntPtr> targetQueue, bool isVideo)
    {
        while (targetQueue.Count == 0)
        {
            if (_demuxEof)
                return null;

            // Read packets from container until we find one for the requested stream or hit EOF
            int ret = ffmpeg.av_read_frame(_formatCtx, _readPacket);
            if (ret < 0)
            {
                _demuxEof = true;
                return null;
            }

            int streamIdx = _readPacket->stream_index;
            if (streamIdx == _videoStreamIndex)
            {
                if (_videoPackets.Count < MaxQueuedPacketsPerStream || isVideo)
                {
                    AVPacket* clone = ffmpeg.av_packet_alloc();
                    ffmpeg.av_packet_move_ref(clone, _readPacket);
                    _videoPackets.Enqueue((IntPtr)clone);
                }
                else
                {
                    ffmpeg.av_packet_unref(_readPacket);
                }
            }
            else if (streamIdx == _audioStreamIndex)
            {
                if (_audioPackets.Count < MaxQueuedPacketsPerStream || !isVideo)
                {
                    AVPacket* clone = ffmpeg.av_packet_alloc();
                    ffmpeg.av_packet_move_ref(clone, _readPacket);
                    _audioPackets.Enqueue((IntPtr)clone);
                }
                else
                {
                    ffmpeg.av_packet_unref(_readPacket);
                }
            }
            else
            {
                ffmpeg.av_packet_unref(_readPacket);
            }
        }

        return (AVPacket*)targetQueue.Dequeue();
    }

    private long GetVideoFramePtsFlicks(AVFrame* frame)
    {
        long pts = frame->best_effort_timestamp;
        if (pts == ffmpeg.AV_NOPTS_VALUE) pts = frame->pts;

        if (pts != ffmpeg.AV_NOPTS_VALUE && _videoTimeBase.den > 0)
        {
            return Math.Max(0, Flicks.FromRational(pts, _videoTimeBase.num, _videoTimeBase.den) - _baseTimeFlicks);
        }

        if (_lastDecodedVideoPtsFlicks != long.MinValue)
            return _lastDecodedVideoPtsFlicks + _defaultFrameDurationFlicks;

        return 0;
    }

    private VideoFrame MakeStillImageFrame(long ptsFlicks, VideoFramePool framePool)
    {
        VideoFrame f = framePool.Rent();
        if (_stillImageBgra is not null && _stillImageBgra.Length == f.Data.Length)
        {
            Buffer.BlockCopy(_stillImageBgra, 0, f.Data, 0, _stillImageBgra.Length);
        }
        else
        {
            f.ClearBlack();
        }
        f.PtsFlicks = ptsFlicks;
        f.DurationFlicks = _defaultFrameDurationFlicks;
        return f;
    }

    private void ConvertFrameToBgra(AVFrame* srcFrame, long ptsFlicks, VideoFrame dst)
    {
        int srcW = srcFrame->width;
        int srcH = srcFrame->height;
        AVPixelFormat srcFmt = NormalizePixelFormat((AVPixelFormat)srcFrame->format);

        bool swapAxes = _rotationDegrees is 90 or 270;
        int displaySrcW = swapAxes ? srcH : srcW;
        int displaySrcH = swapAxes ? srcW : srcH;

        ComputeLayoutRect(displaySrcW, displaySrcH, _targetWidth, _targetHeight, _fillAndCrop,
            out int dstX, out int dstY, out int dstW, out int dstH);

        // Pre-rotation scale target dimensions
        int scaleW = swapAxes ? dstH : dstW;
        int scaleH = swapAxes ? dstW : dstH;

        EnsureSwsContext(srcW, srcH, srcFmt, scaleW, scaleH);

        // Fill black background if letterboxed/pillarboxed
        if (dstX > 0 || dstY > 0 || dstW < _targetWidth || dstH < _targetHeight)
        {
            dst.ClearBlack();
        }

        bool needsScratch = _rotationDegrees != 0 || dstW > _targetWidth || dstH > _targetHeight;

        if (!needsScratch)
        {
            fixed (byte* dstBase = dst.Data)
            {
                byte* dstPtr = dstBase + dstY * dst.Stride + dstX * 4;
                byte*[] dstData = [dstPtr, null, null, null];
                int[] dstLinesize = [dst.Stride, 0, 0, 0];

                ffmpeg.sws_scale(
                    _swsCtx,
                    srcFrame->data,
                    srcFrame->linesize,
                    0,
                    srcH,
                    dstData,
                    dstLinesize);
            }
        }
        else
        {
            int scratchStride = scaleW * 4;
            int scratchBytes = scratchStride * scaleH;
            if (_rotationScratch is null || _rotationScratch.Length < scratchBytes)
            {
                _rotationScratch = new byte[scratchBytes];
            }

            fixed (byte* scratchPtr = _rotationScratch)
            fixed (byte* dstBase = dst.Data)
            {
                byte*[] tmpData = [scratchPtr, null, null, null];
                int[] tmpLinesize = [scratchStride, 0, 0, 0];

                ffmpeg.sws_scale(
                    _swsCtx,
                    srcFrame->data,
                    srcFrame->linesize,
                    0,
                    srcH,
                    tmpData,
                    tmpLinesize);

                RotateBgraIntoCanvas(
                    (uint*)scratchPtr, scaleW, scaleH,
                    (uint*)dstBase, _targetWidth, _targetHeight,
                    dstX, dstY, _rotationDegrees);
            }
        }

        // Convert HDR (PQ / HLG) to perceptual SDR so phone HDR footage is not washed out
        AVColorTransferCharacteristic trc = srcFrame->color_trc;
        if (trc == AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084 || (_isHdrStream && trc == AVColorTransferCharacteristic.AVCOL_TRC_UNSPECIFIED))
        {
            ApplyToneMapLut(dst.Data, PqToSdrLut);
        }
        else if (trc == AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67)
        {
            ApplyToneMapLut(dst.Data, HlgToSdrLut);
        }

        dst.PtsFlicks = ptsFlicks;
        long dur = srcFrame->duration > 0 && _videoTimeBase.den > 0
            ? Flicks.FromRational(srcFrame->duration, _videoTimeBase.num, _videoTimeBase.den)
            : _defaultFrameDurationFlicks;
        dst.DurationFlicks = dur > 0 ? dur : _defaultFrameDurationFlicks;
    }

    private static void ApplyToneMapLut(byte[] bgra, byte[] lut)
    {
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = lut[bgra[i]];
            bgra[i + 1] = lut[bgra[i + 1]];
            bgra[i + 2] = lut[bgra[i + 2]];
        }
    }

    private static byte[] BuildPqToSdrLut()
    {
        // ST 2084 PQ EOTF -> Reinhard tone mapping (peak ~1000 nits -> 100 nits SDR) -> sRGB OETF
        const double m1 = 2610.0 / 16384.0;
        const double m2 = 2523.0 / 4096.0 * 128.0;
        const double c1 = 3424.0 / 4096.0;
        const double c2 = 2413.0 / 4096.0 * 32.0;
        const double c3 = 2392.0 / 4096.0 * 32.0;

        byte[] lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            double v = i / 255.0;
            double vp = Math.Pow(v, 1.0 / m2);
            double num = Math.Max(vp - c1, 0.0);
            double den = Math.Max(c2 - c3 * vp, 1e-9);
            double linearNits = Math.Pow(num / den, 1.0 / m1) * 10000.0;
            // Scale to SDR reference white (~203 nits) and Reinhard compress highlights
            double hdr = linearNits / 203.0;
            double mapped = hdr / (1.0 + hdr * 0.65);
            double srgb = mapped <= 0.0031308
                ? 12.92 * mapped
                : 1.055 * Math.Pow(Math.Clamp(mapped, 0.0, 1.0), 1.0 / 2.4) - 0.055;
            lut[i] = (byte)Math.Clamp((int)Math.Round(srgb * 255.0), 0, 255);
        }
        return lut;
    }

    private static byte[] BuildHlgToSdrLut()
    {
        // ARIB STD-B67 HLG -> gamma lift -> Reinhard highlight roll-off -> sRGB
        const double a = 0.17883277;
        const double b = 1.0 - 4.0 * a;
        double c = 0.5 - a * Math.Log(4.0 * a);

        byte[] lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            double e = i / 255.0;
            double lin = e <= 0.5 ? (e * e) / 3.0 : (Math.Exp((e - c) / a) + b) / 12.0;
            double scaled = lin * 2.2;
            double mapped = scaled / (1.0 + scaled * 0.45);
            double srgb = mapped <= 0.0031308
                ? 12.92 * mapped
                : 1.055 * Math.Pow(Math.Clamp(mapped, 0.0, 1.0), 1.0 / 2.4) - 0.055;
            lut[i] = (byte)Math.Clamp((int)Math.Round(srgb * 255.0), 0, 255);
        }
        return lut;
    }

    private static void RotateBgraIntoCanvas(
        uint* src, int srcW, int srcH,
        uint* dst, int canvasW, int canvasH,
        int dstX, int dstY, int rotationDegrees)
    {
        for (int y = 0; y < srcH; y++)
        {
            uint* srcRow = src + y * srcW;
            for (int x = 0; x < srcW; x++)
            {
                int rx, ry;
                switch (rotationDegrees)
                {
                    case 90:
                        rx = (srcH - 1 - y) + dstX;
                        ry = x + dstY;
                        break;
                    case 180:
                        rx = (srcW - 1 - x) + dstX;
                        ry = (srcH - 1 - y) + dstY;
                        break;
                    case 270:
                        rx = y + dstX;
                        ry = (srcW - 1 - x) + dstY;
                        break;
                    default:
                        rx = x + dstX;
                        ry = y + dstY;
                        break;
                }

                if ((uint)rx < (uint)canvasW && (uint)ry < (uint)canvasH)
                {
                    dst[ry * canvasW + rx] = srcRow[x];
                }
            }
        }
    }

    private static void ComputeLayoutRect(
        int srcW, int srcH, int canvasW, int canvasH, bool fillAndCrop,
        out int dstX, out int dstY, out int dstW, out int dstH)
    {
        if (srcW <= 0 || srcH <= 0)
        {
            dstX = 0; dstY = 0; dstW = canvasW; dstH = canvasH;
            return;
        }

        double scaleX = (double)canvasW / srcW;
        double scaleY = (double)canvasH / srcH;
        double scale = fillAndCrop ? Math.Max(scaleX, scaleY) : Math.Min(scaleX, scaleY);

        dstW = Math.Max(1, (int)Math.Round(srcW * scale));
        dstH = Math.Max(1, (int)Math.Round(srcH * scale));
        if (!fillAndCrop)
        {
            dstW = Math.Min(dstW, canvasW);
            dstH = Math.Min(dstH, canvasH);
        }
        dstX = (canvasW - dstW) / 2;
        dstY = (canvasH - dstH) / 2;
    }

    private void EnsureSwsContext(int srcW, int srcH, AVPixelFormat srcFmt, int dstW, int dstH)
    {
        if (_swsCtx != null &&
            _swsSrcW == srcW && _swsSrcH == srcH && _swsSrcFmt == srcFmt &&
            _swsDstW == dstW && _swsDstH == dstH)
        {
            return;
        }

        if (_swsCtx != null)
        {
            ffmpeg.sws_freeContext(_swsCtx);
            _swsCtx = null;
        }

        _swsCtx = ffmpeg.sws_getContext(
            srcW, srcH, srcFmt,
            dstW, dstH, AVPixelFormat.AV_PIX_FMT_BGRA,
            (int)SwsFlags.SWS_BILINEAR,
            null, null, null);

        if (_swsCtx == null)
            throw new InvalidOperationException($"Failed to initialize SwsContext ({srcW}x{srcH} {srcFmt} -> {dstW}x{dstH} BGRA).");

        _swsSrcW = srcW;
        _swsSrcH = srcH;
        _swsSrcFmt = srcFmt;
        _swsDstW = dstW;
        _swsDstH = dstH;
    }

    private static AVPixelFormat NormalizePixelFormat(AVPixelFormat fmt) => fmt switch
    {
        AVPixelFormat.AV_PIX_FMT_YUVJ420P => AVPixelFormat.AV_PIX_FMT_YUV420P,
        AVPixelFormat.AV_PIX_FMT_YUVJ422P => AVPixelFormat.AV_PIX_FMT_YUV422P,
        AVPixelFormat.AV_PIX_FMT_YUVJ444P => AVPixelFormat.AV_PIX_FMT_YUV444P,
        AVPixelFormat.AV_PIX_FMT_YUVJ440P => AVPixelFormat.AV_PIX_FMT_YUV440P,
        _ => fmt
    };

    private static long FlicksToStreamTs(long flicks, AVRational timeBase)
    {
        Int128 num = (Int128)flicks * timeBase.den;
        Int128 den = (Int128)Flicks.PerSecond * timeBase.num;
        return (long)(num / den);
    }

    private void ClearAudioResidual()
    {
        _audioResidualOffset = 0;
        _audioResidualCount = 0;
    }

    private void ClearQueuesAndFlushCodecs()
    {
        while (_videoPackets.Count > 0)
        {
            AVPacket* pkt = (AVPacket*)_videoPackets.Dequeue();
            ffmpeg.av_packet_free(&pkt);
        }
        while (_audioPackets.Count > 0)
        {
            AVPacket* pkt = (AVPacket*)_audioPackets.Dequeue();
            ffmpeg.av_packet_free(&pkt);
        }

        if (_videoCodecCtx != null) ffmpeg.avcodec_flush_buffers(_videoCodecCtx);
        if (_audioCodecCtx != null) ffmpeg.avcodec_flush_buffers(_audioCodecCtx);

        // Drain any buffered samples inside SwrContext on seek
        if (_swrCtx != null)
        {
            ffmpeg.swr_init(_swrCtx);
        }

        ffmpeg.av_frame_unref(_videoPendingFrame);
        _hasPendingVideoFrame = false;
        ClearAudioResidual();

        _demuxEof = false;
        _videoEof = false;
        _audioEof = false;
        _videoFlushSent = false;
        _audioFlushSent = false;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;

            ClearQueuesAndFlushCodecs();

            if (_swsCtx != null) { ffmpeg.sws_freeContext(_swsCtx); _swsCtx = null; }
            if (_swrCtx != null) { fixed (SwrContext** p = &_swrCtx) ffmpeg.swr_free(p); }
            if (_videoRawFrame != null) { fixed (AVFrame** p = &_videoRawFrame) ffmpeg.av_frame_free(p); }
            if (_videoBestFrame != null) { fixed (AVFrame** p = &_videoBestFrame) ffmpeg.av_frame_free(p); }
            if (_videoPendingFrame != null) { fixed (AVFrame** p = &_videoPendingFrame) ffmpeg.av_frame_free(p); }
            if (_audioRawFrame != null) { fixed (AVFrame** p = &_audioRawFrame) ffmpeg.av_frame_free(p); }
            if (_readPacket != null) { fixed (AVPacket** p = &_readPacket) ffmpeg.av_packet_free(p); }
            if (_videoCodecCtx != null) { fixed (AVCodecContext** p = &_videoCodecCtx) ffmpeg.avcodec_free_context(p); }
            if (_audioCodecCtx != null) { fixed (AVCodecContext** p = &_audioCodecCtx) ffmpeg.avcodec_free_context(p); }
            if (_formatCtx != null) { fixed (AVFormatContext** p = &_formatCtx) ffmpeg.avformat_close_input(p); }
        }
    }
}
