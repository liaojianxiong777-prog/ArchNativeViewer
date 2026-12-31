using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.Tables;
using ArchNativeViewer.Core.Decoders;
using ArchNativeViewer.Core.Models;

namespace ArchNativeViewer.Core.TArch;

/// <summary>
/// Native architectural Tangent TArch / T20 binary entity decoder and geometry reconstructor.
/// Zero AutoCAD / Zero TArch / Zero ODA runtime dependency.
/// </summary>
public sealed class TArchArchitectureDecoder
{
    public delegate void EmitBlockCallback(
        BlockRecord block,
        double insertX, double insertY,
        double scaleX, double scaleY,
        double rotationRad,
        int layerIndex,
        CadColor blockColor,
        int entityId,
        ref CadBounds bounds);

    private sealed class DecodedWall
    {
        public required UnknownEntity Entity { get; init; }
        public required TArchParsedStrings Strings { get; init; }
        public required List<ulong> Handles { get; init; }
        public double X1, Y1, X2, Y2;
        public double LeftThick, RightThick, Height;
        public double Bulge;
        public double TrimA, TrimB, TrimC, TrimD;
        public bool HasTrims;
        public bool IsCurtainWall;
        public int LayerIndex;
        public CadColor Color;
        public int EntityId;
        public List<(double X, double Y, double Width)> Openings { get; } = new();
    }

    private sealed class DecodedOpening
    {
        public required UnknownEntity Entity { get; init; }
        public required TArchParsedStrings Strings { get; init; }
        public required List<ulong> Handles { get; init; }
        public double Cx, Cy;
        public double LabelX, LabelY;
        public double Width, Height, WallThick;
        public double AngleRad;
        public int FlipCode; // 0:(+,+), 1:(-,+), 2:(-,-), 3:(+,-)
        public bool IsWindow;
        /// <summary>True for TArch 墙洞 / 门洞 (openingType == 2 with no 2D/3D block): draws 2 outer sill/head lines only.</summary>
        public bool IsWallOpening;
        public string CodeLabel = "";
        public double TextHeightFactor = 3.5;
        public double Scale = 100.0;
        public ulong Block2DHandle;
        public ulong HostWallHandle;
        public int LayerIndex;
        public CadColor Color;
        public int EntityId;
    }

    private readonly CadDocument _doc;
    private readonly CadSceneDocument _sceneDoc;
    private readonly CadLayoutScene _scene;
    private readonly EmitBlockCallback _emitBlock;
    private readonly Func<Entity, int> _resolveLayer;
    private readonly Func<Entity, int, CadColor> _resolveColor;
    private readonly Func<int> _nextEntityId;
    private int _preferredWallBitShift;

    public TArchArchitectureDecoder(
        CadDocument doc,
        CadSceneDocument sceneDoc,
        CadLayoutScene scene,
        EmitBlockCallback emitBlock,
        Func<Entity, int> resolveLayer,
        Func<Entity, int, CadColor> resolveColor,
        Func<int> nextEntityId)
    {
        _doc = doc;
        _sceneDoc = sceneDoc;
        _scene = scene;
        _emitBlock = emitBlock;
        _resolveLayer = resolveLayer;
        _resolveColor = resolveColor;
        _nextEntityId = nextEntityId;
    }

    public void DecodeAll(IReadOnlyList<UnknownEntity> unknownEntities, CadLoadReport report)
    {
        if (unknownEntities.Count == 0) return;

        var wallsByHandle = new Dictionary<ulong, DecodedWall>();
        var walls = new List<DecodedWall>();
        var openings = new List<DecodedOpening>();
        var others = new List<UnknownEntity>();

        // Pass 1: Pre-parse TCH_WALL and TCH_OPENING so openings can cut host walls & inherit wall thickness
        foreach (var ue in unknownEntities)
        {
            string dxfName = ue.DxfClass?.DxfName ?? "UNKNOWN";
            report.TArchTotalCount++;
            report.TArchClassCounts[dxfName] = report.TArchClassCounts.GetValueOrDefault(dxfName) + 1;

            if (ue.RawDwgData == null) continue;

            try
            {
                if (dxfName.Equals("TCH_WALL", StringComparison.OrdinalIgnoreCase) ||
                    dxfName.Equals("TCH_CURTAIN_WALL", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseWall(ue, isCurtainWall: dxfName.Equals("TCH_CURTAIN_WALL", StringComparison.OrdinalIgnoreCase), out var w))
                    {
                        walls.Add(w);
                        wallsByHandle[ue.Handle] = w;
                        MarkDecoded(report, dxfName);
                    }
                    else
                    {
                        others.Add(ue);
                    }
                }
                else if (dxfName.Equals("TCH_OPENING", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseOpening(ue, out var op))
                    {
                        openings.Add(op);
                        MarkDecoded(report, dxfName);
                    }
                    else
                    {
                        others.Add(ue);
                    }
                }
                else
                {
                    others.Add(ue);
                }
            }
            catch
            {
                others.Add(ue);
            }
        }

        // Link openings to host walls
        foreach (var op in openings)
        {
            if (op.HostWallHandle != 0 && wallsByHandle.TryGetValue(op.HostWallHandle, out var hostWall))
            {
                double wt = hostWall.LeftThick + hostWall.RightThick;
                if (wt > 10 && wt < 5000) op.WallThick = wt;
                // Legacy unencrypted T20 openings inherit host wall direction only when angle was not decoded
                if (!op.Strings.IsEncryptedFormat && Math.Abs(op.AngleRad) < 1e-6 &&
                    Math.Abs(hostWall.Y2 - hostWall.Y1) > 1.0 && Math.Abs(hostWall.X2 - hostWall.X1) > 1.0)
                {
                    op.AngleRad = Math.Atan2(hostWall.Y2 - hostWall.Y1, hostWall.X2 - hostWall.X1);
                }
                hostWall.Openings.Add((op.Cx, op.Cy, op.Width));
            }
        }

        // Pass 2: Emit walls (with opening cutouts) and openings
        foreach (var w in walls)
        {
            EmitWall(w);
        }
        foreach (var op in openings)
        {
            EmitOpening(op);
        }

        // Pass 3: Decode & emit all remaining architectural TCH_* entities
        foreach (var ue in others)
        {
            string dxfName = ue.DxfClass?.DxfName ?? "UNKNOWN";
            bool ok = false;
            try
            {
                ok = dxfName.ToUpperInvariant() switch
                {
                    "TCH_COLUMN" => DecodeAndEmitColumn(ue),
                    "TCH_AXIS_LABEL" => DecodeAndEmitAxisLabel(ue),
                    "TCH_DIMENSION2" or "TCH_DIMENSION" => DecodeAndEmitDimension2(ue),
                    "TCH_ELEVATION" => DecodeAndEmitElevation(ue),
                    "TCH_STEP" => DecodeAndEmitStep(ue),
                    "TCH_ASCENT" => DecodeAndEmitAscent(ue),
                    "TCH_RECTSTAIR" => DecodeAndEmitRectStair(ue),
                    "TCH_AUTOSTAIR" => DecodeAndEmitAutoStair(ue),
                    "TCH_ARROW" => DecodeAndEmitArrow(ue),
                    "TCH_MULTILEADER" => DecodeAndEmitMultiLeader(ue),
                    "TCH_SLAB" => DecodeAndEmitSlab(ue),
                    "TCH_TEXT" or "TCH_MTEXT" => DecodeAndEmitTArchText(ue),
                    "TCH_DRAWINGNAME" => DecodeAndEmitDrawingName(ue),
                    "TCH_DRAWINGINDEX" or "TCH_INDEXPOINTER" => DecodeAndEmitDrawingIndex(ue, dxfName),
                    "TCH_BLOCK_INSERT" => DecodeAndEmitBlockInsert(ue),
                    "TCH_NORTHTHUMB" => DecodeAndEmitNorthThumb(ue),
                    "TCH_COORD" => DecodeAndEmitCoord(ue),
                    "TCH_RECT" => DecodeAndEmitRect(ue),
                    "TCH_SPACE" => DecodeAndEmitGenericLabeled(ue, dxfName),
                    _ => false
                };

                // Universal safety net: if specialized decoder failed on an older/variant TArch version,
                // always try AcDbProxyGraphic vector/text decoding and generic contour fallback!
                if (!ok)
                {
                    ok = DecodeAndEmitFallback(ue, dxfName, report);
                }
            }
            catch
            {
                ok = false;
            }

            if (ok)
            {
                MarkDecoded(report, dxfName);
            }
        }
    }

    private static void MarkDecoded(CadLoadReport report, string dxfName)
    {
        report.TArchDecodedCount++;
        report.TArchDecodedClassCounts[dxfName] = report.TArchDecodedClassCounts.GetValueOrDefault(dxfName) + 1;
    }

    #region TCH_WALL

    private bool TryParseWall(UnknownEntity ue, bool isCurtainWall, out DecodedWall wall)
    {
        wall = null!;
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        var handles = TArchStringCipher.ReadRawHandles(raw);

        double x1, y1, x2, y2;
        double leftT = 120, rightT = 120, height = 3000, bulge = 0;
        double trimA = 0, trimB = 0, trimC = 0, trimD = 0;
        bool hasTrims = false;

        if (str.IsEncryptedFormat && raw.ObjectBitLength >= 290)
        {
            // Tail-anchored 3BD+3BD reader: handles standard R6/R7 (302b @34), TCH_CURTAIN_WALL (318b, +16b tail),
            // non-zero Z elevation (+64/+128b), and arbitrary TDBXDATAMAP_BLOCK header shifts (V2/V6/V8/Xianhai 430..790b)!
            int trailing = isCurtainWall ? 16 : 0;
            bool okPts = TryReadTailTwo3BD(raw, out x1, out y1, out x2, out y2, trailingBits: trailing, preferredStartBit: 34);
            if (!okPts && isCurtainWall)
                okPts = TryReadTailTwo3BD(raw, out x1, out y1, out x2, out y2, trailingBits: 0, preferredStartBit: 34);
            if (!okPts) return false;

            bulge = str.GetPayloadDouble(1, 0);
            leftT = str.GetPayloadDouble(3, 120);
            rightT = str.GetPayloadDouble(4, 120);
            height = str.GetPayloadDouble(5, 3000);
            trimA = str.GetPayloadDouble(11, 0);
            trimB = str.GetPayloadDouble(12, 0);
            trimC = str.GetPayloadDouble(13, 0);
            trimD = str.GetPayloadDouble(14, 0);
            hasTrims = true;
        }
        else
        {
            // T20 V3 (AC1027) & Legacy T20 (House-B) binary format with universal nibble-XOR struct + 80.08 trim tail
            if (!TryParseBinaryWallObjStream(raw, ref _preferredWallBitShift, out x1, out y1, out x2, out y2, out bulge, out leftT, out rightT, out height,
                    out trimA, out trimB, out trimC, out trimD, out hasTrims))
                return false;
        }

        if (!IsSaneCoord(x1, y1) || !IsSaneCoord(x2, y2))
            return false;

        // Defensive sanity guards so corrupted/unknown thicknesses or heights can never explode wall geometry
        leftT = double.IsFinite(leftT) ? Math.Abs(leftT) : 120;
        rightT = double.IsFinite(rightT) ? Math.Abs(rightT) : 120;
        if (leftT > 5000) leftT = 120;
        if (rightT > 5000) rightT = 120;
        if (!double.IsFinite(height) || height < 0 || height > 100000) height = 3000;

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        wall = new DecodedWall
        {
            Entity = ue,
            Strings = str,
            Handles = handles,
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            LeftThick = leftT,
            RightThick = rightT,
            Height = height,
            Bulge = bulge,
            TrimA = trimA, TrimB = trimB, TrimC = trimC, TrimD = trimD,
            HasTrims = hasTrims,
            IsCurtainWall = isCurtainWall,
            LayerIndex = layerIdx,
            Color = color,
            EntityId = _nextEntityId()
        };
        return true;
    }

    private static bool TryParseBinaryWallObjStream(
        RawDwgEntityData raw,
        ref int preferredBitShift,
        out double x1, out double y1, out double x2, out double y2,
        out double bulge, out double leftT, out double rightT, out double height,
        out double trimA, out double trimB, out double trimC, out double trimD, out bool hasTrims)
    {
        x1 = y1 = x2 = y2 = bulge = 0;
        leftT = 120; rightT = 120; height = 3000;
        trimA = trimB = trimC = trimD = 0;
        hasTrims = false;

        // Universal decoder for TArch T20 V3 (AC1027, z=0xA6/xor=0x6A) and legacy T20 (House-B, z=0xD3/xor=0x3D) binary walls:
        // Contains an obfuscated 84-byte struct where each byte is NibbleSwap(plainByte ^ xorKey).
        // Because Z1 = 0.0 (at struct offset +16) is 8 consecutive zero bytes, ANY non-zero byte z repeating >= 6 times
        // auto-calibrates xorKey = NibbleSwap(z) and locates struct start at (runPos - 16) at ANY header offset!
        var rd = raw.CreateReader();
        int nBytes = (int)(raw.ObjectBitLength / 8);
        if (nBytes < 100) return false;

        byte[] bytes = rd.ReadBytes(nBytes);
        for (int attempt = 0; attempt < 8; attempt++)
        {
            int bitShift = (preferredBitShift + attempt) & 7;
            byte[] arr = ShiftBytes(bytes, bitShift);
            int p = 16;
            while (p <= arr.Length - 6)
            {
                byte z = arr[p];
                if (z == 0 || arr[p + 1] != z || arr[p + 2] != z || arr[p + 3] != z || arr[p + 4] != z || arr[p + 5] != z)
                {
                    p++;
                    continue;
                }

                // Found repeating encoded zero byte z! Auto-calibrate xorKey = NibbleSwap(z).
                // Zero-byte runs occur at +16 (Z1=0), +40 (Z2=0), +48 (Bulge=0), OR — for curved walls with
                // non-zero/floating-dust Z1/Z2 and non-zero Bulge — inside +60 (Height), +68 (RightThick), +76 (LeftThick)!
                byte xorKey = (byte)((z << 4) | (z >> 4));
                var offCands = new List<int>(48);
                foreach (int anchor in new[] { p - 16, p - 48, p - 40, p - 60, p - 68, p - 76 })
                {
                    for (int d = -4; d <= 4; d++)
                    {
                        int cand = anchor + d;
                        if (cand >= 4 && cand <= arr.Length - 84 && !offCands.Contains(cand))
                            offCands.Add(cand);
                    }
                }
                foreach (int off in offCands)
                {
                    byte[] dec = new byte[Math.Min(104, arr.Length - off)];
                    for (int i = 0; i < dec.Length; i++)
                    {
                        byte v = arr[off + i];
                        v = (byte)((v << 4) | (v >> 4));
                        dec[i] = (byte)(v ^ xorKey);
                    }

                    double vx1 = BitConverter.ToDouble(dec, 0);
                    double vy1 = BitConverter.ToDouble(dec, 8);
                    double vz1 = BitConverter.ToDouble(dec, 16);
                    double vx2 = BitConverter.ToDouble(dec, 24);
                    double vy2 = BitConverter.ToDouble(dec, 32);
                    double vz2 = BitConverter.ToDouble(dec, 40);

                    if (!IsSaneCoord(vx1, vy1) || !IsSaneCoord(vx2, vy2)) continue;
                    if (!double.IsFinite(vz1) || !double.IsFinite(vz2) || Math.Abs(vz1) > 1e6 || Math.Abs(vz2) > 1e6) continue;
                    double len = double.Hypot(vx2 - vx1, vy2 - vy1);
                    if (len < 1.0 || len > 500000.0) continue;

                    double vBulge = BitConverter.ToDouble(dec, 48);
                    if (!double.IsFinite(vBulge) || Math.Abs(vBulge) > 10.0) vBulge = 0;

                    // Layout A (T20 V3 / AC1027): +0 End(X,Y,Z), +24 Start(X,Y,Z), +56 int32 flag, +60 Height, +68 RightThick, +76 LeftThick
                    // Verified 0.000mm against R6 (0x3B9C/0x6C57/0x6CC7/0xB7B0): endpoints & L/R thick are stored reversed relative to Handles[0..5] & TrimA..D!
                    double d60 = BitConverter.ToDouble(dec, 60);
                    double d68 = BitConverter.ToDouble(dec, 68);
                    double d76 = BitConverter.ToDouble(dec, 76);
                    bool matchedLayout = false;
                    bool isLayoutA = false;
                    if (double.IsFinite(d60) && (d60 == 0.0 || (d60 >= 100 && d60 <= 50000)) &&
                        double.IsFinite(d68) && double.IsFinite(d76) &&
                        d68 >= 0 && d76 >= 0 && d68 + d76 >= 10 && d68 + d76 <= 3000)
                    {
                        height = d60 > 0 ? d60 : 3000.0;
                        leftT = d76;
                        rightT = d68;
                        matchedLayout = true;
                        isLayoutA = true;
                    }
                    else if (double.IsFinite(d76) && (d76 == 0.0 || (d76 >= 100 && d76 <= 50000)) &&
                        double.IsFinite(d60) && double.IsFinite(d68) &&
                        d60 >= 0 && d68 >= 0 && d60 + d68 >= 10 && d60 + d68 <= 3000)
                    {
                        // Layout C (T8 / AC1018-style binary wall): +60 LeftThick, +68 RightThick, +76 Height (incl. 2D 0.0)
                        height = d76 > 0 ? d76 : 3000.0;
                        leftT = d60;
                        rightT = d68;
                        matchedLayout = true;
                    }
                    else
                    {
                        // Layout B (House-B legacy AC1032): require BOTH valid thickness and wall height to prevent false matches
                        bool foundT = false, foundH = false;
                        for (int tOff = 56; tOff + 8 <= dec.Length; tOff += 4)
                        {
                            double d = BitConverter.ToDouble(dec, tOff);
                            if (!foundT && double.IsFinite(d) && d >= 50 && d <= 500 && Math.Abs(d - Math.Round(d)) < 0.1)
                            {
                                leftT = d; rightT = d; foundT = true;
                            }
                            else if (!foundH && double.IsFinite(d) && d >= 1800 && d <= 12000 && Math.Abs(d - Math.Round(d)) < 0.1)
                            {
                                height = d; foundH = true;
                            }
                        }
                        matchedLayout = foundT && foundH;
                    }

                    if (!matchedLayout) continue;

                    if (isLayoutA)
                    {
                        x1 = vx2; y1 = vy2; x2 = vx1; y2 = vy1; bulge = vBulge;
                    }
                    else
                    {
                        x1 = vx1; y1 = vy1; x2 = vx2; y2 = vy2; bulge = vBulge;
                    }

                    // Locate the TArch 80.08 magic BD marker in the tail bitstream -> immediately followed by 4 BD trims (TrimA..D)!
                    long searchFrom = (off + 84) * 8L + bitShift;
                    long searchTo = raw.ObjectBitLength - 74;
                    for (long bp = searchFrom; bp <= searchTo; bp++)
                    {
                        rd.SetObjectPositionInBits(raw.ObjectStartBit + bp);
                        if (rd.ReadBit() || rd.ReadBit()) continue; // BD type 00 (raw 64-bit double)
                        double marker = rd.ReadRawDouble();
                        if (Math.Abs(marker - 80.08) < 1e-4)
                        {
                            try
                            {
                                double ta = rd.ReadBitDouble();
                                double tb = rd.ReadBitDouble();
                                double tc = rd.ReadBitDouble();
                                double td = rd.ReadBitDouble();
                                double maxTrim = Math.Max(len + (leftT + rightT) * 3.0, 3000.0);
                                if (double.IsFinite(ta) && double.IsFinite(tb) && double.IsFinite(tc) && double.IsFinite(td) &&
                                    Math.Abs(ta) < maxTrim && Math.Abs(tb) < maxTrim && Math.Abs(tc) < maxTrim && Math.Abs(td) < maxTrim)
                                {
                                    trimA = ta; trimB = tb; trimC = tc; trimD = td;
                                    hasTrims = true;
                                }
                            }
                            catch { }
                            break;
                        }
                    }
                    preferredBitShift = bitShift;
                    return true;
                }

                // Skip past this run of z bytes
                while (p < arr.Length && arr[p] == z) p++;
            }
        }
        return false;
    }

