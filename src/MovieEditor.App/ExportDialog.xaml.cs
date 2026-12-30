using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MovieEditor.Core;
using MovieEditor.Rendering;

namespace MovieEditor.App;

public partial class ExportDialog : Window
{
    private readonly Project _project;
    private CancellationTokenSource? _cts;
    private bool _isExporting;

    public ExportResult? Result { get; private set; }

    public ExportDialog(Project project, string? suggestedDirectory = null)
    {
        InitializeComponent();
        _project = project;

        DefaultSummaryText.Text =
            $"MP4 (H.264 + AAC) at {project.Width}x{project.Height}, {project.FrameRate} " +
            $"({Flicks.FormatTimecode(project.GetTotalDuration())}).";

        string folder = suggestedDirectory
            ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        OutputPathBox.Text = Path.Combine(folder, "movie.mp4");

        SizeBox.Items.Add(new ComboBoxItem { Content = $"Project size ({project.Width}x{project.Height})", Tag = (project.Width, project.Height), IsSelected = true });
        SizeBox.Items.Add(new ComboBoxItem { Content = "1920 x 1080 (1080p)", Tag = (1920, 1080) });
        SizeBox.Items.Add(new ComboBoxItem { Content = "1280 x 720 (720p)", Tag = (1280, 720) });
        SizeBox.Items.Add(new ComboBoxItem { Content = "854 x 480 (480p)", Tag = (854, 480) });
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Save Movie",
            Filter = "MP4 Video (*.mp4)|*.mp4",
            DefaultExt = ".mp4",
            FileName = Path.GetFileName(OutputPathBox.Text)
        };
        string? dir = Path.GetDirectoryName(OutputPathBox.Text);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            dlg.InitialDirectory = dir;

        if (dlg.ShowDialog(this) == true)
        {
            OutputPathBox.Text = dlg.FileName;
        }
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;

        string outPath = OutputPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(outPath))
        {
            MessageBox.Show(this, "Please choose an output file path.", "Save Movie", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!outPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            outPath += ".mp4";

        try
        {
            VideoExporter.ValidateNotOverwritingSource(_project, outPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Cannot Overwrite Source File", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var codec = ((CodecBox.SelectedItem as ComboBoxItem)?.Tag as string) == "Hevc"
            ? ExportCodec.Hevc
            : ExportCodec.H264;
        var (w, h) = (SizeBox.SelectedItem as ComboBoxItem)?.Tag is ValueTuple<int, int> sz
            ? sz
            : (_project.Width, _project.Height);
        var quality = ((QualityBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "High" => ExportQuality.High,
            "Smaller" => ExportQuality.Smaller,
            _ => ExportQuality.Standard
        };

        var options = new ExportOptions
        {
            OutputPath = outPath,
            Codec = codec,
            Width = w,
            Height = h,
            FrameRate = _project.FrameRate,
            Quality = quality,
            PreferHardwareEncoder = HardwareCheck.IsChecked == true
        };

        _isExporting = true;
        _cts = new CancellationTokenSource();
        StartButton.IsEnabled = false;
        BrowseButton.IsEnabled = false;
        OutputPathBox.IsEnabled = false;
        MoreOptionsExpander.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressStatusText.Text = "Starting export...";
        EtaText.Text = "";

        var progress = new Progress<ExportProgress>(p =>
        {
            ExportProgressBar.Value = p.Fraction * 100.0;
            ProgressStatusText.Text = p.StatusMessage;
            EtaText.Text = p.Fraction > 0.01 && p.Fraction < 1.0
                ? $"~{p.EstimatedRemaining:mm\\:ss} left"
                : $"{p.Elapsed:mm\\:ss}";
        });

        try
        {
            var exporter = new VideoExporter();
            Result = await Task.Run(() => exporter.Export(_project, options, progress, _cts.Token));
            _isExporting = false;
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            _isExporting = false;
            ProgressStatusText.Text = "Export cancelled.";
            StartButton.IsEnabled = true;
            BrowseButton.IsEnabled = true;
            OutputPathBox.IsEnabled = true;
            MoreOptionsExpander.IsEnabled = true;
        }
        catch (Exception ex)
        {
            _isExporting = false;
            MessageBox.Show(this, $"Export failed:\n{ex.Message}", "Save Movie Error", MessageBoxButton.OK, MessageBoxImage.Error);
            StartButton.IsEnabled = true;
            BrowseButton.IsEnabled = true;
            OutputPathBox.IsEnabled = true;
            MoreOptionsExpander.IsEnabled = true;
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting)
        {
            ProgressStatusText.Text = "Cancelling...";
            _cts?.Cancel();
        }
        else
        {
            DialogResult = false;
            Close();
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_isExporting)
        {
            _cts?.Cancel();
        }
        base.OnClosing(e);
    }
}
