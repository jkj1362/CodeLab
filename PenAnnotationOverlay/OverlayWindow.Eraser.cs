using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;

namespace PenAnnotationOverlay;

internal sealed partial class OverlayWindow
{
    private const double EraserDiameter = 18;
    private static readonly EllipseStylusShape EraserShape = new(EraserDiameter, EraserDiameter);
    private static readonly Pen EraserPath = new(Brushes.Black, EraserDiameter)
    {
        StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
    };
    private readonly ToggleButton eraserButton = new()
    {
        Background = Paint("#244158"), Foreground = White,
        BorderThickness = new Thickness(0), Margin = new Thickness(2), MinHeight = 34,
        Padding = new Thickness(8, 4, 8, 4), Cursor = Cursors.Hand
    };
    private readonly List<(Stroke Stroke, int Index, NumberTag? Tag)> erased = new();
    private InputDevice? eraseDevice;
    private Point lastErasePoint;
    private bool erasing;

    private bool EraseInProgress => eraseDevice is not null;

    private void SetEraser(bool enabled)
    {
        if (!drawing && !EraseInProgress && voiceHold is null && !IsSaving)
        {
            erasing = enabled;
            ApplyInkEditingMode();
            ink.UseCustomCursor = true;
            ink.Cursor = erasing ? EraserCursor : DrawCursor;
            eraserButton.Background = erasing ? Aqua : Paint("#244158");
            eraserButton.Foreground = erasing ? Navy : White;
            ink.Focus();
        }
        eraserButton.IsChecked = erasing;
    }

    // Back to the pen. Unlike SetEraser this does not wait for input to settle: it runs on every
    // mode switch, so drawing mode always opens (and closes) with the pen selected.
    private void ResetEraser()
    {
        erasing = false;
        ApplyInkEditingMode();
        ink.UseCustomCursor = true;
        ink.Cursor = DrawCursor;
        eraserButton.Background = Paint("#244158");
        eraserButton.Foreground = White;
        eraserButton.IsChecked = false;
    }

