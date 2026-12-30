using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MovieEditor.Core;
using MovieEditor.Media;

namespace MovieEditor.App;

/// <summary>
/// Custom single-control WPF timeline drawn via OnRender(DrawingContext) (never one WPF element per thumbnail).
/// Implements Movie Maker 6's 5-track layout (Video [expandable], Transition, Audio, Audio/Music, Title Overlay)
/// and every direct-manipulation rule from HANDOFF.md: Trim, Ripple Trim, Slip (with sliding thumbs/waveforms),
/// Move with snapping (Ctrl disables), Crossfade overlap, Reorder on join, clickable Gaps, Escape-to-cancel,
/// and 1-drag = 1-undo-step.
/// </summary>
public sealed class TimelineControl : FrameworkElement
{
    public const double HeaderWidth = 112.0;
    private const double RulerHeight = 26.0;
    private const double VideoRowHeight = 58.0;
    private const double TransitionRowHeight = 22.0;
    private const double EffectRowHeight = 32.0;
    private const double EffectLaneHeight = 26.0;
    private const double AudioRowHeight = 46.0;
    private const double MusicRowHeight = 46.0;
    private const double TitleRowHeight = 32.0;
    private const double TrimEdgeHitWidth = 9.0;
    private const double SnapPixels = 10.0;
    private const double ReorderJoinHitPixels = 14.0;

