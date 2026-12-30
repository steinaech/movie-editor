using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using MovieEditor.Core;

namespace MovieEditor.App;

public partial class TitleEditorDialog : Window
{
    public TitleStyle ResultStyle { get; private set; }
    public long ResultFadeInFlicks { get; private set; }
    public long ResultFadeOutFlicks { get; private set; }

    public TitleEditorDialog(TitleStyle? existing = null, long fadeInFlicks = 0, long fadeOutFlicks = 0)
    {
        InitializeComponent();
        TitleStyle s = existing?.Clone() ?? new TitleStyle();
        ResultStyle = s;

        TitleTextBox.Text = s.Text;
        SizeBox.Text = s.FontSize.ToString("0", CultureInfo.InvariantCulture);
        ColorHexBox.Text = s.ColorHex;
        BoldCheck.IsChecked = s.Bold;
        BackdropCheck.IsChecked = s.ShowBackdrop;
        FadeInBox.Text = Flicks.ToSeconds(fadeInFlicks).ToString("0.##", CultureInfo.InvariantCulture);
        FadeOutBox.Text = Flicks.ToSeconds(fadeOutFlicks).ToString("0.##", CultureInfo.InvariantCulture);

        foreach (ComboBoxItem item in FontBox.Items)
        {
            if (string.Equals(item.Content as string, s.FontFamily, StringComparison.OrdinalIgnoreCase))
            {
                FontBox.SelectedItem = item;
                break;
            }
        }

        foreach (ComboBoxItem item in PositionBox.Items)
        {
            if (string.Equals(item.Tag as string, s.VerticalPosition.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                PositionBox.SelectedItem = item;
                break;
            }
        }
    }

    private void ColorPreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ColorPresetBox.SelectedItem is ComboBoxItem item && item.Tag is string hex)
        {
            ColorHexBox.Text = hex;
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TitleTextBox.Text))
        {
            MessageBox.Show(this, "Please enter title text.", "Title Overlay", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        double fontSize = double.TryParse(SizeBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double fs)
            ? Math.Clamp(fs, 12, 240)
            : 48;
        double fadeIn = double.TryParse(FadeInBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double fi)
            ? Math.Max(0, fi)
            : 0;
        double fadeOut = double.TryParse(FadeOutBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double fo)
            ? Math.Max(0, fo)
            : 0;

        var pos = ((PositionBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "Top" => TitleVerticalAlignment.Top,
            "Center" => TitleVerticalAlignment.Center,
            _ => TitleVerticalAlignment.Bottom
        };

        ResultStyle = new TitleStyle
        {
            Text = TitleTextBox.Text.Trim(),
            FontFamily = (FontBox.SelectedItem as ComboBoxItem)?.Content as string ?? "Segoe UI",
            FontSize = fontSize,
            ColorHex = string.IsNullOrWhiteSpace(ColorHexBox.Text) ? "#FFFFFF" : ColorHexBox.Text.Trim(),
            VerticalPosition = pos,
            Bold = BoldCheck.IsChecked == true,
            ShowBackdrop = BackdropCheck.IsChecked == true
        };
        ResultFadeInFlicks = Flicks.FromSeconds(fadeIn);
        ResultFadeOutFlicks = Flicks.FromSeconds(fadeOut);

        DialogResult = true;
        Close();
    }
}
