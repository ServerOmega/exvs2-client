using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Exvs2.Client;

/// <summary>A small notification popup in the bottom-right corner (works the same on Windows and Linux; no OS toast API).</summary>
public static class Toast
{
    public static void Show(string title, string body)
    {
        var w = new Window
        {
            SystemDecorations = SystemDecorations.None, Topmost = true, ShowInTaskbar = false, ShowActivated = false, CanResize = false,
            Width = 320, SizeToContent = SizeToContent.Height, Background = new SolidColorBrush(Color.Parse("#1b212b")), Icon = App.Icon(),
            Content = new Border
            {
                Padding = new Thickness(14), BorderBrush = new SolidColorBrush(Color.Parse("#4b8df0")), BorderThickness = new Thickness(0, 0, 0, 3),
                Child = new StackPanel { Spacing = 4, Children = {
                    new TextBlock { Text = title, FontWeight = FontWeight.Bold, Foreground = Brushes.White },
                    new TextBlock { Text = body, Foreground = new SolidColorBrush(Color.Parse("#d7e0ea")), TextWrapping = TextWrapping.Wrap } } },
            },
        };
        w.Opened += (_, _) =>
        {
            var s = w.Screens.Primary?.WorkingArea;
            if (s is { } a) w.Position = new PixelPoint(a.Right - (int)(w.Bounds.Width * w.RenderScaling) - 16, a.Bottom - (int)(w.Bounds.Height * w.RenderScaling) - 16);
        };
        w.PointerPressed += (_, _) => w.Close();
        w.Show();
        DispatcherTimer.RunOnce(() => { if (w.IsVisible) w.Close(); }, TimeSpan.FromSeconds(6));
    }
}
