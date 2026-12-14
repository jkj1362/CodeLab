using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using Forms = System.Windows.Forms;

namespace PenAnnotationOverlay;

internal static class PenWakeWatcher
{
    internal const string OverlayMutex = @"Local\PenAnnotationOverlay";
    internal const string OverlayPenRequest = @"Local\PenAnnotationOverlay.PenInput";
    internal const string OverlayFollowsPen = @"Local\PenAnnotationOverlay.PenFollow";
    internal const string OverlayPenMoved = @"Local\PenAnnotationOverlay.PenMoved";
    internal const string OverlayDrawingCapture = @"Local\PenAnnotationOverlay.DrawingCapture";
    private const string CaptureChanged = @"Local\PenAnnotationOverlay.PenWatch.CaptureChanged";
    private const string CapturePaused = @"Local\PenAnnotationOverlay.PenWatch.CapturePaused";
    private const string WatcherMutex = @"Local\PenAnnotationOverlay.PenWatch";
    private const string StopEvent = @"Local\PenAnnotationOverlay.PenWatch.Stop";
    private const string DelayEvent = @"Local\PenAnnotationOverlay.PenWatch.Delay";

    internal static void EnsureRunning()
    {
        if (!Exists(WatcherMutex)) Start("--pen-watch");
    }

    internal static void DelayWake() => Signal(DelayEvent);

    internal static void NotifyCaptureChanged(bool waitForPause)
    {
        Signal(CaptureChanged);
        if (!waitForPause || !EventWaitHandle.TryOpenExisting(CapturePaused, out var paused)) return;
        using (paused) paused.WaitOne(150);
    }

    internal static int Stop()
    {
        if (!Mutex.TryOpenExisting(WatcherMutex, out var watcher)) return 0;
        using (watcher)
        {
            using var stop = new EventWaitHandle(false, EventResetMode.AutoReset, StopEvent);
            stop.Set();
            try
            {
                if (!watcher.WaitOne(TimeSpan.FromSeconds(5))) return 1;
            }
            catch (AbandonedMutexException) { }
            watcher.ReleaseMutex();
            return 0;
        }
    }

    internal static void Run()
    {
        using var instance = new Mutex(true, WatcherMutex, out bool firstInstance);
        if (!firstInstance) return;

        try
        {
            using var stop = new EventWaitHandle(false, EventResetMode.AutoReset, StopEvent);
            using var delay = new EventWaitHandle(false, EventResetMode.ManualReset, DelayEvent);
            using var captureChanged = new EventWaitHandle(false, EventResetMode.AutoReset, CaptureChanged);
            using var capturePaused = new EventWaitHandle(false, EventResetMode.ManualReset, CapturePaused);
            using var captureRecovery = new Forms.Timer { Interval = 1000 };
            long readyAt = 0;
            long nextProbe = 0;
            using var watcherProcess = Process.GetCurrentProcess();
            int sessionId = watcherProcess.SessionId;
            var lastCursor = Forms.Cursor.Position;
            using var monitor = new TabletMonitor(
                requireMove => Wake(requireMove),
                () => Wake(false),
                () => Environment.TickCount64 >= nextProbe,
                SyncCapture,
                () => lastCursor = Forms.Cursor.Position);
            void Wake(bool requireMove)
            {
                if (IsDrawingCaptureActive()) return;
                long now = Environment.TickCount64;
                nextProbe = now + 150;
                var cursor = Forms.Cursor.Position;
                bool moved = cursor != lastCursor;
                lastCursor = cursor;
                if (delay.WaitOne(0) || now < Volatile.Read(ref readyAt))
                {
                    // Wait for a break in pen input after closing the overlay with the pen.
                    Volatile.Write(ref readyAt, now + 650);
                    return;
                }

                if (requireMove && !moved) return;
                if (moved) Signal(OverlayPenMoved);

                if (EventWaitHandle.TryOpenExisting(OverlayFollowsPen, out var follow))
                {
                    using (follow)
                    {
                        if (follow.WaitOne(0)) Signal(OverlayPenRequest);
                    }
                    return;
                }
                if (Exists(OverlayMutex)) return;

                // An unhandled exception can release IPC handles before Windows removes
                // the previous overlay window. Wait for the process itself to exit.
                nextProbe = now + 500;
                if (HasOtherOverlayProcess(Environment.ProcessId, sessionId)) return;

                nextProbe = now + 1500;
                Start("");
            }

            void SyncCapture(TabletMonitor monitor)
            {
                if (IsDrawingCaptureActive())
                {
                    if (monitor.SetPenWake(false)) capturePaused.Set();
                    captureRecovery.Start();
                    return;
                }

                if (!monitor.IsListening)
                {
                    lastCursor = Forms.Cursor.Position;
                    monitor.CheckAttached(showOnArrival: false);
                    if (!monitor.SetPenWake(true))
                    {
                        captureRecovery.Start();
                        return;
                    }
                }

                captureRecovery.Stop();
                capturePaused.Reset();
            }

            // Recover if the overlay exits before it can send its resume notification.
            captureRecovery.Tick += (_, _) => SyncCapture(monitor);
            var captureWait = ThreadPool.RegisterWaitForSingleObject(captureChanged, (_, _) =>
                monitor.RequestCaptureSync(), null, Timeout.Infinite, false);
            var delayWait = ThreadPool.RegisterWaitForSingleObject(delay, (_, _) =>
            {
                Volatile.Write(ref readyAt, Environment.TickCount64 + 650);
                delay.Reset();
            }, null, Timeout.Infinite, false);
            var stopWait = ThreadPool.RegisterWaitForSingleObject(stop, (_, _) =>
                monitor.RequestStop(), null, Timeout.Infinite, true);
            try
            {
                SyncCapture(monitor);
                Forms.Application.Run();
            }
            finally
            {
                stopWait.Unregister(null);
                delayWait.Unregister(null);
                captureWait.Unregister(null);
            }
        }
        finally
        {
            instance.ReleaseMutex();
        }
    }

    private static bool IsDrawingCaptureActive()
    {
        if (!EventWaitHandle.TryOpenExisting(OverlayDrawingCapture, out var capture)) return false;
        using (capture) return capture.WaitOne(0);
    }

    private static bool HasOtherOverlayProcess(int watcherId, int sessionId)
    {
        var processes = Process.GetProcessesByName("PenAnnotationOverlay");
        try
        {
            foreach (var process in processes)
            {
                if (process.Id != watcherId && !process.HasExited && process.SessionId == sessionId)
                    return true;
            }
            return false;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    private static bool Exists(string name)
    {
        if (!Mutex.TryOpenExisting(name, out var instance)) return false;
        instance.Dispose();
        return true;
    }

    private static void Signal(string name)
    {
        if (!EventWaitHandle.TryOpenExisting(name, out var signal)) return;
        using (signal) signal.Set();
    }

    private static void Start(string arguments)
    {
        if (Environment.ProcessPath is not string executable) return;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(executable, arguments) { UseShellExecute = false });
        }
        catch (Win32Exception error)
        {
            Trace.TraceWarning("Unable to start pen annotation: {0}", error.Message);
        }
    }
}
