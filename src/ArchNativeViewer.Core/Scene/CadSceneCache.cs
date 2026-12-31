using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using ArchNativeViewer.Core.Models;

namespace ArchNativeViewer.Core.Scene;

/// <summary>
/// High-speed bulk-blit binary scene cache (%LOCALAPPDATA%\ArchNativeViewer\cache\*.anvcache).
/// Validated strictly by normalized path + exact file size + LastWriteTimeUtc ticks + decoder revision,
/// enabling sub-200ms reopening of 60MB+ master site plans and multi-building TArch drawings with zero stale risk.
/// </summary>
public static class CadSceneCache
{
    private static readonly byte[] Magic = "ANVCACHE"u8.ToArray();
    // Bump whenever CadSceneDocument binary layout or TArch decoder logic changes!
    private const uint CacheFormatVersion = 11001;
    private const long MinFileSizeToCache = 1_500_000; // 1.5 MB
    private const long MinLoadMsToCache = 220;
    private const long MaxTotalCacheBytes = 512L * 1024 * 1024; // 512 MB cap
    private const long PruneTargetBytes = 384L * 1024 * 1024;   // Prune down to 384 MB

    private static readonly ConcurrentDictionary<string, Task> _pendingSaves = new(StringComparer.OrdinalIgnoreCase);

