using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PenAnnotationOverlay;

internal sealed partial class OverlayWindow
{
    private readonly Canvas noteLayer = new();
    private readonly Canvas voiceUi = new();
    private readonly Dictionary<Stroke, VoiceNote> voiceNotes = new();
    private VoiceHold? voiceHold;
    private bool voiceInkSuspended;

    private bool IsInkTarget(object source)
    {
        for (Visual? node = source as Visual; node is not null; node = VisualTreeHelper.GetParent(node) as Visual)
        {
            if (ReferenceEquals(node, ink)) return true;
        }
        return false;
    }

    private void ApplyInkEditingMode()
    {
        var mode = erasing || voiceInkSuspended || noteDrag is not null || Smoothing != StrokeSmoothing.Off
            ? InkCanvasEditingMode.None : InkCanvasEditingMode.Ink;
        ink.EditingMode = ink.EditingModeInverted = mode;
    }

    private bool TryBeginVoiceHold(InputDevice device, Point point)
    {
        if (!IsDrawingMode || IsSaving || erasing || drawing || voiceHold is not null || voiceInkSuspended || noteDrag is not null)
            return false;
        if (hovered is not Stroke target || FindAnnotation(point) != target) return false;

        var hold = new VoiceHold(device, target, point);
        voiceHold = hold;
        voiceInkSuspended = true;
        ApplyInkEditingMode();
        if (!CapturePointer(device, ink))
        {
            voiceHold = null;
            hold.Cancellation.Dispose();
            voiceInkSuspended = false;
            ApplyInkEditingMode();
            return false;
        }
        _ = ShowVoiceMenuIfHeldAsync(hold);
        return true;
    }

    private async Task ShowVoiceMenuIfHeldAsync(VoiceHold hold)
    {
        try
        {
            await Task.Delay(400, hold.Cancellation.Token);
            if (voiceHold != hold || hold.Drag is not null) return;
            var menu = new VoiceMenu(hold.Origin, voiceUi.RenderSize);
            hold.Menu = menu;
            voiceUi.Children.Add(menu.Panel);
        }
        catch (OperationCanceledException) { }
    }

    private static bool CapturePointer(InputDevice device, IInputElement? element) => device switch
    {
        StylusDevice stylus => stylus.Capture(element),
        MouseDevice mouse => mouse.Capture(element),
        _ => false
    };

    private void MoveVoiceHold(VoiceHold hold, StylusPoint sample)
    {
        var point = new Point(sample.X, sample.Y);
        if (hold.Menu is VoiceMenu menu)
        {
            menu.Highlight(menu.Pick(point));
            return;
        }
        // This stroke begins with a standard point. Keep device-specific properties
        // such as tilt out of the collection while preserving position and pressure.
        var inkPoint = StrokeStabilizer.Normalize(sample);
        if (hold.Drag is null)
        {
            if ((point - hold.Origin).Length < 8) return;
            hold.Cancellation.Cancel();
            ClearHover();
            var origin = new StylusPoint(hold.Origin.X, hold.Origin.Y, Smoothing == StrokeSmoothing.Off ? 0.5f : sample.PressureFactor);
            var attributes = ink.DefaultDrawingAttributes.Clone();
            var points = new StylusPointCollection { origin };
            if (Smoothing == StrokeSmoothing.Off) points.Add(inkPoint);
            else
            {
                attributes.FitToCurve = false;
                hold.Filter = new StrokeStabilizer(Smoothing, origin);
                if (hold.Filter.Pull(sample) is StylusPoint first) points.Add(first);
            }
            hold.Drag = new Stroke(points, attributes);
            ink.Strokes.Add(hold.Drag);
        }
        else if (hold.Filter is null)
        {
            hold.Drag.StylusPoints.Add(inkPoint);
        }
        else if (hold.Filter.Pull(sample) is StylusPoint stabilized)
        {
            hold.Drag.StylusPoints.Add(stabilized);
        }
    }

    private void FinishVoiceHold(Point? release = null)
    {
        if (voiceHold is not VoiceHold hold) return;
        voiceHold = null;
        hold.Cancellation.Cancel();
        hold.Cancellation.Dispose();
        if (hold.Device is StylusDevice { Captured: var stylusTarget } && stylusTarget == ink ||
            hold.Device is MouseDevice { Captured: var mouseTarget } && mouseTarget == ink)
            CapturePointer(hold.Device, null);

        // Resume after WPF has finished processing and promoting this release.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (voiceHold is not null) return;
            voiceInkSuspended = false;
            ApplyInkEditingMode();
        }));

        if (hold.Drag is Stroke drag)
        {
            Track(() => ink.Strokes.Remove(drag));
            return;
        }
        if (hold.Menu is not VoiceMenu menu) return;

        voiceUi.Children.Remove(menu.Panel);
        if (release is not Point point) return;
        Point anchor = tags.TryGetValue(hold.Target, out NumberTag? tag) ? tag.Anchor : hold.Origin;
        switch (menu.Pick(point))
        {
            case NoteChoice.Comment:
                EditVoiceNote(OpenVoiceNote(hold.Target, anchor));
                break;
        }
    }

    private enum NoteChoice { None, Comment }

    private sealed class VoiceMenu
    {
        private const int Width = 116;
        private const int RowHeight = 36;
        private readonly Border comment = MakeRow("코멘트");
        private readonly Rect commentHit;
        private NoteChoice highlighted;

        internal StackPanel Panel { get; } = new() { Width = Width, IsHitTestVisible = false };

        internal VoiceMenu(Point origin, Size available)
        {
            const int pad = 4;
            double preferredX = origin.X + 18 + Width <= available.Width - pad
                ? origin.X + 18 : origin.X - Width - 18;
            double x = Math.Clamp(preferredX, pad, Math.Max(pad, available.Width - Width - pad));
            double y = Math.Clamp(origin.Y - RowHeight, pad, Math.Max(pad, available.Height - RowHeight - pad));
            Canvas.SetLeft(Panel, x);
            Canvas.SetTop(Panel, y);
            Panel.Children.Add(comment);
            commentHit = new Rect(x, y, Width, RowHeight);
        }

        internal NoteChoice Pick(Point point) =>
            commentHit.Contains(point) ? NoteChoice.Comment : NoteChoice.None;

        internal void Highlight(NoteChoice choice)
        {
            if (highlighted == choice) return;
            highlighted = choice;
            SetActive(comment, choice == NoteChoice.Comment);
        }

        private static Border MakeRow(string label) => new()
        {
            Height = RowHeight, Background = Navy, BorderBrush = Aqua, BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(6), Child = new TextBlock
            {
                Text = label, Foreground = White, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
            }
        };

        private static void SetActive(Border button, bool active)
        {
            button.Background = active ? Aqua : Navy;
            ((TextBlock)button.Child).Foreground = active ? Navy : White;
        }
    }

    private sealed class VoiceHold(InputDevice device, Stroke target, Point origin)
    {
        internal InputDevice Device { get; } = device;
        internal Stroke Target { get; } = target;
        internal Point Origin { get; } = origin;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal VoiceMenu? Menu { get; set; }
        internal Stroke? Drag { get; set; }
        internal StrokeStabilizer? Filter { get; set; }
    }

}
