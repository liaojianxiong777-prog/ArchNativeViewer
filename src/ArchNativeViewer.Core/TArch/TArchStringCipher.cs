using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ACadSharp.Entities;

namespace ArchNativeViewer.Core.TArch;

/// <summary>
/// Parsed high-level view of a Tangent TArch / T20 custom object's DWG string & handle streams.
/// Supports both T20 encrypted Base-26+XOR+Salted format and legacy unencrypted binary format.
/// </summary>
public sealed class TArchParsedStrings
{
    public bool IsEncryptedFormat { get; init; }
    public bool IsReversedCipher { get; init; }
    public string HeaderGuid { get; init; } = "";
    public string PayloadGuid { get; init; } = "";
    public int CipherBase { get; init; }
    public int CipherXor { get; init; }
    public int SaltCount { get; init; }

    /// <summary>All strings (decoded where applicable, unsalted).</summary>
    public List<string> AllValues { get; } = new();

    /// <summary>Header values before TDBXDATAMAP_BLOCK_BEGIN_ (index 0 = scale, index 1 = elevation/angle, etc.).</summary>
    public List<string> HeaderValues { get; } = new();

    /// <summary>Key-value metadata inside TDBXDATAMAP_BLOCK_BEGIN_ .. TDBXDATAMAP_BLOCK_END_ (material, hatch, usage, etc.).</summary>
    public Dictionary<string, string> DataMap { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Extra plain-text tags found before DataMap (e.g. "门窗用途" -> "普通门", "标高注释在右侧").</summary>
    public List<string> HeaderTags { get; } = new();

    /// <summary>Class-specific payload values immediately after the second GUID ({B0713E6B-...} or {209943AA-...}).</summary>
    public List<string> PayloadValues { get; } = new();

    public double GetHeaderDouble(int index, double fallback = 0.0)
    {
        if (index < 0 || index >= HeaderValues.Count) return fallback;
        return double.TryParse(HeaderValues[index], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
    }

    public double GetPayloadDouble(int index, double fallback = 0.0)
    {
        if (index < 0 || index >= PayloadValues.Count) return fallback;
        return double.TryParse(PayloadValues[index], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
    }

    public int GetPayloadInt(int index, int fallback = 0)
    {
        if (index < 0 || index >= PayloadValues.Count) return fallback;
        if (int.TryParse(PayloadValues[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            return v;
        if (double.TryParse(PayloadValues[index], NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            return (int)Math.Round(d);
        return fallback;
    }

    public string GetPayloadString(int index, string fallback = "")
    {
        if (index < 0 || index >= PayloadValues.Count) return fallback;
        return PayloadValues[index] ?? fallback;
    }
}

/// <summary>
/// Self-calibrating universal decryptor for Tangent TArch T20 DWG string stream obfuscation.
/// Automatically solves (BaseOffset, XorKey) per entity for ANY GUID / T20 subversion without hardcoded key tables,
/// and strips the 3-digit salt inserted at indices 0, 1, and 3.
/// </summary>
public static class TArchStringCipher
{
    public static List<string> ReadRawStrings(RawDwgEntityData raw)
    {
        var list = new List<string>(40);
        if (raw == null || raw.TextIsEmpty || raw.TextBitLength <= 0)
            return list;

        var rd = raw.CreateReader();
        long textEndBit = raw.TextStartBit + raw.TextBitLength;
        int maxStrings = Math.Clamp((int)(raw.TextBitLength / 8), 300, 4096);
        try
        {
            while (rd.TextBitsRemaining >= 8 && list.Count < maxStrings)
            {
                long before = rd.TextPositionInBits;
                string s = rd.ReadVariableText();
                if (rd.TextPositionInBits <= before || rd.TextPositionInBits > textEndBit) break;
                list.Add(s);
            }
        }
        catch
        {
            // Expected at end of stream when padding bits remain
        }
        return list;
    }

    public static List<ulong> ReadRawHandles(RawDwgEntityData raw)
    {
        var list = new List<ulong>(16);
        if (raw == null || raw.HandleBitLength <= 0)
            return list;

        var rd = raw.CreateReader();
        try
        {
            while (rd.HandleBitsRemaining >= 8 && list.Count < 128)
            {
                long before = rd.HandlePositionInBits;
                ulong h = rd.ReadHandleReference();
                if (rd.HandlePositionInBits <= before) break;
                list.Add(h);
            }
        }
        catch
        {
            // Padding at end of handle stream
        }
        return list;
    }

    public static TArchParsedStrings Parse(RawDwgEntityData raw)
    {
        var rawStrings = ReadRawStrings(raw);
        bool solved = TrySolveCipher(rawStrings, out int baseOff, out int xorKey, out bool isReversed);

        // Pre-decode all candidate numeric strings to auto-detect salt layout:
        // T20 V7/V8/V9 (0A 11, e.g. R7): 2 salt digits at indices [0, 2] (min decoded len 3 -> 6 cipher chars)
        // T20 V10+     (0B 12, e.g. R6): 3 salt digits at indices [0, 1, 3] (min decoded len 4 -> 8 cipher chars)
        // T20 V11 rev  (e.g. 2026-1231): reversed base-26 with 2 salt digits at [1, len-1] (min decoded len 3 -> 6 cipher chars)
        var preDecoded = new string?[rawStrings.Count];
        var decodedSamples = new List<string>(rawStrings.Count);
        if (solved)
        {
            for (int i = 0; i < rawStrings.Count; i++)
            {
                bool ok = isReversed
                    ? TryDecodeReversedNumeric(rawStrings[i], baseOff, xorKey, out string decRaw)
                    : TryDecodeEncodedNumeric(rawStrings[i], baseOff, xorKey, minDecodedLen: 3, out decRaw);
                if (ok)
                {
                    preDecoded[i] = decRaw;
                    decodedSamples.Add(decRaw);
                }
            }
        }
        int saltCount = solved ? (isReversed ? 2 : DetectSaltCount(decodedSamples)) : 0;

        string headerGuid = rawStrings.Count > 0 && IsGuid(rawStrings[0]) ? rawStrings[0] : "";
        bool hasEncryptedHeaderGuid = isReversed && string.IsNullOrEmpty(headerGuid) &&
            rawStrings.Count >= 3 && rawStrings[0].Length >= 64 && preDecoded[0] == null;
        // Reversed T20 V11 inserts an entity seed integer at index 1 right before scale (float at index 2)
        bool skipRevSeedAt1 = hasEncryptedHeaderGuid &&
            preDecoded[1] != null && !preDecoded[1]!.Contains('.') &&
            preDecoded[2] != null && preDecoded[2]!.Contains('.');

        int secondGuidIdx = -1;
        for (int i = 1; i < rawStrings.Count; i++)
        {
            if (IsGuid(rawStrings[i]))
            {
                secondGuidIdx = i;
                break;
            }
        }

        var result = new TArchParsedStrings
        {
            IsEncryptedFormat = solved,
            IsReversedCipher = isReversed,
            HeaderGuid = headerGuid,
            PayloadGuid = secondGuidIdx >= 0 ? rawStrings[secondGuidIdx] : "",
            CipherBase = baseOff,
            CipherXor = xorKey,
            SaltCount = saltCount
        };

        int dataMapBegin = rawStrings.FindIndex(s => s == "TDBXDATAMAP_BLOCK_BEGIN_");
        int dataMapEnd = dataMapBegin >= 0
            ? rawStrings.FindIndex(dataMapBegin + 1, s => s == "TDBXDATAMAP_BLOCK_END_")
            : -1;

        int minLenForSalt = (saltCount == 2 || isReversed) ? 3 : 4;
        for (int i = 0; i < rawStrings.Count; i++)
        {
            string s = rawStrings[i];
            string decoded = s;
            bool wasNumericCipher = false;

            if (solved && preDecoded[i] is string decRaw && decRaw.Length >= minLenForSalt)
            {
                decoded = UnsaltNumeric(decRaw, saltCount, isReversed);
                wasNumericCipher = true;
            }

            result.AllValues.Add(decoded);

            // Classify into Header / DataMap / Payload
            if (dataMapBegin >= 0 && i > dataMapBegin && (dataMapEnd < 0 || i < dataMapEnd))
            {
                continue; // handled below as KV pairs
            }
            if (i == dataMapBegin || i == dataMapEnd)
            {
                continue;
            }

            if (secondGuidIdx >= 0 && i > secondGuidIdx)
            {
                result.PayloadValues.Add(decoded);
            }
            else if (secondGuidIdx < 0 && dataMapEnd >= 0 && i > dataMapEnd)
            {
                // T20 V3 / unencrypted binary format: payload strings follow TDBXDATAMAP_BLOCK_END_
                if (!IsGuid(decoded))
                    result.PayloadValues.Add(decoded);
            }
            else if ((i > 0 || (string.IsNullOrEmpty(headerGuid) && !hasEncryptedHeaderGuid)) &&
                     !(skipRevSeedAt1 && i == 1) &&
                     (dataMapBegin < 0 || i < dataMapBegin) &&
                     (secondGuidIdx < 0 || i < secondGuidIdx))
            {
                if (wasNumericCipher)
                    result.HeaderValues.Add(decoded);
                else if (!string.IsNullOrWhiteSpace(decoded) && !IsGuid(decoded))
                    result.HeaderTags.Add(decoded);
            }
        }

        // Parse TDBXDATAMAP_BLOCK key-value pairs (e.g., T20s1 -> "钢筋混凝土")
        if (dataMapBegin >= 0 && dataMapEnd > dataMapBegin + 1)
        {
            for (int i = dataMapBegin + 1; i < dataMapEnd; i++)
            {
                string key = rawStrings[i];
                if (string.IsNullOrEmpty(key)) continue;
                // Keys like T20s1, T20b0, T20d12, T20u6; strings keys (T20s*) are followed by a string value
                if (key.StartsWith("T20s", StringComparison.Ordinal) && i + 1 < dataMapEnd && !rawStrings[i + 1].StartsWith("T20", StringComparison.Ordinal))
                {
                    result.DataMap[key] = rawStrings[i + 1];
                    i++;
                }
                else
                {
                    result.DataMap[key] = "";
                }
            }
        }

        // Also pair header tags like "门窗用途", "普通门"
        for (int i = 0; i + 1 < result.HeaderTags.Count; i += 2)
        {
            result.DataMap[result.HeaderTags[i]] = result.HeaderTags[i + 1];
        }

        return result;
    }

    public static bool TrySolveCipher(List<string> strings, out int baseOff, out int xorKey)
        => TrySolveCipher(strings, out baseOff, out xorKey, out _);

    public static bool TrySolveCipher(List<string> strings, out int baseOff, out int xorKey, out bool isReversed)
    {
        baseOff = 0;
        xorKey = 0;
        isReversed = false;

        // Pass 1: Standard forward Base-26+XOR (T20 V7/V8/V9/V10: dot '.' at pair index nPairs - 17)
        if (TrySolveForwardCipher(strings, out baseOff, out xorKey))
            return true;

        // Pass 2: Reversed Base-26+XOR (T20 V11+: reversed string with trailing salt at pair 0, 16 frac digits at 1..16, dot '.' at pair 17)
        if (TrySolveReversedCipher(strings, out baseOff, out xorKey))
        {
            isReversed = true;
            return true;
        }
        return false;
    }

    private static bool TrySolveForwardCipher(List<string> strings, out int baseOff, out int xorKey)
    {
        baseOff = 0;
        xorKey = 0;

        // Collect all unique candidate (baseOff, xorKey) pairs from float-length strings,
        // then score each pair globally across ALL strings in the entity to eliminate false XOR collisions.
        var candidates = new HashSet<(int BaseOff, int XorKey)>();

        foreach (string cand in strings)
        {
            if (cand.Length < 36 || (cand.Length & 1) != 0) continue;
            if (cand[0] == '{' || cand.StartsWith("TDBX", StringComparison.Ordinal)) continue;

            int nPairs = cand.Length / 2;
            if (nPairs < 18) continue;

            // TArch writes doubles with %.16f -> dot '.' is at nPairs - 17
            int dotIdx = nPairs - 17;
            int d0 = cand[dotIdx * 2];
            int d1 = cand[dotIdx * 2 + 1];

            int minC = int.MaxValue;
            for (int i = 0; i < cand.Length; i++)
            {
                if (cand[i] < minC) minC = cand[i];
            }

            // Base-26 digits: second char is in [base .. base + 25]
            int bStart = Math.Max(0, minC - 25);
            for (int b = bStart; b <= minC; b++)
            {
                int dc0 = d0 - b;
                int dc1 = d1 - b;
                if (dc0 < 0 || dc0 > 12 || dc1 < 0 || dc1 >= 26) continue;

                int xk = (dc0 * 26 + dc1) ^ '.';
                if (xk < 0 || xk > 255) continue;

                bool allOk = true;
                int signCount = 0;
                for (int p = 0; p < nPairs; p++)
                {
                    int a0 = cand[p * 2] - b;
                    int a1 = cand[p * 2 + 1] - b;
                    if (a0 < 0 || a0 > 12 || a1 < 0 || a1 >= 26) { allOk = false; break; }
                    int ch = (a0 * 26 + a1) ^ xk;
                    if (p == dotIdx)
                    {
                        if (ch != '.') { allOk = false; break; }
                    }
                    else if (p > dotIdx)
                    {
                        if (ch < '0' || ch > '9') { allOk = false; break; }
                    }
                    else
                    {
                        if (ch >= '0' && ch <= '9') continue;
                        if ((ch == '-' || ch == '+') && p <= 2 && signCount == 0)
                        {
                            signCount++;
                            continue;
                        }
                        allOk = false;
                        break;
                    }
                }

                if (allOk)
                {
                    candidates.Add((b, xk));
                }
            }
        }

        if (candidates.Count == 0)
            return false;

        int bestScore = int.MinValue;
        int bestBase = 0;
        int bestXor = 0;

        foreach (var (b, xk) in candidates)
        {
            int score = 0;
            foreach (string s in strings)
            {
                if (string.IsNullOrEmpty(s) || s.Length < 6 || (s.Length & 1) != 0) continue;
                if (s[0] == '{' || s.StartsWith("TDBX", StringComparison.Ordinal)) continue;
                if (!TryDecodeEncodedNumeric(s, b, xk, minDecodedLen: 3, out string dec)) continue;

                int dotPos = dec.IndexOf('.');
                if (dotPos >= 0)
                {
                    // Must have single dot at %.16f position (16 fractional digits)
                    if (dec.LastIndexOf('.') != dotPos || dec.Length - 1 - dotPos != 16 || dotPos < 2)
                        continue;

                    score += 12;
                    int trailingZeros = 0;
                    for (int i = dec.Length - 1; i > dotPos && dec[i] == '0'; i--)
                        trailingZeros++;

                    if (trailingZeros >= 12) score += 30;
                    else if (trailingZeros >= 4) score += 12;
                    else if (trailingZeros >= 1) score += 2;
                }
                else
                {
                    score += 6;
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestBase = b;
                bestXor = xk;
            }
        }

        if (bestScore <= 0)
            return false;

        baseOff = bestBase;
        xorKey = bestXor;
        return true;
    }

    private static bool TrySolveReversedCipher(List<string> strings, out int baseOff, out int xorKey)
    {
        baseOff = 0;
        xorKey = 0;
        var candidates = new HashSet<(int BaseOff, int XorKey)>();

        foreach (string cand in strings)
        {
            // Reversed %.16f + 2 salt digits (at index 1 and last) => min 20 pairs = 40 chars
            if (cand.Length < 40 || (cand.Length & 1) != 0) continue;
            if (cand[0] == '{' || cand.StartsWith("TDBX", StringComparison.Ordinal)) continue;

            int nPairs = cand.Length / 2;
            const int dotIdx = 17; // pair 0 = trailing salt, pairs 1..16 = 16 fractional digits, pair 17 = '.'
            int d0 = cand[dotIdx * 2];
            int d1 = cand[dotIdx * 2 + 1];

            int minC = int.MaxValue;
            for (int i = 0; i < cand.Length; i++)
                if (cand[i] < minC) minC = cand[i];

            int bStart = Math.Max(0, minC - 25);
            for (int b = bStart; b <= minC; b++)
            {
                int dc0 = d0 - b;
                int dc1 = d1 - b;
                if (dc0 < 0 || dc0 > 12 || dc1 < 0 || dc1 >= 26) continue;

                int xk = (dc0 * 26 + dc1) ^ '.';
                if (xk < 0 || xk > 255) continue;

                bool allOk = true;
                for (int p = 0; p < nPairs; p++)
                {
                    int a0 = cand[p * 2] - b;
                    int a1 = cand[p * 2 + 1] - b;
                    if (a0 < 0 || a0 > 12 || a1 < 0 || a1 >= 26) { allOk = false; break; }
                    int ch = (a0 * 26 + a1) ^ xk;
                    if (p == dotIdx)
                    {
                        if (ch != '.') { allOk = false; break; }
                    }
                    else if (p < dotIdx)
                    {
                        if (ch < '0' || ch > '9') { allOk = false; break; }
                    }
                    else
                    {
                        if (ch >= '0' && ch <= '9') continue;
                        if ((ch == '-' || ch == '+') && p == nPairs - 1) continue;
                        allOk = false;
                        break;
                    }
                }
                if (allOk) candidates.Add((b, xk));
            }
        }

        if (candidates.Count == 0) return false;

        int bestScore = int.MinValue, bestBase = 0, bestXor = 0;
        foreach (var (b, xk) in candidates)
        {
            int score = 0;
            foreach (string s in strings)
            {
                if (!TryDecodeReversedNumeric(s, b, xk, out string dec)) continue;
                int dotPos = dec.IndexOf('.');
                if (dotPos >= 0)
                {
                    if (dec.LastIndexOf('.') != dotPos || dec.Length - 1 - dotPos != 17 || dotPos < 2)
                        continue;
                    score += 12;
                    int trailingZeros = 0;
                    for (int i = dec.Length - 2; i > dotPos && dec[i] == '0'; i--)
                        trailingZeros++;
                    if (trailingZeros >= 12) score += 30;
                    else if (trailingZeros >= 4) score += 12;
                    else if (trailingZeros >= 1) score += 2;
                }
                else
                {
                    score += 6;
                }
            }
            if (score > bestScore)
            {
                bestScore = score;
                bestBase = b;
                bestXor = xk;
            }
        }

        if (bestScore <= 0) return false;
        baseOff = bestBase;
        xorKey = bestXor;
        return true;
    }

    public static bool TryDecodeReversedNumeric(string s, int baseOff, int xorKey, out string decoded)
    {
        decoded = "";
        if (string.IsNullOrEmpty(s) || s.Length < 6 || (s.Length & 1) != 0) return false;
        if (s[0] == '{' || s.StartsWith("TDBX", StringComparison.Ordinal)) return false;

        int nPairs = s.Length / 2;
        Span<char> buf = nPairs <= 128 ? stackalloc char[nPairs] : new char[nPairs];
        int dotCount = 0, signCount = 0;
        for (int p = 0; p < nPairs; p++)
        {
            int a0 = s[p * 2] - baseOff;
            int a1 = s[p * 2 + 1] - baseOff;
            if (a0 < 0 || a0 > 12 || a1 < 0 || a1 >= 26) return false;
            int ch = (a0 * 26 + a1) ^ xorKey;
            int dst = nPairs - 1 - p;
            if (ch >= '0' && ch <= '9')
            {
                buf[dst] = (char)ch;
            }
            else if (ch == '.')
            {
                if (++dotCount > 1 || p != 17 || nPairs < 20) return false;
                buf[dst] = '.';
            }
            else if (ch == '-' || ch == '+')
            {
                if (++signCount > 1 || p != nPairs - 1) return false;
                buf[dst] = (char)ch;
            }
            else
            {
                return false;
            }
        }
        decoded = new string(buf);
        return true;
    }

    public static bool TryDecodeEncodedNumeric(string s, int baseOff, int xorKey, out string decoded)
        => TryDecodeEncodedNumeric(s, baseOff, xorKey, minDecodedLen: 3, out decoded);

    public static bool TryDecodeEncodedNumeric(string s, int baseOff, int xorKey, int minDecodedLen, out string decoded)
    {
        decoded = "";
        int minChars = minDecodedLen * 2;
        if (string.IsNullOrEmpty(s) || s.Length < minChars || (s.Length & 1) != 0) return false;
        if (s[0] == '{' || s.StartsWith("TDBX", StringComparison.Ordinal)) return false;

        int nPairs = s.Length / 2;
        Span<char> buf = nPairs <= 128 ? stackalloc char[nPairs] : new char[nPairs];
        int dotCount = 0;
        int signCount = 0;
        for (int p = 0; p < nPairs; p++)
        {
            int a0 = s[p * 2] - baseOff;
            int a1 = s[p * 2 + 1] - baseOff;
            if (a0 < 0 || a0 > 12 || a1 < 0 || a1 >= 26) return false;
            int ch = (a0 * 26 + a1) ^ xorKey;
            if (ch >= '0' && ch <= '9')
            {
                buf[p] = (char)ch;
            }
            else if (ch == '.')
            {
                if (++dotCount > 1 || p < 2) return false;
                buf[p] = '.';
            }
            else if (ch == '-' || ch == '+')
            {
                if (++signCount > 1 || p > 2 || dotCount > 0) return false;
                buf[p] = (char)ch;
            }
            else
            {
                return false;
            }
        }
        if (dotCount == 1 && buf[nPairs - 17] != '.')
            return false;

        decoded = new string(buf);
        return true;
    }

    /// <summary>
    /// Auto-detects whether the entity's encrypted numeric strings use:
    /// - 2-digit salt at indices [0, 2] (T20 V7/V8/V9 0A 11 format)
    /// - 3-digit salt at indices [0, 1, 3] (T20 V10+ 0B 12 format)
    /// </summary>
    public static int DetectSaltCount(List<string> decodedRaws)
    {
        int score2 = 0;
        int score3 = 0;

        foreach (string dec in decodedRaws)
        {
            int dotPos = dec.IndexOf('.');

            // Hard structural proofs for 2-salt [0, 2] (impossible in 3-salt [0, 1, 3]):
            if (dotPos < 0 && dec.Length == 3)
                score2 += 100;
            if (dotPos == 3)
                score2 += 100;
            if (dec.Length >= 3 && (dec[1] == '-' || dec[1] == '+'))
                score2 += 100;

            // Hard structural proofs for 3-salt [0, 1, 3]:
            if (dec.Length >= 4 && (dec[2] == '-' || dec[2] == '+'))
                score3 += 100;

            // Soft signals when no 3-char int / dot==3 / negative sign exists:
            if (dotPos < 0 && dec.Length == 4)
                score3 += 5;
            if (dotPos == 4 && dec.EndsWith(".0000000000000000", StringComparison.Ordinal) && dec[2] == '0')
                score3 += 10;
        }

        return score2 > score3 ? 2 : 3;
    }

    /// <summary>
    /// Removes TArch T20 salt digits from a decoded numeric string:
    /// - isReversed == true: strips index 1 and last index len-1 (T20 V11 reversed format)
    /// - saltCount == 2: strips indices 0 and 2 (T20 V7/V8/V9 0A 11 format)
    /// - saltCount == 3: strips indices 0, 1, and 3 (T20 V10+ 0B 12 format)
    /// </summary>
    public static string UnsaltNumeric(string raw, int saltCount = 3, bool isReversed = false)
    {
        if (isReversed)
        {
            if (raw.Length < 3) return raw;
            Span<char> revBuf = raw.Length <= 128 ? stackalloc char[raw.Length - 2] : new char[raw.Length - 2];
            int kr = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                if (i == 1 || i == raw.Length - 1) continue;
                revBuf[kr++] = raw[i];
            }
            return new string(revBuf[..kr]);
        }

        if (saltCount == 2)
        {
            if (raw.Length < 3) return raw;
            Span<char> outBuf2 = raw.Length <= 128 ? stackalloc char[raw.Length - 2] : new char[raw.Length - 2];
            int k2 = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                if (i == 0 || i == 2) continue;
                outBuf2[k2++] = raw[i];
            }
            return new string(outBuf2[..k2]);
        }

        if (raw.Length < 4) return raw;
        Span<char> outBuf = raw.Length <= 128 ? stackalloc char[raw.Length - 3] : new char[raw.Length - 3];
        int k = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            if (i == 0 || i == 1 || i == 3) continue;
            outBuf[k++] = raw[i];
        }
        return new string(outBuf[..k]);
    }

    private static bool IsGuid(string s)
    {
        return s.Length == 38 && s[0] == '{' && s[37] == '}' && s[9] == '-' && s[14] == '-';
    }
}
