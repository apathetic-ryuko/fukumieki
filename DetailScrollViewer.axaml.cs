using System;
using Avalonia.Controls;

namespace Fukumieki;

public sealed partial class DetailScrollViewer : ScrollViewer
{
    public DetailScrollViewer() => InitializeComponent();

    protected override Type StyleKeyOverride => typeof(ScrollViewer);
}
