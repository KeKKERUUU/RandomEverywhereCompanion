using System.Windows;
using System.Windows.Controls;

namespace RandomEverywhereInstaller.App;

/// <summary>Shared label/slider/value geometry; does not own audio settings or playback.</summary>
public partial class AudioLevelRow : UserControl
{
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(nameof(Label), typeof(string), typeof(AudioLevelRow), new PropertyMetadata(string.Empty));
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(AudioLevelRow),
        new FrameworkPropertyMetadata(100d, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public AudioLevelRow() { InitializeComponent(); }
}