    private void EmitWall(DecodedWall w)
    {
        // Curved TArch arc wall: Bulge stores signed CCW included sweep angle in radians (-2*PI < theta < +2*PI)!
        // If arc is ultra-gentle (e.g. R > 10,000m), EmitCurvedWall returns false and falls back cleanly to straight wall!
        if (double.IsFinite(w.Bulge) && Math.Abs(w.Bulge) > 1e-4 && Math.Abs(w.Bulge) < Math.PI * 2.0 - 1e-3)
        {
            if (EmitCurvedWall(w))
                return;
        }

        double dx = w.X2 - w.X1;
        double dy = w.Y2 - w.Y1;
        double len = double.Hypot(dx, dy);
        if (len < 1e-3) return;

        double ux = dx / len;
        double uy = dy / len;
        // Left normal (CCW 90 deg) = (-uy, ux), Right normal = (uy, -ux)
        double nx = -uy;
        double ny = ux;

        double totalThick = w.LeftThick + w.RightThick;
        if (totalThick < 1.0) { w.LeftThick = 100; w.RightThick = 100; totalThick = 200; }

        // Apply TArch exact wall-face trim/extension distances (S[20..23]):
        // Positive = trimmed back at column/wall intersection; Negative = extended outward at L-corner!
        // Left face (+LeftThick): [trimStartL .. len - trimEndL]
        // Right face (-RightThick): [trimStartR .. len - trimEndR]
        double leftStart = 0, leftEnd = len;
        double rightStart = 0, rightEnd = len;
        if (w.HasTrims)
        {
            double maxExt = Math.Min(Math.Max(totalThick * 3.0, 1000.0), 5000.0);
            if (double.IsFinite(w.TrimA) && double.IsFinite(w.TrimB) &&
                Math.Abs(w.TrimA) < len + maxExt && Math.Abs(w.TrimB) < len + maxExt &&
                w.TrimA > -maxExt && w.TrimB > -maxExt)
            {
                leftStart = w.TrimA;
                leftEnd = len - w.TrimB;
            }
            if (double.IsFinite(w.TrimC) && double.IsFinite(w.TrimD) &&
                Math.Abs(w.TrimC) < len + maxExt && Math.Abs(w.TrimD) < len + maxExt &&
                w.TrimC > -maxExt && w.TrimD > -maxExt)
            {
                rightStart = w.TrimC;
                rightEnd = len - w.TrimD;
            }
            // If wall segment is completely swallowed by columns/intersecting walls on both sides, skip drawing
            if (leftEnd - leftStart < 0.5 && rightEnd - rightStart < 0.5)
                return;
        }

        // Exact TArch neighbor handle slots:
        // Start end: Handles[0] (start column), Handles[2], Handles[3] (start connecting walls)
        // End end:   Handles[1] (end column),   Handles[4], Handles[5] (end connecting walls)
        bool hasNeighborAtStart = w.Handles.Count >= 4 && (w.Handles[0] != 0 || w.Handles[2] != 0 || w.Handles[3] != 0);
        bool hasNeighborAtEnd = w.Handles.Count >= 6 && (w.Handles[1] != 0 || w.Handles[4] != 0 || w.Handles[5] != 0);

        // Collect opening cutout intervals [uStart, uEnd] along the wall axis
        var cuts = new List<(double A, double B)>();
        foreach (var op in w.Openings)
        {
            double u = (op.X - w.X1) * ux + (op.Y - w.Y1) * uy;
            double halfW = op.Width * 0.5;
            double a = u - halfW;
            double b = u + halfW;
            if (b - a > 10)
                cuts.Add((a, b));
        }
        cuts.Sort((p, q) => p.A.CompareTo(q.A));

        double minU = Math.Min(leftStart, rightStart);
        double maxU = Math.Max(leftEnd, rightEnd);
        var segs = SubtractIntervals(minU, maxU, cuts);
        var bounds = CadBounds.Empty;

        foreach (var (s0, s1) in segs)
        {
            double l0 = Math.Max(s0, leftStart), l1 = Math.Min(s1, leftEnd);
            double r0 = Math.Max(s0, rightStart), r1 = Math.Min(s1, rightEnd);

            bool drawL = l1 - l0 >= 0.5;
            bool drawR = r1 - r0 >= 0.5;
            if (!drawL && !drawR) continue;

            double lx1 = w.X1 + ux * l0 + nx * w.LeftThick;
            double ly1 = w.Y1 + uy * l0 + ny * w.LeftThick;
            double lx2 = w.X1 + ux * l1 + nx * w.LeftThick;
            double ly2 = w.Y1 + uy * l1 + ny * w.LeftThick;

            double rx1 = w.X1 + ux * r0 - nx * w.RightThick;
            double ry1 = w.Y1 + uy * r0 - ny * w.RightThick;
            double rx2 = w.X1 + ux * r1 - nx * w.RightThick;
            double ry2 = w.Y1 + uy * r1 - ny * w.RightThick;

            if (drawL)
                AddLine(lx1, ly1, lx2, ly2, w.Color, w.LayerIndex, w.IsCurtainWall ? 0.25f : 0.35f, CadLineStyle.Solid, w.EntityId, ref bounds);
            if (drawR)
                AddLine(rx1, ry1, rx2, ry2, w.Color, w.LayerIndex, w.IsCurtainWall ? 0.25f : 0.35f, CadLineStyle.Solid, w.EntityId, ref bounds);

            // End caps at opening jambs and true free wall ends
            bool hasCutAtStart = cuts.Any(c => Math.Abs(c.B - s0) < 1.5);
            bool hasCutAtEnd = cuts.Any(c => Math.Abs(c.A - s1) < 1.5);

            if (drawL && drawR && (hasCutAtStart || (!hasNeighborAtStart && Math.Abs(s0 - minU) < 1.0)))
                AddLine(lx1, ly1, rx1, ry1, w.Color, w.LayerIndex, 0.30f, CadLineStyle.Solid, w.EntityId, ref bounds);
            if (drawL && drawR && (hasCutAtEnd || (!hasNeighborAtEnd && Math.Abs(s1 - maxU) < 1.0)))
                AddLine(lx2, ly2, rx2, ry2, w.Color, w.LayerIndex, 0.30f, CadLineStyle.Solid, w.EntityId, ref bounds);
        }

        // Register rich native TArch metadata for click-to-inspect!
        var meta = CreateMetadata(w.Entity, w.EntityId,
            w.IsCurtainWall ? "TCH_CURTAIN_WALL" : "TCH_WALL",
            w.IsCurtainWall ? "天正幕墙 (TDbCurtainWall)" : "天正墙体 (TDbWall)",
            w.LayerIndex, bounds);
        meta.Properties["墙厚"] = $"{totalThick:F0} mm (左 {w.LeftThick:F0} / 右 {w.RightThick:F0})";
        meta.Properties["墙高"] = $"{w.Height:F0} mm";
        meta.Properties["墙长"] = $"{len:F1} mm";
        meta.Properties["关联门窗数"] = w.Openings.Count.ToString();
        if (w.Strings.DataMap.TryGetValue("T20s1", out string? mat) && !string.IsNullOrEmpty(mat))
            meta.Properties["材料"] = mat;
        if (w.Strings.DataMap.TryGetValue("T20s4", out string? subMat) && !string.IsNullOrEmpty(subMat))
            meta.Properties["构造"] = subMat;
        _scene.Entities[w.EntityId] = meta;
    }

    private bool EmitCurvedWall(DecodedWall w)
    {
        double dx = w.X2 - w.X1;
        double dy = w.Y2 - w.Y1;
        double chord = double.Hypot(dx, dy);
        if (chord < 1e-3) return false;

        double theta = w.Bulge; // Signed CCW sweep angle in radians from P1 to P2
        double halfTheta = Math.Abs(theta) * 0.5;
        double sinHalf = Math.Sin(halfTheta);
        if (sinHalf < 1e-5) return false;

        double radius = chord / (2.0 * sinHalf);
        // Ultra-gentle arc whose sagitta is tiny or radius exceeds 1e7 -> fall back to straight wall!
        if (!double.IsFinite(radius) || radius > 1e7) return false;

        double ux = dx / chord, uy = dy / chord;
        double nx = -uy, ny = ux; // Left normal of chord P1->P2
        double dCenter = (chord * 0.5) / Math.Tan(theta * 0.5);
        double cx = (w.X1 + w.X2) * 0.5 + nx * dCenter;
        double cy = (w.Y1 + w.Y2) * 0.5 + ny * dCenter;

        double totalThick = w.LeftThick + w.RightThick;
        if (totalThick < 1.0) { w.LeftThick = 100; w.RightThick = 100; totalThick = 200; }

        double sgn = theta > 0 ? 1.0 : -1.0;
        double rLeft = Math.Max(1.0, radius - sgn * w.LeftThick);
        double rRight = Math.Max(1.0, radius + sgn * w.RightThick);
        double arcLen = radius * Math.Abs(theta);
        double startRad = Math.Atan2(w.Y1 - cy, w.X1 - cx);

        // Apply optional arc-length trims (positive trims inward, negative extends outward)
        double leftStart = 0, leftEnd = arcLen;
        double rightStart = 0, rightEnd = arcLen;
        if (w.HasTrims)
        {
            double maxExt = Math.Min(Math.Max(totalThick * 3.0, 1000.0), 5000.0);
            if (double.IsFinite(w.TrimA) && double.IsFinite(w.TrimB) &&
                Math.Abs(w.TrimA) < arcLen + maxExt && Math.Abs(w.TrimB) < arcLen + maxExt &&
                w.TrimA > -maxExt && w.TrimB > -maxExt)
            {
                leftStart = w.TrimA;
                leftEnd = arcLen - w.TrimB;
            }
            if (double.IsFinite(w.TrimC) && double.IsFinite(w.TrimD) &&
                Math.Abs(w.TrimC) < arcLen + maxExt && Math.Abs(w.TrimD) < arcLen + maxExt &&
                w.TrimC > -maxExt && w.TrimD > -maxExt)
            {
                rightStart = w.TrimC;
                rightEnd = arcLen - w.TrimD;
            }
            if (leftEnd - leftStart < 0.5 && rightEnd - rightStart < 0.5)
                return true;
        }

        bool hasNeighborAtStart = w.Handles.Count >= 4 && (w.Handles[0] != 0 || w.Handles[2] != 0 || w.Handles[3] != 0);
        bool hasNeighborAtEnd = w.Handles.Count >= 6 && (w.Handles[1] != 0 || w.Handles[4] != 0 || w.Handles[5] != 0);

        // Project openings onto arc-length parameter u in [0..arcLen], checking adjacent 2*PI wraps so openings straddling start/end cut cleanly!
        var cuts = new List<(double A, double B)>();
        double minU = Math.Min(leftStart, rightStart);
        double maxU = Math.Max(leftEnd, rightEnd);
        foreach (var op in w.Openings)
        {
            if (op.Width <= 10) continue;
            double aOp = Math.Atan2(op.Y - cy, op.X - cx);
            double baseDelta = (aOp - startRad) * sgn;
            while (baseDelta < -Math.PI) baseDelta += Math.PI * 2.0;
            while (baseDelta > Math.PI) baseDelta -= Math.PI * 2.0;
            double halfW = op.Width * 0.5;

            foreach (double shift in new[] { 0.0, Math.PI * 2.0, -Math.PI * 2.0 })
            {
                double u = (baseDelta + shift) * radius;
                if (u + halfW > minU && u - halfW < maxU)
                    cuts.Add((u - halfW, u + halfW));
            }
        }
        cuts.Sort((p, q) => p.A.CompareTo(q.A));

        var segs = SubtractIntervals(minU, maxU, cuts);
        var bounds = CadBounds.Empty;
        float wallLw = w.IsCurtainWall ? 0.25f : 0.35f;

        void EmitArcFace(double rad, double u0, double u1, float lw)
        {
            if (rad <= 0.5 || u1 - u0 < 0.5) return;
            double a0 = startRad + sgn * (u0 / radius);
            double a1 = startRad + sgn * (u1 / radius);
            double deg0 = (sgn > 0 ? a0 : a1) * 180.0 / Math.PI;
            double sweepDeg = Math.Abs(a1 - a0) * 180.0 / Math.PI;
            if (sweepDeg < 1e-3) return;
            _scene.Arcs.Add(new CadArcItem
            {
                Cx = cx, Cy = cy, Radius = rad,
                StartAngleDeg = (float)deg0, SweepAngleDeg = (float)sweepDeg, IsFullCircle = false,
                Color = w.Color, LayerIndex = w.LayerIndex, LineWeight = lw,
                LineStyle = CadLineStyle.Solid, EntityId = w.EntityId
            });
            // Expand bounds with start, mid, and end arc points
            double am = (a0 + a1) * 0.5;
            bounds.Expand(cx + rad * Math.Cos(a0), cy + rad * Math.Sin(a0));
            bounds.Expand(cx + rad * Math.Cos(am), cy + rad * Math.Sin(am));
            bounds.Expand(cx + rad * Math.Cos(a1), cy + rad * Math.Sin(a1));
        }

        foreach (var (s0, s1) in segs)
        {
            double l0 = Math.Max(s0, leftStart), l1 = Math.Min(s1, leftEnd);
            double r0 = Math.Max(s0, rightStart), r1 = Math.Min(s1, rightEnd);
            bool drawL = l1 - l0 >= 0.5;
            bool drawR = r1 - r0 >= 0.5;
            if (!drawL && !drawR) continue;

            if (drawL) EmitArcFace(rLeft, l0, l1, wallLw);
            if (drawR) EmitArcFace(rRight, r0, r1, wallLw);

            // Radial end caps at opening jambs and true free wall ends
            bool hasCutAtStart = cuts.Any(c => Math.Abs(c.B - s0) < 1.5);
            bool hasCutAtEnd = cuts.Any(c => Math.Abs(c.A - s1) < 1.5);
            if (drawL && drawR && (hasCutAtStart || (!hasNeighborAtStart && Math.Abs(s0 - minU) < 1.0)))
            {
                double al = startRad + sgn * (l0 / radius);
                double ar = startRad + sgn * (r0 / radius);
                AddLine(cx + rLeft * Math.Cos(al), cy + rLeft * Math.Sin(al),
                        cx + rRight * Math.Cos(ar), cy + rRight * Math.Sin(ar),
                        w.Color, w.LayerIndex, 0.30f, CadLineStyle.Solid, w.EntityId, ref bounds);
            }
            if (drawL && drawR && (hasCutAtEnd || (!hasNeighborAtEnd && Math.Abs(s1 - maxU) < 1.0)))
            {
                double al = startRad + sgn * (l1 / radius);
                double ar = startRad + sgn * (r1 / radius);
                AddLine(cx + rLeft * Math.Cos(al), cy + rLeft * Math.Sin(al),
                        cx + rRight * Math.Cos(ar), cy + rRight * Math.Sin(ar),
                        w.Color, w.LayerIndex, 0.30f, CadLineStyle.Solid, w.EntityId, ref bounds);
            }
        }

        var meta = CreateMetadata(w.Entity, w.EntityId,
            w.IsCurtainWall ? "TCH_CURTAIN_WALL" : "TCH_WALL",
            w.IsCurtainWall ? "天正弧形幕墙 (TDbCurtainWall)" : "天正弧形墙体 (TDbWall)",
            w.LayerIndex, bounds);
        meta.Properties["墙厚"] = $"{totalThick:F0} mm (左 {w.LeftThick:F0} / 右 {w.RightThick:F0})";
        meta.Properties["弧墙半径"] = $"{radius:F1} mm (圆心角 {Math.Abs(theta) * 180.0 / Math.PI:F1}°)";
        meta.Properties["墙高"] = $"{w.Height:F0} mm";
        meta.Properties["弧长"] = $"{arcLen:F1} mm";
        meta.Properties["关联门窗数"] = w.Openings.Count.ToString();
        _scene.Entities[w.EntityId] = meta;
        return true;
    }

    #endregion

    #region TCH_COLUMN

    private bool DecodeAndEmitColumn(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        var rd = raw.CreateReader();

        double cx = 0, cy = 0;
        var ptsX = new List<double>();
        var ptsY = new List<double>();
        var bulges = new List<double>();

        double colH = 3000;
        if (str.IsEncryptedFormat && raw.ObjectBitLength >= 500)
        {
            // Adaptive encrypted TCH_COLUMN reader: handles R6/R7 (868b @348), V6 (706..770b), and Xianhai/3D Z!=0 (932b @412)!
            long loopStart = -1;
            int expectedCount = 0;

            // Fast path for standard 868b columns (@196 center + @348 vertices)
            if (raw.ObjectBitLength == 868)
            {
                rd.SetObjectPositionInBits(raw.ObjectStartBit + 196);
                cy = rd.ReadBitDouble();
                _ = rd.ReadBitDouble();
                cx = rd.ReadBitDouble();
                if (IsSaneCoord(cx, cy))
                {
                    loopStart = 348;
                    expectedCount = 64;
                }
            }

            // Dynamic vertex loop finder for any other bit length (706b, 770b, 932b, DataMap shifts, Z!=0)
            if (loopStart < 0)
            {
                loopStart = FindPolylineVertexLoopStart(raw, out expectedCount, maxEdgeLen: 10000.0, preferTail: true);
            }

            if (loopStart >= 0)
            {
                long vPos = raw.ObjectStartBit + loopStart;
                while (vPos + 128 <= raw.ObjectEndBit && ptsX.Count < Math.Max(4, expectedCount) && ptsX.Count < 64)
                {
                    rd.SetObjectPositionInBits(vPos);
                    double vx = rd.ReadRawDouble();
                    double vy = rd.ReadRawDouble();
                    double bulge = rd.ObjectBitsRemaining >= 2 ? rd.ReadBitDouble() : 0.0;
                    if (!IsSaneCoord(vx, vy)) break;
                    if (ptsX.Count > 0 && double.Hypot(vx - ptsX[0], vy - ptsY[0]) > 15000) break;
                    ptsX.Add(vx);
                    ptsY.Add(vy);
                    bulges.Add(double.IsFinite(bulge) ? bulge : 0.0);
                    vPos = rd.ObjectPositionInBits;
                }
            }
            if (ptsX.Count >= 3 && (Math.Abs(cx) < 1e-6 && Math.Abs(cy) < 1e-6))
            {
                cx = ptsX.Average();
                cy = ptsY.Average();
            }
            colH = str.GetPayloadDouble(1, 3000);
        }
        else if (raw.ObjectBitLength >= 700)
        {
            // Verified sequential layout for T8 (AC1018/AC1032 948b -> @110) and T20 V3 (AC1027 1110b -> @272) binary TCH_COLUMN:
            // @centerOff: 3BD center (X, Y, Z), +8b, BS vertexCount, vertex loop (2RD X,Y + BD bulge), BD colH
            foreach (long centerOff in new[] { 110L, 272L })
            {
                if (centerOff + 400 > raw.ObjectBitLength) continue;
                try
                {
                    rd.SetObjectPositionInBits(raw.ObjectStartBit + centerOff);
                    double tcx = rd.ReadBitDouble();
                    double tcy = rd.ReadBitDouble();
                    double tcz = rd.ReadBitDouble();
                    if (!IsSaneCoord(tcx, tcy) || Math.Abs(tcz) > 1e6 || (Math.Abs(tcx) < 1 && Math.Abs(tcy) < 1))
                        continue;

                    long afterC = rd.ObjectPositionInBits;
                    rd.SetObjectPositionInBits(afterC + 8);
                    int vCount = rd.ReadBitShort();
                    if (vCount < 3 || vCount > 64) continue;

                    var tx = new List<double>(vCount);
                    var ty = new List<double>(vCount);
                    var tb = new List<double>(vCount);
                    for (int i = 0; i < vCount && rd.ObjectBitsRemaining >= 130; i++)
                    {
                        double vx = rd.ReadRawDouble();
                        double vy = rd.ReadRawDouble();
                        double bulge = rd.ReadBitDouble();
                        if (!IsSaneCoord(vx, vy) || double.Hypot(vx - tcx, vy - tcy) > 15000)
                            break;
                        tx.Add(vx); ty.Add(vy); tb.Add(double.IsFinite(bulge) ? bulge : 0.0);
                    }
                    if (tx.Count >= 3)
                    {
                        cx = tcx; cy = tcy;
                        ptsX.AddRange(tx); ptsY.AddRange(ty); bulges.AddRange(tb);
                        if (rd.ObjectBitsRemaining >= 2)
                        {
                            double hVal = rd.ReadBitDouble();
                            if (double.IsFinite(hVal) && hVal >= 500 && hVal <= 50000) colH = hVal;
                        }
                        break;
                    }
                }
                catch { }
            }

            // Fallback dynamic vertex loop finder for non-standard binary columns
            if (ptsX.Count < 3)
            {
                long ls = FindPolylineVertexLoopStart(raw, out int vc, maxEdgeLen: 10000.0, preferTail: true);
                if (ls >= 0 && vc >= 3)
                {
                    long vp = raw.ObjectStartBit + ls;
                    for (int i = 0; i < vc && vp + 128 <= raw.ObjectEndBit; i++)
                    {
                        rd.SetObjectPositionInBits(vp);
                        ptsX.Add(rd.ReadRawDouble());
                        ptsY.Add(rd.ReadRawDouble());
                        double b = rd.ObjectBitsRemaining >= 2 ? rd.ReadBitDouble() : 0.0;
                        bulges.Add(double.IsFinite(b) ? b : 0.0);
                        vp = rd.ObjectPositionInBits;
                    }
                    if (ptsX.Count >= 3) { cx = ptsX.Average(); cy = ptsY.Average(); }
                }
            }
        }

        if (ptsX.Count < 3)
            return false;

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();

        // Expand any curved bulge segments into smooth polyline vertices
        ExpandBulgePolygon(ptsX, ptsY, bulges, closed: true, out double[] xs, out double[] ys);

        var bounds = CadBounds.Empty;
        for (int i = 0; i < xs.Length; i++) bounds.Expand(xs[i], ys[i]);

        _scene.Polylines.Add(new CadPolylineItem
        {
            Xs = xs,
            Ys = ys,
            IsClosed = true,
            IsFilled = true,
            StrokeColor = color,
            FillColor = color,
            FillAlpha = 140, // Architectural structural column solid/semi-solid fill
            LayerIndex = layerIdx,
            LineWeight = 0.40f,
            LineStyle = CadLineStyle.Solid,
            EntityId = entityId,
            Bounds = bounds
        });

        double sideA = double.Hypot(ptsX[1] - ptsX[0], ptsY[1] - ptsY[0]);
        double sideB = ptsX.Count >= 3 ? double.Hypot(ptsX[2] - ptsX[1], ptsY[2] - ptsY[1]) : sideA;

        var meta = CreateMetadata(ue, entityId, "TCH_COLUMN", "天正柱 (TDbColumn)", layerIdx, bounds);
        meta.Properties["截面尺寸"] = ptsX.Count == 4 ? $"{sideA:F0} × {sideB:F0} mm" : $"{ptsX.Count} 边形柱";
        meta.Properties["柱高"] = $"{colH:F0} mm";
        meta.Properties["中心坐标"] = $"({cx:F1}, {cy:F1})";
        if (str.DataMap.TryGetValue("T20s1", out string? mat) && !string.IsNullOrEmpty(mat))
            meta.Properties["材质"] = mat;
        _scene.Entities[entityId] = meta;
        return true;
    }

