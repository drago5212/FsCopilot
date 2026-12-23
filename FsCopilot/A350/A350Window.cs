namespace FsCopilot.A350;

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

/// <summary>
/// The A350 extras' options (A350Keys.ini), shown folded in the main window's A350 card. The
/// seat is not here: the main window's seat switch sets it for everything, sticks included.
/// </summary>
public static class A350Options
{
    public static Control Build()
    {
        var col = new StackPanel { Spacing = 6 };

        col.Children.Add(Check("Share what I type on my keyboard (FMS, OIS and EFB fields)", A350Helper.Typing, v => A350Helper.Typing = v));

        var dualOpts = new StackPanel { Spacing = 6, Margin = new Avalonia.Thickness(24, 0, 0, 0) };
        col.Children.Add(Check("Fly together: both sticks, pedals, tillers and toe brakes count", A350Helper.DualInput,
            v => { A350Helper.DualInput = v; dualOpts.IsEnabled = v; }));

        var hold = new NumericUpDown { Minimum = 0.5m, Maximum = 5, Increment = 0.5m, FormatString = "0.0", Width = 120, Value = (decimal)Math.Clamp(A350Helper.TakeoverHold, 0.5, 5) };
        hold.ValueChanged += (_, _) => { if (hold.Value is { } h) A350Helper.TakeoverHold = (double)h; };
        AutomationProperties.SetName(hold, "Seconds to hold the red sidestick button for priority");
        var holdRow = new DockPanel();
        DockPanel.SetDock(hold, Dock.Right);
        holdRow.Children.Add(hold);
        holdRow.Children.Add(new TextBlock { Text = "Seconds to hold the red button for priority", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        dualOpts.Children.Add(holdRow);

        dualOpts.Children.Add(Check("Each stick shows its own pilot's hands", A350Helper.DrawSticks, v => A350Helper.DrawSticks = v));
        dualOpts.Children.Add(Check("Callouts: \"dual input\", \"priority left\", \"priority right\"", A350Helper.Callouts, v => A350Helper.Callouts = v));
        dualOpts.IsEnabled = A350Helper.DualInput;
        col.Children.Add(dualOpts);

        col.Children.Add(new TextBlock
        {
            Text = "Both pilots need the same FS Copilot copy. Changes are used straight away.",
            TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.Parse("#94a3b8")),
        });
        return col;
    }

    static CheckBox Check(string t, bool on, Action<bool> set)
    {
        var c = new CheckBox { Content = new TextBlock { Text = t, TextWrapping = TextWrapping.Wrap }, IsChecked = on };
        AutomationProperties.SetName(c, t);
        c.IsCheckedChanged += (_, _) => set(c.IsChecked == true);
        return c;
    }
}
