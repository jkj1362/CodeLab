using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;

namespace PenAnnotationOverlay;

internal sealed partial class OverlayWindow
{
    private const int EraserHoldMilliseconds = 700;
    private static readonly Cursor DrawCursor = CreateDrawCursor();
    private readonly DispatcherTimer eraserKeyTimer = new(DispatcherPriority.Input)
    {
        Interval = TimeSpan.FromMilliseconds(EraserHoldMilliseconds)
    };
    private bool eraserKeyDown, eraserKeyCleared;

    // Alt+D: tap toggles the eraser (applied on release), hold clears every stroke.
    private void BeginEraserKey()
    {
        if (eraserKeyDown) return;
        eraserKeyDown = true;
        eraserKeyCleared = false;
        eraserKeyTimer.Tick -= OnEraserKeyHeld;
        eraserKeyTimer.Tick += OnEraserKeyHeld;
        eraserKeyTimer.Start();
    }

    private void OnEraserKeyHeld(object? sender, EventArgs e)
    {
        eraserKeyTimer.Stop();
        if (!eraserKeyDown) return;
        eraserKeyCleared = true;
        ClearAllAnnotations();
    }

    private void ProcessKeyUp(object sender, KeyEventArgs e)
    {
        // Alt may be released before D, which turns the key-up into a plain D.
        if ((e.Key != Key.D && !(e.Key == Key.System && e.SystemKey == Key.D)) || !eraserKeyDown) return;
        e.Handled = true;
        eraserKeyTimer.Stop();
        bool cleared = eraserKeyCleared;
        eraserKeyDown = eraserKeyCleared = false;
        if (!cleared && IsDrawingMode && !IsSaving) SetEraser(!erasing);
    }

    private void CancelEraserKey()
    {
        eraserKeyTimer.Stop();
        eraserKeyDown = eraserKeyCleared = false;
    }

    private void ClearAllAnnotations()
    {
        if (drawing || EraseInProgress || voiceHold is not null || IsSaving || noteDrag is not null) return;
        if (ink.Strokes.Count == 0) return;

        Stroke[] strokes = ink.Strokes.ToArray();
        KeyValuePair<Stroke, NumberTag>[] tagSnapshot = tags.ToArray();
        KeyValuePair<Stroke, VoiceNote>[] noteSnapshot = voiceNotes.ToArray();
        ClearHover();
        ink.Strokes.Clear();
        foreach (var pair in tagSnapshot) SetTag(pair.Key, null);
        foreach (var pair in noteSnapshot) SetVoiceNote(pair.Key, null);
        Track(() =>
        {
            ink.Strokes.Add(new StrokeCollection(strokes));
            foreach (var pair in tagSnapshot) SetTag(pair.Key, pair.Value);
            foreach (var pair in noteSnapshot) SetVoiceNote(pair.Key, pair.Value);
        });
        status.Text = "모든 선을 지웠습니다 · Ctrl+Z로 되돌리기";
    }

    // High-contrast ring + crosshair so the pen position stays visible on any background.
    private static Cursor CreateDrawCursor()
    {
        const int size = 48;
        const float center = size / 2f;
        using var bitmap = new Drawing.Bitmap(size, size, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Drawing.Graphics g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            DrawMark(g, Drawing.Color.Black, 6f, center);
            DrawMark(g, Drawing.Color.FromArgb(255, 204, 73), 3f, center);
        }

        IntPtr bitmapHandle = bitmap.GetHbitmap(Drawing.Color.FromArgb(0));
        IntPtr maskHandle = CreateBitmap(size, size, 1, 1, IntPtr.Zero);
        try
        {
            var info = new IconInfo { IsIcon = false, HotspotX = size / 2, HotspotY = size / 2, Mask = maskHandle, Color = bitmapHandle };
            IntPtr cursor = CreateIconIndirect(ref info);
            if (cursor == IntPtr.Zero) return Cursors.Cross;
            return CursorInteropHelper.Create(new SafeFileHandle(cursor, ownsHandle: false));
        }
        finally
        {
            DeleteObject(bitmapHandle);
            DeleteObject(maskHandle);
        }
    }

    private static void DrawMark(Drawing.Graphics g, Drawing.Color color, float width, float c)
    {
        using var pen = new Drawing.Pen(color, width) { StartCap = Drawing2D.LineCap.Round, EndCap = Drawing2D.LineCap.Round };
        g.DrawEllipse(pen, c - 9, c - 9, 18, 18);
        g.DrawLine(pen, c - 20, c, c - 13, c);
        g.DrawLine(pen, c + 13, c, c + 20, c);
        g.DrawLine(pen, c, c - 20, c, c - 13);
        g.DrawLine(pen, c, c + 13, c, c + 20);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)] public bool IsIcon;
        public int HotspotX, HotspotY;
        public IntPtr Mask, Color;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref IconInfo info);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int width, int height, uint planes, uint bitsPerPixel, IntPtr bits);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);
}