    #endregion

    #region TCH_OPENING

    private bool TryParseOpening(UnknownEntity ue, out DecodedOpening op)
    {
        op = null!;
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        var handles = TArchStringCipher.ReadRawHandles(raw);

        double cx, cy, lx, ly;
        double width = 1000, height = 2100, angleRad = 0;
        int flipCode = 0;
        int openingType = 0; // 0=Door, 1=Window, 2=WallOpening (墙洞/门洞)
        bool isWindow = false;
        string codeLabel = "";
        double textFactor = 3.5;
        double scale = str.GetHeaderDouble(0, 100.0);
        if (scale <= 1) scale = 100.0;

        if (str.IsEncryptedFormat && raw.ObjectBitLength >= 290)
        {
            // Tail-anchored 3BD+3BD reader for T20 encrypted TCH_OPENING (302..470b across V2/V6/V8/V9/V10 & Z!=0)
            if (!TryReadTailTwo3BD(raw, out cx, out cy, out lx, out ly, trailingBits: 0, preferredStartBit: 52))
                return false;

            width = str.GetPayloadDouble(1, 1000);
            height = str.GetPayloadDouble(3, 2100);
            angleRad = str.GetPayloadDouble(4, 0);
            flipCode = str.GetPayloadInt(5, 0);
            openingType = str.GetPayloadInt(6, 0);
            isWindow = openingType == 1;
            codeLabel = str.GetPayloadString(8, "");
            textFactor = str.GetPayloadDouble(10, 3.5);
        }
        else if (raw.ObjectBitLength >= 600)
        {
            // Verified sequential layout for T20 V3 (AC1027), T8 (AC1032), and AC1018 binary TCH_OPENING:
            // @8: BD scale; then centerOff (@128 in AC1021+; shifted past inline header strings in AC1018):
            // 3BD center (X,Y,Z), BD width, BD sill, BD height, BD angleRad, RC flip, RC isWindow, BS(0), 3BD labelPos, +4b, BD textFactor
            var rd = raw.CreateReader();
            rd.SetObjectPositionInBits(raw.ObjectStartBit + 8);
            double scVal = rd.ReadBitDouble();
            if (double.IsFinite(scVal) && scVal >= 10 && scVal <= 1000) scale = scVal;

            long centerOff = 128;
            bool foundCenter = false;
            if (raw.HasSeparateTextStream)
            {
                foundCenter = TryVerifyBinaryOpeningAt(raw, 128);
            }
            if (!foundCenter)
            {
                // In AC1018 (or T8 variants with inline header tags like "门窗用途"+"普通窗"), scan bit offsets for valid opening struct!
                long maxScan = Math.Min(420, raw.ObjectBitLength - 400);
                for (long cand = 96; cand <= maxScan; cand++)
                {
                    if (TryVerifyBinaryOpeningAt(raw, cand))
                    {
                        centerOff = cand;
                        foundCenter = true;
                        break;
                    }
                }
            }
            if (!foundCenter) return false;

            rd.SetObjectPositionInBits(raw.ObjectStartBit + centerOff);
            cx = rd.ReadBitDouble();
            cy = rd.ReadBitDouble();
            _ = rd.ReadBitDouble(); // cz (can be window sill Z=900!)
            width = rd.ReadBitDouble();
            _ = rd.ReadBitDouble(); // sill / offset
            height = rd.ReadBitDouble();
            angleRad = rd.ReadBitDouble();
            if (!double.IsFinite(angleRad) || Math.Abs(angleRad) > 100) angleRad = 0;

            if (rd.ObjectBitsRemaining >= 18)
            {
                flipCode = rd.ReadByte() & 3;
                openingType = rd.ReadByte();
                isWindow = openingType == 1;
                _ = rd.ReadBitShort(); // 2-bit flag
            }
            else
            {
                isWindow = str.DataMap.Values.Any(v => v.Contains("窗"));
                if (isWindow) openingType = 1;
            }

            lx = cx; ly = cy;
            if (rd.ObjectBitsRemaining >= 6)
            {
                try
                {
                    double tlx = rd.ReadBitDouble();
                    double tly = rd.ReadBitDouble();
                    _ = rd.ReadBitDouble();
                    if (IsSaneCoord(tlx, tly) && double.Hypot(tlx - cx, tly - cy) < 20000)
                    {
                        lx = tlx; ly = tly;
                    }
                    if (rd.ObjectBitsRemaining >= 6)
                    {
                        rd.SetObjectPositionInBits(rd.ObjectPositionInBits + 4);
                        double tf = rd.ReadBitDouble();
                        if (double.IsFinite(tf) && tf >= 1.0 && tf <= 20.0) textFactor = tf;
                    }
                }
                catch { }
            }

            codeLabel = str.PayloadValues.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";
        }
        else
        {
            return false;
        }

        if (!IsSaneCoord(cx, cy) || width <= 1 || width > 50000)
            return false;

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        ulong blk2d = handles.Count > 0 ? handles[0] : 0;
        ulong blk3d = handles.Count > 1 ? handles[1] : 0;
        ulong hostWall = handles.Count > 2 ? handles[2] : 0;

        bool isWallOpening = (openingType == 2) || (blk2d == 0 && blk3d == 0 && !isWindow &&
            (ue.Layer?.Name?.Contains("墙洞") == true || ue.Layer?.Name?.Contains("洞口") == true));

        // Also detect window by 2D block name
        if (blk2d != 0 && _doc.TryGetCadObject(blk2d, out CadObject? bObj) && bObj is BlockRecord br)
        {
            if (br.Name.Contains("WIN", StringComparison.OrdinalIgnoreCase))
            {
                isWindow = true;
                isWallOpening = false;
            }
        }

        op = new DecodedOpening
        {
            Entity = ue,
            Strings = str,
            Handles = handles,
            Cx = cx, Cy = cy,
            LabelX = IsSaneCoord(lx, ly) ? lx : cx,
            LabelY = IsSaneCoord(lx, ly) ? ly : cy,
            Width = width,
            Height = height,
            WallThick = 240.0, // overridden by linked hostWall when available
            AngleRad = angleRad,
            FlipCode = flipCode,
            IsWindow = isWindow,
            IsWallOpening = isWallOpening,
            CodeLabel = codeLabel,
            TextHeightFactor = textFactor > 0.5 ? textFactor : 3.5,
            Scale = scale,
            Block2DHandle = blk2d,
            HostWallHandle = hostWall,
            LayerIndex = layerIdx,
            Color = color,
            EntityId = _nextEntityId()
        };
        return true;
    }

    private void EmitOpening(DecodedOpening op)
    {
        var bounds = CadBounds.Empty;

        // Quadrant flip code verified 1:1 against T20 ground truth:
        // 0:(+,+), 1:(-,+), 2:(-,-), 3:(+,-)
        double sxSign = (op.FlipCode == 1 || op.FlipCode == 2) ? -1.0 : 1.0;
        double sySign = (op.FlipCode == 2 || op.FlipCode == 3) ? -1.0 : 1.0;

        double sx = sxSign * op.Width;
        double sy = sySign * (op.IsWindow ? op.WallThick : op.Width);

        bool emittedBlock = false;
        if (op.Block2DHandle != 0 &&
            _doc.TryGetCadObject(op.Block2DHandle, out CadObject? blkObj) &&
            blkObj is BlockRecord br &&
            br.Entities.Count > 0)
        {
            _emitBlock(br, op.Cx, op.Cy, sx, sy, op.AngleRad, op.LayerIndex, op.Color, op.EntityId, ref bounds);
            emittedBlock = true;
        }

        if (!emittedBlock)
        {
            // Clean architectural fallback if 2D block definition is missing
            double cos = Math.Cos(op.AngleRad), sin = Math.Sin(op.AngleRad);
            double hw = op.Width * 0.5;
            double ht = op.WallThick * 0.5;
            if (op.IsWallOpening)
            {
                // Plain TArch wall opening / doorway (墙洞/门洞): 2 outer face lines only, no window glazing lines!
                EmitLocalLine(op.Cx, op.Cy, cos, sin, -hw, -ht, hw, -ht, op.Color, op.LayerIndex, 0.25f, op.EntityId, ref bounds);
                EmitLocalLine(op.Cx, op.Cy, cos, sin, -hw, ht, hw, ht, op.Color, op.LayerIndex, 0.25f, op.EntityId, ref bounds);
            }
            else if (op.IsWindow)
            {
                EmitLocalLine(op.Cx, op.Cy, cos, sin, -hw, -ht, hw, -ht, op.Color, op.LayerIndex, 0.25f, op.EntityId, ref bounds);
                EmitLocalLine(op.Cx, op.Cy, cos, sin, -hw, ht, hw, ht, op.Color, op.LayerIndex, 0.25f, op.EntityId, ref bounds);
                EmitLocalLine(op.Cx, op.Cy, cos, sin, -hw, -ht * 0.33, hw, -ht * 0.33, op.Color, op.LayerIndex, 0.2f, op.EntityId, ref bounds);
                EmitLocalLine(op.Cx, op.Cy, cos, sin, -hw, ht * 0.33, hw, ht * 0.33, op.Color, op.LayerIndex, 0.2f, op.EntityId, ref bounds);
                EmitLocalLine(op.Cx, op.Cy, cos, sin, -hw, -ht, -hw, ht, op.Color, op.LayerIndex, 0.25f, op.EntityId, ref bounds);
                EmitLocalLine(op.Cx, op.Cy, cos, sin, hw, -ht, hw, ht, op.Color, op.LayerIndex, 0.25f, op.EntityId, ref bounds);
            }
            else
            {
                // Single leaf door leaf + 90 deg swing arc (exact orientation for all 4 FlipCodes 0..3!)
                double hx = -hw * sxSign;
                double leafLen = op.Width;
                EmitLocalLine(op.Cx, op.Cy, cos, sin, hx, 0, hx, leafLen * sySign, op.Color, op.LayerIndex, 0.25f, op.EntityId, ref bounds);
                double arcCx = op.Cx + hx * cos;
                double arcCy = op.Cy + hx * sin;
                double aClosed = Math.Atan2(sxSign * sin, sxSign * cos) * 180.0 / Math.PI;
                double aOpen = Math.Atan2(sySign * cos, -sySign * sin) * 180.0 / Math.PI;
                double startDeg = (sxSign * sySign > 0) ? aClosed : aOpen;
                _scene.Arcs.Add(new CadArcItem
                {
                    Cx = arcCx, Cy = arcCy, Radius = leafLen,
                    StartAngleDeg = (float)startDeg,
                    SweepAngleDeg = 90f, IsFullCircle = false,
                    Color = op.Color, LayerIndex = op.LayerIndex, LineWeight = 0.2f,
                    EntityId = op.EntityId
                });
                bounds.Expand(arcCx - leafLen, arcCy - leafLen);
                bounds.Expand(arcCx + leafLen, arcCy + leafLen);
            }
        }

        // Opening code label (e.g. "M1221", "C7018")
        if (!string.IsNullOrWhiteSpace(op.CodeLabel))
        {
            double textH = op.TextHeightFactor * op.Scale * 0.85;
            if (textH < 120) textH = 250;
            if (textH > 1200) textH = 600;
            double deg = NormalizeReadableAngleDeg(op.AngleRad * 180.0 / Math.PI);
            AddText(op.LabelX, op.LabelY, op.CodeLabel, textH, (float)deg, 1, 1, op.Color, op.LayerIndex, op.EntityId, ref bounds);
        }

        string usage = op.Strings.DataMap.TryGetValue("门窗用途", out string? u)
            ? u
            : (op.IsWallOpening ? "墙洞" : (op.IsWindow ? "窗" : "门"));
        var meta = CreateMetadata(op.Entity, op.EntityId, "TCH_OPENING", $"天正门窗 ({op.CodeLabel})", op.LayerIndex, bounds);
        meta.Properties["编号"] = string.IsNullOrEmpty(op.CodeLabel) ? "-" : op.CodeLabel;
        meta.Properties["用途"] = usage;
        meta.Properties["洞口宽 × 高"] = $"{op.Width:F0} × {op.Height:F0} mm";
        meta.Properties["宿主墙厚"] = $"{op.WallThick:F0} mm";
        meta.Properties["旋转角"] = $"{op.AngleRad * 180.0 / Math.PI:F2}°";
        _scene.Entities[op.EntityId] = meta;
    }

    #endregion

    #region TCH_AXIS_LABEL

    private bool DecodeAndEmitAxisLabel(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        var rd = raw.CreateReader();

        double x1, y1, x2, y2;
        double scale = 100.0;
        var items = new List<(string Label, double Spacing)>();
        double circleDiaFactor = 10.0;
        double textHFactor = 5.0;

        if (str.IsEncryptedFormat && raw.ObjectBitLength >= 280)
        {
            // Tail-anchored 4RD (Y1, X1, Y2, X2) reader:
            // R6/R7 (300b) -> @44, V6/V2/Xianhai (312b) -> @56, V2 (292b) -> @36 — ALWAYS ObjectEndBit - 256!
            // For extended/curved axis labels (>320b, e.g. 388b), also probe @56, @44, and scan!
            x1 = y1 = x2 = y2 = 0;
            bool gotPts = false;
            long tailOff = raw.ObjectBitLength - 256;
            long[] candOffs = raw.ObjectBitLength <= 336
                ? new[] { tailOff, 56L, 44L, 36L }
                : new[] { 56L, 44L, tailOff, 68L, 36L };

            foreach (long off in candOffs)
            {
                if (off < 16 || off + 256 > raw.ObjectBitLength) continue;
                rd.SetObjectPositionInBits(raw.ObjectStartBit + off);
                double ty1 = rd.ReadRawDouble();
                double tx1 = rd.ReadRawDouble();
                double ty2 = rd.ReadRawDouble();
                double tx2 = rd.ReadRawDouble();
                if (IsSaneCoord(tx1, ty1) && IsSaneCoord(tx2, ty2))
                {
                    double al = double.Hypot(tx1 - tx2, ty1 - ty2);
                    if (al >= 10.0 && al < 5e7)
                    {
                        x1 = tx1; y1 = ty1; x2 = tx2; y2 = ty2;
                        gotPts = true;
                        break;
                    }
                }
            }
            if (!gotPts) return false;

            scale = str.GetHeaderDouble(0, 100.0);
            if (!double.IsFinite(scale) || scale <= 0.01 || scale > 5000) scale = 100.0;

            int count = str.GetPayloadInt(2, 0);
            if (count <= 0 || count > 200) return false;

            int idx = 3;
            for (int i = 0; i < count && idx + 2 < str.PayloadValues.Count; i++)
            {
                string label = str.PayloadValues[idx + 1];
                double spacing = str.GetPayloadDouble(idx + 2, 0);
                items.Add((label, spacing));
                idx += 3;
            }
            if (items.Count < count) return false;
            circleDiaFactor = str.GetPayloadDouble(idx + 1, 10.0);
            textHFactor = str.GetPayloadDouble(idx + 3, 5.0);
        }
        else if (raw.ObjectBitLength >= 400)
        {
            // Adaptive T20 V3 / AC1018 / AC1021 / AC1027 / AC1032 binary TCH_AXIS_LABEL:
            // @8: BD scale; afterScale + 30 (standard) or +42 (AC1027 with header tag "变前项排列编号")
            // or past inline TV tag in AC1018 -> 4RD (X1, Y1, X2, Y2), BS(0), count, entries!
            rd.SetObjectPositionInBits(raw.ObjectStartBit + 8);
            double scVal = rd.ReadBitDouble();
            if (double.IsFinite(scVal) && scVal >= 0.01 && scVal <= 5000) scale = scVal;

            long afterSc = rd.ObjectPositionInBits - raw.ObjectStartBit;
            x1 = y1 = x2 = y2 = 0;

            bool TryReadBinaryAxisAt(long candOff, out double ox1, out double oy1, out double ox2, out double oy2, out List<(string Label, double Spacing)> outItems)
            {
                ox1 = oy1 = ox2 = oy2 = 0;
                outItems = new List<(string, double)>();
                if (candOff < 32 || candOff + 270 > raw.ObjectBitLength) return false;
                try
                {
                    rd.SetObjectPositionInBits(raw.ObjectStartBit + candOff);
                    double tx1 = rd.ReadRawDouble();
                    double ty1 = rd.ReadRawDouble();
                    double tx2 = rd.ReadRawDouble();
                    double ty2 = rd.ReadRawDouble();
                    if (!IsSaneCoord(tx1, ty1) || !IsSaneCoord(tx2, ty2)) return false;
                    if (Math.Abs(tx1) > 1e8 || Math.Abs(ty1) > 1e8 || Math.Abs(tx2) > 1e8 || Math.Abs(ty2) > 1e8) return false;
                    // Reject IEEE denormal bit-misalignment noise while allowing legitimate exact 0.0
                    if ((tx1 != 0 && Math.Abs(tx1) < 1e-3) || (ty1 != 0 && Math.Abs(ty1) < 1e-3) ||
                        (tx2 != 0 && Math.Abs(tx2) < 1e-3) || (ty2 != 0 && Math.Abs(ty2) < 1e-3)) return false;
                    double al = double.Hypot(tx1 - tx2, ty1 - ty2);
                    if (al < 10.0 || al > 5e7) return false;

                    int zeroTag = rd.ReadBitShort();
                    if (zeroTag < 0 || zeroTag > 32) return false;

                    if (!raw.HasSeparateTextStream)
                    {
                        int count = rd.ReadByte();
                        if (count <= 0 || count > 160) return false;
                        for (int i = 0; i < count && rd.ObjectBitsRemaining >= 10; i++)
                        {
                            int flag = rd.ReadBitShort();
                            if (flag < 0 || flag > 4096) return false;
                            string lbl = rd.ReadVariableText();
                            if (rd.ObjectPositionInBits > raw.ObjectEndBit) return false;
                            if (lbl != null && lbl.Length > 24) return false;
                            double sp = rd.ObjectBitsRemaining >= 2 ? rd.ReadBitDouble() : 0.0;
                            if (rd.ObjectPositionInBits > raw.ObjectEndBit || !double.IsFinite(sp) || Math.Abs(sp) > 5e7) return false;
                            if ((flag & 128) != 0 && rd.ObjectBitsRemaining >= 2)
                                _ = rd.ReadBitDouble();
                            outItems.Add((lbl ?? "", sp));
                        }
                        if (outItems.Count != count) return false;
                    }
                    else
                    {
                        // Resolve label strings from PayloadValues or (in AC1027 without DataMap) from AllValues skipping tag strings!
                        var labelPool = str.PayloadValues.Count > 0
                            ? str.PayloadValues
                            : str.AllValues.Where(s => !string.IsNullOrWhiteSpace(s) &&
                                !s.StartsWith("{") && !s.StartsWith("TDBX", StringComparison.Ordinal) &&
                                !s.Contains("排列编号") && !s.Contains("轴号")).ToList();

                        // AC1027+ stores axis count as BS (with DataMap, e.g. 12#-14#) OR raw 8-bit RC byte (no DataMap, e.g. T8/AC1027 0x44/0x4B)!
                        long posCount = rd.ObjectPositionInBits;
                        double[]? bestSpacings = null;
                        int bestCount = 0;
                        long bestEndPos = posCount;
                        bool bestExactPoolMatch = false;

                        for (int mode = 0; mode < 2; mode++)
                        {
                            try
                            {
                                rd.SetObjectPositionInBits(posCount);
                                int count = mode == 0 ? rd.ReadBitShort() : rd.ReadByte();
                                if (count <= 0 || count > 160) continue;

                                var spacings = new double[count];
                                bool okSeq = true;
                                for (int i = 0; i < count - 1; i++)
                                {
                                    if (rd.ObjectBitsRemaining < 4) { okSeq = false; break; }
                                    int flag = rd.ReadBitShort();
                                    if (flag < 0 || flag > 4096) { okSeq = false; break; }
                                    double sp = rd.ReadBitDouble();
                                    if (rd.ObjectPositionInBits > raw.ObjectEndBit || !double.IsFinite(sp) || Math.Abs(sp) > 5e7 ||
                                        (sp != 0.0 && Math.Abs(sp) < 1e-3))
                                    {
                                        okSeq = false; break;
                                    }
                                    if ((flag & 128) != 0 && rd.ObjectBitsRemaining >= 2)
                                        _ = rd.ReadBitDouble();
                                    spacings[i] = sp;
                                }
                                if (!okSeq) continue;

                                bool exactMatch = labelPool.Count > 0 && count == labelPool.Count;
                                if (bestSpacings == null || (exactMatch && !bestExactPoolMatch))
                                {
                                    bestSpacings = spacings;
                                    bestCount = count;
                                    bestEndPos = rd.ObjectPositionInBits;
                                    bestExactPoolMatch = exactMatch;
                                    if (exactMatch) break;
                                }
                            }
                            catch { }
                        }

                        if (bestSpacings == null || bestCount <= 0) return false;
                        rd.SetObjectPositionInBits(bestEndPos);

                        for (int i = 0; i < bestCount; i++)
                        {
                            string lbl = i < labelPool.Count ? labelPool[i] : "";
                            outItems.Add((lbl, bestSpacings[i]));
                        }
                    }

                    ox1 = tx1; oy1 = ty1; ox2 = tx2; oy2 = ty2;
                    return outItems.Count > 0;
                }
                catch { return false; }
            }

            bool gotAxis = false;
            var axisCands = new List<long> { afterSc + 30, afterSc + 42, afterSc + 41, afterSc + 36, afterSc + 48, 104L, 116L, 115L };
            // In AC1018, an inline tag string ("变前项排列编号") may shift 4RD right after the TV string!
            if (!raw.HasSeparateTextStream)
            {
                for (long td = afterSc + 16; td <= Math.Min(afterSc + 120, raw.ObjectBitLength - 320); td++)
                {
                    try
                    {
                        rd.SetObjectPositionInBits(raw.ObjectStartBit + td);
                        string tag = rd.ReadVariableText();
                        if (!string.IsNullOrEmpty(tag) && (tag.Contains("排列") || tag.Contains("编号") || tag.Contains("轴")))
                        {
                            long afterTag = rd.ObjectPositionInBits - raw.ObjectStartBit;
                            for (long d = 0; d <= 36; d += 2)
                                if (!axisCands.Contains(afterTag + d)) axisCands.Add(afterTag + d);
                            break;
                        }
                    }
                    catch { }
                }
            }

            foreach (long cand in axisCands)
            {
                if (TryReadBinaryAxisAt(cand, out double tx1, out double ty1, out double tx2, out double ty2, out var parsedItems))
                {
                    x1 = tx1; y1 = ty1; x2 = tx2; y2 = ty2;
                    items.AddRange(parsedItems);
                    gotAxis = true;
                    break;
                }
            }
            if (!gotAxis)
            {
                long maxScan = Math.Min(raw.HasSeparateTextStream ? 220 : 360, raw.ObjectBitLength - 280);
                for (long cand = afterSc + 20; cand <= maxScan; cand++)
                {
                    if (TryReadBinaryAxisAt(cand, out double tx1, out double ty1, out double tx2, out double ty2, out var parsedItems))
                    {
                        x1 = tx1; y1 = ty1; x2 = tx2; y2 = ty2;
                        items.AddRange(parsedItems);
                        gotAxis = true;
                        break;
                    }
                }
            }
            if (!gotAxis) return false;

            if (rd.ObjectBitsRemaining >= 12)
            {
                try
                {
                    rd.SetObjectPositionInBits(rd.ObjectPositionInBits + 6);
                    circleDiaFactor = rd.ReadBitDouble();
                    _ = rd.ReadBitDouble(); // leaderLenFactor
                    textHFactor = rd.ReadBitDouble();
                }
                catch { }
            }
        }
        else
        {
            return false;
        }

        if (items.Count == 0) return false;
        if (circleDiaFactor < 4 || circleDiaFactor > 20) circleDiaFactor = 10.0;
        if (textHFactor < 2 || textHFactor > 12) textHFactor = 5.0;

        double radius = circleDiaFactor * 0.5 * scale;
        double leaderLen = circleDiaFactor * scale; // verified: 10*scale leader + 5*scale radius = 15*scale = 3000mm for scale=200
        double textH = textHFactor * scale * 0.85;

        // Verified 0.000mm against R6 ground truth:
        // P1=(x1,y1) is the outer endpoint of axis #0, P2=(x2,y2) is the opposite endpoint of axis #0.
        // axisOut = normalize(P1 - P2) points outward from the building along the axis line.
        // leftNormal = (-axisOut.y, axisOut.x); signed spacing[i] steps along leftNormal!
        double dx = x1 - x2, dy = y1 - y2;
        double axisLen = double.Hypot(dx, dy);
        if (axisLen < 1.0) return false;
        double ax = dx / axisLen, ay = dy / axisLen;
        double lx = -ay, ly = ax;

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        double curOffset = 0;
        for (int i = 0; i < items.Count; i++)
        {
            double basePtX = x1 + lx * curOffset;
            double basePtY = y1 + ly * curOffset;
            double cx = basePtX + ax * (leaderLen + radius);
            double cy = basePtY + ay * (leaderLen + radius);

            // Axis bubble circle
            _scene.Arcs.Add(new CadArcItem
            {
                Cx = cx, Cy = cy, Radius = radius,
                StartAngleDeg = 0, SweepAngleDeg = 360, IsFullCircle = true,
                Color = color, LayerIndex = layerIdx, LineWeight = 0.25f,
                EntityId = entityId
            });
            bounds.Expand(cx - radius, cy - radius);
            bounds.Expand(cx + radius, cy + radius);

            // Leader line from axis endpoint to circle rim
            AddLine(basePtX, basePtY, cx - ax * radius, cy - ay * radius,
                color, layerIdx, 0.2f, CadLineStyle.Solid, entityId, ref bounds);

            // Centered axis number text
            string lbl = CadTextFormatter.DecodeCadText(items[i].Label);
            if (!string.IsNullOrEmpty(lbl))
            {
                double h = lbl.Length >= 3 ? textH * 0.72 : textH;
                AddText(cx, cy, lbl, h, 0f, 1, 1, color, layerIdx, entityId, ref bounds);
            }

            if (i < items.Count - 1)
            {
                curOffset += items[i].Spacing; // Keep exact signed spacing!
            }
        }

        var meta = CreateMetadata(ue, entityId, "TCH_AXIS_LABEL", "天正轴号组 (TDbAxisLabelSet)", layerIdx, bounds);
        meta.Properties["轴号数量"] = items.Count.ToString();
        meta.Properties["轴号序列"] = string.Join(", ", items.Select(x => x.Label).Take(12));
        meta.Properties["出图比例"] = $"1:{scale:F0}";
        _scene.Entities[entityId] = meta;
        return true;
    }

