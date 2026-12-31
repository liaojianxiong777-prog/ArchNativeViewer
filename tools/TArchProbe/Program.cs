using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Objects;
using ArchNativeViewer.Core.Rendering;
using ArchNativeViewer.Core.Scene;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

if (args.Length == 0 || !File.Exists(args[0]))
{
    Console.WriteLine("Usage: TArchProbe <path-to-dwg-or-dxf> [summary|render|layouts|audit|arcwalls|convert] [extra-args...]");
    return;
}

string dwgPath = args[0];

string mode = args.Length > 1 ? args[1] : "summary";
string filterClass = args.Length > 2 ? args[2] : "";
int maxCount = args.Length > 3 && int.TryParse(args[3], out int mc) ? mc : 3;

if (mode == "arcwalls")
{
    var docScene = CadSceneBuilder.LoadFile(dwgPath);
    var msp = docScene.Layouts[0];
    Console.WriteLine($"File: {Path.GetFileName(dwgPath)}");
    // Also inspect raw UnknownEntities with non-zero bulge using DwgReader
    using var fs = new FileStream(dwgPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using var rdr = new DwgReader(fs);
    rdr.Configuration = new DwgReaderConfiguration { Failsafe = true, KeepUnknownEntities = true };
    var d = rdr.Read();
    int found = 0;
    void CheckBlock(ACadSharp.Tables.BlockRecord br, string tag)
    {
        foreach (var ue in br.Entities.OfType<UnknownEntity>())
        {
            string dn = ue.DxfClass?.DxfName ?? "";
            if (dn != "TCH_WALL" && dn != "TCH_CURTAIN_WALL") continue;
            if (ue.RawDwgData == null) continue;
            var str = ArchNativeViewer.Core.TArch.TArchStringCipher.Parse(ue.RawDwgData);
            if (str.IsEncryptedFormat)
            {
                double b = str.GetPayloadDouble(1, 0);
                if (Math.Abs(b) > 1e-4)
                {
                    found++;
                    if (found <= 10)
                        Console.WriteLine($"  [{tag}] ENC {dn} 0x{ue.Handle:X} bulge={b:F6} L={str.GetPayloadDouble(3,0):F1} R={str.GetPayloadDouble(4,0):F1} trims=({str.GetPayloadDouble(11,0):F3},{str.GetPayloadDouble(12,0):F3},{str.GetPayloadDouble(13,0):F3},{str.GetPayloadDouble(14,0):F3})");
                }
            }
            else
            {
                // Decode binary struct same as TryParseBinaryWallObjStream
                var rd = ue.RawDwgData.CreateReader();
                int nBytes = (int)(ue.RawDwgData.ObjectBitLength / 8);
                if (nBytes < 100) continue;
                byte[] bytes = rd.ReadBytes(nBytes);
                bool hit = false;
                for (int bs = 0; bs < 8 && !hit; bs++)
                {
                    byte[] arr = new byte[bytes.Length];
                    if (bs == 0) arr = bytes;
                    else for (int i = 0; i < bytes.Length - 1; i++) arr[i] = (byte)((bytes[i] << bs) | (bytes[i + 1] >> (8 - bs)));
                    for (int p = 16; p <= arr.Length - 68 && !hit; p++)
                    {
                        byte z = arr[p];
                        if (z == 0 || arr[p+1] != z || arr[p+2] != z || arr[p+3] != z || arr[p+4] != z || arr[p+5] != z) continue;
                        byte xk = (byte)((z << 4) | (z >> 4));
                        foreach (int anchor in new[] { p - 16, p - 40 })
                        {
                            for (int delta = -2; delta <= 2 && !hit; delta++)
                            {
                                int off = anchor + delta;
                                if (off < 4 || off > arr.Length - 84) continue;
                                byte[] dec = new byte[84];
                                for (int i = 0; i < 84; i++) { byte v = arr[off+i]; dec[i] = (byte)(((v<<4)|(v>>4)) ^ xk); }
                                double vx1 = BitConverter.ToDouble(dec, 0), vy1 = BitConverter.ToDouble(dec, 8), vz1 = BitConverter.ToDouble(dec, 16);
                                double vx2 = BitConverter.ToDouble(dec, 24), vy2 = BitConverter.ToDouble(dec, 32), vz2 = BitConverter.ToDouble(dec, 40);
                                double vb = BitConverter.ToDouble(dec, 48);
                                double h = BitConverter.ToDouble(dec, 60), rt = BitConverter.ToDouble(dec, 68), lt = BitConverter.ToDouble(dec, 76);
                                if (double.IsFinite(vx1) && double.IsFinite(vy1) && double.IsFinite(vx2) && double.IsFinite(vy2) &&
                                    Math.Abs(vx1) < 1e7 && Math.Abs(vy1) < 1e7 && Math.Abs(vz1) < 1e5 && Math.Abs(vz2) < 1e5 &&
                                    double.Hypot(vx2-vx1, vy2-vy1) > 10 && double.Hypot(vx2-vx1, vy2-vy1) < 5e5 &&
                                    h >= 100 && h <= 50000 && rt >= 0 && lt >= 0 && rt + lt >= 10 && rt + lt <= 3000)
                                {
                                    hit = true;
                                    if (double.IsFinite(vb) && Math.Abs(vb) > 1e-4 && Math.Abs(vb) < 10)
                                    {
                                        found++;
                                        if (found <= 15)
                                        {
                                            // Also find 80.08 trims
                                            string trimStr = "none";
                                            for (long bp = (off + 84) * 8L + bs; bp <= ue.RawDwgData.ObjectBitLength - 74; bp++)
                                            {
                                                rd.SetObjectPositionInBits(ue.RawDwgData.ObjectStartBit + bp);
                                                if (rd.ReadBit() || rd.ReadBit()) continue;
                                                if (Math.Abs(rd.ReadRawDouble() - 80.08) < 1e-4)
                                                {
                                                    double ta = rd.ReadBitDouble(), tb = rd.ReadBitDouble(), tc = rd.ReadBitDouble(), td = rd.ReadBitDouble();
                                                    trimStr = $"({ta:F4},{tb:F4},{tc:F4},{td:F4})";
                                                    break;
                                                }
                                            }
                                            Console.WriteLine($"  [{tag}] BIN {dn} 0x{ue.Handle:X} P2=({vx2:F1},{vy2:F1})->P1=({vx1:F1},{vy1:F1}) rawBulge={vb:F6} chord={double.Hypot(vx2-vx1,vy2-vy1):F1} L={lt:F0} R={rt:F0} trims={trimStr}");
                                        }
                                    }
                                }
                            }
                        }
                        while (p < arr.Length && arr[p] == z) p++;
                    }
                }
            }
        }
    }
    CheckBlock(d.ModelSpace, "MSP");
    foreach (var br in d.BlockRecords) if (br != d.ModelSpace && br != d.PaperSpace) CheckBlock(br, $"BLK:{br.Name}");
    Console.WriteLine($"Total curved walls found: {found}");
    return;
}

if (mode == "diag")
{
    using var fs = new FileStream(dwgPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using var rdr = new DwgReader(fs);
    rdr.Configuration = new DwgReaderConfiguration { Failsafe = true, KeepUnknownEntities = true, KeepUnknownNonGraphicalObjects = true };
    var d = rdr.Read();

    var stdTypes = new Dictionary<string, int>();
    var blkTypes = new Dictionary<string, int>();
    int negNormalIns = 0, negNormalLwp = 0, xclipCount = 0, hatchSplineEdges = 0, hatchEllipseEdges = 0, hatchArcCw = 0, hatchTotal = 0, hatchPattern = 0;

    void InspectEnt(Entity e, Dictionary<string, int> bag)
    {
        string tn = e.GetType().Name;
        bag[tn] = bag.GetValueOrDefault(tn) + 1;
        if (e is Insert ins)
        {
            if (ins.Normal.Z < -0.5) negNormalIns++;
            if (ins.XDictionary != null)
            {
                foreach (var obj in ins.XDictionary)
                {
                    if (obj is SpatialFilter || obj.ObjectName.Contains("SPATIAL", StringComparison.OrdinalIgnoreCase)) xclipCount++;
                    if (obj is CadDictionary sub)
                    {
                        foreach (var sobj in sub)
                            if (sobj is SpatialFilter || sobj.ObjectName.Contains("SPATIAL", StringComparison.OrdinalIgnoreCase)) xclipCount++;
                    }
                }
            }
        }
        else if (e is LwPolyline lp && lp.Normal.Z < -0.5) negNormalLwp++;
        else if (e is Hatch h)
        {
            hatchTotal++;
            if (!h.IsSolid) hatchPattern++;
            foreach (var p in h.Paths)
                foreach (var ed in p.Edges)
                {
                    if (ed is Hatch.BoundaryPath.Spline) hatchSplineEdges++;
                    else if (ed is Hatch.BoundaryPath.Ellipse) hatchEllipseEdges++;
                    else if (ed is Hatch.BoundaryPath.Arc ha && !ha.CounterClockWise) hatchArcCw++;
                }
        }
    }

    foreach (var e in d.ModelSpace.Entities) InspectEnt(e, stdTypes);
    foreach (var br in d.BlockRecords)
    {
        if (br == d.ModelSpace || br == d.PaperSpace) continue;
        foreach (var e in br.Entities) InspectEnt(e, blkTypes);
    }

    Console.WriteLine("=== ModelSpace Entity Types ===");
    foreach (var kv in stdTypes.OrderByDescending(x => x.Value)) Console.WriteLine($"  {kv.Key,-24}: {kv.Value}");
    Console.WriteLine("=== BlockRecord Entity Types ===");
    foreach (var kv in blkTypes.OrderByDescending(x => x.Value)) Console.WriteLine($"  {kv.Key,-24}: {kv.Value}");
    Console.WriteLine($"Flags: negNormalIns={negNormalIns}, negNormalLwp={negNormalLwp}, xclip={xclipCount}, hatchTotal={hatchTotal} (pattern={hatchPattern}, splineEdge={hatchSplineEdges}, ellipseEdge={hatchEllipseEdges}, cwArc={hatchArcCw})");

    // Inspect scene stray rays & performance!
    var docScene = CadSceneBuilder.LoadFile(dwgPath);
    var msp = docScene.Layouts[0];
    Console.WriteLine($"\n=== Scene Stats: Lines={msp.Lines.Count}, Polys={msp.Polylines.Count}, Arcs={msp.Arcs.Count}, Texts={msp.Texts.Count} ===");

    static bool IsYellow(ArchNativeViewer.Core.Models.CadColor c)
    {
        uint argb = c.Resolve(true);
        return ((argb >> 16) & 0xFF) > 200 && ((argb >> 8) & 0xFF) > 180 && (argb & 0xFF) < 80;
    }

    // 1) Find green downward rays (Y < 0 in right-side site plan X > 380000)
    Console.WriteLine("\n=== Long Lines/Polylines going to Y < 0 (X > 380000) ===");
    int shown = 0;
    foreach (var l in msp.Lines)
    {
        if ((l.Y1 < 0 || l.Y2 < 0) && (l.X1 > 380000 || l.X2 > 380000) && double.Hypot(l.X2 - l.X1, l.Y2 - l.Y1) > 15000)
        {
            if (shown++ < 15)
            {
                var m = msp.Entities.GetValueOrDefault(l.EntityId);
                Console.WriteLine($"  LINE len={double.Hypot(l.X2-l.X1,l.Y2-l.Y1):F0} ({l.X1:F0},{l.Y1:F0})->({l.X2:F0},{l.Y2:F0}) lay={docScene.Layers[l.LayerIndex].Name} col=0x{l.Color.Resolve(true):X8} [{m?.EntityType} {m?.HandleHex} {m?.DisplayName}]");
            }
        }
    }
    int pShown = 0;
    foreach (var p in msp.Polylines)
    {
        if (p.Bounds.MinY < 0 && p.Bounds.MaxX > 380000 && p.Bounds.Height > 15000)
        {
            if (pShown++ < 15)
            {
                var m = msp.Entities.GetValueOrDefault(p.EntityId);
                Console.WriteLine($"  POLY n={p.Xs.Length} fill={p.IsFilled} closed={p.IsClosed} X=[{p.Bounds.MinX:F0}..{p.Bounds.MaxX:F0}] Y=[{p.Bounds.MinY:F0}..{p.Bounds.MaxY:F0}] lay={docScene.Layers[p.LayerIndex].Name} col=0x{p.StrokeColor.Resolve(true):X8} [{m?.EntityType} {m?.HandleHex} {m?.DisplayName}]");
            }
        }
    }

    // 2) Find yellow starburst rays around the right-side colorful building (X in [470000..570000], Y in [80000..210000])
    Console.WriteLine("\n=== Long Yellow Lines/Polys near Right Building (X=460k..580k, Y=60k..220k) ===");
    int yShown = 0;
    foreach (var l in msp.Lines)
    {
        double len = double.Hypot(l.X2 - l.X1, l.Y2 - l.Y1);
        if (len > 15000 && len < 120000 && l.X1 > 460000 && l.X1 < 580000 && l.Y1 > 60000 && l.Y1 < 220000 && IsYellow(l.Color))
        {
            if (yShown++ < 20)
            {
                var m = msp.Entities.GetValueOrDefault(l.EntityId);
                Console.WriteLine($"  Y-LINE len={len:F0} ({l.X1:F0},{l.Y1:F0})->({l.X2:F0},{l.Y2:F0}) lay={docScene.Layers[l.LayerIndex].Name} [{m?.EntityType} {m?.HandleHex} {m?.DisplayName}]");
            }
        }
    }
    int ypShown = 0;
    foreach (var p in msp.Polylines)
    {
        double span = Math.Max(p.Bounds.Width, p.Bounds.Height);
        if (span > 15000 && span < 120000 && p.Bounds.MinX > 460000 && p.Bounds.MaxX < 580000 && p.Bounds.MinY > 60000 && p.Bounds.MaxY < 220000 && IsYellow(p.StrokeColor))
        {
            if (ypShown++ < 20)
            {
                var m = msp.Entities.GetValueOrDefault(p.EntityId);
                Console.WriteLine($"  Y-POLY n={p.Xs.Length} W={p.WorldWidth:F1} X=[{p.Bounds.MinX:F0}..{p.Bounds.MaxX:F0}] Y=[{p.Bounds.MinY:F0}..{p.Bounds.MaxY:F0}] lay={docScene.Layers[p.LayerIndex].Name} [{m?.EntityType} {m?.HandleHex} {m?.DisplayName}]");
            }
        }
    }

    // 3) Benchmark Render() speed!
    using var renderer = new CadSceneRenderer();
    using var surf = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(1920, 1080, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul));
    var cam = new CadCamera();
    cam.ZoomExtents(msp.FocusBounds, 1920, 1080, 0.93);
    var opt = new CadRenderOptions { DarkTheme = true, ShowLineWeights = true };
    var swB = Stopwatch.StartNew();
    renderer.Render(surf.Canvas, 1920, 1080, docScene, msp, cam, opt);
    swB.Stop();
    Console.WriteLine($"\nBench ModelSpace Full (1920x1080): {swB.ElapsedMilliseconds} ms");

    var camZoom = new CadCamera { CenterX = 330000, CenterY = 50500, Scale = 0.032 };
    swB.Restart();
    renderer.Render(surf.Canvas, 1920, 1080, docScene, msp, camZoom, opt);
    swB.Stop();
    Console.WriteLine($"Bench ModelSpace Zoomed (1920x1080): {swB.ElapsedMilliseconds} ms");

    if (docScene.Layouts.Count > 1)
    {
        var ps = docScene.Layouts[1];
        cam.ZoomExtents(ps.FocusBounds, 1920, 1080, 0.93);
        swB.Restart();
        renderer.Render(surf.Canvas, 1920, 1080, docScene, ps, cam, opt);
        swB.Stop();
        Console.WriteLine($"Bench PaperSpace Layout1 (7 VPs, 1920x1080): {swB.ElapsedMilliseconds} ms");
    }
    // 4) Inspect the closed splines in block 878788, the RC-造型 yellow lines, RasterImages, and negNormalIns!
    Console.WriteLine("\n=== Detailed Inspection of Suspects ===");
    var blk878 = d.BlockRecords.FirstOrDefault(b => b.Name == "878788");
    if (blk878 != null)
    {
        int badSp = 0;
        foreach (var sp in blk878.Entities.OfType<Spline>())
        {
            if (sp.TryPolygonalVertexes(32, out var pts))
            {
                if (pts.Any(p => Math.Abs(p.X) < 1e-3 && Math.Abs(p.Y) < 1e-3))
                {
                    if (badSp++ < 5)
                    {
                        var minC = sp.ControlPoints.Count > 0 ? $"CP[0]=({sp.ControlPoints[0].X:F1},{sp.ControlPoints[0].Y:F1}) CP[^1]=({sp.ControlPoints[^1].X:F1},{sp.ControlPoints[^1].Y:F1})" : "no CP";
                        Console.WriteLine($"  BAD SPLINE 0x{sp.Handle:X} deg={sp.Degree} closed={sp.IsClosed} periodic={sp.IsPeriodic} flags={sp.Flags}/{sp.Flags1} CPs={sp.ControlPoints.Count} Knots={sp.Knots.Count} Fits={sp.FitPoints.Count} {minC}");
                        Console.WriteLine($"    First 3 eval: {string.Join(", ", pts.Take(3).Select(p => $"({p.X:F1},{p.Y:F1})"))} | Last 3 eval: {string.Join(", ", pts.TakeLast(3).Select(p => $"({p.X:F1},{p.Y:F1})"))}");
                    }
                }
            }
        }
        Console.WriteLine($"  Total bad splines in 878788 hitting (0,0): {badSp}");
    }

    Console.WriteLine("\n=== RC-造型 Yellow Polylines & RasterImages ===");
    foreach (var lp in d.ModelSpace.Entities.OfType<LwPolyline>().Where(e => e.Layer?.Name == "RC-造型").Take(10))
    {
        Console.WriteLine($"  RC-造型 LWP 0x{lp.Handle:X} on={lp.Layer?.IsOn} frz={lp.Layer?.Flags} col={lp.Color} closed={lp.IsClosed} verts={lp.Vertices.Count}: " +
            string.Join(" -> ", lp.Vertices.Take(4).Select(v => $"({v.Location.X:F0},{v.Location.Y:F0},b={v.Bulge:F2})")));
    }
    foreach (var ri in d.ModelSpace.Entities.OfType<RasterImage>().Take(6))
    {
        Console.WriteLine($"  RasterImage 0x{ri.Handle:X} lay={ri.Layer?.Name} pt=({ri.InsertPoint.X:F0},{ri.InsertPoint.Y:F0}) file='{ri.Definition?.FileName}'");
    }
    Console.WriteLine("\n=== Negative Normal INSERTs ===");
    foreach (var ins in d.ModelSpace.Entities.OfType<Insert>().Where(i => i.Normal.Z < -0.5).Take(8))
        Console.WriteLine($"  MSP negIns 0x{ins.Handle:X} blk='{ins.Block?.Name}' pt=({ins.InsertPoint.X:F0},{ins.InsertPoint.Y:F0}) sc=({ins.XScale:F2},{ins.YScale:F2}) rot={ins.Rotation:F3} N=({ins.Normal.X:F2},{ins.Normal.Y:F2},{ins.Normal.Z:F2})");
    foreach (var br in d.BlockRecords)
    {
        if (br == d.ModelSpace || br == d.PaperSpace) continue;
        foreach (var ins in br.Entities.OfType<Insert>().Where(i => i.Normal.Z < -0.5).Take(3))
            Console.WriteLine($"  BLK[{br.Name}] negIns 0x{ins.Handle:X} blk='{ins.Block?.Name}' pt=({ins.InsertPoint.X:F0},{ins.InsertPoint.Y:F0}) sc=({ins.XScale:F2},{ins.YScale:F2}) rot={ins.Rotation:F3} N=({ins.Normal.X:F2},{ins.Normal.Y:F2},{ins.Normal.Z:F2})");
    }
    return;
}

if (mode == "layouts")
{
    var docScene = CadSceneBuilder.LoadFile(dwgPath);
    Console.WriteLine($"File: {Path.GetFileName(dwgPath)} Layouts={docScene.Layouts.Count}");
    string outDir = args.Length > 2 ? args[2] : Path.Combine(Path.GetTempPath(), "TArchProbe", "layout_renders");
    Directory.CreateDirectory(outDir);
    using var renderer = new CadSceneRenderer();
    for (int i = 0; i < docScene.Layouts.Count; i++)
    {
        var l = docScene.Layouts[i];
        Console.WriteLine($"  [{i}] '{l.LayoutName}' IsPS={l.IsPaperSpace} VPs={l.Viewports.Count} Lines={l.Lines.Count} Polys={l.Polylines.Count} Arcs={l.Arcs.Count} Texts={l.Texts.Count} Focus=[{l.FocusBounds.MinX:F1}..{l.FocusBounds.MaxX:F1}, {l.FocusBounds.MinY:F1}..{l.FocusBounds.MaxY:F1}]");
        foreach (var vp in l.Viewports)
            Console.WriteLine($"       VP paper=({vp.PaperCenterX:F1},{vp.PaperCenterY:F1}) {vp.PaperWidth:F1}x{vp.PaperHeight:F1} -> model=({vp.ModelCenterX:F1},{vp.ModelCenterY:F1}) H={vp.ModelViewHeight:F1} twist={vp.TwistAngleRad:F3} clip={vp.ClipXs?.Length ?? 0} frozen={vp.FrozenLayerIndices?.Count ?? 0}");
        if (l.IsPaperSpace)
        {
            foreach (var t in l.Texts.OrderByDescending(t => t.Height).Take(12))
            {
                var em = l.Entities.TryGetValue(t.EntityId, out var mm) ? $"{mm.EntityType} {mm.HandleHex} lay={mm.LayerName}" : $"id={t.EntityId}";
                Console.WriteLine($"       TXT H={t.Height:F1} at ({t.X:F1},{t.Y:F1}) '{t.Text}' [{em}]");
            }
        }
        if (l.IsPaperSpace && i <= 3)
        {
            string safe = string.Concat(l.LayoutName.Split(Path.GetInvalidFileNameChars()));
            string outPng = Path.Combine(outDir, $"{Path.GetFileNameWithoutExtension(dwgPath)}_layout_{i}_{safe}.png");
            renderer.ExportPng(outPng, 1800, 1200, docScene, l, null, darkTheme: true, showLineWeights: true);
            Console.WriteLine($"       Rendered layout PNG: {outPng}");
        }
    }
    return;
}

if (mode == "convert" && args.Length >= 4)
{
    string targetName = args[2];
    string outPath = args[3];
    if (!Enum.TryParse<ArchNativeViewer.Core.Conversion.TArchConversionTarget>(targetName, true, out var target))
    {
        Console.Error.WriteLine($"Unknown target: {targetName}");
        return;
    }
    var res = ArchNativeViewer.Core.Conversion.TArchVersionConverter.ConvertFile(dwgPath, outPath, target);
    Console.WriteLine($"Convert [{target}] Success={res.Success} Time={res.ElapsedMs}ms {res.SourceVersion}->{res.TargetVersion} TArch={res.TArchConvertedCount}/{res.TArchTotalCount} OutEnts={res.OutputEntityCount} Size={res.OutputFileBytes / 1024.0:F1}KB Err={res.ErrorMessage}");
    if (res.Success)
    {
        // Round-trip verify reading back the converted DWG/DXF!
        var back = CadSceneBuilder.LoadFile(outPath);
        var bm = back.Layouts[0];
        var sampleTexts = bm.Texts.Select(t => t.Text).Where(s => s.Any(ch => ch > 127)).Distinct().Take(6);
        Console.WriteLine($"  RoundTrip Read OK: Ver={back.Report.FormatVersion} Std={back.Report.StandardEntityCount} TArchRemain={back.Report.TArchTotalCount} Lines={bm.Lines.Count} Polys={bm.Polylines.Count} Arcs={bm.Arcs.Count} Texts={bm.Texts.Count}");
        Console.WriteLine($"  RoundTrip Bounds: X=[{bm.Bounds.MinX:F1}..{bm.Bounds.MaxX:F1}], Y=[{bm.Bounds.MinY:F1}..{bm.Bounds.MaxY:F1}]");
        Console.WriteLine($"  CJK Texts Sample: {string.Join(" | ", sampleTexts)}");
    }
    return;
}

if (mode == "audit")
{
    var docScene = CadSceneBuilder.LoadFile(dwgPath);
    var msp = docScene.Layouts[0];
    Console.WriteLine($"File: {Path.GetFileName(dwgPath)} Bounds: X=[{msp.Bounds.MinX:F1}..{msp.Bounds.MaxX:F1}], Y=[{msp.Bounds.MinY:F1}..{msp.Bounds.MaxY:F1}]");
    var ents = msp.Entities.Values.Where(e => e.Bounds.IsValid).ToList();
    Console.WriteLine("  MinY top 5:");
    foreach (var e in ents.OrderBy(e => e.Bounds.MinY).Take(5))
        Console.WriteLine($"    {e.EntityType,-20} {e.HandleHex,-10} lay={e.LayerName,-16} X=[{e.Bounds.MinX:F0}..{e.Bounds.MaxX:F0}] Y=[{e.Bounds.MinY:F0}..{e.Bounds.MaxY:F0}]");
    Console.WriteLine("  MaxX top 5:");
    foreach (var e in ents.OrderByDescending(e => e.Bounds.MaxX).Take(5))
        Console.WriteLine($"    {e.EntityType,-20} {e.HandleHex,-10} lay={e.LayerName,-16} X=[{e.Bounds.MinX:F0}..{e.Bounds.MaxX:F0}] Y=[{e.Bounds.MinY:F0}..{e.Bounds.MaxY:F0}]");
    Console.WriteLine("  Longest 5 lines:");
    foreach (var l in msp.Lines.OrderByDescending(l => double.Hypot(l.X2 - l.X1, l.Y2 - l.Y1)).Take(5))
    {
        var em = msp.Entities.TryGetValue(l.EntityId, out var mm) ? $"{mm.EntityType} {mm.HandleHex}" : $"id={l.EntityId}";
        Console.WriteLine($"    len={double.Hypot(l.X2 - l.X1, l.Y2 - l.Y1):F0} ({l.X1:F0},{l.Y1:F0})->({l.X2:F0},{l.Y2:F0}) {em}");
    }
    return;
}

if (mode == "crop" && args.Length >= 6)
{
    double cx = double.Parse(args[2], CultureInfo.InvariantCulture);
    double cy = double.Parse(args[3], CultureInfo.InvariantCulture);
    double sc = double.Parse(args[4], CultureInfo.InvariantCulture);
    string outPng = args[5];
    var docScene = CadSceneBuilder.LoadFile(dwgPath);
    using var renderer = new CadSceneRenderer();
    renderer.ExportPng(outPng, 1800, 1200, docScene, docScene.Layouts[0], new CadCamera { CenterX = cx, CenterY = cy, Scale = sc }, darkTheme: true);
    Console.WriteLine($"Exported crop: {outPng}");
    return;
}

if (mode == "render")
{
    string outDir = string.IsNullOrEmpty(filterClass)
        ? Path.Combine(Path.GetTempPath(), "TArchProbe", "renders")
        : filterClass;
    Directory.CreateDirectory(outDir);

    var docScene = CadSceneBuilder.LoadFile(dwgPath);
    var r = docScene.Report;
    Console.WriteLine($"Loaded {r.FileName} ({r.FormatVersion}) in {r.TotalMs} ms (Read={r.ReadDwgMs}ms, TArch={r.DecodeTArchMs}ms, Build={r.BuildSceneMs}ms)");
    Console.WriteLine($"Standard={r.StandardEntityCount}, TArch={r.TArchDecodedCount}/{r.TArchTotalCount}, ProxyGfx={r.ProxyGraphicsDecodedCount}");
    foreach (var kv in r.TArchClassCounts.OrderByDescending(x => x.Value))
    {
        int dec = r.TArchDecodedClassCounts.GetValueOrDefault(kv.Key);
        Console.WriteLine($"  {kv.Key,-22}: {dec,4} / {kv.Value,4}");
    }

    var msp = docScene.Layouts[0];
    Console.WriteLine($"Scene primitives: Lines={msp.Lines.Count}, Polylines={msp.Polylines.Count}, Arcs={msp.Arcs.Count}, Texts={msp.Texts.Count}");
    Console.WriteLine($"Bounds: X=[{msp.Bounds.MinX:F1}..{msp.Bounds.MaxX:F1}], Y=[{msp.Bounds.MinY:F1}..{msp.Bounds.MaxY:F1}]");

    string baseName = Path.GetFileNameWithoutExtension(dwgPath);
    using var renderer = new CadSceneRenderer();
    var swR = Stopwatch.StartNew();
    string fullPng = Path.Combine(outDir, $"{baseName}_full.png");
    renderer.ExportPng(fullPng, 2400, 1400, docScene, msp, null, darkTheme: true);
    swR.Stop();
    Console.WriteLine($"Rendered full PNG ({swR.ElapsedMilliseconds} ms): {fullPng}");

    // Render zoomed architectural detail crops if this is R6/R7
    if (baseName.Contains("R6") || baseName.Contains("R7") || baseName.Contains("f51308") || baseName.Contains("c90ed7e7"))
    {
        // Crop 1: Left building wing with walls, doors, windows, columns, stairs, elevation, axis!
        var cam1 = new CadCamera { CenterX = 160000, CenterY = 82000, Scale = 0.025 };
        string crop1 = Path.Combine(outDir, $"{baseName}_detail_wing.png");
        renderer.ExportPng(crop1, 1800, 1200, docScene, msp, cam1, darkTheme: true);
        Console.WriteLine($"Rendered detail wing: {crop1}");

        // Crop 2: Close-up of doors M1221/M2021 + columns + walls + RectStair
        var cam2 = new CadCamera { CenterX = 168000, CenterY = 92000, Scale = 0.045 };
        string crop2 = Path.Combine(outDir, $"{baseName}_detail_stair_door.png");
        renderer.ExportPng(crop2, 1800, 1200, docScene, msp, cam2, darkTheme: true);
        Console.WriteLine($"Rendered detail stair/door: {crop2}");
    }
    return;
}

var sw = Stopwatch.StartNew();
CadDocument doc;
using (var reader = new DwgReader(dwgPath))
{
    reader.Configuration = new DwgReaderConfiguration
    {
        KeepUnknownEntities = true,
        KeepUnknownNonGraphicalObjects = true
    };
    doc = reader.Read();
}
sw.Stop();

Console.WriteLine($"File: {Path.GetFileName(dwgPath)} ({new FileInfo(dwgPath).Length / 1024.0:F1} KB), Version: {doc.Header.Version}, ReadTime: {sw.ElapsedMilliseconds} ms");

var unknowns = doc.Entities.OfType<UnknownEntity>().ToList();
if (mode == "summary")
{
    foreach (var grp in unknowns.GroupBy(u => u.DxfClass?.DxfName ?? "?").OrderByDescending(g => g.Count()))
    {
        int pgNonDummy = grp.Count(x => (x.RawDwgData?.ProxyGraphics?.Length ?? 0) > 160);
        int pgMax = grp.Max(x => x.RawDwgData?.ProxyGraphics?.Length ?? 0);
        Console.WriteLine($"  {grp.Key,-22} n={grp.Count(),4} | objBits=[{grp.Min(x => x.RawDwgData?.ObjectBitLength ?? 0)}..{grp.Max(x => x.RawDwgData?.ObjectBitLength ?? 0)}] | txtBits=[{grp.Min(x => x.RawDwgData?.TextBitLength ?? 0)}..{grp.Max(x => x.RawDwgData?.TextBitLength ?? 0)}] | pg>160={pgNonDummy} (max={pgMax}B)");
    }
    // Also check BlockRecords for nested UnknownEntities!
    int blkUnkTotal = 0;
    var blkClassCounts = new Dictionary<string, int>();
    foreach (var br in doc.BlockRecords)
    {
        if (br == doc.ModelSpace || br == doc.PaperSpace) continue;
        foreach (var ue in br.Entities.OfType<UnknownEntity>())
        {
            blkUnkTotal++;
            string k = ue.DxfClass?.DxfName ?? "?";
            blkClassCounts[k] = blkClassCounts.GetValueOrDefault(k) + 1;
        }
    }
    if (blkUnkTotal > 0)
    {
        Console.WriteLine($"  [IN BLOCKS] total={blkUnkTotal}: " + string.Join(", ", blkClassCounts.OrderByDescending(x => x.Value).Select(x => $"{x.Key}={x.Value}")));
    }
    return;
}

if (mode == "layout")
{
    var unks = doc.Entities.OfType<UnknownEntity>().ToList();
    Console.WriteLine("=== TCH_OPENING (all 30) ===");
    foreach (var u in unks.Where(x => x.DxfClass?.DxfName == "TCH_OPENING"))
    {
        var raw = u.RawDwgData;
        var rd = raw.CreateReader();
        string bits52 = "";
        for (int i = 0; i < 52 && rd.ObjectBitsRemaining > 0; i++) bits52 += rd.ReadBit() ? "1" : "0";
        double y1 = rd.ReadBitDouble(), z1 = rd.ReadBitDouble(), x1 = rd.ReadBitDouble();
        double y2 = rd.ReadBitDouble(), z2 = rd.ReadBitDouble(), x2 = rd.ReadBitDouble();
        string rem = "";
        while (rd.ObjectBitsRemaining > 0) rem += rd.ReadBit() ? "1" : "0";

        var hr = raw.CreateReader();
        ulong bh = hr.ReadHandleReference();
        string bname = doc.TryGetCadObject(bh, out CadObject bo) && bo is ACadSharp.Tables.BlockRecord br ? br.Name : $"0x{bh:X}";
        Console.WriteLine($"  0x{u.Handle:X} blk={bname,-18} p1=({x1,9:F2},{y1,9:F2}) b52={bits52} rem='{rem}'");
    }

    foreach (var cname in new[] { "TCH_COLUMN", "TCH_ELEVATION", "TCH_AXIS_LABEL", "TCH_STEP", "TCH_ASCENT", "TCH_RECTSTAIR", "TCH_AUTOSTAIR" })
    {
        Console.WriteLine($"\n=== {cname} ===");
        foreach (var u in unks.Where(x => x.DxfClass?.DxfName == cname).Take(3))
        {
            var raw = u.RawDwgData;
            var rd = raw.CreateReader();
            var hits = new List<string>();
            for (long p = 0; p + 64 <= raw.ObjectBitLength; p++)
            {
                rd.SetObjectPositionInBits(raw.ObjectStartBit + p);
                double d = rd.ReadRawDouble();
                if (!double.IsNaN(d) && !double.IsInfinity(d) && Math.Abs(d) > 20 && Math.Abs(d) < 550000)
                    hits.Add($"@{p}:{d:F2}");
            }
            // also check raw bits at start
            rd.SetObjectPositionInBits(raw.ObjectStartBit);
            int nb = (int)Math.Min(120, raw.ObjectBitLength);
            string headBits = "";
            for (int i = 0; i < nb; i++) headBits += rd.ReadBit() ? "1" : "0";
            Console.WriteLine($"  0x{u.Handle:X} len={raw.ObjectBitLength}b rawD: {string.Join(", ", hits.Take(16))}");
            Console.WriteLine($"    head120: {headBits}");
        }
    }
    return;
}

if (mode == "decode")
{
    var groups = unknowns
        .Where(u => string.IsNullOrEmpty(filterClass) || (u.DxfClass?.DxfName ?? "").Equals(filterClass, StringComparison.OrdinalIgnoreCase))
        .GroupBy(u => u.DxfClass?.DxfName ?? "?");

    foreach (var grp in groups)
    {
        Console.WriteLine($"\n#################### {grp.Key} (count={grp.Count()}) ####################");
        foreach (var u in grp.Take(maxCount))
        {
            Console.WriteLine($"\n--- {grp.Key} Handle=0x{u.Handle:X} Layer={u.Layer?.Name} ---");
            var raw = u.RawDwgData;
            if (raw == null) continue;

            // 1. Read all strings via live Core TArchStringCipher
            var parsed = ArchNativeViewer.Core.TArch.TArchStringCipher.Parse(raw);
            Console.WriteLine($"  Streams: obj={raw.ObjectBitLength}b, txt={raw.TextBitLength}b, hnd={raw.HandleBitLength}b | Cipher: {(parsed.IsEncryptedFormat ? $"base=0x{parsed.CipherBase:X4}, xor={parsed.CipherXor}, salt={parsed.SaltCount}" : "NONE")}");

            for (int i = 0; i < parsed.AllValues.Count; i++)
            {
                Console.WriteLine($"    S[{i,2}] = {parsed.AllValues[i]}");
            }

            // 2. Handles
            var handles = ReadAllHandles(raw, doc);
            if (handles.Count > 0)
                Console.WriteLine($"  Handles ({handles.Count}): {string.Join(", ", handles)}");

            // 3. ObjStream exact DWG bit scan
            DumpObjStreamAnalysis(raw);
        }
    }
}

static List<string> ReadAllHandles(RawDwgEntityData raw, CadDocument doc)
{
    var rd = raw.CreateReader();
    var handles = new List<string>();
    try
    {
        while (rd.HandleBitsRemaining >= 8 && handles.Count < 100)
        {
            long pBefore = rd.HandlePositionInBits;
            ulong h = rd.ReadHandleReference(out var refType);
            if (rd.HandlePositionInBits <= pBefore) break;
            string resolved = doc.TryGetCadObject(h, out CadObject t)
                ? (t is UnknownEntity ue ? ue.DxfClass?.DxfName : t is UnknownNonGraphicalObject uo ? uo.DxfClass?.DxfName : t.ObjectName)
                : "?";
            handles.Add($"{refType}:0x{h:X}({resolved})");
        }
    }
    catch { }
    return handles;
}

static void DumpObjStreamAnalysis(RawDwgEntityData raw)
{
    var rd = raw.CreateReader();
    int fullBytes = (int)(raw.ObjectBitLength / 8);
    int remBits = (int)(raw.ObjectBitLength % 8);
    byte[] objBytes = rd.ReadBytes(Math.Min(128, fullBytes));
    Console.WriteLine($"  ObjHex ({raw.ObjectBitLength}b): {Convert.ToHexString(objBytes)}");

    // Scan BitDouble sequences
    var bdHits = new List<string>();
    for (long bpos = raw.ObjectStartBit; bpos + 66 <= raw.ObjectEndBit; bpos++)
    {
        rd.SetObjectPositionInBits(bpos);
        if (rd.Read2Bits() == 0)
        {
            double val = rd.ReadRawDouble();
            if (!double.IsNaN(val) && !double.IsInfinity(val) && Math.Abs(val) >= 0.0001 && Math.Abs(val) <= 1e7)
            {
                if (Math.Abs(val) >= 1.0 && Math.Abs(val) < 1e6)
                    bdHits.Add($"@{bpos - raw.ObjectStartBit}:{val:F4}");
            }
        }
    }
    Console.WriteLine($"  BD hits: {string.Join(", ", bdHits.Take(24))}");
}
