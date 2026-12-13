using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SonicSwitch.UI;

/// <summary>Themed replacements for MessageBox / input boxes so every dialog follows the central theme.</summary>
internal static class Dialogs
{
    public static void Info(Window? owner, string title, string message) => new ThemedDialog(owner, title, message, null, "OK", null).ShowDialog();

    public static bool Confirm(Window? owner, string title, string message, string okText = "OK") =>
        new ThemedDialog(owner, title, message, null, okText, "Cancel").ShowDialog() == true;

    /// <summary>Returns the entered text, or null if cancelled.</summary>
    public static string? Prompt(Window? owner, string title, string message, string initial = "", string okText = "Save")
    {
        var d = new ThemedDialog(owner, title, message, initial, okText, "Cancel");
        return d.ShowDialog() == true ? d.Input : null;
    }
}

internal sealed class ThemedDialog : Window
{
    readonly TextBox? _box;
    public string Input => _box?.Text ?? "";

    public ThemedDialog(Window? owner, string title, string message, string? input, string ok, string? cancel)
    {
        Owner = owner is { IsLoaded: true } ? owner : null;
        WindowStartupLocation = Owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false;
        SizeToContent = SizeToContent.Height; Width = 460;
        Background = ThemeColors.Brush("BgSurface"); Foreground = ThemeColors.Brush("TextPrimary");
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"); FontSize = 14;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold });
        stack.Children.Add(new TextBlock { Text = message, Foreground = ThemeColors.Brush("TextSecondary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), LineHeight = 20 });
        if (input != null)
        {
            _box = new TextBox { Text = input, Margin = new Thickness(0, 16, 0, 0), FontSize = 14 };
            stack.Children.Add(_box);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
        if (cancel != null)
        {
            var c = new Button { Content = cancel, Style = (Style)FindResource("Ghost"), Margin = new Thickness(0, 0, 8, 0), MinWidth = 88 };
            c.Click += (_, _) => DialogResult = false;
            buttons.Children.Add(c);
        }
        var o = new Button { Content = ok, Style = (Style)FindResource("Primary"), MinWidth = 88, IsDefault = true };
        o.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(o);
        stack.Children.Add(buttons);

        var frame = new Border { Child = stack, Padding = new Thickness(26), BorderThickness = new Thickness(1), BorderBrush = ThemeColors.Brush("BorderControl") };
        frame.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not TextBox) { try { DragMove(); } catch { } } };
        Content = frame;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) DialogResult = false; };
        Loaded += (_, _) => { if (_box != null) { _box.Focus(); _box.SelectAll(); } else o.Focus(); };
    }
}
