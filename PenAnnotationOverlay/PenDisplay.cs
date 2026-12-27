using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace PenAnnotationOverlay;

internal static class PenDisplay
{
    internal const string SettingsKey = @"Software\PenAnnotationOverlay";

    internal static Forms.Screen SelectedScreen()
    {
        string? name = null;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SettingsKey);
            name = key?.GetValue("Display") as string;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // Use the primary display if the selection cannot be read.
        }

        return Forms.Screen.AllScreens.FirstOrDefault(screen =>
            string.Equals(screen.DeviceName, name, StringComparison.OrdinalIgnoreCase)) ??
            Forms.Screen.PrimaryScreen ?? Forms.Screen.AllScreens[0];
    }

    // The toolbar position is remembered per display, as an offset from the default place.
    private static string ToolbarValue(Drawing.Rectangle monitor) =>
        "Toolbar " + Forms.Screen.AllScreens.FirstOrDefault(screen => screen.Bounds == monitor)?.DeviceName;

    internal static Vector LoadToolbarOffset(Drawing.Rectangle monitor)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SettingsKey);
            string[] parts = (key?.GetValue(ToolbarValue(monitor)) as string ?? "").Split(',');
            if (parts.Length == 2 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) && double.IsFinite(x) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) && double.IsFinite(y))
                return new Vector(x, y);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // Use the default place if the position cannot be read.
        }
        return default;
    }

    internal static void SaveToolbarOffset(Drawing.Rectangle monitor, Vector offset)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(SettingsKey);
            key.SetValue(ToolbarValue(monitor),
                string.Create(CultureInfo.InvariantCulture, $"{offset.X:0.#},{offset.Y:0.#}"), RegistryValueKind.String);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // The toolbar still stays where it was dropped until the app closes.
        }
    }
}
