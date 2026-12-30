using System.Diagnostics;
using System.Runtime.InteropServices;
using MovieEditor.Core;
using MovieEditor.Media;
using NAudio.Wave;

namespace MovieEditor.Rendering;

public readonly record struct FramePresentedEventArgs(
    VideoFrame Frame,
    long TimelineTimeFlicks,
    double AvSyncErrorMs,
    double SeekLatencyMs,
    int DroppedFramesDelta,
    bool CrossedCut);

/// <summary>
/// Audio-clock-driven preview playback engine with:
/// - NAudio WASAPI shared-mode audio initialized & owned strictly on an MTA thread (so WPF's STA thread never stalls WASAPI!)
/// - Automatic sample-rate adaptation if the Windows audio endpoint MixFormat differs from 48 kHz
/// - Background ring buffer so audio never stutters across cuts
/// - Video thread synced to the audio master clock, dropping late frames if behind
/// - Cancellable two-stage scrubbing (instant FastPreview while dragging, automatic Exact frame on settle/release)
/// </summary>
public sealed class PlaybackEngine : IDisposable
{
    private readonly TimelineRenderer _renderer;
    private readonly bool _useHardwareAudio;
    private readonly object _stateLock = new();

    private volatile bool _isPlaying;
    private volatile bool _disposed;

    private long _positionFlicks;
    private long _playStartFlicks;

    // Audio pump thread owns WasapiOut completely in MTA!
    private AudioRingBufferProvider? _audioProvider;
    private Thread? _audioPumpThread;
    private CancellationTokenSource? _playbackCts;
    private Thread? _videoThread;
    private bool _highResTimerActive;

    // Master audio clock state (updated by MTA audio thread, read by video/UI threads)
    private readonly object _clockLock = new();
    private long _lastHardwarePosBytes;
    private long _lastHardwareClockFlicks;
    private long _lastHardwareStopwatchTicks;
    private long _hardwareClockStartStopwatchTicks;
    private bool _hardwareClockEverAdvanced;
    private bool _hardwareClockFailedOver;
    private readonly Stopwatch _clockStopwatch = new();

