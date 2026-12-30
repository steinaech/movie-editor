using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using MovieEditor.Core;
using MovieEditor.Media;
using MovieEditor.Rendering;

namespace MovieEditor.App;

public partial class MainWindow : Window
{
    private const int PreviewMaxHeight = 720;

    private readonly string[] _initialClipPaths;
    private readonly bool _smokeTestMode;

    private Project _project = new();
    private readonly UndoStack _undo = new();
    private readonly MediaAssetCache _assetCache = new();
    private readonly AutosaveManager _autosave = new();
    private ShortcutConfig _shortcuts = ShortcutConfig.Load();

    private TimelineRenderer? _renderer;
    private PlaybackEngine? _engine;
    private string? _currentProjectPath;
    private bool _isDirty;

    private readonly ObservableCollection<MediaBinItem> _mediaBinItems = [];
    private List<TransitionGalleryItem> _allTransitionItems = [];
    private List<EffectGalleryItem> _allEffectItems = [];
    private Point _mediaDragStart;
    private bool _mediaDragArmed;

    // Staging buffer so background decode thread never blocks on WPF UI dispatcher
    private readonly object _frameStagingLock = new();
    private byte[]? _stagedPixels;
    private int _stagedWidth;
    private int _stagedHeight;
    private int _stagedStride;
    private int _uiFramePending;
    private WriteableBitmap? _previewBitmap;

    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _autosaveTimer;
    private bool _isDraggingSlider;
    private bool _suppressSliderEvent;
    private bool _suppressInspectorEvents;
    private double? _volumeDragOriginal;
    private EffectConfig? _effectDragOriginal;
    private EffectParameterSpec? _activeInspectorEffectParam;
    private TransitionConfig? _transitionDragOriginal;
    private TransitionParameterSpec? _activeInspectorTransitionParam;

    public MainWindow(string? clip1Path = null, string? clip2Path = null, bool smokeTestMode = false)
    {
        InitializeComponent();

        var list = new List<string>();
        if (!string.IsNullOrEmpty(clip1Path)) list.Add(clip1Path);
        if (!string.IsNullOrEmpty(clip2Path)) list.Add(clip2Path);
        _initialClipPaths = list.ToArray();
        _smokeTestMode = smokeTestMode;

        MediaGrid.ItemsSource = _mediaBinItems;

        // Wire up custom TimelineControl events
        Timeline.ScrubRequested += t => _engine?.Scrub(t);
        Timeline.SeekRequested += t => _engine?.Seek(t);
        Timeline.SelectionChanged += _ => RefreshClipInspector();
        Timeline.GapSelectionChanged += _ => RefreshClipInspector();
        Timeline.TransitionSelectionChanged += _ => RefreshClipInspector();
        Timeline.TransitionDoubleClicked += EditTransitionRegion;
        Timeline.CommandCommitted += ExecuteEditCommand;
        Timeline.SlipPreviewUpdated += (clip, sourceStart) => _engine?.PreviewSlip(clip, sourceStart);
        Timeline.SlipPreviewEnded += () => { if (_engine is not null) _engine.Seek(_engine.CurrentTimeFlicks); };
        Timeline.StatusMessage += msg => StatusText.Text = msg;
        Timeline.ClipDoubleClicked += Timeline_ClipDoubleClicked;
        Timeline.ExternalFilesDropped += Timeline_ExternalFilesDropped;
        Timeline.MediaItemDropped += Timeline_MediaItemDropped;
        Timeline.TransitionDropped += Timeline_TransitionDropped;
        Timeline.EffectDropped += Timeline_EffectDropped;
        Timeline.ViewportChanged += SyncTimelineScrollBar;
        Timeline.ContextMenuRequested += ShowTimelineContextMenu;

        PopulateTransitionsAndEffectsGalleries();

        _uiTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(33) };
        _uiTimer.Tick += (_, _) => UpdateTimeAndMetrics();

        _autosaveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
        _autosaveTimer.Tick += (_, _) => TryWriteAutosave();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            FFmpegLoader.EnsureInitialized();
            InitializeEngineForCurrentProject();
            _uiTimer.Start();
            _autosaveTimer.Start();

            if (_smokeTestMode)
            {
                await RunFullSmokeTestAsync();
                return;
            }