    // Visual brushes & pens (high contrast, clean modern neutral palette)
    private static readonly Brush HeaderBg = Freeze(new SolidColorBrush(Color.FromRgb(238, 242, 247)));
    private static readonly Brush CanvasBg = Freeze(new SolidColorBrush(Color.FromRgb(250, 251, 253)));
    private static readonly Brush RulerBg = Freeze(new SolidColorBrush(Color.FromRgb(241, 245, 249)));
    private static readonly Brush AltRowBg = Freeze(new SolidColorBrush(Color.FromRgb(245, 248, 252)));
    private static readonly Pen DividerPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(203, 213, 225)), 1.0));
    private static readonly Pen RulerTickPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(148, 163, 184)), 1.0));
    private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(30, 41, 59)));
    private static readonly Brush MutedTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(71, 85, 105)));

    private static readonly Brush VideoClipFill = Freeze(new SolidColorBrush(Color.FromRgb(219, 234, 254)));
    private static readonly Brush VideoClipSelectedFill = Freeze(new SolidColorBrush(Color.FromRgb(191, 219, 254)));
    private static readonly Brush AudioClipFill = Freeze(new SolidColorBrush(Color.FromRgb(226, 232, 240)));
    private static readonly Brush EffectClipFill = Freeze(new SolidColorBrush(Color.FromRgb(224, 231, 255)));
    private static readonly Brush MusicClipFill = Freeze(new SolidColorBrush(Color.FromRgb(220, 252, 231)));
    private static readonly Brush TitleClipFill = Freeze(new SolidColorBrush(Color.FromRgb(254, 243, 199)));
    private static readonly Brush MissingClipFill = Freeze(new SolidColorBrush(Color.FromRgb(254, 226, 226)));
    private static readonly Brush CrossfadeFill = Freeze(new SolidColorBrush(Color.FromArgb(200, 147, 51, 234)));

    private static readonly Pen ClipBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(59, 130, 246)), 1.2));
    private static readonly Pen EffectBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(79, 70, 229)), 1.2));
    private static readonly Pen AudioBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(100, 116, 139)), 1.1));
    private static readonly Pen MusicBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(22, 163, 74)), 1.2));
    private static readonly Pen TitleBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(217, 119, 6)), 1.2));
    private static readonly Pen SelectedBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(15, 23, 42)), 2.4));
    private static readonly Pen MissingBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(220, 38, 38)), 2.0));
    private static readonly Pen PlayheadPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(22, 163, 74)), 2.0));
    private static readonly Brush PlayheadBrush = Freeze(new SolidColorBrush(Color.FromRgb(22, 163, 74)));
    private static readonly Pen SnapGuidePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(37, 99, 235)), 1.5) { DashStyle = DashStyles.Dash });
    private static readonly Pen ReorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(234, 88, 12)), 3.0));
    private static readonly Brush WaveformBrush = Freeze(new SolidColorBrush(Color.FromRgb(51, 65, 85)));
    private static readonly Brush MusicWaveformBrush = Freeze(new SolidColorBrush(Color.FromRgb(21, 128, 61)));
    private static readonly Brush GapSelectedFill = Freeze(new SolidColorBrush(Color.FromArgb(75, 239, 68, 68)));
    private static readonly Pen GapSelectedPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(220, 38, 38)), 1.8) { DashStyle = DashStyles.Dash });
    private static readonly Brush FadeOverlayBrush = Freeze(new SolidColorBrush(Color.FromArgb(70, 15, 23, 42)));
    private static readonly Brush SlipBadgeBg = Freeze(new SolidColorBrush(Color.FromArgb(220, 30, 64, 175)));

    private static readonly Typeface UiTypeface = new("Segoe UI");
    private static readonly Typeface BoldTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface MonoTypeface = new("Consolas");

    // Bound state
    private Project _project = new();
    private long _playheadFlicks;
    private double _pixelsPerSecond = 60.0;
    private double _scrollOffsetPixels;
    private bool _videoExpanded = true;
    private bool _slipModeEnabled;
    private bool _rippleModeEnabled;
    private bool _snapEnabled = true;

    private string? _selectedClipId;
    private TimelineGap? _selectedGap;
    private string? _selectedTransitionIncomingClipId;

    // Cached visual assets (filmstrip thumbnails & waveforms keyed by mediaId)
    private readonly Dictionary<string, IReadOnlyList<(long SourceTimeFlicks, BitmapSource Image)>> _filmstrips = new();
    private readonly Dictionary<string, WaveformData> _waveforms = new();

    // Active drag state (Escape cancels cleanly; MouseUp commits 1 Undo command!)
    private enum DragKind { None, ScrubRuler, MoveClip, TrimStart, TrimEnd, SlipClip }
    private DragKind _dragKind;
    private string? _dragClipId;
    private Point _dragStartMouse;
    private long _dragOrigTimelineStart;
    private long _dragOrigDuration;
    private long _dragOrigSourceStart;
    private long _dragPreviewTimelineStart;
    private long _dragPreviewDuration;
    private long _dragPreviewSourceStart;
    private bool _dragRipple;
    private long? _dragSnapGuideFlicks;
    private long? _dragReorderJoinFlicks;

    // Events to MainWindow
    public event Action<long>? ScrubRequested;
    public event Action<long>? SeekRequested;
    public event Action<string?>? SelectionChanged;
    public event Action<TimelineGap?>? GapSelectionChanged;
    public event Action<CrossfadeRegion?>? TransitionSelectionChanged;
    public event Action<CrossfadeRegion>? TransitionDoubleClicked;
    public event Action<IEditCommand>? CommandCommitted;
    public event Action<Clip, long>? SlipPreviewUpdated;
    public event Action? SlipPreviewEnded;
    public event Action<string>? StatusMessage;
    public event Action<Clip>? ClipDoubleClicked;
    public event Action<string[], TrackKind, long>? ExternalFilesDropped;
    public event Action<string, TrackKind, long>? MediaItemDropped;
    public event Action<TransitionConfig, long>? TransitionDropped;
    public event Action<EffectConfig, string?, long>? EffectDropped;
    public event Action? ViewportChanged;
    public event Action<Clip?, TimelineGap?, CrossfadeRegion?, TrackKind, long>? ContextMenuRequested;

    public Project Project
    {
        get => _project;
        set { _project = value; InvalidateMeasure(); InvalidateVisual(); ViewportChanged?.Invoke(); }
    }

    public long PlayheadFlicks
    {
        get => _playheadFlicks;
        set { _playheadFlicks = Math.Max(0, value); InvalidateVisual(); }
    }

    public double PixelsPerSecond
    {
        get => _pixelsPerSecond;
        set
        {
            _pixelsPerSecond = Math.Clamp(value, 5.0, 400.0);
            InvalidateVisual();
            ViewportChanged?.Invoke();
        }
    }

    public double ScrollOffsetPixels
    {
        get => _scrollOffsetPixels;
        set
        {
            _scrollOffsetPixels = Math.Max(0.0, value);
            InvalidateVisual();
        }
    }

    public bool VideoExpanded
    {
        get => _videoExpanded;
        set { _videoExpanded = value; InvalidateMeasure(); InvalidateVisual(); }
    }

    public bool SlipModeEnabled
    {
        get => _slipModeEnabled;
        set { _slipModeEnabled = value; InvalidateVisual(); }
    }

    public bool RippleModeEnabled
    {
        get => _rippleModeEnabled;
        set { _rippleModeEnabled = value; InvalidateVisual(); }
    }

    public bool SnapEnabled
    {
        get => _snapEnabled;
        set { _snapEnabled = value; InvalidateVisual(); }
    }

    public string? SelectedClipId
    {
        get => _selectedClipId;
        set
        {
            _selectedClipId = value;
            if (value is not null) { _selectedGap = null; _selectedTransitionIncomingClipId = null; }
            InvalidateVisual();
        }
    }

    public TimelineGap? SelectedGap
    {
        get => _selectedGap;
        set
        {
            _selectedGap = value;
            if (value.HasValue) { _selectedClipId = null; _selectedTransitionIncomingClipId = null; }
            InvalidateVisual();
        }
    }

    public string? SelectedTransitionIncomingClipId
    {
        get => _selectedTransitionIncomingClipId;
        set
        {
            _selectedTransitionIncomingClipId = value;
            if (value is not null) { _selectedClipId = null; _selectedGap = null; }
            InvalidateVisual();
        }
    }

    public bool IsDragging => _dragKind != DragKind.None;

    public double ContentWidthPixels
    {
        get
        {
            double durSec = Math.Max(15.0, Flicks.ToSeconds(_project.GetTotalDuration()) + 5.0);
            return durSec * _pixelsPerSecond;
        }
    }

    public double ViewportTimelineWidth => Math.Max(100.0, ActualWidth - HeaderWidth);

    public TimelineControl()
    {
        Focusable = true;
        ClipToBounds = true;
        AllowDrop = true;
    }

    public void SetMediaFilmstrip(string mediaId, IReadOnlyList<(long SourceTimeFlicks, BitmapSource Image)> strip)
    {
        _filmstrips[mediaId] = strip;
        InvalidateVisual();
    }

    public void SetMediaWaveform(string mediaId, WaveformData waveform)
    {
        _waveforms[mediaId] = waveform;
        InvalidateVisual();
    }

    public void ZoomIn() => PixelsPerSecond *= 1.35;
    public void ZoomOut() => PixelsPerSecond /= 1.35;

    public void ZoomToFit()
    {
        double durSec = Flicks.ToSeconds(_project.GetTotalDuration());
        if (durSec <= 0.1)
        {
            PixelsPerSecond = 60.0;
            ScrollOffsetPixels = 0;
            return;
        }
        double avail = Math.Max(120.0, ViewportTimelineWidth - 24.0);
        PixelsPerSecond = Math.Clamp(avail / durSec, 5.0, 400.0);
        ScrollOffsetPixels = 0;
        ViewportChanged?.Invoke();
    }

    /// <summary>
    /// Cancels any active drag operation (Escape key) without modifying the project or Undo stack.
    /// </summary>
    public bool CancelActiveDrag()
    {
        if (_dragKind == DragKind.None) return false;
        bool wasSlip = _dragKind == DragKind.SlipClip;
        _dragKind = DragKind.None;
        _dragClipId = null;
        _dragSnapGuideFlicks = null;
        _dragReorderJoinFlicks = null;
        ReleaseMouseCapture();
        Cursor = Cursors.Arrow;
        if (wasSlip) SlipPreviewEnded?.Invoke();
        StatusMessage?.Invoke("Edit cancelled.");
        InvalidateVisual();
        return true;
    }

    // ---------------- GEOMETRY & COORDINATES ----------------

    private double FlicksToX(long flicks) =>
        HeaderWidth + Flicks.ToSeconds(flicks) * _pixelsPerSecond - _scrollOffsetPixels;

    private long XToFlicks(double x)
    {
        double sec = Math.Max(0.0, (x - HeaderWidth + _scrollOffsetPixels) / _pixelsPerSecond);
        return Flicks.FromSeconds(sec);
    }

    private (Dictionary<string, int> Lanes, int LaneCount) ComputeEffectLaneLayout()
    {
        var lanes = new Dictionary<string, int>();
        var laneEnds = new List<long>();
        var effectClips = _project.GetClipsOnTrack(TrackKind.Effect);

        foreach (Clip clip in effectClips)
        {
            GetEffectiveClipRange(clip, out long start, out long dur, out _);
            long end = start + dur;

            int assigned = -1;
            for (int i = 0; i < laneEnds.Count; i++)
            {
                if (laneEnds[i] <= start)
                {
                    assigned = i;
                    laneEnds[i] = end;
                    break;
                }
            }

            if (assigned < 0)
            {
                assigned = laneEnds.Count;
                laneEnds.Add(end);
            }

            lanes[clip.Id] = assigned;
        }

        return (lanes, Math.Max(1, laneEnds.Count));
    }

    private (double VideoY, double TransY, double EffectY, double EffectH, int EffectLanes, double AudioY, double MusicY, double TitleY, double TotalH) GetRowLayout()
    {
        var (_, laneCount) = ComputeEffectLaneLayout();
        double effectH = Math.Max(EffectRowHeight, laneCount * EffectLaneHeight + 6.0);

        double y = RulerHeight;
        double videoY = y; y += VideoRowHeight;
        double transY = y;
        double effectY = y;
        double audioY = y;
        if (_videoExpanded)
        {
            y += TransitionRowHeight;
            effectY = y;
            y += effectH;
            audioY = y;
            y += AudioRowHeight;
        }
        double musicY = y; y += MusicRowHeight;
        double titleY = y; y += TitleRowHeight;
        return (videoY, transY, effectY, effectH, laneCount, audioY, musicY, titleY, y);
    }

    private Rect GetTrackRect(TrackKind track)
    {
        var lay = GetRowLayout();
        return track switch
        {
            TrackKind.Video => new Rect(HeaderWidth, lay.VideoY, Math.Max(0, ActualWidth - HeaderWidth), VideoRowHeight),
            TrackKind.Effect => _videoExpanded
                ? new Rect(HeaderWidth, lay.EffectY, Math.Max(0, ActualWidth - HeaderWidth), lay.EffectH)
                : Rect.Empty,
            TrackKind.Audio => _videoExpanded
                ? new Rect(HeaderWidth, lay.AudioY, Math.Max(0, ActualWidth - HeaderWidth), AudioRowHeight)
                : Rect.Empty,
            TrackKind.Music => new Rect(HeaderWidth, lay.MusicY, Math.Max(0, ActualWidth - HeaderWidth), MusicRowHeight),
            TrackKind.Title => new Rect(HeaderWidth, lay.TitleY, Math.Max(0, ActualWidth - HeaderWidth), TitleRowHeight),
            _ => Rect.Empty
        };
    }

    private TrackKind? HitTestTrack(double y)
    {
        var lay = GetRowLayout();
        if (y >= lay.VideoY && y < lay.VideoY + VideoRowHeight) return TrackKind.Video;
        if (_videoExpanded && y >= lay.EffectY && y < lay.EffectY + lay.EffectH) return TrackKind.Effect;
        if (_videoExpanded && y >= lay.AudioY && y < lay.AudioY + AudioRowHeight) return TrackKind.Audio;
        if (y >= lay.MusicY && y < lay.MusicY + MusicRowHeight) return TrackKind.Music;
        if (y >= lay.TitleY && y < lay.TitleY + TitleRowHeight) return TrackKind.Title;
        return null;
    }

    private Rect GetExpandToggleRect()
    {
        var lay = GetRowLayout();
        return new Rect(84, lay.VideoY + 20, 18, 18);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width;
        double h = GetRowLayout().TotalH + 4;
        return new Size(w, h);
    }

    // ---------------- RENDERING (ONE CUSTOM CONTROL) ----------------

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= HeaderWidth || h <= RulerHeight) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var lay = GetRowLayout();

        // Background
        dc.DrawRectangle(CanvasBg, null, new Rect(0, 0, w, h));

        // Alternating subtle track row shading
        if (_videoExpanded)
            dc.DrawRectangle(AltRowBg, null, new Rect(HeaderWidth, lay.TransY, w - HeaderWidth, TransitionRowHeight));
        dc.DrawRectangle(AltRowBg, null, new Rect(HeaderWidth, lay.MusicY, w - HeaderWidth, MusicRowHeight));

        // Draw timeline body clipped to the scrollable timeline area (right of header gutter)
        dc.PushClip(new RectangleGeometry(new Rect(HeaderWidth, 0, w - HeaderWidth, h)));
        try
        {
            DrawRuler(dc, w, dpi);
            DrawVideoGaps(dc, lay.VideoY, dpi);
            DrawClips(dc, lay, dpi);
            if (_videoExpanded)
                DrawCrossfades(dc, lay.TransY, dpi);

            // Snap guide & reorder insertion line
            if (_dragSnapGuideFlicks.HasValue)
            {
                double sx = FlicksToX(_dragSnapGuideFlicks.Value);
                dc.DrawLine(SnapGuidePen, new Point(sx, RulerHeight), new Point(sx, lay.TotalH));
            }
            if (_dragReorderJoinFlicks.HasValue)
            {
                double rx = FlicksToX(_dragReorderJoinFlicks.Value);
                dc.DrawLine(ReorderPen, new Point(rx, lay.VideoY), new Point(rx, lay.VideoY + VideoRowHeight));
            }

            // Playhead
            double px = FlicksToX(_playheadFlicks);
            if (px >= HeaderWidth - 8 && px <= w + 8)
            {
                var head = new StreamGeometry();
                using (var ctx = head.Open())
                {
                    ctx.BeginFigure(new Point(px - 6, 2), true, true);
                    ctx.LineTo(new Point(px + 6, 2), true, false);
                    ctx.LineTo(new Point(px + 6, 12), true, false);
                    ctx.LineTo(new Point(px, 19), true, false);
                    ctx.LineTo(new Point(px - 6, 12), true, false);
                }
                head.Freeze();
                dc.DrawGeometry(PlayheadBrush, null, head);
                dc.DrawLine(PlayheadPen, new Point(px, 18), new Point(px, lay.TotalH));
            }
        }
        finally
        {
            dc.Pop();
        }

        // Draw Track Row Dividers
        dc.DrawLine(DividerPen, new Point(0, RulerHeight), new Point(w, RulerHeight));
        dc.DrawLine(DividerPen, new Point(0, lay.VideoY + VideoRowHeight), new Point(w, lay.VideoY + VideoRowHeight));
        if (_videoExpanded)
        {
            dc.DrawLine(DividerPen, new Point(0, lay.TransY + TransitionRowHeight), new Point(w, lay.TransY + TransitionRowHeight));
            dc.DrawLine(DividerPen, new Point(0, lay.EffectY + lay.EffectH), new Point(w, lay.EffectY + lay.EffectH));
            dc.DrawLine(DividerPen, new Point(0, lay.AudioY + AudioRowHeight), new Point(w, lay.AudioY + AudioRowHeight));
        }
        dc.DrawLine(DividerPen, new Point(0, lay.MusicY + MusicRowHeight), new Point(w, lay.MusicY + MusicRowHeight));
        dc.DrawLine(DividerPen, new Point(0, lay.TitleY + TitleRowHeight), new Point(w, lay.TitleY + TitleRowHeight));

        // Draw Left Track Header Gutter (on top so scrolled clips clip cleanly behind it)
        DrawTrackHeaders(dc, lay, dpi);
    }

    private void DrawTrackHeaders(DrawingContext dc, (double VideoY, double TransY, double EffectY, double EffectH, int EffectLanes, double AudioY, double MusicY, double TitleY, double TotalH) lay, double dpi)
    {
        dc.DrawRectangle(HeaderBg, null, new Rect(0, 0, HeaderWidth, ActualHeight));
        dc.DrawLine(DividerPen, new Point(HeaderWidth, 0), new Point(HeaderWidth, ActualHeight));

        DrawText(dc, "Timeline", 10, 6, 11, BoldTypeface, MutedTextBrush, dpi);
        DrawText(dc, "Video", 10, lay.VideoY + 21, 12, BoldTypeface, LabelBrush, dpi);

        // Expand/collapse [-] / [+] toggle next to Video (matching Movie Maker 6!)
        Rect toggle = GetExpandToggleRect();
        dc.DrawRectangle(Brushes.White, DividerPen, toggle);
        DrawText(dc, _videoExpanded ? "−" : "+", toggle.X + 4.5, toggle.Y + 1, 12, BoldTypeface, LabelBrush, dpi);

        if (_videoExpanded)
        {
            DrawText(dc, "Transition", 18, lay.TransY + 4, 11, UiTypeface, MutedTextBrush, dpi);
            string fxHeader = lay.EffectLanes > 1 ? $"Effects ({lay.EffectLanes})" : "Effects";
            DrawText(dc, fxHeader, 18, lay.EffectY + (lay.EffectH - 15) * 0.5, 11.5, UiTypeface, LabelBrush, dpi);
            DrawText(dc, "Audio", 18, lay.AudioY + 15, 11.5, UiTypeface, LabelBrush, dpi);
        }

        DrawText(dc, "Audio/Music", 10, lay.MusicY + 15, 11.5, UiTypeface, LabelBrush, dpi);
        DrawText(dc, "Title Overlay", 10, lay.TitleY + 9, 11.5, UiTypeface, LabelBrush, dpi);
    }

    private void DrawRuler(DrawingContext dc, double w, double dpi)
    {
        dc.DrawRectangle(RulerBg, null, new Rect(HeaderWidth, 0, w - HeaderWidth, RulerHeight));

        double stepSec = _pixelsPerSecond switch
        {
            >= 160 => 0.5,
            >= 70 => 1.0,
            >= 30 => 2.0,
            >= 15 => 5.0,
            >= 8 => 10.0,
            _ => 30.0
        };

        double startSec = Math.Floor((_scrollOffsetPixels / _pixelsPerSecond) / stepSec) * stepSec;
        double endSec = ((_scrollOffsetPixels + (w - HeaderWidth)) / _pixelsPerSecond) + stepSec;

        for (double s = Math.Max(0, startSec); s <= endSec; s += stepSec)
        {
            double x = HeaderWidth + s * _pixelsPerSecond - _scrollOffsetPixels;
            dc.DrawLine(RulerTickPen, new Point(x, RulerHeight - 8), new Point(x, RulerHeight));

            int totalS = (int)s;
            string label = stepSec < 1.0
                ? $"{totalS / 60}:{totalS % 60:00}.{(int)Math.Round((s - totalS) * 10)}"
                : $"{totalS / 60}:{totalS % 60:00}";
            DrawText(dc, label, x + 3, 4, 10, MonoTypeface, MutedTextBrush, dpi);
        }
    }

    private void DrawVideoGaps(DrawingContext dc, double videoY, double dpi)
    {
        var gaps = _project.GetVideoGaps();
        foreach (var gap in gaps)
        {
            double x1 = FlicksToX(gap.StartFlicks);
            double x2 = FlicksToX(gap.EndFlicks);
            double gw = x2 - x1;
            if (gw < 2 || x2 < HeaderWidth || x1 > ActualWidth) continue;

            var rect = new Rect(x1 + 1, videoY + 6, Math.Max(1, gw - 2), VideoRowHeight - 12);
            bool isSelected = _selectedGap.HasValue && _selectedGap.Value.StartFlicks == gap.StartFlicks;

            if (isSelected)
            {
                dc.DrawRoundedRectangle(GapSelectedFill, GapSelectedPen, rect, 2, 2);
                if (gw > 56)
                {
                    DrawText(dc, $"Gap {Flicks.ToSeconds(gap.DurationFlicks):0.0}s (Del)", rect.X + 6, rect.Y + 15, 10.5, BoldTypeface, Brushes.DarkRed, dpi);
                }
            }
            else if (gw > 28)
            {
                // Subtle dashed gap hint so user can click it easily
                var subtlePen = new Pen(new SolidColorBrush(Color.FromArgb(90, 100, 116, 139)), 1) { DashStyle = DashStyles.Dot };
                dc.DrawRoundedRectangle(null, subtlePen, rect, 2, 2);
                if (gw > 48)
                    DrawText(dc, "Gap", rect.X + 6, rect.Y + 15, 10, UiTypeface, MutedTextBrush, dpi);
            }
        }
    }

    private void DrawCrossfades(DrawingContext dc, double transY, double dpi)
    {
        var crossfades = _project.GetCrossfades();
        foreach (var cf in crossfades)
        {
            double x1 = FlicksToX(cf.TimelineStart);
            double x2 = FlicksToX(cf.TimelineEnd);
            double cw = Math.Max(4, x2 - x1);
            if (x2 < HeaderWidth || x1 > ActualWidth) continue;

            var rect = new Rect(x1, transY + 3, cw, TransitionRowHeight - 6);
            bool isSelected = cf.IncomingClip.Id == _selectedTransitionIncomingClipId;
            dc.DrawRoundedRectangle(CrossfadeFill, isSelected ? SelectedBorderPen : null, rect, 3, 3);
            if (cw > 36)
            {
                string label = cf.EffectiveConfig.FormatLabel(cf.Duration);
                DrawText(dc, label, rect.X + 5, rect.Y + 1.5, 10, BoldTypeface, Brushes.White, dpi, cw - 8);
            }
        }
    }

    private void DrawClips(DrawingContext dc, (double VideoY, double TransY, double EffectY, double EffectH, int EffectLanes, double AudioY, double MusicY, double TitleY, double TotalH) lay, double dpi)
    {
        var (effectLanes, laneCount) = ComputeEffectLaneLayout();

        // Subtle lane separators when multiple effects are stacked vertically
        if (_videoExpanded && laneCount > 1)
        {
            var lanePen = new Pen(new SolidColorBrush(Color.FromArgb(70, 148, 163, 184)), 1) { DashStyle = DashStyles.Dot };
            for (int l = 1; l < laneCount; l++)
            {
                double ly = lay.EffectY + 3.0 + l * EffectLaneHeight;
                dc.DrawLine(lanePen, new Point(HeaderWidth, ly), new Point(ActualWidth, ly));
            }
        }

        foreach (var clip in _project.Clips)
        {
            if (clip.Track is TrackKind.Audio or TrackKind.Effect && !_videoExpanded) continue;

            Rect rowRect = GetTrackRect(clip.Track);
            if (rowRect.IsEmpty) continue;

            GetEffectiveClipRange(clip, out long start, out long dur, out long sourceStart);

            double x1 = FlicksToX(start);
            double cw = Math.Max(4.0, Flicks.ToSeconds(dur) * _pixelsPerSecond);
            if (x1 + cw < HeaderWidth || x1 > ActualWidth) continue;

            Rect rect;
            if (clip.Track == TrackKind.Effect)
            {
                int lane = effectLanes.TryGetValue(clip.Id, out int ln) ? ln : 0;
                double laneY = lay.EffectY + 3.0 + lane * EffectLaneHeight;
                rect = new Rect(x1, laneY + 2.0, cw, EffectLaneHeight - 4.0);
            }
            else
            {
                double padY = clip.Track == TrackKind.Title ? 4 : 5;
                rect = new Rect(x1, rowRect.Y + padY, cw, rowRect.Height - padY * 2);
            }

            bool isSelected = clip.Id == _selectedClipId;
            MediaItem? media = _project.FindMedia(clip.MediaId);
            bool isMissing = clip.Track is not (TrackKind.Title or TrackKind.Effect) && (media is null || media.IsMissing);

            Brush fill = isMissing
                ? MissingClipFill
                : clip.Track switch
                {
                    TrackKind.Video => isSelected ? VideoClipSelectedFill : VideoClipFill,
                    TrackKind.Effect => EffectClipFill,
                    TrackKind.Audio => AudioClipFill,
                    TrackKind.Music => MusicClipFill,
                    TrackKind.Title => TitleClipFill,
                    _ => VideoClipFill
                };

            Pen border = isMissing
                ? MissingBorderPen
                : isSelected
                    ? SelectedBorderPen
                    : clip.Track switch
                    {
                        TrackKind.Video => ClipBorderPen,
                        TrackKind.Effect => EffectBorderPen,
                        TrackKind.Audio => AudioBorderPen,
                        TrackKind.Music => MusicBorderPen,
                        TrackKind.Title => TitleBorderPen,
                        _ => ClipBorderPen
                    };

            dc.DrawRoundedRectangle(fill, border, rect, 3, 3);

            // Clip internal content (filmstrip thumbs or audio waveform) clipped to fixed clip rectangle
            // so during Slip edits, thumbnails and waveform visibly SLIDE inside the fixed clip!
            dc.PushClip(new RectangleGeometry(new Rect(rect.X + 1, rect.Y + 1, Math.Max(0, rect.Width - 2), Math.Max(0, rect.Height - 2))));
            try
            {
                if (clip.Track == TrackKind.Video && !isMissing && media is not null)
                {
                    DrawFilmstripInsideClip(dc, rect, media, sourceStart, dur);
                }
                else if ((clip.Track is TrackKind.Audio or TrackKind.Music) && !isMissing && media is not null)
                {
                    DrawWaveformInsideClip(dc, rect, media, sourceStart, dur, clip.Track == TrackKind.Music ? MusicWaveformBrush : WaveformBrush);
                }

                // Draw Fade In / Fade Out visual ramps
                if (clip.FadeInDuration > 0)
                {
                    double fw = Math.Min(rect.Width, Flicks.ToSeconds(clip.FadeInDuration) * _pixelsPerSecond);
                    DrawFadeTriangle(dc, rect.X, rect.Y, fw, rect.Height, isFadeIn: true);
                }
                if (clip.FadeOutDuration > 0)
                {
                    double fw = Math.Min(rect.Width, Flicks.ToSeconds(clip.FadeOutDuration) * _pixelsPerSecond);
                    DrawFadeTriangle(dc, rect.Right - fw, rect.Y, fw, rect.Height, isFadeIn: false);
                }

                // Clip text & status badges (accessible: never by color alone!)
                string title = BuildClipLabel(clip, media, isMissing);
                if (rect.Width > 26)
                {
                    // Light translucent pill behind video clip label so text stays high-contrast over thumbnails
                    if (clip.Track == TrackKind.Video && !isMissing)
                    {
                        dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(205, 255, 255, 255)), null,
                            new Rect(rect.X + 2, rect.Y + 2, Math.Min(rect.Width - 4, 210), 17));
                    }
                    DrawText(dc, title, rect.X + 6, rect.Y + 3, 10.5, BoldTypeface, isMissing ? Brushes.DarkRed : LabelBrush, dpi, rect.Width - 10);
                }

                // Slip badge while actively slipping
                if (_dragKind == DragKind.SlipClip && (clip.Id == _dragClipId || clip.LinkedClipId == _dragClipId))
                {
                    var badgeRect = new Rect(rect.X + 4, rect.Bottom - 18, Math.Min(rect.Width - 8, 160), 15);
                    dc.DrawRoundedRectangle(SlipBadgeBg, null, badgeRect, 2, 2);
                    DrawText(dc, $"Slip: {Flicks.FormatTimecode(sourceStart)}", badgeRect.X + 4, badgeRect.Y + 1, 9.5, MonoTypeface, Brushes.White, dpi);
                }
            }
            finally
            {
                dc.Pop();
            }

            // Visible left & right trim handles when selected
            if (isSelected && rect.Width > 16)
            {
                dc.DrawRectangle(Brushes.Black, null, new Rect(rect.X, rect.Y + 8, 3, rect.Height - 16));
                dc.DrawRectangle(Brushes.Black, null, new Rect(rect.Right - 3, rect.Y + 8, 3, rect.Height - 16));
            }
        }
    }

    private void DrawFilmstripInsideClip(DrawingContext dc, Rect rect, MediaItem media, long sourceStart, long clipDuration)
    {
        if (!_filmstrips.TryGetValue(media.Id, out var strip) || strip.Count == 0) return;

        double thumbH = Math.Max(16, rect.Height - 2);
        double thumbW = thumbH * (16.0 / 9.0);
        if (thumbW < 10) return;

        // Place thumbnails aligned to source media timeline so changing sourceStart visibly SLIDES them inside rect!
        double sourceOffsetPx = Flicks.ToSeconds(sourceStart) * _pixelsPerSecond;
        double startPhase = -(sourceOffsetPx % thumbW);

        for (double x = rect.X + startPhase; x < rect.Right; x += thumbW)
        {
            double relPx = (x - rect.X) + sourceOffsetPx;
            long sampleSourceFlicks = Math.Max(0, Flicks.FromSeconds(relPx / _pixelsPerSecond));

            BitmapSource img = FindNearestFilmstripImage(strip, sampleSourceFlicks);
            dc.DrawImage(img, new Rect(x, rect.Y + 1, thumbW, thumbH));
        }
    }

    private static BitmapSource FindNearestFilmstripImage(IReadOnlyList<(long SourceTimeFlicks, BitmapSource Image)> strip, long sourceFlicks)
    {
        BitmapSource best = strip[0].Image;
        long bestDist = Math.Abs(strip[0].SourceTimeFlicks - sourceFlicks);
        for (int i = 1; i < strip.Count; i++)
        {
            long d = Math.Abs(strip[i].SourceTimeFlicks - sourceFlicks);
            if (d < bestDist)
            {
                bestDist = d;
                best = strip[i].Image;
            }
        }
        return best;
    }

    private void DrawWaveformInsideClip(DrawingContext dc, Rect rect, MediaItem media, long sourceStart, long clipDuration, Brush brush)
    {
        if (!_waveforms.TryGetValue(media.Id, out WaveformData? wf) || wf.Peaks.Length == 0) return;

        double midY = rect.Y + rect.Height * 0.56;
        double maxAmp = rect.Height * 0.38;

        int barStep = 2;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (double dx = 0; dx < rect.Width; dx += barStep)
            {
                long sampleTime = sourceStart + Flicks.FromSeconds(dx / _pixelsPerSecond);
                float peak = wf.SamplePeakAt(sampleTime);
                double h = Math.Max(1.0, peak * maxAmp);
                double x = rect.X + dx;
                ctx.BeginFigure(new Point(x, midY - h), true, true);
                ctx.LineTo(new Point(x + 1.4, midY - h), false, false);
                ctx.LineTo(new Point(x + 1.4, midY + h), false, false);
                ctx.LineTo(new Point(x, midY + h), false, false);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(brush, null, geo);
    }

    private static void DrawFadeTriangle(DrawingContext dc, double x, double y, double w, double h, bool isFadeIn)
    {
        if (w < 2) return;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            if (isFadeIn)
            {
                ctx.BeginFigure(new Point(x, y), true, true);
                ctx.LineTo(new Point(x + w, y), false, false);
                ctx.LineTo(new Point(x, y + h), false, false);
            }
            else
            {
                ctx.BeginFigure(new Point(x, y), true, true);
                ctx.LineTo(new Point(x + w, y), false, false);
                ctx.LineTo(new Point(x + w, y + h), false, false);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(FadeOverlayBrush, null, geo);
    }

    private string BuildClipLabel(Clip clip, MediaItem? media, bool isMissing)
    {
        if (clip.Track == TrackKind.Title)
        {
            string label = !string.IsNullOrWhiteSpace(clip.Title?.Text)
                ? clip.Title!.Text.Replace("\r\n", " ").Replace("\n", " ")
                : (!string.IsNullOrWhiteSpace(clip.Title?.BackgroundColorHex)
                    ? $"Color Card ({clip.Title!.BackgroundColorHex})"
                    : "Title");
            return clip.Muted ? $"T: {label} [Muted]" : $"T: {label}";
        }
        if (clip.Track == TrackKind.Effect)
        {
            string summary = clip.Effect?.FormatSummary() ?? "Effect";
            return clip.Muted ? $"★ {summary} [Off]" : $"★ {summary}";
        }

        string name = media?.DisplayName ?? clip.Id;
        var badges = new List<string>();
        if (isMissing) badges.Add("! MISSING");
        if (clip.Muted) badges.Add("Muted");
        if (clip.Track == TrackKind.Audio && string.IsNullOrEmpty(clip.LinkedClipId)) badges.Add("Unlinked");
        if (clip.Track == TrackKind.Video && clip.FillAndCrop) badges.Add("Crop");
        if (clip.Track == TrackKind.Video)
        {
            var trackEffects = _project.GetEffectClipsForVideoClip(clip);
            int totalFx = clip.Effects.Count + trackEffects.Count;
            if (totalFx == 1)
            {
                string fxLabel = trackEffects.Count == 1
                    ? (trackEffects[0].Effect?.FormatSummary() ?? "Effect")
                    : AddClipEffectCommand.FormatEffectName(clip.Effects[0]);
                badges.Add($"★ {fxLabel}");
            }
            else if (totalFx > 1)
            {
                badges.Add($"★ {totalFx} fx");
            }
        }

        return badges.Count > 0 ? $"{name} [{string.Join(", ", badges)}]" : name;
    }

    private void GetEffectiveClipRange(Clip clip, out long start, out long dur, out long sourceStart)
    {
        start = clip.TimelineStart;
        dur = clip.Duration;
        sourceStart = clip.SourceStart;

        if (_dragKind == DragKind.None || string.IsNullOrEmpty(_dragClipId)) return;

        bool isDragged = clip.Id == _dragClipId;
        bool isLinkedToDragged = clip.LinkedClipId == _dragClipId;
        if (!isDragged && !isLinkedToDragged) return;

        switch (_dragKind)
        {
            case DragKind.MoveClip:
                start = _dragPreviewTimelineStart;
                break;
            case DragKind.TrimStart:
                start = _dragRipple ? _dragOrigTimelineStart : _dragPreviewTimelineStart;
                dur = _dragPreviewDuration;
                sourceStart = _dragPreviewSourceStart;
                break;
            case DragKind.TrimEnd:
                dur = _dragPreviewDuration;
                break;
            case DragKind.SlipClip:
                sourceStart = _dragPreviewSourceStart;
                break;
        }
    }

    // ---------------- MOUSE & DRAG INTERACTION ----------------

    private (Clip? Clip, DragKind HitEdge) HitTestClip(Point pt)
    {
        TrackKind? track = HitTestTrack(pt.Y);
        if (track is null || pt.X < HeaderWidth) return (null, DragKind.None);

        Dictionary<string, int>? effectLanes = null;
        int hitEffectLane = -1;
        if (track == TrackKind.Effect)
        {
            var lay = GetRowLayout();
            (effectLanes, _) = ComputeEffectLaneLayout();
            hitEffectLane = Math.Max(0, (int)Math.Floor((pt.Y - (lay.EffectY + 3.0)) / EffectLaneHeight));
        }

        // Iterate top-most (later clips draw on top during crossfade overlap)
        var clips = _project.GetClipsOnTrack(track.Value);
        for (int i = clips.Count - 1; i >= 0; i--)
        {
            Clip c = clips[i];
            if (effectLanes is not null && effectLanes.TryGetValue(c.Id, out int cLane) && cLane != hitEffectLane)
                continue;

            double x1 = FlicksToX(c.TimelineStart);
            double x2 = FlicksToX(c.TimelineEnd);
            if (pt.X >= x1 - 3 && pt.X <= x2 + 3)
            {
                if (x2 - x1 >= TrimEdgeHitWidth * 2.5)
                {
                    if (pt.X <= x1 + TrimEdgeHitWidth) return (c, DragKind.TrimStart);
                    if (pt.X >= x2 - TrimEdgeHitWidth) return (c, DragKind.TrimEnd);
                }
                return (c, DragKind.MoveClip);
            }
        }

        return (null, DragKind.None);
    }

    private TimelineGap? HitTestVideoGap(Point pt)
    {
        if (HitTestTrack(pt.Y) != TrackKind.Video || pt.X < HeaderWidth) return null;
        long time = XToFlicks(pt.X);
        foreach (var gap in _project.GetVideoGaps())
        {
            if (time >= gap.StartFlicks && time <= gap.EndFlicks)
                return gap;
        }
        return null;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        Point pt = e.GetPosition(this);

        // 1. Video expand/collapse toggle
        if (GetExpandToggleRect().Contains(pt))
        {
            VideoExpanded = !VideoExpanded;
            e.Handled = true;
            return;
        }

        // 2. Time ruler scrub
        if (pt.Y <= RulerHeight && pt.X >= HeaderWidth)
        {
            _dragKind = DragKind.ScrubRuler;
            CaptureMouse();
            long t = XToFlicks(pt.X);
            PlayheadFlicks = t;
            ScrubRequested?.Invoke(t);
            e.Handled = true;
            return;
        }

        // 2b. Transition bar hit test (click to select & adjust parameters; double-click to open editor!)
        CrossfadeRegion? trans = HitTestTransition(pt);
        if (trans.HasValue)
        {
            _selectedClipId = null;
            _selectedGap = null;
            _selectedTransitionIncomingClipId = trans.Value.IncomingClip.Id;
            SelectionChanged?.Invoke(null);
            GapSelectionChanged?.Invoke(null);
            TransitionSelectionChanged?.Invoke(trans);
            InvalidateVisual();
            if (e.ClickCount == 2)
                TransitionDoubleClicked?.Invoke(trans.Value);
            e.Handled = true;
            return;
        }

        // 3. Clip hit test
        var (clip, hit) = HitTestClip(pt);
        if (clip is not null)
        {
            _selectedClipId = clip.Id;
            _selectedGap = null;
            _selectedTransitionIncomingClipId = null;
            SelectionChanged?.Invoke(clip.Id);
            GapSelectionChanged?.Invoke(null);
            TransitionSelectionChanged?.Invoke(null);

            if (e.ClickCount == 2)
            {
                ClipDoubleClicked?.Invoke(clip);
                e.Handled = true;
                return;
            }

            bool altDown = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            bool shiftDown = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

            _dragClipId = clip.Id;
            _dragStartMouse = pt;
            _dragOrigTimelineStart = clip.TimelineStart;
            _dragOrigDuration = clip.Duration;
            _dragOrigSourceStart = clip.SourceStart;
            _dragPreviewTimelineStart = clip.TimelineStart;
            _dragPreviewDuration = clip.Duration;
            _dragPreviewSourceStart = clip.SourceStart;
            _dragRipple = shiftDown || _rippleModeEnabled;
            _dragSnapGuideFlicks = null;
            _dragReorderJoinFlicks = null;

            if (hit == DragKind.MoveClip && (altDown || _slipModeEnabled))
            {
                if (!_project.CanSlipClip(clip, out _))
                {
                    StatusMessage?.Invoke("No unused footage to slip — trim the clip shorter first.");
                    _dragKind = DragKind.None;
                    _dragClipId = null;
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }

                _dragKind = DragKind.SlipClip;
                Cursor = Cursors.ScrollWE;
                SlipPreviewUpdated?.Invoke(clip, clip.SourceStart);
            }
            else
            {
                _dragKind = hit;
                Cursor = hit is DragKind.TrimStart or DragKind.TrimEnd ? Cursors.SizeWE : Cursors.Hand;
            }

            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        // 4. Video gap hit test (click gap -> select -> press Delete to close!)
        TimelineGap? gap = HitTestVideoGap(pt);
        if (gap.HasValue)
        {
            _selectedClipId = null;
            _selectedGap = gap;
            _selectedTransitionIncomingClipId = null;
            SelectionChanged?.Invoke(null);
            GapSelectionChanged?.Invoke(gap);
            TransitionSelectionChanged?.Invoke(null);
            StatusMessage?.Invoke($"Selected {Flicks.ToSeconds(gap.Value.DurationFlicks):0.00}s gap — press Delete or right-click to close.");
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        // 5. Clicking empty timeline area seeks playhead and clears selection
        if (pt.X >= HeaderWidth)
        {
            _selectedClipId = null;
            _selectedGap = null;
            _selectedTransitionIncomingClipId = null;
            SelectionChanged?.Invoke(null);
            GapSelectionChanged?.Invoke(null);
            TransitionSelectionChanged?.Invoke(null);

            _dragKind = DragKind.ScrubRuler;
            CaptureMouse();
            long t = XToFlicks(pt.X);
            PlayheadFlicks = t;
            ScrubRequested?.Invoke(t);
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point pt = e.GetPosition(this);

        if (_dragKind == DragKind.None)
        {
            var (hoverClip, hit) = HitTestClip(pt);
            if (hoverClip is not null)
            {
                bool altDown = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
                Cursor = hit is DragKind.TrimStart or DragKind.TrimEnd
                    ? Cursors.SizeWE
                    : (altDown || _slipModeEnabled ? Cursors.ScrollWE : Cursors.Hand);
            }
            else
            {
                Cursor = Cursors.Arrow;
            }
            return;
        }

        if (_dragKind == DragKind.ScrubRuler)
        {
            long t = XToFlicks(pt.X);
            PlayheadFlicks = t;
            ScrubRequested?.Invoke(t);
            return;
        }

        Clip? clip = _project.FindClip(_dragClipId);
        if (clip is null) return;

        double dxPx = pt.X - _dragStartMouse.X;
        long deltaFlicks = Flicks.FromSeconds(dxPx / _pixelsPerSecond);

        switch (_dragKind)
        {
            case DragKind.TrimStart:
            {
                _dragRipple = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 || _rippleModeEnabled;
                var (ns, nsrc, ndur) = TimelineEditRules.ComputeTrimStart(_project, clip, _dragOrigTimelineStart + deltaFlicks, _dragRipple);
                _dragPreviewTimelineStart = ns;
                _dragPreviewSourceStart = nsrc;
                _dragPreviewDuration = ndur;
                StatusMessage?.Invoke($"{(_dragRipple ? "Ripple Trim Start" : "Trim Start")}: length {Flicks.ToSeconds(ndur):0.00}s (Esc to cancel)");
                break;
            }
            case DragKind.TrimEnd:
            {
                _dragRipple = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 || _rippleModeEnabled;
                long ndur = TimelineEditRules.ComputeTrimEnd(_project, clip, _dragOrigDuration + deltaFlicks, _dragRipple);
                _dragPreviewDuration = ndur;
                StatusMessage?.Invoke($"{(_dragRipple ? "Ripple Trim End" : "Trim End")}: length {Flicks.ToSeconds(ndur):0.00}s (Esc to cancel)");
                break;
            }
            case DragKind.SlipClip:
            {
                // Dragging right slides footage earlier (or intuitively: dragging inside pans the visible window)
                long proposed = TimelineEditRules.ComputeSlip(_project, clip, _dragOrigSourceStart - deltaFlicks);
                if (proposed != _dragPreviewSourceStart)
                {
                    _dragPreviewSourceStart = proposed;
                    SlipPreviewUpdated?.Invoke(clip, proposed);
                }
                StatusMessage?.Invoke($"Slip: In {Flicks.FormatTimecode(proposed)} — Out {Flicks.FormatTimecode(proposed + clip.Duration)} (Esc to cancel)");
                break;
            }
            case DragKind.MoveClip:
            {
                bool ctrlDown = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
                bool snapOn = _snapEnabled && !ctrlDown;
                long snapThreshold = Flicks.FromSeconds(SnapPixels / _pixelsPerSecond);
                long rawStart = Math.Max(0, _dragOrigTimelineStart + deltaFlicks);

                var (snapped, guide) = TimelineEditRules.SnapMovePosition(_project, clip, rawStart, _playheadFlicks, snapThreshold, snapOn);
                _dragSnapGuideFlicks = guide;

                // Check if hovering directly on a join between two other video clips for Reorder!
                _dragReorderJoinFlicks = null;
                if (clip.Track == TrackKind.Video)
                {
                    long? join = FindReorderJoinUnderCursor(clip, pt.X);
                    if (join.HasValue)
                    {
                        _dragReorderJoinFlicks = join.Value;
                        _dragPreviewTimelineStart = join.Value;
                        StatusMessage?.Invoke($"Drop to reorder clip at {Flicks.FormatTimecode(join.Value)} (Esc to cancel)");
                        break;
                    }
                }

                long clamped = TimelineEditRules.ClampMoveForValidOverlap(_project, clip, snapped);
                _dragPreviewTimelineStart = clamped;
                StatusMessage?.Invoke($"Move to {Flicks.FormatTimecode(clamped)}{(snapOn ? " (hold Ctrl to disable snap)" : " (snap off)")}");
                break;
            }
        }

        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragKind == DragKind.None) return;

        DragKind kind = _dragKind;
        string? clipId = _dragClipId;
        long previewStart = _dragPreviewTimelineStart;
        long previewDur = _dragPreviewDuration;
        long previewSource = _dragPreviewSourceStart;
        bool ripple = _dragRipple;
        long? reorderJoin = _dragReorderJoinFlicks;

        _dragKind = DragKind.None;
        _dragClipId = null;
        _dragSnapGuideFlicks = null;
        _dragReorderJoinFlicks = null;
        ReleaseMouseCapture();
        Cursor = Cursors.Arrow;

        if (kind == DragKind.ScrubRuler)
        {
            long t = XToFlicks(e.GetPosition(this).X);
            PlayheadFlicks = t;
            SeekRequested?.Invoke(t);
            InvalidateVisual();
            return;
        }

        if (kind == DragKind.SlipClip)
        {
            SlipPreviewEnded?.Invoke();
        }

        if (!string.IsNullOrEmpty(clipId))
        {
            switch (kind)
            {
                case DragKind.TrimStart when previewStart != _dragOrigTimelineStart || previewDur != _dragOrigDuration:
                    CommandCommitted?.Invoke(new TrimStartCommand(clipId, previewStart, ripple));
                    break;
                case DragKind.TrimEnd when previewDur != _dragOrigDuration:
                    CommandCommitted?.Invoke(new TrimEndCommand(clipId, previewDur, ripple));
                    break;
                case DragKind.SlipClip when previewSource != _dragOrigSourceStart:
                    CommandCommitted?.Invoke(new SlipClipCommand(clipId, previewSource));
                    break;
                case DragKind.MoveClip:
                    if (reorderJoin.HasValue)
                    {
                        CommandCommitted?.Invoke(new ReorderVideoClipCommand(clipId, reorderJoin.Value));
                    }
                    else if (previewStart != _dragOrigTimelineStart)
                    {
                        CommandCommitted?.Invoke(new MoveClipCommand(clipId, previewStart));
                    }
                    break;
            }
        }

        InvalidateVisual();
    }

    private CrossfadeRegion? HitTestTransition(Point pt)
    {
        if (!_videoExpanded || pt.X < HeaderWidth) return null;
        var lay = GetRowLayout();
        if (pt.Y < lay.TransY || pt.Y > lay.TransY + TransitionRowHeight) return null;
        long t = XToFlicks(pt.X);
        foreach (var cf in _project.GetCrossfades())
        {
            if (t >= cf.TimelineStart && t <= cf.TimelineEnd)
                return cf;
        }
        return null;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        Point pt = e.GetPosition(this);
        TrackKind track = HitTestTrack(pt.Y) ?? TrackKind.Video;
        long time = XToFlicks(pt.X);

        CrossfadeRegion? trans = HitTestTransition(pt);
        var (clip, _) = trans.HasValue ? (null, DragKind.None) : HitTestClip(pt);
        TimelineGap? gap = !trans.HasValue && clip is null ? HitTestVideoGap(pt) : null;

        if (trans.HasValue)
        {
            _selectedClipId = null;
            _selectedGap = null;
            _selectedTransitionIncomingClipId = trans.Value.IncomingClip.Id;
            SelectionChanged?.Invoke(null);
            GapSelectionChanged?.Invoke(null);
            TransitionSelectionChanged?.Invoke(trans);
        }
        else if (clip is not null)
        {
            _selectedClipId = clip.Id;
            _selectedGap = null;
            _selectedTransitionIncomingClipId = null;
            SelectionChanged?.Invoke(clip.Id);
            GapSelectionChanged?.Invoke(null);
            TransitionSelectionChanged?.Invoke(null);
        }
        else if (gap.HasValue)
        {
            _selectedClipId = null;
            _selectedGap = gap;
            _selectedTransitionIncomingClipId = null;
            SelectionChanged?.Invoke(null);
            GapSelectionChanged?.Invoke(gap);
            TransitionSelectionChanged?.Invoke(null);
        }

        InvalidateVisual();
        ContextMenuRequested?.Invoke(clip, gap, trans, track, time);
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            if (e.Delta > 0) ZoomIn();
            else ZoomOut();
        }
        else
        {
            double maxScroll = Math.Max(0, ContentWidthPixels - ViewportTimelineWidth);
            ScrollOffsetPixels = Math.Clamp(_scrollOffsetPixels - e.Delta * 0.6, 0, maxScroll);
            ViewportChanged?.Invoke();
        }
        e.Handled = true;
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        if (e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetDataPresent("MovieEditor.MediaId") ||
            e.Data.GetDataPresent("MovieEditor.TransitionConfig") ||
            e.Data.GetDataPresent("MovieEditor.TransitionType") ||
            e.Data.GetDataPresent("MovieEditor.EffectConfig") ||
            e.Data.GetDataPresent("MovieEditor.VideoEffect"))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    protected override void OnDrop(DragEventArgs e)
    {
        base.OnDrop(e);
        Point pt = e.GetPosition(this);
        TrackKind track = HitTestTrack(pt.Y) ?? TrackKind.Video;
        long time = XToFlicks(pt.X);

        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            ExternalFilesDropped?.Invoke(files, track, time);
            e.Handled = true;
        }
        else if (e.Data.GetDataPresent("MovieEditor.MediaId") && e.Data.GetData("MovieEditor.MediaId") is string mediaId)
        {
            MediaItemDropped?.Invoke(mediaId, track, time);
            e.Handled = true;
        }
        else if (e.Data.GetDataPresent("MovieEditor.TransitionConfig") && e.Data.GetData("MovieEditor.TransitionConfig") is TransitionConfig tCfg)
        {
            TransitionDropped?.Invoke(tCfg.Clone(), time);
            e.Handled = true;
        }
        else if (e.Data.GetDataPresent("MovieEditor.TransitionType") && e.Data.GetData("MovieEditor.TransitionType") is TransitionType kind)
        {
            TransitionDropped?.Invoke(TransitionCatalog.CreateDefault(kind), time);
            e.Handled = true;
        }
        else if (e.Data.GetDataPresent("MovieEditor.EffectConfig") && e.Data.GetData("MovieEditor.EffectConfig") is EffectConfig fxCfg)
        {
            var (hitClip, _) = HitTestClip(pt);
            Clip? videoClip = hitClip?.Track == TrackKind.Video ? hitClip : _project.FindVideoClipAt(time);
            EffectDropped?.Invoke(fxCfg.Clone(), videoClip?.Id, time);
            e.Handled = true;
        }
        else if (e.Data.GetDataPresent("MovieEditor.VideoEffect") && e.Data.GetData("MovieEditor.VideoEffect") is VideoEffectKind fx)
        {
            var (hitClip, _) = HitTestClip(pt);
            Clip? videoClip = hitClip?.Track == TrackKind.Video ? hitClip : _project.FindVideoClipAt(time);
            EffectDropped?.Invoke(EffectCatalog.CreateDefault(fx), videoClip?.Id, time);
            e.Handled = true;
        }
    }

    private long? FindReorderJoinUnderCursor(Clip movingClip, double cursorX)
    {
        var others = _project.GetVideoClipsOrdered().Where(c => c.Id != movingClip.Id).ToList();
        for (int i = 0; i < others.Count - 1; i++)
        {
            Clip left = others[i];
            Clip right = others[i + 1];
            // Check true join between two adjacent clips (touching within 2 frames)
            if (Math.Abs(right.TimelineStart - left.TimelineEnd) <= _project.FrameRate.FlicksPerFrame * 2)
            {
                double joinX = FlicksToX(right.TimelineStart);
                if (Math.Abs(cursorX - joinX) <= ReorderJoinHitPixels)
                {
                    return right.TimelineStart;
                }
            }
        }
        return null;
    }

    private static void DrawText(DrawingContext dc, string text, double x, double y, double size, Typeface tf, Brush brush, double dpi, double maxWidth = 0)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, size, brush, dpi);
        if (maxWidth > 6)
        {
            ft.MaxTextWidth = maxWidth;
            ft.MaxLineCount = 1;
            ft.Trimming = TextTrimming.CharacterEllipsis;
        }
        dc.DrawText(ft, new Point(x, y));
    }

    private static T Freeze<T>(T obj) where T : Freezable
    {
        obj.Freeze();
        return obj;
    }
}
