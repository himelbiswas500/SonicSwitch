using System.Windows;
using System.Windows.Media;

namespace SonicSwitch.UI;

/// <summary>Reads colours from Theme.xaml so code never hard-codes any (tray menu, animations, status dots).</summary>
internal static class ThemeColors
{
    public static Color Wpf(string token) => (Color)Application.Current.FindResource(token + "Color");
    public static Brush Brush(string token) => (Brush)Application.Current.FindResource(token);
    public static System.Drawing.Color Drawing(string token)
    {
        var c = Wpf(token);
        return System.Drawing.Color.FromArgb(c.A, c.R, c.G, c.B);
    }
}
