using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace PenAnnotationOverlay;

internal sealed partial class OverlayWindow
{
    private NoteDrag? noteDrag;

    private void WireNoteDrag(VoiceNote note)
    {
        ScrollViewer surface = note.DisplaySurface;
        surface.ToolTip = "길게 눌러 노트 이동";
        Stylus.SetIsPressAndHoldEnabled(surface, false);
        surface.PreviewStylusDown += (_, e) => e.Handled = BeginNoteDrag(note, e.StylusDevice, e.GetPosition(noteLayer));
        surface.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = e.StylusDevice is not null || BeginNoteDrag(note, e.MouseDevice, e.GetPosition(noteLayer));
        };
        surface.PreviewStylusMove += (_, e) =>
        {
            if (noteDrag?.Device != e.StylusDevice) return;
            MoveNoteDrag(e.GetPosition(noteLayer));
            e.Handled = true;
        };
        surface.PreviewMouseMove += (_, e) =>
        {
            if (e.StylusDevice is not null || noteDrag?.Device != e.MouseDevice) return;
            if (e.LeftButton == MouseButtonState.Pressed) MoveNoteDrag(e.GetPosition(noteLayer));
            else FinishNoteDrag();
            e.Handled = true;
        };
        surface.PreviewStylusUp += (_, e) =>
        {
            if (noteDrag?.Device != e.StylusDevice) return;
            MoveNoteDrag(e.GetPosition(noteLayer));
            FinishNoteDrag();
            e.Handled = true;
        };
        surface.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (noteDrag?.Device != e.MouseDevice) return;
            MoveNoteDrag(e.GetPosition(noteLayer));
            FinishNoteDrag();
            e.Handled = true;
        };
        surface.LostStylusCapture += (_, e) => { if (noteDrag?.Device == e.StylusDevice) FinishNoteDrag(); };
        surface.LostMouseCapture += (_, e) => { if (noteDrag?.Device == e.MouseDevice) FinishNoteDrag(); };
    }

    private bool BeginNoteDrag(VoiceNote note, InputDevice device, Point origin)
    {
        if (!IsDrawingMode || IsSaving || note.IsEditing || voiceHold is not null || EraseInProgress) return true;
        if (noteDrag is not null) return true;
        var drag = new NoteDrag(note, device, origin, new Point(Canvas.GetLeft(note.Card), Canvas.GetTop(note.Card)));
        noteDrag = drag;
        ApplyInkEditingMode();
        if (!CapturePointer(device, note.DisplaySurface))
        {
            FinishNoteDrag();
            return true;
        }
        _ = ArmNoteDragAsync(drag);
        return true;
    }

    private async Task ArmNoteDragAsync(NoteDrag drag)
    {
        try
        {
            await Task.Delay(400, drag.Cancellation.Token);
            if (noteDrag != drag) return;
            drag.Armed = true;
            drag.Note.DisplaySurface.Cursor = Cursors.SizeAll;
        }
        catch (OperationCanceledException) { }
    }

    private void MoveNoteDrag(Point point)
    {
        if (noteDrag is not NoteDrag drag) return;
        Vector offset = point - drag.Origin;
        if (!drag.Armed)
        {
            if (offset.Length >= 8 && !drag.Cancellation.IsCancellationRequested) drag.Cancellation.Cancel();
            return;
        }
        if (!drag.Moved && offset.Length < 2) return;

        drag.Moved = true;
        drag.Note.Placement = drag.StartPosition + offset;
        PositionVoiceNote(drag.Note);
    }

    private void FinishNoteDrag()
    {
        if (noteDrag is not NoteDrag drag) return;
        noteDrag = null;
        drag.Cancellation.Cancel();
        drag.Cancellation.Dispose();

        var surface = drag.Note.DisplaySurface;
        surface.Cursor = null;
        if (drag.Device is StylusDevice { Captured: var stylusTarget } && stylusTarget == surface ||
            drag.Device is MouseDevice { Captured: var mouseTarget } && mouseTarget == surface)
            CapturePointer(drag.Device, null);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ApplyInkEditingMode));

        if (!drag.Moved) return;
        drag.Note.Placement = new Point(Canvas.GetLeft(drag.Note.Card), Canvas.GetTop(drag.Note.Card));
        if (drag.Note.Placement == drag.StartPosition)
        {
            drag.Note.Placement = drag.PreviousPlacement;
            return;
        }
        Track(() =>
        {
            drag.Note.Placement = drag.PreviousPlacement;
            PositionVoiceNote(drag.Note);
        });
    }

    private sealed class NoteDrag(VoiceNote note, InputDevice device, Point origin, Point startPosition)
    {
        internal VoiceNote Note { get; } = note;
        internal InputDevice Device { get; } = device;
        internal Point Origin { get; } = origin;
        internal Point StartPosition { get; } = startPosition;
        internal Point? PreviousPlacement { get; } = note.Placement;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal bool Armed { get; set; }
        internal bool Moved { get; set; }
    }
}
