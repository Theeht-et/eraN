using EraTrans.Core.Text;

namespace EraTrans.Core.Validation;

public enum LintSeverity
{
    Warning = 0,
    Error = 1
}

public sealed record LintIssue(
    LintSeverity Severity,
    string Code,
    string Message,
    string? TextHash = null,
    string? RelFile = null,
    string? FuncName = null,
    int LineNo = 0,
    string? CommandKind = null,
    int OriginalWidth = 0,
    int TranslationWidth = 0);

public sealed record LintReport(
    int CheckedOccurrences,
    int ErrorCount,
    int WarningCount,
    IReadOnlyList<LintIssue> Issues);

/// <summary>
/// 本地化翻译静态质检器（零开销、纯托管逻辑，直接集成到 Commit 与 Lint 流程）：
/// 1. 校验格式完整性（禁止单行词条出现原始换行、未闭合 \@...\@、%...% 或 {...}）；
/// 2. 结合指令类型（PRINTC/PRINTLC 等定宽列 vs PRINTBUTTON vs 普通对话）检测显示宽度溢出。
/// </summary>
public static class TranslationLinter
{
    public const int DefaultMaxPrintCWidth = 28;

    private static readonly HashSet<string> FixedColumnCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINTC", "PRINTLC", "PRINTFORMC", "PRINTFORMLC",
        "PRINTBUTTONC", "PRINTBUTTONLC", "PRINTSINGLEC"
    };

    private static readonly HashSet<string> FormLikeCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINTFORM", "PRINTFORML", "PRINTFORMW", "PRINTFORMC", "PRINTFORMLC",
        "PRINTFORMD", "PRINTFORMDL", "PRINTFORMDW", "PRINTFORMS", "PRINTFORMSL",
        "PRINTFORMSW", "HTML_PRINT", "RETURNFORM", "RETURNF", "LOCALS", "RESULTS",
        "STRFORM"
    };

    /// <summary>
    /// 计算字符串在 Emuera 控制台下的精确显示宽度（统一委托给 EraDisplayWidth）。
    /// </summary>
    public static int GetDisplayWidth(string? text) => EraDisplayWidth.GetWidth(text);

    /// <summary>
    /// 剥离 %VAR% / {EXPR} / \@COND?A#B\@ 动态占位符后，测量静态文本部分的显示宽度。
    /// </summary>
    public static int GetStaticDisplayWidth(string? text) => GetStaticDisplayWidth(text, commandKind: null);

    public static int GetStaticDisplayWidth(string? text, string? commandKind)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        string target = !string.IsNullOrWhiteSpace(commandKind) &&
                        commandKind.StartsWith("HTML_PRINT", StringComparison.OrdinalIgnoreCase)
            ? EraHtmlParser.ExtractPlainText(text)
            : text;
        string stripped = EraFormParser.ExtractStaticText(target);
        if (string.IsNullOrWhiteSpace(commandKind) ||
            IsFormLikeCommand(commandKind) ||
            commandKind.StartsWith("HTML_PRINT", StringComparison.OrdinalIgnoreCase))
        {
            stripped = EraFormParser.UnescapeStaticText(stripped);
        }
        return EraDisplayWidth.GetWidth(stripped);
    }

    public static bool IsFixedColumnCommand(string? commandKind) =>
        !string.IsNullOrWhiteSpace(commandKind) && FixedColumnCommands.Contains(commandKind.Trim());

    public static bool IsFormLikeCommand(string? commandKind)
    {
        if (string.IsNullOrWhiteSpace(commandKind)) return false;
        string cmd = commandKind.Trim();
        return FormLikeCommands.Contains(cmd)
            || cmd.StartsWith("PRINTFORM", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 格式完整性校验（用于 Commit 严格拦截与静态 Lint）：
    /// 基于 EraFormParser 检查非法换行、未闭合的 \@、% 和 { }。
    /// </summary>
    public static IReadOnlyList<LintIssue> ValidateFormat(
        string original,
        string translation,
        string? commandKind = null,
        string? textHash = null,
        string? relFile = null,
        string? funcName = null,
        int lineNo = 0)
    {
        var issues = new List<LintIssue>();
        if (string.IsNullOrEmpty(translation))
            return issues;

        // 1. 单行词条中绝不允许出现原始换行符
        if (!original.Contains('\n') && !original.Contains('\r')
            && (translation.Contains('\n') || translation.Contains('\r')))
        {
            issues.Add(new LintIssue(
                LintSeverity.Error,
                "RAW_NEWLINE",
                "Translation contains raw newline characters in a single-line ERB/CSV entry.",
                textHash, relFile, funcName, lineNo, commandKind));
        }

        var origParsed = EraFormParser.Parse(original);
        var transParsed = EraFormParser.Parse(translation);

        // 2. 检查 \@...\@ 三元条件标记是否成对且数量一致
        int origTernaryCount = CountConditionals(origParsed.Segments);
        int transTernaryCount = CountConditionals(transParsed.Segments);
        if (transParsed.HasUnclosedTernary || (origTernaryCount > 0 && transTernaryCount != origTernaryCount))
        {
            issues.Add(new LintIssue(
                LintSeverity.Error,
                "UNCLOSED_TERNARY",
                $"Ternary marker '\\@' count mismatch or unclosed (expected {origTernaryCount} blocks, got {transTernaryCount}, unclosed={transParsed.HasUnclosedTernary}).",
                textHash, relFile, funcName, lineNo, commandKind));
        }

        // 3. 仅在 FORM 类指令（或未指定指令类型但原文含配对占位符）时校验 % 和 { } 配对；
        // 普通 PRINT/PRINTL/PRINTW/CSV 中的 % 属于字面量百分号，不做 FORM 校验
        bool checkFormDelimiters = IsFormLikeCommand(commandKind)
            || (string.IsNullOrWhiteSpace(commandKind) && origParsed.HasDynamicSegments);

        if (checkFormDelimiters)
        {
            if (transParsed.HasUnclosedPercent)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Error,
                    "UNCLOSED_PERCENT",
                    "Unclosed '%' expression delimiter in FORM string.",
                    textHash, relFile, funcName, lineNo, commandKind));
            }

            if (transParsed.HasUnbalancedBrace)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Error,
                    "UNBALANCED_BRACE",
                    "Unbalanced '{' / '}' expression delimiters in FORM string.",
                    textHash, relFile, funcName, lineNo, commandKind));
            }
        }

        // 4. HTML_PRINT 子集结构与锁定属性校验
        if (!string.IsNullOrWhiteSpace(commandKind) &&
            commandKind.StartsWith("HTML_PRINT", StringComparison.OrdinalIgnoreCase))
        {
            var origHtml = EraHtmlParser.Parse(original);
            var trHtml = EraHtmlParser.Parse(translation);
            if (!origHtml.HasStructureError && trHtml.HasStructureError)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Error,
                    "HTML_UNBALANCED_TAG",
                    $"HTML_PRINT contains unclosed or unmatched tags (unclosed={trHtml.HasUnclosedTag}, unmatchedClose={trHtml.HasUnmatchedCloseTag}).",
                    textHash, relFile, funcName, lineNo, commandKind));
            }

            var origSig = EraHtmlParser.ExtractStructureSignature(original);
            var trSig = EraHtmlParser.ExtractStructureSignature(translation);
            if (!origSig.SequenceEqual(trSig, StringComparer.OrdinalIgnoreCase))
            {
                issues.Add(new LintIssue(
                    LintSeverity.Error,
                    "HTML_STRUCTURE_MISMATCH",
                    $"HTML_PRINT structure mismatch: expected [{string.Join(" ", origSig)}], got [{string.Join(" ", trSig)}].",
                    textHash, relFile, funcName, lineNo, commandKind));
            }
        }

        return issues;
    }

    /// <summary>
    /// 综合静态质检（格式错误 + 指令感知的显示宽度溢出检查）。
    /// </summary>
    public static IReadOnlyList<LintIssue> LintOccurrence(
        string original,
        string translation,
        string? commandKind,
        int maxPrintCWidth = DefaultMaxPrintCWidth,
        string? textHash = null,
        string? relFile = null,
        string? funcName = null,
        int lineNo = 0)
    {
        var issues = new List<LintIssue>(ValidateFormat(
            original, translation, commandKind, textHash, relFile, funcName, lineNo));

        if (string.IsNullOrEmpty(translation))
            return issues;

        int origW = GetStaticDisplayWidth(original, commandKind);
        int transW = GetStaticDisplayWidth(translation, commandKind);

        if (IsFixedColumnCommand(commandKind))
        {
            if (transW > maxPrintCWidth && transW > origW + 4)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Warning,
                    "PRINTC_OVERFLOW",
                    $"Fixed-column '{commandKind}' static display width {transW} exceeds limit {maxPrintCWidth} (original={origW}).",
                    textHash, relFile, funcName, lineNo, commandKind, origW, transW));
            }
        }
        else if (string.Equals(commandKind, "PRINTBUTTON", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(commandKind, "CSV", StringComparison.OrdinalIgnoreCase))
        {
            if (origW >= 4 && transW > origW * 2 + 8)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Warning,
                    "BUTTON_EXPANSION",
                    $"'{commandKind}' label display width expanded excessively ({origW} -> {transW}).",
                    textHash, relFile, funcName, lineNo, commandKind, origW, transW));
            }
        }
        else
        {
            // 普通剧情文本允许正常折行，仅拦截极端异常膨胀（如模型重复输出/幻觉）
            if (origW >= 4 && transW > origW * 3 + 40)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Warning,
                    "PROSE_ANOMALY",
                    $"Translation display width ({transW}) is abnormally larger than original ({origW}).",
                    textHash, relFile, funcName, lineNo, commandKind, origW, transW));
            }
        }

        return issues;
    }

    private static int CountConditionals(IReadOnlyList<FormSegment> segments)
    {
        int count = 0;
        foreach (var seg in segments)
        {
            if (seg.Kind == FormSegmentKind.Conditional)
            {
                count++;
                if (seg.ThenSegments != null) count += CountConditionals(seg.ThenSegments);
                if (seg.ElseSegments != null) count += CountConditionals(seg.ElseSegments);
            }
        }
        return count;
    }
}