    // Paused latest-wins cancellable scrub worker (FastPreview during drag -> Exact refinement on settle/release)
    private readonly AutoResetEvent _scrubEvent = new(false);
    private readonly Thread _scrubThread;
    private long _pendingSeekTargetFlicks;
    private int _pendingSeekMode; // 0 = Exact, 1 = FastPreview
    private int _pendingSeekFlag;
    private int _seekGeneration;
    private long _pendingRefineTargetFlicks;
    private int _pendingRefineFlag;
    private long _lastFastPreviewTimestampTicks;
    private Clip? _pendingSlipClip;
    private long _pendingSlipSourceStart;
    private int _pendingSlipFlag;

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uMilliseconds);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uMilliseconds);

    // Live diagnostics
    public double LastAvSyncErrorMs { get; private set; }
    public double MaxAbsAvSyncErrorMs { get; private set; }
    public double LastSeekLatencyMs { get; private set; }
    public int TotalDroppedFrames { get; private set; }
    public bool UsingHardwareAudio { get; private set; }
    public string AudioDeviceInfo { get; private set; } = "Not started";

    public bool IsPlaying => _isPlaying;
    public long CurrentTimeFlicks => _isPlaying ? GetPlaybackClockFlicks() : Interlocked.Read(ref _positionFlicks);
    public TimelineRenderer Renderer => _renderer;

    /// <summary>
    /// Raised on a background thread when a new video frame should be displayed.
    /// Subscribers MUST copy pixels synchronously during the handler (frame is returned to pool after handler exits).
    /// </summary>
    public event Action<FramePresentedEventArgs>? FramePresented;

    public event Action<bool>? PlaybackStateChanged;

    public PlaybackEngine(TimelineRenderer renderer, bool useHardwareAudio = true)
    {
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _useHardwareAudio = useHardwareAudio;

        _scrubThread = new Thread(ScrubWorkerLoop)
        {
            IsBackground = true,
            Name = "MovieEditor.ScrubWorker"
        };
        _scrubThread.Start();
    }

    public void Play()
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isPlaying) return;

            long total = _renderer.Project.GetTotalDuration();
            if (total <= 0) return;

            long startPos = Interlocked.Read(ref _positionFlicks);
            if (startPos >= total - _renderer.Project.FrameRate.FlicksPerFrame)
            {
                startPos = 0;
                Interlocked.Exchange(ref _positionFlicks, 0);
            }

            // Cancel any pending paused scrub before taking over playback
            Interlocked.Increment(ref _seekGeneration);
            Interlocked.Exchange(ref _pendingSeekFlag, 0);
            Interlocked.Exchange(ref _pendingRefineFlag, 0);

            _playStartFlicks = startPos;
            MaxAbsAvSyncErrorMs = 0;
            TotalDroppedFrames = 0;

            // Prepare video + audio decoders and start next-clip pre-roll BEFORE audio starts
            VideoFrame? initialFrame = _renderer.PreparePlaybackAt(startPos);
            if (initialFrame is not null)
            {
                RaiseFramePresented(initialFrame, startPos, 0, 0, 0, false);
            }

            _playbackCts = new CancellationTokenSource();
            CancellationToken ct = _playbackCts.Token;

            int sampleRate = _renderer.Project.AudioSampleRate;
            int channels = _renderer.Project.AudioChannels;

            // 350 ms ring buffer so WASAPI callback never starves even across cuts
            _audioProvider = new AudioRingBufferProvider(sampleRate, channels, bufferMilliseconds: 350);
            PreFillAudioRingBuffer(_audioProvider, targetMilliseconds: 180);

            if (!_highResTimerActive && OperatingSystem.IsWindows())
            {
                timeBeginPeriod(1);
                _highResTimerActive = true;
            }

            lock (_clockLock)
            {
                _lastHardwarePosBytes = 0;
                _lastHardwareClockFlicks = _playStartFlicks;
                _hardwareClockEverAdvanced = false;
                _hardwareClockFailedOver = false;
                _clockStopwatch.Restart();
                _lastHardwareStopwatchTicks = _clockStopwatch.ElapsedTicks;
                _hardwareClockStartStopwatchTicks = _lastHardwareStopwatchTicks;
            }

            _isPlaying = true;
            UsingHardwareAudio = false;

            ManualResetEventSlim? audioReady = new(false);
            _audioPumpThread = new Thread(() => AudioPumpAndOutputLoop(_audioProvider, audioReady, ct))
            {
                IsBackground = true,
                Name = "MovieEditor.AudioMtaHost",
                Priority = ThreadPriority.AboveNormal
            };
            if (OperatingSystem.IsWindows())
            {
                _audioPumpThread.SetApartmentState(ApartmentState.MTA);
            }
            _audioPumpThread.Start();

            // Wait briefly for the audio device on the MTA thread to finish Init + Play so the clock starts synced with sound
            audioReady.Wait(1500, ct);
            audioReady.Dispose();

            lock (_clockLock)
            {
                _clockStopwatch.Restart();
                _lastHardwareStopwatchTicks = _clockStopwatch.ElapsedTicks;
                _hardwareClockStartStopwatchTicks = _lastHardwareStopwatchTicks;
            }

            _videoThread = new Thread(() => VideoPlaybackLoop(ct))
            {
                IsBackground = true,
                Name = "MovieEditor.VideoPlayback"
            };
            _videoThread.Start();
        }

        PlaybackStateChanged?.Invoke(true);
    }

    public void Pause()
    {
        bool wasPlaying;
        lock (_stateLock)
        {
            wasPlaying = _isPlaying;
            if (!wasPlaying) return;

            long stopPos = GetPlaybackClockFlicks();
            long total = _renderer.Project.GetTotalDuration();
            Interlocked.Exchange(ref _positionFlicks, Math.Clamp(stopPos, 0, Math.Max(0, total)));

            StopPlaybackLocked();
        }

        if (wasPlaying)
        {
            PlaybackStateChanged?.Invoke(false);
        }
    }

    public void TogglePlayPause()
    {
        if (_isPlaying) Pause();
        else Play();
    }

    /// <summary>
    /// Renders a live side-by-side Slip Edit preview (new first frame + new last frame with source times)
    /// on the cancellable background scrub worker so slipping is never guesswork.
    /// </summary>
    public void PreviewSlip(Clip clip, long proposedSourceStart)
    {
        if (_isPlaying) Pause();

        Volatile.Write(ref _pendingSlipClip, clip);
        Interlocked.Exchange(ref _pendingSlipSourceStart, proposedSourceStart);
        Interlocked.Increment(ref _seekGeneration);
        Interlocked.Exchange(ref _pendingSeekFlag, 0);
        Interlocked.Exchange(ref _pendingRefineFlag, 0);
        Interlocked.Exchange(ref _pendingSlipFlag, 1);
        _scrubEvent.Set();
    }

    /// <summary>
    /// Fast cancellable scrub used while actively dragging the slider or timeline playhead.
    /// Shows an immediate FastPreview frame (keyframe / 15 ms budget) and automatically refines
    /// to the exact frame once dragging pauses for ~90 ms.
    /// </summary>
    public void Scrub(long targetTimelineFlicks)
    {
        long total = _renderer.Project.GetTotalDuration();
        long clamped = Math.Clamp(targetTimelineFlicks, 0, Math.Max(0, total));

        if (_isPlaying) Pause();

        Interlocked.Exchange(ref _positionFlicks, clamped);
        Interlocked.Exchange(ref _pendingSeekTargetFlicks, clamped);
        Interlocked.Exchange(ref _pendingSeekMode, (int)SeekMode.FastPreview);
        Interlocked.Increment(ref _seekGeneration);
        Interlocked.Exchange(ref _pendingSeekFlag, 1);
        _scrubEvent.Set();
    }

    /// <summary>
    /// Exact cancellable seek (used on mouse-up, single clicks, frame stepping, or seeking during playback).
    /// </summary>
    public void Seek(long targetTimelineFlicks)
    {
        long total = _renderer.Project.GetTotalDuration();
        long clamped = Math.Clamp(targetTimelineFlicks, 0, Math.Max(0, total));

        bool wasPlaying = _isPlaying;
        if (wasPlaying)
        {
            Pause();
            Interlocked.Exchange(ref _positionFlicks, clamped);
            Play();
            return;
        }

        Interlocked.Exchange(ref _positionFlicks, clamped);
        Interlocked.Exchange(ref _pendingSeekTargetFlicks, clamped);
        Interlocked.Exchange(ref _pendingSeekMode, (int)SeekMode.Exact);
        Interlocked.Exchange(ref _pendingRefineFlag, 0);
        Interlocked.Increment(ref _seekGeneration);
        Interlocked.Exchange(ref _pendingSeekFlag, 1);
        _scrubEvent.Set();
    }

    /// <summary>
    /// Synchronous exact seek used for deterministic tests or initial frame display.
    /// </summary>
    public double SeekSync(long targetTimelineFlicks)
    {
        if (_isPlaying) Pause();

        long total = _renderer.Project.GetTotalDuration();
        long clamped = Math.Clamp(targetTimelineFlicks, 0, Math.Max(0, total));
        Interlocked.Exchange(ref _positionFlicks, clamped);
        Interlocked.Increment(ref _seekGeneration);
        Interlocked.Exchange(ref _pendingSeekFlag, 0);
        Interlocked.Exchange(ref _pendingRefineFlag, 0);

        var sw = Stopwatch.StartNew();
        VideoFrame? frame = _renderer.RenderVideoFrameAt(clamped, SeekMode.Exact);
        sw.Stop();

        LastSeekLatencyMs = sw.Elapsed.TotalMilliseconds;
        if (frame is not null)
        {
            RaiseFramePresented(frame, clamped, 0, LastSeekLatencyMs, 0, false);
        }
        return LastSeekLatencyMs;
    }

    public void StepFrame(int deltaFrames)
    {
        if (_isPlaying) Pause();

        FrameRate rate = _renderer.Project.FrameRate;
        long current = Interlocked.Read(ref _positionFlicks);
        long currentFrame = rate.FlicksToFrameIndex(current);
        long nextFrame = Math.Max(0, currentFrame + deltaFrames);
        long target = rate.FrameToFlicks(nextFrame);
        Seek(target);
    }

    public void JumpToStart() => Seek(0);

    public void JumpToEnd() => Seek(_renderer.Project.GetTotalDuration());

    public long GetPlaybackClockFlicks()
    {
        if (!_isPlaying)
            return Interlocked.Read(ref _positionFlicks);

        lock (_clockLock)
        {
            long nowTicks = _clockStopwatch.ElapsedTicks;

            if (UsingHardwareAudio && !_hardwareClockFailedOver)
            {
                if (_hardwareClockEverAdvanced)
                {
                    double dtSec = (double)(nowTicks - _lastHardwareStopwatchTicks) / Stopwatch.Frequency;
                    // If hardware audio clock stopped advancing for > 250 ms (e.g. device unplugged/suspended),
                    // fall back smoothly to monotonic clock so playback never freezes!
                    if (dtSec > 0.25)
                    {
                        _hardwareClockFailedOver = true;
                        return _lastHardwareClockFlicks + Flicks.FromSeconds(dtSec);
                    }
                    return _lastHardwareClockFlicks + Flicks.FromSeconds(Math.Clamp(dtSec, 0, 0.05));
                }

                // Hold at _playStartFlicks until WASAPI hardware DAC actually begins consuming audio
                // (prevents video from racing ahead during ~50-150 ms cold driver spin-up and then jumping back).
                // Only fail over to monotonic clock if the audio endpoint never starts within 500 ms.
                double startupElapsed = (double)(nowTicks - _hardwareClockStartStopwatchTicks) / Stopwatch.Frequency;
                if (startupElapsed <= 0.50)
                {
                    return _playStartFlicks;
                }

                _hardwareClockFailedOver = true;
                _hardwareClockStartStopwatchTicks = nowTicks;
            }

            double elapsedSec = (double)(nowTicks - _hardwareClockStartStopwatchTicks) / Stopwatch.Frequency;
            return _playStartFlicks + Flicks.FromSeconds(Math.Max(0, elapsedSec));
        }
    }

    private void PreFillAudioRingBuffer(AudioRingBufferProvider provider, int targetMilliseconds)
    {
        int sampleRate = _renderer.Project.AudioSampleRate;
        int channels = _renderer.Project.AudioChannels;
        const int chunkFrames = 1024;
        float[] temp = new float[chunkFrames * channels];
        int targetFrames = sampleRate * targetMilliseconds / 1000;
        int filled = 0;

        while (filled < targetFrames && provider.WritableFrames >= chunkFrames)
        {
            int read = _renderer.ReadAudioFrames(temp, 0, chunkFrames);
            if (read <= 0) break;
            provider.WriteFrames(temp, 0, read);
            filled += read;
        }
    }

    /// <summary>
    /// Runs on a dedicated MTA thread. Owns the full NAudio WaveOutEvent lifecycle (Create -> Init -> Play -> GetPosition -> Dispose)
    /// AND pumps decoded timeline audio into the ring buffer so audio never stutters and WPF's STA thread never blocks audio.
    /// WaveOutEvent automatically routes through Windows WASAPI mixer with built-in sample-rate/channel conversion and zero COM STA issues.
    /// </summary>
    private void AudioPumpAndOutputLoop(AudioRingBufferProvider provider, ManualResetEventSlim readySignal, CancellationToken ct)
    {
        int channels = _renderer.Project.AudioChannels;
        const int chunkFrames = 1024;
        float[] chunk = new float[chunkFrames * channels];

        WaveOutEvent? waveOut = null;
        int hwSampleRate = provider.WaveFormat.SampleRate;
        int hwBlockAlign = provider.WaveFormat.BlockAlign;
        bool signaled = false;

        try
        {
            if (_useHardwareAudio)
            {
                try
                {
                    waveOut = new WaveOutEvent
                    {
                        DesiredLatency = 60,
                        NumberOfBuffers = 3
                    };
                    waveOut.Init(provider);
                    hwSampleRate = waveOut.OutputWaveFormat.SampleRate;
                    hwBlockAlign = waveOut.OutputWaveFormat.BlockAlign;
                    waveOut.Play();

                    UsingHardwareAudio = true;
                    AudioDeviceInfo = $"WaveOut ({hwSampleRate} Hz, {waveOut.OutputWaveFormat.Channels} ch)";
                }
                catch (Exception ex)
                {
                    waveOut?.Dispose();
                    waveOut = null;
                    UsingHardwareAudio = false;
                    AudioDeviceInfo = $"Fallback clock ({ex.Message})";
                }
            }
            else
            {
                UsingHardwareAudio = false;
                AudioDeviceInfo = "Virtual clock (headless)";
            }

            signaled = true;
            readySignal.Set();

            var headlessSw = Stopwatch.StartNew();
            long headlessConsumedFrames = 0;
            float[] headlessSink = new float[chunkFrames * channels];

            while (!ct.IsCancellationRequested)
            {
                // Poll hardware audio playback position strictly on the MTA thread that owns it
                if (waveOut is not null)
                {
                    try
                    {
                        long posBytes = waveOut.GetPosition();
                        if (posBytes > 0)
                        {
                            long nowTicks = _clockStopwatch.ElapsedTicks;
                            lock (_clockLock)
                            {
                                if (posBytes != _lastHardwarePosBytes)
                                {
                                    _lastHardwarePosBytes = posBytes;
                                    long playedFrames = hwBlockAlign > 0 ? posBytes / hwBlockAlign : 0;
                                    _lastHardwareClockFlicks = _playStartFlicks + Flicks.FromAudioSamples(playedFrames, hwSampleRate);
                                    _lastHardwareStopwatchTicks = nowTicks;
                                    _hardwareClockEverAdvanced = true;
                                }
                            }
                        }
                    }
                    catch
                    {
                        lock (_clockLock) { _hardwareClockFailedOver = true; }
                    }
                }
                else
                {
                    long expectedFrames = (long)(headlessSw.Elapsed.TotalSeconds * _renderer.Project.AudioSampleRate);
                    while (expectedFrames - headlessConsumedFrames >= chunkFrames && !ct.IsCancellationRequested)
                    {
                        provider.Read(headlessSink, 0, chunkFrames * channels);
                        headlessConsumedFrames += chunkFrames;
                    }
                }

                // Keep audio ring buffer topped up
                if (provider.WritableFrames >= chunkFrames)
                {
                    int read = _renderer.ReadAudioFrames(chunk, 0, chunkFrames);
                    if (read > 0)
                    {
                        provider.WriteFrames(chunk, 0, read);
                        continue;
                    }
                }

                Thread.Sleep(4);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            if (!signaled)
            {
                try { readySignal.Set(); } catch { }
            }
            if (waveOut is not null)
            {
                try { waveOut.Stop(); } catch { }
                try { waveOut.Dispose(); } catch { }
            }
        }
    }

    private void VideoPlaybackLoop(CancellationToken ct)
    {
        long totalDuration = _renderer.Project.GetTotalDuration();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                long clockFlicks = GetPlaybackClockFlicks();
                if (clockFlicks >= totalDuration)
                {
                    break;
                }

                VideoFrame? frame = _renderer.GetNextPlaybackVideoFrame(clockFlicks, out int dropped, out bool crossedCut);
                if (frame is null)
                {
                    while (!ct.IsCancellationRequested && GetPlaybackClockFlicks() < totalDuration)
                    {
                        Thread.Sleep(5);
                    }
                    break;
                }

                if (dropped > 0)
                {
                    TotalDroppedFrames += dropped;
                }

                long targetPts = frame.TimelinePtsFlicks;
                while (!ct.IsCancellationRequested)
                {
                    long now = GetPlaybackClockFlicks();
                    long leadFlicks = targetPts - now;
                    double leadMs = Flicks.ToMilliseconds(leadFlicks);

                    if (leadMs <= 1.0)
                        break;

                    if (leadMs > 6.0)
                        Thread.Sleep(Math.Min((int)(leadMs - 3), 12));
                    else if (leadMs > 2.0)
                        Thread.Sleep(1);
                    else
                        Thread.SpinWait(200);
                }

                if (ct.IsCancellationRequested)
                {
                    _renderer.FramePool.Return(frame);
                    break;
                }

                long presentClock = GetPlaybackClockFlicks();
                double syncErrorMs = Flicks.ToMilliseconds(targetPts - presentClock);
                LastAvSyncErrorMs = syncErrorMs;
                if (Math.Abs(syncErrorMs) > MaxAbsAvSyncErrorMs)
                {
                    MaxAbsAvSyncErrorMs = Math.Abs(syncErrorMs);
                }

                Interlocked.Exchange(ref _positionFlicks, Math.Min(presentClock, totalDuration));
                RaiseFramePresented(frame, presentClock, syncErrorMs, 0, dropped, crossedCut);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }

        if (!ct.IsCancellationRequested)
        {
            Task.Run(() =>
            {
                bool stopped = false;
                lock (_stateLock)
                {
                    if (_isPlaying)
                    {
                        Interlocked.Exchange(ref _positionFlicks, totalDuration);
                        StopPlaybackLocked();
                        stopped = true;
                    }
                }
                if (stopped)
                {
                    PlaybackStateChanged?.Invoke(false);
                }
            });
        }
    }

    private void ScrubWorkerLoop()
    {
        while (!_disposed)
        {
            // If we showed a FastPreview frame and haven't refined to Exact yet, wait 90 ms before refining
            bool waitingRefine = Volatile.Read(ref _pendingRefineFlag) == 1 && !_isPlaying;
            if (waitingRefine)
            {
                _scrubEvent.WaitOne(40);
            }
            else
            {
                _scrubEvent.WaitOne();
            }

            if (_disposed) break;

            // Process live Slip side-by-side preview requests with latest-wins cancellation
            while (Interlocked.Exchange(ref _pendingSlipFlag, 0) == 1 && !_disposed)
            {
                if (_isPlaying) break;

                int gen = Volatile.Read(ref _seekGeneration);
                Clip? slipClip = Volatile.Read(ref _pendingSlipClip);
                long sourceStart = Interlocked.Read(ref _pendingSlipSourceStart);
                if (slipClip is null) continue;

                try
                {
                    var sw = Stopwatch.StartNew();
                    VideoFrame? frame = _renderer.RenderSlipPreview(
                        slipClip,
                        sourceStart,
                        shouldAbort: () => Volatile.Read(ref _seekGeneration) != gen || _isPlaying || _disposed);
                    sw.Stop();

                    if (frame is null) continue;
                    if (Volatile.Read(ref _seekGeneration) != gen && !_isPlaying)
                    {
                        _renderer.FramePool.Return(frame);
                        continue;
                    }

                    LastSeekLatencyMs = sw.Elapsed.TotalMilliseconds;
                    RaiseFramePresented(frame, slipClip.TimelineStart, 0, LastSeekLatencyMs, 0, false);
                }
                catch { }
            }

            // Process latest pending scrub/seek (always coalescing & aborting stale decodes immediately!)
            while (Interlocked.Exchange(ref _pendingSeekFlag, 0) == 1 && !_disposed)
            {
                if (_isPlaying) break;

                int gen = Volatile.Read(ref _seekGeneration);
                long target = Interlocked.Read(ref _pendingSeekTargetFlicks);
                SeekMode mode = (SeekMode)Volatile.Read(ref _pendingSeekMode);

                try
                {
                    var sw = Stopwatch.StartNew();
                    VideoFrame? frame = _renderer.RenderVideoFrameAt(
                        target,
                        mode,
                        shouldAbort: () => Volatile.Read(ref _seekGeneration) != gen || _isPlaying || _disposed);
                    sw.Stop();

                    if (frame is null)
                    {
                        // Aborted because user moved the scrub handle again — immediately loop to latest!
                        continue;
                    }

                    if (Volatile.Read(ref _seekGeneration) != gen && !_isPlaying)
                    {
                        _renderer.FramePool.Return(frame);
                        continue;
                    }

                    LastSeekLatencyMs = sw.Elapsed.TotalMilliseconds;
                    RaiseFramePresented(frame, target, 0, LastSeekLatencyMs, 0, false);

                    if (mode == SeekMode.FastPreview)
                    {
                        Interlocked.Exchange(ref _pendingRefineTargetFlicks, target);
                        Interlocked.Exchange(ref _lastFastPreviewTimestampTicks, Stopwatch.GetTimestamp());
                        Interlocked.Exchange(ref _pendingRefineFlag, 1);
                    }
                    else
                    {
                        Interlocked.Exchange(ref _pendingRefineFlag, 0);
                    }
                }
                catch
                {
                    // Ignore transient seek cancellation/disposal errors
                }
            }

            // Refine to Exact frame after 90 ms of scrub stillness
            if (Volatile.Read(ref _pendingRefineFlag) == 1 &&
                Volatile.Read(ref _pendingSeekFlag) == 0 &&
                !_isPlaying && !_disposed)
            {
                long elapsedMs = (Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastFastPreviewTimestampTicks)) * 1000 / Stopwatch.Frequency;
                if (elapsedMs >= 90)
                {
                    Interlocked.Exchange(ref _pendingRefineFlag, 0);
                    int gen = Volatile.Read(ref _seekGeneration);
                    long target = Interlocked.Read(ref _pendingRefineTargetFlicks);

                    try
                    {
                        var sw = Stopwatch.StartNew();
                        VideoFrame? exact = _renderer.RenderVideoFrameAt(
                            target,
                            SeekMode.Exact,
                            shouldAbort: () => Volatile.Read(ref _seekGeneration) != gen || _isPlaying || _disposed);
                        sw.Stop();

                        if (exact is not null)
                        {
                            if (Volatile.Read(ref _seekGeneration) == gen && !_isPlaying)
                            {
                                LastSeekLatencyMs = sw.Elapsed.TotalMilliseconds;
                                RaiseFramePresented(exact, target, 0, LastSeekLatencyMs, 0, false);
                            }
                            else
                            {
                                _renderer.FramePool.Return(exact);
                            }
                        }
                    }
                    catch { }
                }
            }
        }
    }

    private void RaiseFramePresented(
        VideoFrame frame,
        long timelineTimeFlicks,
        double avSyncErrorMs,
        double seekLatencyMs,
        int droppedDelta,
        bool crossedCut)
    {
        try
        {
            FramePresented?.Invoke(new FramePresentedEventArgs(
                frame, timelineTimeFlicks, avSyncErrorMs, seekLatencyMs, droppedDelta, crossedCut));
        }
        finally
        {
            _renderer.FramePool.Return(frame);
        }
    }

    private void StopPlaybackLocked()
    {
        _isPlaying = false;
        _playbackCts?.Cancel();

        if (_videoThread is not null && _videoThread != Thread.CurrentThread)
        {
            _videoThread.Join(1500);
        }
        _videoThread = null;

        if (_audioPumpThread is not null && _audioPumpThread != Thread.CurrentThread)
        {
            _audioPumpThread.Join(1500);
        }
        _audioPumpThread = null;

        _audioProvider = null;

        _playbackCts?.Dispose();
        _playbackCts = null;
        _clockStopwatch.Stop();

        if (_highResTimerActive && OperatingSystem.IsWindows())
        {
            timeEndPeriod(1);
            _highResTimerActive = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_stateLock)
        {
            StopPlaybackLocked();
        }

        _scrubEvent.Set();
        _scrubThread.Join(1000);
        _scrubEvent.Dispose();
    }
}

