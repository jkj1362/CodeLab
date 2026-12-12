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
        var mode = erasing || voiceInkSuspended || noteDrag is not null ? InkCanvasEditingMode.None : InkCanvasEditingMode.Ink;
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
        var inkPoint = new StylusPoint(sample.X, sample.Y, sample.PressureFactor);
        if (hold.Drag is null)
        {
            if ((point - hold.Origin).Length < 8) return;
            hold.Cancellation.Cancel();
            ClearHover();
            hold.Drag = new Stroke(new StylusPointCollection { new StylusPoint(hold.Origin.X, hold.Origin.Y), inkPoint },
                ink.DefaultDrawingAttributes.Clone());
            ink.Strokes.Add(hold.Drag);
        }
        else
        {
            hold.Drag.StylusPoints.Add(inkPoint);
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
            case NoteChoice.Text:
                EditVoiceNote(OpenVoiceNote(hold.Target, anchor));
                break;
            case NoteChoice.Record:
                StartVoiceRecording(hold.Target, anchor, hold.Origin);
                break;
        }
    }

    private enum NoteChoice { None, Text, Record }

    private sealed class VoiceMenu
    {
        private const int Width = 116;
        private const int RowHeight = 36;
        private const int Gap = 4;
        private readonly Border text = MakeRow("직접 쓰기");
        private readonly Border record = MakeRow("녹음");
        private readonly Rect textHit;
        private readonly Rect recordHit;
        private NoteChoice highlighted;

        internal StackPanel Panel { get; } = new() { Width = Width, IsHitTestVisible = false };

        internal VoiceMenu(Point origin, Size available)
        {
            const int pad = 4;
            double preferredX = origin.X + 18 + Width <= available.Width - pad
                ? origin.X + 18 : origin.X - Width - 18;
            double x = Math.Clamp(preferredX, pad, Math.Max(pad, available.Width - Width - pad));
            double y = Math.Clamp(origin.Y - RowHeight, pad, Math.Max(pad, available.Height - 2 * RowHeight - Gap - pad));
            Canvas.SetLeft(Panel, x);
            Canvas.SetTop(Panel, y);
            record.Margin = new Thickness(0, Gap, 0, 0);
            Panel.Children.Add(text);
            Panel.Children.Add(record);
            textHit = new Rect(x, y, Width, RowHeight);
            recordHit = new Rect(x, y + RowHeight + Gap, Width, RowHeight);
        }

        internal NoteChoice Pick(Point point)
        {
            if (textHit.Contains(point)) return NoteChoice.Text;
            return recordHit.Contains(point) ? NoteChoice.Record : NoteChoice.None;
        }

        internal void Highlight(NoteChoice choice)
        {
            if (highlighted == choice) return;
            highlighted = choice;
            SetActive(text, choice == NoteChoice.Text);
            SetActive(record, choice == NoteChoice.Record);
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
    }

}
