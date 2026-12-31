using System;
using System.Collections.Generic;
using System.IO;
using ArchNativeViewer.Core.Models;
using SkiaSharp;

namespace ArchNativeViewer.Core.Rendering;

/// <summary>
/// Viewport camera using double-precision world coordinates to eliminate float jitter on large architectural coordinates.
/// </summary>
public sealed class CadCamera
{
    public double CenterX { get; set; }
    public double CenterY { get; set; }
    /// <summary>Screen pixels per world unit (mm).</summary>
    public double Scale { get; set; } = 0.05;

    public CadCamera Clone() => new() { CenterX = CenterX, CenterY = CenterY, Scale = Scale };

    public void WorldToScreen(double wx, double wy, float viewWidth, float viewHeight, out float sx, out float sy)
    {
        sx = (float)((wx - CenterX) * Scale + viewWidth * 0.5);
        sy = (float)(viewHeight * 0.5 - (wy - CenterY) * Scale); // CAD Y-up -> Screen Y-down
    }

    public void ScreenToWorld(float sx, float sy, float viewWidth, float viewHeight, out double wx, out double wy)
    {
        wx = CenterX + (sx - viewWidth * 0.5) / Scale;
        wy = CenterY + (viewHeight * 0.5 - sy) / Scale;
    }

    public void ZoomExtents(CadBounds bounds, float viewWidth, float viewHeight, double margin = 0.92)
    {
        if (!bounds.IsValid || viewWidth <= 10 || viewHeight <= 10) return;
        CenterX = bounds.CenterX;
        CenterY = bounds.CenterY;
        double bw = Math.Max(bounds.Width, 1.0);
        double bh = Math.Max(bounds.Height, 1.0);
        Scale = Math.Min((viewWidth * margin) / bw, (viewHeight * margin) / bh);
        Scale = Math.Clamp(Scale, 1e-6, 1e4);
    }

    public void ZoomAt(float sx, float sy, float viewWidth, float viewHeight, double factor)
    {
        ScreenToWorld(sx, sy, viewWidth, viewHeight, out double wxBefore, out double wyBefore);
        Scale = Math.Clamp(Scale * factor, 1e-6, 1e4);
        ScreenToWorld(sx, sy, viewWidth, viewHeight, out double wxAfter, out double wyAfter);
        CenterX += wxBefore - wxAfter;
        CenterY += wyBefore - wyAfter;
    }
}

public sealed class CadRenderOptions
{
    public bool DarkTheme { get; set; } = true;
    public bool ShowGrid { get; set; } = false;
    public bool ShowLineWeights { get; set; } = true;
    public int SelectedEntityId { get; set; } = -1;
    public int HoveredEntityId { get; set; } = -1;
    public List<(double X, double Y)> MeasurePoints { get; } = new();
    public (double X, double Y)? MeasurePreviewPoint { get; set; }
    public bool MeasureAreaMode { get; set; }
    public (double X, double Y)? SnapPoint { get; set; }
    public (double X1, double Y1, double X2, double Y2)? ZoomBoxWorld { get; set; }
}

/// <summary>
/// High-performance SkiaSharp CAD vector renderer with CSR 2D spatial grid culling,
/// style-batched DrawPoints/SKPath rendering, zoom-aware LWDISPLAY, PaperSpace viewports,
/// fast spatial HitTest/OSNAP, and crisp PNG export.
/// </summary>
public sealed class CadSceneRenderer : IDisposable
{
    private readonly SKTypeface _chineseTypeface;
    private readonly SKPathEffect _dashEffect = SKPathEffect.CreateDash(new[] { 8f, 5f }, 0);
    private readonly SKPathEffect _dashDotEffect = SKPathEffect.CreateDash(new[] { 12f, 4f, 2f, 4f }, 0);
    private readonly SKPathEffect _centerEffect = SKPathEffect.CreateDash(new[] { 16f, 4f, 3f, 4f }, 0);
    private readonly SKPathEffect _dotEffect = SKPathEffect.CreateDash(new[] { 2f, 4f }, 0);
    private readonly SKPathEffect _hiddenEffect = SKPathEffect.CreateDash(new[] { 5f, 3f }, 0);

    // Reusable zero-GC render scratch buffers (single-threaded UI/export usage)
    private uint[] _stampBuf = Array.Empty<uint>();
    private uint _stampGen = 1;
    private readonly Dictionary<ulong, SKPath> _pathBatches = new(64);
    private readonly List<SKPath> _pathBatchPool = new(64);
    private readonly SKPath _hatchLinePath = new();

    public CadSceneRenderer()
    {
        _chineseTypeface = ResolveChineseTypeface();
    }

    private static SKTypeface ResolveChineseTypeface()
    {
        string[] preferred = { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "SimSun", "Noto Sans CJK SC" };
        foreach (string name in preferred)
        {
            var tf = SKTypeface.FromFamilyName(name);
            if (tf != null && tf.FamilyName.Contains(name.Split(' ')[0], StringComparison.OrdinalIgnoreCase))
                return tf;
        }
        return SKFontManager.Default.MatchCharacter('建') ?? SKTypeface.Default;
    }

    private uint NextStamp(int requiredSize)
    {
        if (_stampBuf.Length < requiredSize)
            _stampBuf = new uint[Math.Max(requiredSize, _stampBuf.Length * 2)];
        _stampGen++;
        if (_stampGen == 0)
        {
            Array.Clear(_stampBuf);
            _stampGen = 1;
        }
        return _stampGen;
    }

    public void Render(SKCanvas canvas, int width, int height, CadSceneDocument doc, CadLayoutScene scene, CadCamera cam, CadRenderOptions opt)
    {
        RenderBase(canvas, width, height, doc, scene, cam, opt);
        RenderOverlaysOnly(canvas, width, height, cam, opt);
    }

