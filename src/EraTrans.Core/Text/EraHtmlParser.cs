using System.Text;

namespace EraTrans.Core.Text;

public enum HtmlNodeKind
{
    Text,
    OpenTag,
    CloseTag,
    SelfClosingTag
}

public sealed record HtmlAttribute(
    string Name,
    string Value,
    char QuoteChar,
    SourceSpan NameSpan,
    SourceSpan ValueSpan,
    bool IsTranslatable);

public sealed record EraHtmlNode(
    HtmlNodeKind Kind,
    string TagName,
    IReadOnlyList<HtmlAttribute> Attributes,
    SourceSpan Span,
    string RawText);

public sealed record HtmlTranslatableSpan(
    string Text,
    SourceSpan AbsoluteSpan,
    bool IsAttribute,
    string? AttributeName = null);

public sealed record EraHtmlParseResult(
    IReadOnlyList<EraHtmlNode> Nodes,
    bool HasUnclosedTag,
    bool HasUnmatchedCloseTag)
{
    public bool HasStructureError => HasUnclosedTag || HasUnmatchedCloseTag;

    public bool HasHtmlTags => Nodes.Any(n => n.Kind != HtmlNodeKind.Text);
}

/// <summary>
/// EraBasic HTML 子集轻量级解析器（参考 rustyera-core erabasic-html 思路）。
/// 精确处理 &lt;button&gt;、&lt;nonbutton&gt;、&lt;font&gt;、&lt;img&gt;、&lt;shape&gt;、&lt;br&gt; 等标签，
/// 支持属性引号/转义/%...%/{...} 内嵌 '&gt;' 不误截断，并区分可译文本（标签体、title）与锁定属性（value/src/color/pos 等）。
/// </summary>
public static class EraHtmlParser
{
    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "br", "img", "shape", "clear"
    };

    private static readonly HashSet<string> TranslatableAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "title"
    };

    public static EraHtmlParseResult Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return new EraHtmlParseResult([], false, false);

        var nodes = new List<EraHtmlNode>();
        var openStack = new Stack<string>();
        bool hasUnmatchedClose = false;

        int i = 0;
        int textStart = 0;

        void FlushText(int endPos)
        {
            if (endPos > textStart)
            {
                nodes.Add(new EraHtmlNode(
                    HtmlNodeKind.Text,
                    string.Empty,
                    [],
                    new SourceSpan(textStart, endPos),
                    text[textStart..endPos]));
            }
            textStart = endPos;
        }

        while (i < text.Length)
        {
            if (text[i] == '<')
            {
                int tagEnd = FindTagClose(text, i + 1);
                if (tagEnd > i + 1 && TryParseTag(text, i, tagEnd, out var node))
                {
                    FlushText(i);
                    nodes.Add(node);

                    if (node.Kind == HtmlNodeKind.OpenTag)
                    {
                        openStack.Push(node.TagName);
                    }
                    else if (node.Kind == HtmlNodeKind.CloseTag)
                    {
                        if (openStack.Count == 0)
                        {
                            hasUnmatchedClose = true;
                        }
                        else if (string.Equals(openStack.Peek(), node.TagName, StringComparison.OrdinalIgnoreCase))
                        {
                            openStack.Pop();
                        }
                        else if (openStack.Any(t => string.Equals(t, node.TagName, StringComparison.OrdinalIgnoreCase)))
                        {
                            // 存在未闭合的中间标签
                            hasUnmatchedClose = true;
                            while (openStack.Count > 0)
                            {
                                string popped = openStack.Pop();
                                if (string.Equals(popped, node.TagName, StringComparison.OrdinalIgnoreCase))
                                    break;
                            }
                        }
                        else
                        {
                            hasUnmatchedClose = true;
                        }
                    }

                    i = tagEnd + 1;
                    textStart = i;
                    continue;
                }
            }

            i++;
        }

        FlushText(text.Length);
        return new EraHtmlParseResult(nodes, openStack.Count > 0, hasUnmatchedClose);
    }

    /// <summary>
    /// 提取规范化的 HTML 结构签名（标签序列 + 排序后的锁定属性），忽略可译文本与 title 属性。
    /// </summary>
    public static List<string> ExtractStructureSignature(string? text)
    {
        var parsed = Parse(text);
        var list = new List<string>();

        foreach (var node in parsed.Nodes)
        {
            if (node.Kind == HtmlNodeKind.Text)
                continue;

            string tag = node.TagName.ToLowerInvariant();
            if (node.Kind == HtmlNodeKind.CloseTag)
            {
                list.Add($"</{tag}>");
                continue;
            }

            var locked = node.Attributes
                .Where(a => !a.IsTranslatable)
                .Select(a => $"{a.Name.ToLowerInvariant()}={a.Value}")
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();

            string suffix = node.Kind == HtmlNodeKind.SelfClosingTag ? "/" : string.Empty;
            string attrPart = locked.Count > 0 ? " " + string.Join(" ", locked) : string.Empty;
            list.Add($"<{tag}{attrPart}{suffix}>");
        }

        return list;
    }

    /// <summary>
    /// 提取 HTML 文本中的所有可译区间（标签体文本与 title 属性值），并映射为绝对行区间。
    /// </summary>
    public static IReadOnlyList<HtmlTranslatableSpan> ExtractTranslatableSpans(string? text, int baseOffset = 0)
    {
        var parsed = Parse(text);
        if (parsed.Nodes.Count == 0)
            return [];

        var result = new List<HtmlTranslatableSpan>();
        foreach (var node in parsed.Nodes)
        {
            if (node.Kind == HtmlNodeKind.Text)
            {
                if (!node.Span.IsEmpty)
                {
                    result.Add(new HtmlTranslatableSpan(
                        node.RawText,
                        new SourceSpan(baseOffset + node.Span.Start, baseOffset + node.Span.End),
                        IsAttribute: false));
                }
            }
            else if (node.Attributes.Count > 0)
            {
                foreach (var attr in node.Attributes)
                {
                    if (attr.IsTranslatable && !attr.ValueSpan.IsEmpty)
                    {
                        result.Add(new HtmlTranslatableSpan(
                            attr.Value,
                            new SourceSpan(baseOffset + attr.ValueSpan.Start, baseOffset + attr.ValueSpan.End),
                            IsAttribute: true,
                            AttributeName: attr.Name));
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// 剥离所有 HTML 标签，仅保留玩家可见文本内容（用于准确计算显示宽度）。
    /// </summary>
    public static string ExtractPlainText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var parsed = Parse(text);
        if (parsed.Nodes.Count == 0)
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        foreach (var node in parsed.Nodes)
        {
            if (node.Kind == HtmlNodeKind.Text)
                sb.Append(node.RawText);
        }
        return sb.ToString();
    }

    private static int FindTagClose(string s, int startAfterLt)
    {
        char quote = '\0';
        bool inPercent = false;
        bool inBrace = false;

        for (int i = startAfterLt; i < s.Length; i++)
        {
            char c = s[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < s.Length)
                {
                    i++;
                    continue;
                }
                if (c == quote)
                    quote = '\0';
                continue;
            }

            if (inPercent)
            {
                if (c == '%') inPercent = false;
                continue;
            }

            if (inBrace)
            {
                if (c == '}') inBrace = false;
                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
                continue;
            }
            if (c == '%')
            {
                inPercent = true;
                continue;
            }
            if (c == '{')
            {
                inBrace = true;
                continue;
            }
            if (c == '<')
            {
                // 遇到新的 '<' 且尚未闭合，说明前面的 '<' 只是普通字符（如 "A < B"）
                return -1;
            }
            if (c == '>')
            {
                return i;
            }
        }

        return -1;
    }

    private static bool TryParseTag(string s, int ltIdx, int gtIdx, out EraHtmlNode node)
    {
        node = default!;
        int pos = ltIdx + 1;
        while (pos < gtIdx && char.IsWhiteSpace(s[pos]))
            pos++;

        if (pos >= gtIdx)
            return false;

        bool isClose = false;
        if (s[pos] == '/')
        {
            isClose = true;
            pos++;
            while (pos < gtIdx && char.IsWhiteSpace(s[pos]))
                pos++;
        }

        int nameStart = pos;
        while (pos < gtIdx && (char.IsLetterOrDigit(s[pos]) || s[pos] == '_' || s[pos] == '-'))
            pos++;

        if (pos == nameStart)
            return false;

        string tagName = s[nameStart..pos];
        if (!char.IsLetter(tagName[0]))
            return false;

        int attrEnd = gtIdx;
        bool explicitSelfClose = false;
        if (!isClose)
        {
            int checkEnd = gtIdx - 1;
            while (checkEnd > pos && char.IsWhiteSpace(s[checkEnd]))
                checkEnd--;
            if (checkEnd >= pos && s[checkEnd] == '/')
            {
                explicitSelfClose = true;
                attrEnd = checkEnd;
            }
        }

        var attrs = isClose ? [] : ParseAttributes(s, pos, attrEnd);
        HtmlNodeKind kind = isClose
            ? HtmlNodeKind.CloseTag
            : (explicitSelfClose || VoidTags.Contains(tagName)
                ? HtmlNodeKind.SelfClosingTag
                : HtmlNodeKind.OpenTag);

        node = new EraHtmlNode(
            kind,
            tagName,
            attrs,
            new SourceSpan(ltIdx, gtIdx + 1),
            s[ltIdx..(gtIdx + 1)]);
        return true;
    }

    private static List<HtmlAttribute> ParseAttributes(string s, int start, int end)
    {
        var attrs = new List<HtmlAttribute>();
        int i = start;

        while (i < end)
        {
            while (i < end && char.IsWhiteSpace(s[i]))
                i++;
            if (i >= end) break;

            int nameStart = i;
            while (i < end && (char.IsLetterOrDigit(s[i]) || s[i] == '_' || s[i] == '-'))
                i++;

            if (i == nameStart)
            {
                i++;
                continue;
            }

            string name = s[nameStart..i];
            var nameSpan = new SourceSpan(nameStart, i);

            while (i < end && char.IsWhiteSpace(s[i]))
                i++;

            if (i < end && s[i] == '=')
            {
                i++;
                while (i < end && char.IsWhiteSpace(s[i]))
                    i++;

                if (i < end && (s[i] == '\'' || s[i] == '"'))
                {
                    char q = s[i];
                    int valStart = i + 1;
                    i++;
                    while (i < end)
                    {
                        if (s[i] == '\\' && i + 1 < end)
                        {
                            i += 2;
                            continue;
                        }
                        if (s[i] == q)
                            break;
                        i++;
                    }
                    int valEnd = i < end ? i : end;
                    if (i < end && s[i] == q) i++;
                    attrs.Add(new HtmlAttribute(
                        name,
                        s[valStart..valEnd],
                        q,
                        nameSpan,
                        new SourceSpan(valStart, valEnd),
                        TranslatableAttributes.Contains(name)));
                }
                else
                {
                    int valStart = i;
                    while (i < end && !char.IsWhiteSpace(s[i]))
                        i++;
                    attrs.Add(new HtmlAttribute(
                        name,
                        s[valStart..i],
                        '\0',
                        nameSpan,
                        new SourceSpan(valStart, i),
                        TranslatableAttributes.Contains(name)));
                }
            }
            else
            {
                attrs.Add(new HtmlAttribute(
                    name,
                    string.Empty,
                    '\0',
                    nameSpan,
                    new SourceSpan(nameSpan.End, nameSpan.End),
                    TranslatableAttributes.Contains(name)));
            }
        }

        return attrs;
    }
}