    private void WirePointerInput()
    {
        PreviewStylusDown += (_, e) =>
        {
            if (IsInkTarget(e.OriginalSource) && TryBeginVoiceHold(e.StylusDevice, e.GetPosition(ink))) e.Handled = true;
        };
        PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.StylusDevice is null && IsInkTarget(e.OriginalSource) &&
                TryBeginVoiceHold(e.MouseDevice, e.GetPosition(ink))) e.Handled = true;
        };
        ink.PreviewStylusDown += (_, e) =>
        {
            var position = e.GetPosition(ink);
            var samples = Smoothing == StrokeSmoothing.Off ? null : e.GetStylusPoints(ink);
            StylusPoint? sample = samples is { Count: > 0 } ? samples[0] : null;
            e.Handled = BeginPointer(e.StylusDevice, position, sample);
        };
        ink.PreviewMouseLeftButtonDown += (_, e) =>
        {
            // The stylus handler already processed the corresponding pen contact.
            e.Handled = e.StylusDevice is not null && (erasing || Smoothing != StrokeSmoothing.Off) ||
                BeginPointer(e.MouseDevice, e.GetPosition(ink));
        };
        ink.PreviewStylusMove += (_, e) =>
        {
            if (voiceHold is { } hold && hold.Device == e.StylusDevice)
            {
                foreach (StylusPoint point in e.GetStylusPoints(ink)) MoveVoiceHold(hold, point);
                e.Handled = true;
                return;
            }
            if (activeStabilizedStroke?.Device == e.StylusDevice)
            {
                AddStabilizedPoints(e.GetStylusPoints(ink));
                e.Handled = true;
                return;
            }
            if (eraseDevice != e.StylusDevice) return;
            foreach (StylusPoint point in e.GetStylusPoints(ink)) SweepTo(new Point(point.X, point.Y));
            e.Handled = true;
        };
        ink.PreviewMouseMove += (_, e) =>
        {
            if (e.StylusDevice is not null) return;
            if (voiceHold is { } hold && hold.Device == e.MouseDevice)
            {
                if (e.LeftButton == MouseButtonState.Pressed)
                {
                    Point point = e.GetPosition(ink);
                    MoveVoiceHold(hold, new StylusPoint(point.X, point.Y));
                }
                else FinishVoiceHold(e.GetPosition(ink));
                e.Handled = true;
                return;
            }
            if (activeStabilizedStroke?.Device == e.MouseDevice)
            {
                if (e.LeftButton == MouseButtonState.Pressed)
                {
                    Point point = e.GetPosition(ink);
                    AddStabilizedPoints(new StylusPointCollection { new StylusPoint(point.X, point.Y) });
                }
                else FinishStabilizedStroke();
                e.Handled = true;
                return;
            }
            if (eraseDevice == e.MouseDevice)
            {
                if (e.LeftButton == MouseButtonState.Pressed) SweepTo(e.GetPosition(ink));
                else FinishErase();
                e.Handled = true;
            }
            else if (e.LeftButton == MouseButtonState.Released) QueueHover(e.GetPosition(ink));
        };
        ink.PreviewStylusUp += (_, e) =>
        {
            if (activeStabilizedStroke?.Device == e.StylusDevice)
            {
                FinishStabilizedStroke();
                e.Handled = true;
                return;
            }
            if (voiceHold?.Device == e.StylusDevice)
            {
                FinishVoiceHold(e.GetPosition(ink));
                e.Handled = true;
                return;
            }
            if (eraseDevice == e.StylusDevice)
            {
                SweepTo(e.GetPosition(ink));
                FinishErase();
                e.Handled = true;
            }
            drawing = false;
        };
        ink.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (activeStabilizedStroke?.Device == e.MouseDevice)
            {
                FinishStabilizedStroke();
                e.Handled = true;
                return;
            }
            if (voiceHold?.Device == e.MouseDevice)
            {
                FinishVoiceHold(e.GetPosition(ink));
                e.Handled = true;
                return;
            }
            if (eraseDevice == e.MouseDevice)
            {
                SweepTo(e.GetPosition(ink));
                FinishErase();
                e.Handled = true;
            }
            drawing = false;
        };
        ink.LostStylusCapture += (_, e) =>
        {
            if (activeStabilizedStroke?.Device == e.StylusDevice) FinishStabilizedStroke();
            if (voiceHold?.Device == e.StylusDevice) FinishVoiceHold();
            if (eraseDevice == e.StylusDevice) FinishErase();
        };
        ink.LostMouseCapture += (_, e) =>
        {
            if (activeStabilizedStroke?.Device == e.MouseDevice) FinishStabilizedStroke();
            if (voiceHold?.Device == e.MouseDevice) FinishVoiceHold();
            if (eraseDevice == e.MouseDevice) FinishErase();
        };
        ink.MouseLeave += (_, _) =>
        {
            if (activeStabilizedStroke is null) drawing = false;
            ClearHover();
        };
        ink.StylusOutOfRange += (_, e) =>
        {
            if (activeStabilizedStroke?.Device == e.StylusDevice) FinishStabilizedStroke();
            if (voiceHold?.Device == e.StylusDevice) FinishVoiceHold();
            if (eraseDevice == e.StylusDevice) FinishErase();
            ClearHover();
        };
        ink.PreviewStylusInAirMove += (_, e) => QueueHover(e.GetPosition(ink));
    }

    private bool BeginPointer(InputDevice device, Point point, StylusPoint? sample = null)
    {
        if (IsSaving || EraseInProgress || activeStabilizedStroke is not null || voiceHold is not null || noteDrag is not null) return true;
        if (!erasing && TryBeginVoiceHold(device, point)) return true;
        ClearHover();
        if (!erasing)
        {
            if (Smoothing != StrokeSmoothing.Off)
            {
                BeginStabilizedStroke(device, sample ?? new StylusPoint(point.X, point.Y));
                return true;
            }
            drawing = true;
            return false;
        }

        eraseDevice = device;
        lastErasePoint = point;
        SweepTo(point);
        bool captured = device switch
        {
            StylusDevice stylus => stylus.Capture(ink),
            MouseDevice mouse => mouse.Capture(ink),
            _ => false
        };
        if (!captured) FinishErase();
        return true;
    }

    private static Rect BadgeBounds(Border badge) =>
        new(Canvas.GetLeft(badge), Canvas.GetTop(badge), badge.Width, badge.Height);

    private void SweepTo(Point point)
    {
        Point start = lastErasePoint;
        lastErasePoint = point;
        Point[] path = start == point ? [point] : [start, point];
        Rect pathBounds = new(start, point);
        pathBounds.Inflate(EraserDiameter / 2, EraserDiameter / 2);
        Geometry? sweep = null;

        for (int index = ink.Strokes.Count - 1; index >= 0; index--)
        {
            Stroke stroke = ink.Strokes[index];
            tags.TryGetValue(stroke, out NumberTag? tag);
            bool touchesBadge = false;
            if (tag is not null)
            {
                Rect badge = BadgeBounds(tag.Badge);
                if (pathBounds.IntersectsWith(badge))
                {
                    sweep ??= start == point
                        ? new EllipseGeometry(point, EraserDiameter / 2, EraserDiameter / 2)
                        : new LineGeometry(start, point).GetWidenedPathGeometry(EraserPath);
                    touchesBadge = sweep.FillContainsWithDetail(new RectangleGeometry(badge)) != IntersectionDetail.Empty;
                }
            }
            if (!touchesBadge && (!pathBounds.IntersectsWith(stroke.GetBounds()) || !stroke.HitTest(path, EraserShape)))
                continue;

            erased.Add((stroke, index, tag));
            ink.Strokes.RemoveAt(index);
            SetTag(stroke, null);
        }
    }

    private void FinishErase()
    {
        InputDevice? device = eraseDevice;
        eraseDevice = null;
        if (device is StylusDevice stylus && stylus.Captured == ink) stylus.Capture(null);
        if (device is MouseDevice mouse && mouse.Captured == ink) mouse.Capture(null);
        if (erased.Count == 0) return;

        var removed = erased.ToArray();
        erased.Clear();
        Track(() =>
        {
            for (int index = removed.Length - 1; index >= 0; index--)
            {
                var annotation = removed[index];
                ink.Strokes.Insert(annotation.Index, annotation.Stroke);
                SetTag(annotation.Stroke, annotation.Tag);
            }
        });
    }
}
