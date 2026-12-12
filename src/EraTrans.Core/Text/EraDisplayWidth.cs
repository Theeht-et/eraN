using System.Globalization;
using System.Text;

namespace EraTrans.Core.Text;

/// <summary>
/// Era / Emuera 等宽控制台显示宽度计算器（唯一真源）。
/// 对齐 Emuera（MS Gothic / CP932）真实字符列宽语义：
/// - 按 Unicode 字素簇（Grapheme）计宽，组合重音不额外占格；
/// - 零宽/控制字符占 0 格（制表符按指定 tabWidth 计算）；
/// - 导航三角 ▶/◀（U+25B6/U+25C0）与方块进度条（U+2580..U+259F）按 1 格计算；
/// - 制表框线符（U+2500..U+257F）按 2 格计算；
/// - CP932 双字节字符（含日文环境下宽排版的标点、几何符号、希腊/西里尔字母等）按 2 格计算；
/// - Emoji / 扩展象形符号在非文本变体（\uFE0E）下按 2 格计算。
/// </summary>
public static class EraDisplayWidth
{
    private static readonly Encoding Cp932;

    static EraDisplayWidth()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Cp932 = Encoding.GetEncoding(
            932,
            EncoderFallback.ReplacementFallback,
            DecoderFallback.ReplacementFallback);
    }

    public static int GetWidth(string? text, int tabWidth = 4)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        int total = 0;
        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            string grapheme = enumerator.GetTextElement();
            total += GetGraphemeWidth(grapheme, tabWidth);
        }
        return total;
    }

    public static int GetGraphemeWidth(string grapheme, int tabWidth = 4)
    {
        if (string.IsNullOrEmpty(grapheme))
            return 0;

        if (grapheme.Length == 1)
        {
            char ch = grapheme[0];
            if (ch == '\t') return tabWidth;
            if (ch is '\r' or '\n') return 0;
            if (ch < 0x20 || ch == 0x7F) return 0;
            if (ch < 0x7F) return 1;
        }

        bool hasTextPresentationSelector = false;
        bool hasEmojiPresentationSelector = false;
        bool hasPictographic = false;
        Rune? firstRune = null;
        int runeCount = 0;

        foreach (Rune rune in grapheme.EnumerateRunes())
        {
            runeCount++;
            firstRune ??= rune;
            int v = rune.Value;
            if (v == 0xFE0E) hasTextPresentationSelector = true;
            else if (v == 0xFE0F) hasEmojiPresentationSelector = true;
            if (IsPictographicScalar(v)) hasPictographic = true;
        }

        if (firstRune is not Rune baseRune)
            return 0;

        int cp = baseRune.Value;

        if (cp == '\t') return tabWidth;
        if (cp is '\r' or '\n') return 0;

        UnicodeCategory cat = Rune.GetUnicodeCategory(baseRune);
        if (cat is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
        {
            return 0;
        }

        // Emuera 控制台导航三角（▶ / ◀）在 UI 字体下保持半格窄宽
        if (cp is 0x25B6 or 0x25C0)
            return 1;

        // 方块进度条（U+2580..U+259F，如 ▅）保持半格窄宽
        if (cp is >= 0x2580 and <= 0x259F)
            return 1;

        // 制表框线符（U+2500..U+257F，如 │ ┌ ║）占 2 格
        if (cp is >= 0x2500 and <= 0x257F)
            return 2;

        // 多标量 Emoji / ZWJ 序列，或带明确 Emoji 变体的象形符号
        if (!hasTextPresentationSelector && (hasEmojiPresentationSelector || hasPictographic))
            return 2;

        if (hasTextPresentationSelector && IsPictographicScalar(cp))
            return 1;

        // 传统 CJK / 全角区域
        if (IsEastAsianWide(cp))
            return 2;

        // 半角片假名（U+FF61..U+FF9F）占 1 格
        if (cp is >= 0xFF61 and <= 0xFF9F)
            return 1;

        // 单标量（或仅带组合音标时按基字符判断）：若 CP932 编码为 2 字节，则 MS Gothic 下占 2 格
        if (runeCount == 1 && IsCp932DoubleByte(baseRune))
            return 2;

        return 1;
    }

    private static bool IsCp932DoubleByte(Rune rune)
    {
        if (rune.Value <= 0x7F)
            return false;

        Span<char> utf16 = stackalloc char[2];
        int charLen = rune.EncodeToUtf16(utf16);
        Span<byte> bytes = stackalloc byte[4];
        int byteLen = Cp932.GetBytes(utf16[..charLen], bytes);
        if (byteLen != 2)
            return false;

        // 排除无法编码被回退成 '?' (0x3F) 的情况
        return !(bytes[0] == (byte)'?' && bytes[1] == (byte)'?');
    }

    private static bool IsPictographicScalar(int v)
    {
        return (v >= 0x1F300 && v <= 0x1FAFF)
            || (v >= 0x1F000 && v <= 0x1F02F)
            || (v >= 0x1F0A0 && v <= 0x1F0FF)
            || (v >= 0x1F100 && v <= 0x1F2FF)
            || (v >= 0x2600 && v <= 0x27BF)
            || (v >= 0x231A && v <= 0x231B)
            || (v >= 0x23E9 && v <= 0x23FA)
            || v is 0x25AA or 0x25AB or 0x25FB or 0x25FC or 0x25FD or 0x25FE
            || v is 0x2B50 or 0x2B55 or 0x3030 or 0x303D or 0x3297 or 0x3299;
    }

    private static bool IsEastAsianWide(int v)
    {
        return (v >= 0x1100 && v <= 0x115F)
            || v == 0x2329 || v == 0x232A
            || (v >= 0x2E80 && v <= 0x303E)
            || (v >= 0x3040 && v <= 0xA4CF)
            || (v >= 0xAC00 && v <= 0xD7A3)
            || (v >= 0xF900 && v <= 0xFAFF)
            || (v >= 0xFE10 && v <= 0xFE19)
            || (v >= 0xFE30 && v <= 0xFE6F)
            || (v >= 0xFF01 && v <= 0xFF60)
            || (v >= 0xFFE0 && v <= 0xFFE6)
            || (v >= 0x20000 && v <= 0x2FFFD)
            || (v >= 0x30000 && v <= 0x3FFFD);
    }
}
