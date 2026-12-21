using System;
using System.Windows;
using System.Windows.Input;

namespace PenAnnotationOverlay;

internal enum StrokeSmoothing { Off, Light, Strong }

internal sealed class StrokeStabilizer(StrokeSmoothing strength, StylusPoint first)
{
    private const double InitialRadius = 1;
    private const double MinimumStep = 0.1;
    private readonly double radius = strength == StrokeSmoothing.Strong ? 14 : 6;
    private readonly Point origin = new(first.X, first.Y);
    private Point brush = new(first.X, first.Y);
    private double furthestFromOrigin;

    internal static StylusPoint Normalize(StylusPoint point) => new(point.X, point.Y, point.PressureFactor);

    internal StylusPoint? Pull(StylusPoint sample)
    {
        var pen = new Point(sample.X, sample.Y);
        furthestFromOrigin = Math.Max(furthestFromOrigin, (pen - origin).Length);

        // Ease in the distance so short marks still work, then keep a fixed leash.
        double progress = Math.Min(1, furthestFromOrigin / (3 * radius));
        double distanceToKeep = InitialRadius + (radius - InitialRadius) * progress * (2 - progress);
        Vector pull = pen - brush;
        double length = pull.Length;
        double advance = length - distanceToKeep;
        if (advance < MinimumStep) return null;

        brush += pull * (advance / length);
        return new StylusPoint(brush.X, brush.Y, sample.PressureFactor);
    }
}
