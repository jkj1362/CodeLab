using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace PenAnnotationOverlay;

// Large, click-through number shown in the middle of every display so the user can tell which is which.
internal sealed class ScreenBadge : Window
{
    private const int BadgePixels = 280;
    private static readonly List<ScreenBadge> Visible = new();

    // Windows names displays \\.\DISPLAY1, \\.\DISPLAY2, ... which matches the numbers in Display settings.
    internal static int NumberOf(Forms.Screen screen)
    {
        Match digits = Regex.Match(screen.DeviceName, @"(\d+)$");
        return digits.Success ? int.Parse(digits.Value) : 0;
    }

    internal static string PlaceOf(Forms.Screen screen)
    {
        Drawing.Rectangle b = screen.Bounds;
        Drawing.Rectangle primary = Forms.Screen.PrimaryScreen?.Bounds ?? b;
        if (screen.Primary) return "기본 화면";
        if (b.Y < primary.Y) return "위쪽";
        if (b.Y > primary.Y) return "아래쪽";
        return b.X < primary.X ? "왼쪽" : "오른쪽";
    }

    internal static void ShowAll()
    {
        HideAll();
        foreach (Forms.Screen screen in Forms.Screen.AllScreens)
        {
            var badge = new ScreenBadge(screen);
            Visible.Add(badge);
            badge.Show();
            Native.Place(badge, CenterOn(screen.Bounds));
            badge.MakeClickThrough();
        }
    }

    internal static void HideAll()
    {
        foreach (ScreenBadge badge in Visible) badge.Close();
        Visible.Clear();
    }

    private static Drawing.Rectangle CenterOn(Drawing.Rectangle screen) => new(
        screen.Left + (screen.Width - BadgePixels) / 2, screen.Top + (screen.Height - BadgePixels) / 2,
        BadgePixels, BadgePixels);

    private ScreenBadge(Forms.Screen screen)
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        FontFamily = new FontFamily("Malgun Gothic");
        Width = Height = 200;

        var number = new TextBlock
        {
            Text = NumberOf(screen).ToString(), FontSize = 140, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xF0, 0xFB, 0xFC)),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, -10, 0, -10)
        };
        var caption = new TextBlock
        {
            Text = $"{PlaceOf(screen)} · {screen.Bounds.Width}×{screen.Bounds.Height}", FontSize = 20,
            Foreground = new SolidColorBrush(Color.FromRgb(0x78, 0xE2, 0xEC)),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(number);
        stack.Children.Add(caption);
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x14, 0x26, 0x36)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x78, 0xE2, 0xEC)),
            BorderThickness = new Thickness(4), CornerRadius = new CornerRadius(24), Child = stack
        };
    }

    private void MakeClickThrough()
    {
        const int exStyle = -20;
        const int transparent = 0x20, toolWindow = 0x80, noActivate = 0x08000000;
        IntPtr handle = new WindowInteropHelper(this).Handle;
        long style = GetWindowLongPtr(handle, exStyle).ToInt64();
        SetWindowLongPtr(handle, exStyle, new IntPtr(style | transparent | toolWindow | noActivate));
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
}