    #endregion

    #region TCH_DIMENSION2

    private bool DecodeAndEmitDimension2(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        var rd = raw.CreateReader();

        double bx = 0, by = 0;
        double scale = 100.0;
        double dimAngleRad = 0.0;
        double extAngleRad = Math.PI * 0.5;
        double extDistPaper = 0.0;
        var segLens = new List<double>();
        var customLabels = new Dictionary<int, string>();

        if (str.IsEncryptedFormat && raw.ObjectBitLength >= 160)
        {
            scale = str.GetHeaderDouble(0, 100.0);
            // Verified visually against Xianhai, T8(1), and V6:
            // P[1] is the exact dimension chain direction angle (rad); extension/witness lines are perpendicular (P[1] + pi/2)!
            dimAngleRad = str.GetPayloadDouble(1, str.GetHeaderDouble(1, 0.0));
            extAngleRad = dimAngleRad + Math.PI * 0.5;
            extDistPaper = str.GetPayloadDouble(2, 0.0);

            int count = str.GetPayloadInt(3, 0);
            if (count <= 0 || count > 200) return false;
            if (4 + count > str.PayloadValues.Count) return false;
            for (int i = 0; i < count; i++)
            {
                double seg = str.GetPayloadDouble(4 + i, double.NaN);
                if (!double.IsFinite(seg) || Math.Abs(seg) <= 1e-4 || Math.Abs(seg) >= 1e8)
                    return false;
                segLens.Add(seg);
            }
            if (segLens.Count != count) return false;

            // Locate start point 3BD (Y, Z, X):
            // Case A: standard / DataMap-shifted without custom text pos -> ends at ObjectEndBit (e.g. V2 276b @142, V6 244b @110, 168b @34)
            // Case B: with dragged text override 2RD at tail (e.g. T8 296b = @34 + 134 + 128) -> ends at ObjectEndBit - 128
            bool gotPt = TryReadTail3BD(raw, out bx, out by, trailingBits: 0);
            if (!gotPt)
                gotPt = TryReadTail3BD(raw, out bx, out by, trailingBits: 128);
            if (!gotPt)
                gotPt = TryReadTail3BD(raw, out bx, out by, trailingBits: 64);
            if (!gotPt)
                gotPt = TryExtractFirstPoint(raw, out bx, out by);
            if (!gotPt) return false;
        }
        else if (raw.ObjectBitLength >= 340)
        {
            // Verified sequential layout for unencrypted binary TCH_DIMENSION2 (AC1018 / AC1021 / AC1027 / AC1032):
            // @8: BD scale, +20b (AC1021+/standard) or +84b (AC1018 with 64-bit inline header):
            // 3BD base (X, Y, Z), BD dimAngle, BD extDist, BS segCount, segCount * BD segLen
            rd.SetObjectPositionInBits(raw.ObjectStartBit + 8);
            double scVal = rd.ReadBitDouble();
            if (double.IsFinite(scVal) && scVal >= 0.01 && scVal <= 5000) scale = scVal;

            long afterSc = rd.ObjectPositionInBits - raw.ObjectStartBit;
            bool TryReadBinaryDimAt(long baseOff, out double obx, out double oby, out double oDimAng, out double oExtDist, out List<double> oSegs)
            {
                obx = oby = oDimAng = oExtDist = 0;
                oSegs = new List<double>();
                if (baseOff < 20 || baseOff + 140 > raw.ObjectBitLength) return false;
                try
                {
                    rd.SetObjectPositionInBits(raw.ObjectStartBit + baseOff);
                    double tx = rd.ReadBitDouble();
                    double ty = rd.ReadBitDouble();
                    double tz = rd.ReadBitDouble();
                    if (!IsSaneCoord(tx, ty) || Math.Abs(tx) > 1e8 || Math.Abs(ty) > 1e8 || !double.IsFinite(tz) || Math.Abs(tz) > 1e6) return false;
                    if ((tx != 0 && Math.Abs(tx) < 1e-3) || (ty != 0 && Math.Abs(ty) < 1e-3)) return false;

                    double ang = rd.ReadBitDouble();
                    double ext = rd.ReadBitDouble();
                    if (!double.IsFinite(ang) || Math.Abs(ang) > 10.0) return false;
                    if (!double.IsFinite(ext) || Math.Abs(ext) > 1e5) return false;

                    int count = rd.ObjectBitsRemaining >= 2 ? rd.ReadBitShort() : 0;
                    if (rd.ObjectPositionInBits > raw.ObjectEndBit || count <= 0 || count > 200) return false;
                    for (int i = 0; i < count; i++)
                    {
                        if (rd.ObjectBitsRemaining < 2) return false;
                        double seg = rd.ReadBitDouble();
                        if (rd.ObjectPositionInBits > raw.ObjectEndBit) return false;
                        if (!double.IsFinite(seg) || Math.Abs(seg) <= 1e-3 || Math.Abs(seg) >= 1e7)
                            return false;
                        oSegs.Add(seg);
                    }
                    obx = tx; oby = ty; oDimAng = ang; oExtDist = ext;
                    return oSegs.Count == count;
                }
                catch { return false; }
            }

            bool gotDim = false;
            long[] preferredOffs = { afterSc + 20, afterSc + 84, afterSc + 28, afterSc + 32, afterSc + 64, afterSc + 92 };
            foreach (long cand in preferredOffs)
            {
                if (TryReadBinaryDimAt(cand, out bx, out by, out dimAngleRad, out extDistPaper, out var parsedSegs))
                {
                    segLens.AddRange(parsedSegs);
                    gotDim = true;
                    break;
                }
            }
            if (!gotDim)
            {
                long maxScan = Math.Min(afterSc + 160, raw.ObjectBitLength - 160);
                for (long cand = afterSc + 16; cand <= maxScan; cand++)
                {
                    if (TryReadBinaryDimAt(cand, out bx, out by, out dimAngleRad, out extDistPaper, out var parsedSegs) &&
                        (Math.Abs(bx) > 10.0 || Math.Abs(by) > 10.0))
                    {
                        segLens.AddRange(parsedSegs);
                        gotDim = true;
                        break;
                    }
                }
            }
            if (!gotDim) return false;
            extAngleRad = dimAngleRad + Math.PI * 0.5;
        }
        else
        {
            return false;
        }

        if (!IsSaneCoord(bx, by) || segLens.Count == 0) return false;
        if (!double.IsFinite(scale) || scale <= 0.01 || scale > 5000) scale = 100.0;
        if (!double.IsFinite(dimAngleRad) || Math.Abs(dimAngleRad) > 100) dimAngleRad = 0;

        double ux = Math.Cos(dimAngleRad), uy = Math.Sin(dimAngleRad);
        double nx = Math.Cos(extAngleRad), ny = Math.Sin(extAngleRad);
        if (Math.Abs(ux * nx + uy * ny) > 0.25)
        {
            nx = -uy; ny = ux;
        }

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        double totalLen = segLens.Sum();
        double overhang = 2.0 * scale;
        double tickHalf = 1.4 * scale;
        double textH = 2.8 * scale;
        // Extension line reach along perpendicular axis
        double extLen = Math.Abs(extDistPaper) > 0.01 ? extDistPaper * scale : -6.0 * scale;
        if (Math.Abs(extLen) > 40.0 * scale) extLen = Math.Sign(extLen) * 12.0 * scale;
        double extPast = 2.0 * scale * (extLen >= 0 ? -1.0 : 1.0);

        // Main dimension line
        AddLine(bx - ux * overhang, by - uy * overhang,
            bx + ux * (totalLen + overhang), by + uy * (totalLen + overhang),
            color, layerIdx, 0.18f, CadLineStyle.Solid, entityId, ref bounds);

        // Witness lines + 45-degree architectural diagonal ticks at every division
        double diagX = (ux + nx) * 0.70710678 * tickHalf;
        double diagY = (uy + ny) * 0.70710678 * tickHalf;
        double curU = 0.0;
        for (int i = 0; i <= segLens.Count; i++)
        {
            double px = bx + ux * curU;
            double py = by + uy * curU;
            // Witness/extension line
            AddLine(px + nx * extLen, py + ny * extLen, px + nx * extPast, py + ny * extPast,
                color, layerIdx, 0.16f, CadLineStyle.Solid, entityId, ref bounds);
            // Architectural 45-deg tick mark
            AddLine(px - diagX, py - diagY, px + diagX, py + diagY,
                color, layerIdx, 0.30f, CadLineStyle.Solid, entityId, ref bounds);

            if (i < segLens.Count)
            {
                double seg = segLens[i];
                double midU = curU + seg * 0.5;
                double mx = bx + ux * midU;
                double my = by + uy * midU;
                // Place text slightly above dimension line (left normal of readable text direction)
                double rawDeg = dimAngleRad * 180.0 / Math.PI;
                double readDeg = NormalizeReadableAngleDeg(rawDeg);
                double readRad = readDeg * Math.PI / 180.0;
                double tnx = -Math.Sin(readRad), tny = Math.Cos(readRad);
                double tx = mx + tnx * (2.0 * scale);
                double ty = my + tny * (2.0 * scale);

                string label = customLabels.TryGetValue(i, out string? ov) && !string.IsNullOrEmpty(ov)
                    ? ov
                    : (scale < 5.0
                        ? Math.Abs(seg).ToString("0.##", CultureInfo.InvariantCulture)
                        : Math.Round(Math.Abs(seg)).ToString("0", CultureInfo.InvariantCulture));
                double segTextH = Math.Abs(seg) < textH * label.Length * 0.55 ? textH * 0.72 : textH;
                AddText(tx, ty, label, segTextH, (float)readDeg, 1, 1, color, layerIdx, entityId, ref bounds);

                curU += seg;
            }
        }

        var meta = CreateMetadata(ue, entityId, ue.DxfClass?.DxfName ?? "TCH_DIMENSION2", "天正尺寸标注 (TDbDimension)", layerIdx, bounds);
        meta.Properties["分段数"] = segLens.Count.ToString();
        meta.Properties["总长"] = scale < 5.0 ? $"{totalLen:F2} m" : $"{totalLen:F0} mm";
        meta.Properties["各段尺寸"] = string.Join(" + ", segLens.Take(12).Select(v => scale < 5.0 ? v.ToString("0.##") : Math.Round(v).ToString("0")));
        meta.Properties["出图比例"] = $"1:{scale:F0}";
        _scene.Entities[entityId] = meta;
        return true;
    }

    #endregion

    #region TCH_ELEVATION

    private bool DecodeAndEmitElevation(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        var rd = raw.CreateReader();

        double tipX = 0, tipY = 0;
        double scale = 100.0;
        double angleRad = 0.0;
        string? rawElev = null;
        double extFactor = 13.0;

        if (str.IsEncryptedFormat && raw.ObjectBitLength >= 400)
        {
            // Tail-anchored 2RD (tipY, tipX) at ObjectBitLength - 384:
            // R6/R7/V6/Xianhai (462b) -> @78; T8/V2 (445b) -> @61!
            long tipOff = raw.ObjectBitLength - 384;
            if (tipOff < 16 || tipOff + 128 > raw.ObjectBitLength) tipOff = 78;
            rd.SetObjectPositionInBits(raw.ObjectStartBit + tipOff);
            tipY = rd.ReadRawDouble();
            tipX = rd.ReadRawDouble();
            scale = str.GetHeaderDouble(0, 100.0);
            angleRad = str.GetHeaderDouble(1, 0.0);
            rawElev = str.GetPayloadString(5, "");
            if (string.IsNullOrWhiteSpace(rawElev)) return false;
            extFactor = str.GetPayloadDouble(6, 13.0);
        }
        else if (raw.ObjectBitLength >= 400)
        {
            // Verified sequential layout for T8 (AC1032 731b: +123, AC1018 929..1073b: inline tag + 123),
            // T20 V3 (AC1027 748b: +140), and AC1021 (748b: +140) binary TCH_ELEVATION:
            rd.SetObjectPositionInBits(raw.ObjectStartBit + 8);
            scale = rd.ReadBitDouble();
            angleRad = rd.ReadBitDouble();
            if (!double.IsFinite(angleRad) || Math.Abs(angleRad) > 100) angleRad = 0;

            long basePos = rd.ObjectPositionInBits;
            bool ac1018LeftTag = false;
            if (!raw.HasSeparateTextStream)
            {
                // AC1018 stores inline tag string (e.g. "标高注释在右侧") at basePos + 18 (verified 0x2DA..0x2EA: @94 -> tagEnd=@224, tip=@329 = tagEnd+105!)
                for (int td = 12; td <= 24; td++)
                {
                    if (basePos + td + 24 >= raw.ObjectEndBit) break;
                    try
                    {
                        rd.SetObjectPositionInBits(basePos + td);
                        string tag = rd.ReadVariableText();
                        if (rd.ObjectPositionInBits <= raw.ObjectEndBit &&
                            !string.IsNullOrEmpty(tag) && (tag.Contains("标高") || tag.Contains("左侧") || tag.Contains("右侧")))
                        {
                            ac1018LeftTag = tag.Contains("左侧");
                            basePos = rd.ObjectPositionInBits - 18; // so basePos + 123 == tagEnd + 105 == 329!
                            break;
                        }
                    }
                    catch { }
                }
            }

            bool gotTip = false;
            // Exact deltas: T8 AC1032 & AC1018 = +123; T20 V3 / AC1021 = +140
            foreach (int delta in new[] { 123, 140, 121, 125, 132, 148, 115 })
            {
                long p = basePos + delta;
                if (p + 128 > raw.ObjectEndBit) continue;
                rd.SetObjectPositionInBits(p);
                double tx = rd.ReadRawDouble();
                double ty = rd.ReadRawDouble();
                // Allow legitimate exact 0.0 coordinates while rejecting IEEE denormal bit-misalignment garbage (< 1e-3) and > 1e8 outliers!
                bool txOk = double.IsFinite(tx) && Math.Abs(tx) < 1e8 && (tx == 0.0 || Math.Abs(tx) >= 1e-3);
                bool tyOk = double.IsFinite(ty) && Math.Abs(ty) < 1e8 && (ty == 0.0 || Math.Abs(ty) >= 1e-3);
                if (txOk && tyOk)
                {
                    if (!raw.HasSeparateTextStream)
                    {
                        // AC1018 stores elevation text inline shortly after 2RD tip; require actual text match (NEVER fabricate ±0.000!)
                        string? foundElev = null;
                        try
                        {
                            long afterTip = rd.ObjectPositionInBits;
                            for (int sd = 0; sd <= 48 && afterTip + sd + 24 < raw.ObjectEndBit; sd++)
                            {
                                rd.SetObjectPositionInBits(afterTip + sd);
                                string ev = rd.ReadVariableText();
                                if (rd.ObjectPositionInBits <= raw.ObjectEndBit &&
                                    !string.IsNullOrWhiteSpace(ev) && ev.Length >= 3 && ev.Length <= 48 &&
                                    ev.Contains('.') && ev.Any(char.IsDigit) &&
                                    ev.All(ch => (ch >= 0x20 && ch <= 0x7E) || ch == '±' || (ch >= 0x4E00 && ch <= 0x9FFF)))
                                {
                                    int eqIdx = ev.IndexOf('=');
                                    string trimmed = (eqIdx > 0 ? ev[..eqIdx] : ev).Replace('&', ' ').Trim();
                                    foundElev = trimmed;
                                    break;
                                }
                            }
                        }
                        catch { }
                        if (string.IsNullOrWhiteSpace(foundElev)) continue;
                        rawElev = foundElev;
                    }
                    else
                    {
                        if (tx == 0.0 && ty == 0.0) continue; // Guard against all-zero bit padding when text is in separate stream
                        if (rd.ObjectBitsRemaining >= 2)
                        {
                            double ef = rd.ReadBitDouble();
                            if (rd.ObjectPositionInBits <= raw.ObjectEndBit && double.IsFinite(ef) && ef >= 5 && ef <= 40) extFactor = ef;
                        }
                    }
                    tipX = tx; tipY = ty;
                    gotTip = true;
                    break;
                }
            }
            if (!gotTip) return false;
            if (raw.HasSeparateTextStream)
            {
                rawElev = str.PayloadValues.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
                if (string.IsNullOrWhiteSpace(rawElev))
                {
                    // AC1027/T8 without DataMap stores ["标高注释在右侧", "2.400"] in AllValues / HeaderTags!
                    rawElev = str.AllValues.FirstOrDefault(s =>
                        !string.IsNullOrWhiteSpace(s) && !s.StartsWith("{") && !s.StartsWith("TDBX", StringComparison.Ordinal) &&
                        !s.Contains("标高注释") && !s.Contains("左侧") && !s.Contains("右侧") &&
                        s.Any(char.IsDigit));
                }
            }
            if (string.IsNullOrWhiteSpace(rawElev)) return false;
            if (ac1018LeftTag)
                str.HeaderTags.Add("标高注释在左侧");
        }
        else
        {
            return false;
        }

        if (!IsSaneCoord(tipX, tipY) || string.IsNullOrWhiteSpace(rawElev))
            return false;

        if (!double.IsFinite(scale) || scale <= 0.01 || scale > 5000) scale = 100.0;
        bool labelOnLeft = str.HeaderTags.Any(t => t.Contains("左侧"));
        double sign = labelOnLeft ? -1.0 : 1.0;

        string elevText = FormatElevationText(rawElev);
        if (extFactor < 5 || extFactor > 40) extFactor = 13.0;

        // Standard Chinese architectural elevation triangle (height = 3 * scale, 45 deg slopes)
        double triH = 3.0 * scale;
        double extLen = extFactor * scale;
        double cos = Math.Cos(angleRad), sin = Math.Sin(angleRad);

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        // Left & right 45-deg triangle legs from tip (0,0) to (-triH, triH) and (+triH, triH)
        EmitLocalLine(tipX, tipY, cos, sin, 0, 0, -triH, triH, color, layerIdx, 0.25f, entityId, ref bounds);
        EmitLocalLine(tipX, tipY, cos, sin, 0, 0, triH, triH, color, layerIdx, 0.25f, entityId, ref bounds);
        // Top horizontal shelf line
        EmitLocalLine(tipX, tipY, cos, sin, -triH * sign, triH, (triH + extLen) * sign, triH, color, layerIdx, 0.25f, entityId, ref bounds);

        // Elevation value text above the shelf line
        double txLocal = (triH + extLen * 0.50) * sign;
        double tyLocal = triH + 1.8 * scale;
        double wx = tipX + txLocal * cos - tyLocal * sin;
        double wy = tipY + txLocal * sin + tyLocal * cos;
        double textH = 3.2 * scale;
        double deg = NormalizeReadableAngleDeg(angleRad * 180.0 / Math.PI);
        AddText(wx, wy, elevText, textH, (float)deg, 1, 1, color, layerIdx, entityId, ref bounds);

        var meta = CreateMetadata(ue, entityId, "TCH_ELEVATION", $"天正标高 ({elevText})", layerIdx, bounds);
        meta.Properties["标高值"] = elevText;
        meta.Properties["标注点"] = $"({tipX:F1}, {tipY:F1})";
        meta.Properties["方向"] = labelOnLeft ? "标高注释在左侧" : "标高注释在右侧";
        meta.Properties["出图比例"] = $"1:{scale:F0}";
        _scene.Entities[entityId] = meta;
        return true;
    }