    public static string CacheDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ArchNativeViewer",
        "cache");

    public static string GetCachePath(string filePath)
    {
        string normalized = Path.GetFullPath(filePath).ToUpperInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        string key = Convert.ToHexString(hash, 0, 12);
        return Path.Combine(CacheDirectory, $"{key}.anvcache");
    }

    public static bool ShouldCache(FileInfo fi, CadLoadReport report)
    {
        return fi.Length >= MinFileSizeToCache || report.TotalMs >= MinLoadMsToCache;
    }

    public static void WaitForPendingSaves(int timeoutMs = 15000)
    {
        var tasks = _pendingSaves.Values.ToArray();
        if (tasks.Length > 0)
            Task.WaitAll(tasks, timeoutMs);
    }

    public static void ClearCache()
    {
        WaitForPendingSaves(5000);
        if (!Directory.Exists(CacheDirectory)) return;
        foreach (string f in Directory.EnumerateFiles(CacheDirectory, "*.anvcache*"))
        {
            try { File.Delete(f); } catch { }
        }
    }

    public static bool TryLoad(string filePath, FileInfo fi, out CadSceneDocument? sceneDoc)
    {
        sceneDoc = null;
        string cachePath = GetCachePath(filePath);
        if (!File.Exists(cachePath)) return false;

        try
        {
            var sw = Stopwatch.StartNew();
            using var fs = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read, 262144, FileOptions.SequentialScan);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

            // 1. Strict header validation
            Span<byte> sig = stackalloc byte[8];
            fs.ReadExactly(sig);
            if (!sig.SequenceEqual(Magic)) return false;

            uint ver = br.ReadUInt32();
            if (ver != CacheFormatVersion) return false;

            long cachedSize = br.ReadInt64();
            long cachedWriteTicks = br.ReadInt64();
            if (cachedSize != fi.Length || cachedWriteTicks != fi.LastWriteTimeUtc.Ticks)
                return false;

            int lineStructSize = br.ReadInt32();
            int arcStructSize = br.ReadInt32();
            if (lineStructSize != Marshal.SizeOf<CadLineItem>() || arcStructSize != Marshal.SizeOf<CadArcItem>())
                return false;

            // 2. Report metadata
            string formatVersion = br.ReadString();
            int stdCount = br.ReadInt32();
            int tarchTotal = br.ReadInt32();
            int tarchDecoded = br.ReadInt32();
            int proxyDecoded = br.ReadInt32();
            int insUnits = br.ReadInt32();

            var report = new CadLoadReport
            {
                FilePath = filePath,
                FileName = fi.Name,
                FileSizeBytes = fi.Length,
                FormatVersion = formatVersion,
                StandardEntityCount = stdCount,
                TArchTotalCount = tarchTotal,
                TArchDecodedCount = tarchDecoded,
                ProxyGraphicsDecodedCount = proxyDecoded,
                LoadedFromCache = true
            };

            int tcCount = br.ReadInt32();
            for (int i = 0; i < tcCount; i++)
                report.TArchClassCounts[br.ReadString()] = br.ReadInt32();

            int tdCount = br.ReadInt32();
            for (int i = 0; i < tdCount; i++)
                report.TArchDecodedClassCounts[br.ReadString()] = br.ReadInt32();

            int noteCount = br.ReadInt32();
            for (int i = 0; i < noteCount; i++)
                report.Notes.Add(br.ReadString());

            var doc = new CadSceneDocument
            {
                Report = report,
                InsUnitsCode = insUnits
            };

            // 3. Layers
            int layerCount = br.ReadInt32();
            doc.Layers.Capacity = layerCount;
            for (int i = 0; i < layerCount; i++)
            {
                int idx = br.ReadInt32();
                string name = br.ReadString();
                uint argb = br.ReadUInt32();
                bool isAci7 = br.ReadBoolean();
                bool isVis = br.ReadBoolean();
                bool isFroz = br.ReadBoolean();
                int primCnt = br.ReadInt32();
                doc.Layers.Add(new CadLayerInfo
                {
                    Index = idx,
                    Name = name,
                    Color = new CadColor { Argb = argb, IsAci7 = isAci7 },
                    IsVisible = isVis,
                    IsFrozen = isFroz,
                    PrimitiveCount = primCnt
                });
                doc.LayerMap[name] = idx;
            }

            // 4. Layouts
            int layoutCount = br.ReadInt32();
            for (int li = 0; li < layoutCount; li++)
            {
                string layoutName = br.ReadString();
                bool isPs = br.ReadBoolean();
                bool hasMasks = br.ReadBoolean();
                bool isMono = br.ReadBoolean();
                CadBounds bounds = ReadBounds(br);
                CadBounds focusBounds = ReadBounds(br);

                var scene = new CadLayoutScene
                {
                    LayoutName = layoutName,
                    IsPaperSpace = isPs,
                    HasMasks = hasMasks,
                    IsDrawOrderMonotonic = isMono,
                    Bounds = bounds,
                    FocusBounds = focusBounds
                };

                // 4a. Lines (bulk unmanaged blit!)
                int lineCount = br.ReadInt32();
                if (lineCount > 0)
                {
                    CollectionsMarshal.SetCount(scene.Lines, lineCount);
                    fs.ReadExactly(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(scene.Lines)));
                }

                // 4b. Arcs (bulk unmanaged blit!)
                int arcCount = br.ReadInt32();
                if (arcCount > 0)
                {
                    CollectionsMarshal.SetCount(scene.Arcs, arcCount);
                    fs.ReadExactly(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(scene.Arcs)));
                }

                // 4c. Polylines (bulk double-array blit!)
                int polyCount = br.ReadInt32();
                scene.Polylines.Capacity = polyCount;
                for (int i = 0; i < polyCount; i++)
                {
                    byte flags = br.ReadByte();
                    bool isClosed = (flags & 1) != 0;
                    bool isFilled = (flags & 2) != 0;
                    bool isMask = (flags & 4) != 0;
                    bool noStroke = (flags & 8) != 0;
                    bool ignoreIslands = (flags & 16) != 0;
                    bool hasSubs = (flags & 32) != 0;
                    bool hasPat = (flags & 64) != 0;

                    uint sArgb = br.ReadUInt32();
                    bool sAci7 = br.ReadBoolean();
                    uint fArgb = br.ReadUInt32();
                    bool fAci7 = br.ReadBoolean();
                    byte fAlpha = br.ReadByte();
                    int layerIdx = br.ReadInt32();
                    float lw = br.ReadSingle();
                    double worldW = br.ReadDouble();
                    CadLineStyle ls = (CadLineStyle)br.ReadByte();
                    int eid = br.ReadInt32();
                    int drawOrd = br.ReadInt32();
                    CadBounds pb = ReadBounds(br);

                    int n = br.ReadInt32();
                    double[] xs = new double[n];
                    double[] ys = new double[n];
                    if (n > 0)
                    {
                        fs.ReadExactly(MemoryMarshal.AsBytes(xs.AsSpan()));
                        fs.ReadExactly(MemoryMarshal.AsBytes(ys.AsSpan()));
                    }

                    double[][]? subXs = null;
                    double[][]? subYs = null;
                    if (hasSubs)
                    {
                        int sc = br.ReadInt32();
                        subXs = new double[sc][];
                        subYs = new double[sc][];
                        for (int s = 0; s < sc; s++)
                        {
                            int sn = br.ReadInt32();
                            var sx = new double[sn];
                            var sy = new double[sn];
                            if (sn > 0)
                            {
                                fs.ReadExactly(MemoryMarshal.AsBytes(sx.AsSpan()));
                                fs.ReadExactly(MemoryMarshal.AsBytes(sy.AsSpan()));
                            }
                            subXs[s] = sx;
                            subYs[s] = sy;
                        }
                    }

                    CadHatchPatternLine[]? patLines = null;
                    string? patName = null;
                    double patScale = 0;
                    double patAng = 0;
                    if (hasPat)
                    {
                        patName = br.ReadString();
                        patScale = br.ReadDouble();
                        patAng = br.ReadDouble();
                        int pc = br.ReadInt32();
                        patLines = new CadHatchPatternLine[pc];
                        for (int p = 0; p < pc; p++)
                        {
                            double bx = br.ReadDouble(), by = br.ReadDouble();
                            double dx = br.ReadDouble(), dy = br.ReadDouble();
                            double ox = br.ReadDouble(), oy = br.ReadDouble();
                            int dc = br.ReadInt32();
                            double[]? dashes = null;
                            if (dc > 0)
                            {
                                dashes = new double[dc];
                                fs.ReadExactly(MemoryMarshal.AsBytes(dashes.AsSpan()));
                            }
                            patLines[p] = new CadHatchPatternLine
                            {
                                BaseX = bx, BaseY = by, DirX = dx, DirY = dy, OffX = ox, OffY = oy, Dashes = dashes
                            };
                        }
                    }

                    scene.Polylines.Add(new CadPolylineItem
                    {
                        Xs = xs, Ys = ys,
                        SubContourXs = subXs, SubContourYs = subYs,
                        IsClosed = isClosed, IsFilled = isFilled, IsMask = isMask,
                        NoStroke = noStroke, IgnoreIslands = ignoreIslands,
                        HatchPatternLines = patLines, HatchPatternName = patName,
                        HatchPatternScale = patScale, HatchPatternAngleRad = patAng,
                        StrokeColor = new CadColor { Argb = sArgb, IsAci7 = sAci7 },
                        FillColor = new CadColor { Argb = fArgb, IsAci7 = fAci7 },
                        FillAlpha = fAlpha, LayerIndex = layerIdx, LineWeight = lw,
                        WorldWidth = worldW, LineStyle = ls, EntityId = eid, DrawOrder = drawOrd, Bounds = pb
                    });
                }

                // 4d. Texts
                int textCount = br.ReadInt32();
                scene.Texts.Capacity = textCount;
                for (int i = 0; i < textCount; i++)
                {
                    double tx = br.ReadDouble(), ty = br.ReadDouble();
                    string txt = br.ReadString();
                    double h = br.ReadDouble();
                    float rot = br.ReadSingle();
                    byte ha = br.ReadByte(), va = br.ReadByte();
                    float wf = br.ReadSingle();
                    uint argb = br.ReadUInt32();
                    bool isAci7 = br.ReadBoolean();
                    int lIdx = br.ReadInt32();
                    int eid = br.ReadInt32();
                    int dOrd = br.ReadInt32();
                    CadBounds tb = ReadBounds(br);
                    scene.Texts.Add(new CadTextItem
                    {
                        X = tx, Y = ty, Text = txt, Height = h, RotationDeg = rot,
                        HAlign = ha, VAlign = va, WidthFactor = wf,
                        Color = new CadColor { Argb = argb, IsAci7 = isAci7 },
                        LayerIndex = lIdx, EntityId = eid, DrawOrder = dOrd, Bounds = tb
                    });
                }

                // 4e. Viewports
                int vpCount = br.ReadInt32();
                for (int i = 0; i < vpCount; i++)
                {
                    double pcx = br.ReadDouble(), pcy = br.ReadDouble(), pw = br.ReadDouble(), ph = br.ReadDouble();
                    double mcx = br.ReadDouble(), mcy = br.ReadDouble(), mvh = br.ReadDouble(), tw = br.ReadDouble();
                    int lIdx = br.ReadInt32();
                    uint argb = br.ReadUInt32();
                    bool isAci7 = br.ReadBoolean();
                    int eid = br.ReadInt32();
                    int cn = br.ReadInt32();
                    double[]? cxs = null, cys = null;
                    if (cn > 0)
                    {
                        cxs = new double[cn]; cys = new double[cn];
                        fs.ReadExactly(MemoryMarshal.AsBytes(cxs.AsSpan()));
                        fs.ReadExactly(MemoryMarshal.AsBytes(cys.AsSpan()));
                    }
                    int fn = br.ReadInt32();
                    HashSet<int>? frozen = null;
                    if (fn > 0)
                    {
                        frozen = new HashSet<int>(fn);
                        for (int f = 0; f < fn; f++) frozen.Add(br.ReadInt32());
                    }
                    scene.Viewports.Add(new CadViewportItem
                    {
                        PaperCenterX = pcx, PaperCenterY = pcy, PaperWidth = pw, PaperHeight = ph,
                        ClipXs = cxs, ClipYs = cys,
                        ModelCenterX = mcx, ModelCenterY = mcy, ModelViewHeight = mvh, TwistAngleRad = tw,
                        LayerIndex = lIdx, BorderColor = new CadColor { Argb = argb, IsAci7 = isAci7 },
                        EntityId = eid, FrozenLayerIndices = frozen
                    });
                }

                // 4f. Entity Metadata
                int entCount = br.ReadInt32();
                scene.Entities.EnsureCapacity(entCount);
                for (int i = 0; i < entCount; i++)
                {
                    int eid = br.ReadInt32();
                    string handleHex = br.ReadString();
                    string eType = br.ReadString();
                    string disp = br.ReadString();
                    string lName = br.ReadString();
                    int lIdx = br.ReadInt32();
                    bool isTArch = br.ReadBoolean();
                    CadBounds eb = ReadBounds(br);
                    var meta = new CadEntityMetadata
                    {
                        EntityId = eid, HandleHex = handleHex, EntityType = eType,
                        DisplayName = disp, LayerName = lName, LayerIndex = lIdx,
                        IsTArchNative = isTArch, Bounds = eb
                    };
                    int propCount = br.ReadInt32();
                    for (int p = 0; p < propCount; p++)
                        meta.Properties[br.ReadString()] = br.ReadString();
                    scene.Entities[eid] = meta;
                }

                // 4g. Spatial Grids (bulk int[] blit — zero grid rebuild time!)
                scene.LineGrid = ReadSpatialGrid(br, fs);
                scene.PolyGrid = ReadSpatialGrid(br, fs);
                scene.ArcGrid = ReadSpatialGrid(br, fs);
                scene.TextGrid = ReadSpatialGrid(br, fs);

                doc.Layouts.Add(scene);
            }

            // End sentinel check to guarantee zero truncation
            uint endMagic = br.ReadUInt32();
            if (endMagic != 0x454E4421u) return false;

            sw.Stop();
            report.ReadDwgMs = 0;
            report.DecodeTArchMs = 0;
            report.BuildSceneMs = sw.ElapsedMilliseconds;
            sceneDoc = doc;

            // Touch cache access timestamp asynchronously for LRU retention
            try { File.SetLastAccessTimeUtc(cachePath, DateTime.UtcNow); } catch { }
            return true;
        }
        catch
        {
            sceneDoc = null;
            return false;
        }
    }

    public static void SaveInBackground(CadSceneDocument doc, FileInfo fi)
    {
        if (!ShouldCache(fi, doc.Report)) return;

        string cachePath = GetCachePath(doc.Report.FilePath);
        // Snapshot mutable initial layer visibility before returning scene to UI thread
        bool[] initialLayerVis = new bool[doc.Layers.Count];
        for (int i = 0; i < initialLayerVis.Length; i++)
            initialLayerVis[i] = doc.Layers[i].IsVisible;

        long fileSize = fi.Length;
        long lastWriteTicks = fi.LastWriteTimeUtc.Ticks;

        Task task = Task.Run(() =>
        {
            try
            {
                SaveCore(doc, cachePath, fileSize, lastWriteTicks, initialLayerVis);
                PruneCacheIfNeeded();
            }
            catch
            {
                // Best-effort cache: never disrupt viewer on I/O errors
            }
            finally
            {
                _pendingSaves.TryRemove(cachePath, out _);
            }
        });
        _pendingSaves[cachePath] = task;
    }

    private static void SaveCore(CadSceneDocument doc, string cachePath, long fileSize, long lastWriteTicks, bool[] initialLayerVis)
    {
        Directory.CreateDirectory(CacheDirectory);
        string tmpPath = $"{cachePath}.tmp.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}";

        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(Magic);
                bw.Write(CacheFormatVersion);
                bw.Write(fileSize);
                bw.Write(lastWriteTicks);
                bw.Write(Marshal.SizeOf<CadLineItem>());
                bw.Write(Marshal.SizeOf<CadArcItem>());

                var r = doc.Report;
                bw.Write(r.FormatVersion ?? "");
                bw.Write(r.StandardEntityCount);
                bw.Write(r.TArchTotalCount);
                bw.Write(r.TArchDecodedCount);
                bw.Write(r.ProxyGraphicsDecodedCount);
                bw.Write(doc.InsUnitsCode);

                bw.Write(r.TArchClassCounts.Count);
                foreach (var kv in r.TArchClassCounts) { bw.Write(kv.Key); bw.Write(kv.Value); }

                bw.Write(r.TArchDecodedClassCounts.Count);
                foreach (var kv in r.TArchDecodedClassCounts) { bw.Write(kv.Key); bw.Write(kv.Value); }

                bw.Write(r.Notes.Count);
                for (int i = 0; i < r.Notes.Count; i++) bw.Write(r.Notes[i] ?? "");

                bw.Write(doc.Layers.Count);
                for (int i = 0; i < doc.Layers.Count; i++)
                {
                    var l = doc.Layers[i];
                    bw.Write(l.Index);
                    bw.Write(l.Name);
                    bw.Write(l.Color.Argb);
                    bw.Write(l.Color.IsAci7);
                    bw.Write(initialLayerVis[i]);
                    bw.Write(l.IsFrozen);
                    bw.Write(l.PrimitiveCount);
                }

                bw.Write(doc.Layouts.Count);
                for (int li = 0; li < doc.Layouts.Count; li++)
                {
                    var scene = doc.Layouts[li];
                    bw.Write(scene.LayoutName);
                    bw.Write(scene.IsPaperSpace);
                    bw.Write(scene.HasMasks);
                    bw.Write(scene.IsDrawOrderMonotonic);
                    WriteBounds(bw, scene.Bounds);
                    WriteBounds(bw, scene.FocusBounds);

                    bw.Write(scene.Lines.Count);
                    if (scene.Lines.Count > 0)
                    {
                        bw.Flush();
                        fs.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(scene.Lines)));
                    }

                    bw.Write(scene.Arcs.Count);
                    if (scene.Arcs.Count > 0)
                    {
                        bw.Flush();
                        fs.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(scene.Arcs)));
                    }

                    bw.Write(scene.Polylines.Count);
                    for (int i = 0; i < scene.Polylines.Count; i++)
                    {
                        var pl = scene.Polylines[i];
                        bool hasSubs = pl.SubContourXs != null && pl.SubContourYs != null && pl.SubContourXs.Length > 0;
                        bool hasPat = pl.HatchPatternLines != null && pl.HatchPatternLines.Length > 0;
                        byte flags = 0;
                        if (pl.IsClosed) flags |= 1;
                        if (pl.IsFilled) flags |= 2;
                        if (pl.IsMask) flags |= 4;
                        if (pl.NoStroke) flags |= 8;
                        if (pl.IgnoreIslands) flags |= 16;
                        if (hasSubs) flags |= 32;
                        if (hasPat) flags |= 64;
                        bw.Write(flags);

                        bw.Write(pl.StrokeColor.Argb);
                        bw.Write(pl.StrokeColor.IsAci7);
                        bw.Write(pl.FillColor.Argb);
                        bw.Write(pl.FillColor.IsAci7);
                        bw.Write(pl.FillAlpha);
                        bw.Write(pl.LayerIndex);
                        bw.Write(pl.LineWeight);
                        bw.Write(pl.WorldWidth);
                        bw.Write((byte)pl.LineStyle);
                        bw.Write(pl.EntityId);
                        bw.Write(pl.DrawOrder);
                        WriteBounds(bw, pl.Bounds);

                        bw.Write(pl.Xs.Length);
                        if (pl.Xs.Length > 0)
                        {
                            bw.Flush();
                            fs.Write(MemoryMarshal.AsBytes(pl.Xs.AsSpan()));
                            fs.Write(MemoryMarshal.AsBytes(pl.Ys.AsSpan()));
                        }

                        if (hasSubs)
                        {
                            bw.Write(pl.SubContourXs!.Length);
                            for (int s = 0; s < pl.SubContourXs.Length; s++)
                            {
                                var sx = pl.SubContourXs[s];
                                var sy = pl.SubContourYs![s];
                                bw.Write(sx.Length);
                                if (sx.Length > 0)
                                {
                                    bw.Flush();
                                    fs.Write(MemoryMarshal.AsBytes(sx.AsSpan()));
                                    fs.Write(MemoryMarshal.AsBytes(sy.AsSpan()));
                                }
                            }
                        }

                        if (hasPat)
                        {
                            bw.Write(pl.HatchPatternName ?? "");
                            bw.Write(pl.HatchPatternScale);
                            bw.Write(pl.HatchPatternAngleRad);
                            bw.Write(pl.HatchPatternLines!.Length);
                            for (int p = 0; p < pl.HatchPatternLines.Length; p++)
                            {
                                var hl = pl.HatchPatternLines[p];
                                bw.Write(hl.BaseX); bw.Write(hl.BaseY);
                                bw.Write(hl.DirX); bw.Write(hl.DirY);
                                bw.Write(hl.OffX); bw.Write(hl.OffY);
                                int dc = hl.Dashes?.Length ?? 0;
                                bw.Write(dc);
                                if (dc > 0)
                                {
                                    bw.Flush();
                                    fs.Write(MemoryMarshal.AsBytes(hl.Dashes.AsSpan()));
                                }
                            }
                        }
                    }

                    bw.Write(scene.Texts.Count);
                    for (int i = 0; i < scene.Texts.Count; i++)
                    {
                        var t = scene.Texts[i];
                        bw.Write(t.X); bw.Write(t.Y);
                        bw.Write(t.Text ?? "");
                        bw.Write(t.Height);
                        bw.Write(t.RotationDeg);
                        bw.Write(t.HAlign); bw.Write(t.VAlign);
                        bw.Write(t.WidthFactor);
                        bw.Write(t.Color.Argb);
                        bw.Write(t.Color.IsAci7);
                        bw.Write(t.LayerIndex);
                        bw.Write(t.EntityId);
                        bw.Write(t.DrawOrder);
                        WriteBounds(bw, t.Bounds);
                    }

                    bw.Write(scene.Viewports.Count);
                    for (int i = 0; i < scene.Viewports.Count; i++)
                    {
                        var vp = scene.Viewports[i];
                        bw.Write(vp.PaperCenterX); bw.Write(vp.PaperCenterY);
                        bw.Write(vp.PaperWidth); bw.Write(vp.PaperHeight);
                        bw.Write(vp.ModelCenterX); bw.Write(vp.ModelCenterY);
                        bw.Write(vp.ModelViewHeight); bw.Write(vp.TwistAngleRad);
                        bw.Write(vp.LayerIndex);
                        bw.Write(vp.BorderColor.Argb);
                        bw.Write(vp.BorderColor.IsAci7);
                        bw.Write(vp.EntityId);
                        int cn = vp.ClipXs?.Length ?? 0;
                        bw.Write(cn);
                        if (cn > 0)
                        {
                            bw.Flush();
                            fs.Write(MemoryMarshal.AsBytes(vp.ClipXs.AsSpan()));
                            fs.Write(MemoryMarshal.AsBytes(vp.ClipYs.AsSpan()));
                        }
                        int fn = vp.FrozenLayerIndices?.Count ?? 0;
                        bw.Write(fn);
                        if (fn > 0)
                        {
                            foreach (int fl in vp.FrozenLayerIndices!) bw.Write(fl);
                        }
                    }

                    bw.Write(scene.Entities.Count);
                    foreach (var meta in scene.Entities.Values)
                    {
                        bw.Write(meta.EntityId);
                        bw.Write(meta.HandleHex ?? "");
                        bw.Write(meta.EntityType ?? "");
                        bw.Write(meta.DisplayName ?? "");
                        bw.Write(meta.LayerName ?? "");
                        bw.Write(meta.LayerIndex);
                        bw.Write(meta.IsTArchNative);
                        WriteBounds(bw, meta.Bounds);
                        bw.Write(meta.Properties.Count);
                        foreach (var kv in meta.Properties)
                        {
                            bw.Write(kv.Key);
                            bw.Write(kv.Value ?? "");
                        }
                    }

                    WriteSpatialGrid(bw, fs, scene.LineGrid);
                    WriteSpatialGrid(bw, fs, scene.PolyGrid);
                    WriteSpatialGrid(bw, fs, scene.ArcGrid);
                    WriteSpatialGrid(bw, fs, scene.TextGrid);
                }

                bw.Write(0x454E4421u); // "END!"
                bw.Flush();
            }

            File.Move(tmpPath, cachePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    private static void WriteBounds(BinaryWriter bw, in CadBounds b)
    {
        bw.Write(b.IsValid);
        bw.Write(b.MinX); bw.Write(b.MinY); bw.Write(b.MaxX); bw.Write(b.MaxY);
    }

    private static CadBounds ReadBounds(BinaryReader br)
    {
        bool valid = br.ReadBoolean();
        double minX = br.ReadDouble(), minY = br.ReadDouble(), maxX = br.ReadDouble(), maxY = br.ReadDouble();
        return new CadBounds { IsValid = valid, MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY };
    }

    private static void WriteSpatialGrid(BinaryWriter bw, FileStream fs, CadSpatialGrid? g)
    {
        if (g == null) { bw.Write(false); return; }
        bw.Write(true);
        bw.Write(g.GridDim);
        bw.Write(g.MinX); bw.Write(g.MinY); bw.Write(g.InvCellW); bw.Write(g.InvCellH);
        bw.Write(g.ItemCount);
        bw.Write(g.CellOffsets.Length);
        bw.Write(g.CellItems.Length);
        bw.Write(g.OverflowItems.Length);
        bw.Flush();
        if (g.CellOffsets.Length > 0) fs.Write(MemoryMarshal.AsBytes(g.CellOffsets.AsSpan()));
        if (g.CellItems.Length > 0) fs.Write(MemoryMarshal.AsBytes(g.CellItems.AsSpan()));
        if (g.OverflowItems.Length > 0) fs.Write(MemoryMarshal.AsBytes(g.OverflowItems.AsSpan()));
    }

    private static CadSpatialGrid? ReadSpatialGrid(BinaryReader br, FileStream fs)
    {
        if (!br.ReadBoolean()) return null;
        int dim = br.ReadInt32();
        double minX = br.ReadDouble(), minY = br.ReadDouble(), invW = br.ReadDouble(), invH = br.ReadDouble();
        int itemCount = br.ReadInt32();
        int offLen = br.ReadInt32();
        int itmLen = br.ReadInt32();
        int ovfLen = br.ReadInt32();
        var offsets = new int[offLen];
        var items = new int[itmLen];
        var overflow = new int[ovfLen];
        if (offLen > 0) fs.ReadExactly(MemoryMarshal.AsBytes(offsets.AsSpan()));
        if (itmLen > 0) fs.ReadExactly(MemoryMarshal.AsBytes(items.AsSpan()));
        if (ovfLen > 0) fs.ReadExactly(MemoryMarshal.AsBytes(overflow.AsSpan()));
        return new CadSpatialGrid(dim, minX, minY, invW, invH, offsets, items, overflow, itemCount);
    }

    private static void PruneCacheIfNeeded()
    {
        if (!Directory.Exists(CacheDirectory)) return;
        var files = new DirectoryInfo(CacheDirectory).GetFiles("*.anvcache");
        long total = 0;
        for (int i = 0; i < files.Length; i++) total += files[i].Length;
        if (total <= MaxTotalCacheBytes) return;

        foreach (var f in files.OrderBy(x => x.LastAccessTimeUtc))
        {
            if (total <= PruneTargetBytes) break;
            try
            {
                long len = f.Length;
                f.Delete();
                total -= len;
            }
            catch { }
        }
    }
}
