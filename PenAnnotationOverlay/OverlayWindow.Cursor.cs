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
    // One cursor per pen colour, so the cursor shows the colour that will be drawn.
    private static Cursor[]? drawCursors;
    private static Cursor[] DrawCursors => drawCursors ??= PenColors
        .Select(c => CreateDrawCursor(Drawing.Color.FromArgb(c.Color.R, c.Color.G, c.Color.B))).ToArray();
    private static readonly Cursor EraserCursor = CreateEraserCursor();
    private int penIndex;
    private Cursor DrawCursor => DrawCursors[penIndex];
    private readonly DispatcherTimer eraserKeyTimer = new(DispatcherPriority.Input)
    {
        Interval = TimeSpan.FromMilliseconds(EraserHoldMilliseconds)
    };
    private bool eraserKeyDown, eraserKeyCleared;

    // Alt+Z: tap toggles the eraser (applied on release), hold clears every stroke.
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
        if ((e.Key != Key.Z && !(e.Key == Key.System && e.SystemKey == Key.Z)) || !eraserKeyDown) return;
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
        if (drawing || EraseInProgress || IsSaving) return;
        if (ink.Strokes.Count == 0) return;

        Stroke[] strokes = ink.Strokes.ToArray();
        KeyValuePair<Stroke, NumberTag>[] tagSnapshot = tags.ToArray();
        ClearHover();
        ink.Strokes.Clear();
        foreach (var pair in tagSnapshot) SetTag(pair.Key, null);
        Track(() =>
        {
            ink.Strokes.Add(new StrokeCollection(strokes));
            foreach (var pair in tagSnapshot) SetTag(pair.Key, pair.Value);
        });
        status.Text = "모든 선을 지웠습니다 · Ctrl+Z로 되돌리기";
    }

    // A pencil in the pen colour. Its tip is the exact point that draws.
    private static Cursor CreateDrawCursor(Drawing.Color color) => CreateCursor(48, new Drawing.Point(5, 42), g =>
    {
        const float half = 5.5f, wood = 14f, end = 48f;
        using var outline = new Drawing.Pen(Drawing.Color.Black, 2.5f) { LineJoin = Drawing2D.LineJoin.Round };
        using var body = new Drawing.SolidBrush(color);
        using var shade = new Drawing.SolidBrush(Drawing.Color.FromArgb(70, Drawing.Color.Black));
        using var woodBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(240, 205, 160));
        using var metal = new Drawing.SolidBrush(Drawing.Color.FromArgb(190, 198, 206));
        using var rubber = new Drawing.SolidBrush(Drawing.Color.FromArgb(244, 132, 150));
        Drawing.PointF[] shape = [new(0, 0), new(wood, -half), new(end, -half), new(end, half), new(wood, half)];

        g.DrawPolygon(outline, shape);
        g.FillPolygon(woodBrush, shape);
        g.FillPolygon(body, new Drawing.PointF[] { new(0, 0), new(6, -half * 6 / wood), new(6, half * 6 / wood) });
        g.FillRectangle(body, wood, -half, 25, half * 2);
        g.FillRectangle(shade, wood, half - 3.5f, 25, 3.5f);
        g.FillRectangle(metal, 39, -half, 3.5f, half * 2);
        g.FillRectangle(rubber, 42.5f, -half, end - 42.5f, half * 2);
    });

    // A block eraser in a sleeve. The round rubber end is centred on the pointer and as wide as the
    // eraser, so it covers what will be wiped.
    private static Cursor CreateEraserCursor() => CreateCursor(48, new Drawing.Point(13, 34), g =>
    {
        const float r = (float)EraserDiameter / 2f, sleeve = 10f, end = 31f;
        using var shape = new Drawing2D.GraphicsPath();
        shape.AddArc(-r, -r, r * 2, r * 2, 90, 180);
        shape.AddLine(0, -r, end, -r);
        shape.AddLine(end, -r, end, r);
        shape.CloseFigure();
        using var halo = new Drawing.Pen(Drawing.Color.White, 5f) { LineJoin = Drawing2D.LineJoin.Round };
        using var outline = new Drawing.Pen(Drawing.Color.Black, 2.5f) { LineJoin = Drawing2D.LineJoin.Round };
        using var rubber = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 150, 168));
        using var cover = new Drawing.SolidBrush(Drawing.Color.FromArgb(52, 120, 220));
        using var shade = new Drawing.SolidBrush(Drawing.Color.FromArgb(60, Drawing.Color.Black));

        g.DrawPath(halo, shape);
        g.DrawPath(outline, shape);
        g.FillPath(rubber, shape);
        g.FillRectangle(cover, sleeve, -r, end - sleeve, r * 2);
        g.FillRectangle(Drawing.Brushes.White, sleeve + 7, -r, 6, r * 2);
        g.FillRectangle(shade, sleeve, r - 5, end - sleeve, 5);
    });

    // Paints with the origin on the hotspot and the x axis pointing up and to the right, along the tool.
    private static Cursor CreateCursor(int size, Drawing.Point hotspot, Action<Drawing.Graphics> paint)
    {
        using var bitmap = new Drawing.Bitmap(size, size, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Drawing.Graphics g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            g.TranslateTransform(hotspot.X, hotspot.Y);
            g.RotateTransform(-45);
            paint(g);
        }

        IntPtr bitmapHandle = bitmap.GetHbitmap(Drawing.Color.FromArgb(0));
        IntPtr maskHandle = CreateBitmap(size, size, 1, 1, IntPtr.Zero);
        try
        {
            var info = new IconInfo { IsIcon = false, HotspotX = hotspot.X, HotspotY = hotspot.Y, Mask = maskHandle, Color = bitmapHandle };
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
