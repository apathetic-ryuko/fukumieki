using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Fukumieki;

public sealed partial class RemoveApiTokenDialog : Window
{
    public RemoveApiTokenDialog()
    {
        InitializeComponent();
        Opened += (_, _) => CancelButton.Focus();
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);

    private void Confirm(object? sender, RoutedEventArgs e) => Close(true);
}
