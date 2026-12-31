using System;
using System.Collections.Generic;

namespace ArchNativeViewer.Core.Models;

public enum CadLineStyle : byte
{
    Solid = 0,
    Dashed = 1,
    DashDot = 2,
    Dot = 3,
    Center = 4,
    Hidden = 5
}

public struct CadColor
{
    public uint Argb;
    public bool IsAci7;

    public static CadColor FromAci(short aciIndex) => new()
    {
        Argb = AciPalette.ToArgb(aciIndex, true),
        IsAci7 = aciIndex == 7
    };

    public static CadColor FromRgb(byte r, byte g, byte b, byte a = 255) => new()
    {
        Argb = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b,
        IsAci7 = false
    };

    public uint Resolve(bool darkBackground) => AciPalette.ApplyThemePolarity(Argb, IsAci7, darkBackground);
}

public struct CadBounds
{
    public double MinX, MinY, MaxX, MaxY;
    public bool IsValid;

    public static CadBounds Empty => new()
    {
        MinX = double.PositiveInfinity,
        MinY = double.PositiveInfinity,
        MaxX = double.NegativeInfinity,
        MaxY = double.NegativeInfinity,
        IsValid = false
    };

    public double Width => IsValid ? MaxX - MinX : 0;
    public double Height => IsValid ? MaxY - MinY : 0;
    public double CenterX => IsValid ? (MinX + MaxX) * 0.5 : 0;
    public double CenterY => IsValid ? (MinY + MaxY) * 0.5 : 0;

    public void Expand(double x, double y)
    {
        if (double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y))
            return;
        if (Math.Abs(x) > 1e11 || Math.Abs(y) > 1e11)
            return;
        if (!IsValid)
        {
            MinX = MaxX = x;
            MinY = MaxY = y;
            IsValid = true;
        }
        else
        {
            if (x < MinX) MinX = x;
            if (x > MaxX) MaxX = x;
            if (y < MinY) MinY = y;
            if (y > MaxY) MaxY = y;
        }
    }

    public void Expand(in CadBounds other)
    {
        if (!other.IsValid) return;
        Expand(other.MinX, other.MinY);
        Expand(other.MaxX, other.MaxY);
    }

    public bool Intersects(double minX, double minY, double maxX, double maxY)
    {
        return IsValid && MaxX >= minX && MinX <= maxX && MaxY >= minY && MinY <= maxY;
    }

    public bool Contains(double x, double y, double tol = 0)
    {
        return IsValid && x >= MinX - tol && x <= MaxX + tol && y >= MinY - tol && y <= MaxY + tol;
    }
}

public struct CadLineItem
{
    public double X1, Y1, X2, Y2;
    public CadColor Color;
    public int LayerIndex;
    public float LineWeight;
    public CadLineStyle LineStyle;
    public int EntityId;
    public int DrawOrder;
}

public sealed class CadHatchPatternLine
{
    public double BaseX { get; init; }
    public double BaseY { get; init; }
    /// <summary>Unit direction vector along pattern line in world coordinates.</summary>
    public double DirX { get; init; }
    public double DirY { get; init; }
    /// <summary>World-space step vector from line k to line k+1 (includes perpendicular spacing + parallel stagger).</summary>
    public double OffX { get; init; }
    public double OffY { get; init; }
    /// <summary>World-space dash pattern (+ solid, - gap, 0 dot); null or empty = continuous line.</summary>
    public double[]? Dashes { get; init; }
}

