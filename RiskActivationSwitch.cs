using System;
using Avalonia.Controls;

namespace Fukumieki;

public sealed class RiskActivationSwitch : ToggleSwitch
{
    protected override Type StyleKeyOverride => typeof(ToggleSwitch);

    public event Action? ActivationRequested;

    protected override void Toggle()
    {
        if (IsChecked == true)
            base.Toggle();
        else
            ActivationRequested?.Invoke();
    }
}
