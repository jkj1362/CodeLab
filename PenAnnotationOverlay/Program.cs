using System;
using System.Collections.Generic;
using System.Linq;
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
        if (Array.IndexOf(args, "--stop-pen-watch") >= 0)
        {
            Environment.ExitCode = PenWakeWatcher.Stop();
            return;
        }
        if (Array.IndexOf(args, "--background") >= 0 || Array.IndexOf(args, "--pen-watch") >= 0)
        {
            PenWakeWatcher.Run();
            return;
        }
        RunOverlay();
    }

    private static void RunOverlay()
    {
        using var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PenAnnotationOverlay.Show");
        using var instance = new Mutex(true, PenWakeWatcher.OverlayMutex, out bool firstInstance);
        if (!firstInstance)
        {
            showRequest.Set();
            return;
        }
        PenWakeWatcher.EnsureRunning();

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
            Text = "펜 주석 · Alt+Q 일반 · Alt+A 오버레이",
            ContextMenuStrip = menu,
            Visible = true
        };

        using var penRequest = new EventWaitHandle(false, EventResetMode.AutoReset, PenWakeWatcher.OverlayPenRequest);
        using var followPen = new EventWaitHandle(false, EventResetMode.ManualReset, PenWakeWatcher.OverlayFollowsPen);
        using var drawingCapture = new EventWaitHandle(false, EventResetMode.ManualReset, PenWakeWatcher.OverlayDrawingCapture);
        var displays = new Dictionary<string, OverlayWindow>(StringComparer.OrdinalIgnoreCase);
        OverlayWindow? overlay = null;
        Drawing.Rectangle activeBounds = default;
        bool changingFrame = false;
        bool enteringDrawing = false;
        bool captureBlocked = false;
        long penWakeAt = 0;
        int pendingPenRequest = 0;
        const string settingsKey = PenDisplay.SettingsKey;
        const string smoothingValue = "StrokeSmoothing";
        StrokeSmoothing smoothing = StrokeSmoothing.Off;
        try
        {
            using RegistryKey? settings = Registry.CurrentUser.OpenSubKey(settingsKey);
            if (settings?.GetValue(smoothingValue) is int value && Enum.IsDefined((StrokeSmoothing)value))
                smoothing = (StrokeSmoothing)value;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // Use the default when the preferences cannot be read.
        }

        void RefreshPenWake()
        {
            bool block = enteringDrawing || overlay?.IsDrawingMode == true;
            if (block != captureBlocked)
            {
                captureBlocked = block;
                penRequest.Reset();
                if (block)
                {
                    followPen.Reset();
                    drawingCapture.Set();
                }
                else
                {
                    drawingCapture.Reset();
                    penWakeAt = Environment.TickCount64 + 650;
                }
                PenWakeWatcher.NotifyCaptureChanged(block);
            }

            if (!changingFrame && !captureBlocked) followPen.Set();
            else followPen.Reset();
        }

        OverlayWindow CreateOverlay(Forms.Screen display)
        {
            var window = new OverlayWindow(display.Bounds) { Smoothing = smoothing };
            window.NewFrameRequested += (_, _) => QueueToggle(true, window.IsPlainBoard);
            window.HideRequested += (_, _) => HideOverlay();
            window.DrawingModeChanged += (_, _) =>
            {
                RefreshPenWake();
                // If the selected display changed during drawing, move the toolbar
                // after the current drawing session ends.
                _ = app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (overlay is { IsVisible: true, IsDrawingMode: false } &&
                        PenDisplay.SelectedScreen().Bounds != activeBounds)
                        OpenOnSelectedDisplay(draw: false);
                }));
            };
            window.Closed += (_, _) =>
            {
                if (displays.TryGetValue(display.DeviceName, out var saved) && ReferenceEquals(saved, window))
                    displays.Remove(display.DeviceName);
                if (!ReferenceEquals(overlay, window)) return;
                overlay = null;
                RefreshPenWake();
            };
            return window;
        }

        void OpenOnSelectedDisplay(bool draw, bool reset = false, bool plain = false)
        {
            if (changingFrame || overlay?.IsSaving == true) return;
            var display = PenDisplay.SelectedScreen();
            displays.TryGetValue(display.DeviceName, out OverlayWindow? existing);

            changingFrame = true;
            enteringDrawing = draw;
            RefreshPenWake();
            OverlayWindow? previous = overlay;
            OverlayWindow? next = null;
            Drawing.Rectangle previousBounds = activeBounds;
            bool wasVisible = previous?.IsVisible == true;
            bool wasDrawing = previous?.IsDrawingMode == true;
            bool wasPlain = previous?.IsPlainBoard == true;
            OverlayWindow? created = null;
            try
            {
                if (reset && existing?.HasUnsavedChanges == true &&
                    !Confirm("이 모니터의 주석을 PNG로 저장하지 않았습니다. 새로 시작할까요?"))
                    return;

                var window = next = !reset && existing is not null ? existing : created = CreateOverlay(display);
                foreach (var other in displays.Values)
                {
                    if (ReferenceEquals(other, window) || !other.IsVisible) continue;
                    if (other.IsDrawingMode) other.SetDrawingMode(false);
                    other.Hide();
                }

                window.SetMonitorBounds(display.Bounds);
                if (window.IsVisible) window.SetDrawingMode(draw, plain);
                else window.ShowInMode(draw, plain);

                displays[display.DeviceName] = window;
                overlay = window;
                activeBounds = display.Bounds;
                if (reset) existing?.Close();
            }
            catch (Exception exception)
            {
                if (created is not null) created.Close();
                else if (next is { IsVisible: true } && !ReferenceEquals(next, previous)) next.Hide();
                overlay = previous;
                activeBounds = previousBounds;
                if (wasVisible) previous?.ShowInMode(wasDrawing, wasPlain);
                MessageBox.Show(exception.Message, "드로우 모드를 열 수 없습니다");
            }
            finally
            {
                enteringDrawing = false;
                changingFrame = false;
                RefreshPenWake();
            }
        }

        void ShowOverlay()
        {
            if (captureBlocked || changingFrame || overlay?.IsDrawingMode == true) return;
            if (overlay?.IsVisible != true || PenDisplay.SelectedScreen().Bounds != activeBounds)
                OpenOnSelectedDisplay(draw: false);
        }

        void HideOverlay()
        {
            if (changingFrame || overlay is null || overlay.IsSaving) return;
            overlay.SetDrawingMode(false);
            overlay.Hide();
            PenWakeWatcher.DelayWake();
            penWakeAt = Environment.TickCount64 + 650;
            RefreshPenWake();
        }

        void Quit()
        {
            if (changingFrame || overlay?.IsSaving == true) return;
            changingFrame = true;
            try
            {
                if (displays.Values.Any(window => window.HasUnsavedChanges) &&
                    !Confirm("저장하지 않은 모니터 주석이 있습니다. 종료할까요?"))
                    return;

                followPen.Reset();
                PenWakeWatcher.DelayWake();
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

        // plain: the opaque black board (Alt+Q); otherwise the translucent overlay (Alt+A). Asking for
        // the style that is already open leaves drawing; asking for the other style switches to it.
        void QueueToggle(bool newFrame, bool plain = true) => app.Dispatcher.BeginInvoke(new Action(() =>
        {
            bool drawing = overlay is { IsVisible: true, IsDrawingMode: true };
            bool sameStyle = drawing && overlay!.IsPlainBoard == plain;
            OpenOnSelectedDisplay(draw: newFrame ? drawing || overlay is null : !sameStyle, reset: newFrame, plain: plain);
        }));

        menu.Items.Add("도구 막대 표시", null, (_, _) => ShowOverlay());
        menu.Items.Add("일반 드로우 전환 (Alt+Q)", null, (_, _) => QueueToggle(false, plain: true));
        menu.Items.Add("오버레이 드로우 전환 (Alt+A)", null, (_, _) => QueueToggle(false, plain: false));
        menu.Items.Add("드로우 새로 시작", null, (_, _) =>
            QueueToggle(true, overlay is { IsVisible: true, IsDrawingMode: true } ? overlay.IsPlainBoard : true));
        var displayMenu = new Forms.ToolStripMenuItem("주석 화면");
        void SelectDisplay(string deviceName)
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(settingsKey);
                key.SetValue("Display", deviceName, RegistryValueKind.String);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                MessageBox.Show(error.Message, "화면 설정을 저장할 수 없습니다");
                return;
            }
            // Move the toolbar to the chosen display right away.
            if (overlay?.IsVisible == true && overlay.IsDrawingMode == false) OpenOnSelectedDisplay(draw: false);
            else if (overlay?.IsVisible != true) ShowOverlay();
        }
        displayMenu.DropDownOpening += (_, _) =>
        {
            displayMenu.DropDownItems.Clear();
            try { ScreenBadge.ShowAll(); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                ScreenBadge.HideAll();
            }
            string selected = PenDisplay.SelectedScreen().DeviceName;
            foreach (var screen in Forms.Screen.AllScreens.OrderBy(ScreenBadge.NumberOf))
            {
                string name = screen.DeviceName;
                var item = new Forms.ToolStripMenuItem($"화면 {ScreenBadge.NumberOf(screen)}")
                {
                    Checked = string.Equals(selected, name, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += (_, _) => SelectDisplay(name);
                displayMenu.DropDownItems.Add(item);
            }
        };
        displayMenu.DropDownClosed += (_, _) => ScreenBadge.HideAll();
        menu.Closed += (_, _) => ScreenBadge.HideAll();
        menu.Items.Add(displayMenu);
        var smoothingMenu = new Forms.ToolStripMenuItem("손떨림 보정");
        foreach (var (strength, label) in new[]
                 {
                     (StrokeSmoothing.Off, "끄기"),
                     (StrokeSmoothing.Light, "약하게"),
                     (StrokeSmoothing.Strong, "강하게")
                 })
        {
            var item = new Forms.ToolStripMenuItem(label);
            smoothingMenu.DropDownOpening += (_, _) => item.Checked = smoothing == strength;
            item.Click += (_, _) =>
            {
                if (smoothing == strength) return;
                try
                {
                    using RegistryKey key = Registry.CurrentUser.CreateSubKey(settingsKey);
                    key.SetValue(smoothingValue, (int)strength, RegistryValueKind.DWord);
                }
                catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                {
                    MessageBox.Show(error.Message, "손떨림 보정 설정을 저장할 수 없습니다");
                    return;
                }

                smoothing = strength;
                foreach (var window in displays.Values) window.Smoothing = strength;
            };
            smoothingMenu.DropDownItems.Add(item);
        }
        menu.Items.Add(smoothingMenu);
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
                entries.SetValue(startupName, $"\"{executable}\" --pen-watch", RegistryValueKind.String);
                startOnLogin.Checked = true;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException)
            {
                MessageBox.Show(error.Message, "시작 설정을 변경할 수 없습니다");
            }
        };
        menu.Items.Add(startOnLogin);
        menu.Items.Add("종료 (펜 감지 계속)", null, (_, _) => Quit());
        tray.DoubleClick += (_, _) => QueueToggle(false, plain: true);
        host.AddHook((IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (message != 0x0312) return IntPtr.Zero;
            int id = wParam.ToInt32();
            if (id is 1 or 2)
            {
                handled = true;
                QueueToggle(false, plain: id == 1);
            }
            return IntPtr.Zero;
        });
        bool toggleRegistered = Native.RegisterHotKey(host.Handle, 1, 0x4001, 0x51);
        bool overlayRegistered = Native.RegisterHotKey(host.Handle, 2, 0x4001, 0x41);
        if (!toggleRegistered || !overlayRegistered) tray.Text = "펜 주석 · 트레이에서 전환";
        var showWait = ThreadPool.RegisterWaitForSingleObject(showRequest, (_, _) =>
        {
            _ = app.Dispatcher.BeginInvoke(new Action(ShowOverlay));
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        var penWait = ThreadPool.RegisterWaitForSingleObject(penRequest, (_, _) =>
        {
            if (drawingCapture.WaitOne(0) || Interlocked.Exchange(ref pendingPenRequest, 1) != 0) return;
            _ = app.Dispatcher.BeginInvoke(new Action(() =>
            {
                Interlocked.Exchange(ref pendingPenRequest, 0);
                if (!captureBlocked && Environment.TickCount64 >= penWakeAt) ShowOverlay();
            }));
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        _ = app.Dispatcher.BeginInvoke(new Action(() =>
        {
            ShowOverlay();
            RefreshPenWake();
        }));
        try
        {
            app.Run();
        }
        finally
        {
            penWait.Unregister(null);
            showWait.Unregister(null);
            drawingCapture.Reset();
            PenWakeWatcher.NotifyCaptureChanged(waitForPause: false);
            if (toggleRegistered) Native.UnregisterHotKey(host.Handle, 1);
            if (overlayRegistered) Native.UnregisterHotKey(host.Handle, 2);
            tray.Visible = false;
        }
    }
}