public sealed class CadPolylineItem
{
    public required double[] Xs { get; init; }
    public required double[] Ys { get; init; }
    /// <summary>Optional additional contours (e.g. HATCH island holes) rendered in the same EvenOdd compound path.</summary>
    public double[][]? SubContourXs { get; init; }
    public double[][]? SubContourYs { get; init; }
    public bool IsClosed { get; init; }
    public bool IsFilled { get; init; }
    /// <summary>When true (WIPEOUT), fills with active canvas background color to mask underlying geometry.</summary>
    public bool IsMask { get; init; }
    /// <summary>When true (AutoCAD HATCH), skips stroking the boundary outline because separate entities draw borders.</summary>
    public bool NoStroke { get; init; }
    /// <summary>When true, uses Winding fill rule (HatchStyleType.Ignore); otherwise EvenOdd punches out island holes.</summary>
    public bool IgnoreIslands { get; init; }
    /// <summary>Optional AutoCAD HATCH pattern line definitions in world coordinates (null = SOLID fill).</summary>
    public CadHatchPatternLine[]? HatchPatternLines { get; init; }
    public string? HatchPatternName { get; init; }
    public double HatchPatternScale { get; init; }
    public double HatchPatternAngleRad { get; init; }
    public CadColor StrokeColor { get; init; }
    public CadColor FillColor { get; init; }
    public byte FillAlpha { get; init; } = 90;
    public int LayerIndex { get; init; }
    public float LineWeight { get; init; }
    /// <summary>AutoCAD polyline global width in world units (mm). Always rendered at true world scale when > 0.</summary>
    public double WorldWidth { get; init; }
    public CadLineStyle LineStyle { get; init; }
    public int EntityId { get; init; }
    public int DrawOrder { get; set; }
    public CadBounds Bounds { get; init; }
}

public struct CadArcItem
{
    public double Cx, Cy, Radius;
    public float StartAngleDeg; // Standard math CCW degrees from +X
    public float SweepAngleDeg; // Positive = CCW, 360 = full circle
    public bool IsFullCircle;
    public CadColor Color;
    public int LayerIndex;
    public float LineWeight;
    public CadLineStyle LineStyle;
    public int EntityId;
    public int DrawOrder;
}

public sealed class CadTextItem
{
    public double X { get; init; }
    public double Y { get; init; }
    public required string Text { get; init; }
    public double Height { get; init; }
    public float RotationDeg { get; init; } // Standard math CCW degrees
    public byte HAlign { get; init; } // 0=Left, 1=Center, 2=Right
    public byte VAlign { get; init; } // 0=Baseline/Bottom, 1=Middle, 2=Top
    public float WidthFactor { get; init; } = 0.8f;
    public CadColor Color { get; init; }
    public int LayerIndex { get; init; }
    public int EntityId { get; init; }
    public int DrawOrder { get; set; }
    public CadBounds Bounds { get; init; }
}

public sealed class CadLayerInfo
{
    public int Index { get; init; }
    public required string Name { get; init; }
    public CadColor Color { get; init; }
    public bool IsVisible { get; set; } = true;
    public bool IsFrozen { get; init; }
    public int PrimitiveCount { get; set; }
}

