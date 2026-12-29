using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;

namespace KemonoDownloader.Wpf.Helpers;

public partial class NumberField : System.Windows.Controls.UserControl
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(int), typeof(NumberField),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            (d, _) => ((NumberField)d).Refresh()));

    public int Value { get => (int)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public int Minimum { get; set; }
    public int Maximum { get; set; } = int.MaxValue;
    public int Step { get; set; } = 1;
    public bool Valid => int.TryParse(Editor.Text, out int n) && n >= Minimum && n <= Maximum;
    private bool _editing;

    public NumberField()
    {
        InitializeComponent();
        Refresh();
        bool ready = false;
        Loaded += (_, _) =>
        {
            if (ready) return;
            ready = true;
            Editor.ToolTip = $"整数范围 {Minimum} – {Maximum}";
            Refresh();
        };
    }

    public void Refresh()
    {
        if (!_editing && Editor != null) Editor.Text = Value.ToString();
    }

    private void OnEdit(object sender, TextChangedEventArgs e)
    {
        if (Error == null) return;
        Error.Text = $"请输入 {Minimum} – {Maximum} 的整数";
        Error.Visibility = Valid ? Visibility.Collapsed : Visibility.Visible;
        if (!Valid) return;
        _editing = true;
        try { SetCurrentValue(ValueProperty, int.Parse(Editor.Text)); }
        finally { _editing = false; }
    }

    private void Change(int direction)
    {
        Editor.Text = Math.Clamp((long)Value + direction * Step, Minimum, Maximum).ToString();
    }

    private void Increase(object sender, RoutedEventArgs e) => Change(1);
    private void Decrease(object sender, RoutedEventArgs e) => Change(-1);
    private void OnKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down)) return;
        Change(e.Key == Key.Up ? 1 : -1);
        e.Handled = true;
    }
}
