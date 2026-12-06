using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media;

namespace GHelper.Linux.UI;

/// <summary>
/// Windows G-Helper lays slider rows out as "label ........ bold value" with
/// the slider on its own line below. The port's XAML uses one-line rows
/// (label | slider | value); this turns those into the Windows shape.
/// </summary>
public static class WinLayout
{
    public static void StackSliderRows(ILogical root)
    {
        foreach (var grid in root.GetLogicalDescendants().OfType<Grid>().ToList())
        {
            if (grid.ColumnDefinitions.Count != 3 || grid.RowDefinitions.Count != 0 || grid.Children.Count != 3)
                continue;
            if (grid.Children[0] is not TextBlock label
                || grid.Children[1] is not Slider slider
                || grid.Children[2] is not TextBlock value)
                continue;

            grid.ColumnDefinitions = new ColumnDefinitions("*,Auto");
            grid.RowDefinitions = new RowDefinitions("Auto,Auto");
            grid.Margin = new Thickness(0, 6);

            Grid.SetColumn(label, 0);
            label.Classes.Remove("label-dim");
            label.Foreground = new SolidColorBrush(Color.Parse("#F0F0F0"));

            Grid.SetColumn(value, 1);
            value.FontWeight = FontWeight.Bold;
            value.Foreground = new SolidColorBrush(Color.Parse("#F0F0F0"));
            value.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;

            Grid.SetRow(slider, 1);
            Grid.SetColumn(slider, 0);
            Grid.SetColumnSpan(slider, 2);
        }
    }
}
