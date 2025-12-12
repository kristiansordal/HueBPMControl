using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace HueHapi;

public partial class ColorPickerDialog : Window
{
    public Color? SelectedColor { get; private set; }

    public ColorPickerDialog()
    {
        InitializeComponent();
        DataContext = this;
        OkButton.Click += OnOkClick;
        CancelButton.Click += OnCancelClick;
    }

    public ColorPickerDialog(Color initialColor) : this()
    {
        Picker.Color = initialColor;
    }

    private void OnOkClick(object? sender, RoutedEventArgs e)
    {
        SelectedColor = Picker.Color;
        Close(true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }
}
