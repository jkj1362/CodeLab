using System;
using System.IO;
using System.Linq;
using Microsoft.Win32;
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
}