            if (_initialClipPaths.Length == 1 && (IsProjectOrMovieMakerFile(_initialClipPaths[0])))
            {
                OpenProjectPath(_initialClipPaths[0]);
            }
            else if (_initialClipPaths.Length > 0)
            {
                ImportFiles(_initialClipPaths, addToTimeline: true);
            }
            else if (_autosave.HasRecoveryFile)
            {
                var res = MessageBox.Show(
                    this,
                    "An unsaved session was found from a previous close.\nWould you like to recover it?",
                    "Recover Unsaved Project",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (res == MessageBoxResult.Yes)
                {
                    var (recovered, origPath, _) = _autosave.LoadRecovery();
                    LoadProjectObject(recovered, origPath, markDirty: true);
                    StatusText.Text = "Recovered unsaved session.";
                }
                else
                {
                    _autosave.ClearRecovery();
                }
            }

            UpdateWindowTitle();
            UpdateUndoRedoUi();
            SyncTimelineScrollBar();
            StatusText.Text = $"Ready — FFmpeg loaded ({FFmpegLoader.LoadedVersionSummary}). Import media or drag files here.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Initialization error: {ex.Message}";
            if (_smokeTestMode)
            {
                Console.Error.WriteLine($"SMOKE_TEST_FAIL: {ex}");
                Application.Current.Shutdown(1);
            }
        }
    }

    // ---------------- FULL END-TO-END WPF SMOKE TEST ----------------

    private async Task RunFullSmokeTestAsync()
    {
        try
        {
            var (c1, c2) = await DemoMediaGenerator.EnsureDemoClipsAsync();
            ImportFiles([c1, c2], addToTimeline: true);
            await Task.Delay(150);

            if (_project.GetVideoClipsOrdered().Count != 2)
                throw new InvalidOperationException("Expected 2 video clips imported.");

            // Test Trim End, Slip, Split, Undo, Redo, Title Overlay, Crossfade
            Clip firstVideo = _project.GetVideoClipsOrdered()[0];
            ExecuteEditCommand(new TrimEndCommand(firstVideo.Id, Flicks.FromSeconds(3.0), ripple: false));
            ExecuteEditCommand(new SlipClipCommand(firstVideo.Id, Flicks.FromSeconds(0.5)));

            // Add title overlay
            var titleClip = new Clip
            {
                Id = "title-smoke",
                MediaId = string.Empty,
                Track = TrackKind.Title,
                TimelineStart = Flicks.FromSeconds(0.5),
                Duration = Flicks.FromSeconds(2.0),
                Title = new TitleStyle { Text = "Smoke Test Title" }
            };
            ExecuteEditCommand(new AddClipCommand("Add title", [titleClip]));

            // Overlap clip 2 for crossfade
            Clip secondVideo = _project.GetVideoClipsOrdered()[1];
            ExecuteEditCommand(new MoveClipCommand(secondVideo.Id, Flicks.FromSeconds(2.5)));
            if (_project.GetCrossfades().Count != 1)
                throw new InvalidOperationException("Expected 1 crossfade after overlapping clips.");

            // Seek across title + crossfade + clip 2
            _engine!.SeekSync(Flicks.FromSeconds(1.0));
            _engine.SeekSync(Flicks.FromSeconds(2.75));
            _engine.SeekSync(Flicks.FromSeconds(4.0));

            // Test Undo/Redo
            Undo_Click(this, new RoutedEventArgs());
            Redo_Click(this, new RoutedEventArgs());

            // Short playback across crossfade
            long startAt = Flicks.FromSeconds(2.2);
            _engine.SeekSync(startAt);
            _engine.Play();
            await Task.Delay(1000);
            long playedTo = _engine.CurrentTimeFlicks;
            _engine.Pause();

            double advancedMs = Flicks.ToMilliseconds(playedTo - startAt);
            if (advancedMs < 600)
                throw new InvalidOperationException($"Playback stalled in smoke test (advanced {advancedMs:F1} ms).");

            if (_previewBitmap is null)
                throw new InvalidOperationException("Preview WriteableBitmap was never rendered.");

            _autosave.ClearRecovery();
            Console.WriteLine(
                $"SMOKE_TEST_PASS: clips={_project.Clips.Count} crossfades={_project.GetCrossfades().Count} " +
                $"bitmap={_previewBitmap.PixelWidth}x{_previewBitmap.PixelHeight} advancedMs={advancedMs:F1}");
            Application.Current.Shutdown(0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SMOKE_TEST_FAIL: {ex}");
            Application.Current.Shutdown(1);
        }
    }

    // ---------------- PROJECT & ENGINE LIFECYCLE ----------------

    private void InitializeEngineForCurrentProject()
    {
        DisposePlayback();
        _renderer = new TimelineRenderer(_project, previewMaxHeight: PreviewMaxHeight);
        _engine = new PlaybackEngine(_renderer, useHardwareAudio: !_smokeTestMode);
        _engine.FramePresented += Engine_FramePresented;
        _engine.PlaybackStateChanged += Engine_PlaybackStateChanged;
        Timeline.Project = _project;
        ProjectInfoText.Text = $"{_project.Width}×{_project.Height}  •  {_project.FrameRate}";
    }

    private void LoadProjectObject(Project project, string? projectPath, bool markDirty)
    {
        _engine?.Pause();
        _project = project;
        _currentProjectPath = projectPath;
        _isDirty = markDirty;
        _undo.Clear();
        Timeline.SelectedClipId = null;
        Timeline.SelectedGap = null;
        Timeline.SelectedTransitionIncomingClipId = null;

        InitializeEngineForCurrentProject();
        RebuildMediaBinFromProject();
        RefreshAfterProjectStructureChange(seekTo: 0);

        int missingCount = _project.Media.Count(m => m.IsMissing);
        if (missingCount > 0)
        {
            StatusText.Text = $"{missingCount} missing media file(s) — click 'Find File...' in Imported Media or Clip -> Relink Missing Media.";
        }
        UpdateWindowTitle();
    }

    private void ExecuteEditCommand(IEditCommand command)
    {
        bool wasPlaying = _engine?.IsPlaying == true;
        if (wasPlaying) _engine!.Pause();

        _undo.Execute(command, _project);
        _isDirty = true;
        _renderer?.InvalidateCaches();

        RefreshAfterProjectStructureChange(seekTo: _engine?.CurrentTimeFlicks ?? 0);
        StatusText.Text = command.Description;
    }

    private void RefreshAfterProjectStructureChange(long seekTo)
    {
        long total = _project.GetTotalDuration();
        long clamped = Math.Clamp(seekTo, 0, Math.Max(0, total));

        _suppressSliderEvent = true;
        ScrubSlider.Minimum = 0;
        ScrubSlider.Maximum = Math.Max(1, total);
        ScrubSlider.Value = clamped;
        _suppressSliderEvent = false;

        Timeline.Project = _project;
        Timeline.PlayheadFlicks = clamped;
        Timeline.InvalidateMeasure();
        Timeline.InvalidateVisual();
        SyncMediaBinWithProject();
        SyncTimelineScrollBar();
        UpdateUndoRedoUi();
        RefreshClipInspector();
        UpdateWindowTitle();

        EmptyOverlayText.Visibility = total > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (total > 0)
        {
            _engine?.Seek(clamped);
        }
        else
        {
            PreviewImage.Source = null;
            _previewBitmap = null;
            TimecodeText.Text = "0:00:00.00 / 0:00:00.00";
        }
    }

    private void UpdateUndoRedoUi()
    {
        UndoButton.IsEnabled = _undo.CanUndo;
        RedoButton.IsEnabled = _undo.CanRedo;
        MenuUndo.IsEnabled = _undo.CanUndo;
        MenuRedo.IsEnabled = _undo.CanRedo;
        UndoButton.ToolTip = _undo.CanUndo ? $"Undo {_undo.NextUndoDescription} (Ctrl+Z)" : "Undo (Ctrl+Z)";
        RedoButton.ToolTip = _undo.CanRedo ? $"Redo {_undo.NextRedoDescription} (Ctrl+Y)" : "Redo (Ctrl+Y)";
        MenuUndo.Header = _undo.CanUndo ? $"_Undo {_undo.NextUndoDescription}" : "_Undo";
        MenuRedo.Header = _undo.CanRedo ? $"_Redo {_undo.NextRedoDescription}" : "_Redo";
    }

    private void UpdateWindowTitle()
    {
        string projName = string.IsNullOrEmpty(_currentProjectPath)
            ? "Untitled"
            : Path.GetFileNameWithoutExtension(_currentProjectPath);
        string dirtyMark = _isDirty ? "*" : "";
        Title = $"{projName}{dirtyMark} — movie-editor";
    }

    // ---------------- MEDIA IMPORT, THUMBNAILS & WAVEFORMS ----------------

    private void ImportFiles(IEnumerable<string> paths, bool addToTimeline, TrackKind? targetTrack = null, long? insertAtFlicks = null)
    {
        var files = paths.Where(File.Exists).ToList();
        if (files.Count == 0) return;

        bool firstProjectVideo = _project.Media.Count == 0 && _project.Clips.Count == 0;
        var addedMedia = new List<MediaItem>();
        var errors = new List<string>();

        foreach (string path in files)
        {
            try
            {
                string full = Path.GetFullPath(path);
                MediaItem? existing = _project.Media.FirstOrDefault(m =>
                    string.Equals(m.FilePath, full, StringComparison.OrdinalIgnoreCase));

                MediaItem media;
                if (existing is not null)
                {
                    media = existing;
                }
                else
                {
                    media = MediaProber.Probe(full);
                    if (!media.HasVideo && !media.HasAudio)
                    {
                        errors.Add($"{Path.GetFileName(full)}: unsupported file");
                        continue;
                    }

                    // First video clip sets project size and frame rate (per HANDOFF.md)
                    if (firstProjectVideo && media.HasVideo && media.Width > 0 && media.Height > 0)
                    {
                        _project.Width = media.Width & ~1;
                        _project.Height = media.Height & ~1;
                        if (!media.IsStillImage && media.FrameRate.Value > 0)
                            _project.FrameRate = media.FrameRate;
                        firstProjectVideo = false;
                        InitializeEngineForCurrentProject();
                    }

                    _project.Media.Add(media);
                    AddMediaBinItem(media);
                    LoadMediaAssetsAsync(media);
                }

                addedMedia.Add(media);
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
            }
        }

        if (addToTimeline && addedMedia.Count > 0)
        {
            long? cursor = insertAtFlicks;
            foreach (MediaItem media in addedMedia)
            {
                TrackKind track = targetTrack ?? (media.HasVideo ? TrackKind.Video : TrackKind.Music);
                var cmd = TimelineEditRules.CreateAddMediaToTimelineCommand(_project, media, track, cursor);
                ExecuteEditCommand(cmd);
                if (cursor.HasValue)
                {
                    long dur = media.IsStillImage ? Project.DefaultStillImageDuration : media.DurationFlicks;
                    cursor = cursor.Value + _project.FrameRate.SnapToFrame(dur);
                }
            }

            if (_project.GetVideoClipsOrdered().Count > 0)
                Timeline.ZoomToFit();
        }
        else if (addedMedia.Count > 0)
        {
            _isDirty = true;
            UpdateWindowTitle();
        }

        EmptyMediaHint.Visibility = _mediaBinItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (errors.Count > 0)
            StatusText.Text = $"Imported {addedMedia.Count} file(s); skipped: {string.Join("; ", errors)}";
    }

    private void SyncMediaBinWithProject()
    {
        bool same = _mediaBinItems.Count == _project.Media.Count;
        if (same)
        {
            for (int i = 0; i < _project.Media.Count; i++)
            {
                if (_mediaBinItems[i].MediaId != _project.Media[i].Id)
                {
                    same = false;
                    break;
                }
            }
        }
        if (same) return;

        var existingThumbs = _mediaBinItems.ToDictionary(x => x.MediaId, x => x.Thumbnail);
        _mediaBinItems.Clear();
        foreach (MediaItem media in _project.Media)
        {
            var binItem = new MediaBinItem(media);
            if (existingThumbs.TryGetValue(media.Id, out BitmapSource? thumb) && thumb is not null)
                binItem.Thumbnail = thumb;
            else if (!media.IsMissing)
                LoadMediaAssetsAsync(media);
            _mediaBinItems.Add(binItem);
        }

        bool showMedia = CollectionsList.SelectedIndex == 0;
        EmptyMediaHint.Visibility = showMedia && _mediaBinItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RebuildMediaBinFromProject()
    {
        _mediaBinItems.Clear();
        foreach (MediaItem media in _project.Media)
        {
            AddMediaBinItem(media);
            if (!media.IsMissing)
                LoadMediaAssetsAsync(media);
        }
        EmptyMediaHint.Visibility = _mediaBinItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddMediaBinItem(MediaItem media)
    {
        var item = new MediaBinItem(media);
        _mediaBinItems.Add(item);
        EmptyMediaHint.Visibility = Visibility.Collapsed;
    }

    private void LoadMediaAssetsAsync(MediaItem media)
    {
        if (media.IsMissing || !File.Exists(media.FilePath)) return;

        Task.Run(() =>
        {
            try
            {
                // 1. Media bin thumbnail (disk cached)
                if (media.HasVideo)
                {
                    long thumbTime = media.IsStillImage ? 0 : Math.Min(Flicks.FromSeconds(0.5), media.DurationFlicks / 4);
                    ThumbnailBitmap? thumb = _assetCache.GetOrCreateThumbnail(media.FilePath, thumbTime, 160, 90);
                    if (thumb is not null)
                    {
                        BitmapSource bmp = CreateFrozenBitmap(thumb);
                        Dispatcher.BeginInvoke(() =>
                        {
                            MediaBinItem? binItem = _mediaBinItems.FirstOrDefault(x => x.MediaId == media.Id);
                            if (binItem is not null) binItem.Thumbnail = bmp;
                        });
                    }

                    // 2. Timeline filmstrip thumbnails (disk cached)
                    var filmstrip = _assetCache.GetOrCreateFilmstrip(media.FilePath, media.DurationFlicks, media.IsStillImage);
                    if (filmstrip.Count > 0)
                    {
                        var frozenStrip = filmstrip.Select(s => (s.SourceTimeFlicks, CreateFrozenBitmap(s.Bitmap))).ToList();
                        Dispatcher.BeginInvoke(() => Timeline.SetMediaFilmstrip(media.Id, frozenStrip));
                    }
                }

                // 3. Audio peak waveform (disk cached)
                if (media.HasAudio)
                {
                    WaveformData? wf = _assetCache.GetOrCreateWaveform(media.FilePath);
                    if (wf is not null)
                    {
                        Dispatcher.BeginInvoke(() => Timeline.SetMediaWaveform(media.Id, wf));
                    }
                }
            }
            catch { }
        });
    }

    private static BitmapSource CreateFrozenBitmap(ThumbnailBitmap thumb)
    {
        var bmp = BitmapSource.Create(
            thumb.Width, thumb.Height, 96, 96, PixelFormats.Bgra32, null, thumb.BgraPixels, thumb.Width * 4);
        bmp.Freeze();
        return bmp;
    }

    // ---------------- PREVIEW PRESENTATION ----------------

    private void Engine_FramePresented(FramePresentedEventArgs args)
    {
        VideoFrame frame = args.Frame;
        lock (_frameStagingLock)
        {
            int byteCount = frame.Stride * frame.Height;
            if (_stagedPixels is null || _stagedPixels.Length < byteCount)
                _stagedPixels = new byte[byteCount];
            Buffer.BlockCopy(frame.Data, 0, _stagedPixels, 0, byteCount);
            _stagedWidth = frame.Width;
            _stagedHeight = frame.Height;
            _stagedStride = frame.Stride;
        }

        if (Interlocked.Exchange(ref _uiFramePending, 1) == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, PresentStagedFrameOnUi);
        }
    }

    private void PresentStagedFrameOnUi()
    {
        Interlocked.Exchange(ref _uiFramePending, 0);
        lock (_frameStagingLock)
        {
            if (_stagedPixels is null || _stagedWidth <= 0 || _stagedHeight <= 0) return;

            if (_previewBitmap is null ||
                _previewBitmap.PixelWidth != _stagedWidth ||
                _previewBitmap.PixelHeight != _stagedHeight)
            {
                _previewBitmap = new WriteableBitmap(_stagedWidth, _stagedHeight, 96, 96, PixelFormats.Bgra32, null);
                PreviewImage.Source = _previewBitmap;
            }

            _previewBitmap.WritePixels(new Int32Rect(0, 0, _stagedWidth, _stagedHeight), _stagedPixels, _stagedStride, 0);
        }
    }

    private void Engine_PlaybackStateChanged(bool isPlaying)
    {
        Dispatcher.BeginInvoke(() =>
        {
            PlayPauseButton.Content = isPlaying ? "⏸  Pause" : "▶  Play";
            UpdateTimeAndMetrics();
        });
    }

    private void UpdateTimeAndMetrics()
    {
        if (_engine is null || _renderer is null) return;

        long now = _engine.CurrentTimeFlicks;
        long total = _project.GetTotalDuration();

        TimecodeText.Text = $"{Flicks.FormatTimecode(now)} / {Flicks.FormatTimecode(total)}";

        if (!_isDraggingSlider)
        {
            _suppressSliderEvent = true;
            ScrubSlider.Value = Math.Clamp(now, 0, Math.Max(1, total));
            _suppressSliderEvent = false;
        }

        if (!Timeline.IsDragging)
        {
            Timeline.PlayheadFlicks = now;
        }

        MetricsText.Text =
            $"Sync: {_engine.LastAvSyncErrorMs:+0.0;-0.0;0.0} ms | Cut: {_renderer.LastCutSwitchMs:0.0} ms | Seek: {_engine.LastSeekLatencyMs:0.0} ms";
    }

    // ---------------- CLIP INSPECTOR & CONTEXT MENUS ----------------

    private Clip? GetSelectedClip() => Timeline is null ? null : _project.FindClip(Timeline.SelectedClipId);

    private CrossfadeRegion? GetSelectedTransition()
    {
        if (Timeline is null || string.IsNullOrEmpty(Timeline.SelectedTransitionIncomingClipId))
            return null;
        foreach (var cf in _project.GetCrossfades())
        {
            if (cf.IncomingClip.Id == Timeline.SelectedTransitionIncomingClipId)
                return cf;
        }
        return null;
    }

    private void RefreshClipInspector()
    {
        Clip? clip = GetSelectedClip();
        CrossfadeRegion? trans = clip is null ? GetSelectedTransition() : null;

        if (trans.HasValue)
        {
            ClipInspectorPanel.Visibility = Visibility.Collapsed;
            RefreshTransitionInspector(trans.Value);
            return;
        }

        TransitionInspectorPanel.Visibility = Visibility.Collapsed;
        _activeInspectorTransitionParam = null;

        if (clip is null)
        {
            ClipInspectorPanel.Visibility = Visibility.Collapsed;
            return;
        }

        _suppressInspectorEvents = true;
        try
        {
            ClipInspectorPanel.Visibility = Visibility.Visible;
            ClipLengthBox.Text = Flicks.ToSeconds(clip.Duration).ToString("0.##", CultureInfo.InvariantCulture);
            ClipVolumeSlider.Value = clip.Volume;
            ClipMuteCheck.IsChecked = clip.Muted;
            FadeInBox.Text = Flicks.ToSeconds(clip.FadeInDuration).ToString("0.##", CultureInfo.InvariantCulture);
            FadeOutBox.Text = Flicks.ToSeconds(clip.FadeOutDuration).ToString("0.##", CultureInfo.InvariantCulture);
            FillCropCheck.IsChecked = clip.FillAndCrop;

            bool isVideo = clip.Track == TrackKind.Video;
            bool isTitle = clip.Track == TrackKind.Title;
            bool isEffect = clip.Track == TrackKind.Effect;
            FillCropCheck.Visibility = isVideo ? Visibility.Visible : Visibility.Collapsed;
            UnlinkAudioButton.Visibility = !string.IsNullOrEmpty(clip.LinkedClipId) ? Visibility.Visible : Visibility.Collapsed;

            // Show all Effects-track clips applied to this video clip (or the video clip owning this effect)
            Clip? ownerVideo = isVideo
                ? clip
                : (isEffect
                    ? (!string.IsNullOrEmpty(clip.TargetVideoClipId)
                        ? _project.FindClip(clip.TargetVideoClipId)
                        : _project.FindVideoClipAt(clip.TimelineStart + clip.Duration / 2))
                    : null);
            IReadOnlyList<Clip> appliedTrackEffects = ownerVideo is not null
                ? _project.GetEffectClipsForVideoClip(ownerVideo)
                : [];
            int totalFxCount = (ownerVideo?.Effects.Count ?? 0) + appliedTrackEffects.Count;

            ClearEffectsButton.Visibility = isVideo && totalFxCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            ClearEffectsButton.Content = $"Clear FX ({totalFxCount})";
            RefreshAppliedEffectsChips(appliedTrackEffects, isEffect ? clip.Id : null);

            EditTitleButton.Visibility = isTitle ? Visibility.Visible : Visibility.Collapsed;
            ClipVolumeSlider.IsEnabled = !isTitle && !isEffect;

            if (isEffect && clip.Effect is not null)
            {
                EffectParamPanel.Visibility = Visibility.Visible;
                EffectParameterSpec? primary = EffectCatalog.GetPrimaryParameter(clip.Effect.Kind);
                _activeInspectorEffectParam = primary;
                if (primary is not null && !primary.IsBoolean)
                {
                    EffectParamLabel.Visibility = Visibility.Visible;
                    EffectParamSlider.Visibility = Visibility.Visible;
                    EffectParamValueText.Visibility = Visibility.Visible;
                    EffectParamLabel.Text = $"{primary.Label}:";
                    EffectParamSlider.Minimum = primary.Min;
                    EffectParamSlider.Maximum = primary.Max;
                    EffectParamSlider.TickFrequency = primary.Step;
                    double curVal = clip.Effect.GetParam(primary.Key);
                    EffectParamSlider.Value = curVal;
                    EffectParamValueText.Text = $"{curVal:0}{primary.Unit}";
                }
                else
                {
                    EffectParamLabel.Visibility = Visibility.Collapsed;
                    EffectParamSlider.Visibility = Visibility.Collapsed;
                    EffectParamValueText.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                EffectParamPanel.Visibility = Visibility.Collapsed;
                _activeInspectorEffectParam = null;
            }
        }
        finally
        {
            _suppressInspectorEvents = false;
        }
    }

    private void RefreshAppliedEffectsChips(IReadOnlyList<Clip> effectClips, string? selectedEffectId)
    {
        AppliedEffectsWrap.Children.Clear();
        if (effectClips.Count == 0)
        {
            AppliedEffectsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        AppliedEffectsPanel.Visibility = Visibility.Visible;
        foreach (Clip fx in effectClips)
        {
            bool isActive = fx.Id == selectedEffectId;
            string label = fx.Effect?.FormatSummary() ?? "Effect";
            if (fx.Muted) label += " [Off]";

            var pill = new Border
            {
                Background = isActive
                    ? new SolidColorBrush(Color.FromRgb(224, 231, 255))
                    : new SolidColorBrush(Color.FromRgb(255, 255, 255)),
                BorderBrush = isActive
                    ? new SolidColorBrush(Color.FromRgb(79, 70, 229))
                    : new SolidColorBrush(Color.FromRgb(199, 210, 254)),
                BorderThickness = new Thickness(isActive ? 1.5 : 1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(6, 1, 3, 1),
                Margin = new Thickness(0, 1, 4, 1),
                Cursor = Cursors.Hand,
                ToolTip = "Click to select and adjust, double-click to open Effect Editor, or click × to remove"
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var textBtn = new TextBlock
            {
                Text = $"★ {label}",
                FontSize = 11,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = fx.Muted
                    ? new SolidColorBrush(Color.FromRgb(100, 116, 139))
                    : new SolidColorBrush(Color.FromRgb(49, 46, 129)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0)
            };

            string capturedId = fx.Id;
            pill.MouseLeftButtonDown += (_, args) =>
            {
                if (args.ClickCount >= 2)
                {
                    Clip? target = _project.FindClip(capturedId);
                    if (target is not null)
                    {
                        Timeline.SelectedClipId = capturedId;
                        RefreshClipInspector();
                        EditEffectClip(target);
                    }
                }
                else
                {
                    Timeline.SelectedClipId = capturedId;
                    RefreshClipInspector();
                }
                args.Handled = true;
            };

            var removeBtn = new Button
            {
                Content = "×",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(4, 0, 4, 0),
                Margin = new Thickness(0),
                MinWidth = 16,
                MinHeight = 16,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                ToolTip = $"Remove {label}",
                Cursor = Cursors.Hand
            };
            removeBtn.Click += (_, args) =>
            {
                args.Handled = true;
                ExecuteEditCommand(new DeleteClipCommand(capturedId, closeUp: false));
            };

            row.Children.Add(textBtn);
            row.Children.Add(removeBtn);
            pill.Child = row;
            AppliedEffectsWrap.Children.Add(pill);
        }
    }

    private void ApplyExactLengthFromInspector()
    {
        if (_suppressInspectorEvents) return;
        Clip? clip = GetSelectedClip();
        if (clip is null) return;

        if (!double.TryParse(ClipLengthBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) || sec <= 0)
        {
            RefreshClipInspector();
            return;
        }

        long requested = Flicks.FromSeconds(sec);
        long clamped = TimelineEditRules.ComputeTrimEnd(_project, clip, requested, ripple: false);
        if (clamped != clip.Duration)
        {
            ExecuteEditCommand(new TrimEndCommand(clip.Id, requested, ripple: false, $"Set length to {sec:0.##}s"));
        }
        else
        {
            RefreshClipInspector();
        }
    }

    private void ApplyFadesFromInspector()
    {
        if (_suppressInspectorEvents) return;
        Clip? clip = GetSelectedClip();
        if (clip is null) return;

        long fadeIn = double.TryParse(FadeInBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double fi) && fi >= 0
            ? Flicks.FromSeconds(fi)
            : clip.FadeInDuration;
        long fadeOut = double.TryParse(FadeOutBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double fo) && fo >= 0
            ? Flicks.FromSeconds(fo)
            : clip.FadeOutDuration;

        if (fadeIn != clip.FadeInDuration || fadeOut != clip.FadeOutDuration)
        {
            ExecuteEditCommand(new UpdateClipPropertiesCommand(clip.Id, fadeIn: fadeIn, fadeOut: fadeOut, description: "Update clip fades"));
        }
    }

    private void ShowTimelineContextMenu(Clip? clip, TimelineGap? gap, CrossfadeRegion? trans, TrackKind track, long timeFlicks)
    {
        var menu = new ContextMenu();

        if (trans.HasValue)
        {
            CrossfadeRegion cf = trans.Value;
            menu.Items.Add(MakeMenuItem("Edit Transition Parameters...", () => EditTransitionRegion(cf)));
            menu.Items.Add(new Separator());
            var typeMenu = new MenuItem { Header = $"Transition Type ({cf.EffectiveConfig.FormatLabel(cf.Duration)})" };
            foreach (var group in TransitionCatalog.Presets.GroupBy(p => p.Category))
            {
                var catMenu = new MenuItem { Header = group.Key };
                foreach (TransitionPreset preset in group)
                {
                    TransitionConfig presetCfg = preset.Config.Clone();
                    catMenu.Items.Add(MakeMenuItem(preset.DisplayName,
                        () => ExecuteEditCommand(new SetTransitionCommand(cf.IncomingClip.Id, presetCfg.Kind, config: presetCfg))));
                }
                typeMenu.Items.Add(catMenu);
            }
            menu.Items.Add(typeMenu);

            var durMenu = new MenuItem { Header = $"Duration ({Flicks.ToSeconds(cf.Duration):0.0}s)" };
            foreach (double sec in new[] { 0.5, 1.0, 1.5, 2.0 })
            {
                durMenu.Items.Add(MakeMenuItem($"{sec:0.0} seconds",
                    () => ExecuteEditCommand(new SetTransitionCommand(cf.IncomingClip.Id, cf.Kind, Flicks.FromSeconds(sec)))));
            }
            menu.Items.Add(durMenu);
            menu.Items.Add(new Separator());
            menu.Items.Add(MakeMenuItem("Remove Transition",
                () => ExecuteEditCommand(new SetTransitionCommand(cf.IncomingClip.Id, TransitionType.Crossfade, desiredOverlapFlicks: 0))));
        }
        else if (clip is not null)
        {
            MediaItem? media = _project.FindMedia(clip.MediaId);

            menu.Items.Add(MakeMenuItem("Split at Playhead (S)", () => Split_Click(this, new RoutedEventArgs())));
            menu.Items.Add(MakeMenuItem("Set Exact Length...", () => SetExactLengthMenu_Click(this, new RoutedEventArgs())));

            if (clip.Track == TrackKind.Title)
            {
                menu.Items.Add(MakeMenuItem("Edit Title...", () => EditTitleClip(clip)));
            }
            else if (clip.Track == TrackKind.Effect)
            {
                menu.Items.Add(MakeMenuItem("Edit Effect Parameters...", () => EditEffectClip(clip)));
                menu.Items.Add(MakeMenuItem(clip.Muted ? "Enable Effect" : "Bypass (Mute) Effect",
                    () => ExecuteEditCommand(new UpdateClipPropertiesCommand(clip.Id, muted: !clip.Muted, description: clip.Muted ? "Enable effect" : "Bypass effect"))));
            }
            else
            {
                if (_project.CanSlipClip(clip, out _))
                    menu.Items.Add(MakeMenuItem("Toggle Slip Mode (Alt+Drag)", () => ToggleSlipMode_Click(this, new RoutedEventArgs())));

                if (!string.IsNullOrEmpty(clip.LinkedClipId))
                    menu.Items.Add(MakeMenuItem("Unlink Audio", () => ExecuteEditCommand(new UnlinkAudioCommand(clip.Id))));

                if (clip.Track == TrackKind.Video)
                {
                    menu.Items.Add(MakeMenuItem(clip.FillAndCrop ? "Fit with Black Bars" : "Fill and Crop",
                        () => ExecuteEditCommand(new UpdateClipPropertiesCommand(clip.Id, fillAndCrop: !clip.FillAndCrop, description: "Toggle Fill and Crop"))));

                    var fxMenu = new MenuItem { Header = "Add Effect on Effects Track" };
                    foreach (var group in EffectCatalog.Presets.GroupBy(p => p.Category))
                    {
                        var catMenu = new MenuItem { Header = group.Key };
                        foreach (EffectPreset preset in group)
                        {
                            EffectConfig presetCfg = preset.Config.Clone();
                            catMenu.Items.Add(MakeMenuItem(
                                preset.DisplayName,
                                () => AddEffectToEffectsTrack(presetCfg, clip.TimelineStart, clip.Duration, clip.Id)));
                        }
                        fxMenu.Items.Add(catMenu);
                    }
                    menu.Items.Add(fxMenu);
                }

                menu.Items.Add(MakeMenuItem(clip.Muted ? "Unmute" : "Mute",
                    () => ExecuteEditCommand(new UpdateClipPropertiesCommand(clip.Id, muted: !clip.Muted, description: clip.Muted ? "Unmute clip" : "Mute clip"))));

                if (media?.IsMissing == true)
                    menu.Items.Add(MakeMenuItem("Find Missing File...", () => RelinkMediaItem(media)));
            }

            menu.Items.Add(new Separator());
            menu.Items.Add(MakeMenuItem("Delete (Del)", () => ExecuteEditCommand(new DeleteClipCommand(clip.Id, closeUp: false))));
            if (clip.Track == TrackKind.Video)
                menu.Items.Add(MakeMenuItem("Delete and Close Up (Shift+Del)", () => ExecuteEditCommand(new DeleteClipCommand(clip.Id, closeUp: true))));
        }
        else if (gap.HasValue)
        {
            TimelineGap g = gap.Value;
            menu.Items.Add(MakeMenuItem($"Close Gap ({Flicks.ToSeconds(g.DurationFlicks):0.00}s)",
                () => ExecuteEditCommand(new CloseGapCommand(g.StartFlicks, g.EndFlicks))));
            menu.Items.Add(MakeMenuItem("Close All Gaps", () => ExecuteEditCommand(new CloseAllGapsCommand())));
        }
        else
        {
            menu.Items.Add(MakeMenuItem("Add Title Here...", () => AddTitleAt(timeFlicks)));
            if (_project.GetVideoGaps().Count > 0)
                menu.Items.Add(MakeMenuItem("Close All Gaps", () => ExecuteEditCommand(new CloseAllGapsCommand())));
        }

        menu.PlacementTarget = Timeline;
        menu.IsOpen = true;
    }

    private static MenuItem MakeMenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    // ---------------- MENU & BUTTON HANDLERS ----------------

    private void NewProject_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardIfDirty()) return;
        LoadProjectObject(new Project(), null, markDirty: false);
        _autosave.ClearRecovery();
        StatusText.Text = "New project created.";
    }

    private static bool IsProjectOrMovieMakerFile(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Equals(".meproj", StringComparison.OrdinalIgnoreCase)
            || MovieMakerImporter.IsMovieMakerProjectFile(path);
    }

    private void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardIfDirty()) return;
        var dlg = new OpenFileDialog
        {
            Title = "Open Project",
            Filter = "All Supported Projects (*.meproj;*.wlmp;*.mswmm;*.json)|*.meproj;*.wlmp;*.mswmm;*.json|Movie Editor Project (*.meproj;*.json)|*.meproj;*.json|Windows Movie Maker (*.wlmp;*.mswmm)|*.wlmp;*.mswmm|All Files|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;
        OpenProjectPath(dlg.FileName);
    }

    private void ImportMovieMakerProject_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardIfDirty()) return;
        var dlg = new OpenFileDialog
        {
            Title = "Import Windows Movie Maker Project",
            Filter = "Windows Movie Maker Projects (*.wlmp;*.mswmm)|*.wlmp;*.mswmm|Windows Live Movie Maker (*.wlmp)|*.wlmp|Classic Movie Maker (*.mswmm)|*.mswmm|All Files|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;
        OpenProjectPath(dlg.FileName);
    }

    private void OpenProjectPath(string filePath)
    {
        try
        {
            if (MovieMakerImporter.IsMovieMakerProjectFile(filePath))
            {
                MovieMakerImportResult imported = MovieMakerImporter.ImportFromFile(filePath);
                RefineImportedMovieMakerMedia(imported.Project);
                // Keep _currentProjectPath null so Save prompts for a new .meproj and never overwrites the legacy file
                LoadProjectObject(imported.Project, projectPath: null, markDirty: true);
                if (_project.GetVideoClipsOrdered().Count > 0 || _project.Clips.Count > 0)
                    Timeline.ZoomToFit();
                _autosave.ClearRecovery();

                string relocNote = imported.RelocatedMediaCount > 0
                    ? $", auto-located {imported.RelocatedMediaCount} moved file(s) in folder"
                    : "";
                string missingNote = imported.MissingMediaCount > 0
                    ? $", {imported.MissingMediaCount} missing (use Relink Missing Media)"
                    : "";
                StatusText.Text = $"Imported {imported.SourceFormat} '{Path.GetFileName(filePath)}' " +
                                  $"({imported.Project.Media.Count} media, {imported.Project.Clips.Count} timeline items{relocNote}{missingNote}).";
            }
            else
            {
                Project loaded = ProjectSerializer.LoadFromFile(filePath);
                LoadProjectObject(loaded, filePath, markDirty: false);
                if (_project.GetVideoClipsOrdered().Count > 0 || _project.Clips.Count > 0)
                    Timeline.ZoomToFit();
                _autosave.ClearRecovery();
                StatusText.Text = $"Opened {Path.GetFileName(filePath)}";
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open project:\n{ex.Message}", "Open Project", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Refines imported Movie Maker media items by probing real stream metadata (codecs, sample rate,
    /// rotation, audio presence) via FFmpeg so playback &amp; export match the actual source files cleanly.
    /// </summary>
    private static void RefineImportedMovieMakerMedia(Project project)
    {
        bool fpsSetFromProbe = false;
        foreach (MediaItem media in project.Media)
        {
            if (media.IsMissing || !File.Exists(media.FilePath)) continue;
            try
            {
                MediaItem probed = MediaProber.Probe(media.FilePath);
                media.Width = probed.Width;
                media.Height = probed.Height;
                media.RotationDegrees = probed.RotationDegrees;
                media.FrameRate = probed.FrameRate;
                media.HasVideo = probed.HasVideo;
                media.HasAudio = probed.HasAudio;
                media.AudioSampleRate = probed.AudioSampleRate;
                media.AudioChannels = probed.AudioChannels;
                media.VideoCodec = probed.VideoCodec;
                media.AudioCodec = probed.AudioCodec;
                media.IsHdr = probed.IsHdr;
                media.IsStillImage = probed.IsStillImage;
                if (probed.DurationFlicks > 0 && !probed.IsStillImage)
                    media.DurationFlicks = probed.DurationFlicks;

                if (!fpsSetFromProbe && probed.HasVideo && !probed.IsStillImage)
                {
                    if (probed.FrameRate.Numerator > 0 && probed.FrameRate.Denominator > 0)
                        project.FrameRate = probed.FrameRate;
                    if (probed.Width > 0 && probed.Height > 0)
                    {
                        project.Width = probed.Width;
                        project.Height = probed.Height;
                    }
                    fpsSetFromProbe = true;
                }

                // If the source actually has no audio stream, remove any speculative linked Audio clip
                if (!probed.HasAudio)
                {
                    foreach (Clip v in project.Clips.Where(c => c.MediaId == media.Id && c.Track == TrackKind.Video && !string.IsNullOrEmpty(c.LinkedClipId)).ToList())
                    {
                        project.Clips.RemoveAll(c => c.Id == v.LinkedClipId);
                        v.LinkedClipId = null;
                    }
                }
            }
            catch
            {
                // Keep XML-derived metadata if a file fails to probe
            }
        }
    }

    private void SaveProject_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentProjectPath))
        {
            SaveProjectAs_Click(sender, e);
            return;
        }
        SaveProjectToPath(_currentProjectPath);
    }

    private void SaveProjectAs_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Save Project As",
            Filter = "Movie Editor Project (*.meproj)|*.meproj",
            DefaultExt = ".meproj",
            FileName = string.IsNullOrEmpty(_currentProjectPath) ? "project.meproj" : Path.GetFileName(_currentProjectPath)
        };
        if (dlg.ShowDialog(this) != true) return;
        SaveProjectToPath(dlg.FileName);
    }

    private void SaveProjectToPath(string path)
    {
        try
        {
            ProjectSerializer.SaveToFile(_project, path);
            _currentProjectPath = path;
            _isDirty = false;
            _autosave.ClearRecovery();
            UpdateWindowTitle();
            StatusText.Text = $"Saved project to {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Save failed:\n{ex.Message}", "Save Project", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ImportMedia_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Media",
            Multiselect = true,
            Filter = "Media Files|*.mp4;*.mkv;*.webm;*.mov;*.avi;*.wmv;*.mpg;*.mpeg;*.m4v;*.ts;*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg|All Files|*.*"
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            ImportFiles(dlg.FileNames, addToTimeline: true);
        }
    }

    private void ImportMusic_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Music / Audio",
            Multiselect = true,
            Filter = "Audio Files|*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg;*.wma;*.opus|All Files|*.*"
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            ImportFiles(dlg.FileNames, addToTimeline: true, targetTrack: TrackKind.Music);
        }
    }

    private void SaveMovie_Click(object sender, RoutedEventArgs e)
    {
        if (_project.GetTotalDuration() <= 0)
        {
            MessageBox.Show(this, "Add at least one clip to the timeline before saving a movie.", "Save Movie", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _engine?.Pause();
        string? suggestedDir = string.IsNullOrEmpty(_currentProjectPath) ? null : Path.GetDirectoryName(_currentProjectPath);
        var dlg = new ExportDialog(_project, suggestedDir) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Result is not null)
        {
            StatusText.Text =
                $"Saved movie: {Path.GetFileName(dlg.Result.OutputPath)} " +
                $"({dlg.Result.FramesEncoded} frames via {dlg.Result.VideoEncoderUsed} in {dlg.Result.Elapsed.TotalSeconds:0.1}s)";
        }
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (!_undo.CanUndo) return;
        _engine?.Pause();
        string? desc = _undo.NextUndoDescription;
        _undo.Undo(_project);
        _isDirty = true;
        _renderer?.InvalidateCaches();
        RefreshAfterProjectStructureChange(seekTo: _engine?.CurrentTimeFlicks ?? 0);
        StatusText.Text = $"Undid: {desc}";
    }

    private void Redo_Click(object sender, RoutedEventArgs e)
    {
        if (!_undo.CanRedo) return;
        _engine?.Pause();
        string? desc = _undo.NextRedoDescription;
        _undo.Redo(_project);
        _isDirty = true;
        _renderer?.InvalidateCaches();
        RefreshAfterProjectStructureChange(seekTo: _engine?.CurrentTimeFlicks ?? 0);
        StatusText.Text = $"Redid: {desc}";
    }

    private void Split_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        if (_engine.IsPlaying) _engine.Pause();

        long playhead = _engine.CurrentTimeFlicks;
        Clip? target = GetSelectedClip();
        if (target is null || !target.ContainsTimelineTime(playhead))
        {
            target = _project.FindVideoClipAt(playhead);
        }

        if (target is null)
        {
            StatusText.Text = "No clip under the playhead to split.";
            return;
        }

        var cmd = new SplitClipCommand(target.Id, playhead);
        ExecuteEditCommand(cmd);
        if (!cmd.DidSplit)
        {
            // Pop no-op split from undo cleanly
            _undo.Undo(_project);
            UpdateUndoRedoUi();
            StatusText.Text = "Move the playhead inside the clip (not on its first or last frame) to split.";
        }
        else if (cmd.RightClipId is not null)
        {
            Timeline.SelectedClipId = cmd.RightClipId;
            RefreshClipInspector();
        }
    }

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        // If focus is in the Imported Media bin and a media item is selected, remove it from the project
        if (MediaGrid.IsKeyboardFocusWithin && MediaGrid.SelectedItem is MediaBinItem)
        {
            RemoveSelectedMedia_Click(sender, e);
            return;
        }

        CrossfadeRegion? trans = GetSelectedTransition();
        if (trans.HasValue)
        {
            Timeline.SelectedTransitionIncomingClipId = null;
            ExecuteEditCommand(new SetTransitionCommand(trans.Value.IncomingClip.Id, TransitionType.Crossfade, desiredOverlapFlicks: 0));
            return;
        }

        if (Timeline.SelectedGap.HasValue)
        {
            TimelineGap g = Timeline.SelectedGap.Value;
            Timeline.SelectedGap = null;
            ExecuteEditCommand(new CloseGapCommand(g.StartFlicks, g.EndFlicks));
            return;
        }

        Clip? clip = GetSelectedClip();
        if (clip is null) return;
        Timeline.SelectedClipId = null;
        ExecuteEditCommand(new DeleteClipCommand(clip.Id, closeUp: false));
    }

    private void DeleteAndCloseUp_Click(object sender, RoutedEventArgs e)
    {
        Clip? clip = GetSelectedClip();
        if (clip is null) return;
        Timeline.SelectedClipId = null;
        ExecuteEditCommand(new DeleteClipCommand(clip.Id, closeUp: true));
    }

    private void CloseSelectedGap_Click(object sender, RoutedEventArgs e)
    {
        if (Timeline.SelectedGap.HasValue)
        {
            TimelineGap g = Timeline.SelectedGap.Value;
            Timeline.SelectedGap = null;
            ExecuteEditCommand(new CloseGapCommand(g.StartFlicks, g.EndFlicks));
            return;
        }

        // If playhead is inside a gap, close that gap!
        long now = _engine?.CurrentTimeFlicks ?? 0;
        var gapAtPlayhead = _project.GetVideoGaps().FirstOrDefault(g => now >= g.StartFlicks && now <= g.EndFlicks);
        if (gapAtPlayhead.DurationFlicks > 0)
        {
            ExecuteEditCommand(new CloseGapCommand(gapAtPlayhead.StartFlicks, gapAtPlayhead.EndFlicks));
        }
        else
        {
            StatusText.Text = "Click a gap on the Video track first (or use Clip -> Close All Gaps).";
        }
    }

    private void CloseAllGaps_Click(object sender, RoutedEventArgs e)
    {
        if (_project.GetVideoGaps().Count == 0)
        {
            StatusText.Text = "There are no gaps on the Video track.";
            return;
        }
        Timeline.SelectedGap = null;
        ExecuteEditCommand(new CloseAllGapsCommand());
    }

    private void AddTitle_Click(object sender, RoutedEventArgs e) =>
        AddTitleAt(_engine?.CurrentTimeFlicks ?? 0);

    private void AddTitleAt(long timelineStart)
    {
        var dlg = new TitleEditorDialog(new TitleStyle { Text = "My Title" }, Flicks.FromSeconds(0.4), Flicks.FromSeconds(0.4))
        {
            Owner = this
        };
        if (dlg.ShowDialog() != true) return;

        var clip = new Clip
        {
            Id = $"title-{Guid.NewGuid():N}",
            MediaId = string.Empty,
            Track = TrackKind.Title,
            TimelineStart = Math.Max(0, _project.FrameRate.SnapToFrame(timelineStart)),
            Duration = Project.DefaultTitleDuration,
            FadeInDuration = dlg.ResultFadeInFlicks,
            FadeOutDuration = dlg.ResultFadeOutFlicks,
            Title = dlg.ResultStyle
        };
        ExecuteEditCommand(new AddClipCommand("Add Title Overlay", [clip]));
        Timeline.SelectedClipId = clip.Id;
        RefreshClipInspector();
    }

    private void EditSelectedTitle_Click(object sender, RoutedEventArgs e)
    {
        Clip? clip = GetSelectedClip();
        if (clip is not null && clip.Track == TrackKind.Title)
            EditTitleClip(clip);
    }

    private void EditTitleClip(Clip clip)
    {
        var dlg = new TitleEditorDialog(clip.Title, clip.FadeInDuration, clip.FadeOutDuration) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        ExecuteEditCommand(new UpdateClipPropertiesCommand(
            clip.Id,
            fadeIn: dlg.ResultFadeInFlicks,
            fadeOut: dlg.ResultFadeOutFlicks,
            title: dlg.ResultStyle,
            description: "Edit Title Overlay"));
    }

    private void SetExactLengthMenu_Click(object sender, RoutedEventArgs e)
    {
        if (GetSelectedClip() is null)
        {
            StatusText.Text = "Select a clip first to set its exact length.";
            return;
        }
        ClipLengthBox.Focus();
        ClipLengthBox.SelectAll();
    }

    private void UnlinkAudio_Click(object sender, RoutedEventArgs e)
    {
        Clip? clip = GetSelectedClip();
        if (clip is null || string.IsNullOrEmpty(clip.LinkedClipId)) return;
        ExecuteEditCommand(new UnlinkAudioCommand(clip.Id));
    }

    private void ToggleMute_Click(object sender, RoutedEventArgs e)
    {
        Clip? clip = GetSelectedClip();
        if (clip is null) return;
        ExecuteEditCommand(new UpdateClipPropertiesCommand(clip.Id, muted: !clip.Muted, description: clip.Muted ? "Unmute clip" : "Mute clip"));
    }

    private void ToggleFillAndCrop_Click(object sender, RoutedEventArgs e)
    {
        Clip? clip = GetSelectedClip();
        if (clip is null || clip.Track != TrackKind.Video) return;
        ExecuteEditCommand(new UpdateClipPropertiesCommand(clip.Id, fillAndCrop: !clip.FillAndCrop, description: "Toggle Fill and Crop"));
    }

    private void RelinkMissingMedia_Click(object sender, RoutedEventArgs e)
    {
        MediaItem? missing = _project.Media.FirstOrDefault(m => m.IsMissing);
        if (missing is null)
        {
            MessageBox.Show(this, "All media files in this project are present.", "Relink Missing Media", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        RelinkMediaItem(missing);
    }

    private void FindMissingFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string mediaId)
        {
            MediaItem? media = _project.FindMedia(mediaId);
            if (media is not null) RelinkMediaItem(media);
        }
    }

    private void RelinkMediaItem(MediaItem media)
    {
        var dlg = new OpenFileDialog
        {
            Title = $"Locate missing file: {media.DisplayName}",
            FileName = Path.GetFileName(media.FilePath),
            Filter = "All Media|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            MediaItem probed = MediaProber.Probe(dlg.FileName, media.Id);
            media.FilePath = probed.FilePath;
            media.DisplayName = probed.DisplayName;
            media.IsMissing = false;
            media.DurationFlicks = probed.DurationFlicks;
            media.Width = probed.Width;
            media.Height = probed.Height;
            media.HasVideo = probed.HasVideo;
            media.HasAudio = probed.HasAudio;
            media.VideoCodec = probed.VideoCodec;
            media.AudioCodec = probed.AudioCodec;

            _isDirty = true;
            _renderer?.InvalidateCaches();
            RebuildMediaBinFromProject();
            RefreshAfterProjectStructureChange(seekTo: _engine?.CurrentTimeFlicks ?? 0);
            StatusText.Text = $"Relinked '{media.DisplayName}'.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not relink file:\n{ex.Message}", "Relink Media", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ProjectSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ProjectSettingsDialog(_project) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        _engine?.Pause();
        _project.Width = dlg.ResultWidth;
        _project.Height = dlg.ResultHeight;
        _project.FrameRate = dlg.ResultFrameRate;
        _isDirty = true;

        InitializeEngineForCurrentProject();
        RefreshAfterProjectStructureChange(seekTo: _engine?.CurrentTimeFlicks ?? 0);
        StatusText.Text = $"Project updated to {_project.Width}×{_project.Height} @ {_project.FrameRate}.";
    }

    private void Shortcuts_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ShortcutsDialog(_shortcuts) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        _shortcuts = dlg.ResultConfig;
        _shortcuts.Save();
        StatusText.Text = "Keyboard shortcuts saved.";
    }

    private void CollectionsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MediaBinPanel is null || TransitionsPanel is null || EffectsPanel is null) return;
        string? tag = (CollectionsList.SelectedItem as ListBoxItem)?.Tag as string;
        bool showMedia = string.Equals(tag, "Media", StringComparison.OrdinalIgnoreCase);
        bool showTransitions = string.Equals(tag, "Transitions", StringComparison.OrdinalIgnoreCase);
        bool showEffects = string.Equals(tag, "Effects", StringComparison.OrdinalIgnoreCase);

        MediaBinPanel.Visibility = showMedia ? Visibility.Visible : Visibility.Collapsed;
        EmptyMediaHint.Visibility = showMedia && _mediaBinItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TransitionsPanel.Visibility = showTransitions ? Visibility.Visible : Visibility.Collapsed;
        EffectsPanel.Visibility = showEffects ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------- TRANSITIONS & EFFECTS GALLERIES ----------------

    private void PopulateTransitionsAndEffectsGalleries()
    {
        _allTransitionItems = TransitionCatalog.Presets
            .Select(p => new TransitionGalleryItem(p.Config.Clone(), p.DisplayName, p.Category))
            .ToList();
        _allEffectItems = EffectCatalog.Presets
            .Select(p => new EffectGalleryItem(p.Config.Clone(), p.DisplayName, p.Category))
            .ToList();

        TransitionsHeaderText.Text = $"Transitions ({_allTransitionItems.Count})";
        EffectsHeaderText.Text = $"Effects ({_allEffectItems.Count})";
        TransitionsGrid.ItemsSource = _allTransitionItems;
        EffectsGrid.ItemsSource = _allEffectItems;

        // Render crisp live preview thumbnails off the UI thread so startup remains instant
        var transSnapshot = _allTransitionItems.ToList();
        var fxSnapshot = _allEffectItems.ToList();
        Task.Run(() =>
        {
            const int w = 96;
            const int h = 54;
            VideoFrame baseA = BuildSampleSceneFrame(w, h, warm: false);
            VideoFrame baseB = BuildSampleSceneFrame(w, h, warm: true);

            foreach (var item in transSnapshot)
            {
                var frameA = new VideoFrame(w, h);
                var frameB = new VideoFrame(w, h);
                Buffer.BlockCopy(baseA.Data, 0, frameA.Data, 0, baseA.Data.Length);
                Buffer.BlockCopy(baseB.Data, 0, frameB.Data, 0, baseB.Data.Length);
                double sampleP = item.Config.Kind == TransitionType.FadeThroughBlack ? 0.35 : 0.50;
                FrameCompositor.BlendTransitionInPlace(frameA, frameB, sampleP, item.Config);
                var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, frameA.Data, frameA.Stride);
                bmp.Freeze();
                Dispatcher.BeginInvoke(() => item.Thumbnail = bmp);
            }

            foreach (var item in fxSnapshot)
            {
                var sample = new VideoFrame(w, h);
                Buffer.BlockCopy(baseB.Data, 0, sample.Data, 0, baseB.Data.Length);
                double sampleProgress = item.Config.Kind == VideoEffectKind.FadeColor ? 0.45
                    : (item.Config.Kind == VideoEffectKind.Rotate && item.Config.GetParam("spinTurns") > 0 ? 0.12
                    : (item.Config.Kind == VideoEffectKind.HueCycle ? 0.35 : 0.65));
                FrameCompositor.ApplyEffect(sample, item.Config, 1.0, Flicks.FromSeconds(1.0), sampleProgress);
                var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, sample.Data, sample.Stride);
                bmp.Freeze();
                Dispatcher.BeginInvoke(() => item.Thumbnail = bmp);
            }
        });
    }

    private void TransitionsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        string q = TransitionsSearchBox.Text.Trim();
        TransitionsGrid.ItemsSource = string.IsNullOrEmpty(q)
            ? _allTransitionItems
            : _allTransitionItems.Where(t =>
                t.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                t.Category.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void EffectsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        string q = EffectsSearchBox.Text.Trim();
        EffectsGrid.ItemsSource = string.IsNullOrEmpty(q)
            ? _allEffectItems
            : _allEffectItems.Where(fx =>
                fx.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                fx.Category.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private static VideoFrame BuildSampleSceneFrame(int w, int h, bool warm)
    {
        var f = new VideoFrame(w, h);
        byte[] d = f.Data;
        double cx = w * 0.62, cy = h * 0.45;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * f.Stride + x * 4;
                double dx = (x - cx) / w;
                double dy = (y - cy) / h;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                double angle = Math.Atan2(dy, dx);
                double petal = 0.5 + 0.5 * Math.Cos(angle * 8.0);

                if (warm)
                {
                    // Warm orange-red blossom pattern (nod to Movie Maker 6's iconic flower icon!)
                    double glow = Math.Clamp(1.0 - dist * 1.4, 0, 1);
                    byte r = (byte)Math.Clamp((int)(140 + 115 * glow + 30 * petal * glow), 0, 255);
                    byte g = (byte)Math.Clamp((int)(35 + 125 * glow * petal + 40 * (1.0 - (double)y / h)), 0, 255);
                    byte b = (byte)Math.Clamp((int)(18 + 30 * (1.0 - glow)), 0, 255);
                    d[i] = b; d[i + 1] = g; d[i + 2] = r; d[i + 3] = 255;
                }
                else
                {
                    // Cool blue-teal sky & hills pattern for outgoing transition frame
                    double horizon = (double)y / h;
                    bool hill = horizon > 0.58 + 0.08 * Math.Sin(x * 0.06);
                    byte r = hill ? (byte)28 : (byte)(40 + 60 * horizon);
                    byte g = hill ? (byte)95 : (byte)(120 + 60 * (1.0 - horizon));
                    byte b = hill ? (byte)135 : (byte)(210 - 30 * horizon);
                    d[i] = b; d[i + 1] = g; d[i + 2] = r; d[i + 3] = 255;
                }
            }
        }
        return f;
    }

    private void Gallery_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _mediaDragStart = e.GetPosition(this);
        _mediaDragArmed = true;
    }

    private void TransitionsGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_mediaDragArmed || e.LeftButton != MouseButtonState.Pressed) return;
        Point pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _mediaDragStart.X) < 6 && Math.Abs(pos.Y - _mediaDragStart.Y) < 6) return;

        _mediaDragArmed = false;
        if (TransitionsGrid.SelectedItem is TransitionGalleryItem item)
        {
            DragDrop.DoDragDrop(TransitionsGrid, new DataObject("MovieEditor.TransitionConfig", item.Config.Clone()), DragDropEffects.Copy);
        }
    }

    private void EffectsGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_mediaDragArmed || e.LeftButton != MouseButtonState.Pressed) return;
        Point pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _mediaDragStart.X) < 6 && Math.Abs(pos.Y - _mediaDragStart.Y) < 6) return;

        _mediaDragArmed = false;
        if (EffectsGrid.SelectedItem is EffectGalleryItem item)
        {
            DragDrop.DoDragDrop(EffectsGrid, new DataObject("MovieEditor.EffectConfig", item.Config.Clone()), DragDropEffects.Copy);
        }
    }

    private void TransitionsGrid_DoubleClick(object sender, MouseButtonEventArgs e) => ApplySelectedTransition_Click(sender, e);
    private void EffectsGrid_DoubleClick(object sender, MouseButtonEventArgs e) => ApplySelectedEffect_Click(sender, e);

    private void ApplySelectedTransition_Click(object sender, RoutedEventArgs e)
    {
        if (TransitionsGrid.SelectedItem is not TransitionGalleryItem item)
        {
            StatusText.Text = "Select a transition first.";
            return;
        }

        var videos = _project.GetVideoClipsOrdered();
        if (videos.Count < 2)
        {
            StatusText.Text = "Add at least two video clips to apply a transition between them.";
            return;
        }

        // Apply to selected clip's incoming cut if it isn't clip 0; otherwise nearest cut to playhead!
        Clip? sel = GetSelectedClip();
        Clip? targetIncoming = null;
        if (sel is not null && sel.Track == TrackKind.Video && videos[0].Id != sel.Id)
        {
            targetIncoming = sel;
        }
        else
        {
            long now = _engine?.CurrentTimeFlicks ?? 0;
            targetIncoming = FindNearestIncomingClipForTransition(videos, now);
        }

        if (targetIncoming is null) return;
        ApplyTransitionToIncomingClip(targetIncoming, item.Config.Clone());
    }

    private void Timeline_TransitionDropped(TransitionConfig config, long dropTimeFlicks)
    {
        var videos = _project.GetVideoClipsOrdered();
        if (videos.Count < 2)
        {
            StatusText.Text = "Add at least two video clips before dropping a transition.";
            return;
        }

        Clip targetIncoming = FindNearestIncomingClipForTransition(videos, dropTimeFlicks);
        ApplyTransitionToIncomingClip(targetIncoming, config);
    }

    private static Clip FindNearestIncomingClipForTransition(IReadOnlyList<Clip> orderedVideos, long timeFlicks)
    {
        Clip best = orderedVideos[1];
        long bestDist = Math.Abs(orderedVideos[1].TimelineStart - timeFlicks);
        for (int i = 2; i < orderedVideos.Count; i++)
        {
            long d = Math.Abs(orderedVideos[i].TimelineStart - timeFlicks);
            if (d < bestDist)
            {
                bestDist = d;
                best = orderedVideos[i];
            }
        }
        return best;
    }

    private void ApplyTransitionToIncomingClip(Clip incoming, TransitionConfig config)
    {
        if (!Timeline.VideoExpanded) Timeline.VideoExpanded = true;
        var existing = _project.GetCrossfades().FirstOrDefault(cf => cf.IncomingClip.Id == incoming.Id);
        long? desiredOverlap = existing.Duration > 0 ? null : Flicks.FromSeconds(1.0);
        ExecuteEditCommand(new SetTransitionCommand(incoming.Id, config.Kind, desiredOverlap, config));
        Timeline.SelectedTransitionIncomingClipId = incoming.Id;
        RefreshClipInspector();
        string label = !string.IsNullOrWhiteSpace(config.PresetName)
            ? config.PresetName!
            : SetTransitionCommand.FormatTransitionName(config.Kind);
        StatusText.Text = $"Applied {label} — click or double-click the transition bar to tweak its settings.";
    }

    private void RefreshTransitionInspector(CrossfadeRegion cf)
    {
        _suppressInspectorEvents = true;
        try
        {
            TransitionInspectorPanel.Visibility = Visibility.Visible;
            if (TransitionTypeCombo.Items.Count == 0)
            {
                foreach (TransitionType k in Enum.GetValues<TransitionType>())
                    TransitionTypeCombo.Items.Add(new ComboBoxItem { Content = SetTransitionCommand.FormatTransitionName(k), Tag = k });
            }

            foreach (ComboBoxItem item in TransitionTypeCombo.Items)
            {
                if (item.Tag is TransitionType k && k == cf.Kind)
                {
                    TransitionTypeCombo.SelectedItem = item;
                    break;
                }
            }

            TransitionDurationBox.Text = Flicks.ToSeconds(cf.Duration).ToString("0.##", CultureInfo.InvariantCulture);

            TransitionConfig cfg = cf.EffectiveConfig;
            TransitionParameterSpec? primary = TransitionCatalog.GetPrimaryParameter(cf.Kind);
            _activeInspectorTransitionParam = primary;
            if (primary is not null && !primary.IsBoolean)
            {
                TransitionParamLabel.Visibility = Visibility.Visible;
                TransitionParamSlider.Visibility = Visibility.Visible;
                TransitionParamValueText.Visibility = Visibility.Visible;
                TransitionParamLabel.Text = $"{primary.Label}:";
                TransitionParamSlider.Minimum = primary.Min;
                TransitionParamSlider.Maximum = primary.Max;
                TransitionParamSlider.TickFrequency = primary.Step;
                double val = cfg.GetParam(primary.Key);
                TransitionParamSlider.Value = val;
                TransitionParamValueText.Text = $"{val:0}{primary.Unit}";
            }
            else
            {
                TransitionParamLabel.Visibility = Visibility.Collapsed;
                TransitionParamSlider.Visibility = Visibility.Collapsed;
                TransitionParamValueText.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _suppressInspectorEvents = false;
        }
    }

    private void TransitionTypeCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressInspectorEvents) return;
        CrossfadeRegion? cf = GetSelectedTransition();
        if (!cf.HasValue) return;
        if (TransitionTypeCombo.SelectedItem is ComboBoxItem item && item.Tag is TransitionType kind && kind != cf.Value.Kind)
        {
            ExecuteEditCommand(new SetTransitionCommand(cf.Value.IncomingClip.Id, kind, config: TransitionCatalog.CreateDefault(kind)));
        }
    }

    private void ApplyTransitionDurationFromInspector()
    {
        if (_suppressInspectorEvents) return;
        CrossfadeRegion? cf = GetSelectedTransition();
        if (!cf.HasValue) return;

        if (!double.TryParse(TransitionDurationBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) || sec < 0)
        {
            RefreshClipInspector();
            return;
        }

        long requested = Flicks.FromSeconds(sec);
        if (Math.Abs(requested - cf.Value.Duration) >= _project.FrameRate.FlicksPerFrame / 2)
        {
            ExecuteEditCommand(new SetTransitionCommand(cf.Value.IncomingClip.Id, cf.Value.Kind, requested, cf.Value.EffectiveConfig));
        }
    }

    private void TransitionDurationBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { ApplyTransitionDurationFromInspector(); Timeline.Focus(); e.Handled = true; }
    }
    private void TransitionDurationBox_LostFocus(object sender, RoutedEventArgs e) => ApplyTransitionDurationFromInspector();

    private void TransitionParamSlider_MouseDown(object sender, MouseButtonEventArgs e)
    {
        CrossfadeRegion? cf = GetSelectedTransition();
        if (cf.HasValue) _transitionDragOriginal = cf.Value.EffectiveConfig.Clone();
    }

    private void TransitionParamSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _suppressInspectorEvents || _activeInspectorTransitionParam is null) return;
        CrossfadeRegion? cf = GetSelectedTransition();
        if (!cf.HasValue) return;

        Clip incoming = cf.Value.IncomingClip;
        incoming.TransitionInConfig ??= TransitionCatalog.CreateDefault(incoming.TransitionIn);
        double rounded = Math.Round(e.NewValue / _activeInspectorTransitionParam.Step) * _activeInspectorTransitionParam.Step;
        incoming.TransitionInConfig.SetParam(_activeInspectorTransitionParam.Key, rounded);
        TransitionParamValueText.Text = $"{rounded:0}{_activeInspectorTransitionParam.Unit}";

        _renderer?.InvalidateCaches();
        Timeline.InvalidateVisual();
        if (_engine is not null) _engine.Scrub(_engine.CurrentTimeFlicks);
    }

    private void TransitionParamSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_suppressInspectorEvents || _activeInspectorTransitionParam is null) return;
        CrossfadeRegion? cf = GetSelectedTransition();
        if (!cf.HasValue) return;

        Clip incoming = cf.Value.IncomingClip;
        TransitionConfig finalCfg = incoming.GetEffectiveTransitionIn().Clone();
        if (_transitionDragOriginal is not null)
        {
            incoming.TransitionInConfig = _transitionDragOriginal;
            _transitionDragOriginal = null;
        }
        ExecuteEditCommand(new SetTransitionCommand(incoming.Id, finalCfg.Kind, config: finalCfg));
    }

    private void EditSelectedTransition_Click(object sender, RoutedEventArgs e)
    {
        CrossfadeRegion? cf = GetSelectedTransition();
        if (cf.HasValue) EditTransitionRegion(cf.Value);
    }

    private void RemoveSelectedTransition_Click(object sender, RoutedEventArgs e)
    {
        CrossfadeRegion? cf = GetSelectedTransition();
        if (!cf.HasValue) return;
        Timeline.SelectedTransitionIncomingClipId = null;
        ExecuteEditCommand(new SetTransitionCommand(cf.Value.IncomingClip.Id, TransitionType.Crossfade, desiredOverlapFlicks: 0));
    }

    private void EditTransitionRegion(CrossfadeRegion cf)
    {
        Clip incoming = cf.IncomingClip;
        TransitionType origKind = incoming.TransitionIn;
        TransitionConfig origCfg = incoming.GetEffectiveTransitionIn().Clone();

        var dlg = new TransitionEditorDialog(
            origCfg,
            cf.Duration,
            onLiveChanged: liveCfg =>
            {
                incoming.TransitionIn = liveCfg.Kind;
                incoming.TransitionInConfig = liveCfg.Clone();
                _renderer?.InvalidateCaches();
                Timeline.InvalidateVisual();
                if (_engine is not null) _engine.Seek(_engine.CurrentTimeFlicks);
            })
        {
            Owner = this
        };

        bool? ok = dlg.ShowDialog();
        // Restore original before committing or cancelling so Undo captures the exact pre-dialog state
        incoming.TransitionIn = origKind;
        incoming.TransitionInConfig = origCfg;

        if (ok == true)
        {
            long? newDur = Math.Abs(dlg.ResultDurationFlicks - cf.Duration) >= _project.FrameRate.FlicksPerFrame / 2
                ? dlg.ResultDurationFlicks
                : null;
            ExecuteEditCommand(new SetTransitionCommand(incoming.Id, dlg.ResultConfig.Kind, newDur, dlg.ResultConfig));
        }
        else
        {
            _renderer?.InvalidateCaches();
            Timeline.InvalidateVisual();
            if (_engine is not null) _engine.Seek(_engine.CurrentTimeFlicks);
        }
    }

    private void ApplySelectedEffect_Click(object sender, RoutedEventArgs e)
    {
        if (EffectsGrid.SelectedItem is not EffectGalleryItem item)
        {
            StatusText.Text = "Select an effect first.";
            return;
        }

        long now = _engine?.CurrentTimeFlicks ?? 0;
        Clip? sel = GetSelectedClip();
        Clip? videoClip = sel?.Track == TrackKind.Video
            ? sel
            : (sel?.Track == TrackKind.Effect && !string.IsNullOrEmpty(sel.TargetVideoClipId)
                ? _project.FindClip(sel.TargetVideoClipId)
                : _project.FindVideoClipAt(now));

        if (videoClip is not null)
        {
            AddEffectToEffectsTrack(item.Config.Clone(), videoClip.TimelineStart, videoClip.Duration, videoClip.Id);
        }
        else
        {
            AddEffectToEffectsTrack(item.Config.Clone(), now, Project.DefaultEffectDuration, null);
        }
    }

    private void Timeline_EffectDropped(EffectConfig fx, string? targetVideoClipId, long dropTimeFlicks)
    {
        Clip? videoClip = targetVideoClipId is not null ? _project.FindClip(targetVideoClipId) : null;
        if (videoClip is not null && videoClip.Track == TrackKind.Video)
        {
            AddEffectToEffectsTrack(fx, videoClip.TimelineStart, videoClip.Duration, videoClip.Id);
        }
        else
        {
            AddEffectToEffectsTrack(fx, dropTimeFlicks, Project.DefaultEffectDuration, null);
        }
    }

    private void AddEffectToEffectsTrack(EffectConfig config, long startFlicks, long durationFlicks, string? targetVideoClipId = null)
    {
        if (!Timeline.VideoExpanded) Timeline.VideoExpanded = true;

        AddClipCommand cmd = EffectTrackHelper.CreateAddEffectClip(_project, config, startFlicks, durationFlicks, targetVideoClipId);
        ExecuteEditCommand(cmd);
        if (cmd.AddedClipIds.Count > 0)
        {
            Timeline.SelectedClipId = cmd.AddedClipIds[0];
            RefreshClipInspector();
        }
        string label = !string.IsNullOrWhiteSpace(config.PresetName)
            ? config.PresetName!
            : AddClipEffectCommand.FormatEffectName(config.Kind);
        StatusText.Text = $"Added {label} to Effects track — drag the slider or double-click to adjust settings.";
    }

    private void EditSelectedEffect_Click(object sender, RoutedEventArgs e)
    {
        Clip? clip = GetSelectedClip();
        if (clip is not null && clip.Track == TrackKind.Effect)
            EditEffectClip(clip);
    }

    private void EditEffectClip(Clip clip)
    {
        if (clip.Effect is null) return;
        EffectConfig original = clip.Effect.Clone();

        var dlg = new EffectEditorDialog(
            clip.Effect,
            clip.FadeInDuration,
            clip.FadeOutDuration,
            onLiveChanged: liveCfg =>
            {
                clip.Effect = liveCfg.Clone();
                _renderer?.InvalidateCaches();
                Timeline.InvalidateVisual();
                if (_engine is not null) _engine.Seek(_engine.CurrentTimeFlicks);
            })
        {
            Owner = this
        };

        bool? ok = dlg.ShowDialog();
        // Always restore original before executing (or cancelling) so Undo snapshots the true pre-dialog state!
        clip.Effect = original;
        if (ok == true)
        {
            ExecuteEditCommand(new UpdateClipPropertiesCommand(
                clip.Id,
                fadeIn: dlg.ResultFadeInFlicks,
                fadeOut: dlg.ResultFadeOutFlicks,
                effect: dlg.ResultConfig,
                description: $"Edit {AddClipEffectCommand.FormatEffectName(dlg.ResultConfig.Kind)}"));
        }
        else
        {
            _renderer?.InvalidateCaches();
            Timeline.InvalidateVisual();
            if (_engine is not null) _engine.Seek(_engine.CurrentTimeFlicks);
        }
    }

    private void EffectParamSlider_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Clip? clip = GetSelectedClip();
        if (clip?.Effect is not null) _effectDragOriginal = clip.Effect.Clone();
    }

    private void EffectParamSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _suppressInspectorEvents || _activeInspectorEffectParam is null) return;
        Clip? clip = GetSelectedClip();
        if (clip?.Effect is null) return;

        double rounded = Math.Round(e.NewValue / _activeInspectorEffectParam.Step) * _activeInspectorEffectParam.Step;
        clip.Effect.SetParam(_activeInspectorEffectParam.Key, rounded);
        EffectParamValueText.Text = $"{rounded:0}{_activeInspectorEffectParam.Unit}";

        // Live preview update while dragging!
        _renderer?.InvalidateCaches();
        Timeline.InvalidateVisual();
        if (_engine is not null) _engine.Scrub(_engine.CurrentTimeFlicks);
    }

    private void EffectParamSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_suppressInspectorEvents || _activeInspectorEffectParam is null) return;
        Clip? clip = GetSelectedClip();
        if (clip?.Effect is null) return;

        EffectConfig finalConfig = clip.Effect.Clone();
        if (_effectDragOriginal is not null)
        {
            clip.Effect = _effectDragOriginal;
            _effectDragOriginal = null;
        }
        ExecuteEditCommand(new UpdateClipPropertiesCommand(
            clip.Id,
            effect: finalConfig,
            description: $"Adjust {AddClipEffectCommand.FormatEffectName(finalConfig.Kind)} {_activeInspectorEffectParam.Label}"));
    }

    private void ClearEffects_Click(object sender, RoutedEventArgs e)
    {
        Clip? clip = GetSelectedClip();
        if (clip is null) return;
        bool hasAny = clip.Effects.Count > 0 || (clip.Track == TrackKind.Video && _project.GetEffectClipsForVideoClip(clip).Count > 0);
        if (!hasAny) return;
        ExecuteEditCommand(new ClearClipEffectsCommand(clip.Id));
    }

    private void AddSelectedMediaToTimeline_Click(object sender, RoutedEventArgs e)
    {
        if (MediaGrid.SelectedItem is MediaBinItem item)
        {
            MediaItem? media = _project.FindMedia(item.MediaId);
            if (media is not null)
                ExecuteEditCommand(TimelineEditRules.CreateAddMediaToTimelineCommand(_project, media));
        }
    }

    private void RemoveSelectedMedia_Click(object sender, RoutedEventArgs e)
    {
        if (MediaGrid.SelectedItem is not MediaBinItem item)
        {
            StatusText.Text = "Select an imported media item first.";
            return;
        }
        RemoveMediaFromProject(item.MediaId);
    }

    private void RemoveMediaFromProject(string mediaId)
    {
        MediaItem? media = _project.FindMedia(mediaId);
        if (media is null) return;

        int usedClips = _project.Clips.Count(c => c.MediaId == mediaId && c.Track != TrackKind.Audio);
        if (usedClips > 0)
        {
            var res = MessageBox.Show(
                this,
                $"Remove \"{media.DisplayName}\" from this project?\n\nThis will also remove {usedClips} clip(s) using it from the timeline. (Your original file on disk is not touched, and you can Undo with Ctrl+Z.)",
                "Remove Media from Project",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;
        }

        if (Timeline.SelectedClipId is not null && _project.FindClip(Timeline.SelectedClipId)?.MediaId == mediaId)
            Timeline.SelectedClipId = null;

        ExecuteEditCommand(new RemoveMediaItemCommand(media.Id, media.DisplayName));
    }

    private void MediaGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        // Select the item under the cursor on right-click
        DependencyObject? dep = e.OriginalSource as DependencyObject;
        while (dep is not null && dep is not ListBoxItem)
            dep = VisualTreeHelper.GetParent(dep);

        if (dep is ListBoxItem lbi)
            lbi.IsSelected = true;

        if (MediaGrid.SelectedItem is not MediaBinItem item) return;
        MediaItem? media = _project.FindMedia(item.MediaId);
        if (media is null) return;

        var menu = new ContextMenu();
        menu.Items.Add(MakeMenuItem("Add to Timeline", () =>
            ExecuteEditCommand(TimelineEditRules.CreateAddMediaToTimelineCommand(_project, media))));
        if (media.IsMissing)
            menu.Items.Add(MakeMenuItem("Find Missing File...", () => RelinkMediaItem(media)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("Remove from Project (Del)", () => RemoveMediaFromProject(media.Id)));
        menu.PlacementTarget = MediaGrid;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void MediaGrid_DoubleClick(object sender, MouseButtonEventArgs e) => AddSelectedMediaToTimeline_Click(sender, e);

    private void MediaGrid_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _mediaDragStart = e.GetPosition(MediaGrid);
        _mediaDragArmed = true;
    }

    private void MediaGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_mediaDragArmed || e.LeftButton != MouseButtonState.Pressed) return;
        Point pos = e.GetPosition(MediaGrid);
        if (Math.Abs(pos.X - _mediaDragStart.X) < 6 && Math.Abs(pos.Y - _mediaDragStart.Y) < 6) return;

        _mediaDragArmed = false;
        if (MediaGrid.SelectedItem is MediaBinItem item)
        {
            DragDrop.DoDragDrop(MediaGrid, new DataObject("MovieEditor.MediaId", item.MediaId), DragDropEffects.Copy);
        }
    }

    private void Timeline_ClipDoubleClicked(Clip clip)
    {
        if (clip.Track == TrackKind.Title)
            EditTitleClip(clip);
        else if (clip.Track == TrackKind.Effect)
            EditEffectClip(clip);
    }

    private void Timeline_ExternalFilesDropped(string[] files, TrackKind track, long timeFlicks) =>
        ImportFiles(files, addToTimeline: true, targetTrack: track == TrackKind.Audio ? TrackKind.Video : track, insertAtFlicks: timeFlicks);

    private void Timeline_MediaItemDropped(string mediaId, TrackKind track, long timeFlicks)
    {
        MediaItem? media = _project.FindMedia(mediaId);
        if (media is null) return;
        TrackKind target = track == TrackKind.Music || !media.HasVideo ? TrackKind.Music : TrackKind.Video;
        ExecuteEditCommand(TimelineEditRules.CreateAddMediaToTimelineCommand(_project, media, target, timeFlicks));
    }

    // ---------------- INSPECTOR, SLIDER, SCROLLBAR & SHORTCUTS ----------------

    private void ClipLengthBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { ApplyExactLengthFromInspector(); Timeline.Focus(); e.Handled = true; }
    }
    private void ClipLengthBox_LostFocus(object sender, RoutedEventArgs e) => ApplyExactLengthFromInspector();

    private void FadeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { ApplyFadesFromInspector(); Timeline.Focus(); e.Handled = true; }
    }
    private void FadeBox_LostFocus(object sender, RoutedEventArgs e) => ApplyFadesFromInspector();

    private void ClipVolumeSlider_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Clip? clip = GetSelectedClip();
        if (clip is not null) _volumeDragOriginal = clip.Volume;
    }

    private void ClipVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _suppressInspectorEvents) return;
        Clip? clip = GetSelectedClip();
        if (clip is null) return;
        clip.Volume = e.NewValue;
        Clip? linked = _project.FindLinkedClip(clip);
        if (linked is not null) linked.Volume = e.NewValue;
    }

    private void ClipVolumeSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_suppressInspectorEvents) return;
        Clip? clip = GetSelectedClip();
        if (clip is null) return;
        double targetVol = ClipVolumeSlider.Value;
        if (_volumeDragOriginal.HasValue)
        {
            // Restore original volume before executing command so Undo captures the exact pre-drag value!
            clip.Volume = _volumeDragOriginal.Value;
            Clip? linked = _project.FindLinkedClip(clip);
            if (linked is not null) linked.Volume = _volumeDragOriginal.Value;
            _volumeDragOriginal = null;
        }
        ExecuteEditCommand(new UpdateClipPropertiesCommand(clip.Id, volume: targetVol, description: "Change clip volume"));
    }

    private void ClipMuteCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressInspectorEvents) return;
        Clip? clip = GetSelectedClip();
        if (clip is null) return;
        ExecuteEditCommand(new UpdateClipPropertiesCommand(clip.Id, muted: ClipMuteCheck.IsChecked == true, description: "Toggle mute"));
    }

    private void FillCropCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressInspectorEvents) return;
        Clip? clip = GetSelectedClip();
        if (clip is null) return;
        ExecuteEditCommand(new UpdateClipPropertiesCommand(clip.Id, fillAndCrop: FillCropCheck.IsChecked == true, description: "Toggle Fill and Crop"));
    }

    private void SlipModeToggle_Changed(object sender, RoutedEventArgs e) =>
        Timeline.SlipModeEnabled = SlipModeToggle.IsChecked == true;

    private void RippleModeToggle_Changed(object sender, RoutedEventArgs e) =>
        Timeline.RippleModeEnabled = RippleModeToggle.IsChecked == true;

    private void ToggleSlipMode_Click(object sender, RoutedEventArgs e) =>
        SlipModeToggle.IsChecked = !(SlipModeToggle.IsChecked == true);

    private void ToggleRippleMode_Click(object sender, RoutedEventArgs e) =>
        RippleModeToggle.IsChecked = !(RippleModeToggle.IsChecked == true);

    private void SnapModeToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (Timeline is not null)
            Timeline.SnapEnabled = SnapModeToggle.IsChecked == true;
    }

    private void ToggleSnap_Click(object sender, RoutedEventArgs e) =>
        SnapModeToggle.IsChecked = !(SnapModeToggle.IsChecked == true);

    private void TrimStartToPlayhead_Click(object sender, RoutedEventArgs e)
    {
        Clip? clip = GetSelectedClip();
        if (clip is null || _engine is null) return;
        bool ripple = RippleModeToggle.IsChecked == true;
        ExecuteEditCommand(new TrimStartCommand(clip.Id, _engine.CurrentTimeFlicks, ripple));
    }

    private void TrimEndToPlayhead_Click(object sender, RoutedEventArgs e)
    {
        Clip? clip = GetSelectedClip();
        if (clip is null || _engine is null) return;
        long newDur = _engine.CurrentTimeFlicks - clip.TimelineStart;
        if (newDur <= 0) return;
        bool ripple = RippleModeToggle.IsChecked == true;
        ExecuteEditCommand(new TrimEndCommand(clip.Id, newDur, ripple));
    }

    private void SlipEarlier_Click(object sender, RoutedEventArgs e) => NudgeSlip(-1);
    private void SlipLater_Click(object sender, RoutedEventArgs e) => NudgeSlip(1);

    private void NudgeSlip(int deltaFrames)
    {
        Clip? clip = GetSelectedClip();
        if (clip is null) return;
        if (!_project.CanSlipClip(clip, out _))
        {
            StatusText.Text = "No unused footage to slip — trim the clip shorter first.";
            return;
        }
        long step = _project.FrameRate.FlicksPerFrame * deltaFrames;
        ExecuteEditCommand(new SlipClipCommand(clip.Id, clip.SourceStart + step));
    }

    private void ToggleVideoExpand_Click(object sender, RoutedEventArgs e) =>
        Timeline.VideoExpanded = !Timeline.VideoExpanded;

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Timeline.ZoomIn();
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Timeline.ZoomOut();
    private void ZoomFit_Click(object sender, RoutedEventArgs e) => Timeline.ZoomToFit();

    private void SyncTimelineScrollBar()
    {
        double viewport = Timeline.ViewportTimelineWidth;
        double content = Timeline.ContentWidthPixels;
        double max = Math.Max(0, content - viewport);
        TimelineScrollBar.Maximum = max;
        TimelineScrollBar.ViewportSize = viewport;
        TimelineScrollBar.Value = Math.Clamp(Timeline.ScrollOffsetPixels, 0, max);
    }

    private void TimelineScrollBar_Scroll(object sender, ScrollEventArgs e) =>
        Timeline.ScrollOffsetPixels = e.NewValue;

    private void ScrubSlider_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSlider = true;
        if (_engine?.IsPlaying == true) _engine.Pause();
    }

    private void ScrubSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSlider = false;
        if (_engine is not null)
        {
            _engine.Seek((long)ScrubSlider.Value);
            UpdateTimeAndMetrics();
        }
    }

    private void ScrubSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderEvent || _engine is null) return;
        long target = (long)e.NewValue;
        if (_isDraggingSlider) _engine.Scrub(target);
        else _engine.Seek(target);

        long total = _project.GetTotalDuration();
        TimecodeText.Text = $"{Flicks.FormatTimecode(target)} / {Flicks.FormatTimecode(total)}";
        Timeline.PlayheadFlicks = target;
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => _engine?.TogglePlayPause();
    private void PrevFrame_Click(object sender, RoutedEventArgs e) => _engine?.StepFrame(-1);
    private void NextFrame_Click(object sender, RoutedEventArgs e) => _engine?.StepFrame(1);
    private void JumpStart_Click(object sender, RoutedEventArgs e) => _engine?.JumpToStart();
    private void JumpEnd_Click(object sender, RoutedEventArgs e) => _engine?.JumpToEnd();

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            if (files.Length == 1 && IsProjectOrMovieMakerFile(files[0]))
            {
                if (ConfirmDiscardIfDirty())
                    OpenProjectPath(files[0]);
                e.Handled = true;
                return;
            }

            // Dropping on the left media bin imports to bin; dropping elsewhere imports & adds to timeline!
            Point pt = e.GetPosition(MediaGrid);
            bool droppedInMediaBin = pt.X >= 0 && pt.Y >= 0 && pt.X <= MediaGrid.ActualWidth && pt.Y <= MediaGrid.ActualHeight;
            ImportFiles(files, addToTimeline: !droppedInMediaBin);
            e.Handled = true;
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        // Escape cancels any in-progress timeline drag immediately
        if (key == Key.Escape && Timeline.CancelActiveDrag())
        {
            e.Handled = true;
            return;
        }

        // Don't hijack typing inside text boxes!
        if (Keyboard.FocusedElement is TextBox)
            return;

        string gesture = ShortcutsDialog.FormatKeyGesture(key, Keyboard.Modifiers);
        ShortcutAction? action = _shortcuts.MatchGesture(gesture);
        if (action is null) return;

        switch (action.Value)
        {
            case ShortcutAction.PlayPause: _engine?.TogglePlayPause(); break;
            case ShortcutAction.StepPreviousFrame: _engine?.StepFrame(-1); break;
            case ShortcutAction.StepNextFrame: _engine?.StepFrame(1); break;
            case ShortcutAction.JumpToStart: _engine?.JumpToStart(); break;
            case ShortcutAction.JumpToEnd: _engine?.JumpToEnd(); break;
            case ShortcutAction.Split: Split_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.Delete: DeleteSelected_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.DeleteAndCloseUp: DeleteAndCloseUp_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.Undo: Undo_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.Redo: Redo_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.Save: SaveProject_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.Open: OpenProject_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.ImportMedia: ImportMedia_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.ExportMovie: SaveMovie_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.ToggleSlipMode: ToggleSlipMode_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.CloseAllGaps: CloseAllGaps_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.ZoomIn: ZoomIn_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.ZoomOut: ZoomOut_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.ZoomToFit: ZoomFit_Click(this, new RoutedEventArgs()); break;
            default: return;
        }
        e.Handled = true;
    }

    private void TryWriteAutosave()
    {
        if (!_isDirty || _smokeTestMode || _project.Clips.Count == 0) return;
        try { _autosave.WriteAutosave(_project, _currentProjectPath); }
        catch { }
    }

    private bool ConfirmDiscardIfDirty()
    {
        if (!_isDirty || _smokeTestMode) return true;
        var res = MessageBox.Show(
            this,
            "Save changes to the current project before continuing?",
            "Unsaved Changes",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        if (res == MessageBoxResult.Cancel) return false;
        if (res == MessageBoxResult.Yes) SaveProject_Click(this, new RoutedEventArgs());
        return true;
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private void DisposePlayback()
    {
        if (_engine is not null)
        {
            _engine.FramePresented -= Engine_FramePresented;
            _engine.PlaybackStateChanged -= Engine_PlaybackStateChanged;
            _engine.Dispose();
            _engine = null;
        }
        _renderer?.Dispose();
        _renderer = null;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!ConfirmDiscardIfDirty())
        {
            e.Cancel = true;
            return;
        }

        _uiTimer.Stop();
        _autosaveTimer.Stop();
        if (!_smokeTestMode) _autosave.ClearRecovery();
        DisposePlayback();
    }

    private sealed class TransitionGalleryItem(TransitionConfig config, string name, string category) : System.ComponentModel.INotifyPropertyChanged
    {
        private BitmapSource? _thumbnail;
        public TransitionConfig Config { get; } = config;
        public string Name { get; } = name;
        public string Category { get; } = category;
        public string ToolTip => $"{Name} ({Category})";
        public BitmapSource? Thumbnail
        {
            get => _thumbnail;
            set { _thumbnail = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Thumbnail))); }
        }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class EffectGalleryItem(EffectConfig config, string name, string category) : System.ComponentModel.INotifyPropertyChanged
    {
        private BitmapSource? _thumbnail;
        public EffectConfig Config { get; } = config;
        public string Name { get; } = name;
        public string Category { get; } = category;
        public string ToolTip => $"{Name} ({Category})";
        public BitmapSource? Thumbnail
        {
            get => _thumbnail;
            set { _thumbnail = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Thumbnail))); }
        }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class MediaBinItem : System.ComponentModel.INotifyPropertyChanged
    {
        private BitmapSource? _thumbnail;

        public string MediaId { get; }
        public string DisplayName { get; }
        public string FilePath { get; }
        public string DurationLabel { get; }
        public string CodecLabel { get; }
        public Visibility MissingVisibility { get; }
        public Brush BorderColor { get; }

        public BitmapSource? Thumbnail
        {
            get => _thumbnail;
            set
            {
                _thumbnail = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Thumbnail)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public MediaBinItem(MediaItem m)
        {
            MediaId = m.Id;
            DisplayName = m.DisplayName;
            FilePath = m.FilePath;
            DurationLabel = m.IsStillImage ? "5.0s (Img)" : Flicks.FormatTimecode(m.DurationFlicks);
            CodecLabel = m.HasVideo
                ? $"{m.Width}×{m.Height} • {m.VideoCodec}"
                : $"Audio • {m.AudioCodec}";
            MissingVisibility = m.IsMissing ? Visibility.Visible : Visibility.Collapsed;
            BorderColor = m.IsMissing ? Brushes.Crimson : new SolidColorBrush(Color.FromRgb(203, 213, 225));
        }
    }
}
