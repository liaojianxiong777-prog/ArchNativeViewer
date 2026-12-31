using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Objects;
using ACadSharp.Tables;
using ArchNativeViewer.Core.Decoders;
using ArchNativeViewer.Core.Models;
using ArchNativeViewer.Core.TArch;
using CSMath;

namespace ArchNativeViewer.Core.Scene;

/// <summary>
/// Direct binary DWG / DXF loader and flattened 2D scene builder with integrated native TArch decoder.
/// </summary>
public sealed class CadSceneBuilder
{
    static CadSceneBuilder()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static CadSceneDocument LoadFile(string filePath, bool useCache = true)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("CAD 文件不存在", filePath);

        var fi = new FileInfo(filePath);
        if (useCache && CadSceneCache.TryLoad(filePath, fi, out CadSceneDocument? cached) && cached != null)
        {
            return cached;
        }

        var report = new CadLoadReport
        {
            FilePath = filePath,
            FileName = fi.Name,
            FileSizeBytes = fi.Length
        };

        var swRead = Stopwatch.StartNew();
        CadDocument doc = ReadCadDocument(filePath, report);
        swRead.Stop();
        report.ReadDwgMs = swRead.ElapsedMilliseconds;
        report.FormatVersion = doc.Header.Version.ToString();

        var sceneDoc = new CadSceneDocument
        {
            Report = report,
            InsUnitsCode = (int)doc.Header.InsUnits
        };

        // 1. Register all layers from document table
        foreach (Layer layer in doc.Layers)
        {
            var col = ConvertCadColor(layer.Color, null, null);
            bool visible = layer.IsOn && !layer.Flags.HasFlag(LayerFlags.Frozen);
            sceneDoc.GetOrAddLayer(layer.Name, col, visible, layer.Flags.HasFlag(LayerFlags.Frozen));
        }
        // Ensure layer "0" exists
        sceneDoc.GetOrAddLayer("0", CadColor.FromAci(7), true, false);

        int entityIdCounter = 1;
        int NextId() => entityIdCounter++;

        // 2. Build ModelSpace layout first, then PaperSpace layouts
        var layoutsToBuild = new List<(string Name, BlockRecord Block, bool IsPaperSpace)>();
        layoutsToBuild.Add(("模型 (Model)", doc.ModelSpace, false));

        var seenBlocks = new HashSet<BlockRecord> { doc.ModelSpace };
        foreach (Layout layout in doc.Layouts.OrderBy(l => l.TabOrder))
        {
            var blk = layout.AssociatedBlock;
            if (blk == null || !seenBlocks.Add(blk)) continue;
            if (blk.Entities.Count == 0) continue;
            string lname = string.IsNullOrWhiteSpace(layout.Name) ? blk.Name : layout.Name;
            layoutsToBuild.Add((lname, blk, true));
        }

        var swBuild = Stopwatch.StartNew();
        long tarchMsTotal = 0;

        var blockTArchCache = new BlockTArchCache(doc);

        foreach (var (layoutName, blockRec, isPaperSpace) in layoutsToBuild)
        {
            var layoutScene = new CadLayoutScene { LayoutName = layoutName, IsPaperSpace = isPaperSpace };
            var unknownEntities = new List<UnknownEntity>();
            bool skippedFirstPaperViewport = false;

            int ResolveLayer(Entity ent)
            {
                string lname = ent.Layer?.Name ?? "0";
                return sceneDoc.GetOrAddLayer(lname, CadColor.FromAci(7));
            }

            CadColor ResolveColor(Entity ent, int layerIdx)
            {
                return ConvertCadColor(ent.Color, sceneDoc.Layers[layerIdx].Color, null);
            }

            void EmitBlockForTArch(
                BlockRecord blk,
                double ix, double iy,
                double sx, double sy,
                double rotRad,
                int layerIdx,
                CadColor blkColor,
                int eid,
                ref CadBounds entBounds)
            {
                var mat = Matrix2D.Compose(ix, iy, sx, sy, rotRad);
                EmitBlockEntities(blk, mat, sx * sy < 0, layerIdx, blkColor, eid, 0, layoutScene, sceneDoc, ref entBounds, report, blockTArchCache);
            }

            // Emit all standard entities & collect TCH_* UnknownEntities
            foreach (Entity ent in blockRec.Entities)
            {
                if (ent.IsInvisible) continue;

                if (ent is UnknownEntity ue)
                {
                    unknownEntities.Add(ue);
                    continue;
                }

                if (ent is Viewport vp && isPaperSpace)
                {
                    // In AutoCAD PaperSpace, Viewport #1 (Id == 1, or first Viewport in block) is the sheet view itself, not a model window.
                    bool isOverallSheetVp = vp.Id == 1 || (!skippedFirstPaperViewport && vp.Id <= 1);
                    if (isOverallSheetVp)
                    {
                        skippedFirstPaperViewport = true;
                        continue;
                    }
                    skippedFirstPaperViewport = true;

                    bool vpOff = vp.Status.HasFlag(ViewportStatusFlags.ViewportOff);
                    if (!vpOff && vp.Width > 1e-4 && vp.Height > 1e-4 && vp.ViewHeight > 1e-4 && vp.ActiveStatus != 0)
                    {
                        int vpLayerIdx = ResolveLayer(vp);
                        CadColor vpCol = ResolveColor(vp, vpLayerIdx);
                        int vpEid = NextId();

                        // Exact AutoCAD WCS->DCS->PaperSpace center mapping
                        double twist = double.IsFinite(vp.TwistAngle) ? vp.TwistAngle : 0.0;
                        double cosT = Math.Cos(twist), sinT = Math.Sin(twist);
                        double mcx = vp.ViewTarget.X + vp.ViewCenter.X * cosT + vp.ViewCenter.Y * sinT;
                        double mcy = vp.ViewTarget.Y - vp.ViewCenter.X * sinT + vp.ViewCenter.Y * cosT;

                        ExtractViewportClipPolygon(vp.Boundary, out double[]? clipXs, out double[]? clipYs);

                        HashSet<int>? frozen = null;
                        if (vp.FrozenLayers.Count > 0)
                        {
                            frozen = new HashSet<int>();
                            foreach (var fl in vp.FrozenLayers)
                            {
                                if (fl != null && sceneDoc.LayerMap.TryGetValue(fl.Name, out int flIdx))
                                    frozen.Add(flIdx);
                            }
                        }

                        layoutScene.Viewports.Add(new CadViewportItem
                        {
                            PaperCenterX = vp.Center.X,
                            PaperCenterY = vp.Center.Y,
                            PaperWidth = vp.Width,
                            PaperHeight = vp.Height,
                            ClipXs = clipXs,
                            ClipYs = clipYs,
                            ModelCenterX = mcx,
                            ModelCenterY = mcy,
                            ModelViewHeight = vp.ViewHeight,
                            TwistAngleRad = twist,
                            LayerIndex = vpLayerIdx,
                            BorderColor = vpCol,
                            EntityId = vpEid,
                            FrozenLayerIndices = frozen
                        });

                        var vpBounds = CadBounds.Empty;
                        vpBounds.Expand(vp.Center.X - vp.Width * 0.5, vp.Center.Y - vp.Height * 0.5);
                        vpBounds.Expand(vp.Center.X + vp.Width * 0.5, vp.Center.Y + vp.Height * 0.5);
                        var vpMeta = new CadEntityMetadata
                        {
                            EntityId = vpEid,
                            HandleHex = $"0x{vp.Handle:X}",
                            EntityType = "VIEWPORT",
                            DisplayName = $"布局视口 (1:{vp.ViewHeight / vp.Height:F0})",
                            LayerName = sceneDoc.Layers[vpLayerIdx].Name,
                            LayerIndex = vpLayerIdx,
                            IsTArchNative = false,
                            Bounds = vpBounds
                        };
                        vpMeta.Properties["图纸尺寸"] = $"{vp.Width:F1} × {vp.Height:F1}";
                        vpMeta.Properties["视口比例"] = $"1 : {vp.ViewHeight / vp.Height:F1}";
                        vpMeta.Properties["模型中心"] = $"({mcx:F1}, {mcy:F1})";
                        layoutScene.Entities[vpEid] = vpMeta;
                    }
                    continue;
                }

                report.StandardEntityCount++;
                int layerIdx = ResolveLayer(ent);
                CadColor color = ResolveColor(ent, layerIdx);
                int eid = NextId();
                var eb = CadBounds.Empty;

                int l0 = layoutScene.Lines.Count, p0 = layoutScene.Polylines.Count, a0 = layoutScene.Arcs.Count, t0 = layoutScene.Texts.Count;
                EmitEntity(ent, Matrix2D.Identity, false, layerIdx, color, eid, 0, layoutScene, sceneDoc, ref eb, report, blockTArchCache);
                StampDrawOrder(layoutScene, l0, p0, a0, t0);

                if (eb.IsValid)
                {
                    var meta = new CadEntityMetadata
                    {
                        EntityId = eid,
                        HandleHex = $"0x{ent.Handle:X}",
                        EntityType = ent.ObjectName,
                        DisplayName = GetFriendlyTypeName(ent),
                        LayerName = sceneDoc.Layers[layerIdx].Name,
                        LayerIndex = layerIdx,
                        IsTArchNative = false,
                        Bounds = eb
                    };
                    PopulateStandardProperties(ent, meta);
                    layoutScene.Entities[eid] = meta;
                }
            }

            // Decode all native TArch / T20 architectural objects
            if (unknownEntities.Count > 0)
            {
                int l0 = layoutScene.Lines.Count, p0 = layoutScene.Polylines.Count, a0 = layoutScene.Arcs.Count, t0 = layoutScene.Texts.Count;
                var swTarch = Stopwatch.StartNew();
                var decoder = new TArchArchitectureDecoder(
                    doc, sceneDoc, layoutScene, EmitBlockForTArch, ResolveLayer, ResolveColor, NextId);
                decoder.DecodeAll(unknownEntities, report);
                swTarch.Stop();
                tarchMsTotal += swTarch.ElapsedMilliseconds;
                StampDrawOrder(layoutScene, l0, p0, a0, t0);
            }

            layoutScene.ComputeBounds();
            sceneDoc.Layouts.Add(layoutScene);
        }

        swBuild.Stop();
        report.DecodeTArchMs = tarchMsTotal;
        report.BuildSceneMs = Math.Max(0, swBuild.ElapsedMilliseconds - tarchMsTotal);

        // Count primitives per layer
        if (sceneDoc.Layouts.Count > 0)
        {
            var m = sceneDoc.Layouts[0];
            foreach (var l in m.Lines) if (l.LayerIndex < sceneDoc.Layers.Count) sceneDoc.Layers[l.LayerIndex].PrimitiveCount++;
            foreach (var p in m.Polylines) if (p.LayerIndex < sceneDoc.Layers.Count) sceneDoc.Layers[p.LayerIndex].PrimitiveCount++;
            foreach (var a in m.Arcs) if (a.LayerIndex < sceneDoc.Layers.Count) sceneDoc.Layers[a.LayerIndex].PrimitiveCount++;
            foreach (var t in m.Texts) if (t.LayerIndex < sceneDoc.Layers.Count) sceneDoc.Layers[t.LayerIndex].PrimitiveCount++;
        }

        if (useCache)
        {
            CadSceneCache.SaveInBackground(sceneDoc, fi);
        }

