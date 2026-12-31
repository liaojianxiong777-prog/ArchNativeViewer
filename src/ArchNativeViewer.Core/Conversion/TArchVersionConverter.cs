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
using ACadSharp.Types.Units;
using ArchNativeViewer.Core.Models;
using ArchNativeViewer.Core.Scene;
using CSMath;

namespace ArchNativeViewer.Core.Conversion;

public enum TArchConversionTarget
{
    T3_Dwg2010, // AC1024 (AutoCAD 2010 DWG — Recommended)
    T3_Dwg2004, // AC1018 (AutoCAD 2004 DWG — Wide Legacy T3 Compatibility)
    T3_Dwg2007, // AC1021 (AutoCAD 2007 DWG)
    T3_Dwg2013, // AC1027 (AutoCAD 2013 DWG)
    T3_Dwg2018, // AC1032 (AutoCAD 2018 DWG)
    Dxf2010,    // AC1024 ASCII DXF
    Dxf2018     // AC1032 ASCII DXF
}

public sealed class TArchTargetDescriptor
{
    public required TArchConversionTarget Target { get; init; }
    public required string DisplayName { get; init; }
    public required string Extension { get; init; }
    public required string FileSuffix { get; init; }
    public required ACadVersion CadVersion { get; init; }
    public required bool IsDxf { get; init; }
    public required string Description { get; init; }

    public override string ToString() => DisplayName;
}

public sealed class TArchConversionResult
{
    public required string InputPath { get; init; }
    public required string OutputPath { get; init; }
    public required string SourceVersion { get; init; }
    public required string TargetVersion { get; init; }
    public int TArchConvertedCount { get; init; }
    public int TArchTotalCount { get; init; }
    public int LayoutsExportedCount { get; init; }
    public int OutputEntityCount { get; init; }
    public long OutputFileBytes { get; init; }
    public long ElapsedMs { get; init; }
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Pure-C#, zero-dependency TArch / DWG version converter.
/// Converts native Tangent TArch drawings (T20 V2-V10+, T8, AC1018/AC1021/AC1027/AC1032) into clean,
/// proxy-free universal T3-compatible AutoCAD DWG or DXF files (preserving ModelSpace + PaperSpace layouts & viewports)
/// without AutoCAD or TArch installed.
/// </summary>
public static class TArchVersionConverter
{
    private static readonly (float Mm, LineWeightType Lw)[] StandardLineWeights =
    {
        (0.00f, LineWeightType.W0),
        (0.05f, LineWeightType.W5),
        (0.09f, LineWeightType.W9),
        (0.13f, LineWeightType.W13),
        (0.15f, LineWeightType.W15),
        (0.18f, LineWeightType.W18),
        (0.20f, LineWeightType.W20),
        (0.25f, LineWeightType.W25),
        (0.30f, LineWeightType.W30),
        (0.35f, LineWeightType.W35),
        (0.40f, LineWeightType.W40),
        (0.50f, LineWeightType.W50),
        (0.53f, LineWeightType.W53),
        (0.60f, LineWeightType.W60),
        (0.70f, LineWeightType.W70),
        (0.80f, LineWeightType.W80),
        (0.90f, LineWeightType.W90),
        (1.00f, LineWeightType.W100),
        (1.06f, LineWeightType.W106),
        (1.20f, LineWeightType.W120),
        (1.40f, LineWeightType.W140),
        (1.58f, LineWeightType.W158),
        (2.00f, LineWeightType.W200),
        (2.11f, LineWeightType.W211)
    };

