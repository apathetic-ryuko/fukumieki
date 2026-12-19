using Avalonia.Controls;
using Avalonia.Input;

namespace Fukumieki;

public sealed partial class MascotWindow : Window
{
    public MascotWindow() => InitializeComponent();

    private void StartDragging(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void CloseOnEscape(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (Content is not IntradayPanel panel || !panel.DismissSpeech()) Close();
        }
    }
}
