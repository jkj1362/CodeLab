using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace PenAnnotationOverlay;

internal sealed partial class OverlayWindow
{
    private VoiceRecording? voiceRecording;

    private void StartVoiceRecording(Stroke target, Point anchor, Point origin)
    {
        if (voiceRecording is not null) return;
        if (voiceNotes.TryGetValue(target, out VoiceNote? existing) && existing.IsTranscribing)
        {
            status.Text = "이 획의 받아쓰기가 끝나면 다시 녹음할 수 있습니다";
            return;
        }

        try
        {
            var panel = new VoiceRecording(target, anchor);
            panel.Stop.Click += (_, _) => StopVoiceRecording();
            panel.Audio = new MicRecording();
            voiceRecording = panel;
            voiceUi.Children.Add(panel.Card);
            double right = origin.X + 18;
            double x = right + panel.Card.Width <= voiceUi.ActualWidth ? right : origin.X - panel.Card.Width - 18;
            Canvas.SetLeft(panel.Card, Math.Clamp(x, 4, Math.Max(4, voiceUi.ActualWidth - panel.Card.Width - 4)));
            Canvas.SetTop(panel.Card, Math.Clamp(origin.Y - 24, 4, Math.Max(4, voiceUi.ActualHeight - panel.Card.Height - 4)));
            panel.Timer.Tick += (_, _) =>
            {
                if (panel.Audio!.IsComplete)
                {
                    StopVoiceRecording();
                    return;
                }
                panel.Update();
            };
            panel.Timer.Start();
            status.Text = IdleHint;
        }
        catch (Exception e)
        {
            DiscardVoiceRecording();
            status.Text = "마이크를 열 수 없습니다";
            status.ToolTip = e.Message;
        }
    }

    private VoiceRecording? DetachVoiceRecording()
    {
        if (voiceRecording is not VoiceRecording active) return null;
        voiceRecording = null;
        active.Timer.Stop();
        voiceUi.Children.Remove(active.Card);
        return active;
    }

    private void StopVoiceRecording(bool focusNote = true)
    {
        if (DetachVoiceRecording() is not VoiceRecording active || active.Audio is null) return;
        Task<byte[]> stopped = active.Audio.StopAsync();
        VoiceNote note = OpenVoiceNote(active.Target, active.Anchor);
        if (!note.IsEditing) note.Editor.Text = note.ConfirmedText;
        note.SetEditing(true);
        _ = FinishDictationAsync(stopped, note);
        if (focusNote) FocusNote(note);
    }

    private void DiscardVoiceRecording()
    {
        if (DetachVoiceRecording()?.Audio is MicRecording active) _ = DiscardAudioAsync(active.StopAsync());
    }

    private static async Task DiscardAudioAsync(Task<byte[]> stopped)
    {
        try { await stopped; }
        catch { /* The recording was discarded. */ }
    }

    private async Task FinishDictationAsync(Task<byte[]> stopped, VoiceNote note)
    {
        string prefix = note.Editor.Text;
        note.SetTranscribing(true);
        status.Text = "받아쓰는 중…";
        status.ToolTip = null;
        try
        {
            string result = await LocalDictation.TranscribeAsync(await stopped);
            if (result.Length == 0)
            {
                status.Text = "인식한 말이 없습니다";
                return;
            }
            note.Editor.Text = string.IsNullOrWhiteSpace(prefix) ? result : prefix + Environment.NewLine + result;
            note.Editor.CaretIndex = note.Editor.Text.Length;
            status.Text = "받아쓰기 완료 · 노트를 수정할 수 있습니다";
        }
        catch (Exception e)
        {
            status.Text = "받아쓰기 실패 · 노트에 직접 입력할 수 있습니다";
            status.ToolTip = e.Message;
        }
        finally { note.SetTranscribing(false); }
    }

    private sealed class VoiceRecording
    {
        private readonly Border[] bars = new Border[8];
        private readonly TextBlock duration = new()
        {
            Foreground = White, Text = "0:00", Width = 46, VerticalAlignment = VerticalAlignment.Center
        };
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private int activeBars = -1;

        internal Stroke Target { get; }
        internal Point Anchor { get; }
        internal MicRecording? Audio { get; set; }
        internal Border Card { get; }
        internal Button Stop { get; } = new()
        {
            Content = "노트로 받아쓰기", Background = Aqua, Foreground = Navy, BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 4, 10, 4), VerticalAlignment = VerticalAlignment.Center
        };
        internal DispatcherTimer Timer { get; } = new(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };

        internal VoiceRecording(Stroke target, Point anchor)
        {
            Target = target;
            Anchor = anchor;
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new Ellipse
            {
                Width = 8, Height = 8, Fill = Paint("#FF6574"), Margin = new Thickness(2, 0, 8, 0)
            });
            row.Children.Add(duration);
            for (int i = 0; i < bars.Length; i++)
            {
                bars[i] = new Border
                {
                    Width = 4, Height = 6 + 2 * Math.Min(i, bars.Length - 1 - i), CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(0, 0, 2, 0), Background = Aqua, Opacity = 0.24,
                    VerticalAlignment = VerticalAlignment.Center
                };
                row.Children.Add(bars[i]);
            }
            row.Children.Add(Stop);
            Card = new Border
            {
                Width = 256, Height = 44, Background = Navy, BorderBrush = Aqua, BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 4, 8, 4), Child = row
            };
            System.Windows.Automation.AutomationProperties.SetName(Card, "녹음 중");
        }

        internal void Update()
        {
            TimeSpan elapsed = clock.Elapsed;
            string label = $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
            if (label != duration.Text) duration.Text = label;
            int count = (int)Math.Ceiling(Math.Sqrt(Audio!.Level) * bars.Length);
            if (count == activeBars) return;
            activeBars = count;
            for (int i = 0; i < bars.Length; i++) bars[i].Opacity = i < count ? 1 : 0.24;
        }
    }
}
