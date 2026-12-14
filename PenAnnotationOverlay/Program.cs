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
            Text = "펜 주석 · Alt+Q",
            ContextMenuStrip = menu,
            Visible = true
        };

        using var penRequest = new EventWaitHandle(false, EventResetMode.AutoReset, PenWakeWatcher.OverlayPenRequest);
        using var followPen = new EventWaitHandle(false, EventResetMode.ManualReset, PenWakeWatcher.OverlayFollowsPen);
        using var penMoved = new EventWaitHandle(false, EventResetMode.AutoReset, PenWakeWatcher.OverlayPenMoved);
        using var drawingCapture = new EventWaitHandle(false, EventResetMode.ManualReset, PenWakeWatcher.OverlayDrawingCapture);
        var displays = new Dictionary<string, OverlayWindow>(StringComparer.OrdinalIgnoreCase);
        OverlayWindow? overlay = null;
        Drawing.Rectangle activeBounds = default;
        bool changingFrame = false;
        bool enteringDrawing = false;
        bool captureBlocked = false;
        long penWakeAt = 0;
        int pendingPenRequest = 0;
        // Display the pen was last seen on. The drawing surface opens there so it matches the
        // tablet's mapping even when the mouse cursor is parked on another display.
        string? penDisplayName = null;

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
            var window = new OverlayWindow(display.Bounds);
            window.NewFrameRequested += (_, _) => QueueToggle(true);
            window.HideRequested += (_, _) => HideOverlay();
            window.DrawingModeChanged += (_, _) =>
            {
                RefreshPenWake();
                // Leaving draw mode (Esc, Alt+Q) on a display other than the pinned one:
                // hand the toolbar over to the pinned display once the change has settled.
                _ = app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (overlay is { IsVisible: true, IsDrawingMode: false } &&
                        PickDisplay(draw: false).Bounds != activeBounds)
                        OpenOnCursor(draw: false);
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

        const string settingsKey = @"Software\PenAnnotationOverlay";
        string? PinnedDisplayName()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(settingsKey);
                return key?.GetValue("Display") as string is { Length: > 0 } name ? name : null;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                return null;
            }
        }

        string? SavedPenDisplay()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(settingsKey);
                return key?.GetValue("PenDisplay") as string is { Length: > 0 } name ? name : null;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                return null;
            }
        }

        // Remember where the pen really is, also for the next run: the driver's own mapping is
        // not always visible to Windows, so what the pen did is the most reliable answer.
        void RememberPenDisplay(string name)
        {
            if (string.Equals(penDisplayName, name, StringComparison.OrdinalIgnoreCase)) return;
            penDisplayName = name;
            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(settingsKey);
                key.SetValue("PenDisplay", name, RegistryValueKind.String);
                // When and where it happened, to explain a pen display that looks wrong.
                key.SetValue("PenDisplayLast", $"{DateTime.Now:HH:mm:ss} {name} cursor={Forms.Cursor.Position}", RegistryValueKind.String);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                // Not persisted; the in-memory value still applies for this run.
            }
        }

        static Forms.Screen? FindDisplay(string? name) => name is null ? null :
            Forms.Screen.AllScreens.FirstOrDefault(s => string.Equals(s.DeviceName, name, StringComparison.OrdinalIgnoreCase));

        // The drawing surface must sit where the pen can reach, or it is useless. In order: where the
        // pen was last seen (this run, else the previous run), the display Windows reports the tablet
        // as mapped to, then the cursor's display. The toolbar pin only places the toolbar.
        Forms.Screen PickDisplay(bool draw)
        {
            if (!draw) return FindDisplay(PinnedDisplayName()) ?? FindDisplay(penDisplayName) ?? FindDisplay(SavedPenDisplay()) ?? Forms.Screen.FromPoint(Forms.Cursor.Position);
            return FindDisplay(penDisplayName) ?? FindDisplay(SavedPenDisplay()) ??
                FindDisplay(PenDisplay.MappedScreens().FirstOrDefault()?.DeviceName) ??
                Forms.Screen.FromPoint(Forms.Cursor.Position);
        }

        void OpenOnCursor(bool draw, bool reset = false)
        {
            if (changingFrame || overlay?.IsSaving == true) return;
            var display = PickDisplay(draw);
            displays.TryGetValue(display.DeviceName, out OverlayWindow? existing);

            changingFrame = true;
            enteringDrawing = draw;
            RefreshPenWake();
            OverlayWindow? previous = overlay;
            OverlayWindow? next = null;
            Drawing.Rectangle previousBounds = activeBounds;
            bool wasVisible = previous?.IsVisible == true;
            bool wasDrawing = previous?.IsDrawingMode == true;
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
                if (window.IsVisible) window.SetDrawingMode(draw);
                else window.ShowInMode(draw);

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
                if (wasVisible) previous?.ShowInMode(wasDrawing);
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
            if (overlay?.IsVisible != true || PickDisplay(draw: false).Bounds != activeBounds)
                OpenOnCursor(draw: false);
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

        void QueueToggle(bool newFrame) => app.Dispatcher.BeginInvoke(new Action(() =>
        {
            bool drawing = overlay is { IsVisible: true, IsDrawingMode: true };
            OpenOnCursor(draw: newFrame ? drawing || overlay is null : !drawing, reset: newFrame);
        }));

        menu.Items.Add("도구 막대 표시", null, (_, _) => ShowOverlay());
        menu.Items.Add("드로우 모드 전환", null, (_, _) => QueueToggle(false));
        menu.Items.Add("드로우 모드 새로 시작", null, (_, _) => QueueToggle(true));
        var displayMenu = new Forms.ToolStripMenuItem("주석 화면");
        void PinDisplay(string? deviceName)
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(settingsKey);
                if (deviceName is null) key.DeleteValue("Display", throwOnMissingValue: false);
                else key.SetValue("Display", deviceName, RegistryValueKind.String);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                MessageBox.Show(error.Message, "화면 설정을 저장할 수 없습니다");
                return;
            }
            // Move the toolbar to the chosen display right away.
            if (overlay?.IsVisible == true && overlay.IsDrawingMode == false) OpenOnCursor(draw: false);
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
            string? pinned = PinnedDisplayName();
            var follow = new Forms.ToolStripMenuItem("커서가 있는 화면을 따라가기") { Checked = pinned is null };
            follow.Click += (_, _) => PinDisplay(null);
            displayMenu.DropDownItems.Add(follow);
            foreach (var screen in Forms.Screen.AllScreens.OrderBy(ScreenBadge.NumberOf))
            {
                Drawing.Rectangle b = screen.Bounds;
                string name = screen.DeviceName;
                var item = new Forms.ToolStripMenuItem(
                    $"화면 {ScreenBadge.NumberOf(screen)} · {ScreenBadge.PlaceOf(screen)} · {b.Width}×{b.Height}")
                {
                    Checked = string.Equals(pinned, name, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += (_, _) => PinDisplay(name);
                displayMenu.DropDownItems.Add(item);
            }
        };
        displayMenu.DropDownClosed += (_, _) => ScreenBadge.HideAll();
        menu.Closed += (_, _) => ScreenBadge.HideAll();
        menu.Items.Add(displayMenu);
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
        var penWait = ThreadPool.RegisterWaitForSingleObject(penRequest, (_, _) =>
        {
            if (drawingCapture.WaitOne(0) || Interlocked.Exchange(ref pendingPenRequest, 1) != 0) return;
            _ = app.Dispatcher.BeginInvoke(new Action(() =>
            {
                Interlocked.Exchange(ref pendingPenRequest, 0);
                // Only a cursor the pen itself moved says where the pen is; a parked mouse does not.
                if (penMoved.WaitOne(0) && !captureBlocked) RememberPenDisplay(Forms.Screen.FromPoint(Forms.Cursor.Position).DeviceName);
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
            tray.Visible = false;
        }
    }
}
