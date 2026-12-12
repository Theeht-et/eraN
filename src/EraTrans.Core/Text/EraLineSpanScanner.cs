namespace EraTrans.Core.Text;

/// <summary>
/// 源码行内半开字符区间 [Start, End)，用于将提取到的文本与原始行位置精确绑定。
/// </summary>
public readonly record struct SourceSpan(int Start, int End)
{
    public int Length => End - Start;
    public bool IsEmpty => End <= Start;

    public string Slice(string line) =>
        Start >= 0 && End <= line.Length && Start <= End
            ? line[Start..End]
            : string.Empty;
}

/// <summary>
/// 单行参数扫描结果，同时保留完整参数源码区间与去引号后的可译内容区间。
/// </summary>
public sealed record EraArgSpan(
    int ArgIndex,
    SourceSpan RawSpan,
    SourceSpan ContentSpan,
    bool IsQuoted,
    bool IsFormString,
    string Content);

/// <summary>
/// EraBasic 单行源码区间扫描器（不依赖引擎词法器改造，在 EraTrans.Core 层提供统一精确 Span）。
/// 统一处理：
/// 1) 关键字后载荷提取（PRINT/PRINTFORML/DATA 等保留行内分号）；
/// 2) 表达式型指令的顶层参数切分（CALL/PRINTBUTTON/HTML_PRINT/RETURNF），正确跳过引号、\" 转义、@"%...%" 插值、圆括号与行尾 ; 注释；
/// 3) 单个字符串字面量（"..." / @"..."）的精确去引号区间判定（避免 "A" + "B" 被误当成单个字面量）。
/// </summary>
public static class EraLineSpanScanner
{
    public static int FindStatementKeywordEnd(string rawLine, string keyword)
    {
        if (string.IsNullOrEmpty(rawLine))
            return 0;

        int leading = 0;
        while (leading < rawLine.Length && char.IsWhiteSpace(rawLine[leading]))
            leading++;

        int start = leading;
        if (!string.IsNullOrEmpty(keyword) &&
            rawLine.AsSpan(leading).StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
        {
            int afterKeyword = leading + keyword.Length;
            if (afterKeyword == rawLine.Length ||
                char.IsWhiteSpace(rawLine[afterKeyword]) ||
                rawLine[afterKeyword] == ',')
            {
                start = afterKeyword;
            }
        }

        while (start < rawLine.Length && char.IsWhiteSpace(rawLine[start]))
            start++;

        return start;
    }

    public static (string Payload, int SpanStart, int SpanEnd) ExtractPayloadAfterKeyword(string rawLine, string keyword)
    {
        if (string.IsNullOrEmpty(rawLine))
            return (string.Empty, 0, 0);

        int start = FindStatementKeywordEnd(rawLine, keyword);
        int end = rawLine.Length;
        while (end > start && char.IsWhiteSpace(rawLine[end - 1]))
            end--;

        return (rawLine[start..end], start, end);
    }

    public static EraArgSpan? ExtractFirstArgument(string rawLine, string keyword, bool stopAtInlineComment = true)
    {
        if (string.IsNullOrEmpty(rawLine))
            return null;

        int startOffset = FindStatementKeywordEnd(rawLine, keyword);
        var args = SplitTopLevelArgs(rawLine, startOffset, stopAtInlineComment);
        return args.Count > 0 ? args[0] : null;
    }

    public static IReadOnlyList<FormTextSegmentSpan> ExtractTextSpansInSpan(
        string rawLine,
        SourceSpan payloadSpan,
        bool includeConditionalBranches = true)
    {
        if (string.IsNullOrEmpty(rawLine) || payloadSpan.IsEmpty)
            return [];

        string slice = payloadSpan.Slice(rawLine);
        return EraFormParser.ExtractTextSpans(slice, payloadSpan.Start, includeConditionalBranches);
    }

    public static IReadOnlyList<FormTextSegmentSpan> ExtractPayloadTextSpans(
        string rawLine,
        string keyword,
        bool includeConditionalBranches = true)
    {
        var (payload, spanStart, spanEnd) = ExtractPayloadAfterKeyword(rawLine, keyword);
        if (string.IsNullOrEmpty(payload) || spanEnd <= spanStart)
            return [];

        return EraFormParser.ExtractTextSpans(payload, spanStart, includeConditionalBranches);
    }

    public static IReadOnlyList<FormTextSegmentSpan> ExtractFirstArgTextSpans(
        string rawLine,
        string keyword,
        bool includeConditionalBranches = true,
        bool stopAtInlineComment = true)
    {
        var arg = ExtractFirstArgument(rawLine, keyword, stopAtInlineComment);
        if (arg == null || string.IsNullOrEmpty(arg.Content) || arg.ContentSpan.IsEmpty)
            return [];

        return EraFormParser.ExtractTextSpans(arg.Content, arg.ContentSpan.Start, includeConditionalBranches);
    }

    public static IReadOnlyList<EraArgSpan> SplitTopLevelArgs(
        string rawLine,
        int startOffset = 0,
        bool stopAtInlineComment = true)
    {
        var result = new List<EraArgSpan>();
        if (string.IsNullOrEmpty(rawLine) || startOffset >= rawLine.Length)
            return result;

        int effectiveEnd = stopAtInlineComment
            ? FindInlineCommentStart(rawLine, startOffset)
            : rawLine.Length;

        if (startOffset >= effectiveEnd)
            return result;

        // 若裁剪注释后仅剩空白，不产生空参数
        bool hasNonWhitespace = false;
        for (int k = startOffset; k < effectiveEnd; k++)
        {
            if (!char.IsWhiteSpace(rawLine[k]))
            {
                hasNonWhitespace = true;
                break;
            }
        }
        if (!hasNonWhitespace)
            return result;

        int argIdx = 0;
        int argStart = startOffset;
        int parenDepth = 0;

        for (int i = startOffset; i <= effectiveEnd; i++)
        {
            bool atEnd = i == effectiveEnd;
            char ch = atEnd ? ',' : rawLine[i];

            if (!atEnd)
            {
                if (ch == '@' && i + 1 < effectiveEnd && rawLine[i + 1] == '"')
                {
                    int closeIdx = FindClosingQuote(rawLine, i + 2, effectiveEnd, isFormString: true);
                    i = closeIdx >= 0 ? closeIdx : effectiveEnd - 1;
                    continue;
                }
                if (ch == '"')
                {
                    int closeIdx = FindClosingQuote(rawLine, i + 1, effectiveEnd, isFormString: false);
                    i = closeIdx >= 0 ? closeIdx : effectiveEnd - 1;
                    continue;
                }
                if (ch is '(' or '[' or '{') parenDepth++;
                else if (ch is ')' or ']' or '}' && parenDepth > 0) parenDepth--;
            }

            if (atEnd || (parenDepth == 0 && ch == ','))
            {
                int trimStart = argStart;
                while (trimStart < i && char.IsWhiteSpace(rawLine[trimStart]))
                    trimStart++;

                int trimEnd = i;
                while (trimEnd > trimStart && char.IsWhiteSpace(rawLine[trimEnd - 1]))
                    trimEnd--;

                var rawSpan = new SourceSpan(trimStart, trimEnd);
                if (TryUnwrapQuotedLiteral(rawLine, trimStart, trimEnd, out var contentSpan, out bool isForm))
                {
                    result.Add(new EraArgSpan(
                        argIdx,
                        rawSpan,
                        contentSpan,
                        IsQuoted: true,
                        IsFormString: isForm,
                        Content: contentSpan.Slice(rawLine)));
                }
                else
                {
                    result.Add(new EraArgSpan(
                        argIdx,
                        rawSpan,
                        rawSpan,
                        IsQuoted: false,
                        IsFormString: false,
                        Content: rawSpan.Slice(rawLine)));
                }

                argIdx++;
                argStart = i + 1;
            }
        }

        return result;
    }

    public static bool TryUnwrapQuotedLiteral(
        string rawLine,
        int start,
        int end,
        out SourceSpan contentSpan,
        out bool isFormString)
    {
        contentSpan = default;
        isFormString = false;

        if (string.IsNullOrEmpty(rawLine) || start < 0 || end > rawLine.Length || end - start < 2)
            return false;

        int openQuoteIdx;
        if (end - start >= 3 && rawLine[start] == '@' && rawLine[start + 1] == '"')
        {
            isFormString = true;
            openQuoteIdx = start + 1;
        }
        else if (rawLine[start] == '"')
        {
            isFormString = false;
            openQuoteIdx = start;
        }
        else
        {
            return false;
        }

        // 确保末尾引号就是开引号的配对闭合，防止将 "A" + "B" 误判为单个字面量
        int closeQuoteIdx = FindClosingQuote(rawLine, openQuoteIdx + 1, end, isFormString);
        if (closeQuoteIdx != end - 1)
        {
            isFormString = false;
            return false;
        }

        contentSpan = new SourceSpan(openQuoteIdx + 1, closeQuoteIdx);
        return true;
    }

    public static int FindInlineCommentStart(string line, int startOffset = 0)
    {
        if (string.IsNullOrEmpty(line))
            return 0;

        for (int i = Math.Max(0, startOffset); i < line.Length; i++)
        {
            char c = line[i];
            if (c == '@' && i + 1 < line.Length && line[i + 1] == '"')
            {
                int closeIdx = FindClosingQuote(line, i + 2, line.Length, isFormString: true);
                if (closeIdx < 0)
                    return line.Length;
                i = closeIdx;
                continue;
            }
            if (c == '"')
            {
                int closeIdx = FindClosingQuote(line, i + 1, line.Length, isFormString: false);
                if (closeIdx < 0)
                    return line.Length;
                i = closeIdx;
                continue;
            }
            if (c == ';')
            {
                return i;
            }
        }
        return line.Length;
    }

    public static string StripInlineComment(string line)
    {
        if (string.IsNullOrEmpty(line))
            return string.Empty;

        int commentStart = FindInlineCommentStart(line, 0);
        return commentStart < line.Length ? line[..commentStart] : line;
    }


    /// <summary>
    /// 按 CSV 逗号列位置提取指定列的去空白精确区间（避免同行同名列或注释命中 IndexOf 错位）。
    /// </summary>
    public static bool TryGetCsvColumnSpan(
        string rawLine,
        int columnIndex,
        out SourceSpan valueSpan,
        out string value)
    {
        valueSpan = default;
        value = string.Empty;

        if (string.IsNullOrEmpty(rawLine) || columnIndex < 0)
            return false;

        int commentStart = rawLine.IndexOf(';');
        int effectiveEnd = commentStart >= 0 ? commentStart : rawLine.Length;

        int colIdx = 0;
        int colStart = 0;
        for (int i = 0; i <= effectiveEnd; i++)
        {
            if (i == effectiveEnd || rawLine[i] == ',')
            {
                if (colIdx == columnIndex)
                {
                    int trimStart = colStart;
                    while (trimStart < i && char.IsWhiteSpace(rawLine[trimStart]))
                        trimStart++;

                    int trimEnd = i;
                    while (trimEnd > trimStart && char.IsWhiteSpace(rawLine[trimEnd - 1]))
                        trimEnd--;

                    valueSpan = new SourceSpan(trimStart, trimEnd);
                    value = valueSpan.Slice(rawLine);
                    return trimEnd > trimStart;
                }

                colIdx++;
                colStart = i + 1;
            }
        }

        return false;
    }

    private static int FindClosingQuote(string s, int startAfterOpenQuote, int end, bool isFormString)
    {
        for (int i = startAfterOpenQuote; i < end; i++)
        {
            char c = s[i];

            if (isFormString)
            {
                if (c == '\\' && i + 1 < end)
                {
                    if (s[i + 1] == '@' && TrySkipConditionalForm(s, i, end, out int condEnd))
                    {
                        i = condEnd - 1;
                        continue;
                    }
                    i++;
                    continue;
                }
                if (c == '%')
                {
                    int closePercent = SkipFormInterpolation(s, i + 1, end, '%');
                    if (closePercent < 0)
                        return -1;
                    i = closePercent;
                    continue;
                }
                if (c == '{')
                {
                    int closeBrace = SkipFormInterpolation(s, i + 1, end, '}');
                    if (closeBrace < 0)
                        return -1;
                    i = closeBrace;
                    continue;
                }
            }
            else if (c == '\\' && i + 1 < end)
            {
                i++;
                continue;
            }

            if (c == '"')
                return i;
        }
        return -1;
    }

    private static int SkipFormInterpolation(string s, int startAfterOpen, int end, char closeChar)
    {
        for (int i = startAfterOpen; i < end; i++)
        {
            char c = s[i];
            if (c == '@' && i + 1 < end && s[i + 1] == '"')
            {
                int closeIdx = FindClosingQuote(s, i + 2, end, isFormString: true);
                if (closeIdx < 0)
                    return -1;
                i = closeIdx;
                continue;
            }
            if (c == '"')
            {
                int closeIdx = FindClosingQuote(s, i + 1, end, isFormString: false);
                if (closeIdx < 0)
                    return -1;
                i = closeIdx;
                continue;
            }
            if (c == '\\' && i + 1 < end)
            {
                if (s[i + 1] == '@' && TrySkipConditionalForm(s, i, end, out int condEnd))
                {
                    i = condEnd - 1;
                    continue;
                }
                i++;
                continue;
            }
            if (c == closeChar)
                return i;
        }
        return -1;
    }

    private static bool TrySkipConditionalForm(string s, int start, int end, out int condEnd)
    {
        condEnd = start;
        int qIdx = FindQuestionInFormCondition(s, start + 2, end);
        if (qIdx < 0)
            return false;

        for (int i = qIdx + 1; i < end; i++)
        {
            char c = s[i];
            if (c == '\\' && i + 1 < end)
            {
                if (s[i + 1] == '@')
                {
                    if (TrySkipConditionalForm(s, i, end, out int nestedEnd))
                    {
                        i = nestedEnd - 1;
                        continue;
                    }
                    condEnd = i + 2;
                    return true;
                }
                i++;
                continue;
            }
            if (c == '%')
            {
                int closePercent = SkipFormInterpolation(s, i + 1, end, '%');
                if (closePercent >= 0)
                    i = closePercent;
                continue;
            }
            if (c == '{')
            {
                int closeBrace = SkipFormInterpolation(s, i + 1, end, '}');
                if (closeBrace >= 0)
                    i = closeBrace;
                continue;
            }
        }
        return false;
    }

    private static int FindQuestionInFormCondition(string s, int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            char c = s[i];
            if (c == '@' && i + 1 < end && s[i + 1] == '"')
            {
                int closeIdx = FindClosingQuote(s, i + 2, end, isFormString: true);
                if (closeIdx < 0)
                    return -1;
                i = closeIdx;
                continue;
            }
            if (c == '"')
            {
                int closeIdx = FindClosingQuote(s, i + 1, end, isFormString: false);
                if (closeIdx < 0)
                    return -1;
                i = closeIdx;
                continue;
            }
            if (c == '\\' && i + 1 < end)
            {
                if (s[i + 1] == '@')
                    return -1;
                i++;
                continue;
            }
            if (c == '#')
                return -1;
            if (c == '?')
                return i;
        }
        return -1;
    }
}
