using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace PenAnnotationOverlay;

internal sealed partial class OverlayWindow
{
    private const double ToolbarMargin = 12;
    private readonly TranslateTransform toolbarShift = new();
    // How far the user moved the toolbar from its default place, in DIPs. Cursor mode moves the
    // compact window by this much; drawing mode moves the toolbar inside the full-screen window.
    private Vector toolbarOffset;
    private (Drawing.Point Cursor, Vector Offset)? toolbarDrag;

    // Dragging starts anywhere on the toolbar except its buttons, which handle the press themselves.
    private void WireToolbarDrag()
    {
        toolbarOffset = PenDisplay.LoadToolbarOffset(bounds);
        toolbar.RenderTransform = toolbarShift;
        toolbar.Cursor = Cursors.SizeAll;
        Stylus.SetIsPressAndHoldEnabled(toolbar, false);
        toolbar.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (IsSaving || drawing || EraseInProgress || !toolbar.CaptureMouse()) return;
            toolbarDrag = (Forms.Cursor.Position, ClampToolbarOffset(toolbarOffset));
        };
        toolbar.MouseMove += (_, _) =>
        {
            if (toolbarDrag is not { } drag) return;
            // Screen coordinates, because the compact window itself moves under the pointer.
            Drawing.Point cursor = Forms.Cursor.Position;
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            toolbarOffset = ClampToolbarOffset(drag.Offset + new Vector(
                (cursor.X - drag.Cursor.X) / dpi.DpiScaleX, (cursor.Y - drag.Cursor.Y) / dpi.DpiScaleY));
            ApplyToolbarOffset();
        };
        toolbar.MouseLeftButtonUp += (_, _) => FinishToolbarDrag();
        toolbar.LostMouseCapture += (_, _) => FinishToolbarDrag();
        // The modes have toolbars of different widths, so keep the whole toolbar on screen after each change.
        toolbar.SizeChanged += (_, _) =>
        {
            if (IsDrawingMode) ApplyToolbarOffset();
        };
    }

    private void FinishToolbarDrag()
    {
        if (toolbarDrag is not { } drag) return;
        toolbarDrag = null;
        toolbar.ReleaseMouseCapture();
        if (toolbarOffset != drag.Offset) PenDisplay.SaveToolbarOffset(bounds, toolbarOffset);
    }

    private void ApplyToolbarOffset()
    {
        Vector shift = IsDrawingMode ? ClampToolbarOffset(toolbarOffset) : default;
        toolbarShift.X = shift.X;
        toolbarShift.Y = shift.Y;
        if (!IsDrawingMode && IsVisible) PlaceCompact(toolbar.DesiredSize, VisualTreeHelper.GetDpi(this));
    }

    private Vector ClampToolbarOffset(Vector offset)
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        Thickness margin = toolbar.Margin;
        return ClampToolbarOffset(offset, new Size(
            Math.Max(0, toolbar.DesiredSize.Width - margin.Left - margin.Right),
            Math.Max(0, toolbar.DesiredSize.Height - margin.Top - margin.Bottom)), bounds, WorkArea, dpi);
    }

    // Keeps a toolbar of the given size inside the monitor's work area.
    private static Vector ClampToolbarOffset(Vector offset, Size size, Drawing.Rectangle monitor, Drawing.Rectangle area, DpiScale dpi)
    {
        double left = (area.Left - monitor.Left) / dpi.DpiScaleX, right = (area.Right - monitor.Left) / dpi.DpiScaleX;
        double top = (area.Top - monitor.Top) / dpi.DpiScaleY, bottom = (area.Bottom - monitor.Top) / dpi.DpiScaleY;
        double defaultLeft = (monitor.Width / dpi.DpiScaleX - size.Width) / 2;
        double defaultTop = top + ToolbarMargin + ToolbarTopOffset;
        return new Vector(
            Math.Clamp(defaultLeft + offset.X, left, Math.Max(left, right - size.Width)) - defaultLeft,
            Math.Clamp(defaultTop + offset.Y, top, Math.Max(top, bottom - size.Height)) - defaultTop);
    }
}
