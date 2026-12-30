using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MovieEditor.Core;

namespace MovieEditor.App;

public partial class EffectEditorDialog : Window
{
    private readonly Action<EffectConfig>? _onLiveChanged;
    private readonly List<Action> _refreshControls = [];
    private bool _suppressCallbacks;

    public EffectConfig ResultConfig { get; private set; }
    public long ResultFadeInFlicks { get; private set; }
    public long ResultFadeOutFlicks { get; private set; }

    public EffectEditorDialog(
        EffectConfig existing,
        long fadeInFlicks,
        long fadeOutFlicks,
        Action<EffectConfig>? onLiveChanged = null)
    {
        InitializeComponent();
        ResultConfig = existing.Clone();
        _onLiveChanged = onLiveChanged;

        EffectTitleText.Text = $"★  {AddClipEffectCommand.FormatEffectName(ResultConfig.Kind)}";
        FadeInBox.Text = Flicks.ToSeconds(fadeInFlicks).ToString("0.##", CultureInfo.InvariantCulture);
        FadeOutBox.Text = Flicks.ToSeconds(fadeOutFlicks).ToString("0.##", CultureInfo.InvariantCulture);

        BuildParameterControls();
    }

    private void BuildParameterControls()
    {
        ParametersHost.Children.Clear();
        _refreshControls.Clear();

        foreach (EffectParameterSpec spec in EffectCatalog.GetParameters(ResultConfig.Kind))
        {
            if (spec.IsBoolean)
            {
                var cb = new CheckBox
                {
                    Content = spec.Label,
                    IsChecked = ResultConfig.GetParam(spec.Key) >= 0.5,
                    Margin = new Thickness(0, 4, 0, 10)
                };
                AutomationProperties.SetName(cb, spec.Label);
                cb.Checked += (_, _) =>
                {
                    if (_suppressCallbacks) return;
                    ResultConfig.SetParam(spec.Key, 1.0);
                    _onLiveChanged?.Invoke(ResultConfig);
                };
                cb.Unchecked += (_, _) =>
                {
                    if (_suppressCallbacks) return;
                    ResultConfig.SetParam(spec.Key, 0.0);
                    _onLiveChanged?.Invoke(ResultConfig);
                };
                _refreshControls.Add(() => cb.IsChecked = ResultConfig.GetParam(spec.Key) >= 0.5);
                ParametersHost.Children.Add(cb);
            }
            else
            {
                var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
                var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                var valText = new TextBlock
                {
                    Text = $"{ResultConfig.GetParam(spec.Key):0}{spec.Unit}",
                    FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                    FontWeight = FontWeights.SemiBold
                };
                DockPanel.SetDock(valText, Dock.Right);
                header.Children.Add(valText);
                header.Children.Add(new TextBlock { Text = spec.Label, FontWeight = FontWeights.SemiBold });

                var slider = new Slider
                {
                    Minimum = spec.Min,
                    Maximum = spec.Max,
                    Value = ResultConfig.GetParam(spec.Key),
                    TickFrequency = spec.Step,
                    IsSnapToTickEnabled = spec.Step >= 1.0
                };
                AutomationProperties.SetName(slider, spec.Label);
                slider.ValueChanged += (_, e) =>
                {
                    if (_suppressCallbacks) return;
                    double rounded = Math.Round(e.NewValue / spec.Step) * spec.Step;
                    ResultConfig.SetParam(spec.Key, rounded);
                    valText.Text = $"{rounded:0}{spec.Unit}";
                    _onLiveChanged?.Invoke(ResultConfig);
                };

                _refreshControls.Add(() =>
                {
                    double v = ResultConfig.GetParam(spec.Key);
                    slider.Value = v;
                    valText.Text = $"{v:0}{spec.Unit}";
                });

                panel.Children.Add(header);
                panel.Children.Add(slider);
                ParametersHost.Children.Add(panel);
            }
        }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        ResultConfig = EffectCatalog.CreateDefault(ResultConfig.Kind);
        _suppressCallbacks = true;
        foreach (var refresh in _refreshControls) refresh();
        _suppressCallbacks = false;
        _onLiveChanged?.Invoke(ResultConfig);
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        double fi = double.TryParse(FadeInBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v1) && v1 >= 0 ? v1 : 0;
        double fo = double.TryParse(FadeOutBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v2) && v2 >= 0 ? v2 : 0;
        ResultFadeInFlicks = Flicks.FromSeconds(fi);
        ResultFadeOutFlicks = Flicks.FromSeconds(fo);
        DialogResult = true;
        Close();
    }
}
