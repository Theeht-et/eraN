using System.Text;

namespace EraTrans.Core.Text;

public enum FormSegmentKind
{
    Text,
    StringInterpolation,
    IntInterpolation,
    Conditional,
    Triple
}

public enum FormAlignment
{
    None,
    Left,
    Right
}

public sealed record FormSegment(
    FormSegmentKind Kind,
    string RawText,
    int Start,
    int End,
    string? Expression = null,
    string? WidthSpec = null,
    FormAlignment Alignment = FormAlignment.None,
    string? Condition = null,
    IReadOnlyList<FormSegment>? ThenSegments = null,
    IReadOnlyList<FormSegment>? ElseSegments = null);

public sealed record FormTextSegmentSpan(
    string Text,
    SourceSpan AbsoluteSpan,
    SourceSpan RelativeSpan,
    bool IsInConditional,
    string? BranchRole = null);

public sealed record FormParseResult(
    IReadOnlyList<FormSegment> Segments,
    bool HasUnclosedPercent,
    bool HasUnbalancedBrace,
    bool HasUnclosedTernary)
{
    public bool HasAnyFormatDefect => HasUnclosedPercent || HasUnbalancedBrace || HasUnclosedTernary;

    public bool HasDynamicSegments => Segments.Any(s => s.Kind != FormSegmentKind.Text);

    public bool HasFixedWidthInterpolation => Segments.Any(s =>
        (s.Kind is FormSegmentKind.StringInterpolation or FormSegmentKind.IntInterpolation)
        && !string.IsNullOrWhiteSpace(s.WidthSpec));
}

/// <summary>
/// 轻量级 EraBasic FORM 字符串结构化解析器（参考 rustyera-core formatted.rs 分段模型）。
/// 精确区分静态文本、%expr, width, alignment%、{expr, width, alignment}、\@cond?then#else\@ 与 %%%，
/// 正确处理转义（\%、\{、\@ 语义）以及插值/三元分支内部的引号与嵌套结构。
/// </summary>
public static class EraFormParser
{
    public static FormParseResult Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return new FormParseResult([], false, false, false);

        bool unclosedPercent = false;
        bool unbalancedBrace = false;
        bool unclosedTernary = false;

