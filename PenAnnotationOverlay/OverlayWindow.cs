using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Drawing = System.Drawing;

namespace PenAnnotationOverlay;

internal sealed partial class OverlayWindow : Window
{
    private static readonly Brush Navy = Paint("#142636");
    private static readonly Brush Aqua = Paint("#78E2EC");
    private static readonly Brush White = Paint("#F0FBFC");
    private const string IdleHint = "";
    private readonly Grid artwork = new();
    private readonly Border toolbar;
    private readonly Grid statusLayer = new() { IsHitTestVisible = false };
    private readonly DispatcherTimer hoverTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(32) };
    private Point pendingHover;
    private readonly Border tint = new() { Background = Paint("#40335870"), IsHitTestVisible = false };
    private readonly Border drawingBorder = new()
    {
        BorderBrush = Aqua, BorderThickness = new Thickness(4), IsHitTestVisible = false
    };
    private readonly WrapPanel drawingTools = new();
    private readonly TextBlock modeLabel = new()
    {
        Foreground = Aqua, FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center
    };
    private IntPtr previousForeground;    private readonly InkPresenter highlight = new() { IsHitTestVisible = false };
    private readonly InkCanvas ink = new()
    {
        Background = Brushes.Transparent, EditingModeInverted = InkCanvasEditingMode.Ink
    };
    private readonly Canvas markers = new() { IsHitTestVisible = false };
    private readonly TextBlock status = new()
    {
        Text = IdleHint, Foreground = White, Margin = new Thickness(8, 0, 8, 0),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Stack<(Action Revert, long Before)> history = new();
    private readonly Dictionary<Stroke, NumberTag> tags = new();
    private Drawing.Rectangle bounds;
    private Stroke? hovered;
    private bool drawing;
    private Point hoverPoint;
    private long savedRevision, revision, nextRevision;

    internal bool HasUnsavedChanges => voiceRecording is not null || HasPendingNotes || revision != savedRevision;
    internal bool IsSaving { get; private set; }
    internal bool IsDrawingMode { get; private set; }
    internal event EventHandler? NewFrameRequested;
    internal event EventHandler? HideRequested;
    internal event EventHandler? DrawingModeChanged;

    internal OverlayWindow(Drawing.Rectangle monitor)
    {
        bounds = monitor;
        Title = "펜 주석";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        Topmost = true;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        FontFamily = new FontFamily("Malgun Gothic");
        FontSize = 16;
        Width = 320;
        Height = 64;
        ShowActivated = false;
        SourceInitialized += (_, _) =>
        {
            PlaceCompact(new Size(320, 64), new DpiScale(1, 1));
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            source?.AddHook(AllowNormalCursor);
        };

        Stylus.SetIsPressAndHoldEnabled(ink, false);
        artwork.Children.Add(highlight);
        artwork.Children.Add(ink);
        artwork.Children.Add(markers);
        artwork.Children.Add(noteLayer);
        noteLayer.SizeChanged += (_, _) =>
        {
            foreach (VoiceNote note in voiceNotes.Values) PositionVoiceNote(note);
        };
        ink.DefaultDrawingAttributes = new DrawingAttributes
        {
            Color = Color.FromRgb(255, 204, 73), Width = 4, Height = 4, FitToCurve = true, IgnorePressure = false
        };
        ink.StrokeCollected += (_, e) =>
        {
            if (voiceInkSuspended || noteDrag is not null) ink.Strokes.Remove(e.Stroke);
            else Track(() => ink.Strokes.Remove(e.Stroke));
        };
        WirePointerInput();
        hoverTimer.Tick += (_, _) =>
        {
            hoverTimer.Stop();
            UpdateHover(pendingHover);
        };
        Closed += (_, _) => DiscardVoiceRecording();
        PreviewKeyDown += ProcessKey;
        Deactivated += (_, _) =>
        {
            FinishVoiceHold();
            FinishNoteDrag();
            FinishErase();
            ClearHover();
        };
        IsVisibleChanged += (_, _) =>
        {
            drawing = false;
            FinishErase();
            ClearHover();
        };
        markers.SizeChanged += (_, _) =>
        {
            foreach (NumberTag tag in tags.Values) Position(tag);
        };

        var root = new Grid();
        root.Children.Add(tint);
        root.Children.Add(artwork);
        root.Children.Add(drawingBorder);
        toolbar = BuildToolbar();
        root.Children.Add(toolbar);
        statusLayer.Children.Add(BuildStatus());
        root.Children.Add(statusLayer);
        root.Children.Add(voiceUi);
        Content = root;
        SetDrawingMode(false);
    }

    internal void SetMonitorBounds(Drawing.Rectangle monitor) => bounds = monitor;

    internal void ShowInMode(bool useDrawing)
    {
        Show();
        SetDrawingMode(useDrawing);
    }

    internal void SetDrawingMode(bool useDrawing)
    {
        FinishVoiceHold();
        FinishNoteDrag();
        if (!useDrawing) StopVoiceRecording(focusNote: false);
        FinishErase();
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (useDrawing)
        {
            IntPtr current = Native.GetForegroundWindow();
            if (current != handle) previousForeground = current;
        }

        bool modeChanged = IsDrawingMode != useDrawing;
        IsDrawingMode = useDrawing;
        drawing = false;
        ClearHover();
        status.Text = IdleHint;
        status.ToolTip = null;
        artwork.Visibility = tint.Visibility = drawingBorder.Visibility = voiceUi.Visibility =
            useDrawing ? Visibility.Visible : Visibility.Collapsed;
        drawingTools.Visibility = statusLayer.Visibility = useDrawing ? Visibility.Visible : Visibility.Collapsed;
        modeLabel.Text = useDrawing ? "드로우 모드 · Alt+Q" : "일반 커서 · Alt+Q";
        if (IsVisible)
        {
            if (useDrawing) Native.Place(this, bounds);
            else
            {
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                toolbar.Measure(new Size(bounds.Width / dpi.DpiScaleX, double.PositiveInfinity));
                PlaceCompact(toolbar.DesiredSize, dpi);
            }
        }
        if (useDrawing)
        {
            Activate();
            ink.Focus();
        }
        else if (IsActive)
        {
            Native.RestoreForeground(previousForeground);
        }
        if (modeChanged) DrawingModeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void PlaceCompact(Size desired, DpiScale dpi) =>
        Native.Place(this, CompactBounds(bounds, desired, dpi));

    private static Drawing.Rectangle CompactBounds(Drawing.Rectangle monitor, Size desired, DpiScale dpi)
    {
        int width = Math.Clamp((int)Math.Ceiling(desired.Width * dpi.DpiScaleX), 1, monitor.Width);
        int height = Math.Clamp((int)Math.Ceiling(desired.Height * dpi.DpiScaleY), 1, monitor.Height);
        return new Drawing.Rectangle(monitor.Left + (monitor.Width - width) / 2, monitor.Top, width, height);
    }

    private IntPtr AllowNormalCursor(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int mouseActivate = 0x0021;
        const int noActivate = 3;
        if (IsDrawingMode || message != mouseActivate) return IntPtr.Zero;
        handled = true;
        return new IntPtr(noActivate);
    }
    private Border BuildToolbar()
    {
        var tools = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var toolBackground = Paint("#244158");

        Button MakeButton(string name, string icon, string? shortcut, Action action, bool primary = false)
        {
            var button = new Button
            {
                Background = primary ? Aqua : toolBackground, Foreground = primary ? Navy : White,
                BorderThickness = new Thickness(0), Margin = new Thickness(2), MinHeight = 34,
                Padding = new Thickness(8, 4, 8, 4), Cursor = Cursors.Hand
            };
            SetToolContent(button, name, icon, shortcut);
            button.Click += (_, _) => action();
            return button;
        }

        tools.Children.Add(modeLabel);
        SetToolContent(eraserButton, "지우기", "M2,11 L10,3 Q11,2 12,3 L16,7 Q17,8 16,9 L10,15 H6 Z M6,7 L12,13 M10,15 H16", "D");
        eraserButton.Click += (_, _) => SetEraser(!erasing);
        drawingTools.Children.Add(eraserButton);
        drawingTools.Children.Add(MakeButton("복사", "M6,6 H15 V16 H6 Z M3,12 H2 V2 H12 V3", "Ctrl+C",
            () => _ = ExportAsync(copy: true)));
        drawingTools.Children.Add(MakeButton("저장", "M3,2 H13 L16,5 V16 H2 V2 Z M5,2 V7 H12 V2 M5,16 V11 H13 V16", "Ctrl+S",
            () => _ = ExportAsync(copy: false), primary: true));
        var record = MakeButton("녹음", "M9,2 C7.3,2 6,3.3 6,5 V8 C6,9.7 7.3,11 9,11 C10.7,11 12,9.7 12,8 V5 C12,3.3 10.7,2 9,2 Z M3.5,8 A5.5,5.5 0 0 0 14.5,8 M9,13.5 V16 M6,16 H12",
            null, () =>
            {
                status.Text = "획이나 번호를 길게 누른 뒤 녹음 쪽으로 끌어 놓으세요";
                status.ToolTip = null;
            });
        record.ToolTip = "녹음 · 획 또는 번호를 길게 눌러 노트 메뉴 열기";
        drawingTools.Children.Add(record);
        drawingTools.Children.Add(MakeButton("새로 시작", "M14,5 A6,6 0 1 0 15,11 M14,2 V6 H10", "R",
            () => NewFrameRequested?.Invoke(this, EventArgs.Empty)));
        tools.Children.Add(drawingTools);

        var exit = MakeButton("도구 막대 숨기기", "M5,5 L13,13 M13,5 L5,13", null,
            () => HideRequested?.Invoke(this, EventArgs.Empty));
        tools.Children.Add(exit);
        return new Border
        {
            Child = tools, Background = Navy, BorderBrush = Aqua, BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(8), Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top
        };
    }

    private static void SetToolContent(ButtonBase button, string name, string geometry, string? shortcut)
    {
        var glyph = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(geometry), StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        glyph.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
            new Binding(nameof(Control.Foreground)) { Source = button });
        var icon = new Canvas { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center };
        icon.Children.Add(glyph);
        var content = new StackPanel { Orientation = Orientation.Horizontal, IsHitTestVisible = false };
        content.Children.Add(icon);
        if (shortcut is not null)
        {
            content.Children.Add(new TextBlock
            {
                Text = shortcut, FontSize = 11, Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            AutomationProperties.SetAcceleratorKey(button, shortcut);
        }

        button.Content = content;
        button.ToolTip = shortcut is null ? name : $"{name} ({shortcut})";
        AutomationProperties.SetName(button, name);
    }

    private Border BuildStatus()
    {
        var style = new Style(typeof(Border));
        var hideWhenEmpty = new DataTrigger
        {
            Binding = new System.Windows.Data.Binding(nameof(TextBlock.Text)) { Source = status },
            Value = string.Empty
        };
        hideWhenEmpty.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        style.Triggers.Add(hideWhenEmpty);
        return new Border
        {
            Child = status, Style = style, Background = Navy, Padding = new Thickness(8),
            Margin = new Thickness(12), CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom
        };
    }
    private Stroke? FindAnnotation(Point point)
    {
        for (int i = markers.Children.Count - 1; i >= 0; i--)
        {
            if (markers.Children[i] is not Border { Tag: Stroke stroke } badge) continue;
            if (BadgeBounds(badge).Contains(point)) return stroke;
        }

        for (int i = ink.Strokes.Count - 1; i >= 0; i--)
        {
            Stroke stroke = ink.Strokes[i];
            Rect bounds = stroke.GetBounds();
            bounds.Inflate(9, 9);
            if (bounds.Contains(point) && stroke.HitTest(point, 18)) return stroke;
        }
        return null;
    }

    private void QueueHover(Point point)
    {
        if (drawing || EraseInProgress || voiceHold is not null || IsSaving || !IsDrawingMode) return;
        pendingHover = point;
        if (!hoverTimer.IsEnabled) hoverTimer.Start();
    }

    private void UpdateHover(Point point)
    {
        if (drawing || EraseInProgress || voiceHold is not null || IsSaving) return;
        Stroke? candidate = FindAnnotation(point);
        hoverPoint = point;
        if (candidate == hovered) return;
        ClearHover();
        if (candidate is null) return;

        hovered = candidate;
        Stroke outline = candidate.Clone();
        outline.DrawingAttributes.Color = Color.FromRgb(95, 228, 255);
        outline.DrawingAttributes.Width += 8;
        outline.DrawingAttributes.Height += 8;
        highlight.Strokes.Add(outline);
        if (tags.TryGetValue(candidate, out NumberTag? tag)) tag.SetHighlighted(true);
        status.ToolTip = null;
    }

    private void ClearHover()
    {
        hoverTimer.Stop();
        if (hovered is null) return;
        if (tags.TryGetValue(hovered, out NumberTag? tag)) tag.SetHighlighted(false);
        hovered = null;
        highlight.Strokes.Clear();
        status.Text = IdleHint;
        status.ToolTip = null;
    }

    private void ProcessKey(object sender, KeyEventArgs e)
    {
        if (!IsDrawingMode || IsSaving || voiceHold is not null || noteDrag is not null) return;
        if (Keyboard.FocusedElement is TextBox)
        {
            if (e.Key == Key.Escape)
            {
                ink.Focus();
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.D && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!e.IsRepeat) SetEraser(!erasing);
            return;
        }
        if (e.Key == Key.R && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!drawing && !EraseInProgress && !e.IsRepeat) NewFrameRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (voiceRecording is not null) StopVoiceRecording();
            else SetDrawingMode(false);
            return;
        }
        if ((e.Key is Key.S or Key.C) && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            if (!e.IsRepeat) _ = ExportAsync(copy: e.Key == Key.C);
            return;
        }
        if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            if (!drawing && !EraseInProgress && history.TryPop(out var action))
            {
                ClearHover();
                action.Revert();
                revision = action.Before;
                status.Text = "이전 작업 취소";
                status.ToolTip = null;
            }
            return;
        }
        if (hovered is not Stroke stroke) return;
        int number = (Keyboard.Modifiers, e.Key) switch
        {
            (ModifierKeys.None, >= Key.D0 and <= Key.D9) => e.Key - Key.D0,
            (ModifierKeys.None, >= Key.NumPad0 and <= Key.NumPad9) => e.Key - Key.NumPad0,
            _ => -1
        };
        if (number < 0) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        tags.TryGetValue(stroke, out NumberTag? previous);
        if (previous?.Number == number) return;
        Track(() => SetTag(stroke, previous));
        SetTag(stroke, new NumberTag(number, previous?.Anchor ?? hoverPoint));
        status.Text = $"{number}번 태그";
    }

    private void Track(Action revert)
    {
        history.Push((revert, revision));
        revision = ++nextRevision;
        status.Text = IdleHint;
        status.ToolTip = null;
    }

    private void SetTag(Stroke stroke, NumberTag? tag)
    {
        if (tags.Remove(stroke, out NumberTag? old)) markers.Children.Remove(old.Badge);
        if (tag is null) return;
        tags.Add(stroke, tag);
        tag.Badge.Tag = stroke;
        tag.SetHighlighted(stroke == hovered);
        markers.Children.Add(tag.Badge);
        Position(tag);
    }

    private void Position(NumberTag tag)
    {
        const int size = 32;
        Canvas.SetLeft(tag.Badge, Math.Clamp(tag.Anchor.X + 10, 2, Math.Max(2, markers.ActualWidth - size - 2)));
        Canvas.SetTop(tag.Badge, Math.Clamp(tag.Anchor.Y - size - 6, 2, Math.Max(2, markers.ActualHeight - size - 2)));
    }

    private static Brush Paint(string value)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        brush.Freeze();
        return brush;
    }

    private sealed class NumberTag(int number, Point anchor)
    {
        internal int Number { get; } = number;
        internal Point Anchor { get; } = anchor;
        internal void SetHighlighted(bool active)
        {
            Badge.Background = active ? Aqua : Navy;
            ((TextBlock)Badge.Child).Foreground = active ? Navy : White;
        }

        internal Border Badge { get; } = new()
        {
            Width = 32, Height = 32, Background = Navy, BorderBrush = Aqua,
            BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(16),
            Child = new TextBlock
            {
                Text = number.ToString(), Foreground = White, FontSize = 18, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
    }
}
