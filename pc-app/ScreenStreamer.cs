using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PcRemote;

internal sealed class ScreenStreamer : IDisposable
{
    private const uint SRCCOPY = 0x00CC0020;
    private const int COLORONCOLOR = 3;

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(
        IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);

    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _task;

    private static readonly ImageCodecInfo? JpegCodec =
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public void Start(
        int maxWidth,
        int quality,
        int fps,
        Func<byte[], CancellationToken, Task> sendFrame,
        CancellationToken connectionCt,
        bool allowTestFallback = false)
    {
        Stop();

        int clampedWidth = Math.Clamp(maxWidth, 480, 1920);
        long clampedQuality = Math.Clamp(quality, 25, 85);
        int intervalMs = Math.Clamp(1000 / Math.Clamp(fps, 5, 35), 25, 200);

        lock (_gate)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(connectionCt);
            var ct = _cts.Token;
            _task = Task.Run(() => StreamLoopAsync(
                clampedWidth, clampedQuality, intervalMs, sendFrame, allowTestFallback, ct), ct);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _cts;
            _cts = null;
            _task = null;
        }
        if (cts != null)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            cts.Dispose();
        }
    }

    private static bool TryStretchCapture(Graphics targetG, Rectangle bounds, int outW, int outH)
    {
        IntPtr srcHdc = IntPtr.Zero;
        IntPtr dstHdc = IntPtr.Zero;
        try
        {
            srcHdc = GetDC(IntPtr.Zero);
            if (srcHdc == IntPtr.Zero) return false;
            dstHdc = targetG.GetHdc();
            SetStretchBltMode(dstHdc, COLORONCOLOR);
            return StretchBlt(
                dstHdc, 0, 0, outW, outH,
                srcHdc, bounds.X, bounds.Y, bounds.Width, bounds.Height,
                SRCCOPY);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (dstHdc != IntPtr.Zero) targetG.ReleaseHdc(dstHdc);
            if (srcHdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, srcHdc);
        }
    }

    private static async Task StreamLoopAsync(
        int maxWidth,
        long quality,
        int intervalMs,
        Func<byte[], CancellationToken, Task> sendFrame,
        bool allowTestFallback,
        CancellationToken ct)
    {
        if (JpegCodec == null) return;

        using var encParams = new EncoderParameters(1);
        encParams.Param[0] = new EncoderParameter(Encoder.Quality, quality);
        using var ms = new MemoryStream(131072);
        using var cursorPen = new Pen(Color.FromArgb(220, 15, 23, 42), 2.5f);
        using var cursorBrush = new SolidBrush(Color.FromArgb(240, 248, 250, 252));

        Bitmap? targetBmp = null;
        Graphics? targetG = null;
        Bitmap? fallbackRawBmp = null;
        Graphics? fallbackRawG = null;
        int lastSrcW = 0, lastSrcH = 0, outW = 0, outH = 0;

        var sw = new Stopwatch();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                sw.Restart();
                var screen = Screen.PrimaryScreen;
                if (screen == null)
                {
                    await Task.Delay(100, ct);
                    continue;
                }

                Rectangle bounds = screen.Bounds;
                int srcW = bounds.Width;
                int srcH = bounds.Height;
                if (srcW <= 0 || srcH <= 0)
                {
                    await Task.Delay(100, ct);
                    continue;
                }

                if (srcW != lastSrcW || srcH != lastSrcH || targetBmp == null)
                {
                    targetG?.Dispose();
                    targetBmp?.Dispose();
                    fallbackRawG?.Dispose();
                    fallbackRawBmp?.Dispose();
                    fallbackRawG = null;
                    fallbackRawBmp = null;

                    lastSrcW = srcW;
                    lastSrcH = srcH;
                    outW = srcW > maxWidth ? maxWidth : srcW;
                    outH = srcW > maxWidth
                        ? Math.Max(1, (int)Math.Round(srcH * (maxWidth / (double)srcW)))
                        : srcH;

                    targetBmp = new Bitmap(outW, outH, PixelFormat.Format32bppRgb);
                    targetG = Graphics.FromImage(targetBmp);
                    targetG.InterpolationMode = InterpolationMode.Low;
                    targetG.CompositingQuality = CompositingQuality.HighSpeed;
                    targetG.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                }

                bool captured = TryStretchCapture(targetG!, bounds, outW, outH);
                if (!captured)
                {
                    try
                    {
                        if (fallbackRawBmp == null)
                        {
                            fallbackRawBmp = new Bitmap(srcW, srcH, PixelFormat.Format32bppRgb);
                            fallbackRawG = Graphics.FromImage(fallbackRawBmp);
                        }
                        fallbackRawG!.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                        targetG!.DrawImage(fallbackRawBmp, 0, 0, outW, outH);
                        captured = true;
                    }
                    catch
                    {
                        if (allowTestFallback)
                        {
                            targetG!.Clear(Color.FromArgb(15, 23, 42));
                            captured = true;
                        }
                    }
                }

                if (!captured)
                {
                    await Task.Delay(150, ct);
                    continue;
                }

                Point cur = Cursor.Position;
                if (bounds.Contains(cur))
                {
                    double scaleX = outW / (double)srcW;
                    double scaleY = outH / (double)srcH;
                    float cx = (float)((cur.X - bounds.X) * scaleX);
                    float cy = (float)((cur.Y - bounds.Y) * scaleY);
                    PointF[] arrow =
                    [
                        new PointF(cx, cy),
                        new PointF(cx, cy + 16f),
                        new PointF(cx + 4.5f, cy + 12f),
                        new PointF(cx + 8f, cy + 18f),
                        new PointF(cx + 10.5f, cy + 16.5f),
                        new PointF(cx + 7f, cy + 10.5f),
                        new PointF(cx + 12f, cy + 10f)
                    ];
                    targetG!.FillPolygon(cursorBrush, arrow);
                    targetG.DrawPolygon(cursorPen, arrow);
                }

                ms.SetLength(5);
                ms.Position = 5;
                targetBmp.Save(ms, JpegCodec, encParams);

                byte[] packet = ms.ToArray();
                packet[0] = 0x10;
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1, 2), (ushort)outW);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(3, 2), (ushort)outH);

                await sendFrame(packet, ct);

                int elapsed = (int)sw.ElapsedMilliseconds;
                int wait = intervalMs - elapsed;
                if (wait > 0)
                    await Task.Delay(wait, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { /* ignore on disconnect */ }
        finally
        {
            fallbackRawG?.Dispose();
            fallbackRawBmp?.Dispose();
            targetG?.Dispose();
            targetBmp?.Dispose();
        }
    }

    public void Dispose() => Stop();
}
