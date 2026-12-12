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
                    || EraSafetyRules.KeySinkFuncRegex.IsMatch(raw)
                    || EraSafetyRules.StringMatchKeyFuncRegex.IsMatch(raw)
                    || EraSafetyRules.ColonKeyVarRegex.IsMatch(raw)
                    || EraSafetyRules.QuotedCompareRegex.IsMatch(raw);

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
                        if (!callerIsStringFunc || !EraSafetyRules.SimpleAssignRegex.IsMatch(raw))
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
            string trimmed = EraSafetyRules.StripInlineComment(rawLine).Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            if (instr.FunctionCode == FunctionCode.RETURNF)
            {
                foreach (string v in localVars)
                {
                    if (EraSafetyRules.ContainsIdentifier(trimmed, v))
                        returnedVars.Add(v);
                }
            }
            else if (ControlKeyCodes.Contains(instr.FunctionCode)
                || EraSafetyRules.KeySinkFuncRegex.IsMatch(trimmed)
                || EraSafetyRules.StringMatchKeyFuncRegex.IsMatch(trimmed)
                || EraSafetyRules.ColonKeyVarRegex.IsMatch(trimmed)
                || EraSafetyRules.QuotedCompareRegex.IsMatch(trimmed))
            {
                foreach (string v in localVars)
                {
                    if (EraSafetyRules.ContainsIdentifier(trimmed, v))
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

            string codeOnly = EraSafetyRules.StripInlineComment(rawLine);
            string trimmed = codeOnly.TrimStart();
            int leading = codeOnly.Length - trimmed.Length;
            var am = EraSafetyRules.SimpleAssignRegex.Match(trimmed);
            if (!am.Success) continue;

            string lhs = am.Groups["lhs"].Value.Trim();
            if (!safeReturnedVars.Contains(lhs)) continue;

            string op = am.Groups["op"].Value;
            Group rhsGroup = am.Groups["rhs"];
            string rhsRaw = rhsGroup.Value;
            int rhsBaseOffset = leading + rhsGroup.Index;
            string rhsTrimmed = rhsRaw.Trim();
            int rhsTrimLeft = rhsRaw.Length - rhsRaw.TrimStart().Length;
            int rhsStart = rhsBaseOffset + rhsTrimLeft;
            int rhsEnd = rhsStart + rhsTrimmed.Length;

            if (EraTrans.Core.Text.EraLineSpanScanner.TryUnwrapQuotedLiteral(codeOnly, rhsStart, rhsEnd, out var contentSpan, out _))
            {
                results.Add((lineNo, new ReturnTextSpan(contentSpan.Slice(codeOnly), contentSpan.Start, contentSpan.End, "RETURNF_LOCAL")));
            }
            else if (op == "=" && !rhsTrimmed.Contains('"'))
            {
                // Plain string assignment: LOCALS = こんにちは
                if (rhsEnd > rhsStart)
                    results.Add((lineNo, new ReturnTextSpan(rhsTrimmed, rhsStart, rhsEnd, "RETURNF_LOCAL")));
            }
        }

        return results;
    }

    private static List<ReturnTextSpan> ExtractQuotedSpansAfterKeyword(string rawLine, string keyword, string commandKind)
    {
        var list = new List<ReturnTextSpan>();
        var arg = EraTrans.Core.Text.EraLineSpanScanner.ExtractFirstArgument(rawLine, keyword, stopAtInlineComment: true);
        if (arg is { IsQuoted: true })
        {
            list.Add(new ReturnTextSpan(arg.Content, arg.ContentSpan.Start, arg.ContentSpan.End, commandKind));
        }

        return list;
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


}
