using System.Text;
using System.Text.RegularExpressions;

namespace EraTrans.Emuera;

/// <summary>
/// 对齐空格补偿器（参考 EraTrans WriteBack/AlignmentPaddingCompensator）：
/// 在 Emuera 等宽字符网格下，按 East Asian 显示宽度（ASCII/半角片假名=1，全角/CJK=2）
/// 补偿译文与原文在表格、按钮和分栏 UI 中的宽度差，防止界面错位。
/// </summary>
public static partial class AlignmentPaddingCompensator
{
    [GeneratedRegex(@"%[^%]+%|\{[^}]+\}|\\@[^@]+\\@")]
    private static partial Regex PlaceholderRegex();

    public static int GetDisplayWidth(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int width = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            int cp = rune.Value;
            if (cp <= 0x7F || (cp >= 0xFF61 && cp <= 0xFF9F))
                width += 1;
            else
                width += 2;
        }
        return width;
    }

    public static int GetStaticDisplayWidth(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        string stripped = PlaceholderRegex().Replace(text, string.Empty);
        return GetDisplayWidth(stripped);
    }

    public static (string AdjustedTranslation, int ConsumedFollowingSpaces) CompensateSpan(
        string line,
        int spanStart,
        int spanEnd,
        string original,
        string translation)
    {
        int origWidth = GetStaticDisplayWidth(original);
        int transWidth = GetStaticDisplayWidth(translation);
        int delta = origWidth - transWidth;
        if (delta == 0)
            return (translation, 0);

        bool origHasTrailingPad = EndsWithAlignmentPadding(original);
        string afterSpan = spanEnd <= line.Length ? line[spanEnd..] : string.Empty;
        bool isQuoted = spanStart > 0 && line[spanStart - 1] == '"' &&
                        spanEnd < line.Length && line[spanEnd] == '"';

        int followingSpaces = isQuoted ? 0 : CountLeadingSpaces(afterSpan);
        bool hasFollowingColumn = !isQuoted && HasFollowingVisualColumn(afterSpan);

        if (delta > 0)
        {
            // 译文比原文窄：仅在原跨度自带尾部对齐空白、或同一行后续还有分栏时补齐半角空格
            if (origHasTrailingPad || followingSpaces >= 2 || hasFollowingColumn)
            {
                return (translation + new string(' ', delta), 0);
            }
            return (translation, 0);
        }

        // 译文比原文宽（excess > 0）：优先回收译文自身尾部多余空格，再回收跨度后方富裕对齐空格（至少保留 1 个空格）
        int excess = -delta;
        string adjusted = translation;

        if (origHasTrailingPad)
        {
            adjusted = TrimTrailingPaddingSpaces(adjusted, ref excess);
        }

        int consumedAfter = 0;
        if (excess > 0 && followingSpaces >= 2 && hasFollowingColumn)
        {
            int maxTrim = followingSpaces - 1;
            consumedAfter = Math.Min(excess, maxTrim);
        }

        return (adjusted, consumedAfter);
    }

    private static bool EndsWithAlignmentPadding(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return text.EndsWith('　') || text.EndsWith("  ", StringComparison.Ordinal);
    }

    private static int CountLeadingSpaces(string s)
    {
        int count = 0;
        while (count < s.Length && s[count] == ' ')
            count++;
        return count;
    }

    private static bool HasFollowingVisualColumn(string afterSpan)
    {
        if (string.IsNullOrWhiteSpace(afterSpan)) return false;
        string trimmed = afterSpan.TrimStart(' ', '　');
        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';'))
            return false;

        // 常见分栏/对齐分隔符或空格分隔的下一列文本
        char first = trimmed[0];
        if (first is '|' or '│' or '┃' or ':' or '：' or '[' or '%' or '{')
            return true;

        return afterSpan.StartsWith("  ", StringComparison.Ordinal) || afterSpan.StartsWith('　');
    }

    private static string TrimTrailingPaddingSpaces(string s, ref int excessWidth)
    {
        int end = s.Length;
        while (end > 0 && excessWidth > 0)
        {
            char last = s[end - 1];
            if (last == ' ')
            {
                end--;
                excessWidth -= 1;
            }
            else if (last == '　')
            {
                end--;
                excessWidth -= 2;
            }
            else
            {
                break;
            }
        }
        return end == s.Length ? s : s[..end];
    }
}