public sealed class CadEntityMetadata
{
    public int EntityId { get; init; }
    public required string HandleHex { get; init; }
    public required string EntityType { get; init; }
    public required string DisplayName { get; init; }
    public required string LayerName { get; init; }
    public int LayerIndex { get; init; }
    public bool IsTArchNative { get; init; }
    public CadBounds Bounds { get; set; }
    public Dictionary<string, string> Properties { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class CadLoadReport
{
    public string FilePath { get; init; } = "";
    public string FileName { get; init; } = "";
    public long FileSizeBytes { get; init; }
    public string FormatVersion { get; set; } = "";
    public long ReadDwgMs { get; set; }
    public long DecodeTArchMs { get; set; }
    public long BuildSceneMs { get; set; }
    public bool LoadedFromCache { get; set; }
    public long TotalMs => ReadDwgMs + DecodeTArchMs + BuildSceneMs;

    public int StandardEntityCount { get; set; }
    public int TArchTotalCount { get; set; }
    public int TArchDecodedCount { get; set; }
    public int ProxyGraphicsDecodedCount { get; set; }
    public Dictionary<string, int> TArchClassCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> TArchDecodedClassCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Notes { get; } = new();
}

public sealed class CadViewportItem
{
    public double PaperCenterX { get; init; }
    public double PaperCenterY { get; init; }
    public double PaperWidth { get; init; }
    public double PaperHeight { get; init; }
    /// <summary>Optional non-rectangular clip polygon in PaperSpace coordinates.</summary>
    public double[]? ClipXs { get; init; }
    public double[]? ClipYs { get; init; }

    public double ModelCenterX { get; init; }
    public double ModelCenterY { get; init; }
    public double ModelViewHeight { get; init; }
    public double TwistAngleRad { get; init; }

    public int LayerIndex { get; init; }
    public CadColor BorderColor { get; init; }
    public int EntityId { get; init; }
    public HashSet<int>? FrozenLayerIndices { get; init; }
}

/// <summary>
/// Render-ready flattened 2D CAD scene for one layout (ModelSpace or PaperSpace).
/// </summary>
public sealed class CadLayoutScene
{
    private int _drawOrderCounter;
    public int NextDrawOrder() => ++_drawOrderCounter;
    public bool HasMasks { get; set; }
    public bool IsDrawOrderMonotonic { get; internal set; }

    public required string LayoutName { get; init; }
    public bool IsPaperSpace { get; init; }
    public List<CadLineItem> Lines { get; } = new(8192);
    public List<CadPolylineItem> Polylines { get; } = new(1024);
    public List<CadArcItem> Arcs { get; } = new(1024);
    public List<CadTextItem> Texts { get; } = new(1024);
    public List<CadViewportItem> Viewports { get; } = new();
    public CadBounds Bounds { get; set; } = CadBounds.Empty;
    /// <summary>Outlier-resistant focus bounds for initial ZoomExtents so a single stray point never blanks the viewport.</summary>
    public CadBounds FocusBounds { get; set; } = CadBounds.Empty;
    public Dictionary<int, CadEntityMetadata> Entities { get; } = new();
    /// <summary>Fast flat 2D uniform spatial grids for O(visible) rendering, hit-testing, and OSNAP.</summary>
    public CadSpatialGrid? LineGrid { get; internal set; }
    public CadSpatialGrid? PolyGrid { get; internal set; }
    public CadSpatialGrid? ArcGrid { get; internal set; }
    public CadSpatialGrid? TextGrid { get; internal set; }

    public void ComputeBounds()
    {
        var b = CadBounds.Empty;
        var sampleX = new List<double>(Math.Min(65536, Lines.Count + Polylines.Count + Arcs.Count + 16));
        var sampleY = new List<double>(sampleX.Capacity);

        static bool IsPlausible(double x, double y) =>
            double.IsFinite(x) && double.IsFinite(y) && Math.Abs(x) < 1e11 && Math.Abs(y) < 1e11;

        int lineStep = Math.Max(1, Lines.Count / 15000);
        for (int i = 0; i < Lines.Count; i++)
        {
            var l = Lines[i];
            if (IsPlausible(l.X1, l.Y1) && IsPlausible(l.X2, l.Y2))
            {
                b.Expand(l.X1, l.Y1);
                b.Expand(l.X2, l.Y2);
                if (i % lineStep == 0)
                {
                    // Sample BOTH endpoints so drawings of long parallel lines never collapse FocusBounds!
                    sampleX.Add(l.X1); sampleY.Add(l.Y1);
                    sampleX.Add(l.X2); sampleY.Add(l.Y2);
                }
            }
        }
        int polyStep = Math.Max(1, Polylines.Count / 8000);
        for (int i = 0; i < Polylines.Count; i++)
        {
            var pb = Polylines[i].Bounds;
            if (pb.IsValid && IsPlausible(pb.MinX, pb.MinY) && IsPlausible(pb.MaxX, pb.MaxY))
            {
                b.Expand(pb);
                if (i % polyStep == 0)
                {
                    sampleX.Add(pb.MinX); sampleY.Add(pb.MinY);
                    sampleX.Add(pb.MaxX); sampleY.Add(pb.MaxY);
                }
            }
        }
        int arcStep = Math.Max(1, Arcs.Count / 10000);
        for (int i = 0; i < Arcs.Count; i++)
        {
            var a = Arcs[i];
            if (IsPlausible(a.Cx, a.Cy) && a.Radius >= 0 && a.Radius < 1e7)
            {
                b.Expand(a.Cx - a.Radius, a.Cy - a.Radius);
                b.Expand(a.Cx + a.Radius, a.Cy + a.Radius);
                if (i % arcStep == 0)
                {
                    sampleX.Add(a.Cx);
                    sampleY.Add(a.Cy);
                }
            }
        }
        for (int i = 0; i < Texts.Count; i++)
        {
            var tb = Texts[i].Bounds;
            if (tb.IsValid && IsPlausible(tb.MinX, tb.MinY) && IsPlausible(tb.MaxX, tb.MaxY) && tb.Width < 1e7 && tb.Height < 1e7)
            {
                b.Expand(tb);
            }
        }
        for (int i = 0; i < Viewports.Count; i++)
        {
            var vp = Viewports[i];
            if (IsPlausible(vp.PaperCenterX, vp.PaperCenterY) && vp.PaperWidth > 0 && vp.PaperHeight > 0)
            {
                double hw = vp.PaperWidth * 0.5, hh = vp.PaperHeight * 0.5;
                b.Expand(vp.PaperCenterX - hw, vp.PaperCenterY - hh);
                b.Expand(vp.PaperCenterX + hw, vp.PaperCenterY + hh);
                sampleX.Add(vp.PaperCenterX);
                sampleY.Add(vp.PaperCenterY);
            }
        }
        Bounds = b;
        FocusBounds = IsPaperSpace ? b : ComputeRobustFocusBounds(b, sampleX, sampleY);
        IsDrawOrderMonotonic = CheckDrawOrderMonotonic();
        BuildSpatialIndices();
    }

    private bool CheckDrawOrderMonotonic()
    {
        for (int i = 1; i < Lines.Count; i++) if (Lines[i].DrawOrder < Lines[i - 1].DrawOrder) return false;
        for (int i = 1; i < Polylines.Count; i++) if (Polylines[i].DrawOrder < Polylines[i - 1].DrawOrder) return false;
        for (int i = 1; i < Arcs.Count; i++) if (Arcs[i].DrawOrder < Arcs[i - 1].DrawOrder) return false;
        for (int i = 1; i < Texts.Count; i++) if (Texts[i].DrawOrder < Texts[i - 1].DrawOrder) return false;
        return true;
    }

    private void BuildSpatialIndices()
    {
        var gb = FocusBounds.IsValid ? FocusBounds : Bounds;
        if (!gb.IsValid || gb.Width < 1e-3 || gb.Height < 1e-3) return;

        // Only build spatial grids when primitive counts benefit from cell culling
        if (Lines.Count >= 1000)
        {
            LineGrid = CadSpatialGrid.Build(gb, 64, Lines.Count, (int i, out double x0, out double y0, out double x1, out double y1) =>
            {
                var l = Lines[i];
                x0 = l.X1 < l.X2 ? l.X1 : l.X2; x1 = l.X1 > l.X2 ? l.X1 : l.X2;
                y0 = l.Y1 < l.Y2 ? l.Y1 : l.Y2; y1 = l.Y1 > l.Y2 ? l.Y1 : l.Y2;
                return double.IsFinite(x0) && double.IsFinite(y0) && double.IsFinite(x1) && double.IsFinite(y1);
            });
        }
        if (Polylines.Count >= 500)
        {
            PolyGrid = CadSpatialGrid.Build(gb, 64, Polylines.Count, (int i, out double x0, out double y0, out double x1, out double y1) =>
            {
                var pb = Polylines[i].Bounds;
                x0 = pb.MinX; y0 = pb.MinY; x1 = pb.MaxX; y1 = pb.MaxY;
                return pb.IsValid;
            });
        }
        if (Arcs.Count >= 500)
        {
            ArcGrid = CadSpatialGrid.Build(gb, 64, Arcs.Count, (int i, out double x0, out double y0, out double x1, out double y1) =>
            {
                var a = Arcs[i];
                x0 = a.Cx - a.Radius; y0 = a.Cy - a.Radius; x1 = a.Cx + a.Radius; y1 = a.Cy + a.Radius;
                return double.IsFinite(x0) && double.IsFinite(y0) && a.Radius >= 0;
            });
        }
        if (Texts.Count >= 400)
        {
            TextGrid = CadSpatialGrid.Build(gb, 48, Texts.Count, (int i, out double x0, out double y0, out double x1, out double y1) =>
            {
                var tb = Texts[i].Bounds;
                x0 = tb.MinX; y0 = tb.MinY; x1 = tb.MaxX; y1 = tb.MaxY;
                return tb.IsValid;
            });
        }
    }

    private static CadBounds ComputeRobustFocusBounds(CadBounds full, List<double> xs, List<double> ys)
    {
        if (!full.IsValid || xs.Count < 40) return full;

        xs.Sort();
        ys.Sort();
        int n = xs.Count;

        static (double Lo, double Hi) TightestWindow(List<double> sorted, double frac)
        {
            int m = sorted.Count;
            int w = Math.Clamp((int)(m * frac), 1, m - 1);
            double bestSpan = double.PositiveInfinity;
            int bestI = 0;
            for (int i = 0; i + w < m; i++)
            {
                double span = sorted[i + w] - sorted[i];
                if (span < bestSpan) { bestSpan = span; bestI = i; }
            }
            return (sorted[bestI], sorted[bestI + w]);
        }

        double x01 = xs[(int)(n * 0.005)];
        double x99 = xs[Math.Min(n - 1, (int)(n * 0.995))];
        double y01 = ys[(int)(n * 0.005)];
        double y99 = ys[Math.Min(n - 1, (int)(n * 0.995))];

        // Detect dense core window (92% / 85% of primitives) so distant geodetic/origin outliers never blank the viewport,
        // while protecting normal multi-sheet architectural layouts via a >=10x span-ratio & aspect-ratio guard.
        var (x85Lo, x85Hi) = TightestWindow(xs, 0.85);
        var (y85Lo, y85Hi) = TightestWindow(ys, 0.85);
        double core85W = Math.Max(100.0, x85Hi - x85Lo);
        double core85H = Math.Max(100.0, y85Hi - y85Lo);

        double baseXLo = x01, baseXHi = x99;
        bool baseXOut = full.Width > Math.Max(100.0, x99 - x01) * 2.2 && full.Width > 50000.0;
        double useXLo = baseXLo, useXHi = baseXHi;
        bool xOutlier = baseXOut;
        bool xCoreUsed = false;
        if (full.Width > core85W * 10.0 && full.Width > 100000.0 && (x99 - x01) > core85W * 8.0)
        {
            var (x92Lo, x92Hi) = TightestWindow(xs, 0.92);
            if ((x92Hi - x92Lo) <= core85W * 2.5) { useXLo = x92Lo; useXHi = x92Hi; }
            else { useXLo = x85Lo; useXHi = x85Hi; }
            xOutlier = true;
            xCoreUsed = true;
        }

        double baseYLo = y01, baseYHi = y99;
        bool baseYOut = full.Height > Math.Max(100.0, y99 - y01) * 2.2 && full.Height > 50000.0;
        double useYLo = baseYLo, useYHi = baseYHi;
        bool yOutlier = baseYOut;
        bool yCoreUsed = false;
        if (full.Height > core85H * 10.0 && full.Height > 100000.0 && (y99 - y01) > core85H * 8.0)
        {
            var (y92Lo, y92Hi) = TightestWindow(ys, 0.92);
            if ((y92Hi - y92Lo) <= core85H * 2.5) { useYLo = y92Lo; useYHi = y92Hi; }
            else { useYLo = y85Lo; useYHi = y85Hi; }
            yOutlier = true;
            yCoreUsed = true;
        }

        // Aspect-ratio guard: never let a dense single-sheet detail collapse one axis into a thin sliver
        // when the other axis spans a full multi-sheet drawing.
        if (xCoreUsed || yCoreUsed)
        {
            double candW = xOutlier ? Math.Max(100.0, useXHi - useXLo) : full.Width;
            double candH = yOutlier ? Math.Max(100.0, useYHi - useYLo) : full.Height;
            double candAspect = Math.Max(candW, candH) / Math.Max(1.0, Math.Min(candW, candH));
            double fullAspect = Math.Max(full.Width, full.Height) / Math.Max(1.0, Math.Min(full.Width, full.Height));
            if (candAspect > 8.0 && candAspect > fullAspect * 2.0)
            {
                useXLo = baseXLo; useXHi = baseXHi; xOutlier = baseXOut;
                useYLo = baseYLo; useYHi = baseYHi; yOutlier = baseYOut;
            }
        }

        if (!xOutlier && !yOutlier)
            return full;

        double padX = Math.Max(100.0, useXHi - useXLo) * 0.12;
        double padY = Math.Max(100.0, useYHi - useYLo) * 0.12;
        var fb = CadBounds.Empty;
        fb.Expand(xOutlier ? useXLo - padX : full.MinX, yOutlier ? useYLo - padY : full.MinY);
        fb.Expand(xOutlier ? useXHi + padX : full.MaxX, yOutlier ? useYHi + padY : full.MaxY);
        return fb.IsValid ? fb : full;
    }
}

/// <summary>
/// Compact flat CSR 2D uniform grid for fast frustum culling, hit-testing, and endpoint snapping.
/// Zero heap allocation per query when paired with a caller-owned stamp array.
/// </summary>
public sealed class CadSpatialGrid
{
    public delegate bool BoundsProvider(int index, out double minX, out double minY, out double maxX, out double maxY);

    public readonly int GridDim;
    public readonly double MinX, MinY, InvCellW, InvCellH;
    public readonly int[] CellOffsets;
    public readonly int[] CellItems;
    public readonly int[] OverflowItems;
    public readonly int ItemCount;

    internal CadSpatialGrid(int dim, double minX, double minY, double invW, double invH, int[] offsets, int[] items, int[] overflow, int itemCount)
    {
        GridDim = dim;
        MinX = minX;
        MinY = minY;
        InvCellW = invW;
        InvCellH = invH;
        CellOffsets = offsets;
        CellItems = items;
        OverflowItems = overflow;
        ItemCount = itemCount;
    }

    public static CadSpatialGrid Build(CadBounds bounds, int dim, int count, BoundsProvider getBounds)
    {
        double w = Math.Max(bounds.Width, 1.0);
        double h = Math.Max(bounds.Height, 1.0);
        double minX = bounds.MinX - w * 0.01;
        double minY = bounds.MinY - h * 0.01;
        double invW = dim / (w * 1.02);
        double invH = dim / (h * 1.02);

        int totalCells = dim * dim;
        var counts = new int[totalCells];
        var overflow = new List<int>(Math.Min(1024, count / 16 + 16));
        const int maxCellsPerItem = 12;

        // Pass 1: count entries per cell
        for (int i = 0; i < count; i++)
        {
            if (!getBounds(i, out double x0, out double y0, out double x1, out double y1)) continue;
            int cx0 = (int)Math.Floor((x0 - minX) * invW);
            int cy0 = (int)Math.Floor((y0 - minY) * invH);
            int cx1 = (int)Math.Floor((x1 - minX) * invW);
            int cy1 = (int)Math.Floor((y1 - minY) * invH);

            // Any item wholly OR partially outside the grid goes into OverflowItems so queries outside grid bounds NEVER miss it!
            if (cx0 < 0 || cy0 < 0 || cx1 >= dim || cy1 >= dim)
            {
                overflow.Add(i);
                continue;
            }

            int span = (cx1 - cx0 + 1) * (cy1 - cy0 + 1);
            if (span > maxCellsPerItem)
            {
                overflow.Add(i);
                continue;
            }
            for (int cy = cy0; cy <= cy1; cy++)
            {
                int row = cy * dim;
                for (int cx = cx0; cx <= cx1; cx++)
                    counts[row + cx]++;
            }
        }

        // Prefix sum
        var offsets = new int[totalCells + 1];
        int sum = 0;
        for (int c = 0; c < totalCells; c++)
        {
            offsets[c] = sum;
            sum += counts[c];
        }
        offsets[totalCells] = sum;

        var items = new int[sum];
        var cursor = (int[])offsets.Clone();

        // Pass 2: fill CSR item indices
        for (int i = 0; i < count; i++)
        {
            if (!getBounds(i, out double x0, out double y0, out double x1, out double y1)) continue;
            int cx0 = (int)Math.Floor((x0 - minX) * invW);
            int cy0 = (int)Math.Floor((y0 - minY) * invH);
            int cx1 = (int)Math.Floor((x1 - minX) * invW);
            int cy1 = (int)Math.Floor((y1 - minY) * invH);

            if (cx0 < 0 || cy0 < 0 || cx1 >= dim || cy1 >= dim) continue;

            int span = (cx1 - cx0 + 1) * (cy1 - cy0 + 1);
            if (span > maxCellsPerItem) continue;

            for (int cy = cy0; cy <= cy1; cy++)
            {
                int row = cy * dim;
                for (int cx = cx0; cx <= cx1; cx++)
                    items[cursor[row + cx]++] = i;
            }
        }

        return new CadSpatialGrid(dim, minX, minY, invW, invH, offsets, items, overflow.ToArray(), count);
    }

    public bool TryGetCellRange(double qMinX, double qMinY, double qMaxX, double qMaxY, out int cx0, out int cy0, out int cx1, out int cy1, out double coverageFraction)
    {
        cx0 = (int)Math.Floor((qMinX - MinX) * InvCellW);
        cy0 = (int)Math.Floor((qMinY - MinY) * InvCellH);
        cx1 = (int)Math.Floor((qMaxX - MinX) * InvCellW);
        cy1 = (int)Math.Floor((qMaxY - MinY) * InvCellH);

        if (cx1 < 0 || cy1 < 0 || cx0 >= GridDim || cy0 >= GridDim)
        {
            cx0 = cy0 = 0; cx1 = cy1 = -1;
            coverageFraction = 0;
            return false;
        }
        if (cx0 < 0) cx0 = 0;
        if (cy0 < 0) cy0 = 0;
        if (cx1 >= GridDim) cx1 = GridDim - 1;
        if (cy1 >= GridDim) cy1 = GridDim - 1;

        coverageFraction = ((double)(cx1 - cx0 + 1) * (cy1 - cy0 + 1)) / (GridDim * GridDim);
        return true;
    }
}

/// <summary>
/// Loaded CAD document containing all layouts, shared layer table, and diagnostic report.
/// </summary>
public sealed class CadSceneDocument
{
    public required CadLoadReport Report { get; init; }
    /// <summary>Source AutoCAD INSUNITS enum value (e.g. 4 = Millimeters, 6 = Meters, 0 = Unitless).</summary>
    public int InsUnitsCode { get; set; }
    public List<CadLayerInfo> Layers { get; } = new();
    public Dictionary<string, int> LayerMap { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<CadLayoutScene> Layouts { get; } = new();

    public int GetOrAddLayer(string? name, CadColor defaultColor, bool isVisible = true, bool isFrozen = false)
    {
        string key = string.IsNullOrWhiteSpace(name) ? "0" : name.Trim();
        if (LayerMap.TryGetValue(key, out int idx))
            return idx;
        idx = Layers.Count;
        Layers.Add(new CadLayerInfo
        {
            Index = idx,
            Name = key,
            Color = defaultColor,
            IsVisible = isVisible && !isFrozen,
            IsFrozen = isFrozen
        });
        LayerMap[key] = idx;
        return idx;
    }
}
