using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace PenAnnotationOverlay;

internal sealed partial class OverlayWindow
{
    private async Task ExportAsync(bool copy)
    {
        if (IsSaving || drawing || EraseInProgress || voiceHold is not null || noteDrag is not null) return;
        IsSaving = true;
        try
        {
            BitmapSource image = await CaptureWithAnnotationsAsync();
            if (copy)
            {
                Clipboard.SetImage(image);
                SetDrawingMode(false);
                return;
            }

            var picker = new SaveFileDialog
            {
                Title = "AI 전달 이미지 저장",
                Filter = "PNG 이미지 (*.png)|*.png",
                FileName = $"annotation-{DateTime.Now:yyyyMMdd-HHmmss}.png"
            };
            if (picker.ShowDialog(this) != true) return;

            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            string staging = picker.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = File.Create(staging)) png.Save(file);
                File.Move(staging, picker.FileName, overwrite: true);
            }
            finally
            {
                if (File.Exists(staging)) File.Delete(staging);
            }
            savedRevision = revision;
            status.ToolTip = picker.FileName;
            status.Text = "PNG 저장 완료";
        }
        catch (Exception exception)
        {
            status.Text = copy ? "이미지 복사 실패" : "파일 저장 실패";
            status.ToolTip = exception.Message;
        }
        finally
        {
            IsSaving = false;
        }
    }

    private async Task<BitmapSource> CaptureWithAnnotationsAsync()
    {
        ClearHover();
        double width = artwork.ActualWidth;
        double height = artwork.ActualHeight;
        double dpiX = 96 * bounds.Width / width;
        double dpiY = 96 * bounds.Height / height;
        var annotations = new RenderTargetBitmap(bounds.Width, bounds.Height, dpiX, dpiY, PixelFormats.Pbgra32);
        foreach (VoiceNote note in voiceNotes.Values) note.UpdatePresentation(forExport: true);
        try
        {
            artwork.UpdateLayout();
            annotations.Render(artwork);
        }
        finally
        {
            foreach (VoiceNote note in voiceNotes.Values) note.UpdatePresentation();
        }

        BitmapSource? screen = null;
        if (!IsPlainBoard)
        {
            double previousOpacity = Opacity;
            Opacity = 0;
            try
            {
                // Let the compositor present the desktop without this window while preserving foreground focus.
                await Task.Delay(80);
                Native.FlushComposition();
                screen = Native.CaptureScreen(bounds);
            }
            finally
            {
                Opacity = previousOpacity;
            }
        }

        var composed = new DrawingVisual();
        using (DrawingContext drawingContext = composed.RenderOpen())
        {
            var area = new Rect(0, 0, width, height);
            if (screen is null) drawingContext.DrawRectangle(Brushes.Black, null, area);
            else drawingContext.DrawImage(screen, area);
            drawingContext.DrawImage(annotations, area);
        }
        var image = new RenderTargetBitmap(bounds.Width, bounds.Height, dpiX, dpiY, PixelFormats.Pbgra32);
        image.Render(composed);
        image.Freeze();
        return image;
    }
}
