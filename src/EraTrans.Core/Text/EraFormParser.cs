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

    private static List<FormSegment> ParseRange(
        string s,
        int start,
        int end,
        ref bool unclosedPercent,
        ref bool unbalancedBrace,
        ref bool unclosedTernary)
    {
        var segments = new List<FormSegment>();
        var textSb = new StringBuilder();
        int textStart = start;
        int i = start;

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

            // 1. 三元条件块 \@ ... \@
            if (c == '\\' && i + 1 < end && s[i + 1] == '@')
            {
                int closeIdx = FindMatchingTernaryClose(s, i + 2, end);
                if (closeIdx < 0)
                {
                    unclosedTernary = true;
                    textSb.Append(s, i, 2);
                    i += 2;
                    continue;
                }

                FlushText(i);
                int innerStart = i + 2;
                int innerEnd = closeIdx;
                var (cond, thenStart, thenEnd, elseStart, elseEnd) = SplitTernaryParts(s, innerStart, innerEnd);
                var thenSegs = thenStart >= 0
                    ? ParseRange(s, thenStart, thenEnd, ref unclosedPercent, ref unbalancedBrace, ref unclosedTernary)
                    : [];
                List<FormSegment>? elseSegs = elseStart >= 0
                    ? ParseRange(s, elseStart, elseEnd, ref unclosedPercent, ref unbalancedBrace, ref unclosedTernary)
                    : null;

                int segEnd = closeIdx + 2;
                segments.Add(new FormSegment(
                    FormSegmentKind.Conditional,
                    s[i..segEnd],
                    i,
                    segEnd,
                    Condition: cond,
                    ThenSegments: thenSegs,
                    ElseSegments: elseSegs));

                i = segEnd;
                textStart = i;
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
        return segments;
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

    private static int FindMatchingTernaryClose(string s, int start, int end)
    {
        int depth = 1;
        bool inQuotes = false;
        for (int i = start; i < end; i++)
        {
            char c = s[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (inQuotes) continue;

            if (c == '\\' && i + 1 < end && s[i + 1] == '@')
            {
                // 如果遇到内层 \@...\@，在 EraBasic 里可能是嵌套三元（有 ?）或配对闭合
                // 扫描后面是否有独立的闭合 \@：简单起见，若当前层尚未遇到 ?，内层不会开新三元；
                // 更稳妥地按嵌套计数处理：只有前面紧跟在 ?/# 后的 \@ 才视作嵌套开启
                bool isNestedOpen = IsTernaryNestedOpen(s, start, i);
                if (isNestedOpen)
                {
                    depth++;
                }
                else
                {
                    depth--;
                    if (depth == 0)
                        return i;
                }
                i++;
                continue;
            }

            if (c == '\\' && i + 1 < end)
            {
                i++;
            }
        }
        return -1;
    }

    private static bool IsTernaryNestedOpen(string s, int outerInnerStart, int candidatePos)
    {
        // 判断 candidatePos 处的 \@ 是否位于外层三元的 then/else 分支内且自身包含成对的嵌套三元
        // 检查从 outerInnerStart 到 candidatePos 之间是否已经出现过顶层 '?'
        bool seenQuestion = false;
        bool inQuotes = false;
        for (int i = outerInnerStart; i < candidatePos; i++)
        {
            char c = s[i];
            if (c == '"') inQuotes = !inQuotes;
            else if (c == '\\' && i + 1 < candidatePos) i++;
            else if (!inQuotes && c == '?')
            {
                seenQuestion = true;
                break;
            }
        }
        if (!seenQuestion) return false;

        // 向前探测从 candidatePos+2 开始到下一个 \@ 之前是否出现 '?'，若先出现 '?' 且后面还有 \@，则是嵌套三元开启
        bool qInCandidate = false;
        inQuotes = false;
        for (int i = candidatePos + 2; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"') inQuotes = !inQuotes;
            else if (c == '\\' && i + 1 < s.Length && s[i + 1] == '@')
                return qInCandidate;
            else if (c == '\\' && i + 1 < s.Length) i++;
            else if (!inQuotes && c == '?')
                qInCandidate = true;
        }
        return false;
    }

    private static (string Condition, int ThenStart, int ThenEnd, int ElseStart, int ElseEnd) SplitTernaryParts(
        string s,
        int start,
        int end)
    {
        bool inQuotes = false;
        int parenDepth = 0;
        int qIdx = -1;

        for (int i = start; i < end; i++)
        {
            char c = s[i];
            if (c == '\\' && i + 1 < end) { i++; continue; }
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (inQuotes) continue;

            if (c == '(') parenDepth++;
            else if (c == ')' && parenDepth > 0) parenDepth--;
            else if (c == '?' && parenDepth == 0)
            {
                qIdx = i;
                break;
            }
        }

        if (qIdx < 0)
            return (s[start..end].Trim(), -1, -1, -1, -1);

        string cond = s[start..qIdx].Trim();
        int hashIdx = -1;
        int nestedTernary = 0;
        inQuotes = false;

        for (int i = qIdx + 1; i < end; i++)
        {
            char c = s[i];
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (inQuotes) continue;

            if (c == '\\' && i + 1 < end && s[i + 1] == '@')
            {
                if (IsTernaryNestedOpen(s, start, i))
                    nestedTernary++;
                else if (nestedTernary > 0)
                    nestedTernary--;
                i++;
                continue;
            }
            if (c == '\\' && i + 1 < end) { i++; continue; }

            if (c == '#' && nestedTernary == 0)
            {
                hashIdx = i;
                break;
            }
        }

        if (hashIdx >= 0)
            return (cond, qIdx + 1, hashIdx, hashIdx + 1, end);

        return (cond, qIdx + 1, end, -1, -1);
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