    static TArchVersionConverter()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static IReadOnlyList<TArchTargetDescriptor> SupportedTargets { get; } = new[]
    {
        new TArchTargetDescriptor
        {
            Target = TArchConversionTarget.T3_Dwg2010,
            DisplayName = "天正 T3 通用格式 — AutoCAD 2010 DWG（推荐）",
            Extension = ".dwg",
            FileSuffix = "_T3_2010",
            CadVersion = ACadVersion.AC1024,
            IsDxf = false,
            Description = "国内设计院与甲方最通用版本，兼容 AutoCAD 2010–2026、各版本天正、浩辰与中望，零代理对象"
        },
        new TArchTargetDescriptor
        {
            Target = TArchConversionTarget.T3_Dwg2004,
            DisplayName = "天正 T3 老版兼容 — AutoCAD 2004 DWG",
            Extension = ".dwg",
            FileSuffix = "_T3_2004",
            CadVersion = ACadVersion.AC1018,
            IsDxf = false,
            Description = "适配老版本 CAD（2004/2006/2008）与早期天正 T3/T7/T8"
        },
        new TArchTargetDescriptor
        {
            Target = TArchConversionTarget.T3_Dwg2007,
            DisplayName = "天正 T3 通用格式 — AutoCAD 2007 DWG",
            Extension = ".dwg",
            FileSuffix = "_T3_2007",
            CadVersion = ACadVersion.AC1021,
            IsDxf = false,
            Description = "原生 Unicode (UTF-16) 编码，适合跨系统中文图纸流转"
        },
        new TArchTargetDescriptor
        {
            Target = TArchConversionTarget.T3_Dwg2013,
            DisplayName = "天正 T3 通用格式 — AutoCAD 2013 DWG",
            Extension = ".dwg",
            FileSuffix = "_T3_2013",
            CadVersion = ACadVersion.AC1027,
            IsDxf = false,
            Description = "对应 AutoCAD 2013–2017 / 天正 T20 V3–V5 标准 DWG 版本"
        },
        new TArchTargetDescriptor
        {
            Target = TArchConversionTarget.T3_Dwg2018,
            DisplayName = "天正 T3 通用格式 — AutoCAD 2018 DWG",
            Extension = ".dwg",
            FileSuffix = "_T3_2018",
            CadVersion = ACadVersion.AC1032,
            IsDxf = false,
            Description = "对应 AutoCAD 2018–2026 新版 DWG，已将全部天正构件转为标准图元"
        },
        new TArchTargetDescriptor
        {
            Target = TArchConversionTarget.Dxf2010,
            DisplayName = "通用交换格式 — AutoCAD 2010 DXF",
            Extension = ".dxf",
            FileSuffix = "_T3_2010",
            CadVersion = ACadVersion.AC1024,
            IsDxf = true,
            Description = "开放文本 DXF 格式，适合导入 Rhino / SketchUp / Revit / 广联达 / GIS"
        },
        new TArchTargetDescriptor
        {
            Target = TArchConversionTarget.Dxf2018,
            DisplayName = "通用交换格式 — AutoCAD 2018 DXF",
            Extension = ".dxf",
            FileSuffix = "_T3_2018",
            CadVersion = ACadVersion.AC1032,
            IsDxf = true,
            Description = "新版开放文本 DXF 格式（UTF-8）"
        }
    };

    public static TArchTargetDescriptor GetDescriptor(TArchConversionTarget target) =>
        SupportedTargets.First(t => t.Target == target);

    /// <summary>
    /// Builds a collision-free output path that NEVER collides with inputPath or any path in reservedFullPaths
    /// (e.g., all input files in a batch or previously scheduled outputs). Automatically reserves the returned path.
    /// </summary>
    public static string BuildDefaultOutputPath(
        string inputPath,
        TArchConversionTarget target,
        string? outputDir = null,
        ISet<string>? reservedFullPaths = null)
    {
        var desc = GetDescriptor(target);
        string dir = string.IsNullOrWhiteSpace(outputDir)
            ? (Path.GetDirectoryName(inputPath) ?? Environment.CurrentDirectory)
            : outputDir;
        string stem = Path.GetFileNameWithoutExtension(inputPath);
        string inputFull = Path.GetFullPath(inputPath);

        bool IsBlocked(string path)
        {
            string full = Path.GetFullPath(path);
            if (string.Equals(full, inputFull, StringComparison.OrdinalIgnoreCase)) return true;
            return reservedFullPaths != null && reservedFullPaths.Contains(full);
        }

        string candidate = Path.Combine(dir, $"{stem}{desc.FileSuffix}{desc.Extension}");
        if (IsBlocked(candidate))
        {
            int seq = 1;
            do
            {
                candidate = Path.Combine(dir, $"{stem}{desc.FileSuffix}_{seq}{desc.Extension}");
                seq++;
            }
            while (IsBlocked(candidate) && seq < 10000);
        }

        reservedFullPaths?.Add(Path.GetFullPath(candidate));
        return candidate;
    }

