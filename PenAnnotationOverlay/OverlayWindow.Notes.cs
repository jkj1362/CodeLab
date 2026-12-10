using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;

namespace PenAnnotationOverlay;

internal sealed partial class OverlayWindow
{
    private bool HasPendingNotes
    {
        get
        {
            foreach (VoiceNote note in voiceNotes.Values)
            {
                if (note.IsTranscribing || note.IsEditing && note.Editor.Text != note.ConfirmedText) return true;
            }
            return false;
        }
    }

    private VoiceNote OpenVoiceNote(Stroke stroke, Point anchor)
    {
        if (voiceNotes.TryGetValue(stroke, out VoiceNote? existing)) return existing;
        var note = new VoiceNote(anchor);
        note.Edit.Click += (_, _) => EditVoiceNote(note);
        note.Confirm.Click += (_, _) => ConfirmVoiceNote(note);
        note.Delete.Click += (_, _) =>
        {
            SetVoiceNote(stroke, null);
            Track(() => SetVoiceNote(stroke, note));
            ink.Focus();
        };
        note.Card.SizeChanged += (_, _) => PositionVoiceNote(note);
        WireNoteDrag(note);
        SetVoiceNote(stroke, note);
        Track(() => SetVoiceNote(stroke, null));
        return note;
    }

    private void EditVoiceNote(VoiceNote note)
    {
        if (note.IsTranscribing) return;
        if (!note.IsEditing) note.Editor.Text = note.ConfirmedText;
        note.SetEditing(true);
        FocusNote(note);
    }

    private void ConfirmVoiceNote(VoiceNote note)
    {
        if (!note.IsEditing || note.IsTranscribing) return;
        string next = note.Editor.Text.Trim();
        if (next.Length == 0)
        {
            status.Text = "노트 내용을 입력하세요";
            FocusNote(note);
            return;
        }

        string previous = note.ConfirmedText;
        note.SetConfirmedText(next);
        note.SetEditing(false);
        if (previous != next)
        {
            Track(() =>
            {
                note.SetConfirmedText(previous);
                note.Editor.Text = previous;
                note.SetEditing(false);
            });
        }
        ink.Focus();
    }

    private void FocusNote(VoiceNote note)
    {
        if (!IsDrawingMode || !IsActive) return;
        note.Editor.Focus();
        note.Editor.CaretIndex = note.Editor.Text.Length;
    }

    private void SetVoiceNote(Stroke stroke, VoiceNote? note)
    {
        if (voiceNotes.Remove(stroke, out VoiceNote? previous))
        {
            if (noteDrag?.Note == previous) FinishNoteDrag();
            noteLayer.Children.Remove(previous.Card);
        }
        if (note is null) return;
        voiceNotes.Add(stroke, note);
        noteLayer.Children.Add(note.Card);
        PositionVoiceNote(note);
    }

    private void PositionVoiceNote(VoiceNote note)
    {
        double width = note.Card.Width;
        double height = Math.Max(note.Card.MinHeight, note.Card.ActualHeight);
        Point position = note.Placement ?? new Point(note.Anchor.X + 46, note.Anchor.Y + 10);
        Canvas.SetLeft(note.Card, Math.Clamp(position.X, 2, Math.Max(2, noteLayer.ActualWidth - width - 2)));
        Canvas.SetTop(note.Card, Math.Clamp(position.Y, 2, Math.Max(2, noteLayer.ActualHeight - height - 2)));
    }

    private sealed class VoiceNote
    {
        private readonly TextBlock text = new()
        {
            TextWrapping = TextWrapping.Wrap, Foreground = White, Padding = new Thickness(4)
        };
        private readonly ScrollViewer display;
        private readonly StackPanel actions = new()
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right
        };

        internal Point Anchor { get; }
        internal Point? Placement { get; set; }
        internal ScrollViewer DisplaySurface => display;
        internal bool IsEditing { get; private set; }
        internal bool IsTranscribing { get; private set; }
        internal string ConfirmedText { get; private set; } = "";
        internal Border Card { get; }
        internal Button Edit { get; } = MakeAction("편집");
        internal Button Confirm { get; } = MakeAction("확인");
        internal Button Delete { get; } = MakeAction("×");
        internal TextBox Editor { get; } = new()
        {
            MinHeight = 32, MaxHeight = 110, Padding = new Thickness(4),
            BorderThickness = new Thickness(0), Foreground = White, Background = Navy,
            CaretBrush = Aqua, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        internal VoiceNote(Point anchor)
        {
            Anchor = anchor;
            display = new ScrollViewer
            {
                Content = text, Background = Brushes.Transparent, MaxHeight = 112, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            Delete.ToolTip = "노트 삭제";
            System.Windows.Automation.AutomationProperties.SetName(Delete, "노트 삭제");
            actions.Children.Add(Edit);
            actions.Children.Add(Confirm);
            actions.Children.Add(Delete);
            var body = new StackPanel();
            body.Children.Add(display);
            body.Children.Add(Editor);
            body.Children.Add(actions);
            Card = new Border
            {
                Width = 256, MinHeight = 40, Padding = new Thickness(4), Background = Navy,
                BorderBrush = Aqua, BorderThickness = new Thickness(2), Child = body
            };
            UpdatePresentation();
        }

        private static Button MakeAction(string label) => new()
        {
            Content = label, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(2),
            Foreground = White, Background = Paint("#244158"), BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };

        internal void SetEditing(bool editing)
        {
            IsEditing = editing;
            UpdatePresentation();
        }

        internal void SetConfirmedText(string value)
        {
            ConfirmedText = value;
            text.Text = value;
        }

        internal void SetTranscribing(bool transcribing)
        {
            IsTranscribing = transcribing;
            UpdatePresentation();
        }

        internal void UpdatePresentation(bool forExport = false)
        {
            Card.Opacity = forExport && ConfirmedText.Length == 0 ? 0 : 1;
            display.Visibility = forExport || !IsEditing ? Visibility.Visible : Visibility.Collapsed;
            Editor.Visibility = !forExport && IsEditing ? Visibility.Visible : Visibility.Collapsed;
            actions.Visibility = forExport ? Visibility.Collapsed : Visibility.Visible;
            Edit.Visibility = IsEditing ? Visibility.Collapsed : Visibility.Visible;
            Confirm.Visibility = IsEditing ? Visibility.Visible : Visibility.Collapsed;
            Confirm.IsEnabled = !IsTranscribing;
            Editor.IsReadOnly = IsTranscribing;
        }
    }
}
