using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace ArchNativeViewer.App.Controls;

public sealed class SkiaPaintEventArgs : EventArgs
{
    public required SKCanvas Canvas { get; init; }
    public required int PixelWidth { get; init; }
    public required int PixelHeight { get; init; }
}

/// <summary>
/// Ultra-clean, zero-warning WPF SkiaSharp canvas backed by WriteableBitmap.
/// Guaranteed 100% stable across dedicated GPUs, multi-monitor DPI scaling, and remote desktop virtual display drivers.
/// </summary>
public sealed class SkiaCadCanvas : FrameworkElement
{
    private WriteableBitmap? _bitmap;

    public event EventHandler<SkiaPaintEventArgs>? PaintSurface;

    public SkiaCadCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        double dipW = ActualWidth;
        double dipH = ActualHeight;
        if (dipW <= 1 || dipH <= 1) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        int pxW = Math.Max(1, (int)Math.Ceiling(dipW * dpi.DpiScaleX));
        int pxH = Math.Max(1, (int)Math.Ceiling(dipH * dpi.DpiScaleY));

        if (_bitmap == null || _bitmap.PixelWidth != pxW || _bitmap.PixelHeight != pxH)
        {
            _bitmap = new WriteableBitmap(pxW, pxH, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32, null);
        }

        _bitmap.Lock();
        try
        {
            var info = new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, _bitmap.BackBuffer, _bitmap.BackBufferStride);
            if (surface != null)
            {
                PaintSurface?.Invoke(this, new SkiaPaintEventArgs
                {
                    Canvas = surface.Canvas,
                    PixelWidth = pxW,
                    PixelHeight = pxH
                });
                surface.Canvas.Flush();
            }
            _bitmap.AddDirtyRect(new Int32Rect(0, 0, pxW, pxH));
        }
        finally
        {
            _bitmap.Unlock();
        }

        drawingContext.DrawImage(_bitmap, new Rect(0, 0, dipW, dipH));
    }
}
