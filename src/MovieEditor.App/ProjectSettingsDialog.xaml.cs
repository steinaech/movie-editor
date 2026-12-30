using System.Windows;
using System.Windows.Controls;
using MovieEditor.Core;

namespace MovieEditor.App;

public partial class ProjectSettingsDialog : Window
{
    private static readonly (string Label, FrameRate Rate)[] FpsOptions =
    [
        ("23.976 fps (24000/1001)", FrameRate.Fps23976),
        ("24 fps", FrameRate.Fps24),
        ("25 fps (PAL)", FrameRate.Fps25),
        ("29.97 fps (30000/1001)", FrameRate.Fps2997),
        ("30 fps", FrameRate.Fps30),
        ("50 fps", FrameRate.Fps50),
        ("59.94 fps (60000/1001)", FrameRate.Fps5994),
        ("60 fps", FrameRate.Fps60)
    ];

    public int ResultWidth { get; private set; }
    public int ResultHeight { get; private set; }
    public FrameRate ResultFrameRate { get; private set; }

    public ProjectSettingsDialog(Project project)
    {
        InitializeComponent();
        WidthBox.Text = project.Width.ToString();
        HeightBox.Text = project.Height.ToString();
        ResultWidth = project.Width;
        ResultHeight = project.Height;
        ResultFrameRate = project.FrameRate;

        int selectedIdx = 4; // default 30 fps
        for (int i = 0; i < FpsOptions.Length; i++)
        {
            FpsBox.Items.Add(new ComboBoxItem { Content = FpsOptions[i].Label, Tag = FpsOptions[i].Rate });
            if (Math.Abs(FpsOptions[i].Rate.Value - project.FrameRate.Value) < 0.05)
                selectedIdx = i;
        }
        FpsBox.SelectedIndex = selectedIdx;
    }

    private void Preset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (PresetBox.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            var parts = tag.Split('x');
            if (parts.Length == 2)
            {
                WidthBox.Text = parts[0];
                HeightBox.Text = parts[1];
            }
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(WidthBox.Text, out int w) || !int.TryParse(HeightBox.Text, out int h) || w < 160 || h < 120)
        {
            MessageBox.Show(this, "Enter valid dimensions (at least 160 x 120).", "Project Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ResultWidth = w & ~1;
        ResultHeight = h & ~1;
        if (FpsBox.SelectedItem is ComboBoxItem item && item.Tag is FrameRate fr)
            ResultFrameRate = fr;

        DialogResult = true;
        Close();
    }
}