    private static string FormatElevationText(string raw)
    {
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
        {
            if (Math.Abs(v) < 0.0005) return "±0.000";
            return v.ToString("0.000", CultureInfo.InvariantCulture);
        }
        return raw;
    }

    #endregion

    #region TCH_STEP

    private bool DecodeAndEmitStep(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        var rd = raw.CreateReader();
        var ptsX = new List<double>();
        var ptsY = new List<double>();
        var bulges = new List<double>();

        int stepCount = 2;
        double treadWidth = 300;
        double riserH = 150;

        if (str.IsEncryptedFormat && raw.ObjectBitLength >= 300)
        {
            // Verified exact bit layout for T20 encrypted TCH_STEP: @72 vertex loop
            long vPos = raw.ObjectStartBit + 72;
            while (vPos + 128 <= raw.ObjectEndBit && ptsX.Count < 64)
            {
                rd.SetObjectPositionInBits(vPos);
                double vx = rd.ReadRawDouble();
                double vy = rd.ReadRawDouble();
                double bulge = rd.ObjectBitsRemaining >= 2 ? rd.ReadBitDouble() : 0.0;
                if (!IsSaneCoord(vx, vy)) break;
                if (ptsX.Count > 0 && double.Hypot(vx - ptsX[0], vy - ptsY[0]) > 100000) break;
                ptsX.Add(vx); ptsY.Add(vy);
                bulges.Add(double.IsFinite(bulge) ? bulge : 0.0);
                vPos = rd.ObjectPositionInBits;
            }
            stepCount = Math.Clamp(str.GetPayloadInt(3, 2), 1, 30);
            treadWidth = str.GetPayloadDouble(4, 300);
            riserH = str.GetPayloadDouble(5, 150);
        }
        else if (raw.ObjectBitLength >= 550)
        {
            // Verified exact bit layout for T20 V3 (AC1027) binary TCH_STEP:
            // @152: 130-bit vertex loop (2RD X,Y + BD bulge), followed by BS stepCount, BD treadWidth, BD riserH
            long vPos = raw.ObjectStartBit + 152;
            while (vPos + 130 <= raw.ObjectEndBit && ptsX.Count < 64)
            {
                rd.SetObjectPositionInBits(vPos);
                double vx = rd.ReadRawDouble();
                double vy = rd.ReadRawDouble();
                double bulge = rd.ReadBitDouble();
                if (!IsSaneCoord(vx, vy)) break;
                if (ptsX.Count > 0 && double.Hypot(vx - ptsX[0], vy - ptsY[0]) > 100000) break;
                ptsX.Add(vx); ptsY.Add(vy);
                bulges.Add(double.IsFinite(bulge) ? bulge : 0.0);
                vPos = rd.ObjectPositionInBits;
            }
            rd.SetObjectPositionInBits(vPos);
            if (rd.ObjectBitsRemaining >= 14)
            {
                try
                {
                    int sc = rd.ReadBitShort();
                    if (sc >= 1 && sc <= 30) stepCount = sc;
                    double tw = rd.ReadBitDouble();
                    if (double.IsFinite(tw) && tw >= 50 && tw <= 2000) treadWidth = tw;
                    double rh = rd.ReadBitDouble();
                    if (double.IsFinite(rh) && rh >= 50 && rh <= 500) riserH = rh;
                }
                catch { }
            }
        }
        else
        {
            return false;
        }

        if (ptsX.Count < 3) return false;
        if (treadWidth < 50 || treadWidth > 2000) treadWidth = 300;

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        ExpandBulgePolygon(ptsX, ptsY, bulges, closed: true, out double[] xs, out double[] ys);
        for (int i = 0; i < xs.Length; i++) bounds.Expand(xs[i], ys[i]);

        // Outer platform boundary
        _scene.Polylines.Add(new CadPolylineItem
        {
            Xs = xs, Ys = ys, IsClosed = true, IsFilled = false,
            StrokeColor = color, LayerIndex = layerIdx, LineWeight = 0.25f,
            EntityId = entityId, Bounds = bounds
        });

        // Draw parallel step tread lines inset from outer front edge 1->2 toward 0->3
        if (ptsX.Count == 4)
        {
            double sdx = ptsX[0] - ptsX[1], sdy = ptsY[0] - ptsY[1];
            double slen = double.Hypot(sdx, sdy);
            if (slen > 10)
            {
                double ix = sdx / slen, iy = sdy / slen;
                for (int k = 1; k <= stepCount; k++)
                {
                    double off = k * treadWidth;
                    if (off >= slen - 10) break;
                    double p1x = ptsX[1] + ix * off, p1y = ptsY[1] + iy * off;
                    double p2x = ptsX[2] + ix * off, p2y = ptsY[2] + iy * off;
                    AddLine(p1x, p1y, p2x, p2y, color, layerIdx, 0.2f, CadLineStyle.Solid, entityId, ref bounds);
                }
            }
        }

        var meta = CreateMetadata(ue, entityId, "TCH_STEP", "天正台阶 (TDbStep)", layerIdx, bounds);
        meta.Properties["踏步级数"] = stepCount.ToString();
        meta.Properties["踏步宽 × 高"] = $"{treadWidth:F0} × {riserH:F0} mm";
        _scene.Entities[entityId] = meta;
        return true;
    }

    #endregion

    #region TCH_ASCENT

    private bool DecodeAndEmitAscent(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        var rd = raw.CreateReader();

        double bx, by, angleRad, length, width, side1, side2;
        if (str.IsEncryptedFormat && raw.ObjectBitLength >= 164)
        {
            // Tail-anchored 3BD (Y, Z, X) for T20 encrypted TCH_ASCENT (168b @34, or 232b when Z!=0)
            if (!TryReadTail3BD(raw, out bx, out by, trailingBits: 0, preferredStartBit: 34))
                return false;
            angleRad = str.GetPayloadDouble(1, 0);
            length = str.GetPayloadDouble(3, 4000);
            width = str.GetPayloadDouble(4, 2000);
            side1 = str.GetPayloadDouble(5, 300);
            side2 = str.GetPayloadDouble(6, 300);
        }
        else if (raw.ObjectBitLength >= 400)
        {
            // Verified exact sequential layout for T20 V3 (AC1027) binary TCH_ASCENT:
            // @110: 3BD (X, Y, Z), BD angleRad, +8b, BD length, BD width, BD side1, BD side2
            rd.SetObjectPositionInBits(raw.ObjectStartBit + 110);
            bx = rd.ReadBitDouble();
            by = rd.ReadBitDouble();
            _ = rd.ReadBitDouble();
            angleRad = rd.ReadBitDouble();
            rd.SetObjectPositionInBits(rd.ObjectPositionInBits + 8);
            length = rd.ReadBitDouble();
            width = rd.ReadBitDouble();
            side1 = rd.ReadBitDouble();
            side2 = rd.ReadBitDouble();
        }
        else
        {
            return false;
        }

        if (!IsSaneCoord(bx, by) || length < 100 || width < 100) return false;

        double cos = Math.Cos(angleRad), sin = Math.Sin(angleRad);
        double hw = width * 0.5;

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        // Verified against R6 ground truth (0x178AE):
        // Local X (along angleRad) = width [-hw..+hw], Local Y (angleRad + 90deg) = ramp slope [-length..0]
        EmitLocalRect(bx, by, cos, sin, -hw, -length, hw, 0, color, layerIdx, 0.25f, entityId, ref bounds);
        if (side1 > 10 && side1 < width * 0.4)
            EmitLocalLine(bx, by, cos, sin, -hw - side1, -length, -hw - side1, 0, color, layerIdx, 0.18f, entityId, ref bounds);
        if (side2 > 10 && side2 < width * 0.4)
            EmitLocalLine(bx, by, cos, sin, hw + side2, -length, hw + side2, 0, color, layerIdx, 0.18f, entityId, ref bounds);

        // Center slope direction arrow pointing upward along +Y
        double a0 = -length * 0.85, a1 = -length * 0.15;
        double ah = Math.Min(width * 0.22, 420);
        EmitLocalLine(bx, by, cos, sin, 0, a0, 0, a1, color, layerIdx, 0.2f, entityId, ref bounds);
        EmitLocalLine(bx, by, cos, sin, 0, a1, ah * 0.55, a1 - ah, color, layerIdx, 0.2f, entityId, ref bounds);
        EmitLocalLine(bx, by, cos, sin, 0, a1, -ah * 0.55, a1 - ah, color, layerIdx, 0.2f, entityId, ref bounds);

        var meta = CreateMetadata(ue, entityId, "TCH_ASCENT", "天正坡道 (TDbAscent)", layerIdx, bounds);
        meta.Properties["坡道长 × 宽"] = $"{length:F0} × {width:F0} mm";
        meta.Properties["两侧护边"] = $"{side1:F0} / {side2:F0} mm";
        meta.Properties["方向角"] = $"{angleRad * 180.0 / Math.PI:F2}°";
        _scene.Entities[entityId] = meta;
        return true;
    }

    #endregion

    #region TCH_RECTSTAIR

    private bool DecodeAndEmitRectStair(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        var rd = raw.CreateReader();

        double bx, by, angleRad, stepH, stepW, w1, w2, totalW, wellW;
        int n1, n2;
        double land1 = 1200, land2 = 1200;

        if (str.IsEncryptedFormat && raw.ObjectBitLength >= 230)
        {
            // Tail-anchored 3BD (Y, Z, X) for T20 encrypted TCH_RECTSTAIR (236b @102, or 300..320b when Z!=0 / DataMap)
            if (!TryReadTail3BD(raw, out bx, out by, trailingBits: 0, preferredStartBit: 102))
                return false;

            angleRad = str.GetPayloadDouble(1, 0);
            stepH = str.GetPayloadDouble(2, 160);
            stepW = str.GetPayloadDouble(3, 280);
            w1 = str.GetPayloadDouble(4, 1200);
            w2 = str.GetPayloadDouble(5, 1200);
            n1 = Math.Clamp(str.GetPayloadInt(6, 10), 2, 40);
            n2 = Math.Clamp(str.GetPayloadInt(7, 10), 2, 40);
            totalW = str.GetPayloadDouble(8, w1 + w2 + 100);
            wellW = str.GetPayloadDouble(13, Math.Max(0, totalW - w1 - w2));
            land1 = str.GetPayloadDouble(27, 1200);
            land2 = str.GetPayloadDouble(28, 1200);
        }
        else if (raw.ObjectBitLength >= 750)
        {
            // Verified sequential layout for T8 (AC1018/AC1032 1726..1790b -> @110) and T20 V3 (AC1027 -> @162) binary TCH_RECTSTAIR:
            // 3BD (X, Y, Z), BD angleRad, BD stepH, BD stepW, BD w1, BD w2, RC n1, RC n2, BD totalW, BD wellW
            bx = by = angleRad = stepH = stepW = w1 = w2 = totalW = wellW = 0;
            n1 = n2 = 10;
            bool gotStair = false;
            foreach (long startOff in new[] { 110L, 162L })
            {
                if (startOff + 500 > raw.ObjectBitLength) continue;
                try
                {
                    rd.SetObjectPositionInBits(raw.ObjectStartBit + startOff);
                    double tbx = rd.ReadBitDouble();
                    double tby = rd.ReadBitDouble();
                    double tbz = rd.ReadBitDouble();
                    double tang = rd.ReadBitDouble();
                    double tsh = rd.ReadBitDouble();
                    double tsw = rd.ReadBitDouble();
                    double tw1 = rd.ReadBitDouble();
                    double tw2 = rd.ReadBitDouble();
                    int tn1 = rd.ReadByte();
                    int tn2 = rd.ReadByte();
                    double ttw = rd.ReadBitDouble();
                    double tdWell = rd.ReadBitDouble();
                    if (IsSaneCoord(tbx, tby) && Math.Abs(tbz) < 1e6 &&
                        double.IsFinite(tang) && Math.Abs(tang) < 20 &&
                        tsw >= 120 && tsw <= 800 && tw1 >= 400 && tw1 <= 10000 && tw2 >= 400 && tw2 <= 10000)
                    {
                        bx = tbx; by = tby; angleRad = tang; stepH = tsh; stepW = tsw; w1 = tw1; w2 = tw2;
                        n1 = Math.Clamp(tn1, 2, 40); n2 = Math.Clamp(tn2, 2, 40);
                        totalW = (ttw >= w1 + w2 - 10 && ttw < 30000) ? ttw : (w1 + w2 + 100);
                        wellW = Math.Max(0, totalW - w1 - w2);
                        if (wellW < 1 && tdWell > 0 && tdWell < 600) wellW = tdWell;
                        gotStair = true;
                        break;
                    }
                }
                catch { }
            }
            if (!gotStair) return false;
        }
        else
        {
            return false;
        }

        if (!IsSaneCoord(bx, by)) return false;

        if (stepW < 100 || stepW > 1000) stepW = 280;
        if (w1 < 400 || w1 > 10000) w1 = 1200;
        if (w2 < 400 || w2 > 10000) w2 = 1200;

        double flightLen = Math.Max(n1 - 1, n2 - 1) * stepW;
        // Verified against R6 ground truth (0x6CA8): tread lines run along angleRad, flights run along angleRad - pi/2!
        double runAng = angleRad - Math.PI * 0.5;
        double cos = Math.Cos(runAng), sin = Math.Sin(runAng);

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        // Flight 1: Y in [0..w1], X in [0..flightLen]
        // Well: Y in [w1..w1+wellW]
        // Flight 2: Y in [w1+wellW..totalW], X in [0..flightLen]
        // Landings: X in [-land1..0] and [flightLen..flightLen+land2]
        EmitLocalRect(bx, by, cos, sin, -land1, 0, flightLen + land2, totalW, color, layerIdx, 0.30f, entityId, ref bounds);

        // Stairwell gap lines
        if (wellW > 5)
        {
            EmitLocalLine(bx, by, cos, sin, 0, w1, flightLen, w1, color, layerIdx, 0.25f, entityId, ref bounds);
            EmitLocalLine(bx, by, cos, sin, 0, w1 + wellW, flightLen, w1 + wellW, color, layerIdx, 0.25f, entityId, ref bounds);
            EmitLocalLine(bx, by, cos, sin, 0, w1, 0, w1 + wellW, color, layerIdx, 0.25f, entityId, ref bounds);
            EmitLocalLine(bx, by, cos, sin, flightLen, w1, flightLen, w1 + wellW, color, layerIdx, 0.25f, entityId, ref bounds);
        }
        else
        {
            EmitLocalLine(bx, by, cos, sin, 0, w1, flightLen, w1, color, layerIdx, 0.25f, entityId, ref bounds);
        }

        // Tread lines for Flight 1
        for (int i = 0; i < n1; i++)
        {
            double x = i * stepW;
            EmitLocalLine(bx, by, cos, sin, x, 0, x, w1, color, layerIdx, 0.2f, entityId, ref bounds);
        }
        // Tread lines for Flight 2
        for (int i = 0; i < n2; i++)
        {
            double x = i * stepW;
            EmitLocalLine(bx, by, cos, sin, x, w1 + wellW, x, totalW, color, layerIdx, 0.2f, entityId, ref bounds);
        }

        // Handrails (60mm inset from stairwell)
        double hr = 60;
        EmitLocalLine(bx, by, cos, sin, 0, w1 - hr, flightLen, w1 - hr, color, layerIdx, 0.18f, entityId, ref bounds);
        EmitLocalLine(bx, by, cos, sin, 0, w1 + wellW + hr, flightLen, w1 + wellW + hr, color, layerIdx, 0.18f, entityId, ref bounds);

        // 30-degree cut break line across stairwell
        double midX = flightLen * 0.45;
        double dxBreak = totalW * 0.28;
        EmitLocalLine(bx, by, cos, sin, midX - dxBreak * 0.5, -120, midX + dxBreak * 0.5, totalW + 120, color, layerIdx, 0.22f, entityId, ref bounds);

        // Direction arrow on flight 1 (going up)
        double yc1 = w1 * 0.5;
        EmitLocalLine(bx, by, cos, sin, stepW * 0.5, yc1, flightLen - stepW * 0.5, yc1, color, layerIdx, 0.2f, entityId, ref bounds);
        EmitLocalLine(bx, by, cos, sin, flightLen - stepW * 0.5, yc1, flightLen - stepW * 1.4, yc1 + 220, color, layerIdx, 0.2f, entityId, ref bounds);
        EmitLocalLine(bx, by, cos, sin, flightLen - stepW * 0.5, yc1, flightLen - stepW * 1.4, yc1 - 220, color, layerIdx, 0.2f, entityId, ref bounds);

        var meta = CreateMetadata(ue, entityId, "TCH_RECTSTAIR", "天正双跑楼梯 (TDbRectStair)", layerIdx, bounds);
        meta.Properties["楼梯总宽"] = $"{totalW:F0} mm (下跑 {w1:F0} + 梯井 {wellW:F0} + 上跑 {w2:F0})";
        meta.Properties["踏步数"] = $"{n1} + {n2} 级";
        meta.Properties["踏步宽 × 高"] = $"{stepW:F0} × {stepH:F0} mm";
        meta.Properties["休息平台"] = $"{land1:F0} / {land2:F0} mm";
        _scene.Entities[entityId] = meta;
        return true;
    }

    #endregion

    #region TCH_AUTOSTAIR

