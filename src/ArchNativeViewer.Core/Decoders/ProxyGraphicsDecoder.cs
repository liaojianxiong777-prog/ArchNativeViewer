using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ArchNativeViewer.Core.Models;

namespace ArchNativeViewer.Core.Decoders;

/// <summary>
/// Native binary decoder for AutoCAD AcDbProxyGraphic metafile streams (DWG/DXF group 310).
/// Extracts vector primitives (polylines, polygons, circles, arcs, shells, text, transforms)
/// when an entity contains real proxy graphics.
/// </summary>
public static class ProxyGraphicsDecoder
{
    public static int Decode(
        byte[]? data,
        CadLayoutScene scene,
        int layerIndex,
        CadColor defaultColor,
        float lineWeight,
        int entityId,
        ref CadBounds entityBounds)
    {
        if (data == null || data.Length < 12) return 0;

        int added = 0;
        var transformStack = new Stack<double[]>();
        transformStack.Push(IdentityMatrix());
        CadColor currentColor = defaultColor;

        using var ms = new MemoryStream(data, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        try
        {
            int totalLength = br.ReadInt32();
            int itemCount = br.ReadInt32();
            if (itemCount <= 0 || itemCount > 500000) return 0;

            for (int i = 0; i < itemCount && ms.Position + 8 <= ms.Length; i++)
            {
                long itemStart = ms.Position;
                int itemLen = br.ReadInt32();
                int itemType = br.ReadInt32();
                if (itemLen < 8 || itemStart + itemLen > ms.Length)
                    break;

                long nextPos = itemStart + itemLen;
                double[] mat = transformStack.Peek();

                switch (itemType)
                {
                    case 1: // Extents
                        break;

                    case 2: // Circle (center 3D, radius, normal 3D)
                    {
                        if (ms.Position + 56 <= nextPos)
                        {
                            double cx = br.ReadDouble(), cy = br.ReadDouble(), cz = br.ReadDouble();
                            double r = br.ReadDouble();
                            TransformPoint(mat, cx, cy, cz, out double tx, out double ty);
                            if (r > 0 && r < 1e7)
                            {
                                scene.Arcs.Add(new CadArcItem
                                {
                                    Cx = tx, Cy = ty, Radius = r,
                                    StartAngleDeg = 0, SweepAngleDeg = 360, IsFullCircle = true,
                                    Color = currentColor, LayerIndex = layerIndex, LineWeight = lineWeight,
                                    EntityId = entityId
                                });
                                entityBounds.Expand(tx - r, ty - r);
                                entityBounds.Expand(tx + r, ty + r);
                                added++;
                            }
                        }
                        break;
                    }

                    case 3: // Circle3Pt (p1, p2, p3)
                    {
                        if (ms.Position + 72 <= nextPos)
                        {
                            double x1 = br.ReadDouble(), y1 = br.ReadDouble(), z1 = br.ReadDouble();
                            double x2 = br.ReadDouble(), y2 = br.ReadDouble(), z2 = br.ReadDouble();
                            double x3 = br.ReadDouble(), y3 = br.ReadDouble(), z3 = br.ReadDouble();
                            TransformPoint(mat, x1, y1, z1, out double p1x, out double p1y);
                            TransformPoint(mat, x2, y2, z2, out double p2x, out double p2y);
                            TransformPoint(mat, x3, y3, z3, out double p3x, out double p3y);
                            if (TryCircleFrom3Pts(p1x, p1y, p2x, p2y, p3x, p3y, out double cx, out double cy, out double r) && r > 0 && r < 1e9)
                            {
                                scene.Arcs.Add(new CadArcItem
                                {
                                    Cx = cx, Cy = cy, Radius = r,
                                    StartAngleDeg = 0, SweepAngleDeg = 360, IsFullCircle = true,
                                    Color = currentColor, LayerIndex = layerIndex, LineWeight = lineWeight,
                                    EntityId = entityId
                                });
                                entityBounds.Expand(cx - r, cy - r);
                                entityBounds.Expand(cx + r, cy + r);
                                added++;
                            }
                        }
                        break;
                    }

                    case 4: // CircularArc (center 3D, radius, normal 3D, startVec 3D, sweepAngle, arcType)
                    {
                        if (ms.Position + 88 <= nextPos)
                        {
                            double cx = br.ReadDouble(), cy = br.ReadDouble(), cz = br.ReadDouble();
                            double r = br.ReadDouble();
                            double nx = br.ReadDouble(), ny = br.ReadDouble(), nz = br.ReadDouble();
                            double sx = br.ReadDouble(), sy = br.ReadDouble(), sz = br.ReadDouble();
                            double sweepRad = br.ReadDouble();
                            TransformPoint(mat, cx, cy, cz, out double tx, out double ty);
                            double startDeg = Math.Atan2(sy, sx) * 180.0 / Math.PI;
                            double sweepDeg = sweepRad * 180.0 / Math.PI;
                            if (nz < 0) sweepDeg = -sweepDeg;
                            if (r > 0 && r < 1e9)
                            {
                                scene.Arcs.Add(new CadArcItem
                                {
                                    Cx = tx, Cy = ty, Radius = r,
                                    StartAngleDeg = (float)startDeg,
                                    SweepAngleDeg = (float)sweepDeg,
                                    IsFullCircle = Math.Abs(sweepDeg) >= 359.9,
                                    Color = currentColor, LayerIndex = layerIndex, LineWeight = lineWeight,
                                    EntityId = entityId
                                });
                                entityBounds.Expand(tx - r, ty - r);
                                entityBounds.Expand(tx + r, ty + r);
                                added++;
                            }
                        }
                        break;
                    }

                    case 5: // CircularArc3Pt (p1, p2, p3, arcType)
                    {
                        if (ms.Position + 72 <= nextPos)
                        {
                            double x1 = br.ReadDouble(), y1 = br.ReadDouble(), z1 = br.ReadDouble();
                            double x2 = br.ReadDouble(), y2 = br.ReadDouble(), z2 = br.ReadDouble();
                            double x3 = br.ReadDouble(), y3 = br.ReadDouble(), z3 = br.ReadDouble();
                            TransformPoint(mat, x1, y1, z1, out double p1x, out double p1y);
                            TransformPoint(mat, x2, y2, z2, out double p2x, out double p2y);
                            TransformPoint(mat, x3, y3, z3, out double p3x, out double p3y);
                            if (TryCircleFrom3Pts(p1x, p1y, p2x, p2y, p3x, p3y, out double cx, out double cy, out double r) && r > 0 && r < 1e9)
                            {
                                double a1 = Math.Atan2(p1y - cy, p1x - cx) * 180.0 / Math.PI;
                                double a2 = Math.Atan2(p2y - cy, p2x - cx) * 180.0 / Math.PI;
                                double a3 = Math.Atan2(p3y - cy, p3x - cx) * 180.0 / Math.PI;
                                double ccw12 = ((a2 - a1) % 360 + 360) % 360;
                                double ccw13 = ((a3 - a1) % 360 + 360) % 360;
                                double sweep = ccw12 <= ccw13 ? ccw13 : -(360.0 - ccw13);
                                scene.Arcs.Add(new CadArcItem
                                {
                                    Cx = cx, Cy = cy, Radius = r,
                                    StartAngleDeg = (float)a1, SweepAngleDeg = (float)sweep, IsFullCircle = false,
                                    Color = currentColor, LayerIndex = layerIndex, LineWeight = lineWeight,
                                    EntityId = entityId
                                });
                                entityBounds.Expand(cx - r, cy - r);
                                entityBounds.Expand(cx + r, cy + r);
                                added++;
                            }
                        }
                        break;
                    }

                    case 6: // Polyline
                    case 7: // Polygon
                    case 31: // PolylineWithNormal
                    case 32: // Polyline3d
                    {
                        if (ms.Position + 4 <= nextPos)
                        {
                            int nPts = br.ReadInt32();
                            if (nPts >= 2 && nPts <= 100000 && ms.Position + (long)nPts * 24 <= nextPos)
                            {
                                var xs = new double[nPts];
                                var ys = new double[nPts];
                                var pb = CadBounds.Empty;
                                for (int k = 0; k < nPts; k++)
                                {
                                    double px = br.ReadDouble(), py = br.ReadDouble(), pz = br.ReadDouble();
                                    TransformPoint(mat, px, py, pz, out xs[k], out ys[k]);
                                    pb.Expand(xs[k], ys[k]);
                                }
                                bool closed = itemType == 7;
                                scene.Polylines.Add(new CadPolylineItem
                                {
                                    Xs = xs, Ys = ys, IsClosed = closed, IsFilled = closed,
                                    StrokeColor = currentColor, FillColor = currentColor, FillAlpha = 45,
                                    LayerIndex = layerIndex, LineWeight = lineWeight,
                                    EntityId = entityId, Bounds = pb
                                });
                                entityBounds.Expand(pb);
                                added++;
                            }
                        }
                        break;
                    }

                    case 10: // Text (pos 3D, normal 3D, dir 3D, height, widthFactor, oblique, msg)
                    {
                        if (ms.Position + 96 <= nextPos)
                        {
                            double px = br.ReadDouble(), py = br.ReadDouble(), pz = br.ReadDouble();
                            br.ReadDouble(); br.ReadDouble(); br.ReadDouble(); // normal
                            double dx = br.ReadDouble(), dy = br.ReadDouble(), dz = br.ReadDouble();
                            double height = br.ReadDouble();
                            double widthFactor = br.ReadDouble();
                            double oblique = br.ReadDouble();
                            int rem = (int)(nextPos - ms.Position);
                            if (rem > 0 && rem < 65536)
                            {
                                string txt = ReadProxyTextString(br.ReadBytes(rem));
                                txt = CadTextFormatter.DecodeCadText(txt, isMText: true);
                                if (!string.IsNullOrWhiteSpace(txt) && double.IsFinite(height) && height > 0.1 && height < 1e6)
                                {
                                    TransformPoint(mat, px, py, pz, out double wx, out double wy);
                                    double rotDeg = Math.Atan2(dy, dx) * 180.0 / Math.PI;
                                    double estW = Math.Max(height, txt.Length * height * 0.7);
                                    var tb = CadBounds.Empty;
                                    tb.Expand(wx - estW * 0.5, wy - height);
                                    tb.Expand(wx + estW * 0.5, wy + height);
                                    scene.Texts.Add(new CadTextItem
                                    {
                                        X = wx, Y = wy, Text = txt, Height = height, RotationDeg = (float)rotDeg,
                                        HAlign = 0, VAlign = 0, WidthFactor = (float)Math.Clamp(widthFactor > 0 ? widthFactor : 0.8, 0.4, 2.0),
                                        Color = currentColor, LayerIndex = layerIndex, EntityId = entityId, Bounds = tb
                                    });
                                    entityBounds.Expand(tb);
                                    added++;
                                }
                            }
                        }
                        break;
                    }

                    case 11: // Text2 (pos 3D, normal 3D, dir 3D, msgLen, msg, raw, textStyle...)
                    {
                        if (ms.Position + 80 <= nextPos)
                        {
                            double px = br.ReadDouble(), py = br.ReadDouble(), pz = br.ReadDouble();
                            br.ReadDouble(); br.ReadDouble(); br.ReadDouble(); // normal
                            double dx = br.ReadDouble(), dy = br.ReadDouble(), dz = br.ReadDouble();
                            int rem = (int)(nextPos - ms.Position);
                            if (rem >= 8 && rem < 65536)
                            {
                                byte[] tail = br.ReadBytes(rem);
                                if (TryParseProxyText2(tail, out string txt, out double height))
                                {
                                    txt = CadTextFormatter.DecodeCadText(txt, isMText: true);
                                    if (!string.IsNullOrWhiteSpace(txt))
                                    {
                                        TransformPoint(mat, px, py, pz, out double wx, out double wy);
                                        double rotDeg = Math.Atan2(dy, dx) * 180.0 / Math.PI;
                                        double h = (double.IsFinite(height) && height > 0.1 && height < 1e6) ? height : 300.0;
                                        double estW = Math.Max(h, txt.Length * h * 0.7);
                                        var tb = CadBounds.Empty;
                                        tb.Expand(wx - estW * 0.5, wy - h);
                                        tb.Expand(wx + estW * 0.5, wy + h);
                                        scene.Texts.Add(new CadTextItem
                                        {
                                            X = wx, Y = wy, Text = txt, Height = h, RotationDeg = (float)rotDeg,
                                            HAlign = 0, VAlign = 0, WidthFactor = 0.8f,
                                            Color = currentColor, LayerIndex = layerIndex, EntityId = entityId, Bounds = tb
                                        });
                                        entityBounds.Expand(tb);
                                        added++;
                                    }
                                }
                            }
                        }
                        break;
                    }

                    case 9: // Shell (vertices + face list)
                    {
                        if (ms.Position + 4 <= nextPos)
                        {
                            int nVerts = br.ReadInt32();
                            if (nVerts >= 3 && nVerts <= 50000 && ms.Position + (long)nVerts * 24 + 4 <= nextPos)
                            {
                                var vx = new double[nVerts];
                                var vy = new double[nVerts];
                                for (int k = 0; k < nVerts; k++)
                                {
                                    double px = br.ReadDouble(), py = br.ReadDouble(), pz = br.ReadDouble();
                                    TransformPoint(mat, px, py, pz, out vx[k], out vy[k]);
                                }
                                int faceListLen = br.ReadInt32();
                                if (faceListLen > 0 && faceListLen <= 200000 && ms.Position + (long)faceListLen * 4 <= nextPos)
                                {
                                    var fl = new int[faceListLen];
                                    for (int k = 0; k < faceListLen; k++) fl[k] = br.ReadInt32();
                                    int idx = 0;
                                    while (idx < faceListLen)
                                    {
                                        int fCount = Math.Abs(fl[idx++]);
                                        if (fCount < 2 || idx + fCount > faceListLen) break;
                                        for (int k = 0; k < fCount; k++)
                                        {
                                            int a = fl[idx + k];
                                            int b = fl[idx + (k + 1) % fCount];
                                            if (a >= 0 && a < nVerts && b >= 0 && b < nVerts)
                                            {
                                                scene.Lines.Add(new CadLineItem
                                                {
                                                    X1 = vx[a], Y1 = vy[a], X2 = vx[b], Y2 = vy[b],
                                                    Color = currentColor, LayerIndex = layerIndex, LineWeight = lineWeight,
                                                    EntityId = entityId
                                                });
                                                entityBounds.Expand(vx[a], vy[a]);
                                                entityBounds.Expand(vx[b], vy[b]);
                                                added++;
                                            }
                                        }
                                        idx += fCount;
                                    }
                                }
                            }
                        }
                        break;
                    }

                    case 14: // SubEntityTraits
                    {
                        if (ms.Position + 4 <= nextPos)
                        {
                            int colorVal = br.ReadInt32();
                            if (colorVal > 0 && colorVal <= 255)
                                currentColor = CadColor.FromAci((short)colorVal);
                        }
                        break;
                    }

                    case 28: // PushModelTransform (vector)
                    case 29: // PushModelTransform (4x4 matrix)
                    {
                        if (itemType == 29 && ms.Position + 128 <= nextPos)
                        {
                            var m = new double[16];
                            for (int k = 0; k < 16; k++) m[k] = br.ReadDouble();
                            transformStack.Push(Multiply(mat, m));
                        }
                        break;
                    }

                    case 30: // PopModelTransform
                    {
                        if (transformStack.Count > 1)
                            transformStack.Pop();
                        break;
                    }
                }

                ms.Position = nextPos;
            }
        }
        catch
        {
            // Resilient against malformed third-party proxy streams
        }

        return added;
    }

    private static double[] IdentityMatrix() => new double[]
    {
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1
    };

    private static double[] Multiply(double[] a, double[] b)
    {
        var r = new double[16];
        for (int row = 0; row < 4; row++)
        {
            for (int col = 0; col < 4; col++)
            {
                r[row * 4 + col] =
                    a[row * 4 + 0] * b[0 * 4 + col] +
                    a[row * 4 + 1] * b[1 * 4 + col] +
                    a[row * 4 + 2] * b[2 * 4 + col] +
                    a[row * 4 + 3] * b[3 * 4 + col];
            }
        }
        return r;
    }

    private static void TransformPoint(double[] m, double x, double y, double z, out double ox, out double oy)
    {
        // AutoCAD AcGeMatrix3d is row-major with translation in column 3 (m[3], m[7], m[11])
        ox = m[0] * x + m[1] * y + m[2] * z + m[3];
        oy = m[4] * x + m[5] * y + m[6] * z + m[7];
    }

    private static bool TryCircleFrom3Pts(double x1, double y1, double x2, double y2, double x3, double y3, out double cx, out double cy, out double r)
    {
        cx = cy = r = 0;
        double d = 2.0 * (x1 * (y2 - y3) + x2 * (y3 - y1) + x3 * (y1 - y2));
        if (Math.Abs(d) < 1e-9) return false;
        double a1 = x1 * x1 + y1 * y1, a2 = x2 * x2 + y2 * y2, a3 = x3 * x3 + y3 * y3;
        cx = (a1 * (y2 - y3) + a2 * (y3 - y1) + a3 * (y1 - y2)) / d;
        cy = (a1 * (x3 - x2) + a2 * (x1 - x3) + a3 * (x2 - x1)) / d;
        r = double.Hypot(x1 - cx, y1 - cy);
        return double.IsFinite(cx) && double.IsFinite(cy) && double.IsFinite(r);
    }

    private static string ReadProxyTextString(byte[] bytes)
    {
        if (bytes.Length == 0) return "";
        // Detect UTF-16LE vs GB18030/ASCII
        int zeroOdd = 0;
        for (int i = 1; i < Math.Min(bytes.Length, 32); i += 2)
            if (bytes[i] == 0) zeroOdd++;
        if (bytes.Length >= 4 && zeroOdd >= Math.Min(bytes.Length / 4, 4))
        {
            string s = Encoding.Unicode.GetString(bytes);
            int nul = s.IndexOf('\0');
            return nul >= 0 ? s[..nul] : s;
        }
        int end = Array.IndexOf(bytes, (byte)0);
        int len = end >= 0 ? end : bytes.Length;
        return Encoding.GetEncoding("GB18030").GetString(bytes, 0, len);
    }

    private static bool TryParseProxyText2(byte[] tail, out string text, out double height)
    {
        text = "";
        height = 300.0;
        if (tail.Length < 12) return false;
        // AcGiText2 binary layout: int32 strLen, bytes[strLen] (UTF-16LE in AC1021+ or GBK), int32 rawFlag, textStyle (double textSize...)
        int charCount = BitConverter.ToInt32(tail, 0);
        int pos = 4;
        if (charCount > 0 && charCount <= 2048)
        {
            if (pos + charCount * 2 <= tail.Length && (tail[pos + 1] == 0 || tail[pos + 1] >= 0x4E))
            {
                text = Encoding.Unicode.GetString(tail, pos, charCount * 2).TrimEnd('\0');
                pos += ((charCount * 2 + 3) / 4) * 4;
            }
            else if (pos + charCount <= tail.Length)
            {
                text = Encoding.GetEncoding("GB18030").GetString(tail, pos, charCount).TrimEnd('\0');
                pos += ((charCount + 3) / 4) * 4;
            }
        }
        // Scan trailing doubles for plausible text height (1.0 .. 10000.0)
        for (int i = pos; i + 8 <= tail.Length; i += 4)
        {
            double v = BitConverter.ToDouble(tail, i);
            if (double.IsFinite(v) && v >= 2.0 && v <= 5000.0 && Math.Abs(v - Math.Round(v, 2)) < 1e-4)
            {
                height = v;
                break;
            }
        }
        return !string.IsNullOrWhiteSpace(text);
    }
}
