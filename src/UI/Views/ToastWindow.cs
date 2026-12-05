using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace GHelper.Linux.UI.Views;

/// <summary>
/// On-screen toast shown on mode, backlight, mic and similar changes, like
/// Windows G-Helper's ToastForm: a translucent black rounded box with large
/// white bold text, centred horizontally 300 px above the bottom of the screen,
/// hidden again after 2 s. It never takes focus or input.
/// </summary>
public sealed class ToastWindow : Window
{
    private const int ToastHeight = 100;
    private const int BottomOffset = 300;

    private static ToastWindow? _instance;

    private readonly TextBlock _text;
    private readonly DispatcherTimer _timer;

    private ToastWindow()
    {
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        CanResize = false;
        Focusable = false;
        IsHitTestVisible = false;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        SizeToContent = SizeToContent.Manual;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Title = "G-Helper OSD";

        _text = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 36,
            FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
        };
        Content = new Border
        {
            // Windows: Color.FromArgb(150, Color.Black), corner radius 10.
            Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)),
            CornerRadius = new CornerRadius(10),
            Child = _text,
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2000) };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            Hide();
        };
    }

    /// <summary>Show <paramref name="text"/> for 2 s. No-op while OSD is disabled.</summary>
    public static void Run(string text)
    {
        if (Helpers.AppConfig.Is("disable_osd") || string.IsNullOrWhiteSpace(text))
            return;
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                _instance ??= new ToastWindow();
                _instance.ShowToast(text);
            }
            catch (Exception ex)
            {
                Helpers.Logger.WriteLine("Toast failed", ex);
            }
        });
    }

    private void ShowToast(string text)
    {
        _timer.Stop();
        _text.Text = text;

        // Windows: Width = max(300, 100 + length * 22), Height = 100.
        Width = Math.Max(300, 100 + text.Length * 22);
        Height = ToastHeight;

        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen != null)
        {
            var bounds = screen.Bounds;
            double scale = screen.Scaling;
            int w = (int)(Width * scale), h = (int)(Height * scale);
            Position = new PixelPoint(
                bounds.X + (bounds.Width - w) / 2,
                bounds.Y + bounds.Height - (int)(BottomOffset * scale) - h);
        }

        Show();
        _timer.Start();
    }
}
