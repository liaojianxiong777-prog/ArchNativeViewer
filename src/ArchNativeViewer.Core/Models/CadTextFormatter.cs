using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ArchNativeViewer.Core.Models;

/// <summary>
/// Decodes AutoCAD / Tangent TArch text control codes (\U+XXXX, \M+5XXXX GBK, %%c/%%d/%%p/%%130..135, MTEXT inline formatting).
/// </summary>
public static partial class CadTextFormatter
{
    [GeneratedRegex(@"\\U\+([0-9A-Fa-f]{4})")]
    private static partial Regex UnicodeEscapeRegex();

    [GeneratedRegex(@"\\M\+5([0-9A-Fa-f]{4})")]
    private static partial Regex MifGbkRegex();

    [GeneratedRegex(@"\\S([^;^#/]+)[\^#/]+([^;]*);")]
    private static partial Regex StackedTextRegex();

    [GeneratedRegex(@"\\[fFAcChHwWTQopL][^;]*;")]
    private static partial Regex MTextParamCodeRegex();

    private static readonly Encoding GbkEncoding;

    static CadTextFormatter()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        GbkEncoding = Encoding.GetEncoding("GB18030");
    }

    public static string DecodeCadText(string? raw, bool isMText = false)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        string s = raw;

        // 1. \U+XXXX Unicode escapes
        if (s.Contains("\\U+", StringComparison.OrdinalIgnoreCase))
        {
            s = UnicodeEscapeRegex().Replace(s, m =>
            {
                if (int.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int cp))
                    return char.ConvertFromUtf32(cp);
                return m.Value;
            });
        }

        // 2. \M+5XXXX GBK/CIF escapes
        if (s.Contains("\\M+5", StringComparison.OrdinalIgnoreCase))
        {
            s = MifGbkRegex().Replace(s, m =>
            {
                if (ushort.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort v))
                {
                    byte[] bytes = { (byte)(v >> 8), (byte)(v & 0xFF) };
                    return GbkEncoding.GetString(bytes);
                }
                return m.Value;
            });
        }

        // 3. AutoCAD & TArch %% symbols (diameter, degree, plus-minus, rebar grades)
        if (s.Contains("%%", StringComparison.Ordinal))
        {
            s = s.Replace("%%c", "Ø", StringComparison.OrdinalIgnoreCase)
                 .Replace("%%d", "°", StringComparison.OrdinalIgnoreCase)
                 .Replace("%%p", "±", StringComparison.OrdinalIgnoreCase)
                 .Replace("%%130", "Φ", StringComparison.Ordinal)
                 .Replace("%%131", "Φ", StringComparison.Ordinal)
                 .Replace("%%132", "Φ", StringComparison.Ordinal)
                 .Replace("%%133", "Φ", StringComparison.Ordinal)
                 .Replace("%%134", "Φ", StringComparison.Ordinal)
                 .Replace("%%135", "Φ", StringComparison.Ordinal)
                 .Replace("%%u", "", StringComparison.OrdinalIgnoreCase)
                 .Replace("%%o", "", StringComparison.OrdinalIgnoreCase)
                 .Replace("%%%", "%", StringComparison.Ordinal);
        }

        if (isMText)
        {
            // Stacked fractions \S1/2; -> 1/2
            s = StackedTextRegex().Replace(s, m =>
            {
                string top = m.Groups[1].Value;
                string bot = m.Groups[2].Value;
                return string.IsNullOrEmpty(bot) ? top : $"{top}/{bot}";
            });

            // Paragraph breaks & non-breaking space
            s = s.Replace("\\P", "\n", StringComparison.Ordinal)
                 .Replace("\\~", " ", StringComparison.Ordinal)
                 .Replace("\\L", "", StringComparison.Ordinal)
                 .Replace("\\l", "", StringComparison.Ordinal)
                 .Replace("\\O", "", StringComparison.Ordinal)
                 .Replace("\\o", "", StringComparison.Ordinal)
                 .Replace("\\K", "", StringComparison.Ordinal)
                 .Replace("\\k", "", StringComparison.Ordinal);

            // Strip parameter formatting blocks (\fSimSun|...; \H2.5x; \C1; etc.)
            s = MTextParamCodeRegex().Replace(s, string.Empty);

            // Remove unescaped grouping braces
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == '\\' && i + 1 < s.Length && (s[i + 1] == '{' || s[i + 1] == '}' || s[i + 1] == '\\'))
                {
                    sb.Append(s[++i]);
                }
                else if (ch != '{' && ch != '}')
                {
                    sb.Append(ch);
                }
            }
            s = sb.ToString();
        }

        return s.TrimEnd('\0');
    }

    public static CadLineStyle ParseLineStyle(string? linetypeName)
    {
        if (string.IsNullOrWhiteSpace(linetypeName)) return CadLineStyle.Solid;
        string n = linetypeName.ToUpperInvariant();
        if (n.Contains("CONTINUOUS") || n == "BYLAYER" || n == "BYBLOCK") return CadLineStyle.Solid;
        if (n.Contains("CENTER") || n.Contains("DOTE") || n.Contains("AXIS")) return CadLineStyle.Center;
        if (n.Contains("DASHDOT")) return CadLineStyle.DashDot;
        if (n.Contains("HIDDEN")) return CadLineStyle.Hidden;
        if (n.Contains("DASH")) return CadLineStyle.Dashed;
        if (n.Contains("DOT")) return CadLineStyle.Dot;
        return CadLineStyle.Solid;
    }
}
