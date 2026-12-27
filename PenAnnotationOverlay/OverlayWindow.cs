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

    internal bool HasUnsavedChanges => activeStabilizedStroke is not null || revision != savedRevision;
    internal bool IsSaving { get; private set; }
    private const double ToolbarTopOffset = 64;
    private const string ExitGlyph = "M5,5 L13,13 M13,5 L5,13";
    private Button exitButton = null!;
    internal bool IsDrawingMode { get; private set; }
    // Plain board: an opaque black canvas instead of the translucent overlay on the live screen.
    internal bool IsPlainBoard { get; private set; }
    private static readonly (string Name, Color Color)[] PenColors =
    {
        ("노란색", Color.FromRgb(255, 204, 73)),
        ("흰색", Color.FromRgb(255, 255, 255)),
        ("청록색", Color.FromRgb(64, 224, 208))
    };
    private readonly List<Button> colorButtons = new();
    private static readonly Brush PlainBoardBrush = Paint("#000000");
    private static readonly Brush OverlayTintBrush = Paint("#40335870");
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
        ink.DefaultDrawingAttributes = new DrawingAttributes
        {
            Color = PenColors[0].Color, Width = 4, Height = 4, FitToCurve = true, IgnorePressure = false
        };
        ink.StrokeCollected += (_, e) => Track(() => ink.Strokes.Remove(e.Stroke));
        WirePointerInput();
        hoverTimer.Tick += (_, _) =>
        {
            hoverTimer.Stop();
            UpdateHover(pendingHover);
        };
        PreviewKeyDown += ProcessKey;
        PreviewKeyUp += ProcessKeyUp;
        ink.UseCustomCursor = true;
        ink.Cursor = DrawCursor;
        Deactivated += (_, _) =>
        {
            FinishStabilizedStroke();
            CancelEraserKey();
            FinishErase();
            ClearHover();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) FinishStabilizedStroke();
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
        WireToolbarDrag();
        statusLayer.Children.Add(BuildStatus());
        root.Children.Add(statusLayer);
        Content = root;
        SetDrawingMode(false);
    }

    internal void SetMonitorBounds(Drawing.Rectangle monitor) => bounds = monitor;

    internal void ShowInMode(bool useDrawing, bool plain = false)
    {
        Show();
        SetDrawingMode(useDrawing, plain);
    }

    internal void SetDrawingMode(bool useDrawing, bool plain = false)
    {
        plain &= useDrawing;
        FinishToolbarDrag();
        FinishStabilizedStroke();
        CancelEraserKey();
        FinishErase();
        ResetEraser();
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (useDrawing)
        {
            IntPtr current = Native.GetForegroundWindow();
            if (current != handle) previousForeground = current;
        }

        bool modeChanged = IsDrawingMode != useDrawing;
        IsDrawingMode = useDrawing;
        IsPlainBoard = plain;
        tint.Background = plain ? PlainBoardBrush : OverlayTintBrush;
        drawing = false;
        ClearHover();
        status.Text = IdleHint;
        status.ToolTip = null;
        artwork.Visibility = tint.Visibility = drawingBorder.Visibility =
            useDrawing ? Visibility.Visible : Visibility.Collapsed;
        drawingTools.Visibility = statusLayer.Visibility = useDrawing ? Visibility.Visible : Visibility.Collapsed;
        // Leave room for a browser's tab strip in both cursor and draw modes.
        DpiScale toolbarDpi = VisualTreeHelper.GetDpi(this);
        double taskbarInset = Math.Max(0, WorkArea.Top - bounds.Top) / toolbarDpi.DpiScaleY;
        toolbar.Margin = useDrawing ? new Thickness(ToolbarMargin, ToolbarMargin + ToolbarTopOffset + taskbarInset, ToolbarMargin, ToolbarMargin)
            : new Thickness(ToolbarMargin);
        if (useDrawing) SetToolContent(exitButton, "드로우 끄기 · 커서 모드로", ExitGlyph, "Esc");
        else SetToolContent(exitButton, "도구 막대 숨기기", ExitGlyph, null);
        modeLabel.Text = !useDrawing ? "커서 · Alt+Q 일반 드로우 · Alt+A 오버레이"
            : plain ? "일반 드로우 · Alt+Q" : "오버레이 드로우 · Alt+A";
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
        ApplyToolbarOffset();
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

    // The monitor minus the taskbar.
    private Drawing.Rectangle WorkArea
    {
        get
        {
            foreach (var screen in System.Windows.Forms.Screen.AllScreens)
                if (screen.Bounds == bounds) return screen.WorkingArea;
            return bounds;
        }
    }

    private void PlaceCompact(Size desired, DpiScale dpi) =>
        Native.Place(this, CompactBounds(bounds, WorkArea, desired, dpi, toolbarOffset));

    private static Drawing.Rectangle CompactBounds(Drawing.Rectangle monitor, Drawing.Rectangle area, Size desired, DpiScale dpi, Vector offset)
    {
        int width = Math.Clamp((int)Math.Ceiling(desired.Width * dpi.DpiScaleX), 1, monitor.Width);
        int height = Math.Clamp((int)Math.Ceiling(desired.Height * dpi.DpiScaleY), 1, monitor.Height);
        int top = Math.Clamp(area.Top + (int)Math.Round(ToolbarTopOffset * dpi.DpiScaleY), monitor.Top, monitor.Bottom - height);
        // The window includes the toolbar's transparent margin, which may hang over the edge.
        offset = ClampToolbarOffset(offset, new Size(Math.Max(0, desired.Width - 2 * ToolbarMargin),
            Math.Max(0, desired.Height - 2 * ToolbarMargin)), monitor, area, dpi);
        return new Drawing.Rectangle(
            monitor.Left + (monitor.Width - width) / 2 + (int)Math.Round(offset.X * dpi.DpiScaleX),
            top + (int)Math.Round(offset.Y * dpi.DpiScaleY), width, height);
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

        tools.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M3,3 V3 M3,9 V9 M3,15 V15 M9,3 V3 M9,9 V9 M9,15 V15"), Stroke = Aqua, StrokeThickness = 3,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Width = 12, Height = 18, Margin = new Thickness(6, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "끌어서 도구 막대 옮기기"
        });
        tools.Children.Add(modeLabel);
        for (int i = 0; i < PenColors.Length; i++)
        {
            int index = i;
            var swatch = new Button
            {
                Width = 28, Height = 28, Margin = new Thickness(3, 2, 3, 2), Padding = new Thickness(0),
                Cursor = Cursors.Hand, ToolTip = $"펜 색상 · {PenColors[i].Name} (Alt+{i + 1})",
                Background = new SolidColorBrush(PenColors[i].Color), BorderBrush = White,
                Template = SwatchTemplate()
            };
            AutomationProperties.SetName(swatch, $"펜 색상 {PenColors[i].Name}");
            swatch.Click += (_, _) => SelectPenColor(index);
            colorButtons.Add(swatch);
            drawingTools.Children.Add(swatch);
        }
        SelectPenColor(0, announce: false);
        SetToolContent(eraserButton, "지우기", "M2,11 L10,3 Q11,2 12,3 L16,7 Q17,8 16,9 L10,15 H6 Z M6,7 L12,13 M10,15 H16", "Alt+Z");
        eraserButton.Click += (_, _) => SetEraser(!erasing);
        eraserButton.ToolTip = "지우기 (Alt+Z) · 길게 누르면 모든 선 지우기";
        drawingTools.Children.Add(eraserButton);
        drawingTools.Children.Add(MakeButton("복사", "M6,6 H15 V16 H6 Z M3,12 H2 V2 H12 V3", "Ctrl+C",
            () => _ = ExportAsync(copy: true)));
        drawingTools.Children.Add(MakeButton("저장", "M3,2 H13 L16,5 V16 H2 V2 Z M5,2 V7 H12 V2 M5,16 V11 H13 V16", "Ctrl+S",
            () => _ = ExportAsync(copy: false), primary: true));
        drawingTools.Children.Add(MakeButton("새로 시작", "M14,5 A6,6 0 1 0 15,11 M14,2 V6 H10", "R",
            () => NewFrameRequested?.Invoke(this, EventArgs.Empty)));
        tools.Children.Add(drawingTools);

        exitButton = MakeButton("도구 막대 숨기기", ExitGlyph, null, () =>
        {
            // Drawing: leave it (same as Esc). Cursor mode: hide the toolbar.
            if (IsDrawingMode) SetDrawingMode(false);
            else HideRequested?.Invoke(this, EventArgs.Empty);
        });
        tools.Children.Add(exitButton);
        return new Border
        {
            Child = tools, Background = Navy, BorderBrush = Aqua, BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(8), Margin = new Thickness(ToolbarMargin),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top
        };
    }

    // A swatch with a ring (and a small gap) around it while selected.
    private static ControlTemplate SwatchTemplate()
    {
        var dot = new FrameworkElementFactory(typeof(Border));
        dot.SetValue(Border.CornerRadiusProperty, new CornerRadius(14));
        dot.SetBinding(Border.BackgroundProperty, new Binding(nameof(Control.Background)) { RelativeSource = RelativeSource.TemplatedParent });
        var ring = new FrameworkElementFactory(typeof(Border));
        ring.SetValue(Border.CornerRadiusProperty, new CornerRadius(14));
        ring.SetValue(Border.PaddingProperty, new Thickness(2));
        ring.SetBinding(Border.BorderBrushProperty, new Binding(nameof(Control.BorderBrush)) { RelativeSource = RelativeSource.TemplatedParent });
        ring.SetBinding(Border.BorderThicknessProperty, new Binding(nameof(Control.BorderThickness)) { RelativeSource = RelativeSource.TemplatedParent });
        ring.AppendChild(dot);
        return new ControlTemplate(typeof(Button)) { VisualTree = ring };
    }

    private void SelectPenColor(int index, bool announce = true)
    {
        Color color = PenColors[index].Color;
        penIndex = index;
        ink.DefaultDrawingAttributes.Color = color;
        if (!erasing) ink.Cursor = DrawCursor;
        for (int i = 0; i < colorButtons.Count; i++)
            colorButtons[i].BorderThickness = new Thickness(i == index ? 2 : 0);
        if (!announce) return;
        // Picking a colour means drawing with it, so leave the eraser.
        if (erasing) SetEraser(false);
        ink.Focus();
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
        if (drawing || EraseInProgress || IsSaving || !IsDrawingMode) return;
        pendingHover = point;
        if (!hoverTimer.IsEnabled) hoverTimer.Start();
    }

    private void UpdateHover(Point point)
    {
        if (drawing || EraseInProgress || IsSaving) return;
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
        if (!IsDrawingMode || IsSaving) return;
        if (e.Key == Key.System && e.SystemKey == Key.Z && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            e.Handled = true;
            if (!e.IsRepeat) BeginEraserKey();
            return;
        }
        if (e.Key == Key.System && Keyboard.Modifiers == ModifierKeys.Alt &&
            e.SystemKey is >= Key.D1 and <= Key.D3 && e.SystemKey - Key.D1 < PenColors.Length)
        {
            e.Handled = true;
            if (!e.IsRepeat && !drawing && !EraseInProgress) SelectPenColor(e.SystemKey - Key.D1);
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
            SetDrawingMode(false);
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
        SetTag(stroke, new NumberTag(number, previous?.Anchor ?? hoverPoint, stroke.DrawingAttributes.Color));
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

    // The tag takes the colour of the stroke it belongs to.
    private sealed class NumberTag(int number, Point anchor, Color color)
    {
        private readonly Brush accent = Paint(color.ToString());
        internal int Number { get; } = number;
        internal Point Anchor { get; } = anchor;
        internal void SetHighlighted(bool active)
        {
            Badge.Background = active ? accent : Navy;
            ((TextBlock)Badge.Child).Foreground = active ? Navy : accent;
        }

        internal Border Badge { get; } = new()
        {
            Width = 32, Height = 32, Background = Navy, BorderBrush = Paint(color.ToString()),
            BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(16),
            Child = new TextBlock
            {
                Text = number.ToString(), Foreground = Paint(color.ToString()), FontSize = 18, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
    }
}
