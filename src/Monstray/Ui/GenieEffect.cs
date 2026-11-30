using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Monstray.Ui;

/// <summary>
/// Reusable macOS-style genie, drawn on the CPU into one bitmap (one device-pixel row at a time), the same
/// look as the tray's genie: the content pours out of an anchor point through a sine funnel, then relaxes
/// into its rectangle. Used by the Quick Look preview (out of the selected card).
/// Progress t: 0 = fully inside the anchor, 1 = fully open. Add <see cref="Layer"/> to a Canvas that covers
/// both the target rectangle and the anchor, call <see cref="Apply"/> per frame, remove the layer when done.
/// </summary>
internal sealed class GenieEffect
{
    private readonly int[] _src;
    private readonly int _srcW, _srcH;
    private readonly WriteableBitmap _bmp;
    private readonly int _rows, _cols;
    private readonly double _dpiX, _dpiY;
    private readonly double _regionTopPx, _targetTopPx, _hiddenPx, _centreBasePx;
    private readonly double[] _rowSx, _rowDx, _rowStart;
    private int _lastTop = int.MaxValue, _lastBottom, _lastLeft = int.MaxValue, _lastRight;

    public Image Layer { get; }

    /// <param name="snapshot">The content, rendered at the window's DPI.</param>
    /// <param name="target">Where the content sits when open (layer / window coordinates, DIP).</param>
    /// <param name="anchor">Where it pours from (DIP, same coordinates).</param>
    /// <param name="canvasSize">Size of the canvas the layer goes on (DIP).</param>
    public GenieEffect(BitmapSource snapshot, Rect target, Point anchor, Size canvasSize, double dpiX, double dpiY, double mouthW = 44)
    {
        _dpiX = dpiX;
        _dpiY = dpiY;
        _srcW = snapshot.PixelWidth;
        _srcH = snapshot.PixelHeight;
        _src = new int[_srcW * _srcH];
        new FormatConvertedBitmap(snapshot, PixelFormats.Pbgra32, null, 0).CopyPixels(_src, _srcW * 4, 0);

        bool contentAbove = anchor.Y >= target.Bottom - target.Height / 2;   // pours downwards into the anchor
        double regionTop = Math.Min(target.Top, anchor.Y);
        double regionBottom = Math.Max(target.Bottom, anchor.Y);
        double regionTopSnapped = Math.Floor(regionTop * dpiY) / dpiY;
        double regionH = regionBottom - regionTopSnapped;
        double targetTopInRegion = target.Top - regionTopSnapped;
        double hidden = contentAbove ? regionH - targetTopInRegion : -(targetTopInRegion + target.Height);

        _rows = Math.Max(1, (int)Math.Ceiling(regionH * dpiY));
        _cols = Math.Max(1, (int)Math.Ceiling(canvasSize.Width * dpiX));
        _regionTopPx = regionTopSnapped * dpiY;
        _targetTopPx = target.Top * dpiY;
        _hiddenPx = hidden * dpiY;
        _centreBasePx = (target.Left + target.Width / 2) * dpiX;
        double anchorDx = anchor.X - (target.Left + target.Width / 2);

        _rowSx = new double[_rows];
        _rowDx = new double[_rows];
        _rowStart = new double[_rows];
        for (int r = 0; r < _rows; r++)
        {
            double k = (r + 0.5) / _rows;
            if (!contentAbove) k = 1 - k;                 // k: 0 at the far edge, 1 at the anchor
            double s = (1 - Math.Cos(Math.PI * k)) / 2;   // genie.js sine funnel
            _rowSx[r] = 1 + (mouthW / target.Width - 1) * s;
            _rowDx[r] = anchorDx * s * dpiX;
            _rowStart[r] = 0.36 + 0.30 * k;
        }

        _bmp = new WriteableBitmap(_cols, _rows, 96 * dpiX, 96 * dpiY, PixelFormats.Pbgra32, null);
        Layer = new Image { Source = _bmp, Width = _cols / dpiX, Height = _rows / dpiY, Stretch = Stretch.Fill, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(Layer, BitmapScalingMode.NearestNeighbor);
        Canvas.SetLeft(Layer, 0);
        Canvas.SetTop(Layer, regionTopSnapped);
    }

    /// <summary>Renders an already-sized element (e.g. a panel) into a bitmap at the given DPI.</summary>
    public static BitmapSource Snapshot(FrameworkElement element, double dpiX, double dpiY)
    {
        double w = element.ActualWidth, h = element.ActualHeight;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var vb = new VisualBrush(element) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, w, h) };
            dc.DrawRectangle(vb, null, new Rect(0, 0, w, h));
        }
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(w * dpiX), (int)Math.Ceiling(h * dpiY), 96 * dpiX, 96 * dpiY, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    public static double EaseInOutCubic(double x) => x < 0.5 ? 4 * x * x * x : 1 - Math.Pow(-2 * x + 2, 3) / 2;
    private static double EaseOutCubic(double x) => 1 - Math.Pow(1 - x, 3);
    private static double SmoothStep(double x) => x * x * (3 - 2 * x);
    private static double Clamp01(double x) => x < 0 ? 0 : x > 1 ? 1 : x;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static uint Lerp(uint a, uint b, int w)
    {
        uint iw = (uint)(256 - w), uw = (uint)w;
        uint rb = (((a & 0x00FF00FFu) * iw + (b & 0x00FF00FFu) * uw) >> 8) & 0x00FF00FFu;
        uint ag = (((a >> 8) & 0x00FF00FFu) * iw + ((b >> 8) & 0x00FF00FFu) * uw) & 0xFF00FF00u;
        return rb | ag;
    }

    /// <summary>Pose at progress t (flow 0–0.74 pours the content out, fan 0.36–1 unbends the funnel).</summary>
    public unsafe void Apply(double t)
    {
        double flow = EaseInOutCubic(Clamp01(t / 0.74));
        double offsetPx = _hiddenPx * (1 - flow);
        int cols = _cols, srcW = _srcW, srcH = _srcH;
        _bmp.Lock();
        try
        {
            int* dst0 = (int*)_bmp.BackBuffer;
            int stride = _bmp.BackBufferStride / 4;
            int curTop = int.MaxValue, curBottom = 0, curLeft = int.MaxValue, curRight = 0;
            fixed (int* src0 = _src)
            {
                for (int r = 0; r < _rows; r++)
                {
                    int* d = dst0 + r * stride;
                    if (r >= _lastTop && r < _lastBottom && _lastRight > _lastLeft)
                    {
                        new Span<int>(d + _lastLeft, _lastRight - _lastLeft).Clear();
                    }
                    double cy = _regionTopPx + r - _targetTopPx - offsetPx;
                    if (cy <= -1 || cy >= srcH) continue;

                    double fan = SmoothStep(EaseOutCubic(Clamp01((t - _rowStart[r]) / 0.34)));
                    double sx = _rowSx[r] + (1 - _rowSx[r]) * fan;
                    double dx = _rowDx[r] * (1 - fan);
                    int y0 = (int)Math.Floor(cy);
                    int wy1 = (int)((cy - y0) * 256);
                    int* row0 = y0 >= 0 ? src0 + y0 * srcW : null;
                    int* row1 = y0 + 1 < srcH && wy1 > 0 ? src0 + (y0 + 1) * srcW : null;

                    double left = _centreBasePx + dx - srcW * sx / 2;
                    int x0 = Math.Max(0, (int)Math.Floor(left)), x1 = Math.Min(cols, (int)Math.Ceiling(left + srcW * sx));
                    if (x1 <= x0) continue;
                    if (r < curTop) curTop = r;
                    curBottom = r + 1;
                    if (x0 < curLeft) curLeft = x0;
                    if (x1 > curRight) curRight = x1;

                    double inv = 1 / sx;
                    long u = (long)(((x0 + 0.5 - left) * inv - 0.5) * 65536);
                    long du = (long)(inv * 65536);
                    for (int x = x0; x < x1; x++, u += du)
                    {
                        int ix = (int)(u >> 16);
                        int wx1 = (int)((u >> 8) & 0xFF);
                        uint c00 = 0, c01 = 0, c10 = 0, c11 = 0;
                        if (ix >= 0 && ix < srcW)
                        {
                            if (row0 != null) c00 = (uint)row0[ix];
                            if (row1 != null) c10 = (uint)row1[ix];
                        }
                        if (ix + 1 >= 0 && ix + 1 < srcW && wx1 != 0)
                        {
                            if (row0 != null) c01 = (uint)row0[ix + 1];
                            if (row1 != null) c11 = (uint)row1[ix + 1];
                        }
                        uint top = wx1 == 0 ? c00 : Lerp(c00, c01, wx1);
                        d[x] = (int)(wy1 == 0 ? top : Lerp(top, wx1 == 0 ? c10 : Lerp(c10, c11, wx1), wy1));
                    }
                }
            }
            int dTop = Math.Min(curTop, _lastTop), dBottom = Math.Max(curBottom, _lastBottom);
            int l = Math.Min(curLeft, _lastLeft), rgt = Math.Max(curRight, _lastRight);
            if (dBottom > dTop && rgt > l) _bmp.AddDirtyRect(new Int32Rect(l, dTop, rgt - l, dBottom - dTop));
            _lastTop = curTop; _lastBottom = curBottom; _lastLeft = curLeft; _lastRight = curRight;
        }
        finally
        {
            _bmp.Unlock();
        }
    }
}
