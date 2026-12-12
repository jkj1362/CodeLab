using System;
using System.IO;
using Microsoft.Win32;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace PenAnnotationOverlay;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        bool background = Array.IndexOf(args, "--background") >= 0;
        using var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PenAnnotationOverlay.Show");
        using var instance = new Mutex(true, @"Local\PenAnnotationOverlay", out bool firstInstance);
        if (!firstInstance)
        {
            if (!background) showRequest.Set();
            return;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var host = new HwndSource(new HwndSourceParameters("PenAnnotationOverlay.Hotkey")
        {
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
            WindowStyle = 0
        });
        using var menu = new Forms.ContextMenuStrip();
        using var tray = new Forms.NotifyIcon
        {
            Icon = Drawing.SystemIcons.Application,
            Text = "펜 주석 · Alt+Q",
            ContextMenuStrip = menu,
            Visible = true
        };

        OverlayWindow? overlay = null;
        TabletMonitor? tabletMonitor = null;
        bool changingFrame = false;

        void Toggle(bool newFrame, bool drawOnFirst = true)
        {
            if (changingFrame || overlay?.IsSaving == true) return;
            if (!newFrame && overlay is not null)
            {
                if (overlay.IsVisible) overlay.SetDrawingMode(!overlay.IsDrawingMode);
                else overlay.ShowInMode(drawOnFirst);
                tabletMonitor?.SetPenWake(false);
                return;
            }

            var monitor = Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds;
            OverlayWindow? previous = overlay;
            bool useDrawing = previous?.IsDrawingMode ?? drawOnFirst;
            bool wasVisible = previous?.IsVisible == true;
            OverlayWindow? replacement = null;
            changingFrame = true;
            try
            {
                if (previous?.HasUnsavedChanges == true &&
                    !Confirm("주석을 PNG로 저장하지 않았습니다. 새로 시작할까요?"))
                    return;

                previous?.Hide();

                replacement = new OverlayWindow(monitor);
                replacement.NewFrameRequested += (_, _) => QueueToggle(true);
                replacement.HideRequested += (_, _) => HideOverlay();
                replacement.Closed += (_, _) =>
                {
                    if (ReferenceEquals(overlay, replacement)) overlay = null;
                };
                replacement.ShowInMode(useDrawing);
                overlay = replacement;
                tabletMonitor?.SetPenWake(false);
                previous?.Close();
            }
            catch (Exception exception)
            {
                replacement?.Close();
                overlay = previous;
                if (wasVisible) previous?.ShowInMode(useDrawing);
                MessageBox.Show(exception.Message, "드로우 모드를 열 수 없습니다");
            }
            finally
            {
                changingFrame = false;
            }
        }
        void ShowOverlay()
        {
            if (changingFrame || overlay?.IsSaving == true) return;
            if (overlay?.IsVisible != true) Toggle(false, drawOnFirst: false);
        }

        void HideOverlay()
        {
            if (changingFrame || overlay is null || overlay.IsSaving) return;
            overlay.SetDrawingMode(false);
            overlay.Hide();
            tabletMonitor?.SetPenWake(true);
        }

        void Quit()
        {
            if (changingFrame || overlay?.IsSaving == true) return;
            changingFrame = true;
            try
            {
                if (overlay?.HasUnsavedChanges == true &&
                    !Confirm("현재 화면의 주석을 저장하지 않았습니다. 종료할까요?"))
                    return;

                overlay?.Close();
                app.Shutdown();
            }
            finally
            {
                changingFrame = false;
            }
        }
        bool Confirm(string question)
        {
            const string caption = "펜 주석";
            return (overlay?.IsVisible == true
                ? MessageBox.Show(overlay, question, caption, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                : MessageBox.Show(question, caption, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No))
                == MessageBoxResult.Yes;
        }

        void QueueToggle(bool newFrame) => app.Dispatcher.BeginInvoke(new Action(() => Toggle(newFrame)));

        menu.Items.Add("도구 막대 표시", null, (_, _) => ShowOverlay());
        menu.Items.Add("드로우 모드 전환", null, (_, _) => QueueToggle(false));
        menu.Items.Add("드로우 모드 새로 시작", null, (_, _) => QueueToggle(true));
        const string startupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string startupName = "PenAnnotationOverlay";
        var startOnLogin = new Forms.ToolStripMenuItem("Windows 로그인 시 시작");
        menu.Opening += (_, _) =>
        {
            try
            {
                using RegistryKey? entries = Registry.CurrentUser.OpenSubKey(startupKey);
                startOnLogin.Checked = entries?.GetValue(startupName) is string;
                startOnLogin.Enabled = true;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException)
            {
                startOnLogin.Enabled = false;
            }
        };
        startOnLogin.Click += (_, _) =>
        {
            try
            {
                using RegistryKey entries = Registry.CurrentUser.CreateSubKey(startupKey);
                if (entries.GetValue(startupName) is string)
                {
                    entries.DeleteValue(startupName, throwOnMissingValue: false);
                    startOnLogin.Checked = false;
                    return;
                }

                string executable = Environment.ProcessPath ?? "";
                if (!string.Equals(Path.GetFileName(executable), "PenAnnotationOverlay.exe", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("시작 메뉴에서 펜 주석을 열고 다시 설정하세요.");
                entries.SetValue(startupName, $"\"{executable}\" --background", RegistryValueKind.String);
                startOnLogin.Checked = true;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException)
            {
                MessageBox.Show(error.Message, "시작 설정을 변경할 수 없습니다");
            }
        };
        menu.Items.Add(startOnLogin);
        menu.Items.Add("종료", null, (_, _) => Quit());
        tray.DoubleClick += (_, _) => QueueToggle(false);
        host.AddHook((IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (message != 0x0312) return IntPtr.Zero;
            int id = wParam.ToInt32();
            if (id == 1)
            {
                handled = true;
                QueueToggle(false);
            }
            return IntPtr.Zero;
        });
        bool toggleRegistered = Native.RegisterHotKey(host.Handle, 1, 0x4001, 0x51);
        if (!toggleRegistered) tray.Text = "펜 주석 · 트레이에서 전환";
        var showWait = ThreadPool.RegisterWaitForSingleObject(showRequest, (_, _) =>
        {
            _ = app.Dispatcher.BeginInvoke(new Action(ShowOverlay));
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        using var deviceMonitor = new TabletMonitor(host, ShowOverlay);
        tabletMonitor = deviceMonitor;
        _ = app.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!background) ShowOverlay();
            deviceMonitor.CheckAttached();
            if (overlay?.IsVisible != true) deviceMonitor.SetPenWake(true);
        }));
        try
        {
            app.Run();
        }
        finally
        {
            showWait.Unregister(null);
            if (toggleRegistered) Native.UnregisterHotKey(host.Handle, 1);
            tray.Visible = false;
        }
    }
}
