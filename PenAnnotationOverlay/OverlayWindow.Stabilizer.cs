using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;

namespace PenAnnotationOverlay;

internal sealed partial class OverlayWindow
{
    private StabilizedStroke? activeStabilizedStroke;
    private StrokeSmoothing smoothing;

    internal StrokeSmoothing Smoothing
    {
        get => smoothing;
        set
        {
            FinishStabilizedStroke();
            smoothing = value;
            ApplyInkEditingMode();
        }
    }

    private void ApplyInkEditingMode()
    {
        var mode = erasing || Smoothing != StrokeSmoothing.Off ? InkCanvasEditingMode.None : InkCanvasEditingMode.Ink;
        ink.EditingMode = ink.EditingModeInverted = mode;
    }

    private static bool CapturePointer(InputDevice device, IInputElement? element) => device switch
    {
        StylusDevice stylus => stylus.Capture(element),
        MouseDevice mouse => mouse.Capture(element),
        _ => false
    };

    private void BeginStabilizedStroke(InputDevice device, StylusPoint sample)
    {
        if (!CapturePointer(device, ink)) return;
        var points = new StylusPointCollection { StrokeStabilizer.Normalize(sample) };
        var attributes = ink.DefaultDrawingAttributes.Clone();
        attributes.FitToCurve = false;
        var stroke = new Stroke(points, attributes);
        activeStabilizedStroke = new StabilizedStroke(device, stroke, new StrokeStabilizer(Smoothing, sample));
        drawing = true;
        ink.Strokes.Add(stroke);
    }

    private void AddStabilizedPoints(StylusPointCollection samples)
    {
        if (activeStabilizedStroke is not { } active || samples.Count == 0) return;
        StylusPointCollection? points = null;
        foreach (StylusPoint sample in samples)
        {
            if (active.Filter.Pull(sample) is StylusPoint point)
                (points ??= new StylusPointCollection(samples.Count)).Add(point);
        }
        if (points is not null) active.Stroke.StylusPoints.Add(points);
    }

    private void FinishStabilizedStroke()
    {
        if (activeStabilizedStroke is not { } active) return;
        activeStabilizedStroke = null;
        Track(() => ink.Strokes.Remove(active.Stroke));
        drawing = false;
        if (active.Device is StylusDevice { Captured: var stylusTarget } && stylusTarget == ink ||
            active.Device is MouseDevice { Captured: var mouseTarget } && mouseTarget == ink)
            CapturePointer(active.Device, null);
    }

    private sealed record StabilizedStroke(InputDevice Device, Stroke Stroke, StrokeStabilizer Filter);
}
