using System.Text.RegularExpressions;
using MinorShift.Emuera.Runtime.Script.Statements;

namespace EraTrans.Emuera;

public sealed record ReturnTextSpan(string Payload, int SpanStart, int SpanEnd, string CommandKind);

internal static partial class SafeReturnAnalyzer
{
    private static readonly HashSet<string> DisplaySemanticTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "TITLE", "DESC", "DESCRIPTION", "MESSAGE", "MSG", "TEXT",
        "HINT", "HELP", "EXPLAIN", "SUMMARY", "CAPTION", "INTRO", "DETAIL"
    };

    private static readonly Regex FuncCallExprRegex = new(
        @"\b([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex DimsDeclRegex = new(
        @"^#DIMS\s+(?:DYNAMIC\s+)?([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AssignStmtRegex = new(
        @"^([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef:]+)\s*('=|\+=|=)\s*(.+)$",
        RegexOptions.Compiled);

    private static readonly Regex KeySinkRegex = new(
        @"\b(?:GETNUM|FINDELEMENT|CSVNAME|CSVCALLNAME|CSVABL|CSVTALENT|CSVBASE|CSVEXP|CSVMARK|CSVCSTR|DT_CREATE|DT_COLUMN_ADD|DT_CELL_GET|DT_CELL_GETS|DT_CELL_SET|DT_SELECT|MAP_CREATE|MAP_GET|MAP_HAS|MAP_SET|XML_DOCUMENT|XML_GET|XML_SET|STRFIND|STRCOUNT|GROUPMATCH|THROW)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ColonKeyVarRegex = new(
        @"\b(?:ABL|EXP|TALENT|CFLAG|FLAG|TFLAG|BASE|MAXBASE|PALAM|JUEL|MARK|SOURCE|EQUIP|TEQUIP|STAIN|ITEM|STR|TSTR|CSTR|RELATION)\s*:",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QuotedCompareRegex = new(
        @"(?:==|!=)\s*""[^""]*""|""[^""]*""\s*(?:==|!=)",
        RegexOptions.Compiled);

    private static readonly HashSet<FunctionCode> ControlKeyCodes =
    [
        FunctionCode.IF, FunctionCode.ELSEIF, FunctionCode.SIF,
        FunctionCode.SELECTCASE, FunctionCode.CASE
    ];

    public static HashSet<string> AnalyzeSafeDisplayReturnFunctions(
        IReadOnlyList<FunctionLabelLine> labels,
        Func<MinorShift.Emuera.Runtime.Utils.ScriptPosition?, string> getRawLine,
        HashSet<FunctionCode> printCodes,
        HashSet<FunctionCode> htmlCodes,
        HashSet<FunctionCode> buttonCodes,
        HashSet<FunctionCode> dataSubCodes)
    {
        var stringFuncs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var funcLines = new Dictionary<string, List<(InstructionLine Instr, string Raw)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var label in labels)
        {
            string fn = label.LabelName;
            if (label.IsMethod && label.MethodType == typeof(string))
            {
                stringFuncs.Add(fn);
            }

            var list = new List<(InstructionLine, string)>();
            LogicalLine? cur = label.NextLine;
            while (cur != null && cur is not NullLine && cur is not FunctionLabelLine)
            {
                if (cur is InstructionLine instr && instr.Position != null)
                {
                    list.Add((instr, getRawLine(instr.Position).Trim()));
                }
                cur = cur.NextLine;
            }
            funcLines[fn] = list;
        }

        if (stringFuncs.Count == 0)
            return [];

        var hasDisplaySink = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasUnsafeSink = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var returnPropEdges = new List<(string CallerFunc, string CalleeFunc)>();

        foreach (var (fn, lines) in funcLines)
        {
            bool callerIsStringFunc = stringFuncs.Contains(fn);

            foreach (var (instr, raw) in lines)
            {
                if (string.IsNullOrEmpty(raw)) continue;

                var calledFuncs = new List<string>();
                foreach (Match m in FuncCallExprRegex.Matches(raw))
                {
                    string target = m.Groups[1].Value;
                    if (stringFuncs.Contains(target))
                        calledFuncs.Add(target);
                }

                if (calledFuncs.Count == 0) continue;

                bool isUiStmt = printCodes.Contains(instr.FunctionCode)
                    || htmlCodes.Contains(instr.FunctionCode)
                    || buttonCodes.Contains(instr.FunctionCode)
                    || dataSubCodes.Contains(instr.FunctionCode);

                bool isReturnf = instr.FunctionCode == FunctionCode.RETURNF;
                bool isUnsafeStmt = ControlKeyCodes.Contains(instr.FunctionCode)
                    || KeySinkRegex.IsMatch(raw)
                    || ColonKeyVarRegex.IsMatch(raw)
                    || QuotedCompareRegex.IsMatch(raw);

                foreach (string callee in calledFuncs)
                {
                    if (isUnsafeStmt)
                    {
                        hasUnsafeSink.Add(callee);
                    }
                    else if (isUiStmt)
                    {
                        hasDisplaySink.Add(callee);
                    }
                    else if (callerIsStringFunc && isReturnf)
                    {
                        returnPropEdges.Add((fn, callee));
                    }
                    else
                    {
                        // Conservatively mark assignments to non-UI / unknown variables as unsafe
                        // unless inside a string function assigning to a local variable
                        if (!callerIsStringFunc || !AssignStmtRegex.IsMatch(raw))
                            hasUnsafeSink.Add(callee);
                        else
                            returnPropEdges.Add((fn, callee));
                    }
                }
            }
        }

        // Propagate 3 hops across #FUNCTIONS return chains
        for (int hop = 0; hop < 3; hop++)
        {
            bool changed = false;
            foreach (var (caller, callee) in returnPropEdges)
            {
                if (hasDisplaySink.Contains(caller) && hasDisplaySink.Add(callee))
                    changed = true;
                if (hasUnsafeSink.Contains(caller) && hasUnsafeSink.Add(callee))
                    changed = true;
            }
            if (!changed) break;
        }

        var safeFuncs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string fn in stringFuncs)
        {
            if (hasUnsafeSink.Contains(fn))
                continue;

            if (hasDisplaySink.Contains(fn) || HasDisplaySemanticToken(fn))
                safeFuncs.Add(fn);
        }

        return safeFuncs;
    }

    public static List<(int LineNo, ReturnTextSpan Span)> ExtractSafeFunctionReturns(
        FunctionLabelLine label,
        Func<MinorShift.Emuera.Runtime.Utils.ScriptPosition?, string> getRawLine)
    {
        var results = new List<(int LineNo, ReturnTextSpan Span)>();
        var localVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "LOCALS"
        };
        for (int i = 0; i <= 9; i++) localVars.Add($"LOCALS:{i}");

        var lines = new List<(InstructionLine? Instr, int LineNo, string RawLine)>();
        int firstBodyLineNo = int.MaxValue;
        LogicalLine? cur = label.NextLine;
        while (cur != null && cur is not NullLine && cur is not FunctionLabelLine)
        {
            if (cur.Position != null)
            {
                if (cur.Position.Value.LineNo < firstBodyLineNo)
                    firstBodyLineNo = cur.Position.Value.LineNo;

                string rawLine = getRawLine(cur.Position);
                string trimmed = rawLine.Trim();
                var dm = DimsDeclRegex.Match(trimmed);
                if (dm.Success)
                    localVars.Add(dm.Groups[1].Value);

                lines.Add((cur as InstructionLine, cur.Position.Value.LineNo, rawLine));
            }
            cur = cur.NextLine;
        }

        // Emuera consumes #DIMS / #FUNCTIONS directives at label parse time, so they are absent from label.NextLine.
        if (label.Position != null && firstBodyLineNo != int.MaxValue)
        {
            string fnFile = label.Position.Value.Filename;
            int startLn = label.Position.Value.LineNo + 1;
            int endLn = Math.Min(firstBodyLineNo - 1, startLn + 60);
            for (int ln = startLn; ln <= endLn; ln++)
            {
                string headerRaw = getRawLine(new MinorShift.Emuera.Runtime.Utils.ScriptPosition(fnFile, ln)).Trim();
                if (headerRaw.StartsWith('@')) break;
                var dm = DimsDeclRegex.Match(headerRaw);
                if (dm.Success)
                    localVars.Add(dm.Groups[1].Value);
            }
        }

        // Identify returned local vars and unsafe local vars
        var returnedVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unsafeVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (instr, _, rawLine) in lines)
        {
            if (instr == null) continue;
            string trimmed = StripInlineComment(rawLine).Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            if (instr.FunctionCode == FunctionCode.RETURNF)
            {
                foreach (string v in localVars)
                {
                    if (ContainsIdentifier(trimmed, v))
                        returnedVars.Add(v);
                }
            }
            else if (ControlKeyCodes.Contains(instr.FunctionCode)
                || KeySinkRegex.IsMatch(trimmed)
                || ColonKeyVarRegex.IsMatch(trimmed)
                || QuotedCompareRegex.IsMatch(trimmed))
            {
                foreach (string v in localVars)
                {
                    if (ContainsIdentifier(trimmed, v))
                        unsafeVars.Add(v);
                }
            }
        }

        var safeReturnedVars = new HashSet<string>(
            returnedVars.Where(v => !unsafeVars.Contains(v)),
            StringComparer.OrdinalIgnoreCase);

        // Extract spans from RETURNF and safe local #DIMS/LOCALS assignments
        foreach (var (instr, lineNo, rawLine) in lines)
        {
            if (instr == null) continue;

            if (instr.FunctionCode == FunctionCode.RETURNF)
            {
                foreach (var span in ExtractQuotedSpansAfterKeyword(rawLine, "RETURNF", "RETURNF"))
                {
                    results.Add((lineNo, span));
                }
                continue;
            }

            if (safeReturnedVars.Count == 0) continue;

            string codeOnly = StripInlineComment(rawLine);
            string trimmed = codeOnly.TrimStart();
            int leading = codeOnly.Length - trimmed.Length;
            var am = AssignStmtRegex.Match(trimmed);
            if (!am.Success) continue;

            string lhs = am.Groups[1].Value.Trim();
            if (!safeReturnedVars.Contains(lhs)) continue;

            string op = am.Groups[2].Value;
            Group rhsGroup = am.Groups[3];
            string rhsRaw = rhsGroup.Value;
            int rhsBaseOffset = leading + rhsGroup.Index;
            string rhsTrimmed = rhsRaw.Trim();
            int rhsTrimLeft = rhsRaw.Length - rhsRaw.TrimStart().Length;

            if (TryGetQuotedSpan(rhsTrimmed, rhsBaseOffset + rhsTrimLeft, out var qSpan))
            {
                results.Add((lineNo, qSpan with { CommandKind = "RETURNF_LOCAL" }));
            }
            else if (op == "=" && !rhsTrimmed.Contains('"'))
            {
                // Plain string assignment: LOCALS = こんにちは
                int spanStart = rhsBaseOffset + rhsTrimLeft;
                int spanEnd = spanStart + rhsTrimmed.Length;
                if (spanEnd > spanStart)
                    results.Add((lineNo, new ReturnTextSpan(rhsTrimmed, spanStart, spanEnd, "RETURNF_LOCAL")));
            }
        }

        return results;
    }

    private static List<ReturnTextSpan> ExtractQuotedSpansAfterKeyword(string rawLine, string keyword, string commandKind)
    {
        var list = new List<ReturnTextSpan>();
        string codeOnly = StripInlineComment(rawLine);
        int leading = 0;
        while (leading < codeOnly.Length && char.IsWhiteSpace(codeOnly[leading])) leading++;

        if (!codeOnly.AsSpan(leading).StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
            return list;

        int pos = leading + keyword.Length;
        while (pos < codeOnly.Length && char.IsWhiteSpace(codeOnly[pos])) pos++;

        string restTrimmed = codeOnly[pos..].TrimEnd();
        if (TryGetQuotedSpan(restTrimmed, pos, out var singleSpan))
        {
            list.Add(singleSpan with { CommandKind = commandKind });
        }

        return list;
    }

    private static bool TryGetQuotedSpan(string trimmedExpr, int exprStartOffset, out ReturnTextSpan span)
    {
        if (trimmedExpr.StartsWith("@\"", StringComparison.Ordinal) && trimmedExpr.EndsWith('"') && trimmedExpr.Length >= 3)
        {
            span = new ReturnTextSpan(trimmedExpr[2..^1], exprStartOffset + 2, exprStartOffset + trimmedExpr.Length - 1, "");
            return true;
        }
        if (trimmedExpr.StartsWith('"') && trimmedExpr.EndsWith('"') && trimmedExpr.Length >= 2)
        {
            span = new ReturnTextSpan(trimmedExpr[1..^1], exprStartOffset + 1, exprStartOffset + trimmedExpr.Length - 1, "");
            return true;
        }
        span = default!;
        return false;
    }

    private static bool HasDisplaySemanticToken(string funcName)
    {
        foreach (string token in funcName.Split('_', StringSplitOptions.RemoveEmptyEntries))
        {
            if (DisplaySemanticTokens.Contains(token))
                return true;
        }
        return false;
    }

    private static string StripInlineComment(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"' && (i == 0 || line[i - 1] != '\\')) inQuotes = !inQuotes;
            else if (c == ';' && !inQuotes) return line[..i];
        }
        return line;
    }

    private static bool ContainsIdentifier(string expr, string ident)
    {
        int idx = expr.IndexOf(ident, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            bool leftOk = idx == 0 || !(char.IsLetterOrDigit(expr[idx - 1]) || expr[idx - 1] == '_');
            int end = idx + ident.Length;
            bool rightOk = end == expr.Length || !(char.IsLetterOrDigit(expr[end]) || expr[end] == '_');
            if (leftOk && rightOk) return true;
            idx = expr.IndexOf(ident, idx + 1, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }
}