    private bool DecodeAndEmitAutoStair(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        var rd = raw.CreateReader();

        double bx, by, angleRad, sideW, treadW, clearW, endLen1, endLen2, riseH, inclineDeg;
        int unitCount = 1;
        double gap = 100;

        if (str.IsEncryptedFormat && raw.ObjectBitLength >= 180)
        {
            // Tail-anchored 3BD (Y, Z, X) for T20 encrypted TCH_AUTOSTAIR (184b @50, or 248b when Z!=0)
            if (!TryReadTail3BD(raw, out bx, out by, trailingBits: 0, preferredStartBit: 50))
                return false;

            angleRad = str.GetPayloadDouble(1, 0);
            sideW = str.GetPayloadDouble(2, 220);
            treadW = str.GetPayloadDouble(3, 300);
            clearW = str.GetPayloadDouble(4, 1000);
            endLen1 = str.GetPayloadDouble(5, 2200);
            gap = str.GetPayloadDouble(6, 100);
            riseH = str.GetPayloadDouble(14, 4500);
            inclineDeg = str.GetPayloadDouble(15, 30.0);
            endLen2 = str.GetPayloadDouble(17, 2200);
            unitCount = str.GetPayloadInt(19, 0) == 1024 ? 2 : 1;
        }
        else if (raw.ObjectBitLength >= 1200)
        {
            // Verified exact sequential layout for T20 V3 (AC1027) binary TCH_AUTOSTAIR:
            // @110: 3BD (X, Y, Z), BD angleRad, BD sideW, BD treadW, BD clearW, BD endLen1, ...
            // +734b from afterAng: BD riseH, BD inclineDeg, BD slopeRef, BD endLen2
            rd.SetObjectPositionInBits(raw.ObjectStartBit + 110);
            bx = rd.ReadBitDouble();
            by = rd.ReadBitDouble();
            _ = rd.ReadBitDouble();
            angleRad = rd.ReadBitDouble();
            long afterAng = rd.ObjectPositionInBits - raw.ObjectStartBit; // 310 when all non-zero

            sideW = rd.ReadBitDouble();
            treadW = rd.ReadBitDouble();
            clearW = rd.ReadBitDouble();
            endLen1 = rd.ReadBitDouble();
            riseH = 4500;
            inclineDeg = 30.0;
            endLen2 = endLen1;

            long risePos = afterAng + 734; // 310 + 734 = 1044
            if (risePos + 200 <= raw.ObjectBitLength)
            {
                try
                {
                    rd.SetObjectPositionInBits(raw.ObjectStartBit + risePos);
                    double rh = rd.ReadBitDouble();
                    double deg = rd.ReadBitDouble();
                    _ = rd.ReadBitDouble(); // ref length
                    double el2 = rd.ReadBitDouble();
                    if (double.IsFinite(rh) && rh >= 1000 && rh <= 20000) riseH = rh;
                    if (double.IsFinite(deg) && deg >= 15 && deg <= 45) inclineDeg = deg;
                    if (double.IsFinite(el2) && el2 >= 500 && el2 <= 10000) endLen2 = el2;
                }
                catch { }
            }
        }
        else
        {
            return false;
        }

        if (!IsSaneCoord(bx, by)) return false;

        if (inclineDeg < 15 || inclineDeg > 45) inclineDeg = 30.0;
        if (clearW < 500 || clearW > 3000) clearW = 1000;
        if (sideW < 50 || sideW > 600) sideW = 220;
        if (treadW < 150 || treadW > 600) treadW = 350;

        double slopeRun = riseH / Math.Tan(inclineDeg * Math.PI / 180.0);
        double totalLen = endLen1 + slopeRun + endLen2;
        double hwClear = clearW * 0.5;
        double hwOuter = hwClear + sideW;
        double unitW = hwOuter * 2.0;
        // Verified against R6 ground truth (0x7AD): escalator runs along angleRad - pi/2!
        double runAng = angleRad - Math.PI * 0.5;
        double cos = Math.Cos(runAng), sin = Math.Sin(runAng);

        if (gap < 0 || gap > 1000) gap = 100;

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        for (int ui = 0; ui < unitCount; ui++)
        {
            double yc = ui * (unitW + gap) + hwOuter;
            // Outer balustrade shell & inner step corridor
            EmitLocalRect(bx, by, cos, sin, 0, yc - hwOuter, totalLen, yc + hwOuter, color, layerIdx, 0.30f, entityId, ref bounds);
            EmitLocalLine(bx, by, cos, sin, 0, yc - hwClear, totalLen, yc - hwClear, color, layerIdx, 0.25f, entityId, ref bounds);
            EmitLocalLine(bx, by, cos, sin, 0, yc + hwClear, totalLen, yc + hwClear, color, layerIdx, 0.25f, entityId, ref bounds);

            // Comb plate boundary lines at top and bottom landings
            EmitLocalLine(bx, by, cos, sin, endLen1, yc - hwClear, endLen1, yc + hwClear, color, layerIdx, 0.25f, entityId, ref bounds);
            EmitLocalLine(bx, by, cos, sin, endLen1 + slopeRun, yc - hwClear, endLen1 + slopeRun, yc + hwClear, color, layerIdx, 0.25f, entityId, ref bounds);

            // Escalator step treads
            int nSteps = Math.Clamp((int)(slopeRun / treadW), 4, 60);
            double dxStep = slopeRun / nSteps;
            for (int i = 1; i < nSteps; i++)
            {
                double x = endLen1 + i * dxStep;
                EmitLocalLine(bx, by, cos, sin, x, yc - hwClear, x, yc + hwClear, color, layerIdx, 0.16f, entityId, ref bounds);
            }

            // Running direction arrow (alternating up/down for parallel pair)
            bool forward = (ui % 2 == 0);
            double xA = endLen1 * 0.35, xB = totalLen - endLen2 * 0.35;
            EmitLocalLine(bx, by, cos, sin, xA, yc, xB, yc, color, layerIdx, 0.22f, entityId, ref bounds);
            double tipX = forward ? xB : xA;
            double dir = forward ? -1.0 : 1.0;
            EmitLocalLine(bx, by, cos, sin, tipX, yc, tipX + dir * 450, yc + 240, color, layerIdx, 0.22f, entityId, ref bounds);
            EmitLocalLine(bx, by, cos, sin, tipX, yc, tipX + dir * 450, yc - 240, color, layerIdx, 0.22f, entityId, ref bounds);
        }

        var meta = CreateMetadata(ue, entityId, "TCH_AUTOSTAIR", "天正自动扶梯 (TDbAutoStair)", layerIdx, bounds);
        meta.Properties["梯级宽度"] = $"{clearW:F0} mm (总宽 {hwOuter * 2:F0} mm)";
        meta.Properties["提升高度"] = $"{riseH:F0} mm";
        meta.Properties["倾斜角度"] = $"{inclineDeg:F1}°";
        meta.Properties["水平总长"] = $"{totalLen:F0} mm";
        _scene.Entities[entityId] = meta;
        return true;
    }

    #endregion

    #region TCH_ARROW