        return sceneDoc;
    }

    private static CadDocument ReadCadDocument(string filePath, CadLoadReport report)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (ext == ".dxf")
        {
            using var reader = new DxfReader(fs);
            reader.Configuration = new DxfReaderConfiguration
            {
                Failsafe = true,
                KeepUnknownEntities = true,
                KeepUnknownNonGraphicalObjects = true,
                FastReadOnlyMode = true
            };
            return reader.Read();
        }
        else
        {
            using var reader = new DwgReader(fs);
            reader.Configuration = new DwgReaderConfiguration
            {
                Failsafe = true,
                KeepUnknownEntities = true,
                KeepUnknownNonGraphicalObjects = true,
                FastReadOnlyMode = true
            };
            return reader.Read();
        }
    }

    private readonly struct Matrix2D
    {
        // [A C Tx]
        // [B D Ty]
        public readonly double A, B, C, D, Tx, Ty;

        public Matrix2D(double a, double b, double c, double d, double tx, double ty)
        {
            A = a; B = b; C = c; D = d; Tx = tx; Ty = ty;
        }

        public static Matrix2D Identity => new(1, 0, 0, 1, 0, 0);

        public static Matrix2D Compose(double tx, double ty, double sx, double sy, double rotRad)
        {
            double cos = Math.Cos(rotRad);
            double sin = Math.Sin(rotRad);
            return new Matrix2D(cos * sx, sin * sx, -sin * sy, cos * sy, tx, ty);
        }

        public Matrix2D Multiply(in Matrix2D child)
        {
            return new Matrix2D(
                A * child.A + C * child.B,
                B * child.A + D * child.B,
                A * child.C + C * child.D,
                B * child.C + D * child.D,
                A * child.Tx + C * child.Ty + Tx,
                B * child.Tx + D * child.Ty + Ty);
        }

        public void Transform(double x, double y, out double ox, out double oy)
        {
            ox = A * x + C * y + Tx;
            oy = B * x + D * y + Ty;
        }

        public double ScaleX => double.Hypot(A, B);
        public double ScaleY => double.Hypot(C, D);
        public double AvgScale => (ScaleX + ScaleY) * 0.5;
        public double RotationRad => Math.Atan2(B, A);
        public bool IsMirrored => (A * D - B * C) < 0;
    }

    private sealed class BlockTArchCache
    {
        public CadDocument Doc { get; }
        public Dictionary<ulong, CadLayoutScene> Scenes { get; } = new();
        public HashSet<ulong> InProgress { get; } = new();
        public int LocalEntityIdCounter = 1_000_000;
        public BlockTArchCache(CadDocument doc) => Doc = doc;
    }

    private static void EmitBlockEntities(
        BlockRecord block,
        in Matrix2D transform,
        bool mirrored,
        int parentLayerIdx,
        CadColor blockColor,
        int entityId,
        int depth,
        CadLayoutScene scene,
        CadSceneDocument sceneDoc,
        ref CadBounds bounds,
        CadLoadReport report,
        BlockTArchCache? tarchCache = null,
        float blockLineWeight = 0.25f,
        CadLineStyle blockLineStyle = CadLineStyle.Solid,
        Layer? parentLayerObj = null)
    {
        if (depth > 12 || block == null) return;

        // Apply block base point offset if non-zero
        var origin = block.BlockEntity?.BasePoint ?? XYZ.Zero;
        Matrix2D effective = (Math.Abs(origin.X) > 1e-6 || Math.Abs(origin.Y) > 1e-6)
            ? transform.Multiply(new Matrix2D(1, 0, 0, 1, -origin.X, -origin.Y))
            : transform;

        List<UnknownEntity>? nestedUnknowns = null;

        foreach (Entity child in block.Entities)
        {
            if (child.IsInvisible) continue;

            if (child is UnknownEntity ue)
            {
                nestedUnknowns ??= new List<UnknownEntity>();
                nestedUnknowns.Add(ue);
                continue;
            }

            // Layer "0" inside a block inherits the INSERT's layer (color, lineweight, linetype)
            string childLayName = child.Layer?.Name ?? "0";
            bool inheritParentLayer = childLayName == "0";
            int layerIdx = inheritParentLayer
                ? parentLayerIdx
                : sceneDoc.GetOrAddLayer(childLayName, CadColor.FromAci(7));

            CadColor childCol = ConvertCadColor(child.Color, sceneDoc.Layers[layerIdx].Color, blockColor);
            Layer? effLayer = inheritParentLayer ? (parentLayerObj ?? child.Layer) : child.Layer;
            int l0 = scene.Lines.Count, p0 = scene.Polylines.Count, a0 = scene.Arcs.Count, t0 = scene.Texts.Count;
            EmitEntity(child, effective, mirrored, layerIdx, childCol, entityId, depth + 1, scene, sceneDoc, ref bounds, report, tarchCache,
                blockLineWeight, blockLineStyle, effLayer);
            StampDrawOrder(scene, l0, p0, a0, t0);
        }

        // Decode & replay nested TCH_* entities inside blocks (cached per BlockRecord for blazing speed!)
        if (nestedUnknowns != null && nestedUnknowns.Count > 0 && tarchCache != null)
        {
            if (!tarchCache.Scenes.TryGetValue(block.Handle, out var miniScene))
            {
                if (tarchCache.InProgress.Add(block.Handle))
                {
                    miniScene = new CadLayoutScene { LayoutName = block.Name };
                    var dummyReport = new CadLoadReport();
                    int ResolveNestedLayer(Entity e)
                    {
                        string ln = e.Layer?.Name ?? "0";
                        return sceneDoc.GetOrAddLayer(ln, CadColor.FromAci(7));
                    }
                    CadColor ResolveNestedColor(Entity e, int li) =>
                        ConvertCadColor(e.Color, sceneDoc.Layers[li].Color, null);
                    void EmitNestedBlock(BlockRecord blk, double ix, double iy, double sx, double sy, double rotRad,
                        int li, CadColor bc, int eid, ref CadBounds b)
                    {
                        var m = Matrix2D.Compose(ix, iy, sx, sy, rotRad);
                        EmitBlockEntities(blk, m, sx * sy < 0, li, bc, eid, depth + 1, miniScene, sceneDoc, ref b, dummyReport, tarchCache);
                    }
                    var dec = new TArchArchitectureDecoder(
                        tarchCache.Doc, sceneDoc, miniScene, EmitNestedBlock, ResolveNestedLayer, ResolveNestedColor,
                        () => ++tarchCache.LocalEntityIdCounter);
                    dec.DecodeAll(nestedUnknowns, dummyReport);

                    // Roll up block-nested TArch stats once into report
                    report.TArchTotalCount += dummyReport.TArchTotalCount;
                    report.TArchDecodedCount += dummyReport.TArchDecodedCount;
                    report.ProxyGraphicsDecodedCount += dummyReport.ProxyGraphicsDecodedCount;
                    foreach (var kv in dummyReport.TArchClassCounts)
                        report.TArchClassCounts[kv.Key] = report.TArchClassCounts.GetValueOrDefault(kv.Key) + kv.Value;
                    foreach (var kv in dummyReport.TArchDecodedClassCounts)
                        report.TArchDecodedClassCounts[kv.Key] = report.TArchDecodedClassCounts.GetValueOrDefault(kv.Key) + kv.Value;

                    tarchCache.Scenes[block.Handle] = miniScene;
                    tarchCache.InProgress.Remove(block.Handle);
                }
            }

            if (miniScene != null)
            {
                int ml0 = scene.Lines.Count, mp0 = scene.Polylines.Count, ma0 = scene.Arcs.Count, mt0 = scene.Texts.Count;
                ReplayMiniScene(miniScene, effective, parentLayerIdx, entityId, scene, sceneDoc, ref bounds);
                StampDrawOrder(scene, ml0, mp0, ma0, mt0);
            }
        }
    }

    private static void ReplayMiniScene(
        CadLayoutScene mini,
        in Matrix2D mat,
        int parentLayerIdx,
        int entityId,
        CadLayoutScene target,
        CadSceneDocument sceneDoc,
        ref CadBounds bounds)
    {
        int zeroLayerIdx = sceneDoc.GetOrAddLayer("0", CadColor.FromAci(7));
        int MapLayer(int li) => li == zeroLayerIdx ? parentLayerIdx : li;

        foreach (var l in mini.Lines)
        {
            mat.Transform(l.X1, l.Y1, out double x1, out double y1);
            mat.Transform(l.X2, l.Y2, out double x2, out double y2);
            target.Lines.Add(new CadLineItem
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Color = l.Color, LayerIndex = MapLayer(l.LayerIndex),
                LineWeight = l.LineWeight, LineStyle = l.LineStyle, EntityId = entityId
            });
            bounds.Expand(x1, y1);
            bounds.Expand(x2, y2);
        }

        foreach (var p in mini.Polylines)
        {
            TransformPolyline(p.Xs, p.Ys, mat, out double[] wxs, out double[] wys, out CadBounds pb);
            double[][]? subXs = null, subYs = null;
            if (p.SubContourXs != null && p.SubContourYs != null && p.SubContourXs.Length > 0)
            {
                subXs = new double[p.SubContourXs.Length][];
                subYs = new double[p.SubContourYs.Length][];
                for (int si = 0; si < p.SubContourXs.Length; si++)
                {
                    TransformPolyline(p.SubContourXs[si], p.SubContourYs[si], mat, out subXs[si], out subYs[si], out CadBounds sb);
                    pb.Expand(sb);
                }
            }
            double ww = p.WorldWidth > 0 ? p.WorldWidth * mat.AvgScale : 0;
            if (ww > 0 && pb.IsValid)
            {
                pb.Expand(pb.MinX - ww * 0.5, pb.MinY - ww * 0.5);
                pb.Expand(pb.MaxX + ww * 0.5, pb.MaxY + ww * 0.5);
            }
            if (p.IsMask) target.HasMasks = true;
            CadHatchPatternLine[]? xformPatLines = null;
            if (p.HatchPatternLines != null && p.HatchPatternLines.Length > 0)
            {
                var list = new List<CadHatchPatternLine>(p.HatchPatternLines.Length);
                for (int pi = 0; pi < p.HatchPatternLines.Length; pi++)
                {
                    if (TryTransformPatternLine(p.HatchPatternLines[pi], mat, out var xpl))
                        list.Add(xpl);
                }
                if (list.Count > 0) xformPatLines = list.ToArray();
            }
            target.Polylines.Add(new CadPolylineItem
            {
                Xs = wxs, Ys = wys, SubContourXs = subXs, SubContourYs = subYs,
                IsClosed = p.IsClosed, IsFilled = p.IsFilled, IsMask = p.IsMask,
                NoStroke = p.NoStroke, IgnoreIslands = p.IgnoreIslands,
                HatchPatternLines = xformPatLines,
                HatchPatternName = p.HatchPatternName,
                HatchPatternScale = p.HatchPatternScale * Math.Max(1e-6, mat.AvgScale),
                HatchPatternAngleRad = p.HatchPatternAngleRad + mat.RotationRad,
                StrokeColor = p.StrokeColor, FillColor = p.FillColor, FillAlpha = p.FillAlpha,
                LayerIndex = MapLayer(p.LayerIndex), LineWeight = p.LineWeight, WorldWidth = ww, LineStyle = p.LineStyle,
                EntityId = entityId, Bounds = pb
            });
            bounds.Expand(pb);
        }

        foreach (var a in mini.Arcs)
        {
            // Normalize negative-sweep (CW) proxy arcs to positive CCW before replay so they never turn into 270° complements!
            double sDeg = a.StartAngleDeg;
            double swDeg = a.SweepAngleDeg;
            if (!a.IsFullCircle && swDeg < 0)
            {
                sDeg += swDeg;
                swDeg = -swDeg;
            }
            double startRad = sDeg * Math.PI / 180.0;
            double endRad = (sDeg + swDeg) * Math.PI / 180.0;
            EmitArcOrCircle(a.Cx, a.Cy, a.Radius, startRad, endRad, a.IsFullCircle, false,
                mat, a.Color, MapLayer(a.LayerIndex), a.LineWeight, a.LineStyle, entityId, target, ref bounds);
        }

        double scale = Math.Max(1e-6, mat.AvgScale);
        foreach (var t in mini.Texts)
        {
            mat.Transform(t.X, t.Y, out double wx, out double wy);
            double h = Math.Max(1e-4, t.Height * scale);
            double rRad = t.RotationDeg * Math.PI / 180.0;
            double rotDeg = TransformTextRotationDeg(mat, rRad);
            double estW = Math.Max(h, t.Text.Length * h * 0.72);
            var tb = CadBounds.Empty;
            tb.Expand(wx - estW * 0.5, wy - h);
            tb.Expand(wx + estW * 0.5, wy + h);
            target.Texts.Add(new CadTextItem
            {
                X = wx, Y = wy, Text = t.Text, Height = h,
                RotationDeg = (float)rotDeg,
                HAlign = t.HAlign, VAlign = t.VAlign, WidthFactor = t.WidthFactor,
                Color = t.Color, LayerIndex = MapLayer(t.LayerIndex),
                EntityId = entityId, Bounds = tb
            });
            bounds.Expand(tb);
        }
    }

    private static void EmitEntity(
        Entity ent,
        in Matrix2D mat,
        bool mirrored,
        int layerIdx,
        CadColor color,
        int entityId,
        int depth,
        CadLayoutScene scene,
        CadSceneDocument sceneDoc,
        ref CadBounds bounds,
        CadLoadReport report,
        BlockTArchCache? tarchCache = null,
        float blockLineWeight = 0.25f,
        CadLineStyle blockLineStyle = CadLineStyle.Solid,
        Layer? effectiveLayer = null)
    {
        Layer? effLay = effectiveLayer ?? ent.Layer;
        float lw = ResolveLineWeight(ent, effLay, blockLineWeight);
        CadLineStyle ls = ResolveLineStyle(ent, effLay, blockLineStyle);

        switch (ent)
        {
            case Line line:
            {
                mat.Transform(line.StartPoint.X, line.StartPoint.Y, out double x1, out double y1);
                mat.Transform(line.EndPoint.X, line.EndPoint.Y, out double x2, out double y2);
                scene.Lines.Add(new CadLineItem
                {
                    X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                    Color = color, LayerIndex = layerIdx, LineWeight = lw, LineStyle = ls, EntityId = entityId
                });
                bounds.Expand(x1, y1);
                bounds.Expand(x2, y2);
                break;
            }

            case LwPolyline lwPoly:
            {
                if (lwPoly.Vertices.Count < 2) break;
                var ocsMat = ApplyOcsFlip(mat, lwPoly.Normal);
                var px = new List<double>(lwPoly.Vertices.Count);
                var py = new List<double>(lwPoly.Vertices.Count);
                var bulges = new List<double>(lwPoly.Vertices.Count);
                var sws = new List<double>(lwPoly.Vertices.Count);
                var ews = new List<double>(lwPoly.Vertices.Count);
                bool hasVarWidth = false;
                foreach (var v in lwPoly.Vertices)
                {
                    px.Add(v.Location.X);
                    py.Add(v.Location.Y);
                    bulges.Add(v.Bulge);
                    sws.Add(v.StartWidth);
                    ews.Add(v.EndWidth);
                    if (v.StartWidth > 1e-4 || v.EndWidth > 1e-4) hasVarWidth = true;
                }
                EmitWideOrPlainPolyline(px, py, bulges, lwPoly.IsClosed, lwPoly.ConstantWidth, hasVarWidth ? sws : null, hasVarWidth ? ews : null,
                    ocsMat, color, layerIdx, lw, ls, entityId, scene, ref bounds);
                break;
            }

            case Polyline2D poly2d:
            {
                var verts = poly2d.Vertices.ToList();
                if (verts.Count < 2) break;
                var ocsMat = ApplyOcsFlip(mat, poly2d.Normal);
                var px = verts.Select(v => v.Location.X).ToList();
                var py = verts.Select(v => v.Location.Y).ToList();
                var bulges = verts.Select(v => v.Bulge).ToList();
                double defWidth = Math.Max(poly2d.StartWidth, poly2d.EndWidth);
                bool hasVarWidth = verts.Any(v => v.StartWidth > 1e-4 || v.EndWidth > 1e-4);
                EmitWideOrPlainPolyline(px, py, bulges, poly2d.IsClosed, defWidth,
                    hasVarWidth ? verts.Select(v => v.StartWidth).ToList() : null,
                    hasVarWidth ? verts.Select(v => v.EndWidth).ToList() : null,
                    ocsMat, color, layerIdx, lw, ls, entityId, scene, ref bounds);
                break;
            }

            case Polyline3D poly3d:
            {
                var verts = poly3d.Vertices.ToList();
                if (verts.Count < 2) break;
                var wxs = new double[verts.Count];
                var wys = new double[verts.Count];
                var pb = CadBounds.Empty;
                for (int i = 0; i < verts.Count; i++)
                {
                    mat.Transform(verts[i].Location.X, verts[i].Location.Y, out wxs[i], out wys[i]);
                    pb.Expand(wxs[i], wys[i]);
                }
                scene.Polylines.Add(new CadPolylineItem
                {
                    Xs = wxs, Ys = wys, IsClosed = poly3d.IsClosed, IsFilled = false,
                    StrokeColor = color, LayerIndex = layerIdx, LineWeight = lw, LineStyle = ls,
                    EntityId = entityId, Bounds = pb
                });
                bounds.Expand(pb);
                break;
            }

            case Arc arc:
            {
                EmitArcOrCircle(arc.Center.X, arc.Center.Y, arc.Radius, arc.StartAngle, arc.EndAngle, false,
                    arc.Normal.Z < 0, mat, color, layerIdx, lw, ls, entityId, scene, ref bounds);
                break;
            }

            case Circle circle:
            {
                EmitArcOrCircle(circle.Center.X, circle.Center.Y, circle.Radius, 0, Math.PI * 2, true,
                    circle.Normal.Z < 0, mat, color, layerIdx, lw, ls, entityId, scene, ref bounds);
                break;
            }

            case Ellipse ellipse:
            {
                EmitEllipse(ellipse, mat, color, layerIdx, lw, ls, entityId, scene, ref bounds);
                break;
            }

            case Spline spline:
            {
                EmitSpline(spline, mat, color, layerIdx, lw, ls, entityId, scene, ref bounds);
                break;
            }

            case Solid solid:
            {
                // AutoCAD SOLID vertex order is 1-2-4-3 (bowtie order) in OCS
                var ocsMat = ApplyOcsFlip(mat, solid.Normal);
                var wxs = new double[4];
                var wys = new double[4];
                ocsMat.Transform(solid.FirstCorner.X, solid.FirstCorner.Y, out wxs[0], out wys[0]);
                ocsMat.Transform(solid.SecondCorner.X, solid.SecondCorner.Y, out wxs[1], out wys[1]);
                ocsMat.Transform(solid.FourthCorner.X, solid.FourthCorner.Y, out wxs[2], out wys[2]);
                ocsMat.Transform(solid.ThirdCorner.X, solid.ThirdCorner.Y, out wxs[3], out wys[3]);
                var pb = CadBounds.Empty;
                for (int i = 0; i < 4; i++) pb.Expand(wxs[i], wys[i]);
                scene.Polylines.Add(new CadPolylineItem
                {
                    Xs = wxs, Ys = wys, IsClosed = true, IsFilled = true,
                    StrokeColor = color, FillColor = color, FillAlpha = 210,
                    LayerIndex = layerIdx, LineWeight = lw, EntityId = entityId, Bounds = pb
                });
                bounds.Expand(pb);
                break;
            }

            case Face3D f3d:
            {
                var wxs = new double[4];
                var wys = new double[4];
                mat.Transform(f3d.FirstCorner.X, f3d.FirstCorner.Y, out wxs[0], out wys[0]);
                mat.Transform(f3d.SecondCorner.X, f3d.SecondCorner.Y, out wxs[1], out wys[1]);
                mat.Transform(f3d.ThirdCorner.X, f3d.ThirdCorner.Y, out wxs[2], out wys[2]);
                mat.Transform(f3d.FourthCorner.X, f3d.FourthCorner.Y, out wxs[3], out wys[3]);
                var pb = CadBounds.Empty;
                for (int i = 0; i < 4; i++) pb.Expand(wxs[i], wys[i]);
                scene.Polylines.Add(new CadPolylineItem
                {
                    Xs = wxs, Ys = wys, IsClosed = true, IsFilled = false,
                    StrokeColor = color, LayerIndex = layerIdx, LineWeight = lw, EntityId = entityId, Bounds = pb
                });
                bounds.Expand(pb);
                break;
            }

            case AttributeDefinition attDef:
            {
                // ATTDEF lives inside BlockRecords as a template; only Constant visible definitions render on INSERT instances
                // (non-constant definitions are supplied by each INSERT's AttributeEntity / ATTRIB list — prevents ghost duplicate text!)
                if (depth > 0 && (!attDef.Flags.HasFlag(AttributeFlags.Constant) || attDef.Flags.HasFlag(AttributeFlags.Hidden)))
                    break;
                string decoded = CadTextFormatter.DecodeCadText(attDef.Value, isMText: false);
                if (string.IsNullOrWhiteSpace(decoded)) break;

                var ocsMat = ApplyOcsFlip(mat, attDef.Normal);
                bool useAlign = attDef.HorizontalAlignment != TextHorizontalAlignment.Left || attDef.VerticalAlignment != TextVerticalAlignmentType.Baseline;
                double lx = useAlign && (Math.Abs(attDef.AlignmentPoint.X) > 1e-6 || Math.Abs(attDef.AlignmentPoint.Y) > 1e-6)
                    ? attDef.AlignmentPoint.X : attDef.InsertPoint.X;
                double ly = useAlign && (Math.Abs(attDef.AlignmentPoint.X) > 1e-6 || Math.Abs(attDef.AlignmentPoint.Y) > 1e-6)
                    ? attDef.AlignmentPoint.Y : attDef.InsertPoint.Y;
                ocsMat.Transform(lx, ly, out double wx, out double wy);
                double h = Math.Max(1e-4, attDef.Height * ocsMat.AvgScale);
                double rotDeg = TransformTextRotationDeg(ocsMat, attDef.Rotation);
                byte hAlign = attDef.HorizontalAlignment switch
                {
                    TextHorizontalAlignment.Center or TextHorizontalAlignment.Middle => 1,
                    TextHorizontalAlignment.Right => 2,
                    _ => 0
                };
                byte vAlign = attDef.VerticalAlignment switch
                {
                    TextVerticalAlignmentType.Middle => 1,
                    TextVerticalAlignmentType.Top => 2,
                    _ => 0
                };
                double estW = Math.Max(h, decoded.Length * h * 0.72);
                var tb = CadBounds.Empty;
                tb.Expand(wx - estW, wy - h);
                tb.Expand(wx + estW, wy + h);
                scene.Texts.Add(new CadTextItem
                {
                    X = wx, Y = wy, Text = decoded, Height = h, RotationDeg = (float)rotDeg,
                    HAlign = hAlign, VAlign = vAlign,
                    WidthFactor = (float)Math.Clamp(attDef.WidthFactor > 0 ? attDef.WidthFactor : 0.8, 0.4, 2.0),
                    Color = color, LayerIndex = layerIdx, EntityId = entityId, Bounds = tb
                });
                bounds.Expand(tb);
                break;
            }

            case TextEntity txt:
            {
                string decoded = CadTextFormatter.DecodeCadText(txt.Value, isMText: false);
                if (string.IsNullOrWhiteSpace(decoded)) break;

                var ocsMat = ApplyOcsFlip(mat, txt.Normal);
                bool useAlign = txt.HorizontalAlignment != TextHorizontalAlignment.Left || txt.VerticalAlignment != TextVerticalAlignmentType.Baseline;
                double lx = useAlign && (Math.Abs(txt.AlignmentPoint.X) > 1e-6 || Math.Abs(txt.AlignmentPoint.Y) > 1e-6)
                    ? txt.AlignmentPoint.X : txt.InsertPoint.X;
                double ly = useAlign && (Math.Abs(txt.AlignmentPoint.X) > 1e-6 || Math.Abs(txt.AlignmentPoint.Y) > 1e-6)
                    ? txt.AlignmentPoint.Y : txt.InsertPoint.Y;
                ocsMat.Transform(lx, ly, out double wx, out double wy);

                double h = Math.Max(1e-4, txt.Height * ocsMat.AvgScale);
                double rotDeg = TransformTextRotationDeg(ocsMat, txt.Rotation);
                byte hAlign = txt.HorizontalAlignment switch
                {
                    TextHorizontalAlignment.Center or TextHorizontalAlignment.Middle => 1,
                    TextHorizontalAlignment.Right => 2,
                    _ => 0
                };
                byte vAlign = txt.VerticalAlignment switch
                {
                    TextVerticalAlignmentType.Middle => 1,
                    TextVerticalAlignmentType.Top => 2,
                    _ => 0
                };
                double estW = Math.Max(h, decoded.Length * h * 0.72);
                var tb = CadBounds.Empty;
                tb.Expand(wx - estW, wy - h);
                tb.Expand(wx + estW, wy + h);

                scene.Texts.Add(new CadTextItem
                {
                    X = wx, Y = wy, Text = decoded, Height = h, RotationDeg = (float)rotDeg,
                    HAlign = hAlign, VAlign = vAlign,
                    WidthFactor = (float)Math.Clamp(txt.WidthFactor > 0 ? txt.WidthFactor : 0.8, 0.4, 2.0),
                    Color = color, LayerIndex = layerIdx, EntityId = entityId, Bounds = tb
                });
                bounds.Expand(tb);
                break;
            }

            case MText mtxt:
            {
                string decoded = CadTextFormatter.DecodeCadText(mtxt.Value, isMText: true);
                if (string.IsNullOrWhiteSpace(decoded)) break;

                var ocsMat = ApplyOcsFlip(mat, mtxt.Normal);
                ocsMat.Transform(mtxt.InsertPoint.X, mtxt.InsertPoint.Y, out double wx, out double wy);
                double h = Math.Max(1e-4, mtxt.Height * ocsMat.AvgScale);
                double rotDeg = TransformTextRotationDeg(ocsMat, mtxt.Rotation);
                byte hAlign = mtxt.AttachmentPoint switch
                {
                    AttachmentPointType.TopCenter or AttachmentPointType.MiddleCenter or AttachmentPointType.BottomCenter => 1,
                    AttachmentPointType.TopRight or AttachmentPointType.MiddleRight or AttachmentPointType.BottomRight => 2,
                    _ => 0
                };
                byte vAlign = mtxt.AttachmentPoint switch
                {
                    AttachmentPointType.MiddleLeft or AttachmentPointType.MiddleCenter or AttachmentPointType.MiddleRight => 1,
                    AttachmentPointType.TopLeft or AttachmentPointType.TopCenter or AttachmentPointType.TopRight => 2,
                    _ => 0
                };
                double estW = Math.Max(h, decoded.Length * h * 0.72);
                var tb = CadBounds.Empty;
                tb.Expand(wx - estW, wy - h);
                tb.Expand(wx + estW, wy + h);

                scene.Texts.Add(new CadTextItem
                {
                    X = wx, Y = wy, Text = decoded, Height = h, RotationDeg = (float)rotDeg,
                    HAlign = hAlign, VAlign = vAlign, WidthFactor = 0.82f,
                    Color = color, LayerIndex = layerIdx, EntityId = entityId, Bounds = tb
                });
                bounds.Expand(tb);
                break;
            }

            case Dimension dim:
            {
                if (dim.Block != null && dim.Block.Entities.Count > 0)
                {
                    EmitBlockEntities(dim.Block, mat, mirrored, layerIdx, color, entityId, depth, scene, sceneDoc, ref bounds, report, tarchCache, lw, ls, effLay);
                }
                break;
            }

            case Leader leader:
            {
                if (leader.Vertices.Count < 2) break;
                // AutoCAD LEADER uses DimStyle.DimensionLineColor (when explicit, not ByBlock/ByLayer) for both shaft & arrowhead!
                CadColor ldColor = color;
                if (leader.Style != null && !leader.Style.DimensionLineColor.IsByBlock && !leader.Style.DimensionLineColor.IsByLayer)
                {
                    ldColor = ConvertCadColor(leader.Style.DimensionLineColor, sceneDoc.Layers[layerIdx].Color, color);
                }

                var wxs = new double[leader.Vertices.Count];
                var wys = new double[leader.Vertices.Count];
                var pb = CadBounds.Empty;
                for (int i = 0; i < leader.Vertices.Count; i++)
                {
                    mat.Transform(leader.Vertices[i].X, leader.Vertices[i].Y, out wxs[i], out wys[i]);
                    pb.Expand(wxs[i], wys[i]);
                }
                scene.Polylines.Add(new CadPolylineItem
                {
                    Xs = wxs, Ys = wys, IsClosed = false, IsFilled = false,
                    StrokeColor = ldColor, LayerIndex = layerIdx, LineWeight = lw, LineStyle = ls,
                    EntityId = entityId, Bounds = pb
                });
                bounds.Expand(pb);

                // Emit LEADER arrowhead (custom DimStyle.LeaderArrow / DimArrow1 block OR standard filled AutoCAD triangle)
                if (leader.ArrowHeadEnabled)
                {
                    double ldx = leader.Vertices[0].X - leader.Vertices[1].X;
                    double ldy = leader.Vertices[0].Y - leader.Vertices[1].Y;
                    double segLen = double.Hypot(ldx, ldy);
                    if (segLen > 1e-6)
                    {
                        double arrowSize = leader.Style?.ArrowSize > 1e-4 ? leader.Style.ArrowSize : 2.5;
                        double dimScale = leader.Style?.ScaleFactor > 1e-4 ? leader.Style.ScaleFactor : 1.0;
                        double effArrow = arrowSize * dimScale;
                        double arrowRot = Math.Atan2(ldy, ldx);
                        var arrowBlk = leader.Style?.LeaderArrow ?? leader.Style?.DimArrow1;

                        if (arrowBlk != null && arrowBlk.Entities.Count > 0)
                        {
                            var localArr = Matrix2D.Compose(leader.Vertices[0].X, leader.Vertices[0].Y, effArrow, effArrow, arrowRot);
                            var combinedArr = mat.Multiply(localArr);
                            EmitBlockEntities(arrowBlk, combinedArr, combinedArr.IsMirrored, layerIdx, ldColor, entityId, depth + 1,
                                scene, sceneDoc, ref bounds, report, tarchCache, lw, ls, effLay);
                        }
                        else if (effArrow > 1e-4)
                        {
                            // Standard closed-filled AutoCAD arrowhead triangle pointing at Vertices[0]
                            double ux = ldx / segLen, uy = ldy / segLen;
                            double hw = effArrow * 0.17;
                            var axs = new double[3];
                            var ays = new double[3];
                            mat.Transform(leader.Vertices[0].X, leader.Vertices[0].Y, out axs[0], out ays[0]);
                            mat.Transform(leader.Vertices[0].X - ux * effArrow - uy * hw, leader.Vertices[0].Y - uy * effArrow + ux * hw, out axs[1], out ays[1]);
                            mat.Transform(leader.Vertices[0].X - ux * effArrow + uy * hw, leader.Vertices[0].Y - uy * effArrow - ux * hw, out axs[2], out ays[2]);
                            var ab = CadBounds.Empty;
                            for (int k = 0; k < 3; k++) ab.Expand(axs[k], ays[k]);
                            scene.Polylines.Add(new CadPolylineItem
                            {
                                Xs = axs, Ys = ays, IsClosed = true, IsFilled = true,
                                StrokeColor = ldColor, FillColor = ldColor, FillAlpha = 255,
                                LayerIndex = layerIdx, LineWeight = lw, EntityId = entityId, Bounds = ab
                            });
                            bounds.Expand(ab);
                        }
                    }
                }
                break;
            }

            case Hatch hatch:
            {
                var ocsMat = ApplyOcsFlip(mat, hatch.Normal);
                EmitHatch(hatch, ocsMat, color, layerIdx, lw, entityId, scene, ref bounds);
                break;
            }

            case Wipeout wipeout:
            {
                EmitWipeout(wipeout, mat, color, layerIdx, lw, entityId, scene, ref bounds);
                break;
            }

            case RasterImage img:
            {
                EmitRasterImageFrame(img, mat, color, layerIdx, lw, entityId, scene, ref bounds);
                break;
            }

            case ACadSharp.Entities.Point pt:
            {
                mat.Transform(pt.Location.X, pt.Location.Y, out double wx, out double wy);
                double r = Math.Max(1.0, 20.0 * mat.AvgScale);
                scene.Lines.Add(new CadLineItem { X1 = wx - r, Y1 = wy, X2 = wx + r, Y2 = wy, Color = color, LayerIndex = layerIdx, LineWeight = lw, EntityId = entityId });
                scene.Lines.Add(new CadLineItem { X1 = wx, Y1 = wy - r, X2 = wx, Y2 = wy + r, Color = color, LayerIndex = layerIdx, LineWeight = lw, EntityId = entityId });
                bounds.Expand(wx, wy);
                break;
            }

            case Insert ins:
            {
                if (ins.Block == null) break;
                // Handle AutoCAD Arbitrary Axis OCS normal flip (Normal.Z < 0 flips OCS X-axis to -WCS X!)
                var ocsMat = ApplyOcsFlip(mat, ins.Normal);
                // Handle MINSERT grids (RowCount x ColumnCount) or single INSERT
                int rows = Math.Max(1, (int)ins.RowCount);
                int cols = Math.Max(1, (int)ins.ColumnCount);
                double cosR = Math.Cos(ins.Rotation), sinR = Math.Sin(ins.Rotation);
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        double dx = c * ins.ColumnSpacing;
                        double dy = r * ins.RowSpacing;
                        double ix = ins.InsertPoint.X + dx * cosR - dy * sinR;
                        double iy = ins.InsertPoint.Y + dx * sinR + dy * cosR;
                        var local = Matrix2D.Compose(ix, iy, ins.XScale, ins.YScale, ins.Rotation);
                        var combined = ocsMat.Multiply(local);
                        EmitBlockEntities(ins.Block, combined, combined.IsMirrored, layerIdx, color, entityId, depth, scene, sceneDoc, ref bounds, report, tarchCache, lw, ls, effLay);
                    }
                }

                // Emit attached ATTRIB texts (essential for axis bubbles _AXISO, titleblocks, tags!)
                foreach (AttributeEntity att in ins.Attributes)
                {
                    if (att.IsInvisible || att.Flags.HasFlag(AttributeFlags.Hidden)) continue;
                    string decoded = CadTextFormatter.DecodeCadText(att.Value, isMText: false);
                    if (string.IsNullOrWhiteSpace(decoded)) continue;

                    int attLayer = att.Layer != null ? sceneDoc.GetOrAddLayer(att.Layer.Name, CadColor.FromAci(7)) : layerIdx;
                    CadColor attColor = ConvertCadColor(att.Color, sceneDoc.Layers[attLayer].Color, color);

                    var attMat = ApplyOcsFlip(mat, att.Normal);
                    bool useAlign = att.HorizontalAlignment != TextHorizontalAlignment.Left || att.VerticalAlignment != TextVerticalAlignmentType.Baseline;
                    double ax = useAlign && (Math.Abs(att.AlignmentPoint.X) > 1e-6 || Math.Abs(att.AlignmentPoint.Y) > 1e-6)
                        ? att.AlignmentPoint.X : att.InsertPoint.X;
                    double ay = useAlign && (Math.Abs(att.AlignmentPoint.X) > 1e-6 || Math.Abs(att.AlignmentPoint.Y) > 1e-6)
                        ? att.AlignmentPoint.Y : att.InsertPoint.Y;
                    attMat.Transform(ax, ay, out double wx, out double wy);
                    double h = Math.Max(1e-4, att.Height * attMat.AvgScale);
                    double rotDeg = TransformTextRotationDeg(attMat, att.Rotation);
                    byte hAlign = att.HorizontalAlignment switch
                    {
                        TextHorizontalAlignment.Center or TextHorizontalAlignment.Middle => 1,
                        TextHorizontalAlignment.Right => 2,
                        _ => 0
                    };
                    byte vAlign = att.VerticalAlignment switch
                    {
                        TextVerticalAlignmentType.Middle => 1,
                        TextVerticalAlignmentType.Top => 2,
                        _ => 0
                    };
                    var tb = CadBounds.Empty;
                    tb.Expand(wx - h * decoded.Length * 0.5, wy - h);
                    tb.Expand(wx + h * decoded.Length * 0.5, wy + h);

                    scene.Texts.Add(new CadTextItem
                    {
                        X = wx, Y = wy, Text = decoded, Height = h, RotationDeg = (float)rotDeg,
                        HAlign = hAlign, VAlign = vAlign, WidthFactor = 0.8f,
                        Color = attColor, LayerIndex = attLayer, EntityId = entityId, Bounds = tb
                    });
                    bounds.Expand(tb);
                }
                break;
            }

            case ProxyEntity proxy:
            {
                if (proxy.BinaryData is MemoryStream pms && pms.Length > 16)
                {
                    int c = ProxyGraphicsDecoder.Decode(pms.ToArray(), scene, layerIdx, color, lw, entityId, ref bounds);
                    if (c > 0) report.ProxyGraphicsDecodedCount++;
                }
                break;
            }
        }
    }

    private static void EmitArcOrCircle(
        double cx, double cy, double radius,
        double startRad, double endRad, bool isFull, bool normalFlipZ,
        in Matrix2D mat, CadColor color, int layerIdx, float lw, CadLineStyle ls, int entityId,
        CadLayoutScene scene, ref CadBounds bounds)
    {
        if (radius <= 1e-6 || radius > 1e8) return;

        // Handle OCS normal = (0, 0, -1): mirror X in OCS
        double ocx = normalFlipZ ? -cx : cx;
        double ocy = cy;

        double sx = mat.ScaleX, sy = mat.ScaleY;
        // True similarity check: equal column lengths AND orthogonal basis vectors (prevents sheared/rotated non-uniform blocks from turning into circles!)
        bool uniform = Math.Abs(sx - sy) <= Math.Max(sx, sy) * 0.015 &&
                       Math.Abs(mat.A * mat.C + mat.B * mat.D) <= sx * sy * 0.015;

        if (uniform && !normalFlipZ)
        {
            mat.Transform(ocx, ocy, out double wcx, out double wcy);
            double wr = radius * sx;
            if (isFull)
            {
                scene.Arcs.Add(new CadArcItem
                {
                    Cx = wcx, Cy = wcy, Radius = wr,
                    StartAngleDeg = 0, SweepAngleDeg = 360, IsFullCircle = true,
                    Color = color, LayerIndex = layerIdx, LineWeight = lw, LineStyle = ls, EntityId = entityId
                });
                bounds.Expand(wcx - wr, wcy - wr);
                bounds.Expand(wcx + wr, wcy + wr);
                return;
            }

            // Transform start, mid, end points to get exact mirrored/rotated arc angles!
            double sweep = endRad - startRad;
            while (sweep <= 0) sweep += Math.PI * 2;
            double midRad = startRad + sweep * 0.5;

            mat.Transform(ocx + radius * Math.Cos(startRad), ocy + radius * Math.Sin(startRad), out double p1x, out double p1y);
            mat.Transform(ocx + radius * Math.Cos(midRad), ocy + radius * Math.Sin(midRad), out double pmx, out double pmy);
            mat.Transform(ocx + radius * Math.Cos(endRad), ocy + radius * Math.Sin(endRad), out double p2x, out double p2y);

            double a1 = Math.Atan2(p1y - wcy, p1x - wcx) * 180.0 / Math.PI;
            double am = Math.Atan2(pmy - wcy, pmx - wcx) * 180.0 / Math.PI;
            double a2 = Math.Atan2(p2y - wcy, p2x - wcx) * 180.0 / Math.PI;

            double ccwSweep = NormalizePosDeg(a2 - a1);
            double midOffset = NormalizePosDeg(am - a1);
            double finalStart, finalSweep;
            if (midOffset <= ccwSweep + 1e-3)
            {
                finalStart = a1;
                finalSweep = ccwSweep;
            }
            else
            {
                // Mirrored block flipped arc orientation: draw CCW from a2 to a1
                finalStart = a2;
                finalSweep = NormalizePosDeg(a1 - a2);
            }

            scene.Arcs.Add(new CadArcItem
            {
                Cx = wcx, Cy = wcy, Radius = wr,
                StartAngleDeg = (float)finalStart, SweepAngleDeg = (float)finalSweep, IsFullCircle = false,
                Color = color, LayerIndex = layerIdx, LineWeight = lw, LineStyle = ls, EntityId = entityId
            });
            bounds.Expand(p1x, p1y);
            bounds.Expand(pmx, pmy);
            bounds.Expand(p2x, p2y);
            return;
        }

        // Non-uniform scaling or flipped normal: tessellate cleanly into polyline
        double totalSweep = isFull ? Math.PI * 2 : (endRad - startRad);
        if (!isFull) while (totalSweep <= 0) totalSweep += Math.PI * 2;
        int steps = Math.Clamp((int)Math.Ceiling(totalSweep * 24 / Math.PI), 12, 64);
        var xs = new double[steps + 1];
        var ys = new double[steps + 1];
        var pb = CadBounds.Empty;
        for (int i = 0; i <= steps; i++)
        {
            double ang = startRad + totalSweep * i / steps;
            double lx = cx + radius * Math.Cos(ang);
            double ly = cy + radius * Math.Sin(ang);
            if (normalFlipZ) lx = -lx;
            mat.Transform(lx, ly, out xs[i], out ys[i]);
            pb.Expand(xs[i], ys[i]);
        }
        scene.Polylines.Add(new CadPolylineItem
        {
            Xs = xs, Ys = ys, IsClosed = isFull, IsFilled = false,
            StrokeColor = color, LayerIndex = layerIdx, LineWeight = lw, LineStyle = ls, EntityId = entityId, Bounds = pb
        });
        bounds.Expand(pb);
    }

    private static void EmitEllipse(
        Ellipse el, in Matrix2D mat, CadColor color, int layerIdx, float lw, CadLineStyle ls, int entityId,
        CadLayoutScene scene, ref CadBounds bounds)
    {
        double ax = el.MajorAxisEndPoint.X, ay = el.MajorAxisEndPoint.Y;
        double a = double.Hypot(ax, ay);
        if (a < 1e-6) return;
        double b = a * el.RadiusRatio;
        double rot = Math.Atan2(ay, ax);
        double cosR = Math.Cos(rot), sinR = Math.Sin(rot);

        double t0 = el.StartParameter, t1 = el.EndParameter;
        if (t1 <= t0) t1 += Math.PI * 2;
        bool full = Math.Abs(t1 - t0 - Math.PI * 2) < 1e-3;
        int steps = Math.Clamp((int)Math.Ceiling((t1 - t0) * 20 / Math.PI), 12, 64);

        // AutoCAD Ellipse minor axis follows Normal x MajorAxis: when Normal.Z < 0, minor axis flips sign!
        double minorSign = el.Normal.Z < -0.5 ? -1.0 : 1.0;

        var xs = new double[steps + 1];
        var ys = new double[steps + 1];
        var pb = CadBounds.Empty;
        for (int i = 0; i <= steps; i++)
        {
            double t = t0 + (t1 - t0) * i / steps;
            double ex = a * Math.Cos(t), ey = minorSign * b * Math.Sin(t);
            double lx = el.Center.X + ex * cosR - ey * sinR;
            double ly = el.Center.Y + ex * sinR + ey * cosR;
            mat.Transform(lx, ly, out xs[i], out ys[i]);
            pb.Expand(xs[i], ys[i]);
        }
        scene.Polylines.Add(new CadPolylineItem
        {
            Xs = xs, Ys = ys, IsClosed = full, IsFilled = false,
            StrokeColor = color, LayerIndex = layerIdx, LineWeight = lw, LineStyle = ls, EntityId = entityId, Bounds = pb
        });
        bounds.Expand(pb);
    }

    private static double TransformTextRotationDeg(in Matrix2D mat, double localRotRad)
    {
        double vx = mat.A * Math.Cos(localRotRad) + mat.C * Math.Sin(localRotRad);
        double vy = mat.B * Math.Cos(localRotRad) + mat.D * Math.Sin(localRotRad);
        return Math.Atan2(vy, vx) * 180.0 / Math.PI;
    }

    private static void StampDrawOrder(CadLayoutScene scene, int l0, int p0, int a0, int t0)
    {
        int lEnd = scene.Lines.Count, pEnd = scene.Polylines.Count, aEnd = scene.Arcs.Count, tEnd = scene.Texts.Count;
        if (lEnd == l0 && pEnd == p0 && aEnd == a0 && tEnd == t0) return;
        int ord = scene.NextDrawOrder();
        for (int i = l0; i < lEnd; i++)
        {
            var item = scene.Lines[i];
            if (item.DrawOrder == 0) { item.DrawOrder = ord; scene.Lines[i] = item; }
        }
        for (int i = p0; i < pEnd; i++)
            if (scene.Polylines[i].DrawOrder == 0) scene.Polylines[i].DrawOrder = ord;
        for (int i = a0; i < aEnd; i++)
        {
            var item = scene.Arcs[i];
            if (item.DrawOrder == 0) { item.DrawOrder = ord; scene.Arcs[i] = item; }
        }
        for (int i = t0; i < tEnd; i++)
            if (scene.Texts[i].DrawOrder == 0) scene.Texts[i].DrawOrder = ord;
    }

    private static Matrix2D ApplyOcsFlip(in Matrix2D mat, in XYZ normal)
    {
        return normal.Z < -0.5 ? mat.Multiply(new Matrix2D(-1, 0, 0, 1, 0, 0)) : mat;
    }

    private static void EmitSpline(
        Spline sp, in Matrix2D mat, CadColor color, int layerIdx, float lw, CadLineStyle ls, int entityId,
        CadLayoutScene scene, ref CadBounds bounds)
    {
        bool closedByFit = sp.ControlPoints.Count < 2 && sp.FitPoints.Count >= 3 &&
            double.Hypot(sp.FitPoints[0].X - sp.FitPoints[^1].X, sp.FitPoints[0].Y - sp.FitPoints[^1].Y) < 1e-2;
        bool isClosed = sp.IsClosed || sp.IsPeriodic || closedByFit;
        var pts = EvaluateNurbs2D(sp.Degree, isClosed, sp.ControlPoints, sp.Weights, sp.Knots, sp.FitPoints);
        if (pts == null || pts.Count < 2) return;

        var xs = new double[pts.Count];
        var ys = new double[pts.Count];
        var pb = CadBounds.Empty;
        for (int i = 0; i < pts.Count; i++)
        {
            mat.Transform(pts[i].X, pts[i].Y, out xs[i], out ys[i]);
            pb.Expand(xs[i], ys[i]);
        }
        scene.Polylines.Add(new CadPolylineItem
        {
            Xs = xs, Ys = ys, IsClosed = isClosed, IsFilled = false,
            StrokeColor = color, LayerIndex = layerIdx, LineWeight = lw, LineStyle = ls, EntityId = entityId, Bounds = pb
        });
        bounds.Expand(pb);
    }

    /// <summary>
    /// Exact De Boor rational/non-rational B-spline evaluator.
    /// Guarantees evaluation strictly inside valid knot support [knots[p], knots[n]] so closed/periodic splines
    /// NEVER drop to (0,0) origin spikes! Also handles FitPoints-only splines with chord-length C² cubic interpolation.
    /// </summary>
    private static List<(double X, double Y)>? EvaluateNurbs2D(
        int degree, bool isClosedOrPeriodic,
        IReadOnlyList<XYZ> rawCtrl, IReadOnlyList<double>? rawWeights, IReadOnlyList<double> rawKnots,
        IReadOnlyList<XYZ>? fitPts = null)
    {
        int nRaw = rawCtrl?.Count ?? 0;
        if (nRaw < 2)
        {
            if (fitPts == null || fitPts.Count < 2) return null;
            return EvaluateCubicFitSpline(fitPts, isClosedOrPeriodic);
        }

        int p = Math.Clamp(degree, 1, Math.Min(5, nRaw - 1));
        int n;
        double[] cx, cy, cw, knots;

        // Check whether rawKnots already form a complete knot vector for nRaw control points (clamped OR unclamped!)
        bool hasFullRawKnots = rawKnots != null && rawKnots.Count == nRaw + p + 1;

        if (isClosedOrPeriodic && !hasFullRawKnots)
        {
            // Wrap first p control points for periodic B-spline when knots are short/periodic (e.g. CPs=7, Knots=8)
            n = nRaw + p;
            cx = new double[n];
            cy = new double[n];
            cw = new double[n];
            for (int i = 0; i < n; i++)
            {
                int src = i % nRaw;
                cx[i] = rawCtrl![src].X;
                cy[i] = rawCtrl[src].Y;
                cw[i] = (rawWeights != null && src < rawWeights.Count && rawWeights[src] > 1e-9) ? rawWeights[src] : 1.0;
            }
            if (rawKnots != null && rawKnots.Count == n + p + 1)
            {
                knots = new double[rawKnots.Count];
                for (int i = 0; i < knots.Length; i++) knots[i] = rawKnots[i];
            }
            else
            {
                knots = new double[n + p + 1];
                for (int i = 0; i < knots.Length; i++) knots[i] = i;
            }
        }
        else
        {
            n = nRaw;
            cx = new double[n];
            cy = new double[n];
            cw = new double[n];
            for (int i = 0; i < n; i++)
            {
                cx[i] = rawCtrl![i].X;
                cy[i] = rawCtrl[i].Y;
                cw[i] = (rawWeights != null && i < rawWeights.Count && rawWeights[i] > 1e-9) ? rawWeights[i] : 1.0;
            }
            if (hasFullRawKnots)
            {
                knots = new double[rawKnots!.Count];
                for (int i = 0; i < knots.Length; i++) knots[i] = rawKnots[i];
            }
            else
            {
                knots = new double[n + p + 1];
                int interior = n - p;
                for (int i = 0; i < knots.Length; i++)
                {
                    if (i <= p) knots[i] = 0.0;
                    else if (i >= n) knots[i] = interior;
                    else knots[i] = i - p;
                }
            }
        }

        double uMin = knots[p];
        double uMax = knots[n];
        if (!double.IsFinite(uMin) || !double.IsFinite(uMax) || uMax <= uMin + 1e-12)
        {
            var fallback = new List<(double, double)>(nRaw);
            for (int i = 0; i < nRaw; i++) fallback.Add((rawCtrl![i].X, rawCtrl[i].Y));
            return fallback;
        }

        int samples = Math.Clamp(nRaw * 2, 16, 128);
        var result = new List<(double X, double Y)>(samples + 1);
        var dx = new double[p + 1];
        var dy = new double[p + 1];
        var dw = new double[p + 1];

        int stepEnd = isClosedOrPeriodic ? samples - 1 : samples;
        for (int s = 0; s <= stepEnd; s++)
        {
            // Evaluate exact left-limit at uMax (never blindly force cx[n-1], which breaks unclamped B-splines!)
            double u = (!isClosedOrPeriodic && s == samples)
                ? Math.BitDecrement(uMax)
                : uMin + (uMax - uMin) * ((double)s / samples);
            if (u >= uMax) u = Math.BitDecrement(uMax);

            // Find knot span k such that knots[k] <= u < knots[k + 1]
            int k = p;
            int hi = n - 1;
            while (k < hi)
            {
                int mid = (k + hi + 1) >> 1;
                if (knots[mid] <= u) k = mid; else hi = mid - 1;
            }

            // Homogeneous De Boor recursion
            for (int j = 0; j <= p; j++)
            {
                int idx = Math.Clamp(j + k - p, 0, n - 1);
                double wj = cw[idx];
                dx[j] = cx[idx] * wj;
                dy[j] = cy[idx] * wj;
                dw[j] = wj;
            }
            for (int r = 1; r <= p; r++)
            {
                for (int j = p; j >= r; j--)
                {
                    int left = j + k - p;
                    int right = j + 1 + k - r;
                    double denom = knots[right] - knots[left];
                    double alpha = Math.Abs(denom) > 1e-12 ? (u - knots[left]) / denom : 0.0;
                    double oma = 1.0 - alpha;
                    dx[j] = oma * dx[j - 1] + alpha * dx[j];
                    dy[j] = oma * dy[j - 1] + alpha * dy[j];
                    dw[j] = oma * dw[j - 1] + alpha * dw[j];
                }
            }

            double wFinal = Math.Abs(dw[p]) > 1e-12 ? dw[p] : 1.0;
            double px = dx[p] / wFinal;
            double py = dy[p] / wFinal;
            if (double.IsFinite(px) && double.IsFinite(py))
                result.Add((px, py));
        }

        return result.Count >= 2 ? result : null;
    }

    /// <summary>
    /// Exact AutoCAD-matching chord-length parameterized C² cubic spline interpolator for FitPoints-only DWG splines.
    /// Uses O(n) Thomas algorithm for open natural splines and Sherman-Morrison cyclic tridiagonal solver for closed loops.
    /// </summary>
    private static List<(double X, double Y)> EvaluateCubicFitSpline(IReadOnlyList<XYZ> rawPts, bool closedFlag)
    {
        var pts = new List<(double X, double Y)>(rawPts.Count);
        for (int i = 0; i < rawPts.Count; i++)
        {
            double x = rawPts[i].X, y = rawPts[i].Y;
            if (!double.IsFinite(x) || !double.IsFinite(y)) continue;
            if (pts.Count == 0 || double.Hypot(x - pts[^1].X, y - pts[^1].Y) > 1e-6)
                pts.Add((x, y));
        }
        if (pts.Count < 2) return pts;

        bool closedByEnds = pts.Count >= 3 && double.Hypot(pts[0].X - pts[^1].X, pts[0].Y - pts[^1].Y) < 1e-2;
        bool closed = closedFlag || closedByEnds;
        if (closed && closedByEnds)
            pts.RemoveAt(pts.Count - 1);

        int n = pts.Count;
        if (n == 2) return new List<(double, double)> { pts[0], pts[1] };

        int segs = closed ? n : n - 1;
        var h = new double[segs];
        for (int i = 0; i < segs; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            h[i] = Math.Max(1e-6, double.Hypot(b.X - a.X, b.Y - a.Y));
        }

        double[] mx, my;
        if (!closed)
        {
            mx = SolveNaturalCubicSecondDerivs(pts, h, isX: true);
            my = SolveNaturalCubicSecondDerivs(pts, h, isX: false);
        }
        else
        {
            mx = SolvePeriodicCubicSecondDerivs(pts, h, isX: true);
            my = SolvePeriodicCubicSecondDerivs(pts, h, isX: false);
        }

        int sub = Math.Clamp(128 / Math.Max(1, segs), 4, 14);
        var outPts = new List<(double X, double Y)>(segs * sub + 1);
        for (int i = 0; i < segs; i++)
        {
            int j = (i + 1) % n;
            double hi = h[i];
            double inv6h = 1.0 / (6.0 * hi);
            double x0 = pts[i].X, x1 = pts[j].X;
            double y0 = pts[i].Y, y1 = pts[j].Y;
            double mx0 = mx[i], mx1 = mx[j];
            double my0 = my[i], my1 = my[j];
            double ax = x0 / hi - mx0 * hi / 6.0;
            double bx = x1 / hi - mx1 * hi / 6.0;
            double ay = y0 / hi - my0 * hi / 6.0;
            double by = y1 / hi - my1 * hi / 6.0;

            for (int k = 0; k < sub; k++)
            {
                double t = hi * k / sub;
                double u = hi - t;
                double px = (mx0 * u * u * u + mx1 * t * t * t) * inv6h + ax * u + bx * t;
                double py = (my0 * u * u * u + my1 * t * t * t) * inv6h + ay * u + by * t;
                outPts.Add((px, py));
            }
        }
        if (!closed) outPts.Add(pts[n - 1]);
        return outPts;
    }

    private static double[] SolveNaturalCubicSecondDerivs(List<(double X, double Y)> pts, double[] h, bool isX)
    {
        int n = pts.Count;
        var m = new double[n];
        int k = n - 2;
        if (k <= 0) return m;

        var a = new double[k];
        var b = new double[k];
        var c = new double[k];
        var d = new double[k];
        for (int i = 0; i < k; i++)
        {
            double v0 = isX ? pts[i].X : pts[i].Y;
            double v1 = isX ? pts[i + 1].X : pts[i + 1].Y;
            double v2 = isX ? pts[i + 2].X : pts[i + 2].Y;
            a[i] = h[i];
            b[i] = 2.0 * (h[i] + h[i + 1]);
            c[i] = h[i + 1];
            d[i] = 6.0 * ((v2 - v1) / h[i + 1] - (v1 - v0) / h[i]);
        }
        double[] sol = SolveTridiagonal(a, b, c, d);
        for (int i = 0; i < k; i++) m[i + 1] = sol[i];
        return m;
    }

    private static double[] SolvePeriodicCubicSecondDerivs(List<(double X, double Y)> pts, double[] h, bool isX)
    {
        int n = pts.Count;
        var a = new double[n];
        var b = new double[n];
        var c = new double[n];
        var d = new double[n];
        for (int i = 0; i < n; i++)
        {
            int prev = (i - 1 + n) % n;
            int next = (i + 1) % n;
            double vPrev = isX ? pts[prev].X : pts[prev].Y;
            double vCurr = isX ? pts[i].X : pts[i].Y;
            double vNext = isX ? pts[next].X : pts[next].Y;
            a[i] = h[prev];
            b[i] = 2.0 * (h[prev] + h[i]);
            c[i] = h[i];
            d[i] = 6.0 * ((vNext - vCurr) / h[i] - (vCurr - vPrev) / h[prev]);
        }

        double gamma = -b[0];
        var bb = (double[])b.Clone();
        bb[0] -= gamma;
        bb[n - 1] -= (a[0] * c[n - 1]) / gamma;

        var u = new double[n];
        u[0] = gamma;
        u[n - 1] = c[n - 1];

        double[] y = SolveTridiagonal(a, bb, c, d);
        double[] z = SolveTridiagonal(a, bb, c, u);

        double vDotY = y[0] + (a[0] / gamma) * y[n - 1];
        double vDotZ = z[0] + (a[0] / gamma) * z[n - 1];
        double fact = Math.Abs(1.0 + vDotZ) > 1e-12 ? vDotY / (1.0 + vDotZ) : 0.0;

        var sol = new double[n];
        for (int i = 0; i < n; i++) sol[i] = y[i] - fact * z[i];
        return sol;
    }

    private static double[] SolveTridiagonal(double[] a, double[] b, double[] c, double[] d)
    {
        int n = b.Length;
        var cp = new double[n];
        var dp = new double[n];
        double denom = Math.Abs(b[0]) > 1e-12 ? b[0] : 1e-12;
        cp[0] = c[0] / denom;
        dp[0] = d[0] / denom;
        for (int i = 1; i < n; i++)
        {
            double den = b[i] - a[i] * cp[i - 1];
            if (Math.Abs(den) < 1e-12) den = 1e-12;
            cp[i] = (i < n - 1) ? c[i] / den : 0.0;
            dp[i] = (d[i] - a[i] * dp[i - 1]) / den;
        }
        var x = new double[n];
        x[n - 1] = dp[n - 1];
        for (int i = n - 2; i >= 0; i--)
            x[i] = dp[i] - cp[i] * x[i + 1];
        return x;
    }

    private static bool TryTransformPatternLine(CadHatchPatternLine src, in Matrix2D mat, out CadHatchPatternLine result)
    {
        mat.Transform(src.BaseX, src.BaseY, out double bx, out double by);
        double vx = mat.A * src.DirX + mat.C * src.DirY;
        double vy = mat.B * src.DirX + mat.D * src.DirY;
        double dirLen = double.Hypot(vx, vy);
        double ox = mat.A * src.OffX + mat.C * src.OffY;
        double oy = mat.B * src.OffX + mat.D * src.OffY;
        if (dirLen < 1e-9 || !double.IsFinite(bx) || !double.IsFinite(by) || !double.IsFinite(ox) || !double.IsFinite(oy))
        {
            result = null!;
            return false;
        }
        double ux = vx / dirLen, uy = vy / dirLen;
        double[]? dashes = null;
        if (src.Dashes != null && src.Dashes.Length > 0)
        {
            dashes = new double[src.Dashes.Length];
            for (int i = 0; i < dashes.Length; i++) dashes[i] = src.Dashes[i] * dirLen;
        }
        result = new CadHatchPatternLine
        {
            BaseX = bx, BaseY = by, DirX = ux, DirY = uy, OffX = ox, OffY = oy, Dashes = dashes
        };
        return true;
    }

    private static void EmitHatch(
        Hatch hatch, in Matrix2D mat, CadColor color, int layerIdx, float lw, int entityId,
        CadLayoutScene scene, ref CadBounds bounds)
    {
        bool solid = hatch.IsSolid || (hatch.Pattern?.Name?.Equals("SOLID", StringComparison.OrdinalIgnoreCase) ?? false);

        CadHatchPatternLine[]? patLines = null;
        if (!solid && hatch.Pattern != null && hatch.Pattern.Lines.Count > 0)
        {
            var list = new List<CadHatchPatternLine>(hatch.Pattern.Lines.Count);
            foreach (var pl in hatch.Pattern.Lines)
            {
                double cosA = Math.Cos(pl.Angle), sinA = Math.Sin(pl.Angle);
                double[]? rawDashes = pl.DashLengths.Count > 0 ? pl.DashLengths.ToArray() : null;
                var localLine = new CadHatchPatternLine
                {
                    BaseX = pl.BasePoint.X,
                    BaseY = pl.BasePoint.Y,
                    DirX = cosA,
                    DirY = sinA,
                    OffX = pl.Offset.X,
                    OffY = pl.Offset.Y,
                    Dashes = rawDashes
                };
                if (TryTransformPatternLine(localLine, mat, out var worldLine))
                {
                    double perp = Math.Abs(-worldLine.DirY * worldLine.OffX + worldLine.DirX * worldLine.OffY);
                    if (perp > 1e-6) list.Add(worldLine);
                }
            }
            if (list.Count > 0) patLines = list.ToArray();
        }

        // Solid hatches render crisp and vivid (alpha 195); patterned hatches draw exact clipped lines (fallback tint only if no lines)
        byte alpha = solid ? (byte)195 : (patLines != null ? (byte)0 : (byte)36);

        // Collect all loops of this Hatch into ONE compound polyline item so island holes punch out cleanly!
        var loopsX = new List<double[]>(hatch.Paths.Count);
        var loopsY = new List<double[]>(hatch.Paths.Count);
        var combinedBounds = CadBounds.Empty;

        foreach (var path in hatch.Paths)
        {
            var px = new List<double>();
            var py = new List<double>();
            var bulges = new List<double>();

            foreach (var edge in path.Edges)
            {
                switch (edge)
                {
                    case Hatch.BoundaryPath.Polyline pl:
                        foreach (var v in pl.Vertices)
                        {
                            px.Add(v.X); py.Add(v.Y); bulges.Add(v.Z);
                        }
                        break;
                    case Hatch.BoundaryPath.Line ln:
                        if (px.Count == 0 || double.Hypot(px[^1] - ln.Start.X, py[^1] - ln.Start.Y) > 1e-2)
                        {
                            px.Add(ln.Start.X); py.Add(ln.Start.Y); bulges.Add(0);
                        }
                        px.Add(ln.End.X); py.Add(ln.End.Y); bulges.Add(0);
                        break;
                    case Hatch.BoundaryPath.Arc arc:
                    {
                        double a0 = arc.StartAngle, a1 = arc.EndAngle;
                        double sweep;
                        if (arc.CounterClockWise)
                        {
                            while (a1 <= a0) a1 += Math.PI * 2;
                            sweep = a1 - a0;
                        }
                        else
                        {
                            double s0 = Math.PI * 2 - a0;
                            double s1 = Math.PI * 2 - a1;
                            while (s1 >= s0) s1 -= Math.PI * 2;
                            a0 = s0;
                            sweep = s1 - s0;
                        }
                        int segs = Math.Clamp((int)Math.Ceiling(Math.Abs(sweep) * 16 / Math.PI), 6, 32);
                        for (int i = 0; i <= segs; i++)
                        {
                            double ang = a0 + sweep * i / segs;
                            px.Add(arc.Center.X + arc.Radius * Math.Cos(ang));
                            py.Add(arc.Center.Y + arc.Radius * Math.Sin(ang));
                            bulges.Add(0);
                        }
                        break;
                    }
                    case Hatch.BoundaryPath.Ellipse el:
                    {
                        double ax = el.MajorAxisEndPoint.X, ay = el.MajorAxisEndPoint.Y;
                        double a = double.Hypot(ax, ay);
                        if (a < 1e-6) break;
                        double b = a * el.RadiusRatio;
                        double rot = Math.Atan2(ay, ax);
                        double cosR = Math.Cos(rot), sinR = Math.Sin(rot);
                        double t0 = el.StartAngle, t1 = el.EndAngle;
                        double sweep;
                        if (el.CounterClockWise)
                        {
                            while (t1 <= t0) t1 += Math.PI * 2;
                            sweep = t1 - t0;
                        }
                        else
                        {
                            double s0 = Math.PI * 2 - t0, s1 = Math.PI * 2 - t1;
                            while (s1 >= s0) s1 -= Math.PI * 2;
                            t0 = s0; sweep = s1 - s0;
                        }
                        int segs = Math.Clamp((int)Math.Ceiling(Math.Abs(sweep) * 16 / Math.PI), 8, 32);
                        for (int i = 0; i <= segs; i++)
                        {
                            double t = t0 + sweep * i / segs;
                            double ex = a * Math.Cos(t), ey = b * Math.Sin(t);
                            px.Add(el.Center.X + ex * cosR - ey * sinR);
                            py.Add(el.Center.Y + ex * sinR + ey * cosR);
                            bulges.Add(0);
                        }
                        break;
                    }
                    case Hatch.BoundaryPath.Spline hsp:
                    {
                        List<double>? weights = hsp.IsRational
                            ? hsp.ControlPoints.Select(c => c.Z > 1e-9 ? c.Z : 1.0).ToList()
                            : null;
                        List<XYZ>? fits = hsp.FitPoints.Count >= 2
                            ? hsp.FitPoints.Select(f => new XYZ(f.X, f.Y, 0)).ToList()
                            : null;
                        var spPts = EvaluateNurbs2D(hsp.Degree, hsp.IsPeriodic, hsp.ControlPoints, weights, hsp.Knots, fits);
                        if (spPts != null)
                        {
                            foreach (var pt in spPts)
                            {
                                px.Add(pt.X); py.Add(pt.Y); bulges.Add(0);
                            }
                        }
                        break;
                    }
                }
            }

            if (px.Count < 3) continue;
            TArchArchitectureDecoder.ExpandBulgePolygon(px, py, bulges, true, out double[] lxs, out double[] lys);
            TransformPolyline(lxs, lys, mat, out double[] wxs, out double[] wys, out CadBounds pb);
            loopsX.Add(wxs);
            loopsY.Add(wys);
            combinedBounds.Expand(pb);
        }

        if (loopsX.Count == 0) return;

        double[][]? subX = loopsX.Count > 1 ? loopsX.Skip(1).ToArray() : null;
        double[][]? subY = loopsY.Count > 1 ? loopsY.Skip(1).ToArray() : null;
        scene.Polylines.Add(new CadPolylineItem
        {
            Xs = loopsX[0], Ys = loopsY[0], SubContourXs = subX, SubContourYs = subY,
            IsClosed = true, IsFilled = true, NoStroke = true,
            IgnoreIslands = hatch.Style == HatchStyleType.Ignore,
            HatchPatternLines = patLines,
            HatchPatternName = solid ? "SOLID" : (hatch.Pattern?.Name ?? "ANSI31"),
            HatchPatternScale = hatch.PatternScale * Math.Max(1e-6, mat.AvgScale),
            HatchPatternAngleRad = hatch.PatternAngle + mat.RotationRad,
            StrokeColor = color, FillColor = color, FillAlpha = alpha,
            LayerIndex = layerIdx, LineWeight = lw * 0.65f, EntityId = entityId, Bounds = combinedBounds
        });
        bounds.Expand(combinedBounds);
    }

    private static void EmitWipeout(
        Wipeout w, in Matrix2D mat, CadColor color, int layerIdx, float lw, int entityId,
        CadLayoutScene scene, ref CadBounds bounds)
    {
        if (w.ClipBoundaryVertices.Count < 3) return;
        int n = w.ClipBoundaryVertices.Count;
        var wxs = new double[n];
        var wys = new double[n];
        var pb = CadBounds.Empty;
        for (int i = 0; i < n; i++)
        {
            double u = w.ClipBoundaryVertices[i].X + 0.5;
            double v = 0.5 - w.ClipBoundaryVertices[i].Y;
            double lx = w.InsertPoint.X + w.UVector.X * u + w.VVector.X * v;
            double ly = w.InsertPoint.Y + w.UVector.Y * u + w.VVector.Y * v;
            mat.Transform(lx, ly, out wxs[i], out wys[i]);
            pb.Expand(wxs[i], wys[i]);
        }
        scene.HasMasks = true;
        scene.Polylines.Add(new CadPolylineItem
        {
            Xs = wxs, Ys = wys, IsClosed = true, IsFilled = true, IsMask = true,
            StrokeColor = color, FillColor = color, FillAlpha = 255,
            LayerIndex = layerIdx, LineWeight = lw * 0.5f, EntityId = entityId, Bounds = pb
        });
        bounds.Expand(pb);
    }

    private static void EmitRasterImageFrame(
        RasterImage img, in Matrix2D mat, CadColor color, int layerIdx, float lw, int entityId,
        CadLayoutScene scene, ref CadBounds bounds)
    {
        double sx = img.Size.X > 1e-4 ? img.Size.X : 1.0;
        double sy = img.Size.Y > 1e-4 ? img.Size.Y : 1.0;
        double ux = img.UVector.X * sx, uy = img.UVector.Y * sx;
        double vx = img.VVector.X * sy, vy = img.VVector.Y * sy;
        if (double.Hypot(ux, uy) < 1e-4 || double.Hypot(vx, vy) < 1e-4) return;

        var wxs = new double[4];
        var wys = new double[4];
        mat.Transform(img.InsertPoint.X, img.InsertPoint.Y, out wxs[0], out wys[0]);
        mat.Transform(img.InsertPoint.X + ux, img.InsertPoint.Y + uy, out wxs[1], out wys[1]);
        mat.Transform(img.InsertPoint.X + ux + vx, img.InsertPoint.Y + uy + vy, out wxs[2], out wys[2]);
        mat.Transform(img.InsertPoint.X + vx, img.InsertPoint.Y + vy, out wxs[3], out wys[3]);
        var pb = CadBounds.Empty;
        for (int i = 0; i < 4; i++) pb.Expand(wxs[i], wys[i]);

        scene.Polylines.Add(new CadPolylineItem
        {
            Xs = wxs, Ys = wys, IsClosed = true, IsFilled = true,
            StrokeColor = color, FillColor = color, FillAlpha = 14,
            LayerIndex = layerIdx, LineWeight = lw, LineStyle = CadLineStyle.Dashed, EntityId = entityId, Bounds = pb
        });
        bounds.Expand(pb);

        string? fn = img.Definition?.FileName;
        if (!string.IsNullOrWhiteSpace(fn))
        {
            string label = Path.GetFileName(fn);
            double frameW = double.Hypot(wxs[1] - wxs[0], wys[1] - wys[0]);
            double frameH = double.Hypot(wxs[3] - wxs[0], wys[3] - wys[0]);
            string display = $"[图像: {label}]";
            double th = Math.Min(Math.Min(frameW, frameH) * 0.08, frameW * 0.82 / Math.Max(6, display.Length * 0.72));
            th = Math.Clamp(th, 12.0, 1600.0);
            double cx = (wxs[0] + wxs[2]) * 0.5;
            double cy = (wys[0] + wys[2]) * 0.5;
            var tb = CadBounds.Empty;
            tb.Expand(cx - th * display.Length * 0.4, cy - th);
            tb.Expand(cx + th * display.Length * 0.4, cy + th);
            scene.Texts.Add(new CadTextItem
            {
                X = cx, Y = cy, Text = display, Height = th, RotationDeg = 0f,
                HAlign = 1, VAlign = 1, WidthFactor = 0.8f, Color = color, LayerIndex = layerIdx,
                EntityId = entityId, Bounds = tb
            });
        }
    }

    private static void ExtractViewportClipPolygon(Entity? boundary, out double[]? clipXs, out double[]? clipYs)
    {
        clipXs = null;
        clipYs = null;
        if (boundary == null) return;

        switch (boundary)
        {
            case LwPolyline lwp when lwp.Vertices.Count >= 3:
            {
                var px = lwp.Vertices.Select(v => v.Location.X).ToList();
                var py = lwp.Vertices.Select(v => v.Location.Y).ToList();
                var bulges = lwp.Vertices.Select(v => v.Bulge).ToList();
                TArchArchitectureDecoder.ExpandBulgePolygon(px, py, bulges, true, out clipXs, out clipYs);
                break;
            }
            case Polyline2D p2d:
            {
                var verts = p2d.Vertices.ToList();
                if (verts.Count < 3) break;
                var px = verts.Select(v => v.Location.X).ToList();
                var py = verts.Select(v => v.Location.Y).ToList();
                var bulges = verts.Select(v => v.Bulge).ToList();
                TArchArchitectureDecoder.ExpandBulgePolygon(px, py, bulges, true, out clipXs, out clipYs);
                break;
            }
            case Circle c when c.Radius > 1e-4:
            {
                const int steps = 48;
                clipXs = new double[steps];
                clipYs = new double[steps];
                for (int i = 0; i < steps; i++)
                {
                    double a = i * Math.PI * 2.0 / steps;
                    clipXs[i] = c.Center.X + c.Radius * Math.Cos(a);
                    clipYs[i] = c.Center.Y + c.Radius * Math.Sin(a);
                }
                break;
            }
        }
    }

    private static void TransformPolyline(double[] lxs, double[] lys, in Matrix2D mat, out double[] wxs, out double[] wys, out CadBounds pb)
    {
        wxs = new double[lxs.Length];
        wys = new double[lys.Length];
        pb = CadBounds.Empty;
        for (int i = 0; i < lxs.Length; i++)
        {
            mat.Transform(lxs[i], lys[i], out wxs[i], out wys[i]);
            pb.Expand(wxs[i], wys[i]);
        }
    }

    private static CadColor ConvertCadColor(Color cadColor, CadColor? layerColor, CadColor? blockColor)
    {
        if (cadColor.IsByLayer && layerColor.HasValue)
            return layerColor.Value;
        if (cadColor.IsByBlock && blockColor.HasValue)
            return blockColor.Value;
        if (cadColor.IsTrueColor)
            return CadColor.FromRgb(cadColor.R, cadColor.G, cadColor.B);
        short idx = cadColor.Index;
        if (idx < 0) idx = (short)-idx;
        if (idx == 0 && blockColor.HasValue) return blockColor.Value;
        if (idx == 256 && layerColor.HasValue) return layerColor.Value;
        if (idx == 0 || idx > 255) idx = 7;
        return CadColor.FromAci(idx);
    }

    private static void EmitWideOrPlainPolyline(
        List<double> px, List<double> py, List<double> bulges, bool isClosed,
        double constantWidth, List<double>? startWidths, List<double>? endWidths,
        in Matrix2D mat, CadColor color, int layerIdx, float lw, CadLineStyle ls, int entityId,
        CadLayoutScene scene, ref CadBounds bounds)
    {
        double matScale = Math.Max(1e-6, mat.AvgScale);

        // Case 1: Per-vertex variable width (e.g. tapered arrows SW=0..EW=40 or mixed-width segments)
        if (startWidths != null && endWidths != null)
        {
            int n = px.Count;
            int segCount = isClosed ? n : n - 1;
            // Check if all non-zero widths are uniform -> treat as clean ConstantWidth!
            bool uniformVar = true;
            double firstW = startWidths[0];
            for (int i = 0; i < segCount; i++)
            {
                if (Math.Abs(startWidths[i] - firstW) > 1e-3 || Math.Abs(endWidths[i] - firstW) > 1e-3)
                {
                    uniformVar = false;
                    break;
                }
            }
            if (uniformVar && firstW > 1e-4)
            {
                constantWidth = firstW;
            }
            else if (!uniformVar)
            {
                // Emit exact tapered ribbon quads + curved segments
                for (int i = 0; i < segCount; i++)
                {
                    int j = (i + 1) % n;
                    double w0 = (startWidths[i] > 1e-5 ? startWidths[i] : constantWidth) * matScale;
                    double w1 = (endWidths[i] > 1e-5 ? endWidths[i] : constantWidth) * matScale;

                    var spx = new List<double> { px[i], px[j] };
                    var spy = new List<double> { py[i], py[j] };
                    var sb = new List<double> { bulges[i], 0 };
                    TArchArchitectureDecoder.ExpandBulgePolygon(spx, spy, sb, false, out double[] lxs, out double[] lys);
                    TransformPolyline(lxs, lys, mat, out double[] wxs, out double[] wys, out CadBounds pb);

                    if (w0 <= 1e-4 && w1 <= 1e-4)
                    {
                        scene.Polylines.Add(new CadPolylineItem
                        {
                            Xs = wxs, Ys = wys, IsClosed = false, IsFilled = false,
                            StrokeColor = color, LayerIndex = layerIdx, LineWeight = lw, LineStyle = ls,
                            EntityId = entityId, Bounds = pb
                        });
                        bounds.Expand(pb);
                    }
                    else if (Math.Abs(w0 - w1) <= 1e-3)
                    {
                        if (pb.IsValid)
                        {
                            pb.Expand(pb.MinX - w0 * 0.5, pb.MinY - w0 * 0.5);
                            pb.Expand(pb.MaxX + w0 * 0.5, pb.MaxY + w0 * 0.5);
                        }
                        scene.Polylines.Add(new CadPolylineItem
                        {
                            Xs = wxs, Ys = wys, IsClosed = false, IsFilled = false,
                            StrokeColor = color, LayerIndex = layerIdx, LineWeight = lw, WorldWidth = w0, LineStyle = ls,
                            EntityId = entityId, Bounds = pb
                        });
                        bounds.Expand(pb);
                    }
                    else
                    {
                        // Build tapered filled polygon along the sub-segments (exact AutoCAD arrow / ribbon!)
                        int m = wxs.Length;
                        var qx = new double[m * 2];
                        var qy = new double[m * 2];
                        var qb = CadBounds.Empty;
                        for (int k = 0; k < m; k++)
                        {
                            double t = m > 1 ? (double)k / (m - 1) : 0;
                            double hw = (w0 * (1.0 - t) + w1 * t) * 0.5;
                            int k0 = Math.Max(0, k - 1), k1 = Math.Min(m - 1, k + 1);
                            double dx = wxs[k1] - wxs[k0], dy = wys[k1] - wys[k0];
                            double dl = double.Hypot(dx, dy);
                            double nx = dl > 1e-9 ? -dy / dl : 0;
                            double ny = dl > 1e-9 ? dx / dl : 0;
                            qx[k] = wxs[k] + nx * hw;
                            qy[k] = wys[k] + ny * hw;
                            qx[m * 2 - 1 - k] = wxs[k] - nx * hw;
                            qy[m * 2 - 1 - k] = wys[k] - ny * hw;
                            qb.Expand(qx[k], qy[k]);
                            qb.Expand(qx[m * 2 - 1 - k], qy[m * 2 - 1 - k]);
                        }
                        scene.Polylines.Add(new CadPolylineItem
                        {
                            Xs = qx, Ys = qy, IsClosed = true, IsFilled = true,
                            StrokeColor = color, FillColor = color, FillAlpha = 255,
                            LayerIndex = layerIdx, LineWeight = lw, LineStyle = CadLineStyle.Solid,
                            EntityId = entityId, Bounds = qb
                        });
                        bounds.Expand(qb);
                    }
                }
                return;
            }
        }

        // Case 2: Uniform ConstantWidth or plain hairline polyline
        TArchArchitectureDecoder.ExpandBulgePolygon(px, py, bulges, isClosed, out double[] allLxs, out double[] allLys);
        TransformPolyline(allLxs, allLys, mat, out double[] allWxs, out double[] allWys, out CadBounds allPb);
        double worldW = constantWidth > 1e-4 ? constantWidth * matScale : 0.0;
        if (worldW > 0 && allPb.IsValid)
        {
            allPb.Expand(allPb.MinX - worldW * 0.5, allPb.MinY - worldW * 0.5);
            allPb.Expand(allPb.MaxX + worldW * 0.5, allPb.MaxY + worldW * 0.5);
        }
        scene.Polylines.Add(new CadPolylineItem
        {
            Xs = allWxs, Ys = allWys, IsClosed = isClosed, IsFilled = false,
            StrokeColor = color, LayerIndex = layerIdx, LineWeight = lw, WorldWidth = worldW, LineStyle = ls,
            EntityId = entityId, Bounds = allPb
        });
        bounds.Expand(allPb);
    }

    private static float ResolveLineWeight(Entity ent, Layer? effectiveLayer, float blockLineWeight)
    {
        LineWeightType lw = ent.LineWeight;
        if (lw == LineWeightType.ByBlock)
            return blockLineWeight;
        if (lw == LineWeightType.ByLayer && effectiveLayer != null)
            lw = effectiveLayer.LineWeight;

        int w = (int)lw;
        if (w <= 0) return 0.25f;
        return Math.Clamp(w / 100.0f, 0.09f, 2.11f);
    }

    private static CadLineStyle ResolveLineStyle(Entity ent, Layer? effectiveLayer, CadLineStyle blockLineStyle)
    {
        string? lt = ent.LineType?.Name;
        if (!string.IsNullOrWhiteSpace(lt) && lt.Equals("ByBlock", StringComparison.OrdinalIgnoreCase))
            return blockLineStyle;
        if (string.IsNullOrWhiteSpace(lt) || lt.Equals("ByLayer", StringComparison.OrdinalIgnoreCase))
            lt = effectiveLayer?.LineType?.Name;
        return CadTextFormatter.ParseLineStyle(lt);
    }

    private static double NormalizePosDeg(double deg)
    {
        deg %= 360.0;
        if (deg < 0) deg += 360.0;
        return deg;
    }

    private static string GetFriendlyTypeName(Entity ent) => ent switch
    {
        Line => "直线 (LINE)",
        LwPolyline or Polyline2D => "多段线 (POLYLINE)",
        Arc => "圆弧 (ARC)",
        Circle => "圆 (CIRCLE)",
        TextEntity => "单行文字 (TEXT)",
        MText => "多行文字 (MTEXT)",
        Dimension => "标注 (DIMENSION)",
        Insert ins => $"图块参照 ({ins.Block?.Name ?? "INSERT"})",
        Hatch => "填充 (HATCH)",
        Ellipse => "椭圆 (ELLIPSE)",
        Spline => "样条曲线 (SPLINE)",
        _ => ent.ObjectName
    };

    private static void PopulateStandardProperties(Entity ent, CadEntityMetadata meta)
    {
        switch (ent)
        {
            case Line l:
                meta.Properties["起点"] = $"({l.StartPoint.X:F1}, {l.StartPoint.Y:F1})";
                meta.Properties["终点"] = $"({l.EndPoint.X:F1}, {l.EndPoint.Y:F1})";
                meta.Properties["长度"] = $"{double.Hypot(l.EndPoint.X - l.StartPoint.X, l.EndPoint.Y - l.StartPoint.Y):F2} mm";
                break;
            case Arc a:
                meta.Properties["圆心"] = $"({a.Center.X:F1}, {a.Center.Y:F1})";
                meta.Properties["半径"] = $"{a.Radius:F2} mm";
                break;
            case Circle c:
                meta.Properties["圆心"] = $"({c.Center.X:F1}, {c.Center.Y:F1})";
                meta.Properties["半径"] = $"{c.Radius:F2} mm";
                break;
            case TextEntity t:
                meta.Properties["文字内容"] = CadTextFormatter.DecodeCadText(t.Value);
                meta.Properties["字高"] = $"{t.Height:F1} mm";
                break;
            case MText mt:
                meta.Properties["文字内容"] = CadTextFormatter.DecodeCadText(mt.Value, true);
                meta.Properties["字高"] = $"{mt.Height:F1} mm";
                break;
            case Insert ins:
                meta.Properties["块名"] = ins.Block?.Name ?? "-";
                meta.Properties["插入点"] = $"({ins.InsertPoint.X:F1}, {ins.InsertPoint.Y:F1})";
                meta.Properties["缩放"] = $"({ins.XScale:F2}, {ins.YScale:F2})";
                break;
            case LwPolyline pl:
                meta.Properties["顶点数"] = pl.Vertices.Count.ToString();
                meta.Properties["闭合"] = pl.IsClosed ? "是" : "否";
                break;
        }
    }
}