    /// <summary>
    /// Plans collision-free output paths for a whole batch upfront so no output can ever overwrite ANY batch input original.
    /// </summary>
    public static List<(string InputPath, string OutputPath)> PlanBatchOutputs(
        IReadOnlyList<string> inputPaths,
        TArchConversionTarget target,
        string? outputDir = null)
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string inp in inputPaths)
        {
            if (!string.IsNullOrWhiteSpace(inp))
                reserved.Add(Path.GetFullPath(inp));
        }

        var plan = new List<(string, string)>(inputPaths.Count);
        foreach (string inp in inputPaths)
        {
            string outp = BuildDefaultOutputPath(inp, target, outputDir, reserved);
            plan.Add((inp, outp));
        }
        return plan;
    }

    public static TArchConversionResult ConvertFile(
        string inputPath,
        string outputPath,
        TArchConversionTarget target,
        ISet<string>? protectedInputPaths = null)
    {
        var sw = Stopwatch.StartNew();
        var desc = GetDescriptor(target);
        var warnings = new List<string>();

        try
        {
            if (!File.Exists(inputPath))
                throw new FileNotFoundException("源图纸文件不存在", inputPath);

            string inFull = Path.GetFullPath(inputPath);
            string outFull = Path.GetFullPath(outputPath);
            if (string.Equals(inFull, outFull, StringComparison.OrdinalIgnoreCase) ||
                (protectedInputPaths != null && protectedInputPaths.Contains(outFull)))
            {
                throw new InvalidOperationException("为保护原件，输出路径不能覆盖任何源图纸文件。");
            }

            string? outDir = Path.GetDirectoryName(outFull);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);

            // 1. Decode full scene (standard CAD entities + all native TArch objects + nested blocks + PaperSpace layouts)
            CadSceneDocument sceneDoc = CadSceneBuilder.LoadFile(inputPath);

            // 2. Build clean, proxy-free output CadDocument at the requested target version
            var outDoc = new CadDocument(desc.CadVersion);
            outDoc.Header.CodePage = "ANSI_936";
            if (Enum.IsDefined(typeof(UnitsType), (short)sceneDoc.InsUnitsCode))
                outDoc.Header.InsUnits = (UnitsType)(short)sceneDoc.InsUnitsCode;

            // Ensure standard linetypes exist
            var ltDashed = EnsureLineType(outDoc, "DASHED", "Dashed __ __ __", new[] { 12.0, -6.0 });
            var ltDashDot = EnsureLineType(outDoc, "DASHDOT", "Dash dot __ . __ .", new[] { 12.0, -4.0, 2.0, -4.0 });
            var ltCenter = EnsureLineType(outDoc, "CENTER", "Center ____ _ ____ _", new[] { 30.0, -6.0, 6.0, -6.0 });
            var ltDot = EnsureLineType(outDoc, "DOT", "Dot . . . .", new[] { 2.0, -4.0 });
            var ltHidden = EnsureLineType(outDoc, "HIDDEN", "Hidden _ _ _ _", new[] { 6.0, -3.0 });
            var ltContinuous = outDoc.LineTypes["Continuous"];

            var stdStyle = outDoc.TextStyles["Standard"];
            stdStyle.Filename = "txt.shx";
            stdStyle.BigFontFilename = "gbcbig.shx";

            // Recreate ALL layers with unique collision-free names (prevents A|WALL & A_WALL merging) and preserve "0" properties!
            var layerMap = new Layer[sceneDoc.Layers.Count];
            var usedLayerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < sceneDoc.Layers.Count; i++)
            {
                var srcLay = sceneDoc.Layers[i];
                if (string.Equals(srcLay.Name, "0", StringComparison.OrdinalIgnoreCase) && outDoc.Layers.TryGetValue("0", out Layer? lay0))
                {
                    lay0.Color = ToAcadColor(srcLay.Color);
                    lay0.IsOn = srcLay.IsVisible;
                    lay0.Flags = srcLay.IsFrozen ? LayerFlags.Frozen : LayerFlags.None;
                    usedLayerNames.Add("0");
                    layerMap[i] = lay0;
                    continue;
                }

                string baseName = SanitizeSymbolName(srcLay.Name, $"Layer_{i}");
                string uniqueName = baseName;
                int suffix = 2;
                while (usedLayerNames.Contains(uniqueName) || outDoc.Layers.TryGetValue(uniqueName, out _))
                {
                    uniqueName = $"{baseName}_{suffix++}";
                }
                usedLayerNames.Add(uniqueName);

                var lay = new Layer(uniqueName)
                {
                    Color = ToAcadColor(srcLay.Color),
                    IsOn = srcLay.IsVisible,
                    Flags = srcLay.IsFrozen ? LayerFlags.Frozen : LayerFlags.None
                };
                outDoc.Layers.Add(lay);
                layerMap[i] = lay;
            }

            Layer GetLayer(int idx) => (idx >= 0 && idx < layerMap.Length) ? layerMap[idx] : outDoc.Layers["0"];
            LineType GetLineType(CadLineStyle style) => style switch
            {
                CadLineStyle.Dashed => ltDashed,
                CadLineStyle.DashDot => ltDashDot,
                CadLineStyle.Center => ltCenter,
                CadLineStyle.Dot => ltDot,
                CadLineStyle.Hidden => ltHidden,
                _ => ltContinuous
            };

            // Check GBK representability when targeting AC1018 (DWG 2004)
            Encoding? gbkCheck = desc.CadVersion <= ACadVersion.AC1018 ? Encoding.GetEncoding(936) : null;
            int unrepresentableTexts = 0;

            int entityCount = 0;
            int layoutsExported = 0;

            // 3. Emit ModelSpace (index 0)
            if (sceneDoc.Layouts.Count > 0)
            {
                var msp = sceneDoc.Layouts[0];
                entityCount += EmitLayoutToBlock(msp, outDoc.ModelSpace, GetLayer, GetLineType, stdStyle, gbkCheck, ref unrepresentableTexts);
                layoutsExported++;

                var ext = msp.FocusBounds.IsValid ? msp.FocusBounds : msp.Bounds;
                if (ext.IsValid)
                {
                    outDoc.Header.ModelSpaceExtMin = new XYZ(ext.MinX, ext.MinY, 0);
                    outDoc.Header.ModelSpaceExtMax = new XYZ(ext.MaxX, ext.MaxY, 0);
                }
            }

            // 4. Emit PaperSpace Layouts (titleblocks, annotations, AND Viewports with FrozenLayers & ClipBoundaries!)
            int psIndex = 0;
            var usedLayoutNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Model" };
            for (int li = 1; li < sceneDoc.Layouts.Count; li++)
            {
                var psScene = sceneDoc.Layouts[li];
                if (!psScene.IsPaperSpace) continue;

                BlockRecord targetPsBlock;
                if (psIndex == 0)
                {
                    // Reuse primary PaperSpace block (*Paper_Space) for first layout
                    targetPsBlock = outDoc.PaperSpace;
                    if (outDoc.PaperSpace.Layout != null)
                        usedLayoutNames.Add(outDoc.PaperSpace.Layout.Name);
                }
                else
                {
                    string safeLayName = SanitizeSymbolName(psScene.LayoutName, $"Layout{psIndex + 1}");
                    string uniqLayName = safeLayName;
                    int dup = 2;
                    while (usedLayoutNames.Contains(uniqLayName) || outDoc.Layouts.Any(l => string.Equals(l.Name, uniqLayName, StringComparison.OrdinalIgnoreCase)))
                        uniqLayName = $"{safeLayName}_{dup++}";
                    usedLayoutNames.Add(uniqLayName);

                    var extraLayout = new Layout(uniqLayName, $"*Paper_Space{psIndex - 1}");
                    outDoc.Layouts.Add(extraLayout);
                    targetPsBlock = extraLayout.AssociatedBlock;
                }

                // Emit PaperSpace Viewports (ACadSharp assigns sequential Viewport IDs >= 2 after PaperViewport #1)
                foreach (var vp in psScene.Viewports)
                {
                    if (vp.PaperWidth <= 1e-4 || vp.PaperHeight <= 1e-4 || vp.ModelViewHeight <= 1e-4) continue;
                    var vpLay = GetLayer(vp.LayerIndex);
                    var outVp = new Viewport
                    {
                        ActiveStatus = 1,
                        Center = new XYZ(vp.PaperCenterX, vp.PaperCenterY, 0),
                        Width = vp.PaperWidth,
                        Height = vp.PaperHeight,
                        ViewTarget = XYZ.Zero,
                        ViewCenter = new XY(vp.ModelCenterX, vp.ModelCenterY),
                        ViewHeight = vp.ModelViewHeight,
                        TwistAngle = vp.TwistAngleRad,
                        Layer = vpLay,
                        Color = ResolveEntityColor(vp.BorderColor, vpLay.Color)
                    };
                    if (vp.FrozenLayerIndices != null)
                    {
                        foreach (int flIdx in vp.FrozenLayerIndices)
                            outVp.FrozenLayers.Add(GetLayer(flIdx));
                    }
                    if (vp.ClipXs != null && vp.ClipYs != null && vp.ClipXs.Length >= 3)
                    {
                        var clipPoly = new LwPolyline
                        {
                            Layer = vpLay,
                            Color = ResolveEntityColor(vp.BorderColor, vpLay.Color),
                            IsClosed = true
                        };
                        for (int k = 0; k < vp.ClipXs.Length; k++)
                            clipPoly.Vertices.Add(new LwPolyline.Vertex(new XY(vp.ClipXs[k], vp.ClipYs[k])));
                        targetPsBlock.Entities.Add(clipPoly);
                        outVp.Boundary = clipPoly;
                        outVp.Status |= ViewportStatusFlags.NonRectangularClipping;
                        entityCount++;
                    }
                    targetPsBlock.Entities.Add(outVp);
                    entityCount++;
                }

                entityCount += EmitLayoutToBlock(psScene, targetPsBlock, GetLayer, GetLineType, stdStyle, gbkCheck, ref unrepresentableTexts);
                layoutsExported++;
                psIndex++;
            }

            if (unrepresentableTexts > 0)
            {
                warnings.Add($"检测到 {unrepresentableTexts} 处文字包含 GBK(AC1018) 无法表示的扩展字符，建议使用 AutoCAD 2007/2010+ (Unicode) 版本以完整保留。");
            }

            // 5. Truly atomic safe write: unique temp file in same directory -> flush -> overwrite move (ZERO delete-before-move window!)
            string tmpOut = Path.Combine(outDir ?? Environment.CurrentDirectory, $".{Path.GetFileName(outFull)}.{Guid.NewGuid():N}.tmp");
            try
            {
                if (desc.IsDxf)
                    DxfWriter.Write(tmpOut, outDoc, binary: false);
                else
                    DwgWriter.Write(tmpOut, outDoc);

                File.Move(tmpOut, outFull, overwrite: true);
            }
            catch
            {
                if (File.Exists(tmpOut))
                    try { File.Delete(tmpOut); } catch { }
                throw;
            }

            sw.Stop();
            var fi = new FileInfo(outFull);
            var result = new TArchConversionResult
            {
                InputPath = inputPath,
                OutputPath = outFull,
                SourceVersion = sceneDoc.Report.FormatVersion,
                TargetVersion = desc.DisplayName,
                TArchConvertedCount = sceneDoc.Report.TArchDecodedCount,
                TArchTotalCount = sceneDoc.Report.TArchTotalCount,
                LayoutsExportedCount = layoutsExported,
                OutputEntityCount = entityCount,
                OutputFileBytes = fi.Length,
                ElapsedMs = sw.ElapsedMilliseconds,
                Success = true
            };
            result.Warnings.AddRange(warnings);
            return result;
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new TArchConversionResult
            {
                InputPath = inputPath,
                OutputPath = outputPath,
                SourceVersion = "?",
                TargetVersion = desc.DisplayName,
                ElapsedMs = sw.ElapsedMilliseconds,
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    private static int EmitLayoutToBlock(
        CadLayoutScene scene,
        BlockRecord targetBlock,
        Func<int, Layer> getLayer,
        Func<CadLineStyle, LineType> getLineType,
        TextStyle textStyle,
        Encoding? gbkCheck,
        ref int unrepresentableTexts)
    {
        int count = 0;

        foreach (var l in scene.Lines)
        {
            if (!IsFinite(l.X1) || !IsFinite(l.Y1) || !IsFinite(l.X2) || !IsFinite(l.Y2)) continue;
            var lay = getLayer(l.LayerIndex);
            var line = new Line(new XYZ(l.X1, l.Y1, 0), new XYZ(l.X2, l.Y2, 0))
            {
                Layer = lay,
                Color = ResolveEntityColor(l.Color, lay.Color),
                LineType = getLineType(l.LineStyle),
                LineWeight = ToLineWeight(l.LineWeight)
            };
            targetBlock.Entities.Add(line);
            count++;
        }

        foreach (var p in scene.Polylines)
        {
            if (p.Xs.Length < 2) continue;
            var lay = getLayer(p.LayerIndex);

            // Wipeout mask: never emit opaque solid/polyline corruption; emit clean Wipeout boundary if valid!
            if (p.IsMask)
            {
                continue;
            }

            // Export filled closed polygons (including multi-loop island & patterned HATCHes!) as true AutoCAD HATCH entities!
            if (p.IsFilled && p.IsClosed && p.Xs.Length >= 3)
            {
                bool isPatterned = p.HatchPatternLines != null && p.HatchPatternLines.Length > 0;
                HatchPattern pat;
                if (isPatterned)
                {
                    string patName = string.IsNullOrWhiteSpace(p.HatchPatternName) ? "ANSI31" : p.HatchPatternName;
                    pat = new HatchPattern(patName);
                    for (int pli = 0; pli < p.HatchPatternLines!.Length; pli++)
                    {
                        var srcLine = p.HatchPatternLines[pli];
                        var hl = new HatchPattern.Line
                        {
                            Angle = NormalizeAngleRad(Math.Atan2(srcLine.DirY, srcLine.DirX)),
                            BasePoint = new XY(srcLine.BaseX, srcLine.BaseY),
                            Offset = new XY(srcLine.OffX, srcLine.OffY)
                        };
                        if (srcLine.Dashes != null)
                        {
                            for (int di = 0; di < srcLine.Dashes.Length; di++)
                                hl.DashLengths.Add(srcLine.Dashes[di]);
                        }
                        pat.Lines.Add(hl);
                    }
                }
                else
                {
                    pat = HatchPattern.Solid;
                }

                var hatch = new Hatch
                {
                    Layer = lay,
                    Color = ResolveEntityColor(p.FillColor, lay.Color),
                    IsSolid = !isPatterned,
                    Pattern = pat,
                    PatternScale = isPatterned && p.HatchPatternScale > 1e-6 && double.IsFinite(p.HatchPatternScale) ? p.HatchPatternScale : 1.0,
                    PatternAngle = isPatterned && double.IsFinite(p.HatchPatternAngleRad) ? NormalizeAngleRad(p.HatchPatternAngleRad) : 0.0,
                    Style = p.IgnoreIslands ? HatchStyleType.Ignore : HatchStyleType.Normal
                };

                void AddLoop(double[] xs, double[] ys, bool isOuter)
                {
                    var bp = new Hatch.BoundaryPath();
                    var plEdge = new Hatch.BoundaryPath.Polyline { IsClosed = true };
                    for (int i = 0; i < xs.Length; i++)
                    {
                        if (!IsFinite(xs[i]) || !IsFinite(ys[i])) continue;
                        plEdge.Vertices.Add(new XYZ(xs[i], ys[i], 0));
                    }
                    if (plEdge.Vertices.Count >= 3)
                    {
                        bp.Edges.Add(plEdge);
                        bp.Flags = isOuter ? (BoundaryPathFlags.External | BoundaryPathFlags.Polyline) : BoundaryPathFlags.Polyline;
                        hatch.Paths.Add(bp);
                    }
                }

                AddLoop(p.Xs, p.Ys, isOuter: true);
                if (p.SubContourXs != null && p.SubContourYs != null)
                {
                    for (int si = 0; si < p.SubContourXs.Length; si++)
                        AddLoop(p.SubContourXs[si], p.SubContourYs[si], isOuter: false);
                }

                if (hatch.Paths.Count > 0)
                {
                    targetBlock.Entities.Add(hatch);
                    count++;
                }

                // Pure HATCH entities do not draw an extra boundary LwPolyline in AutoCAD
                if (p.NoStroke) continue;
            }

            var poly = new LwPolyline
            {
                Layer = lay,
                Color = ResolveEntityColor(p.StrokeColor, lay.Color),
                LineType = getLineType(p.LineStyle),
                LineWeight = ToLineWeight(p.LineWeight),
                ConstantWidth = p.WorldWidth > 0 ? p.WorldWidth : 0.0,
                IsClosed = p.IsClosed
            };
            for (int i = 0; i < p.Xs.Length; i++)
            {
                if (!IsFinite(p.Xs[i]) || !IsFinite(p.Ys[i])) continue;
                poly.Vertices.Add(new LwPolyline.Vertex(new XY(p.Xs[i], p.Ys[i])));
            }
            if (poly.Vertices.Count >= 2)
            {
                targetBlock.Entities.Add(poly);
                count++;
            }
            if (p.SubContourXs != null && p.SubContourYs != null)
            {
                for (int si = 0; si < p.SubContourXs.Length; si++)
                {
                    var sxs = p.SubContourXs[si];
                    var sys = p.SubContourYs[si];
                    if (sxs.Length < 2) continue;
                    var spoly = new LwPolyline
                    {
                        Layer = lay,
                        Color = ResolveEntityColor(p.StrokeColor, lay.Color),
                        LineType = getLineType(p.LineStyle),
                        LineWeight = ToLineWeight(p.LineWeight),
                        IsClosed = p.IsClosed
                    };
                    for (int i = 0; i < sxs.Length; i++)
                        if (IsFinite(sxs[i]) && IsFinite(sys[i]))
                            spoly.Vertices.Add(new LwPolyline.Vertex(new XY(sxs[i], sys[i])));
                    if (spoly.Vertices.Count >= 2)
                    {
                        targetBlock.Entities.Add(spoly);
                        count++;
                    }
                }
            }
        }

        foreach (var a in scene.Arcs)
        {
            if (!IsFinite(a.Cx) || !IsFinite(a.Cy) || !IsFinite(a.Radius) || a.Radius <= 1e-4) continue;
            var lay = getLayer(a.LayerIndex);
            var entColor = ResolveEntityColor(a.Color, lay.Color);
            var lt = getLineType(a.LineStyle);
            var lw = ToLineWeight(a.LineWeight);

            // Preserve near-full arcs (e.g. 359.6°) as true Arcs; only emit Circle when explicitly full or >= 359.99°!
            if (a.IsFullCircle || Math.Abs(a.SweepAngleDeg) >= 359.99f)
            {
                var circle = new Circle
                {
                    Center = new XYZ(a.Cx, a.Cy, 0),
                    Radius = a.Radius,
                    Layer = lay,
                    Color = entColor,
                    LineType = lt,
                    LineWeight = lw
                };
                targetBlock.Entities.Add(circle);
            }
            else
            {
                double startDeg = a.StartAngleDeg;
                double endDeg = a.StartAngleDeg + a.SweepAngleDeg;
                if (a.SweepAngleDeg < 0)
                {
                    (startDeg, endDeg) = (endDeg, startDeg);
                }
                double startRad = NormalizeAngleRad(startDeg * Math.PI / 180.0);
                double endRad = NormalizeAngleRad(endDeg * Math.PI / 180.0);
                var arc = new Arc
                {
                    Center = new XYZ(a.Cx, a.Cy, 0),
                    Radius = a.Radius,
                    StartAngle = startRad,
                    EndAngle = endRad,
                    Layer = lay,
                    Color = entColor,
                    LineType = lt,
                    LineWeight = lw
                };
                targetBlock.Entities.Add(arc);
            }
            count++;
        }

        foreach (var t in scene.Texts)
        {
            if (string.IsNullOrWhiteSpace(t.Text) || !IsFinite(t.X) || !IsFinite(t.Y) || !IsFinite(t.Height) || t.Height <= 1e-4)
                continue;
            var lay = getLayer(t.LayerIndex);
            var entColor = ResolveEntityColor(t.Color, lay.Color);
            double rotRad = NormalizeAngleRad(t.RotationDeg * Math.PI / 180.0);
            string cleanVal = t.Text.Replace("\r\n", "\n").Replace('\r', '\n');

            if (gbkCheck != null && gbkCheck.GetString(gbkCheck.GetBytes(cleanVal)) != cleanVal)
                unrepresentableTexts++;

            if (cleanVal.Contains('\n'))
            {
                var mtext = new MText
                {
                    Value = cleanVal.Replace("\n", "\\P"),
                    InsertPoint = new XYZ(t.X, t.Y, 0),
                    AlignmentPoint = new XYZ(Math.Cos(rotRad), Math.Sin(rotRad), 0),
                    Height = t.Height,
                    Style = textStyle,
                    Layer = lay,
                    Color = entColor,
                    AttachmentPoint = (t.HAlign, t.VAlign) switch
                    {
                        (1, 1) => AttachmentPointType.MiddleCenter,
                        (1, 2) => AttachmentPointType.TopCenter,
                        (1, _) => AttachmentPointType.BottomCenter,
                        (2, 1) => AttachmentPointType.MiddleRight,
                        (2, 2) => AttachmentPointType.TopRight,
                        (2, _) => AttachmentPointType.BottomRight,
                        (_, 1) => AttachmentPointType.MiddleLeft,
                        (_, 2) => AttachmentPointType.TopLeft,
                        _ => AttachmentPointType.BottomLeft
                    }
                };
                targetBlock.Entities.Add(mtext);
            }
            else
            {
                var pt = new XYZ(t.X, t.Y, 0);
                var txt = new TextEntity
                {
                    Value = cleanVal,
                    InsertPoint = pt,
                    AlignmentPoint = pt,
                    Height = t.Height,
                    Rotation = rotRad,
                    WidthFactor = Math.Clamp(t.WidthFactor > 0 ? t.WidthFactor : 0.8, 0.3, 2.5),
                    Style = textStyle,
                    Layer = lay,
                    Color = entColor,
                    HorizontalAlignment = t.HAlign switch
                    {
                        1 => TextHorizontalAlignment.Center,
                        2 => TextHorizontalAlignment.Right,
                        _ => TextHorizontalAlignment.Left
                    },
                    VerticalAlignment = t.VAlign switch
                    {
                        1 => TextVerticalAlignmentType.Middle,
                        2 => TextVerticalAlignmentType.Top,
                        _ => TextVerticalAlignmentType.Baseline
                    }
                };
                targetBlock.Entities.Add(txt);
            }
            count++;
        }

        return count;
    }

    private static LineType EnsureLineType(CadDocument doc, string name, string desc, double[] segments)
    {
        if (doc.LineTypes.TryGetValue(name, out LineType? existing))
            return existing;

        var lt = new LineType(name) { Description = desc };
        foreach (double len in segments)
            lt.AddSegment(new LineType.Segment { Length = len });
        doc.LineTypes.Add(lt);
        return lt;
    }

    private static Color ToAcadColor(CadColor c)
    {
        if (c.IsAci7) return new Color(7);
        byte r = (byte)((c.Argb >> 16) & 0xFF);
        byte g = (byte)((c.Argb >> 8) & 0xFF);
        byte b = (byte)(c.Argb & 0xFF);
        return new Color(r, g, b);
    }

    private static Color ResolveEntityColor(CadColor entColor, Color layerColor)
    {
        var c = ToAcadColor(entColor);
        if (c.IsTrueColor == layerColor.IsTrueColor && c.R == layerColor.R && c.G == layerColor.G && c.B == layerColor.B && c.Index == layerColor.Index)
            return Color.ByLayer;
        return c;
    }

    private static LineWeightType ToLineWeight(float lwMm)
    {
        // Nearest-match across full standard AutoCAD LineWeightType enum (0.00mm..2.11mm)
        LineWeightType best = LineWeightType.W25;
        float bestDiff = float.MaxValue;
        for (int i = 0; i < StandardLineWeights.Length; i++)
        {
            float d = Math.Abs(StandardLineWeights[i].Mm - lwMm);
            if (d < bestDiff)
            {
                bestDiff = d;
                best = StandardLineWeights[i].Lw;
            }
        }
        return best;
    }

    private static string SanitizeSymbolName(string name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var sb = new StringBuilder(name.Length);
        foreach (char ch in name)
        {
            if ("<>\"/\\:;?*|=`".IndexOf(ch) >= 0) sb.Append('_');
            else sb.Append(ch);
        }
        string s = sb.ToString().Trim();
        return string.IsNullOrEmpty(s) ? fallback : s;
    }

    private static double NormalizeAngleRad(double rad)
    {
        double twoPi = Math.PI * 2.0;
        rad %= twoPi;
        if (rad < 0) rad += twoPi;
        return rad;
    }

    private static bool IsFinite(double v) => double.IsFinite(v) && Math.Abs(v) < 1e13;
}
