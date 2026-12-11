using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Fukumieki;

public sealed partial class MascotWindow : Window
{
    public MascotWindow() => InitializeComponent();

    private void PlaceInScreenCorner(object? sender, EventArgs e)
    {
        if (Screens.Primary is not { } screen)
        {
            return;
        }

        const int margin = 24;
        var area = screen.WorkingArea;
        var windowWidth = (int)Math.Ceiling(Width * screen.Scaling);
        var windowHeight = (int)Math.Ceiling(Height * screen.Scaling);
        var gap = (int)Math.Round(margin * screen.Scaling);

        Position = new PixelPoint(
            Math.Max(area.X, area.Right - windowWidth - gap),
            Math.Max(area.Y, area.Bottom - windowHeight - gap));
    }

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
            Close();
        }
    }

    private void CloseFromMenu(object? sender, RoutedEventArgs e) => Close();
}