    private bool DecodeAndEmitArrow(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        var rd = raw.CreateReader();

        double scale = str.GetHeaderDouble(0, 100.0);
        if (!str.IsEncryptedFormat && raw.ObjectBitLength >= 80)
        {
            rd.SetObjectPositionInBits(raw.ObjectStartBit + 8);
            double scVal = rd.ReadBitDouble();
            if (double.IsFinite(scVal) && scVal >= 10 && scVal <= 1000) scale = scVal;
        }
        if (scale <= 1 || scale > 1000) scale = 100.0;

        // Extract 130-bit polyline vertices (2RD X,Y + BD bulge) from leader arrow stream
        var ptsX = new List<double>();
        var ptsY = new List<double>();
        long startBit = FindPolylineVertexLoopStart(raw, out int vCount);
        if (startBit >= 0 && vCount >= 2)
        {
            long p = raw.ObjectStartBit + startBit;
            for (int i = 0; i < vCount && p + 128 <= raw.ObjectEndBit; i++)
            {
                rd.SetObjectPositionInBits(p);
                ptsX.Add(rd.ReadRawDouble());
                ptsY.Add(rd.ReadRawDouble());
                if (rd.ObjectBitsRemaining >= 2) _ = rd.ReadBitDouble();
                p = rd.ObjectPositionInBits;
            }
        }
        else if (!str.IsEncryptedFormat && raw.ObjectBitLength >= 470)
        {
            // Two-point binary TCH_ARROW reader across AC1018/AC1027/AC1032 (tail-anchored offsets -535/-537/-471,
            // known fixed offsets 340/398/276/212/332/366, plus guarded general scan!)
            var cands = new List<long>(16);
            long[] preferred =
            {
                raw.ObjectBitLength - 535, raw.ObjectBitLength - 537, raw.ObjectBitLength - 471,
                340L, 398L, 276L, 212L, 332L, 366L, 406L
            };
            foreach (long c in preferred)
                if (c >= 120 && c + 258 <= raw.ObjectBitLength && !cands.Contains(c)) cands.Add(c);

            bool TryReadTwoPtsAt(long off, double maxLen, bool strictScan, out double ox0, out double oy0, out double ox1, out double oy1)
            {
                ox0 = oy0 = ox1 = oy1 = 0;
                try
                {
                    rd.SetObjectPositionInBits(raw.ObjectStartBit + off);
                    double x0 = rd.ReadRawDouble(), y0 = rd.ReadRawDouble();
                    if (!IsSaneCoord(x0, y0) || (Math.Abs(x0) < 10 && Math.Abs(y0) < 10)) return false;
                    if ((x0 != 0.0 && Math.Abs(x0) < 1e-3) || (y0 != 0.0 && Math.Abs(y0) < 1e-3)) return false;
                    double b0 = rd.ReadBitDouble();
                    if (!double.IsFinite(b0) || Math.Abs(b0) > 10.0 || rd.ObjectBitsRemaining < 128) return false;
                    double x1 = rd.ReadRawDouble(), y1 = rd.ReadRawDouble();
                    if (!IsSaneCoord(x1, y1)) return false;
                    if ((x1 != 0.0 && Math.Abs(x1) < 1e-3) || (y1 != 0.0 && Math.Abs(y1) < 1e-3)) return false;
                    double len = double.Hypot(x1 - x0, y1 - y0);
                    if (len < 10.0 || len > maxLen) return false;
                    // Support Chinese CGCS2000 millimeter geodetic coordinates (up to 1e11) while rejecting overflow noise
                    if (Math.Abs(x0) > 1e11 || Math.Abs(y0) > 1e11 || Math.Abs(x1) > 1e11 || Math.Abs(y1) > 1e11) return false;
                    if (strictScan)
                    {
                        // Guard against misaligned zero-run false positives like (0, 0) -> (185386.9, 0)
                        if ((x0 == 0.0 && y0 == 0.0) || (x1 == 0.0 && y1 == 0.0)) return false;
                        if ((x0 == 0.0 && x1 == 0.0) || (y0 == 0.0 && y1 == 0.0)) return false;
                    }
                    ox0 = x0; oy0 = y0; ox1 = x1; oy1 = y1;
                    return true;
                }
                catch { return false; }
            }

            bool got = false;
            foreach (long cand in cands)
            {
                if (TryReadTwoPtsAt(cand, 200000.0, strictScan: false, out double x0, out double y0, out double x1, out double y1))
                {
                    ptsX.Add(x0); ptsY.Add(y0);
                    ptsX.Add(x1); ptsY.Add(y1);
                    got = true;
                    break;
                }
            }
            if (!got)
            {
                long maxScan = Math.Min(480, raw.ObjectBitLength - 260);
                for (long off = 140; off <= maxScan; off++)
                {
                    if (TryReadTwoPtsAt(off, 50000.0, strictScan: true, out double x0, out double y0, out double x1, out double y1) &&
                        (Math.Abs(x0) > 100.0 || Math.Abs(y0) > 100.0))
                    {
                        ptsX.Add(x0); ptsY.Add(y0);
                        ptsX.Add(x1); ptsY.Add(y1);
                        break;
                    }
                }
            }
        }

        if (ptsX.Count < 2) return false;

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        for (int i = 0; i + 1 < ptsX.Count; i++)
            AddLine(ptsX[i], ptsY[i], ptsX[i + 1], ptsY[i + 1], color, layerIdx, 0.22f, CadLineStyle.Solid, entityId, ref bounds);

        // Arrowhead at the first point pointing away from second point
        double adx = ptsX[0] - ptsX[1], ady = ptsY[0] - ptsY[1];
        double alen = double.Hypot(adx, ady);
        if (alen > 10)
        {
            double ux = adx / alen, uy = ady / alen;
            double ah = 3.0 * scale;
            double aw = 1.2 * scale;
            AddLine(ptsX[0], ptsY[0], ptsX[0] - ux * ah + uy * aw, ptsY[0] - uy * ah - ux * aw, color, layerIdx, 0.22f, CadLineStyle.Solid, entityId, ref bounds);
            AddLine(ptsX[0], ptsY[0], ptsX[0] - ux * ah - uy * aw, ptsY[0] - uy * ah + ux * aw, color, layerIdx, 0.22f, CadLineStyle.Solid, entityId, ref bounds);
        }

        string? label = str.PayloadValues.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s) && s != "下" && s != "上");
        if (!string.IsNullOrWhiteSpace(label))
        {
            string clean = CadTextFormatter.DecodeCadText(label, isMText: true);
            AddText(ptsX[^1], ptsY[^1] + 2.0 * scale, clean, 3.0 * scale, 0f, 0, 0, color, layerIdx, entityId, ref bounds);
        }

        var meta = CreateMetadata(ue, entityId, "TCH_ARROW", "天正引出标注 (TDbArrow)", layerIdx, bounds);
        if (!string.IsNullOrEmpty(label)) meta.Properties["注释内容"] = label;
        _scene.Entities[entityId] = meta;
        return true;
    }

    #endregion

    #region TCH_SLAB & Generic TArch Architectural Entities

    private bool DecodeAndEmitSlab(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var rd = raw.CreateReader();

        // Try reading 130-bit vertex loop (2RD + BD bulge) found in House-B and T20 TCH_SLAB
        var ptsX = new List<double>();
        var ptsY = new List<double>();
        var bulges = new List<double>();

        // Scan for first valid 2RD vertex chain of >= 3 vertices spaced by 130 bits
        long startBit = FindPolylineVertexLoopStart(raw, out int count);
        if (startBit >= 0 && count >= 3)
        {
            long p = raw.ObjectStartBit + startBit;
            for (int i = 0; i < count && p + 128 <= raw.ObjectEndBit; i++)
            {
                rd.SetObjectPositionInBits(p);
                double vx = rd.ReadRawDouble();
                double vy = rd.ReadRawDouble();
                double b = rd.ObjectBitsRemaining >= 2 ? rd.ReadBitDouble() : 0;
                ptsX.Add(vx); ptsY.Add(vy); bulges.Add(double.IsFinite(b) ? b : 0);
                p = rd.ObjectPositionInBits;
            }
        }

        if (ptsX.Count < 3) return false;

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        ExpandBulgePolygon(ptsX, ptsY, bulges, true, out double[] xs, out double[] ys);
        var bounds = CadBounds.Empty;
        for (int i = 0; i < xs.Length; i++) bounds.Expand(xs[i], ys[i]);

        _scene.Polylines.Add(new CadPolylineItem
        {
            Xs = xs, Ys = ys, IsClosed = true, IsFilled = true,
            StrokeColor = color, FillColor = color, FillAlpha = 28,
            LayerIndex = layerIdx, LineWeight = 0.25f,
            EntityId = entityId, Bounds = bounds
        });

        var meta = CreateMetadata(ue, entityId, "TCH_SLAB", "天正楼板 (TDbSlab)", layerIdx, bounds);
        meta.Properties["顶点数"] = ptsX.Count.ToString();
        _scene.Entities[entityId] = meta;
        return true;
    }

    private bool DecodeAndEmitTArchText(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        bool isMText = (ue.DxfClass?.DxfName ?? "").Equals("TCH_MTEXT", StringComparison.OrdinalIgnoreCase);

        double x = 0, y = 0;
        double scale = str.GetHeaderDouble(0, 100.0);
        double textFactor = 3.5;
        double angleRad = 0.0;
        string? text = null;

        if (str.IsEncryptedFormat)
        {
            // TCH_TEXT (168b / 232b): 3BD (Y,Z,X) ends at ObjectEndBit; TCH_MTEXT (184b): ends at ObjectEndBit - 16
            bool gotPt = isMText
                ? (TryReadTail3BD(raw, out x, out y, trailingBits: 16, preferredStartBit: 34) ||
                   TryReadTail3BD(raw, out x, out y, trailingBits: 0, preferredStartBit: 34))
                : (TryReadTail3BD(raw, out x, out y, trailingBits: 0, preferredStartBit: 34) ||
                   TryReadTail3BD(raw, out x, out y, trailingBits: 16, preferredStartBit: 34));
            if (!gotPt && !TryExtractFirstPoint(raw, out x, out y))
                return false;

            text = str.GetPayloadString(1, "");
            if (string.IsNullOrWhiteSpace(text))
            {
                text = str.PayloadValues.Concat(str.HeaderTags)
                    .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s) && !s.StartsWith("{") && !s.StartsWith("TDBX") && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _));
            }
            textFactor = str.GetPayloadDouble(2, 3.5);
            angleRad = str.GetPayloadDouble(3, 0.0);
        }
        else
        {
            // Unified exact sequential binary layout for TCH_TEXT & TCH_MTEXT across AC1018, AC1021, AC1027, AC1032 T8:
            // @8: BD scale, BD param2, +18b flags, [inline TV text when AC1018], 3BD pos (X,Y,Z), BD textFactor, BD angleRad!
            var rd = raw.CreateReader();
            bool gotPt = false;
            if (raw.ObjectBitLength >= 170)
            {
                try
                {
                    rd.SetObjectPositionInBits(raw.ObjectStartBit + 8);
                    double sc = rd.ReadBitDouble();
                    _ = rd.ReadBitDouble(); // param2 (0.0 = 2b, or non-zero = 66b in TCH_MTEXT!)
                    if (double.IsFinite(sc) && sc >= 0.01 && sc <= 5000) scale = sc;

                    rd.SetObjectPositionInBits(rd.ObjectPositionInBits + 18);
                    if (!raw.HasSeparateTextStream)
                    {
                        text = rd.ReadVariableText();
                    }
                    double tx = rd.ReadBitDouble();
                    double ty = rd.ReadBitDouble();
                    double tz = rd.ReadBitDouble();
                    // Allow legitimate origin/zero coordinates (0,0) while rejecting denormals & overflow
                    bool txOk = IsSaneCoord(tx, ty) && (tx == 0.0 || Math.Abs(tx) >= 1e-3) && (ty == 0.0 || Math.Abs(ty) >= 1e-3);
                    if (rd.ObjectPositionInBits <= raw.ObjectEndBit && txOk && Math.Abs(tz) < 1e7)
                    {
                        x = tx; y = ty; gotPt = true;
                        if (rd.ObjectBitsRemaining >= 4)
                        {
                            double tf = rd.ReadBitDouble();
                            if (double.IsFinite(tf) && tf >= 0.5 && tf <= 50) textFactor = tf;
                            if (rd.ObjectBitsRemaining >= 2)
                            {
                                double ang = rd.ReadBitDouble();
                                if (double.IsFinite(ang) && Math.Abs(ang) < 20) angleRad = ang;
                            }
                        }
                    }
                }
                catch { }
            }
            if (!gotPt && !TryExtractFirstPoint(raw, out x, out y))
                return false;

            if (scale <= 0.01 && Math.Abs(x) > 1e6 && Math.Abs(y) > 1e5)
                scale = 1.0; // CGCS2000 meter drawing default
            if (string.IsNullOrWhiteSpace(text))
            {
                text = str.PayloadValues.Concat(str.HeaderTags)
                    .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s) && !s.StartsWith("{") && !s.StartsWith("TDBX"));
            }
        }

        if (string.IsNullOrWhiteSpace(text) || !IsSaneCoord(x, y)) return false;

        if (!double.IsFinite(scale) || scale <= 0.01 || scale > 5000) scale = 100.0;
        if (!double.IsFinite(textFactor) || textFactor < 0.5 || textFactor > 50) textFactor = 3.5;
        if (!double.IsFinite(angleRad) || Math.Abs(angleRad) > 100) angleRad = 0;

        double textH = textFactor * scale;
        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        string clean = CleanTArchText(CadTextFormatter.DecodeCadText(text, isMText: true));
        float rotDeg = (float)NormalizeReadableAngleDeg(angleRad * 180.0 / Math.PI);
        AddText(x, y, clean, textH, rotDeg, 0, 1, color, layerIdx, entityId, ref bounds);

        var meta = CreateMetadata(ue, entityId, ue.DxfClass?.DxfName ?? "TCH_TEXT", isMText ? "天正多行文字" : "天正单行文字", layerIdx, bounds);
        meta.Properties["内容"] = clean;
        meta.Properties["字高"] = $"{textH:F1}";
        _scene.Entities[entityId] = meta;
        return true;
    }

    private bool DecodeAndEmitDrawingName(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        double x = 0, y = 0;
        bool gotPt = false;
        if (str.IsEncryptedFormat)
        {
            gotPt = TryReadTail3BD(raw, out x, out y, trailingBits: 0, preferredStartBit: 42) ||
                    TryExtractFirstPoint(raw, out x, out y);
        }
        else
        {
            // Binary AC1027/AC1032/AC1018 TCH_DRAWINGNAME:
            // Variant A (with DataMap, e.g. 12#-14# 515b): exact tail 3BD at ObjectBitLength - 134 (X, Y, Z=0 -> ends right at ObjectEndBit!)
            // Variant B (without DataMap, e.g. 587b): 2BD/3BD anchor near ObjectBitLength - 198 (e.g. @389)
            var rdPt = raw.CreateReader();
            long[] candOffs = { raw.ObjectBitLength - 134, raw.ObjectBitLength - 198, 389L, 387L, 391L };
            foreach (long cand in candOffs)
            {
                if (cand < 60 || cand + 130 > raw.ObjectBitLength) continue;
                try
                {
                    rdPt.SetObjectPositionInBits(raw.ObjectStartBit + cand);
                    double tx = rdPt.ReadBitDouble(), ty = rdPt.ReadBitDouble();
                    if (IsSaneCoord(tx, ty) && Math.Abs(tx) < 1e8 && Math.Abs(ty) < 1e8 &&
                        (Math.Abs(tx) > 10.0 || Math.Abs(ty) > 10.0))
                    {
                        x = tx; y = ty; gotPt = true; break;
                    }
                }
                catch { }
            }
            if (!gotPt)
                gotPt = TryExtractFirstPoint(raw, out x, out y);
            if (!gotPt && raw.ObjectBitLength >= 260)
            {
                // Guarded 2BD scan for binary drawing name position
                for (long off = 140; off <= raw.ObjectBitLength - 134; off++)
                {
                    try
                    {
                        rdPt.SetObjectPositionInBits(raw.ObjectStartBit + off);
                        double tx = rdPt.ReadBitDouble(), ty = rdPt.ReadBitDouble();
                        if (IsSaneCoord(tx, ty) && Math.Abs(tx) > 100.0 && Math.Abs(tx) < 1e7 &&
                            Math.Abs(ty) > 100.0 && Math.Abs(ty) < 1e7)
                        {
                            x = tx; y = ty; gotPt = true; break;
                        }
                    }
                    catch { }
                }
            }
        }
        if (!gotPt) return false;

        string title = "";
        string scaleStr = "";
        if (str.IsEncryptedFormat)
        {
            title = str.GetPayloadString(1, "");
            scaleStr = str.GetPayloadString(2, "");
        }
        if (string.IsNullOrWhiteSpace(title))
        {
            // Binary T8/AC1027 (with or without DataMap) stores [title, "1:100"] starting at index 0!
            var sourcePool = str.PayloadValues.Count > 0 ? str.PayloadValues : str.AllValues;
            var cleanVals = sourcePool.Where(s => !string.IsNullOrWhiteSpace(s) && !s.StartsWith("{") && !s.StartsWith("TDBX", StringComparison.Ordinal)).ToList();
            if (cleanVals.Count > 0)
            {
                title = cleanVals.FirstOrDefault(s => !s.Contains(':') && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) ?? cleanVals[0];
                if (string.IsNullOrWhiteSpace(scaleStr))
                    scaleStr = cleanVals.FirstOrDefault(s => s != title && s.Contains(':')) ?? "";
            }
        }
        if (string.IsNullOrWhiteSpace(title)) return false;

        double scale = str.GetHeaderDouble(0, 100.0);
        if (!str.IsEncryptedFormat && raw.ObjectBitLength >= 80)
        {
            var rdSc = raw.CreateReader();
            rdSc.SetObjectPositionInBits(raw.ObjectStartBit + 8);
            double scVal = rdSc.ReadBitDouble();
            if (double.IsFinite(scVal) && scVal >= 0.01 && scVal <= 5000) scale = scVal;
        }
        if (!double.IsFinite(scale) || scale <= 0.01 || scale > 5000) scale = 100.0;
        double titleFactor = str.GetPayloadDouble(4, 7.0);
        double subFactor = str.GetPayloadDouble(5, 5.0);
        if (titleFactor < 2 || titleFactor > 30) titleFactor = 7.0;
        if (subFactor < 1.5 || subFactor > 20) subFactor = 5.0;

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        double th = titleFactor * scale;
        double sh = subFactor * scale;
        string cleanTitle = CleanTArchText(CadTextFormatter.DecodeCadText(title, isMText: true));
        double estW = Math.Max(th * 4, cleanTitle.Length * th * 0.95);

        AddText(x, y + th * 0.4, cleanTitle, th, 0f, 0, 0, color, layerIdx, entityId, ref bounds);
        // Double architectural underline beneath drawing name
        AddLine(x, y, x + estW, y, color, layerIdx, 0.35f, CadLineStyle.Solid, entityId, ref bounds);
        AddLine(x, y - th * 0.16, x + estW, y - th * 0.16, color, layerIdx, 0.18f, CadLineStyle.Solid, entityId, ref bounds);
        if (!string.IsNullOrWhiteSpace(scaleStr) && !double.TryParse(scaleStr, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            AddText(x + estW + th * 0.3, y + sh * 0.15, scaleStr, sh, 0f, 0, 0, color, layerIdx, entityId, ref bounds);
        }

        var meta = CreateMetadata(ue, entityId, "TCH_DRAWINGNAME", $"天正图名 ({cleanTitle})", layerIdx, bounds);
        meta.Properties["图名"] = cleanTitle;
        if (!string.IsNullOrWhiteSpace(scaleStr)) meta.Properties["比例"] = scaleStr;
        _scene.Entities[entityId] = meta;
        return true;
    }

    private bool DecodeAndEmitDrawingIndex(UnknownEntity ue, string dxfName)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        double x = 0, y = 0;

        if (str.IsEncryptedFormat)
        {
            if (!TryReadTail3BD(raw, out x, out y, trailingBits: 0) &&
                !TryReadTail3BD(raw, out x, out y, trailingBits: 16) &&
                !TryExtractFirstPoint(raw, out x, out y))
                return false;
        }
        else if (!TryExtractFirstPoint(raw, out x, out y))
        {
            return false;
        }

        double scale = str.GetHeaderDouble(0, 100.0);
        if (!str.IsEncryptedFormat && raw.ObjectBitLength >= 80)
        {
            var rdSc = raw.CreateReader();
            rdSc.SetObjectPositionInBits(raw.ObjectStartBit + 8);
            double scVal = rdSc.ReadBitDouble();
            if (double.IsFinite(scVal) && scVal >= 0.01 && scVal <= 5000) scale = scVal;
        }
        if (!double.IsFinite(scale) || scale <= 0.01 || scale > 5000) scale = 100.0;

        // Find primary index label(s) from payload strings
        var labels = str.PayloadValues
            .Where(s => !string.IsNullOrWhiteSpace(s) && !s.StartsWith("{") && !s.StartsWith("TDBX") && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            .Take(2)
            .ToList();
        if (labels.Count == 0) return false;

        double radius = 4.5 * scale;
        double textH = 3.2 * scale;
        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        _scene.Arcs.Add(new CadArcItem
        {
            Cx = x, Cy = y, Radius = radius,
            StartAngleDeg = 0, SweepAngleDeg = 360, IsFullCircle = true,
            Color = color, LayerIndex = layerIdx, LineWeight = 0.25f, EntityId = entityId
        });
        bounds.Expand(x - radius, y - radius);
        bounds.Expand(x + radius, y + radius);

        if (labels.Count >= 2)
        {
            AddLine(x - radius, y, x + radius, y, color, layerIdx, 0.2f, CadLineStyle.Solid, entityId, ref bounds);
            AddText(x, y + radius * 0.45, CleanTArchText(labels[0]), textH * 0.85, 0f, 1, 1, color, layerIdx, entityId, ref bounds);
            AddText(x, y - radius * 0.45, CleanTArchText(labels[1]), textH * 0.72, 0f, 1, 1, color, layerIdx, entityId, ref bounds);
        }
        else
        {
            AddText(x, y, CleanTArchText(labels[0]), textH, 0f, 1, 1, color, layerIdx, entityId, ref bounds);
        }

        var meta = CreateMetadata(ue, entityId, dxfName, $"天正索引 ({string.Join("/", labels)})", layerIdx, bounds);
        meta.Properties["索引号"] = string.Join(" / ", labels);
        _scene.Entities[entityId] = meta;
        return true;
    }

    private bool DecodeAndEmitBlockInsert(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var handles = TArchStringCipher.ReadRawHandles(raw);
        ulong blkHandle = handles.Count > 0 ? handles[0] : 0;
        if (blkHandle == 0 || !_doc.TryGetCadObject(blkHandle, out CadObject? obj) || obj is not BlockRecord br || br.Entities.Count == 0)
            return false;

        // Verified across V6 (0x60D, 0x707) & AC1032 (0x144FC1): standard AcDbBlockReference at bit 0:
        // 3BD insertPt (X, Y, Z), 3BD scale (sx, sy, sz), BD rotationRad
        var rd = raw.CreateReader();
        rd.SetObjectPositionInBits(raw.ObjectStartBit);
        double ix = rd.ReadBitDouble();
        double iy = rd.ReadBitDouble();
        _ = rd.ReadBitDouble();
        if (!IsSaneCoord(ix, iy)) return false;

        double sx = 1.0, sy = 1.0, rotRad = 0.0;
        if (rd.ObjectBitsRemaining >= 8)
        {
            try
            {
                double tsx = rd.ReadBitDouble();
                double tsy = rd.ReadBitDouble();
                _ = rd.ReadBitDouble();
                double trot = rd.ReadBitDouble();
                if (double.IsFinite(tsx) && Math.Abs(tsx) > 1e-4 && Math.Abs(tsx) < 1e5) sx = tsx;
                if (double.IsFinite(tsy) && Math.Abs(tsy) > 1e-4 && Math.Abs(tsy) < 1e5) sy = tsy;
                if (double.IsFinite(trot) && Math.Abs(trot) < 100) rotRad = trot;
            }
            catch { }
        }

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        _emitBlock(br, ix, iy, sx, sy, rotRad, layerIdx, color, entityId, ref bounds);

        var meta = CreateMetadata(ue, entityId, "TCH_BLOCK_INSERT", $"天正图块 ({br.Name})", layerIdx, bounds);
        meta.Properties["块名"] = br.Name;
        meta.Properties["插入点"] = $"({ix:F1}, {iy:F1})";
        _scene.Entities[entityId] = meta;
        return true;
    }

    private bool DecodeAndEmitMultiLeader(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        // Allow numeric callout labels (e.g. "1", "201"); only filter GUIDs & internal TArch metadata keys
        string? label = str.PayloadValues
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s) && !s.StartsWith("{") && !s.StartsWith("TDBX") && s != "线下文字页宽");
        if (string.IsNullOrWhiteSpace(label) && raw.HasSeparateTextStream) return false;

        double scale = str.GetHeaderDouble(0, 100.0);
        double textFactor = 3.2;
        var ptsX = new List<double>();
        var ptsY = new List<double>();

        if (!str.IsEncryptedFormat && raw.ObjectBitLength >= 500)
        {
            // Verified exact sequential layout for T8/T20 binary TCH_MULTILEADER (e.g. 0xAFB5/0xB131/0x1E166):
            // @8: BD scale (100 in ModelSpace, 1 in PaperSpace!)
            // afterScale + 40: BD textHeightFactor (e.g. 3.5 / 2.5)
            // afterTextH + 28: 2RD arrowTip (x0, y0)
            // ObjectEndBit - 140: 2RD textAnchor (tx, ty)
            var rd = raw.CreateReader();
            try
            {
                rd.SetObjectPositionInBits(raw.ObjectStartBit + 8);
                double scVal = rd.ReadBitDouble();
                if (double.IsFinite(scVal) && scVal >= 0.01 && scVal <= 5000) scale = scVal;

                long afterScale = rd.ObjectPositionInBits;
                if (afterScale + 42 < raw.ObjectEndBit)
                {
                    rd.SetObjectPositionInBits(afterScale + 40);
                    double tf = rd.ReadBitDouble();
                    if (double.IsFinite(tf) && tf >= 0.5 && tf <= 30) textFactor = tf;

                    long pArrow = rd.ObjectPositionInBits + 28;
                    if (pArrow + 128 <= raw.ObjectEndBit)
                    {
                        rd.SetObjectPositionInBits(pArrow);
                        double ax = rd.ReadRawDouble(), ay = rd.ReadRawDouble();
                        if (IsSaneCoord(ax, ay) && (ax == 0.0 || Math.Abs(ax) >= 1e-3) && (ay == 0.0 || Math.Abs(ay) >= 1e-3))
                        {
                            ptsX.Add(ax); ptsY.Add(ay);
                        }
                    }
                }

                long pTail = raw.ObjectEndBit - 140;
                if (pTail >= raw.ObjectStartBit + 128 && pTail + 128 <= raw.ObjectEndBit)
                {
                    rd.SetObjectPositionInBits(pTail);
                    double tx = rd.ReadRawDouble(), ty = rd.ReadRawDouble();
                    if (IsSaneCoord(tx, ty) && (tx == 0.0 || Math.Abs(tx) >= 1e-3) && (ty == 0.0 || Math.Abs(ty) >= 1e-3))
                    {
                        if (ptsX.Count == 0 || double.Hypot(tx - ptsX[0], ty - ptsY[0]) < 1e6)
                        {
                            ptsX.Add(tx); ptsY.Add(ty);
                        }
                    }
                }

                // For AC1018 (no separate text stream), attempt inline readable text scan if label not yet found
                if (string.IsNullOrWhiteSpace(label) && !raw.HasSeparateTextStream)
                {
                    long scanEnd = Math.Min(raw.ObjectEndBit - 24, raw.ObjectStartBit + raw.ObjectBitLength - 140);
                    for (long sp = raw.ObjectStartBit + 80; sp < scanEnd; sp++)
                    {
                        try
                        {
                            rd.SetObjectPositionInBits(sp);
                            string cand = rd.ReadVariableText();
                            if (rd.ObjectPositionInBits <= raw.ObjectEndBit &&
                                !string.IsNullOrWhiteSpace(cand) && cand.Length >= 1 && cand.Length <= 80 &&
                                !cand.StartsWith("{") && !cand.StartsWith("TDBX") && cand != "线下文字页宽" &&
                                cand.All(c => c >= 0x20 && c != 0x7F && c != '\uFFFD') &&
                                cand.Any(c => char.IsLetterOrDigit(c) || c >= 0x4E00))
                            {
                                label = cand;
                                break;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        if (!double.IsFinite(scale) || scale <= 0.01 || scale > 5000) scale = 100.0;

        if (ptsX.Count == 0)
        {
            // Fallback: polyline scan or encrypted 3BD point
            long loopStart = FindPolylineVertexLoopStart(raw, out int vCount);
            if (loopStart >= 0 && vCount >= 2)
            {
                var rd = raw.CreateReader();
                long p = raw.ObjectStartBit + loopStart;
                for (int i = 0; i < vCount && p + 128 <= raw.ObjectEndBit; i++)
                {
                    rd.SetObjectPositionInBits(p);
                    ptsX.Add(rd.ReadRawDouble());
                    ptsY.Add(rd.ReadRawDouble());
                    if (rd.ObjectBitsRemaining >= 2) _ = rd.ReadBitDouble();
                    p = rd.ObjectPositionInBits;
                }
            }
            else if (str.IsEncryptedFormat && TryExtractFirstPoint(raw, out double x, out double y))
            {
                ptsX.Add(x); ptsY.Add(y);
            }
        }
        if (ptsX.Count == 0 || (string.IsNullOrWhiteSpace(label) && ptsX.Count < 2)) return false;

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        for (int i = 0; i + 1 < ptsX.Count; i++)
            AddLine(ptsX[i], ptsY[i], ptsX[i + 1], ptsY[i + 1], color, layerIdx, 0.2f, CadLineStyle.Solid, entityId, ref bounds);

        string clean = string.IsNullOrWhiteSpace(label) ? "" : CleanTArchText(CadTextFormatter.DecodeCadText(label, isMText: true));
        if (!string.IsNullOrEmpty(clean))
        {
            double th = textFactor * scale;
            AddText(ptsX[^1], ptsY[^1] + th * 0.45, clean, th, 0f, 0, 0, color, layerIdx, entityId, ref bounds);
        }

        var meta = CreateMetadata(ue, entityId, "TCH_MULTILEADER", "天正引出标注", layerIdx, bounds);
        if (!string.IsNullOrEmpty(clean)) meta.Properties["标注内容"] = clean;
        _scene.Entities[entityId] = meta;
        return true;
    }

    private bool DecodeAndEmitNorthThumb(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        double x = 0, y = 0;
        double scale = str.GetHeaderDouble(0, 100.0);
        double radiusPaper = 12.0;
        double angleRad = Math.PI * 0.5;

        if (str.IsEncryptedFormat)
        {
            if (!TryExtractFirstPoint(raw, out x, out y)) return false;
            radiusPaper = str.GetPayloadDouble(1, 12.0);
            angleRad = str.GetPayloadDouble(2, Math.PI * 0.5);
        }
        else
        {
            var rd = raw.CreateReader();
            if (raw.ObjectBitLength >= 300)
            {
                rd.SetObjectPositionInBits(raw.ObjectStartBit + 8);
                double sc = rd.ReadBitDouble();
                if (double.IsFinite(sc) && sc >= 0.01 && sc <= 5000) scale = sc;
            }
            if (!TryExtractFirstPoint(raw, out x, out y)) return false;
        }
        if (!IsSaneCoord(x, y)) return false;
        if (!double.IsFinite(scale) || scale <= 0.01 || scale > 5000) scale = 100.0;
        if (radiusPaper < 3 || radiusPaper > 40) radiusPaper = 12.0;
        if (!double.IsFinite(angleRad) || Math.Abs(angleRad) > 100) angleRad = Math.PI * 0.5;

        double r = radiusPaper * scale;
        double cos = Math.Cos(angleRad), sin = Math.Sin(angleRad);
        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        _scene.Arcs.Add(new CadArcItem
        {
            Cx = x, Cy = y, Radius = r, StartAngleDeg = 0, SweepAngleDeg = 360, IsFullCircle = true,
            Color = color, LayerIndex = layerIdx, LineWeight = 0.25f, EntityId = entityId
        });
        bounds.Expand(x - r, y - r);
        bounds.Expand(x + r, y + r);
        EmitLocalLine(x, y, cos, sin, r, 0, -r * 0.7, r * 0.28, color, layerIdx, 0.25f, entityId, ref bounds);
        EmitLocalLine(x, y, cos, sin, r, 0, -r * 0.7, -r * 0.28, color, layerIdx, 0.25f, entityId, ref bounds);
        EmitLocalLine(x, y, cos, sin, -r * 0.7, r * 0.28, -r * 0.45, 0, color, layerIdx, 0.25f, entityId, ref bounds);
        EmitLocalLine(x, y, cos, sin, -r * 0.7, -r * 0.28, -r * 0.45, 0, color, layerIdx, 0.25f, entityId, ref bounds);
        AddText(x + cos * r * 1.35, y + sin * r * 1.35, "N", r * 0.45, 0f, 1, 1, color, layerIdx, entityId, ref bounds);

        var meta = CreateMetadata(ue, entityId, "TCH_NORTHTHUMB", "天正指北针", layerIdx, bounds);
        _scene.Entities[entityId] = meta;
        return true;
    }

    private bool DecodeAndEmitCoord(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        if (!TryExtractFirstPoint(raw, out double x, out double y))
            return false;

        double scale = str.GetHeaderDouble(0, 100.0);
        if (!double.IsFinite(scale) || scale <= 0.01 || scale > 5000) scale = 100.0;
        if (!str.IsEncryptedFormat && Math.Abs(x) > 1e6) scale = 1.0;

        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        double ext = 12.0 * scale;
        double th = 3.0 * scale;
        AddLine(x, y, x + ext * 0.4, y + ext * 0.4, color, layerIdx, 0.2f, CadLineStyle.Solid, entityId, ref bounds);
        AddLine(x + ext * 0.4, y + ext * 0.4, x + ext * 1.6, y + ext * 0.4, color, layerIdx, 0.2f, CadLineStyle.Solid, entityId, ref bounds);
        AddText(x + ext * 0.5, y + ext * 0.4 + th * 0.6, $"X={y:F3}", th, 0f, 0, 0, color, layerIdx, entityId, ref bounds);
        AddText(x + ext * 0.5, y + ext * 0.4 - th * 1.1, $"Y={x:F3}", th, 0f, 0, 0, color, layerIdx, entityId, ref bounds);

        var meta = CreateMetadata(ue, entityId, "TCH_COORD", "天正坐标标注", layerIdx, bounds);
        meta.Properties["坐标"] = $"X={y:F3}, Y={x:F3}";
        _scene.Entities[entityId] = meta;
        return true;
    }

    private bool DecodeAndEmitRect(UnknownEntity ue)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        if (str.IsEncryptedFormat || raw.ObjectBitLength < 340) return false;

        // Verified T8/AC1018 binary TCH_RECT (@112: 3BD origin, BD angleRad, BD width, BD height)
        var rd = raw.CreateReader();
        rd.SetObjectPositionInBits(raw.ObjectStartBit + 112);
        double ox = rd.ReadBitDouble();
        double oy = rd.ReadBitDouble();
        double oz = rd.ReadBitDouble();
        double ang = rd.ReadBitDouble();
        double w = rd.ReadBitDouble();
        double h = rd.ReadBitDouble();
        if (!IsSaneCoord(ox, oy) || Math.Abs(oz) > 1e6 || !double.IsFinite(ang) || Math.Abs(ang) > 20 ||
            !double.IsFinite(w) || !double.IsFinite(h) || w < 10 || w > 100000 || h < 10 || h > 100000)
            return false;

        double cos = Math.Cos(ang), sin = Math.Sin(ang);
        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;
        EmitLocalRect(ox, oy, cos, sin, 0, 0, w, h, color, layerIdx, 0.2f, entityId, ref bounds);

        var meta = CreateMetadata(ue, entityId, "TCH_RECT", "天正矩形", layerIdx, bounds);
        meta.Properties["宽 × 高"] = $"{w:F0} × {h:F0} mm";
        _scene.Entities[entityId] = meta;
        return true;
    }

    private static bool TryVerifyBinaryOpeningAt(RawDwgEntityData raw, long bitOffset)
    {
        if (bitOffset < 32 || bitOffset + 340 > raw.ObjectBitLength) return false;
        try
        {
            var rd = raw.CreateReader();
            rd.SetObjectPositionInBits(raw.ObjectStartBit + bitOffset);
            double cx = rd.ReadBitDouble();
            double cy = rd.ReadBitDouble();
            double cz = rd.ReadBitDouble();
            double w = rd.ReadBitDouble();
            double sill = rd.ReadBitDouble();
            double h = rd.ReadBitDouble();
            double ang = rd.ReadBitDouble();

            return double.IsFinite(cx) && double.IsFinite(cy) && double.IsFinite(cz) &&
                   (Math.Abs(cx) > 1.0 || Math.Abs(cy) > 1.0) &&
                   Math.Abs(cx) < 1e8 && Math.Abs(cy) < 1e8 && Math.Abs(cz) < 1e6 &&
                   double.IsFinite(w) && w >= 150.0 && w <= 25000.0 &&
                   double.IsFinite(sill) && Math.Abs(sill) <= 10000.0 &&
                   double.IsFinite(h) && h >= 200.0 && h <= 15000.0 &&
                   double.IsFinite(ang) && Math.Abs(ang) <= 20.0;
        }
        catch
        {
            return false;
        }
    }

    private static string CleanTArchText(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        // Convert TArch superscript/subscript codes like m^U2^U -> m²
        return s.Replace("^U2^U", "²")
                .Replace("^U3^U", "³")
                .Replace("^U", "")
                .Replace("^D", "");
    }

    private bool DecodeAndEmitGenericLabeled(UnknownEntity ue, string dxfName)
    {
        var raw = ue.RawDwgData!;
        var str = TArchStringCipher.Parse(raw);
        if (!TryExtractFirstPoint(raw, out double x, out double y))
            return false;

        string? label = str.PayloadValues
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s) && !s.StartsWith("{") && !s.StartsWith("TDBX") && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _));
        if (string.IsNullOrWhiteSpace(label)) return false;

        double scale = str.GetHeaderDouble(0, 100.0);
        if (scale <= 1) scale = 100.0;
        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        string clean = CadTextFormatter.DecodeCadText(label, isMText: true);
        AddText(x, y, clean, 3.5 * scale, 0f, 1, 1, color, layerIdx, entityId, ref bounds);

        var meta = CreateMetadata(ue, entityId, dxfName, $"天正对象 ({dxfName})", layerIdx, bounds);
        meta.Properties["标注"] = clean;
        _scene.Entities[entityId] = meta;
        return true;
    }

    private bool DecodeAndEmitFallback(UnknownEntity ue, string dxfName, CadLoadReport report)
    {
        var raw = ue.RawDwgData!;
        int layerIdx = _resolveLayer(ue);
        CadColor color = _resolveColor(ue, layerIdx);
        int entityId = _nextEntityId();
        var bounds = CadBounds.Empty;

        // 1. Try real AcDbProxyGraphic vector stream if non-trivial (> 160 bytes)
        if (raw.ProxyGraphics != null && raw.ProxyGraphics.Length > 160)
        {
            int count = ProxyGraphicsDecoder.Decode(raw.ProxyGraphics, _scene, layerIdx, color, 0.25f, entityId, ref bounds);
            if (count > 0)
            {
                report.ProxyGraphicsDecodedCount++;
                var meta = CreateMetadata(ue, entityId, dxfName, $"代理图形 ({dxfName})", layerIdx, bounds);
                meta.Properties["解码方式"] = "AcDbProxyGraphic 矢量流";
                _scene.Entities[entityId] = meta;
                return true;
            }
        }

        // 2. Try generic 130-bit polyline contour (works for balcony, apron, room boundary, vertical slab)
        long loopStart = FindPolylineVertexLoopStart(raw, out int vCount);
        if (loopStart >= 0 && vCount >= 3)
        {
            var rd = raw.CreateReader();
            var px = new List<double>();
            var py = new List<double>();
            var pb = new List<double>();
            long p = raw.ObjectStartBit + loopStart;
            for (int i = 0; i < vCount && p + 128 <= raw.ObjectEndBit; i++)
            {
                rd.SetObjectPositionInBits(p);
                px.Add(rd.ReadRawDouble());
                py.Add(rd.ReadRawDouble());
                double b = rd.ObjectBitsRemaining >= 2 ? rd.ReadBitDouble() : 0;
                pb.Add(double.IsFinite(b) ? b : 0);
                p = rd.ObjectPositionInBits;
            }
            ExpandBulgePolygon(px, py, pb, true, out double[] xs, out double[] ys);
            for (int i = 0; i < xs.Length; i++) bounds.Expand(xs[i], ys[i]);
            _scene.Polylines.Add(new CadPolylineItem
            {
                Xs = xs, Ys = ys, IsClosed = true, IsFilled = false,
                StrokeColor = color, LayerIndex = layerIdx, LineWeight = 0.22f,
                EntityId = entityId, Bounds = bounds
            });
            var meta = CreateMetadata(ue, entityId, dxfName, $"天正轮廓 ({dxfName})", layerIdx, bounds);
            _scene.Entities[entityId] = meta;
            return true;
        }

        return false;
    }

    #endregion

    #region Geometry & Bit Helpers

    private CadEntityMetadata CreateMetadata(UnknownEntity ue, int entityId, string type, string displayName, int layerIdx, CadBounds bounds)
    {
        return new CadEntityMetadata
        {
            EntityId = entityId,
            HandleHex = $"0x{ue.Handle:X}",
            EntityType = type,
            DisplayName = displayName,
            LayerName = _sceneDoc.Layers[layerIdx].Name,
            LayerIndex = layerIdx,
            IsTArchNative = true,
            Bounds = bounds
        };
    }

    private void AddLine(double x1, double y1, double x2, double y2, CadColor color, int layerIdx, float lw, CadLineStyle style, int entityId, ref CadBounds bounds)
    {
        _scene.Lines.Add(new CadLineItem
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Color = color, LayerIndex = layerIdx, LineWeight = lw, LineStyle = style, EntityId = entityId
        });
        bounds.Expand(x1, y1);
        bounds.Expand(x2, y2);
    }

    private void EmitLocalLine(double ox, double oy, double cos, double sin, double lx1, double ly1, double lx2, double ly2, CadColor color, int layerIdx, float lw, int entityId, ref CadBounds bounds)
    {
        double wx1 = ox + lx1 * cos - ly1 * sin;
        double wy1 = oy + lx1 * sin + ly1 * cos;
        double wx2 = ox + lx2 * cos - ly2 * sin;
        double wy2 = oy + lx2 * sin + ly2 * cos;
        AddLine(wx1, wy1, wx2, wy2, color, layerIdx, lw, CadLineStyle.Solid, entityId, ref bounds);
    }

    private void EmitLocalRect(double ox, double oy, double cos, double sin, double xMin, double yMin, double xMax, double yMax, CadColor color, int layerIdx, float lw, int entityId, ref CadBounds bounds)
    {
        EmitLocalLine(ox, oy, cos, sin, xMin, yMin, xMax, yMin, color, layerIdx, lw, entityId, ref bounds);
        EmitLocalLine(ox, oy, cos, sin, xMax, yMin, xMax, yMax, color, layerIdx, lw, entityId, ref bounds);
        EmitLocalLine(ox, oy, cos, sin, xMax, yMax, xMin, yMax, color, layerIdx, lw, entityId, ref bounds);
        EmitLocalLine(ox, oy, cos, sin, xMin, yMax, xMin, yMin, color, layerIdx, lw, entityId, ref bounds);
    }

    private void AddText(double x, double y, string text, double height, float rotDeg, byte hAlign, byte vAlign, CadColor color, int layerIdx, int entityId, ref CadBounds bounds)
    {
        double estW = Math.Max(height, text.Length * height * 0.7);
        var tb = CadBounds.Empty;
        tb.Expand(x - estW * 0.5, y - height);
        tb.Expand(x + estW * 0.5, y + height);
        _scene.Texts.Add(new CadTextItem
        {
            X = x, Y = y, Text = text, Height = height, RotationDeg = rotDeg,
            HAlign = hAlign, VAlign = vAlign, WidthFactor = 0.8f,
            Color = color, LayerIndex = layerIdx, EntityId = entityId, Bounds = tb
        });
        bounds.Expand(tb);
    }

    private static List<(double A, double B)> SubtractIntervals(double start, double end, List<(double A, double B)> cuts)
    {
        var result = new List<(double, double)>();
        double cur = start;
        foreach (var (a, b) in cuts)
        {
            if (b <= cur) continue;
            if (a >= end) break;
            if (a > cur) result.Add((cur, Math.Min(a, end)));
            cur = Math.Max(cur, b);
        }
        if (cur < end) result.Add((cur, end));
        return result;
    }

    public static void ExpandBulgePolygon(List<double> px, List<double> py, List<double> bulges, bool closed, out double[] xs, out double[] ys)
    {
        var ox = new List<double>(px.Count * 2);
        var oy = new List<double>(py.Count * 2);
        int n = px.Count;
        int segCount = closed ? n : n - 1;
        for (int i = 0; i < segCount; i++)
        {
            double x1 = px[i], y1 = py[i];
            double x2 = px[(i + 1) % n], y2 = py[(i + 1) % n];
            double b = i < bulges.Count ? bulges[i] : 0;
            ox.Add(x1); oy.Add(y1);

            if (Math.Abs(b) > 1e-4 && Math.Abs(b) < 100)
            {
                double chord = double.Hypot(x2 - x1, y2 - y1);
                if (chord > 1e-3)
                {
                    double theta = 4.0 * Math.Atan(b);
                    double radius = Math.Abs(chord / (2.0 * Math.Sin(theta * 0.5)));
                    double mx = (x1 + x2) * 0.5, my = (y1 + y2) * 0.5;
                    double ux = (x2 - x1) / chord, uy = (y2 - y1) / chord;
                    double nx = -uy, ny = ux;
                    double sagDist = radius * Math.Cos(theta * 0.5) * (b > 0 ? 1 : -1);
                    double cx = mx + nx * sagDist, cy = my + ny * sagDist;
                    double a1 = Math.Atan2(y1 - cy, x1 - cx);
                    int steps = Math.Clamp((int)Math.Ceiling(Math.Abs(theta) * 32 / Math.PI), 6, 64);
                    for (int s = 1; s < steps; s++)
                    {
                        double ang = a1 + theta * s / steps;
                        ox.Add(cx + radius * Math.Cos(ang));
                        oy.Add(cy + radius * Math.Sin(ang));
                    }
                }
            }
        }
        if (!closed && n > 0) { ox.Add(px[^1]); oy.Add(py[^1]); }
        xs = ox.ToArray();
        ys = oy.ToArray();
    }

    /// <summary>
    /// Tail-anchored reader for a single T20 encrypted 3BD point (Y, Z, X) whose end aligns with ObjectEndBit - trailingBits.
    /// Tests Z!=0 (198b) BEFORE Z=0 (134b) so a non-zero Z is never misread as Y=0!
    /// </summary>
    private static bool TryReadTail3BD(RawDwgEntityData raw, out double x, out double y, int trailingBits = 0, long preferredStartBit = -1)
    {
        x = y = 0;
        long targetEnd = raw.ObjectEndBit - trailingBits;
        if (targetEnd <= raw.ObjectStartBit + 130) return false;
        var rd = raw.CreateReader();

        // Check larger 3BD span (198b for Z!=0) BEFORE 134b (Z=0) to avoid landing inside a non-zero Z!
        var candStarts = new List<long>(6);
        if (preferredStartBit >= 0 && raw.ObjectStartBit + preferredStartBit < targetEnd)
            candStarts.Add(raw.ObjectStartBit + preferredStartBit);
        long s198 = targetEnd - 198;
        long s134 = targetEnd - 134;
        if (s198 >= raw.ObjectStartBit + 16 && !candStarts.Contains(s198)) candStarts.Add(s198);
        if (s134 >= raw.ObjectStartBit + 16 && !candStarts.Contains(s134)) candStarts.Add(s134);

        // Pass 1: strict non-zero X & Y landing exactly at targetEnd
        foreach (long start in candStarts)
        {
            try
            {
                rd.SetObjectPositionInBits(start);
                double vy = rd.ReadBitDouble();
                double vz = rd.ReadBitDouble();
                double vx = rd.ReadBitDouble();
                if (rd.ObjectPositionInBits == targetEnd &&
                    IsSaneCoord(vx, vy) && Math.Abs(vz) < 1e6 &&
                    Math.Abs(vx) > 0.01 && Math.Abs(vy) > 0.01)
                {
                    x = vx; y = vy;
                    return true;
                }
            }
            catch { }
        }

        // Pass 2: allow X==0 or Y==0 if exact targetEnd match
        foreach (long start in candStarts)
        {
            try
            {
                rd.SetObjectPositionInBits(start);
                double vy = rd.ReadBitDouble();
                double vz = rd.ReadBitDouble();
                double vx = rd.ReadBitDouble();
                if (rd.ObjectPositionInBits == targetEnd &&
                    IsSaneCoord(vx, vy) && Math.Abs(vz) < 1e6 &&
                    (Math.Abs(vx) > 0.01 || Math.Abs(vy) > 0.01))
                {
                    x = vx; y = vy;
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    /// <summary>
    /// Tail-anchored reader for two consecutive T20 encrypted 3BD points (Y1,Z1,X1, Y2,Z2,X2) ending at ObjectEndBit - trailingBits.
    /// Tests Z!=0 spans (396b, 332b) BEFORE Z=0 (268b) so non-zero Z is never misread as Y1=0!
    /// </summary>
    private static bool TryReadTailTwo3BD(
        RawDwgEntityData raw,
        out double x1, out double y1, out double x2, out double y2,
        int trailingBits = 0, long preferredStartBit = -1)
    {
        x1 = y1 = x2 = y2 = 0;
        long targetEnd = raw.ObjectEndBit - trailingBits;
        if (targetEnd <= raw.ObjectStartBit + 200) return false;
        var rd = raw.CreateReader();

        var candStarts = new List<long>(8);
        if (preferredStartBit >= 0 && raw.ObjectStartBit + preferredStartBit < targetEnd)
            candStarts.Add(raw.ObjectStartBit + preferredStartBit);
        foreach (int span in new[] { 396, 332, 268, 204 })
        {
            long s = targetEnd - span;
            if (s >= raw.ObjectStartBit + 16 && !candStarts.Contains(s))
                candStarts.Add(s);
        }

        // Pass 1: exact targetEnd match with all 4 coordinates non-zero and reasonable segment length (< 500m)
        foreach (long start in candStarts)
        {
            try
            {
                rd.SetObjectPositionInBits(start);
                double vy1 = rd.ReadBitDouble();
                double vz1 = rd.ReadBitDouble();
                double vx1 = rd.ReadBitDouble();
                double vy2 = rd.ReadBitDouble();
                double vz2 = rd.ReadBitDouble();
                double vx2 = rd.ReadBitDouble();
                if (rd.ObjectPositionInBits == targetEnd &&
                    IsSaneCoord(vx1, vy1) && IsSaneCoord(vx2, vy2) &&
                    Math.Abs(vz1) < 1e6 && Math.Abs(vz2) < 1e6 &&
                    Math.Abs(vx1) > 0.01 && Math.Abs(vy1) > 0.01 && Math.Abs(vx2) > 0.01 && Math.Abs(vy2) > 0.01 &&
                    double.Hypot(vx2 - vx1, vy2 - vy1) < 500000.0)
                {
                    x1 = vx1; y1 = vy1; x2 = vx2; y2 = vy2;
                    return true;
                }
            }
            catch { }
        }

        // Pass 2: exact targetEnd match allowing zero coordinate
        foreach (long start in candStarts)
        {
            try
            {
                rd.SetObjectPositionInBits(start);
                double vy1 = rd.ReadBitDouble();
                double vz1 = rd.ReadBitDouble();
                double vx1 = rd.ReadBitDouble();
                double vy2 = rd.ReadBitDouble();
                double vz2 = rd.ReadBitDouble();
                double vx2 = rd.ReadBitDouble();
                if (rd.ObjectPositionInBits == targetEnd &&
                    IsSaneCoord(vx1, vy1) && IsSaneCoord(vx2, vy2) &&
                    Math.Abs(vz1) < 1e6 && Math.Abs(vz2) < 1e6 &&
                    double.Hypot(vx2 - vx1, vy2 - vy1) < 500000.0)
                {
                    x1 = vx1; y1 = vy1; x2 = vx2; y2 = vy2;
                    return true;
                }
            }
            catch { }
        }

        // Pass 3: scan variable trailing bits (e.g. extra flags in older V2/Xianhai walls up to 790b)
        if (preferredStartBit >= 0 && raw.ObjectStartBit + preferredStartBit + 200 <= raw.ObjectEndBit)
        {
            try
            {
                rd.SetObjectPositionInBits(raw.ObjectStartBit + preferredStartBit);
                double vy1 = rd.ReadBitDouble();
                double vz1 = rd.ReadBitDouble();
                double vx1 = rd.ReadBitDouble();
                double vy2 = rd.ReadBitDouble();
                double vz2 = rd.ReadBitDouble();
                double vx2 = rd.ReadBitDouble();
                if (IsSaneCoord(vx1, vy1) && IsSaneCoord(vx2, vy2) &&
                    Math.Abs(vz1) < 1e6 && Math.Abs(vz2) < 1e6 &&
                    double.Hypot(vx2 - vx1, vy2 - vy1) < 500000.0)
                {
                    x1 = vx1; y1 = vy1; x2 = vx2; y2 = vy2;
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    private static bool TryExtractFirstPoint(RawDwgEntityData raw, out double x, out double y)
    {
        x = y = 0;
        var rd = raw.CreateReader();
        for (long off = 24; off + 134 <= raw.ObjectBitLength; off++)
        {
            rd.SetObjectPositionInBits(raw.ObjectStartBit + off);
            if (rd.Read2Bits() != 0) continue;
            double v1 = rd.ReadRawDouble();
            if (!IsReasonableWorldValue(v1)) continue;
            double vz = rd.ReadBitDouble();
            if (Math.Abs(vz) > 1e6) continue;
            double v2 = rd.ReadBitDouble();
            if (!IsReasonableWorldValue(v2)) continue;
            // TArch swaps (Y, Z, X)
            y = v1; x = v2;
            return true;
        }
        return false;
    }

    private static long FindPolylineVertexLoopStart(RawDwgEntityData raw, out int vertexCount, double maxEdgeLen = 100000.0, bool preferTail = false)
    {
        vertexCount = 0;
        long bestOff = -1;
        int bestCount = 0;
        long bestTailDist = long.MaxValue;
        var rd = raw.CreateReader();
        for (long off = 48; off + 390 <= raw.ObjectBitLength; off++)
        {
            try
            {
                rd.SetObjectPositionInBits(raw.ObjectStartBit + off);
                if (rd.ObjectBitsRemaining < 194) break;
                double x0 = rd.ReadRawDouble(), y0 = rd.ReadRawDouble();
                if (!IsSaneCoord(x0, y0) || (Math.Abs(x0) < 1 && Math.Abs(y0) < 1)) continue;
                double b0 = rd.ReadBitDouble();
                if (!double.IsFinite(b0) || Math.Abs(b0) > 10) continue;

                int n = 1;
                double prevX = x0, prevY = y0;
                while (rd.ObjectBitsRemaining >= 194 && n < 64)
                {
                    double vx = rd.ReadRawDouble(), vy = rd.ReadRawDouble();
                    double bv = rd.ReadBitDouble();
                    double d = double.Hypot(vx - prevX, vy - prevY);
                    if (!IsSaneCoord(vx, vy) || d < 1 || d > maxEdgeLen || !double.IsFinite(bv) || Math.Abs(bv) > 10)
                        break;
                    n++;
                    prevX = vx; prevY = vy;
                }
                if (n >= 3)
                {
                    if (!preferTail)
                    {
                        vertexCount = n;
                        return off;
                    }
                    long tailDist = Math.Abs(raw.ObjectEndBit - rd.ObjectPositionInBits);
                    if (n > bestCount || (n == bestCount && tailDist < bestTailDist))
                    {
                        bestCount = n;
                        bestOff = off;
                        bestTailDist = tailDist;
                    }
                }
            }
            catch
            {
                // BitDouble prefix '00' may require 66 bits near stream end; safely skip
            }
        }
        vertexCount = bestCount;
        return bestOff;
    }

    private static bool IsSaneCoord(double x, double y) =>
        double.IsFinite(x) && double.IsFinite(y) && Math.Abs(x) < 1e12 && Math.Abs(y) < 1e12;

    private static bool IsReasonableWorldValue(double v) =>
        double.IsFinite(v) && Math.Abs(v) >= 1.0 && Math.Abs(v) < 1e12;

    private static double NormalizeReadableAngleDeg(double deg)
    {
        deg %= 360.0;
        if (deg < 0) deg += 360.0;
        if (deg > 90.0 && deg <= 270.0) deg -= 180.0;
        return deg;
    }

    private static byte[] ShiftBytes(byte[] src, int bitShift)
    {
        if (bitShift == 0) return src;
        var dst = new byte[src.Length - 1];
        for (int i = 0; i < dst.Length; i++)
            dst[i] = (byte)((src[i] << bitShift) | (src[i + 1] >> (8 - bitShift)));
        return dst;
    }

    private static int FindRepeatingByte(byte[] data, byte target, int minRun)
    {
        int run = 0;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] == target)
            {
                if (++run >= minRun) return i - minRun + 1;
            }
            else run = 0;
        }
        return -1;
    }

    #endregion
}