/// <summary>
/// Thread-safe float ring buffer implementing NAudio ISampleProvider so the WASAPI audio thread
/// only copies from memory and never blocks on FFmpeg decoding.
/// </summary>
internal sealed class AudioRingBufferProvider : ISampleProvider
{
    private readonly float[] _buffer;
    private readonly int _channels;
    private readonly object _lock = new();
    private int _readPos;
    private int _writePos;
    private int _count;

    public int ReadCalls;
    public WaveFormat WaveFormat { get; }

    public int WritableFrames
    {
        get
        {
            lock (_lock)
            {
                return (_buffer.Length - _count) / _channels;
            }
        }
    }

    public AudioRingBufferProvider(int sampleRate, int channels, int bufferMilliseconds)
    {
        _channels = channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        int capacityFrames = Math.Max(4096, sampleRate * bufferMilliseconds / 1000);
        _buffer = new float[capacityFrames * channels];
    }

    public void WriteFrames(float[] source, int floatOffset, int frameCount)
    {
        int floats = frameCount * _channels;
        lock (_lock)
        {
            int writable = _buffer.Length - _count;
            if (floats > writable) floats = (writable / _channels) * _channels;
            if (floats <= 0) return;

            int first = Math.Min(floats, _buffer.Length - _writePos);
            Array.Copy(source, floatOffset, _buffer, _writePos, first);
            int second = floats - first;
            if (second > 0)
            {
                Array.Copy(source, floatOffset + first, _buffer, 0, second);
            }

            _writePos = (_writePos + floats) % _buffer.Length;
            _count += floats;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        Interlocked.Increment(ref ReadCalls);
        lock (_lock)
        {
            int available = Math.Min(count, _count);
            int bufLen = _buffer.Length;

            // IMPORTANT: NAudio's SampleToWaveProvider passes WaveBuffer.FloatBuffer, which is a
            // CLR byte[] aliased as float[] via explicit struct layout. Array.Copy throws
            // ArrayTypeMismatchException on aliased WaveBuffers, so copy via indexed element access!
            for (int i = 0; i < available; i++)
            {
                buffer[offset + i] = _buffer[_readPos];
                _readPos++;
                if (_readPos == bufLen) _readPos = 0;
            }
            _count -= available;

            for (int i = available; i < count; i++)
            {
                buffer[offset + i] = 0f;
            }

            return count;
        }
    }
}