    /// <summary>
    /// Renders the cacheable CAD vector scene (background, grid, PaperSpace viewports, all primitives, selection glow).
    /// </summary>
    public void RenderBase(SKCanvas canvas, int width, int height, CadSceneDocument doc, CadLayoutScene scene, CadCamera cam, CadRenderOptions opt)
    {
        uint bgColor = opt.DarkTheme ? 0xFF14181Fu : 0xFFF8F9FBu;
        canvas.Clear(new SKColor(bgColor));

        if (width <= 2 || height <= 2) return;

        cam.ScreenToWorld(0, height, width, height, out double minX, out double minY);
        cam.ScreenToWorld(width, 0, width, height, out double maxX, out double maxY);

        if (opt.ShowGrid)
            DrawGrid(canvas, width, height, cam, minX, minY, maxX, maxY, opt.DarkTheme);

        int layerCount = doc.Layers.Count;
        bool[] layerVis = new bool[layerCount];
        for (int i = 0; i < layerCount; i++) layerVis[i] = doc.Layers[i].IsVisible;

        using var strokePaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeCap = SKStrokeCap.Butt,
            StrokeJoin = SKStrokeJoin.Miter
        };
        using var fillPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill
        };
        using var textPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill
        };
        using var textFont = new SKFont(_chineseTypeface, 12f)
        {
            Subpixel = true,
            Edging = SKFontEdging.Antialias
        };
        using var path = new SKPath();
        using var vpClipPath = new SKPath();

        // 0. PaperSpace Viewports: render ModelSpace clipped & projected inside each active Layout Viewport!
        if (scene.Viewports.Count > 0 && doc.Layouts.Count > 0)
        {
            var modelScene = doc.Layouts[0];
            var vpOpt = new CadRenderOptions
            {
                DarkTheme = opt.DarkTheme,
                ShowLineWeights = opt.ShowLineWeights,
                SelectedEntityId = -1,
                HoveredEntityId = -1
            };

            for (int vi = 0; vi < scene.Viewports.Count; vi++)
            {
                var vp = scene.Viewports[vi];
                if (vp.PaperWidth <= 1e-4 || vp.PaperHeight <= 1e-4 || vp.ModelViewHeight <= 1e-4) continue;

                double vpMinX = vp.PaperCenterX - vp.PaperWidth * 0.5;
                double vpMaxX = vp.PaperCenterX + vp.PaperWidth * 0.5;
                double vpMinY = vp.PaperCenterY - vp.PaperHeight * 0.5;
                double vpMaxY = vp.PaperCenterY + vp.PaperHeight * 0.5;
                if (vpMaxX < minX || vpMinX > maxX || vpMaxY < minY || vpMinY > maxY) continue;

                cam.WorldToScreen(vpMinX, vpMaxY, width, height, out float sx1, out float sy1);
                cam.WorldToScreen(vpMaxX, vpMinY, width, height, out float sx2, out float sy2);
                cam.WorldToScreen(vp.PaperCenterX, vp.PaperCenterY, width, height, out float vScx, out float vScy);
                var vpRect = new SKRect(Math.Min(sx1, sx2), Math.Min(sy1, sy2), Math.Max(sx1, sx2), Math.Max(sy1, sy2));
                if (vpRect.Width < 1.5f || vpRect.Height < 1.5f) continue;

                bool[] vpLayerVis = layerVis;
                if (vp.FrozenLayerIndices != null && vp.FrozenLayerIndices.Count > 0)
                {
                    vpLayerVis = (bool[])layerVis.Clone();
                    foreach (int fi in vp.FrozenLayerIndices)
                        if ((uint)fi < (uint)layerCount) vpLayerVis[fi] = false;
                }

                double vpScale = vp.PaperHeight / vp.ModelViewHeight;
                double effModelScale = cam.Scale * vpScale;

                double mHalfH = vp.ModelViewHeight * 0.55;
                double mHalfW = mHalfH * (vp.PaperWidth / vp.PaperHeight);
                if (Math.Abs(vp.TwistAngleRad) > 1e-4)
                {
                    double diag = double.Hypot(mHalfW, mHalfH);
                    mHalfW = diag; mHalfH = diag;
                }

                canvas.Save();
                bool hasPolyClip = vp.ClipXs != null && vp.ClipYs != null && vp.ClipXs.Length >= 3;
                if (hasPolyClip)
                {
                    vpClipPath.Rewind();
                    cam.WorldToScreen(vp.ClipXs![0], vp.ClipYs![0], width, height, out float c0x, out float c0y);
                    vpClipPath.MoveTo(c0x, c0y);
                    for (int k = 1; k < vp.ClipXs.Length; k++)
                    {
                        cam.WorldToScreen(vp.ClipXs[k], vp.ClipYs[k], width, height, out float ckx, out float cky);
                        vpClipPath.LineTo(ckx, cky);
                    }
                    vpClipPath.Close();
                    canvas.ClipPath(vpClipPath, SKClipOperation.Intersect, antialias: true);
                }
                else
                {
                    canvas.ClipRect(vpRect);
                }

                canvas.Translate(vScx - width * 0.5f, vScy - height * 0.5f);
                if (Math.Abs(vp.TwistAngleRad) > 1e-4)
                    canvas.RotateDegrees(-(float)(vp.TwistAngleRad * 180.0 / Math.PI), width * 0.5f, height * 0.5f);

                var modelCam = new CadCamera
                {
                    CenterX = vp.ModelCenterX,
                    CenterY = vp.ModelCenterY,
                    Scale = effModelScale
                };
                RenderPrimitives(
                    canvas, width, height, modelScene, modelCam, vpOpt, bgColor,
                    vp.ModelCenterX - mHalfW, vp.ModelCenterY - mHalfH,
                    vp.ModelCenterX + mHalfW, vp.ModelCenterY + mHalfH,
                    vpLayerVis, strokePaint, fillPaint, textPaint, textFont, path);

                canvas.Restore();

                if ((uint)vp.LayerIndex >= (uint)layerCount || layerVis[vp.LayerIndex])
                {
                    strokePaint.PathEffect = null;
                    strokePaint.Color = new SKColor(vp.BorderColor.Resolve(opt.DarkTheme));
                    strokePaint.StrokeWidth = 1.0f;
                    if (hasPolyClip)
                        canvas.DrawPath(vpClipPath, strokePaint);
                    else
                        canvas.DrawRect(vpRect, strokePaint);
                }
            }
        }

        // Render active layout's own primitives
        RenderPrimitives(canvas, width, height, scene, cam, opt, bgColor, minX, minY, maxX, maxY, layerVis, strokePaint, fillPaint, textPaint, textFont, path);

        // Selected entity bounding box glow
        if (opt.SelectedEntityId > 0 && scene.Entities.TryGetValue(opt.SelectedEntityId, out var selMeta) && selMeta.Bounds.IsValid)
        {
            cam.WorldToScreen(selMeta.Bounds.MinX, selMeta.Bounds.MaxY, width, height, out float bx1, out float by1);
            cam.WorldToScreen(selMeta.Bounds.MaxX, selMeta.Bounds.MinY, width, height, out float bx2, out float by2);
            using var boxPaint = new SKPaint
            {
                Color = new SKColor(0xAA00E5FF),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.5f,
                PathEffect = _dashEffect,
                IsAntialias = true
            };
            canvas.DrawRect(new SKRect(bx1 - 4, by1 - 4, bx2 + 4, by2 + 4), boxPaint);
        }
    }

    /// <summary>
    /// Renders lightweight live interactive overlays (OSNAP marker, measurement lines/badge, zoom box).
    /// </summary>
    public void RenderOverlaysOnly(SKCanvas canvas, int width, int height, CadCamera cam, CadRenderOptions opt)
    {
        if (opt.SnapPoint == null && opt.MeasurePoints.Count == 0 && opt.ZoomBoxWorld == null) return;
        using var textPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        using var textFont = new SKFont(_chineseTypeface, 13f) { Subpixel = true, Edging = SKFontEdging.Antialias };
        DrawOverlays(canvas, width, height, cam, opt, textFont, textPaint);
    }

    private void RenderPrimitives(
        SKCanvas canvas, int width, int height,
        CadLayoutScene scene, CadCamera cam, CadRenderOptions opt, uint bgColor,
        double minX, double minY, double maxX, double maxY,
        bool[] layerVis,
        SKPaint strokePaint, SKPaint fillPaint, SKPaint textPaint, SKFont textFont, SKPath scratchPath)
    {
        if (!scene.HasMasks)
        {
            RenderPrimitivesRange(canvas, width, height, scene, cam, opt, bgColor, minX, minY, maxX, maxY,
                layerVis, strokePaint, fillPaint, textPaint, textFont, scratchPath, int.MinValue, int.MaxValue);
            return;
        }

        // Collect visible WIPEOUT masks in draw order so primitives before each mask are cleanly obscured
        // while primitives drawn after each mask remain sharp on top!
        int layerCount = layerVis.Length;
        double scale = cam.Scale, cx = cam.CenterX, cy = cam.CenterY;
        float halfW = width * 0.5f, halfH = height * 0.5f;
        List<CadPolylineItem>? visibleMasks = null;
        for (int i = 0; i < scene.Polylines.Count; i++)
        {
            var pl = scene.Polylines[i];
            if (!pl.IsMask) continue;
            if ((uint)pl.LayerIndex < (uint)layerCount && !layerVis[pl.LayerIndex]) continue;
            if (!pl.Bounds.Intersects(minX, minY, maxX, maxY)) continue;
            if (pl.Bounds.Width * scale < 3.0 && pl.Bounds.Height * scale < 3.0) continue;
            visibleMasks ??= new List<CadPolylineItem>(8);
            visibleMasks.Add(pl);
        }

        if (visibleMasks == null || visibleMasks.Count == 0)
        {
            RenderPrimitivesRange(canvas, width, height, scene, cam, opt, bgColor, minX, minY, maxX, maxY,
                layerVis, strokePaint, fillPaint, textPaint, textFont, scratchPath, int.MinValue, int.MaxValue);
            return;
        }

        visibleMasks.Sort((a, b) => a.DrawOrder.CompareTo(b.DrawOrder));

        int prevOrder = int.MinValue;
        for (int mi = 0; mi < visibleMasks.Count; mi++)
        {
            var mask = visibleMasks[mi];
            int maskOrd = mask.DrawOrder;
            if (maskOrd > prevOrder)
            {
                RenderPrimitivesRange(canvas, width, height, scene, cam, opt, bgColor, minX, minY, maxX, maxY,
                    layerVis, strokePaint, fillPaint, textPaint, textFont, scratchPath, prevOrder, maskOrd);
            }
            if (mask.Xs.Length >= 3)
            {
                scratchPath.Rewind();
                scratchPath.FillType = SKPathFillType.Winding;
                scratchPath.MoveTo((float)((mask.Xs[0] - cx) * scale + halfW), (float)(halfH - (mask.Ys[0] - cy) * scale));
                for (int k = 1; k < mask.Xs.Length; k++)
                    scratchPath.LineTo((float)((mask.Xs[k] - cx) * scale + halfW), (float)(halfH - (mask.Ys[k] - cy) * scale));
                scratchPath.Close();
                fillPaint.Color = new SKColor(bgColor);
                canvas.DrawPath(scratchPath, fillPaint);
            }
            prevOrder = maskOrd;
        }
        RenderPrimitivesRange(canvas, width, height, scene, cam, opt, bgColor, minX, minY, maxX, maxY,
            layerVis, strokePaint, fillPaint, textPaint, textFont, scratchPath, prevOrder, int.MaxValue);
    }

    private void RenderPrimitivesRange(
        SKCanvas canvas, int width, int height,
        CadLayoutScene scene, CadCamera cam, CadRenderOptions opt, uint bgColor,
        double minX, double minY, double maxX, double maxY,
        bool[] layerVis,
        SKPaint strokePaint, SKPaint fillPaint, SKPaint textPaint, SKFont textFont, SKPath scratchPath,
        int orderMinInclusive, int orderMaxExclusive)
    {
        bool filterOrder = orderMinInclusive != int.MinValue || orderMaxExclusive != int.MaxValue;
        int layerCount = layerVis.Length;
        double scale = cam.Scale;
        double cx = cam.CenterX;
        double cy = cam.CenterY;
        float halfW = width * 0.5f;
        float halfH = height * 0.5f;
        bool dark = opt.DarkTheme;
        bool showLw = opt.ShowLineWeights;
        int selId = opt.SelectedEntityId;
        int hovId = opt.HoveredEntityId;

        // Smooth zoom attenuation for LWDISPLAY: prevents dense site-plan views from turning muddy while preserving crisp bold hierarchy when zoomed in
        float lwZoomBoost = showLw ? (float)Math.Clamp((scale - 0.0018) / 0.012, 0.0, 1.0) : 0f;

        // Helper: compute quantized stroke width bucket (0..31 -> 1.0px + bucket * 0.25px)
        float ComputeStrokeWidth(float lw)
        {
            if (!showLw || lwZoomBoost <= 0.02f) return 1.0f;
            float fullPx = lw <= 0.26f
                ? Math.Clamp(lw * 4.2f, 0.95f, 1.20f)
                : Math.Clamp(1.05f + (lw - 0.25f) * 4.1f, 1.35f, 7.5f);
            return 1.0f + (fullPx - 1.0f) * lwZoomBoost;
        }

        static ulong PackStyleKey(uint argb, float strokePx, CadLineStyle style)
        {
            uint wBucket = (uint)Math.Clamp((int)Math.Round(strokePx * 4.0f), 1, 255);
            return ((ulong)argb << 16) | ((ulong)wBucket << 4) | (ulong)style;
        }

        SKPath GetPathBatch(ulong key)
        {
            if (!_pathBatches.TryGetValue(key, out var p))
            {
                if (_pathBatchPool.Count > 0)
                {
                    p = _pathBatchPool[^1];
                    _pathBatchPool.RemoveAt(_pathBatchPool.Count - 1);
                    p.Rewind();
                }
                else
                {
                    p = new SKPath();
                }
                _pathBatches[key] = p;
            }
            return p;
        }

        void FlushAndRecycleBatches()
        {
            // Flush all batched lines, polylines, circles & arcs in ~40-60 Skia draw calls!
            foreach (var kv in _pathBatches)
            {
                var bp = kv.Value;
                if (!bp.IsEmpty)
                {
                    ApplyPackedStyle(strokePaint, kv.Key);
                    canvas.DrawPath(bp, strokePaint);
                }
                bp.Rewind();
                _pathBatchPool.Add(bp);
            }
            _pathBatches.Clear();
        }

        // When DrawOrder slicing is active on monotonic lists, binary-search exact [start..end) index slices so N masks still do O(total) work instead of O(N*total)!
        bool useSlice = filterOrder && scene.IsDrawOrderMonotonic;
        int pStart = 0, pEnd = scene.Polylines.Count;
        int lStart = 0, lEnd = scene.Lines.Count;
        int aStart = 0, aEnd = scene.Arcs.Count;
        int tStart = 0, tEnd = scene.Texts.Count;
        if (useSlice)
        {
            FindOrderSlice(scene.Polylines.Count, i => scene.Polylines[i].DrawOrder, orderMinInclusive, orderMaxExclusive, out pStart, out pEnd);
            FindOrderSlice(scene.Lines.Count, i => scene.Lines[i].DrawOrder, orderMinInclusive, orderMaxExclusive, out lStart, out lEnd);
            FindOrderSlice(scene.Arcs.Count, i => scene.Arcs[i].DrawOrder, orderMinInclusive, orderMaxExclusive, out aStart, out aEnd);
            FindOrderSlice(scene.Texts.Count, i => scene.Texts[i].DrawOrder, orderMinInclusive, orderMaxExclusive, out tStart, out tEnd);
            if (pStart >= pEnd && lStart >= lEnd && aStart >= aEnd && tStart >= tEnd) return;
        }

        // Determine whether spatial grid culling pays off (< 55% grid coverage = zoomed in or PaperSpace viewport)
        bool UseGrid(CadSpatialGrid? g, int sliceCount, out int cx0, out int cy0, out int cx1, out int cy1)
        {
            cx0 = cy0 = 0; cx1 = cy1 = -1;
            if (g == null || sliceCount <= 128) return false;
            if (!g.TryGetCellRange(minX, minY, maxX, maxY, out cx0, out cy0, out cx1, out cy1, out double cov))
                return true; // completely outside grid -> only visit overflow!
            return cov < 0.55;
        }

        // 1. Filled polylines: draw SOLID fills first, then clipped patterned HATCH lines on top so solid background fills never hide pattern hatches!
        List<int>? patternHatches = null;

        void ProcessPolyFill(int idx)
        {
            var pl = scene.Polylines[idx];
            if (!pl.IsFilled || pl.IsMask) return;
            if (filterOrder && (pl.DrawOrder < orderMinInclusive || pl.DrawOrder >= orderMaxExclusive)) return;
            if ((uint)pl.LayerIndex < (uint)layerCount && !layerVis[pl.LayerIndex]) return;
            if (!pl.Bounds.Intersects(minX, minY, maxX, maxY)) return;
            if (pl.Bounds.Width * scale < 0.65 && pl.Bounds.Height * scale < 0.65) return;

            int n = pl.Xs.Length;
            if (n < 3) return;

            if (pl.HatchPatternLines != null && pl.HatchPatternLines.Length > 0)
            {
                patternHatches ??= new List<int>(32);
                patternHatches.Add(idx);
                return;
            }

            if (pl.FillAlpha == 0) return;

            BuildCompoundPolyPath(scratchPath, pl, cx, cy, scale, halfW, halfH);
            uint resolved = pl.EntityId == selId ? 0xFF00E5FFu : (pl.EntityId == hovId ? 0xFFFFB703u : pl.FillColor.Resolve(dark));
            fillPaint.Color = new SKColor((resolved & 0x00FFFFFFu) | ((uint)pl.FillAlpha << 24));
            canvas.DrawPath(scratchPath, fillPaint);
        }

        if (pStart < pEnd)
        {
            if (UseGrid(scene.PolyGrid, pEnd - pStart, out int pcx0, out int pcy0, out int pcx1, out int pcy1))
            {
                var g = scene.PolyGrid!;
                uint st = NextStamp(scene.Polylines.Count);
                for (int gy = pcy0; gy <= pcy1; gy++)
                {
                    int row = gy * g.GridDim;
                    for (int gx = pcx0; gx <= pcx1; gx++)
                    {
                        int start = g.CellOffsets[row + gx], end = g.CellOffsets[row + gx + 1];
                        for (int k = start; k < end; k++)
                        {
                            int idx = g.CellItems[k];
                            if (_stampBuf[idx] != st) { _stampBuf[idx] = st; ProcessPolyFill(idx); }
                        }
                    }
                }
                foreach (int idx in g.OverflowItems)
                    if (_stampBuf[idx] != st) { _stampBuf[idx] = st; ProcessPolyFill(idx); }
            }
            else
            {
                for (int i = pStart; i < pEnd; i++) ProcessPolyFill(i);
            }
        }

        // 1b. Clipped AutoCAD patterned HATCH lines (ANSI31, ANSI33, ANSI36, ANSI37, CROSS, AR-CONC, 混凝土, GRASS, etc.)
        if (patternHatches != null)
        {
            for (int pi = 0; pi < patternHatches.Count; pi++)
            {
                DrawPatternedHatch(
                    canvas, scene.Polylines[patternHatches[pi]],
                    minX, minY, maxX, maxY, cx, cy, scale, halfW, halfH,
                    dark, selId, hovId, fillPaint, strokePaint, scratchPath, _hatchLinePath);
            }
        }

        // 2. Lines (spatial-culled + style-batched into DrawPoints!)
        void ProcessLine(int idx)
        {
            var l = scene.Lines[idx];
            if (filterOrder && (l.DrawOrder < orderMinInclusive || l.DrawOrder >= orderMaxExclusive)) return;
            if ((uint)l.LayerIndex < (uint)layerCount && !layerVis[l.LayerIndex]) return;

            double lxMin = l.X1 < l.X2 ? l.X1 : l.X2;
            double lxMax = l.X1 > l.X2 ? l.X1 : l.X2;
            if (lxMax < minX || lxMin > maxX) return;
            double lyMin = l.Y1 < l.Y2 ? l.Y1 : l.Y2;
            double lyMax = l.Y1 > l.Y2 ? l.Y1 : l.Y2;
            if (lyMax < minY || lyMin > maxY) return;

            float sx1 = (float)((l.X1 - cx) * scale + halfW);
            float sy1 = (float)(halfH - (l.Y1 - cy) * scale);
            float sx2 = (float)((l.X2 - cx) * scale + halfW);
            float sy2 = (float)(halfH - (l.Y2 - cy) * scale);

            if (Math.Abs(sx2 - sx1) < 0.30f && Math.Abs(sy2 - sy1) < 0.30f) return;

            ulong key;
            if (l.EntityId == selId)
                key = PackStyleKey(0xFF00E5FFu, 2.5f, CadLineStyle.Solid);
            else if (l.EntityId == hovId)
                key = PackStyleKey(0xFFFFB703u, 2.0f, CadLineStyle.Solid);
            else
                key = PackStyleKey(l.Color.Resolve(dark), ComputeStrokeWidth(l.LineWeight), l.LineStyle);

            var bp = GetPathBatch(key);
            bp.MoveTo(sx1, sy1);
            bp.LineTo(sx2, sy2);
        }

        if (lStart < lEnd)
        {
            if (UseGrid(scene.LineGrid, lEnd - lStart, out int lcx0, out int lcy0, out int lcx1, out int lcy1))
            {
                var g = scene.LineGrid!;
                uint st = NextStamp(scene.Lines.Count);
                for (int gy = lcy0; gy <= lcy1; gy++)
                {
                    int row = gy * g.GridDim;
                    for (int gx = lcx0; gx <= lcx1; gx++)
                    {
                        int start = g.CellOffsets[row + gx], end = g.CellOffsets[row + gx + 1];
                        for (int k = start; k < end; k++)
                        {
                            int idx = g.CellItems[k];
                            if (_stampBuf[idx] != st) { _stampBuf[idx] = st; ProcessLine(idx); }
                        }
                    }
                }
                foreach (int idx in g.OverflowItems)
                    if (_stampBuf[idx] != st) { _stampBuf[idx] = st; ProcessLine(idx); }
            }
            else
            {
                for (int i = lStart; i < lEnd; i++) ProcessLine(i);
            }
        }

        // 3. Polyline strokes (batched by style; true WorldWidth polylines rendered with exact world miter width!)
        List<int>? widePolys = null;

        void ProcessPolyStroke(int idx)
        {
            var pl = scene.Polylines[idx];
            if (pl.IsMask || pl.NoStroke) return;
            if (filterOrder && (pl.DrawOrder < orderMinInclusive || pl.DrawOrder >= orderMaxExclusive)) return;
            if ((uint)pl.LayerIndex < (uint)layerCount && !layerVis[pl.LayerIndex]) return;
            if (!pl.Bounds.Intersects(minX, minY, maxX, maxY)) return;
            if (pl.WorldWidth <= 0 && pl.Bounds.Width * scale < 0.40 && pl.Bounds.Height * scale < 0.40) return;

            int n = pl.Xs.Length;
            if (n < 2) return;

            bool isSel = pl.EntityId == selId;
            bool isHov = pl.EntityId == hovId;

            if (pl.WorldWidth > 0 && !isSel && !isHov)
            {
                float worldPx = (float)(pl.WorldWidth * scale);
                if (worldPx > 1.35f)
                {
                    widePolys ??= new List<int>(64);
                    widePolys.Add(idx);
                    return;
                }
            }

            ulong key = isSel
                ? PackStyleKey(0xFF00E5FFu, 2.5f, CadLineStyle.Solid)
                : isHov
                    ? PackStyleKey(0xFFFFB703u, 2.0f, CadLineStyle.Solid)
                    : PackStyleKey(pl.StrokeColor.Resolve(dark), ComputeStrokeWidth(pl.LineWeight), pl.LineStyle);

            var bp = GetPathBatch(key);
            double[] pxs = pl.Xs, pys = pl.Ys;
            float x0 = (float)((pxs[0] - cx) * scale + halfW);
            float y0 = (float)(halfH - (pys[0] - cy) * scale);
            bp.MoveTo(x0, y0);

            // Fast screen-space stride + decimation for dense splines/contours when zoomed out (exact 1:1 when zoomed in!)
            float lastX = x0, lastY = y0;
            bool decimate = n > 12;
            float minPxDelta = n > 64 ? 1.15f : 0.70f;
            int step = n > 40 ? Math.Max(1, (int)(n / Math.Max(16.0, (pl.Bounds.Width + pl.Bounds.Height) * scale * 1.15))) : 1;
            for (int k = step; k < n; k += step)
            {
                float xk = (float)((pxs[k] - cx) * scale + halfW);
                float yk = (float)(halfH - (pys[k] - cy) * scale);
                if (decimate && k < n - 1 && Math.Abs(xk - lastX) < minPxDelta && Math.Abs(yk - lastY) < minPxDelta)
                    continue;
                bp.LineTo(xk, yk);
                lastX = xk; lastY = yk;
            }
            if (step > 1 && (n - 1) % step != 0)
                bp.LineTo((float)((pxs[n - 1] - cx) * scale + halfW), (float)(halfH - (pys[n - 1] - cy) * scale));
            if (pl.IsClosed) bp.Close();
            if (pl.SubContourXs != null && pl.SubContourYs != null)
            {
                for (int si = 0; si < pl.SubContourXs.Length; si++)
                {
                    var sxs = pl.SubContourXs[si];
                    var sys = pl.SubContourYs[si];
                    if (sxs.Length < 2) continue;
                    bp.MoveTo((float)((sxs[0] - cx) * scale + halfW), (float)(halfH - (sys[0] - cy) * scale));
                    for (int k = 1; k < sxs.Length; k++)
                        bp.LineTo((float)((sxs[k] - cx) * scale + halfW), (float)(halfH - (sys[k] - cy) * scale));
                    if (pl.IsClosed) bp.Close();
                }
            }
        }

        if (pStart < pEnd)
        {
            if (UseGrid(scene.PolyGrid, pEnd - pStart, out int spcx0, out int spcy0, out int spcx1, out int spcy1))
            {
                var g = scene.PolyGrid!;
                uint st = NextStamp(scene.Polylines.Count);
                for (int gy = spcy0; gy <= spcy1; gy++)
                {
                    int row = gy * g.GridDim;
                    for (int gx = spcx0; gx <= spcx1; gx++)
                    {
                        int start = g.CellOffsets[row + gx], end = g.CellOffsets[row + gx + 1];
                        for (int k = start; k < end; k++)
                        {
                            int idx = g.CellItems[k];
                            if (_stampBuf[idx] != st) { _stampBuf[idx] = st; ProcessPolyStroke(idx); }
                        }
                    }
                }
                foreach (int idx in g.OverflowItems)
                    if (_stampBuf[idx] != st) { _stampBuf[idx] = st; ProcessPolyStroke(idx); }
            }
            else
            {
                for (int i = pStart; i < pEnd; i++) ProcessPolyStroke(i);
            }
        }

        // 4. Circles & Arcs (batched into SKPath by style; double-precision clipping for giant screen radii!)
        void ProcessArc(int idx)
        {
            var a = scene.Arcs[idx];
            if (filterOrder && (a.DrawOrder < orderMinInclusive || a.DrawOrder >= orderMaxExclusive)) return;
            if ((uint)a.LayerIndex < (uint)layerCount && !layerVis[a.LayerIndex]) return;
            if (a.Cx + a.Radius < minX || a.Cx - a.Radius > maxX || a.Cy + a.Radius < minY || a.Cy - a.Radius > maxY)
                return;

            float sr = (float)(a.Radius * scale);
            if (sr < 0.40f) return;

            ulong key = a.EntityId == selId
                ? PackStyleKey(0xFF00E5FFu, 2.5f, CadLineStyle.Solid)
                : a.EntityId == hovId
                    ? PackStyleKey(0xFFFFB703u, 2.0f, CadLineStyle.Solid)
                    : PackStyleKey(a.Color.Resolve(dark), ComputeStrokeWidth(a.LineWeight), a.LineStyle);

            var bp = GetPathBatch(key);
            // High-zoom / huge-radius precision guard: avoid Skia float32 (scx - sr) catastrophic cancellation!
            if (sr > 8192f || Math.Abs((a.Cx - cx) * scale) > 65536.0 || Math.Abs((a.Cy - cy) * scale) > 65536.0)
            {
                AppendHighPrecisionArc(bp, a, minX, minY, maxX, maxY, cx, cy, scale, halfW, halfH);
                return;
            }

            float scx = (float)((a.Cx - cx) * scale + halfW);
            float scy = (float)(halfH - (a.Cy - cy) * scale);

            if (a.IsFullCircle || Math.Abs(a.SweepAngleDeg) >= 359.99f)
            {
                bp.AddCircle(scx, scy, sr);
            }
            else
            {
                var rect = new SKRect(scx - sr, scy - sr, scx + sr, scy + sr);
                bp.AddArc(rect, -a.StartAngleDeg, -a.SweepAngleDeg);
            }
        }

        if (aStart < aEnd)
        {
            if (UseGrid(scene.ArcGrid, aEnd - aStart, out int acx0, out int acy0, out int acx1, out int acy1))
            {
                var g = scene.ArcGrid!;
                uint st = NextStamp(scene.Arcs.Count);
                for (int gy = acy0; gy <= acy1; gy++)
                {
                    int row = gy * g.GridDim;
                    for (int gx = acx0; gx <= acx1; gx++)
                    {
                        int start = g.CellOffsets[row + gx], end = g.CellOffsets[row + gx + 1];
                        for (int k = start; k < end; k++)
                        {
                            int idx = g.CellItems[k];
                            if (_stampBuf[idx] != st) { _stampBuf[idx] = st; ProcessArc(idx); }
                        }
                    }
                }
                foreach (int idx in g.OverflowItems)
                    if (_stampBuf[idx] != st) { _stampBuf[idx] = st; ProcessArc(idx); }
            }
            else
            {
                for (int i = aStart; i < aEnd; i++) ProcessArc(i);
            }
        }

        // Flush all batched lines, polylines, circles & arcs in ~50 Skia draw calls!
        FlushAndRecycleBatches();

        // Draw true world-width polylines (e.g. thick red fire-zone boundaries) crisply on top
        if (widePolys != null)
        {
            strokePaint.StrokeCap = SKStrokeCap.Butt;
            strokePaint.StrokeJoin = SKStrokeJoin.Miter;
            strokePaint.StrokeMiter = 4f;
            for (int wi = 0; wi < widePolys.Count; wi++)
            {
                var pl = scene.Polylines[widePolys[wi]];
                scratchPath.Rewind();
                scratchPath.MoveTo((float)((pl.Xs[0] - cx) * scale + halfW), (float)(halfH - (pl.Ys[0] - cy) * scale));
                for (int k = 1; k < pl.Xs.Length; k++)
                    scratchPath.LineTo((float)((pl.Xs[k] - cx) * scale + halfW), (float)(halfH - (pl.Ys[k] - cy) * scale));
                if (pl.IsClosed) scratchPath.Close();

                strokePaint.Color = new SKColor(pl.StrokeColor.Resolve(dark));
                strokePaint.StrokeWidth = Math.Min((float)(pl.WorldWidth * scale), 300f);
                strokePaint.PathEffect = ResolvePathEffect(pl.LineStyle);
                canvas.DrawPath(scratchPath, strokePaint);
            }
            strokePaint.PathEffect = null;
        }

        // 5. Texts (spatial-culled + screen height LOD)
        void ProcessText(int idx)
        {
            var t = scene.Texts[idx];
            if (filterOrder && (t.DrawOrder < orderMinInclusive || t.DrawOrder >= orderMaxExclusive)) return;
            if ((uint)t.LayerIndex < (uint)layerCount && !layerVis[t.LayerIndex]) return;
            if (!t.Bounds.Intersects(minX, minY, maxX, maxY)) return;

            float pxH = (float)(t.Height * scale);
            if (pxH < 2.2f) return;
            if (pxH > 600f) pxH = 600f;

            float sx = (float)((t.X - cx) * scale + halfW);
            float sy = (float)(halfH - (t.Y - cy) * scale);

            bool isSel = t.EntityId == selId;
            textPaint.Color = isSel ? new SKColor(0xFF00E5FF) : new SKColor(t.Color.Resolve(dark));
            textFont.Size = pxH;
            textFont.ScaleX = t.WidthFactor;

            bool rotated = Math.Abs(t.RotationDeg) > 0.05f;
            if (rotated)
            {
                canvas.Save();
                canvas.Translate(sx, sy);
                canvas.RotateDegrees(-t.RotationDeg);
            }
            float baseX = rotated ? 0f : sx;
            float baseY = rotated ? 0f : sy;

            if (!t.Text.Contains('\n'))
            {
                float yOff = t.VAlign switch { 1 => pxH * 0.35f, 2 => pxH * 0.9f, _ => 0f };
                float xOff = t.HAlign == 1 ? -textFont.MeasureText(t.Text) * 0.5f : (t.HAlign == 2 ? -textFont.MeasureText(t.Text) : 0f);
                canvas.DrawText(t.Text, baseX + xOff, baseY + yOff, textFont, textPaint);
            }
            else
            {
                string[] lines = t.Text.Split('\n');
                float lineStep = pxH * 1.25f;
                float yOff = t.VAlign switch
                {
                    1 => (pxH * 0.35f) - (lines.Length - 1) * lineStep * 0.5f,
                    2 => pxH * 0.9f,
                    _ => 0f
                };
                for (int li = 0; li < lines.Length; li++)
                {
                    string ln = lines[li];
                    if (string.IsNullOrEmpty(ln)) continue;
                    float xOff = t.HAlign == 1 ? -textFont.MeasureText(ln) * 0.5f : (t.HAlign == 2 ? -textFont.MeasureText(ln) : 0f);
                    canvas.DrawText(ln, baseX + xOff, baseY + yOff + li * lineStep, textFont, textPaint);
                }
            }
            if (rotated)
                canvas.Restore();
        }

        if (tStart < tEnd)
        {
            if (UseGrid(scene.TextGrid, tEnd - tStart, out int tcx0, out int tcy0, out int tcx1, out int tcy1))
            {
                var g = scene.TextGrid!;
                uint st = NextStamp(scene.Texts.Count);
                for (int gy = tcy0; gy <= tcy1; gy++)
                {
                    int row = gy * g.GridDim;
                    for (int gx = tcx0; gx <= tcx1; gx++)
                    {
                        int start = g.CellOffsets[row + gx], end = g.CellOffsets[row + gx + 1];
                        for (int k = start; k < end; k++)
                        {
                            int idx = g.CellItems[k];
                            if (_stampBuf[idx] != st) { _stampBuf[idx] = st; ProcessText(idx); }
                        }
                    }
                }
                foreach (int idx in g.OverflowItems)
                    if (_stampBuf[idx] != st) { _stampBuf[idx] = st; ProcessText(idx); }
            }
            else
            {
                for (int i = tStart; i < tEnd; i++) ProcessText(i);
            }
        }
    }

    private static void FindOrderSlice(int count, Func<int, int> getOrder, int minInclusive, int maxExclusive, out int start, out int end)
    {
        if (count == 0) { start = end = 0; return; }
        int lo = 0, hi = count;
        if (minInclusive != int.MinValue)
        {
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (getOrder(mid) < minInclusive) lo = mid + 1; else hi = mid;
            }
        }
        start = lo;

        if (maxExclusive == int.MaxValue) { end = count; return; }
        hi = count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (getOrder(mid) < maxExclusive) lo = mid + 1; else hi = mid;
        }
        end = lo;
    }

    private static void BuildCompoundPolyPath(
        SKPath path, CadPolylineItem pl,
        double cx, double cy, double scale, float halfW, float halfH)
    {
        path.Rewind();
        path.FillType = pl.IgnoreIslands
            ? SKPathFillType.Winding
            : (pl.SubContourXs != null ? SKPathFillType.EvenOdd : SKPathFillType.Winding);

        static void AppendContour(SKPath p, double[] xs, double[] ys, double cx, double cy, double scale, float halfW, float halfH)
        {
            int n = xs.Length;
            if (n < 3) return;
            float x0 = (float)((xs[0] - cx) * scale + halfW);
            float y0 = (float)(halfH - (ys[0] - cy) * scale);
            p.MoveTo(x0, y0);
            float lastX = x0, lastY = y0;
            bool decimate = n > 24;
            for (int k = 1; k < n; k++)
            {
                float xk = (float)((xs[k] - cx) * scale + halfW);
                float yk = (float)(halfH - (ys[k] - cy) * scale);
                if (decimate && k < n - 1 && Math.Abs(xk - lastX) < 0.85f && Math.Abs(yk - lastY) < 0.85f)
                    continue;
                p.LineTo(xk, yk);
                lastX = xk; lastY = yk;
            }
            p.Close();
        }

        AppendContour(path, pl.Xs, pl.Ys, cx, cy, scale, halfW, halfH);

        if (pl.SubContourXs != null && pl.SubContourYs != null)
        {
            for (int si = 0; si < pl.SubContourXs.Length; si++)
                AppendContour(path, pl.SubContourXs[si], pl.SubContourYs[si], cx, cy, scale, halfW, halfH);
        }
    }

    private static void DrawPatternedHatch(
        SKCanvas canvas, CadPolylineItem pl,
        double minX, double minY, double maxX, double maxY,
        double cx, double cy, double scale, float halfW, float halfH,
        bool dark, int selId, int hovId,
        SKPaint fillPaint, SKPaint strokePaint, SKPath clipPath, SKPath linePath)
    {
        var patLines = pl.HatchPatternLines;
        if (patLines == null || patLines.Length == 0) return;

        double vx0 = Math.Max(minX, pl.Bounds.MinX);
        double vx1 = Math.Min(maxX, pl.Bounds.MaxX);
        double vy0 = Math.Max(minY, pl.Bounds.MinY);
        double vy1 = Math.Min(maxY, pl.Bounds.MaxY);
        if (vx1 <= vx0 || vy1 <= vy0) return;
        if ((vx1 - vx0) * scale < 1.2 && (vy1 - vy0) * scale < 1.2) return;

        BuildCompoundPolyPath(clipPath, pl, cx, cy, scale, halfW, halfH);

        uint patArgb = pl.EntityId == selId
            ? 0xFF00E5FFu
            : pl.EntityId == hovId
                ? 0xFFFFB703u
                : pl.FillColor.Resolve(dark);

        linePath.Rewind();
        double denseTintAlpha = 0.0;
        double dotWorldLen = 1.4 / Math.Max(scale, 1e-9);
        int totalSegmentsEmitted = 0;
        const int maxSegmentsPerHatch = 4500;

        for (int li = 0; li < patLines.Length; li++)
        {
            var pat = patLines[li];
            double ux = pat.DirX, uy = pat.DirY;
            double nx = -uy, ny = ux;
            double perpStep = pat.OffX * nx + pat.OffY * ny;
            double absPerp = Math.Abs(perpStep);
            if (absPerp < 1e-9) continue;

            double period = 0.0;
            double solidLen = 0.0;
            var dashes = pat.Dashes;
            if (dashes != null && dashes.Length > 0)
            {
                for (int di = 0; di < dashes.Length; di++)
                {
                    double d = dashes[di];
                    period += Math.Abs(d);
                    if (d > 0) solidLen += d;
                    else if (d == 0) solidLen += dotWorldLen;
                }
            }
            double duty = period > 1e-9 ? Math.Clamp(solidLen / period, 0.06, 1.0) : 1.0;

            double perpPx = absPerp * scale;
            double minPerpPx = patLines.Length >= 6 ? 3.0 : 1.85;
            if (perpPx < minPerpPx)
            {
                // Sub-pixel density LOD: smooth duty-weighted translucent tint instead of moiré lag
                denseTintAlpha = Math.Max(denseTintAlpha, Math.Clamp((1.35 / Math.Max(perpPx, 0.35)) * 72.0 * duty, 24.0, 140.0));
                continue;
            }

            double d00 = (vx0 - pat.BaseX) * nx + (vy0 - pat.BaseY) * ny;
            double d10 = (vx1 - pat.BaseX) * nx + (vy0 - pat.BaseY) * ny;
            double d01 = (vx0 - pat.BaseX) * nx + (vy1 - pat.BaseY) * ny;
            double d11 = (vx1 - pat.BaseX) * nx + (vy1 - pat.BaseY) * ny;
            double pMin = Math.Min(Math.Min(d00, d10), Math.Min(d01, d11));
            double pMax = Math.Max(Math.Max(d00, d10), Math.Max(d01, d11));

            long kMin, kMax;
            if (perpStep > 0)
            {
                kMin = (long)Math.Ceiling(pMin / perpStep);
                kMax = (long)Math.Floor(pMax / perpStep);
            }
            else
            {
                kMin = (long)Math.Ceiling(pMax / perpStep);
                kMax = (long)Math.Floor(pMin / perpStep);
            }
            if (kMax < kMin) continue;

            long kCount = kMax - kMin + 1;
            if (kCount > 900 || totalSegmentsEmitted >= maxSegmentsPerHatch)
            {
                denseTintAlpha = Math.Max(denseTintAlpha, Math.Clamp(68.0 * duty, 24.0, 115.0));
                continue;
            }

            bool isDashed = period > 1e-9;
            bool subPixelDash = isDashed && (period * scale < 2.2);

            for (long k = kMin; k <= kMax; k++)
            {
                double px = pat.BaseX + k * pat.OffX;
                double py = pat.BaseY + k * pat.OffY;

                // Exact Liang-Barsky slab intersection with visible box [vx0..vx1] x [vy0..vy1]
                double tMin = double.NegativeInfinity, tMax = double.PositiveInfinity;
                if (Math.Abs(ux) > 1e-12)
                {
                    double tx1 = (vx0 - px) / ux, tx2 = (vx1 - px) / ux;
                    if (tx1 > tx2) (tx1, tx2) = (tx2, tx1);
                    if (tx1 > tMin) tMin = tx1;
                    if (tx2 < tMax) tMax = tx2;
                }
                else if (px < vx0 || px > vx1) continue;

                if (Math.Abs(uy) > 1e-12)
                {
                    double ty1 = (vy0 - py) / uy, ty2 = (vy1 - py) / uy;
                    if (ty1 > ty2) (ty1, ty2) = (ty2, ty1);
                    if (ty1 > tMin) tMin = ty1;
                    if (ty2 < tMax) tMax = ty2;
                }
                else if (py < vy0 || py > vy1) continue;

                if (tMax <= tMin) continue;

                if (!isDashed || subPixelDash)
                {
                    if (!isDashed || duty >= 0.42)
                    {
                        float sx1 = (float)((px + tMin * ux - cx) * scale + halfW);
                        float sy1 = (float)(halfH - (py + tMin * uy - cy) * scale);
                        float sx2 = (float)((px + tMax * ux - cx) * scale + halfW);
                        float sy2 = (float)(halfH - (py + tMax * uy - cy) * scale);
                        linePath.MoveTo(sx1, sy1);
                        linePath.LineTo(sx2, sy2);
                        totalSegmentsEmitted++;
                    }
                    else
                    {
                        denseTintAlpha = Math.Max(denseTintAlpha, Math.Clamp(58.0 * duty, 18.0, 80.0));
                    }
                }
                else
                {
                    double cycles = (tMax - tMin) / period;
                    if (cycles > 200.0 || totalSegmentsEmitted >= maxSegmentsPerHatch)
                    {
                        denseTintAlpha = Math.Max(denseTintAlpha, Math.Clamp(62.0 * duty, 20.0, 95.0));
                        continue;
                    }

                    double curT = Math.Floor(tMin / period) * period;
                    int safety = 0;
                    while (curT < tMax && safety < 240 && totalSegmentsEmitted < maxSegmentsPerHatch)
                    {
                        safety++;
                        for (int di = 0; di < dashes!.Length; di++)
                        {
                            double d = dashes[di];
                            if (d > 0)
                            {
                                double s0 = Math.Max(curT, tMin);
                                double s1 = Math.Min(curT + d, tMax);
                                if (s1 > s0)
                                {
                                    linePath.MoveTo((float)((px + s0 * ux - cx) * scale + halfW), (float)(halfH - (py + s0 * uy - cy) * scale));
                                    linePath.LineTo((float)((px + s1 * ux - cx) * scale + halfW), (float)(halfH - (py + s1 * uy - cy) * scale));
                                    totalSegmentsEmitted++;
                                }
                                curT += d;
                            }
                            else if (d == 0)
                            {
                                if (curT >= tMin && curT <= tMax)
                                {
                                    double s1 = Math.Min(curT + dotWorldLen, tMax);
                                    linePath.MoveTo((float)((px + curT * ux - cx) * scale + halfW), (float)(halfH - (py + curT * uy - cy) * scale));
                                    linePath.LineTo((float)((px + s1 * ux - cx) * scale + halfW), (float)(halfH - (py + s1 * uy - cy) * scale));
                                    totalSegmentsEmitted++;
                                }
                            }
                            else
                            {
                                curT += -d;
                            }
                            if (curT >= tMax) break;
                        }
                    }
                }
            }
        }

        if (denseTintAlpha <= 0 && linePath.IsEmpty) return;

        // Draw sub-pixel density tint directly without allocating a software clip region!
        if (denseTintAlpha > 0)
        {
            fillPaint.Color = new SKColor((patArgb & 0x00FFFFFFu) | ((uint)(byte)Math.Clamp((int)Math.Round(denseTintAlpha), 16, 180) << 24));
            canvas.DrawPath(clipPath, fillPaint);
        }
        // Only engage ClipPath when actual pattern strokes need clipping!
        if (!linePath.IsEmpty)
        {
            canvas.Save();
            canvas.ClipPath(clipPath, SKClipOperation.Intersect, antialias: false);
            strokePaint.Color = new SKColor(patArgb);
            strokePaint.StrokeWidth = 1.0f;
            strokePaint.PathEffect = null;
            strokePaint.StrokeCap = SKStrokeCap.Butt;
            strokePaint.StrokeJoin = SKStrokeJoin.Miter;
            canvas.DrawPath(linePath, strokePaint);
            canvas.Restore();
        }
    }

    private static void AppendHighPrecisionArc(
        SKPath bp, in CadArcItem a,
        double minX, double minY, double maxX, double maxY,
        double cx, double cy, double scale, float halfW, float halfH)
    {
        double viewCx = (minX + maxX) * 0.5;
        double viewCy = (minY + maxY) * 0.5;
        double viewRad = double.Hypot(maxX - minX, maxY - minY) * 0.58;
        double dist = double.Hypot(viewCx - a.Cx, viewCy - a.Cy);
        if (dist > a.Radius + viewRad || dist + viewRad < a.Radius) return;

        bool full = a.IsFullCircle || Math.Abs(a.SweepAngleDeg) >= 359.99f;
        double arcStart, arcEnd;
        if (full)
        {
            double midAng = Math.Atan2(viewCy - a.Cy, viewCx - a.Cx);
            double halfSpan = Math.Min(Math.PI, Math.Asin(Math.Min(1.0, (viewRad * 1.6) / Math.Max(a.Radius, 1e-6))));
            if (dist < viewRad * 1.2) halfSpan = Math.PI;
            arcStart = midAng - halfSpan;
            arcEnd = midAng + halfSpan;
            EmitDoubleArcSeg(bp, a.Cx, a.Cy, a.Radius, arcStart, arcEnd, cx, cy, scale, halfW, halfH);
            return;
        }

        double rawS = a.StartAngleDeg * Math.PI / 180.0;
        double rawSw = a.SweepAngleDeg * Math.PI / 180.0;
        if (rawSw < 0) { rawS += rawSw; rawSw = -rawSw; }
        double rawE = rawS + rawSw;

        if (dist < viewRad * 1.2)
        {
            EmitDoubleArcSeg(bp, a.Cx, a.Cy, a.Radius, rawS, rawE, cx, cy, scale, halfW, halfH);
            return;
        }

        double visMid = Math.Atan2(viewCy - a.Cy, viewCx - a.Cx);
        double visHalf = Math.Min(Math.PI, Math.Asin(Math.Min(1.0, (viewRad * 1.6) / Math.Max(a.Radius, 1e-6))));
        double v0 = visMid - visHalf, v1 = visMid + visHalf;
        // Check periodic overlaps with [rawS, rawE]
        for (int wrap = -2; wrap <= 2; wrap++)
        {
            double shift = wrap * Math.PI * 2.0;
            double s0 = Math.Max(rawS + shift, v0);
            double s1 = Math.Min(rawE + shift, v1);
            if (s1 > s0 + 1e-12)
                EmitDoubleArcSeg(bp, a.Cx, a.Cy, a.Radius, s0, s1, cx, cy, scale, halfW, halfH);
        }
    }

    private static void EmitDoubleArcSeg(
        SKPath bp, double acx, double acy, double rad, double a0, double a1,
        double cx, double cy, double scale, float halfW, float halfH)
    {
        double screenArcLen = Math.Abs(a1 - a0) * rad * scale;
        int steps = Math.Clamp((int)Math.Ceiling(screenArcLen / 16.0), 8, 96);
        for (int i = 0; i <= steps; i++)
        {
            double ang = a0 + (a1 - a0) * i / steps;
            double wx = acx + rad * Math.Cos(ang);
            double wy = acy + rad * Math.Sin(ang);
            float sx = (float)((wx - cx) * scale + halfW);
            float sy = (float)(halfH - (wy - cy) * scale);
            if (i == 0) bp.MoveTo(sx, sy); else bp.LineTo(sx, sy);
        }
    }

    private void ApplyPackedStyle(SKPaint paint, ulong key)
    {
        uint argb = (uint)(key >> 16);
        float widthPx = ((key >> 4) & 0xFF) * 0.25f;
        var style = (CadLineStyle)(key & 0xF);

        paint.Color = new SKColor(argb);
        paint.StrokeWidth = widthPx;
        if (widthPx > 1.55f)
        {
            paint.StrokeCap = SKStrokeCap.Round;
            paint.StrokeJoin = SKStrokeJoin.Round;
        }
        else
        {
            paint.StrokeCap = SKStrokeCap.Butt;
            paint.StrokeJoin = SKStrokeJoin.Miter;
        }
        paint.PathEffect = ResolvePathEffect(style);
    }

    private SKPathEffect? ResolvePathEffect(CadLineStyle style) => style switch
    {
        CadLineStyle.Dashed => _dashEffect,
        CadLineStyle.DashDot => _dashDotEffect,
        CadLineStyle.Center => _centerEffect,
        CadLineStyle.Dot => _dotEffect,
        CadLineStyle.Hidden => _hiddenEffect,
        _ => null
    };

    private static void DrawGrid(SKCanvas canvas, int w, int h, CadCamera cam, double minX, double minY, double maxX, double maxY, bool dark)
    {
        double worldSpan = Math.Max(maxX - minX, maxY - minY);
        double step = Math.Pow(10, Math.Floor(Math.Log10(worldSpan / 10.0)));
        if (worldSpan / step > 25) step *= 5;
        else if (worldSpan / step > 12) step *= 2;
        if (step <= 0 || double.IsNaN(step)) return;

        using var gp = new SKPaint
        {
            Color = dark ? new SKColor(0x18FFFFFF) : new SKColor(0x18000000),
            StrokeWidth = 1f
        };
        double xStart = Math.Floor(minX / step) * step;
        for (double x = xStart; x <= maxX; x += step)
        {
            cam.WorldToScreen(x, 0, w, h, out float sx, out _);
            canvas.DrawLine(sx, 0, sx, h, gp);
        }
        double yStart = Math.Floor(minY / step) * step;
        for (double y = yStart; y <= maxY; y += step)
        {
            cam.WorldToScreen(0, y, w, h, out _, out float sy);
            canvas.DrawLine(0, sy, w, sy, gp);
        }
    }

    private static void DrawOverlays(SKCanvas canvas, int w, int h, CadCamera cam, CadRenderOptions opt, SKFont font, SKPaint textPaint)
    {
        if (opt.SnapPoint is { } sp)
        {
            cam.WorldToScreen(sp.X, sp.Y, w, h, out float sx, out float sy);
            using var spPaint = new SKPaint
            {
                Color = new SKColor(0xFF00FF88),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2f,
                IsAntialias = true
            };
            canvas.DrawRect(sx - 5, sy - 5, 10, 10, spPaint);
        }

        if (opt.MeasurePoints.Count > 0)
        {
            var pts = new List<(double X, double Y)>(opt.MeasurePoints);
            if (opt.MeasurePreviewPoint is { } pv) pts.Add(pv);

            using var mPaint = new SKPaint
            {
                Color = new SKColor(0xFFFFD166),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2f,
                IsAntialias = true
            };
            using var fillArea = new SKPaint
            {
                Color = new SKColor(0x33FFD166),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            using var mPath = new SKPath();
            for (int i = 0; i < pts.Count; i++)
            {
                cam.WorldToScreen(pts[i].X, pts[i].Y, w, h, out float sx, out float sy);
                if (i == 0) mPath.MoveTo(sx, sy); else mPath.LineTo(sx, sy);
                canvas.DrawCircle(sx, sy, 4f, mPaint);
            }
            if (opt.MeasureAreaMode && pts.Count >= 3)
            {
                mPath.Close();
                canvas.DrawPath(mPath, fillArea);
            }
            canvas.DrawPath(mPath, mPaint);

            if (pts.Count >= 2)
            {
                string label;
                if (opt.MeasureAreaMode && pts.Count >= 3)
                {
                    double areaMm2 = ComputePolygonArea(pts);
                    label = $"面积: {areaMm2 / 1_000_000.0:F2} m²";
                }
                else
                {
                    double totalDist = 0;
                    for (int i = 1; i < pts.Count; i++)
                        totalDist += double.Hypot(pts[i].X - pts[i - 1].X, pts[i].Y - pts[i - 1].Y);
                    label = $"距离: {totalDist:F1} mm ({totalDist / 1000.0:F3} m)";
                }
                var last = pts[^1];
                cam.WorldToScreen(last.X, last.Y, w, h, out float lx, out float ly);
                font.Size = 13f;
                font.ScaleX = 1f;
                float tw = font.MeasureText(label);
                using var badgeBg = new SKPaint { Color = new SKColor(0xDD1A1F2B), Style = SKPaintStyle.Fill };
                canvas.DrawRoundRect(new SKRoundRect(new SKRect(lx + 10, ly - 26, lx + tw + 24, ly - 4), 4, 4), badgeBg);
                textPaint.Color = new SKColor(0xFFFFD166);
                canvas.DrawText(label, lx + 17, ly - 10, font, textPaint);
            }
        }

        if (opt.ZoomBoxWorld is { } zb)
        {
            cam.WorldToScreen(zb.X1, zb.Y1, w, h, out float x1, out float y1);
            cam.WorldToScreen(zb.X2, zb.Y2, w, h, out float x2, out float y2);
            var r = new SKRect(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
            using var zFill = new SKPaint { Color = new SKColor(0x2838BDF8), Style = SKPaintStyle.Fill };
            using var zStroke = new SKPaint { Color = new SKColor(0xFF38BDF8), Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f };
            canvas.DrawRect(r, zFill);
            canvas.DrawRect(r, zStroke);
        }
    }

    public static double ComputePolygonArea(IReadOnlyList<(double X, double Y)> pts)
    {
        double sum = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return Math.Abs(sum) * 0.5;
    }

    private static void VisitSpatial(CadSpatialGrid? grid, int totalCount, double qMinX, double qMinY, double qMaxX, double qMaxY, Action<int> visitor)
    {
        if (grid != null && grid.TryGetCellRange(qMinX, qMinY, qMaxX, qMaxY, out int cx0, out int cy0, out int cx1, out int cy1, out double cov) && cov < 0.45)
        {
            var seen = new HashSet<int>();
            for (int gy = cy0; gy <= cy1; gy++)
            {
                int row = gy * grid.GridDim;
                for (int gx = cx0; gx <= cx1; gx++)
                {
                    int start = grid.CellOffsets[row + gx], end = grid.CellOffsets[row + gx + 1];
                    for (int k = start; k < end; k++)
                    {
                        int idx = grid.CellItems[k];
                        if (seen.Add(idx)) visitor(idx);
                    }
                }
            }
            foreach (int idx in grid.OverflowItems)
                if (seen.Add(idx)) visitor(idx);
        }
        else if (grid != null && !grid.TryGetCellRange(qMinX, qMinY, qMaxX, qMaxY, out _, out _, out _, out _, out _))
        {
            foreach (int idx in grid.OverflowItems) visitor(idx);
        }
        else
        {
            for (int i = 0; i < totalCount; i++) visitor(i);
        }
    }

    /// <summary>
    /// Fast spatial-indexed hit-test in world coordinates.
    /// </summary>
    public static int HitTest(CadSceneDocument doc, CadLayoutScene scene, double wx, double wy, double worldTol)
    {
        int bestId = -1;
        double bestDist = worldTol;
        int layerCount = doc.Layers.Count;

        VisitSpatial(scene.LineGrid, scene.Lines.Count, wx - worldTol, wy - worldTol, wx + worldTol, wy + worldTol, i =>
        {
            var l = scene.Lines[i];
            if ((uint)l.LayerIndex < (uint)layerCount && !doc.Layers[l.LayerIndex].IsVisible) return;
            if (wx < Math.Min(l.X1, l.X2) - bestDist || wx > Math.Max(l.X1, l.X2) + bestDist) return;
            if (wy < Math.Min(l.Y1, l.Y2) - bestDist || wy > Math.Max(l.Y1, l.Y2) + bestDist) return;
            double d = DistPointToSegment(wx, wy, l.X1, l.Y1, l.X2, l.Y2);
            if (d < bestDist) { bestDist = d; bestId = l.EntityId; }
        });

        VisitSpatial(scene.PolyGrid, scene.Polylines.Count, wx - worldTol, wy - worldTol, wx + worldTol, wy + worldTol, i =>
        {
            var pl = scene.Polylines[i];
            if (pl.IsMask) return;
            if ((uint)pl.LayerIndex < (uint)layerCount && !doc.Layers[pl.LayerIndex].IsVisible) return;
            if (!pl.Bounds.Contains(wx, wy, bestDist)) return;
            int n = pl.Xs.Length;
            int segs = pl.IsClosed ? n : n - 1;
            for (int k = 0; k < segs; k++)
            {
                double d = DistPointToSegment(wx, wy, pl.Xs[k], pl.Ys[k], pl.Xs[(k + 1) % n], pl.Ys[(k + 1) % n]);
                if (d < bestDist) { bestDist = d; bestId = pl.EntityId; }
            }
            if (pl.IsFilled && bestId < 0 && pl.Bounds.Contains(wx, wy, 0))
            {
                bestId = pl.EntityId;
                bestDist = worldTol * 0.5;
            }
        });

        VisitSpatial(scene.ArcGrid, scene.Arcs.Count, wx - worldTol, wy - worldTol, wx + worldTol, wy + worldTol, i =>
        {
            var a = scene.Arcs[i];
            if ((uint)a.LayerIndex < (uint)layerCount && !doc.Layers[a.LayerIndex].IsVisible) return;
            double distToCenter = double.Hypot(wx - a.Cx, wy - a.Cy);
            double d = Math.Abs(distToCenter - a.Radius);
            if (d >= bestDist) return;
            if (!a.IsFullCircle && Math.Abs(a.SweepAngleDeg) < 359.99f && a.Radius > 1e-6)
            {
                double angDeg = Math.Atan2(wy - a.Cy, wx - a.Cx) * 180.0 / Math.PI;
                double sDeg = a.StartAngleDeg;
                double swDeg = a.SweepAngleDeg;
                if (swDeg < 0) { sDeg += swDeg; swDeg = -swDeg; }
                double offset = (angDeg - sDeg) % 360.0;
                if (offset < 0) offset += 360.0;
                double angTolDeg = Math.Min(15.0, (bestDist / a.Radius) * (180.0 / Math.PI));
                if (offset > swDeg + angTolDeg && offset < 360.0 - angTolDeg)
                    return;
            }
            bestDist = d;
            bestId = a.EntityId;
        });

        if (bestId < 0)
        {
            VisitSpatial(scene.TextGrid, scene.Texts.Count, wx - worldTol, wy - worldTol, wx + worldTol, wy + worldTol, i =>
            {
                if (bestId >= 0) return;
                var t = scene.Texts[i];
                if ((uint)t.LayerIndex < (uint)layerCount && !doc.Layers[t.LayerIndex].IsVisible) return;
                if (t.Bounds.Contains(wx, wy, worldTol)) bestId = t.EntityId;
            });
        }

        return bestId;
    }

    /// <summary>
    /// Fast spatial-indexed endpoint / vertex / circle-center snap.
    /// </summary>
    public static (double X, double Y)? FindSnapPoint(CadSceneDocument doc, CadLayoutScene scene, double wx, double wy, double snapTol)
    {
        double best = snapTol;
        (double X, double Y)? result = null;
        int layerCount = doc.Layers.Count;

        VisitSpatial(scene.LineGrid, scene.Lines.Count, wx - snapTol, wy - snapTol, wx + snapTol, wy + snapTol, i =>
        {
            var l = scene.Lines[i];
            if ((uint)l.LayerIndex < (uint)layerCount && !doc.Layers[l.LayerIndex].IsVisible) return;
            double d1 = double.Hypot(wx - l.X1, wy - l.Y1);
            if (d1 < best) { best = d1; result = (l.X1, l.Y1); }
            double d2 = double.Hypot(wx - l.X2, wy - l.Y2);
            if (d2 < best) { best = d2; result = (l.X2, l.Y2); }
        });

        VisitSpatial(scene.PolyGrid, scene.Polylines.Count, wx - snapTol, wy - snapTol, wx + snapTol, wy + snapTol, i =>
        {
            var pl = scene.Polylines[i];
            if (pl.IsMask) return;
            if ((uint)pl.LayerIndex < (uint)layerCount && !doc.Layers[pl.LayerIndex].IsVisible) return;
            if (!pl.Bounds.Contains(wx, wy, best)) return;
            for (int k = 0; k < pl.Xs.Length; k++)
            {
                double d = double.Hypot(wx - pl.Xs[k], wy - pl.Ys[k]);
                if (d < best) { best = d; result = (pl.Xs[k], pl.Ys[k]); }
            }
        });

        VisitSpatial(scene.ArcGrid, scene.Arcs.Count, wx - snapTol, wy - snapTol, wx + snapTol, wy + snapTol, i =>
        {
            var a = scene.Arcs[i];
            if ((uint)a.LayerIndex < (uint)layerCount && !doc.Layers[a.LayerIndex].IsVisible) return;
            double d = double.Hypot(wx - a.Cx, wy - a.Cy);
            if (d < best) { best = d; result = (a.Cx, a.Cy); }
            if (!a.IsFullCircle && Math.Abs(a.SweepAngleDeg) < 359.99f && a.Radius > 1e-6)
            {
                double r0 = a.StartAngleDeg * Math.PI / 180.0;
                double r1 = (a.StartAngleDeg + a.SweepAngleDeg) * Math.PI / 180.0;
                double p0x = a.Cx + a.Radius * Math.Cos(r0), p0y = a.Cy + a.Radius * Math.Sin(r0);
                double p1x = a.Cx + a.Radius * Math.Cos(r1), p1y = a.Cy + a.Radius * Math.Sin(r1);
                double d0 = double.Hypot(wx - p0x, wy - p0y);
                if (d0 < best) { best = d0; result = (p0x, p0y); }
                double d1 = double.Hypot(wx - p1x, wy - p1y);
                if (d1 < best) { best = d1; result = (p1x, p1y); }
            }
        });

        return result;
    }

    public void ExportPng(string outputPath, int width, int height, CadSceneDocument doc, CadLayoutScene scene, CadCamera? camera = null, bool darkTheme = true, bool showLineWeights = true)
    {
        var cam = camera ?? new CadCamera();
        if (camera == null)
            cam.ZoomExtents(scene.FocusBounds.IsValid ? scene.FocusBounds : scene.Bounds, width, height, 0.94);

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Render(surface.Canvas, width, height, doc, scene, cam, new CadRenderOptions { DarkTheme = darkTheme, ShowLineWeights = showLineWeights });
        using var img = surface.Snapshot();
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        using var fs = File.Create(outputPath);
        data.SaveTo(fs);
    }

    private static double DistPointToSegment(double px, double py, double x1, double y1, double x2, double y2)
    {
        double dx = x2 - x1, dy = y2 - y1;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-12) return double.Hypot(px - x1, py - y1);
        double t = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / lenSq, 0.0, 1.0);
        return double.Hypot(px - (x1 + t * dx), py - (y1 + t * dy));
    }

    public void Dispose()
    {
        foreach (var p in _pathBatches.Values) p.Dispose();
        foreach (var p in _pathBatchPool) p.Dispose();
        _pathBatches.Clear();
        _pathBatchPool.Clear();
        _hatchLinePath.Dispose();
        _dashEffect.Dispose();
        _dashDotEffect.Dispose();
        _centerEffect.Dispose();
        _dotEffect.Dispose();
        _hiddenEffect.Dispose();
        _chineseTypeface.Dispose();
    }
}