        var segments = ParseRange(text, 0, text.Length, ref unclosedPercent, ref unbalancedBrace, ref unclosedTernary);
        return new FormParseResult(segments, unclosedPercent, unbalancedBrace, unclosedTernary);
    }

    public static string ExtractStaticText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var parsed = Parse(text);
        if (parsed.Segments.Count == 0)
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        foreach (var seg in parsed.Segments)
        {
            if (seg.Kind == FormSegmentKind.Text)
                sb.Append(seg.RawText);
        }
        return sb.ToString();
    }

    /// <summary>
    /// 联动 EraLineSpanScanner：将 FORM 负载中的每个纯文本片段（含 \@cond?then#else\@ 分支内文本）
    /// 映射为源码行内的绝对字符区间 [baseOffset + Start, baseOffset + End)。
    /// </summary>
    public static IReadOnlyList<FormTextSegmentSpan> ExtractTextSpans(
        string? text,
        int baseOffset = 0,
        bool includeConditionalBranches = true)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var parsed = Parse(text);
        if (parsed.Segments.Count == 0)
            return [];

        var result = new List<FormTextSegmentSpan>();
        CollectTextSpans(parsed.Segments, baseOffset, includeConditionalBranches, isInConditional: false, branchRole: null, result);
        return result;
    }

    private static void CollectTextSpans(
        IReadOnlyList<FormSegment> segments,
        int baseOffset,
        bool includeConditionalBranches,
        bool isInConditional,
        string? branchRole,
        List<FormTextSegmentSpan> output)
    {
        foreach (var seg in segments)
        {
            if (seg.Kind == FormSegmentKind.Text)
            {
                if (seg.End > seg.Start)
                {
                    output.Add(new FormTextSegmentSpan(
                        Text: seg.RawText,
                        AbsoluteSpan: new SourceSpan(baseOffset + seg.Start, baseOffset + seg.End),
                        RelativeSpan: new SourceSpan(seg.Start, seg.End),
                        IsInConditional: isInConditional,
                        BranchRole: branchRole));
                }
            }
            else if (seg.Kind == FormSegmentKind.Conditional && includeConditionalBranches)
            {
                if (seg.ThenSegments is { Count: > 0 })
                {
                    string nextRole = string.IsNullOrEmpty(branchRole) ? "then" : $"{branchRole}.then";
                    CollectTextSpans(seg.ThenSegments, baseOffset, includeConditionalBranches, isInConditional: true, nextRole, output);
                }
                if (seg.ElseSegments is { Count: > 0 })
                {
                    string nextRole = string.IsNullOrEmpty(branchRole) ? "else" : $"{branchRole}.else";
                    CollectTextSpans(seg.ElseSegments, baseOffset, includeConditionalBranches, isInConditional: true, nextRole, output);
                }
            }
        }
    }

    private enum FormStopMode
    {
        EndOfRange,
        SharpOrYenAt,
        YenAt
    }

    /// <summary>
    /// 将已提取的 FORM 静态文本中的常见反斜杠转义（\%、\{、\}、\@、\\）还原为实际显示字符，
    /// 供显示宽度计算使用（不影响 ExtractStaticText / ExtractTextSpans 的源码区间语义）。
    /// </summary>
    public static string UnescapeStaticText(string? staticText)
    {
        if (string.IsNullOrEmpty(staticText) || !staticText.Contains('\\'))
            return staticText ?? string.Empty;

        var sb = new StringBuilder(staticText.Length);
        for (int i = 0; i < staticText.Length; i++)
        {
            char c = staticText[i];
            if (c == '\\' && i + 1 < staticText.Length)
            {
                char next = staticText[i + 1];
                if (next is '%' or '{' or '}' or '@' or '\\')
                {
                    sb.Append(next);
                    i++;
                    continue;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static List<FormSegment> ParseRange(
        string s,
        int start,
        int end,
        ref bool unclosedPercent,
        ref bool unbalancedBrace,
        ref bool unclosedTernary)
    {
        return ParseRange(
            s,
            start,
            end,
            FormStopMode.EndOfRange,
            out _,
            out _,
            ref unclosedPercent,
            ref unbalancedBrace,
            ref unclosedTernary);
    }

    private static List<FormSegment> ParseRange(
        string s,
        int start,
        int end,
        FormStopMode stopMode,
        out int nextPos,
        out char stopChar,
        ref bool unclosedPercent,
        ref bool unbalancedBrace,
        ref bool unclosedTernary)
    {
        var segments = new List<FormSegment>();
        var textSb = new StringBuilder();
        int textStart = start;
        int i = start;
        stopChar = '\0';

        void FlushText(int currentPos)
        {
            if (textSb.Length > 0)
            {
                segments.Add(new FormSegment(FormSegmentKind.Text, textSb.ToString(), textStart, currentPos));
                textSb.Clear();
            }
            textStart = currentPos;
        }

        while (i < end)
        {
            char c = s[i];

            if (stopMode == FormStopMode.SharpOrYenAt && c == '#')
            {
                FlushText(i);
                nextPos = i + 1;
                stopChar = '#';
                return segments;
            }

            // 1. 三元条件块 \@cond?then#else\@（递归下降）
            if (c == '\\' && i + 1 < end && s[i + 1] == '@')
            {
                // 若处于外层三元分支内，先尝试按完整内层嵌套三元解析；
                // 若无法形成完整内层三元（或会耗尽外层闭合符），则此 \@ 即为外层三元的闭合符。
                if (TryParseConditional(
                        s,
                        i,
                        end,
                        out var condSegment,
                        out int segEnd,
                        ref unclosedPercent,
                        ref unbalancedBrace,
                        ref unclosedTernary))
                {
                    FlushText(i);
                    segments.Add(condSegment);
                    i = segEnd;
                    textStart = i;
                    continue;
                }

                if (stopMode is FormStopMode.SharpOrYenAt or FormStopMode.YenAt)
                {
                    FlushText(i);
                    nextPos = i + 2;
                    stopChar = '@';
                    return segments;
                }

                unclosedTernary = true;
                textSb.Append(s, i, 2);
                i += 2;
                continue;
            }

            // 2. 其他反斜杠转义（\%、\{、\}、\\ 等）视为普通静态字符
            if (c == '\\' && i + 1 < end)
            {
                textSb.Append(s[i]);
                textSb.Append(s[i + 1]);
                i += 2;
                continue;
            }

            // 3. 百分号：%expr, width, alignment% 或 %%%
            if (c == '%')
            {
                if (i + 2 < end && s[i + 1] == '%' && s[i + 2] == '%')
                {
                    FlushText(i);
                    segments.Add(new FormSegment(FormSegmentKind.Triple, "%%%", i, i + 3));
                    i += 3;
                    textStart = i;
                    continue;
                }

                int closeIdx = FindClosingDelimiterRespectingQuotes(s, i + 1, end, '%');
                if (closeIdx < 0)
                {
                    unclosedPercent = true;
                    textSb.Append(c);
                    i++;
                    continue;
                }

                FlushText(i);
                string inner = s[(i + 1)..closeIdx];
                var (expr, widthSpec, alignment) = ParseInterpolationParts(inner);
                int segEnd = closeIdx + 1;
                segments.Add(new FormSegment(
                    FormSegmentKind.StringInterpolation,
                    s[i..segEnd],
                    i,
                    segEnd,
                    Expression: expr,
                    WidthSpec: widthSpec,
                    Alignment: alignment));

                i = segEnd;
                textStart = i;
                continue;
            }

            // 4. 花括号：{expr, width, alignment}
            if (c == '{')
            {
                int closeIdx = FindClosingBraceRespectingQuotes(s, i + 1, end);
                if (closeIdx < 0)
                {
                    unbalancedBrace = true;
                    textSb.Append(c);
                    i++;
                    continue;
                }

                FlushText(i);
                string inner = s[(i + 1)..closeIdx];
                var (expr, widthSpec, alignment) = ParseInterpolationParts(inner);
                int segEnd = closeIdx + 1;
                segments.Add(new FormSegment(
                    FormSegmentKind.IntInterpolation,
                    s[i..segEnd],
                    i,
                    segEnd,
                    Expression: expr,
                    WidthSpec: widthSpec,
                    Alignment: alignment));

                i = segEnd;
                textStart = i;
                continue;
            }

            // 多余的闭合花括号
            if (c == '}')
            {
                unbalancedBrace = true;
            }

            textSb.Append(c);
            i++;
        }

        FlushText(end);
        nextPos = end;
        return segments;
    }

    private static bool TryParseConditional(
        string s,
        int start,
        int end,
        out FormSegment segment,
        out int segEnd,
        ref bool unclosedPercent,
        ref bool unbalancedBrace,
        ref bool unclosedTernary)
    {
        segment = default!;
        segEnd = start;

        int condStart = start + 2;
        int qIdx = FindQuestionInCondition(s, condStart, end);
        if (qIdx < 0)
            return false;

        string cond = s[condStart..qIdx].Trim();

        bool tmpPercent = unclosedPercent;
        bool tmpBrace = unbalancedBrace;
        bool tmpTernary = unclosedTernary;

        var thenSegs = ParseRange(
            s,
            qIdx + 1,
            end,
            FormStopMode.SharpOrYenAt,
            out int afterThen,
            out char thenStop,
            ref tmpPercent,
            ref tmpBrace,
            ref tmpTernary);

        if (thenStop == '@')
        {
            unclosedPercent = tmpPercent;
            unbalancedBrace = tmpBrace;
            unclosedTernary = tmpTernary;
            segEnd = afterThen;
            segment = new FormSegment(
                FormSegmentKind.Conditional,
                s[start..segEnd],
                start,
                segEnd,
                Condition: cond,
                ThenSegments: thenSegs,
                ElseSegments: null);
            return true;
        }

        if (thenStop == '#')
        {
            var elseSegs = ParseRange(
                s,
                afterThen,
                end,
                FormStopMode.YenAt,
                out int afterElse,
                out char elseStop,
                ref tmpPercent,
                ref tmpBrace,
                ref tmpTernary);

            if (elseStop == '@')
            {
                unclosedPercent = tmpPercent;
                unbalancedBrace = tmpBrace;
                unclosedTernary = tmpTernary;
                segEnd = afterElse;
                segment = new FormSegment(
                    FormSegmentKind.Conditional,
                    s[start..segEnd],
                    start,
                    segEnd,
                    Condition: cond,
                    ThenSegments: thenSegs,
                    ElseSegments: elseSegs);
                return true;
            }
        }

        return false;
    }

    private static int FindQuestionInCondition(string s, int start, int end)
    {
        bool inQuotes = false;
        int parenDepth = 0;

        for (int i = start; i < end; i++)
        {
            char c = s[i];
            if (c == '\\' && i + 1 < end)
            {
                if (!inQuotes && s[i + 1] == '@')
                    return -1;
                i++;
                continue;
            }
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (inQuotes) continue;

            if (c == '(') parenDepth++;
            else if (c == ')' && parenDepth > 0) parenDepth--;
            else if (c == '?' && parenDepth == 0)
                return i;
        }
        return -1;
    }

    private static int FindClosingDelimiterRespectingQuotes(string s, int start, int end, char delimiter)
    {
        bool inQuotes = false;
        for (int i = start; i < end; i++)
        {
            char c = s[i];
            if (c == '\\' && i + 1 < end)
            {
                i++;
                continue;
            }
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (!inQuotes && c == delimiter)
                return i;
        }
        return -1;
    }

    private static int FindClosingBraceRespectingQuotes(string s, int start, int end)
    {
        bool inQuotes = false;
        int depth = 1;
        for (int i = start; i < end; i++)
        {
            char c = s[i];
            if (c == '\\' && i + 1 < end)
            {
                i++;
                continue;
            }
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (inQuotes) continue;

            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }
        return -1;
    }

    private static (string Expr, string? WidthSpec, FormAlignment Alignment) ParseInterpolationParts(string inner)
    {
        var parts = SplitTopLevelCommas(inner);
        string expr = parts.Count > 0 ? parts[0].Trim() : string.Empty;
        string? widthSpec = parts.Count > 1 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : null;
        FormAlignment alignment = FormAlignment.None;
        if (parts.Count > 2)
        {
            string alignRaw = parts[2].Trim();
            if (string.Equals(alignRaw, "LEFT", StringComparison.OrdinalIgnoreCase))
                alignment = FormAlignment.Left;
            else if (string.Equals(alignRaw, "RIGHT", StringComparison.OrdinalIgnoreCase))
                alignment = FormAlignment.Right;
        }
        return (expr, widthSpec, alignment);
    }

    private static List<string> SplitTopLevelCommas(string s)
    {
        var result = new List<string>();
        bool inQuotes = false;
        int parenDepth = 0;
        int lastStart = 0;

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\' && inQuotes && i + 1 < s.Length)
            {
                i++;
                continue;
            }
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (inQuotes) continue;

            if (c == '(') parenDepth++;
            else if (c == ')' && parenDepth > 0) parenDepth--;
            else if (c == ',' && parenDepth == 0)
            {
                result.Add(s[lastStart..i]);
                lastStart = i + 1;
            }
        }
        result.Add(s[lastStart..]);
        return result;
    }
}
