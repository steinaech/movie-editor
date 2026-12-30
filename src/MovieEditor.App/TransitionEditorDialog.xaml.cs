using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MovieEditor.Core;

namespace MovieEditor.App;

public partial class TransitionEditorDialog : Window
{
    private readonly Action<TransitionConfig>? _onLiveChanged;
    private bool _suppressCallbacks;

    public TransitionConfig ResultConfig { get; private set; }
    public long ResultDurationFlicks { get; private set; }

    public TransitionEditorDialog(
        TransitionConfig existing,
        long durationFlicks,
        Action<TransitionConfig>? onLiveChanged = null)
    {
        InitializeComponent();
        ResultConfig = existing.Clone();
        ResultDurationFlicks = durationFlicks;
        _onLiveChanged = onLiveChanged;

        _suppressCallbacks = true;
        foreach (TransitionType kind in Enum.GetValues<TransitionType>())
        {
            var item = new ComboBoxItem
            {
                Content = SetTransitionCommand.FormatTransitionName(kind),
                Tag = kind,
                IsSelected = kind == ResultConfig.Kind
            };
            TypeBox.Items.Add(item);
        }
        DurationBox.Text = Flicks.ToSeconds(durationFlicks).ToString("0.##", CultureInfo.InvariantCulture);
        _suppressCallbacks = false;

        BuildParameterControls();
    }

    private void TypeBox_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressCallbacks) return;
        if (TypeBox.SelectedItem is ComboBoxItem item && item.Tag is TransitionType kind && kind != ResultConfig.Kind)
        {
            ResultConfig = TransitionCatalog.CreateDefault(kind);
            BuildParameterControls();
            _onLiveChanged?.Invoke(ResultConfig);
        }
    }

    private void BuildParameterControls()
    {
        ParametersHost.Children.Clear();

        foreach (TransitionParameterSpec spec in TransitionCatalog.GetParameters(ResultConfig.Kind))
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

                panel.Children.Add(header);
                panel.Children.Add(slider);
                ParametersHost.Children.Add(panel);
            }
        }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        ResultConfig = TransitionCatalog.CreateDefault(ResultConfig.Kind);
        BuildParameterControls();
        _onLiveChanged?.Invoke(ResultConfig);
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (double.TryParse(DurationBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) && sec >= 0)
        {
            ResultDurationFlicks = Flicks.FromSeconds(sec);
        }
        DialogResult = true;
        Close();
    }
}
