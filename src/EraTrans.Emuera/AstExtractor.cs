using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using EraTrans.Core.Models;
using MinorShift.Emuera.Analysis;
using MinorShift.Emuera.Runtime.Script.Data;
using MinorShift.Emuera.Runtime.Script.Statements;
using MinorShift.Emuera.Runtime.Script.Statements.Expression;
using MinorShift.Emuera.Runtime.Script.Statements.Function;
using MinorShift.Emuera.Runtime.Utils;

namespace EraTrans.Emuera;

public sealed record ExtractedFunction(
    string FuncName,
    string RelFile,
    bool IsReachable,
    TranslationTier Tier,
    int LineCount
);

public sealed record ExtractedItem(
    string TextHash,
    string Original,
    TranslationTier Tier,
    TextStage Stage,
    string PlaceholderSig,
    string RelFile,
    string FuncName,
    int LineNo,
    int SpanStart,
    int SpanEnd,
    string CommandKind,
    IReadOnlyList<string> BranchPath,
    string? CsvField,
    string? BlockLabel = null
);

public sealed record ExtractionBundle(
    IReadOnlyList<ExtractedFunction> Functions,
    IReadOnlyList<ExtractedItem> Items,
    ExtractionDiagnostics? Diagnostics = null
);

public sealed partial class AstExtractor
{
    private static readonly HashSet<string> EntryFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "SYSTEM_TITLE", "EVENTFIRST", "EVENTLOAD", "EVENTSHOP", "SHOW_SHOP", "USERSHOP",
        "EVENTBUY", "SHOW_USERCOM", "USERCOM", "EVENTTRAIN", "EVENTCOM", "EVENTCOMEND",
        "EVENTTURNEND", "EVENTEND", "TITLE_LOADGAME"
    };

    private static readonly string[] EntryPrefixes = ["EVENT", "COM", "ABLUP", "SHOW_", "USER", "SYSTEM_"];

    private static readonly HashSet<string> CoreSkeletonRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "SYSTEM_TITLE", "TITLE_LOADGAME", "EVENTFIRST", "EVENTLOAD",
        "SHOW_SHOP", "USERSHOP", "SHOW_USERCOM", "USERCOM", "SYSTEM_AUTOSAVE"
    };

    private const int CoreSkeletonMaxDepth = 2;
    private const int MaxDynamicFanoutForSkeleton = 5;

    private static readonly HashSet<string> SkippedCsvFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "_REPLACE", "VARIABLESIZE", "_DEFAULT", "_FIXED"
    };

    private static readonly HashSet<FunctionCode> StandardPrintCodes =
    [
        FunctionCode.PRINT, FunctionCode.PRINTL, FunctionCode.PRINTW,
        FunctionCode.PRINTC, FunctionCode.PRINTLC,
        FunctionCode.PRINTK, FunctionCode.PRINTKL, FunctionCode.PRINTKW,
        FunctionCode.PRINTD, FunctionCode.PRINTDL, FunctionCode.PRINTDW,
        FunctionCode.PRINTFORM, FunctionCode.PRINTFORML, FunctionCode.PRINTFORMW,
        FunctionCode.PRINTFORMC, FunctionCode.PRINTFORMLC,
        FunctionCode.PRINTFORMK, FunctionCode.PRINTFORMKL, FunctionCode.PRINTFORMKW,
        FunctionCode.PRINTFORMD, FunctionCode.PRINTFORMDL, FunctionCode.PRINTFORMDW,
        FunctionCode.PRINTPLAIN, FunctionCode.PRINTPLAINFORM,
        FunctionCode.PRINTSINGLE, FunctionCode.PRINTSINGLEFORM,
        FunctionCode.REUSELASTLINE, FunctionCode.DRAWLINEFORM
    ];

    private static readonly HashSet<FunctionCode> PrintButtonCodes =
    [
        FunctionCode.PRINTBUTTON, FunctionCode.PRINTBUTTONC, FunctionCode.PRINTBUTTONLC
    ];

    private static readonly HashSet<FunctionCode> HtmlPrintCodes =
    [
        FunctionCode.HTML_PRINT, FunctionCode.HTML_PRINT_ISLAND
    ];

    private static readonly HashSet<FunctionCode> PrintDataCodes =
    [
        FunctionCode.PRINTDATA, FunctionCode.PRINTDATAL, FunctionCode.PRINTDATAW,
        FunctionCode.PRINTDATAK, FunctionCode.PRINTDATAKL, FunctionCode.PRINTDATAKW,
        FunctionCode.PRINTDATAD, FunctionCode.PRINTDATADL, FunctionCode.PRINTDATADW,
        FunctionCode.STRDATA
    ];

    private static readonly HashSet<FunctionCode> DataSubLineCodes =
    [
        FunctionCode.DATA, FunctionCode.DATAFORM, FunctionCode.DATALIST,
        FunctionCode.ENDLIST, FunctionCode.ENDDATA
    ];

    [GeneratedRegex(@"[\u3040-\u309f\u30a0-\u30ff\u4e00-\u9fff]")]
    private static partial Regex JapaneseCharRegex();

    [GeneratedRegex(@"^[\s\u3000│┃─━┌┐└┘├┤┬┴┼╭╮╯╰／＼＿￣｜─\-_=+*#.:,;!?^~`'""()\[\]{}<>/\\|]+$")]
    private static partial Regex AsciiArtOnlyRegex();

    [GeneratedRegex(@"%[^%]+%|\{[^}]+\}|\\@[^@]+\\@")]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"""[^""]*""")]
    private static partial Regex QuotedLiteralInPlaceholderRegex();

    [GeneratedRegex(@"%[^%]+%|\{[^}]+\}")]
    private static partial Regex NestedPlaceholderRegex();

    [GeneratedRegex(@"^@([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)")]
    private static partial Regex FuncDefRegex();

    [GeneratedRegex(@"^(?:CALL|CALLFORM|JUMP|JUMPFORM|TRYCALL|TRYCALLFORM|TRYCCALL|TRYCCALLFORM|TRYJUMP|TRYJUMPFORM|CALLEVENT|CALLF|CALLFORMF)\s+([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CallTargetRegex();

    [GeneratedRegex(@"^(?:CALLFORM|JUMPFORM|TRYCALLFORM|TRYCCALLFORM|TRYJUMPFORM|CALLFORMF)\s+([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]{3,})[{％%]", RegexOptions.IgnoreCase)]
    private static partial Regex DynamicCallPrefixRegex();

    [GeneratedRegex(@"^(PRINT(?:FORM|FORMW|FORML|FORMLC|PLAINFORM|PLAIN|SINGLEFORM|SINGLE|BUTTONLC|BUTTONC|BUTTON|W|L|C|S|V|D|K|DATA|DATAL)?|HTML_PRINT|DRAWLINEFORM|REUSELASTLINE|DATAFORM|DATA)\b(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex PrintCmdRegex();

    static AstExtractor()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public ExtractionBundle ExtractFromGame(string gameDirectory)
    {
        if (!Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDirectory}");

        string erbRoot = ResolveSubDir(gameDirectory, "ERB");
        string csvRoot = ResolveSubDir(gameDirectory, "CSV");

        var outFuncs = new List<ExtractedFunction>();
        var outItems = new List<ExtractedItem>();
        ExtractionDiagnostics? lastDiagnostics = null;

        bool astSucceeded = false;
        if (Directory.Exists(erbRoot) && Directory.Exists(csvRoot))
        {
            astSucceeded = TryExtractWithEmueraAst(gameDirectory, erbRoot, outFuncs, outItems, out lastDiagnostics);
        }

        if (!astSucceeded && Directory.Exists(erbRoot))
        {
            ExtractErbWithRegexFallback(gameDirectory, erbRoot, outFuncs, outItems);
        }

        if (Directory.Exists(csvRoot))
        {
            ExtractCsvEntries(gameDirectory, csvRoot, outItems);
        }

        return new ExtractionBundle(outFuncs, outItems, lastDiagnostics);
    }

    private bool TryExtractWithEmueraAst(
        string gameDirectory,
        string erbRoot,
        List<ExtractedFunction> outFuncs,
        List<ExtractedItem> outItems,
        out ExtractionDiagnostics? diagnostics)
    {
        bool inspected = false;
        ExtractionDiagnostics? localDiag = null;
        var lineCache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        string[] GetLines(string fullPath)
        {
            if (!lineCache.TryGetValue(fullPath, out var lines))
            {
                lines = File.Exists(fullPath) ? ReadGameLines(fullPath) : [];
                lineCache[fullPath] = lines;
            }
            return lines;
        }

        string ResolveErbFullPath(ScriptPosition? pos)
        {
            if (pos == null || string.IsNullOrEmpty(pos.Value.Filename))
                return string.Empty;

            string rawPath = pos.Value.Filename.Replace('\\', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(rawPath) && File.Exists(rawPath))
                return rawPath;

            string trimmed = rawPath.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fromRoot = Path.DirectorySeparatorChar + trimmed;
            if (File.Exists(fromRoot))
                return fromRoot;

            string fullPath = Path.Combine(erbRoot, trimmed);
            if (!File.Exists(fullPath))
                fullPath = ResolveCaseInsensitivePath(erbRoot, trimmed);
            return fullPath;
        }

        string GetRawLine(ScriptPosition? pos)
        {
            if (pos == null || pos.Value.LineNo <= 0)
                return string.Empty;

            string fullPath = ResolveErbFullPath(pos);
            if (string.IsNullOrEmpty(fullPath))
                return string.Empty;

            var lines = GetLines(fullPath);
            int idx = pos.Value.LineNo - 1;
            return idx >= 0 && idx < lines.Length ? lines[idx] : string.Empty;
        }

        string GetRelFile(ScriptPosition? pos)
        {
            string fullPath = ResolveErbFullPath(pos);
            if (string.IsNullOrEmpty(fullPath))
                return string.Empty;

            return Path.GetRelativePath(gameDirectory, fullPath).Replace('\\', '/');
        }

        EmueraAnalyzer.AnalyzeAndInspect(gameDirectory, (_, _, labelDic, _) =>
        {
            if (labelDic == null)
                return;

            var allLabels = labelDic.GetAllLabels(false);
            if (allLabels.Count == 0)
                return;

            inspected = true;

            var funcMeta = new Dictionary<string, (string RelFile, int LineCount, bool IsEvent)>(StringComparer.OrdinalIgnoreCase);
            var callEdges = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var dynamicCallPrefixes = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            var (safeCallMap, unsafeCallMap) = SafeCallAnalyzer.Analyze(
                allLabels, GetRawLine, StandardPrintCodes, HtmlPrintCodes, PrintButtonCodes);
            var safeReturnFuncs = SafeReturnAnalyzer.AnalyzeSafeDisplayReturnFunctions(
                allLabels, GetRawLine, StandardPrintCodes, HtmlPrintCodes, PrintButtonCodes, DataSubLineCodes);
            int safeCallArgCount = 0;
            int blockedCallArgCount = 0;
            int safeReturnTextCount = 0;
            var unresolvedCalls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var label in allLabels)
            {
                string fn = label.LabelName;
                string rel = GetRelFile(label.Position);
                callEdges.TryAdd(fn, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                dynamicCallPrefixes.TryAdd(fn, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

                int count = 1;
                LogicalLine? cur = label.NextLine;
                while (cur != null && cur is not NullLine && cur is not FunctionLabelLine)
                {
                    count++;
                    if (cur is InstructionLine instr)
                    {
                        CollectCallTargets(instr, callEdges[fn], dynamicCallPrefixes[fn], GetRawLine(instr.Position));
                    }
                    cur = cur.NextLine;
                }

                if (funcMeta.TryGetValue(fn, out var existing))
                {
                    funcMeta[fn] = (existing.RelFile, existing.LineCount + count, existing.IsEvent || label.IsEvent);
                }
                else
                {
                    funcMeta[fn] = (rel, count, label.IsEvent);
                }
            }

            var reachable = ComputeReachableFunctions(funcMeta.Keys, callEdges, fn => funcMeta[fn].IsEvent, dynamicCallPrefixes);
            var skeletonDepths = ComputeSkeletonDepths(funcMeta.Keys, callEdges, dynamicCallPrefixes);

            foreach (var (fn, (rel, lineCount, _)) in funcMeta)
            {
                bool isReach = reachable.Contains(fn);
                int? depth = skeletonDepths.TryGetValue(fn, out int d) ? d : null;
                outFuncs.Add(new ExtractedFunction(fn, rel, isReach, ClassifyTier(rel, isReach, depth), lineCount));
            }

            foreach (var label in allLabels)
            {
                string fn = label.LabelName;
                string rel = GetRelFile(label.Position);
                bool isReach = reachable.Contains(fn);
                int? depth = skeletonDepths.TryGetValue(fn, out int d) ? d : null;
                TranslationTier ftier = ClassifyTier(rel, isReach, depth);
                int totalLines = funcMeta[fn].LineCount;
                bool splitLarge = totalLines > 300;

                Dictionary<int, List<ReturnTextSpan>>? safeReturnByLine = null;
                if (safeReturnFuncs.Contains(fn))
                {
                    safeReturnByLine = new Dictionary<int, List<ReturnTextSpan>>();
                    foreach (var (ln, sp) in SafeReturnAnalyzer.ExtractSafeFunctionReturns(label, GetRawLine))
                    {
                        if (!safeReturnByLine.TryGetValue(ln, out var list))
                        {
                            list = [];
                            safeReturnByLine[ln] = list;
                        }
                        list.Add(sp);
                    }
                }

                var branchStack = new Stack<string>();
                string? currentBlock = null;
                string? pendingSif = null;

                LogicalLine? cur = label.NextLine;
                while (cur != null && cur is not NullLine && cur is not FunctionLabelLine)
                {
                    if (cur is not InstructionLine instr || instr.Position == null)
                    {
                        cur = cur.NextLine;
                        continue;
                    }

                    var code = instr.FunctionCode;

                    if (code == FunctionCode.SIF)
                    {
                        string rawSif = GetRawLine(instr.Position).Trim();
                        pendingSif = string.IsNullOrEmpty(rawSif) ? "SIF" : rawSif;
                        cur = cur.NextLine;
                        continue;
                    }

                    if (UpdateAstBranchStack(code, GetRawLine(instr.Position).Trim(), branchStack, splitLarge, ref currentBlock))
                    {
                        pendingSif = null;
                        cur = cur.NextLine;
                        continue;
                    }

                    if (DataSubLineCodes.Contains(code))
                    {
                        cur = cur.NextLine;
                        continue;
                    }

                    var branchItems = pendingSif != null
                        ? branchStack.Reverse().Append(pendingSif)
                        : branchStack.Reverse();
                    var branchPath = BuildCollapsedBranchPath(branchItems);
                    pendingSif = null;

                    if (PrintDataCodes.Contains(code))
                    {
                        if (instr.dataList != null)
                        {
                            foreach (var group in instr.dataList)
                            {
                                foreach (var dataLine in group)
                                {
                                    if (dataLine.Position == null) continue;
                                    string rawData = GetRawLine(dataLine.Position);
                                    var (payload, spanStart, spanEnd) = ExtractPayloadAfterKeyword(rawData, dataLine.FunctionCode.ToString());
                                    AddErbItemIfTranslatable(
                                        outItems,
                                        payload,
                                        ftier,
                                        GetRelFile(dataLine.Position),
                                        fn,
                                        dataLine.Position.Value.LineNo,
                                        spanStart,
                                        spanEnd,
                                        dataLine.FunctionCode.ToString().ToUpperInvariant(),
                                        branchPath,
                                        splitLarge ? currentBlock : null);
                                }
                            }
                        }
                    }
                    else if (PrintButtonCodes.Contains(code))
                    {
                        string rawLine = GetRawLine(instr.Position);
                        var (payload, spanStart, spanEnd) = ExtractPrintButtonPayload(instr, rawLine);
                        AddErbItemIfTranslatable(
                            outItems,
                            payload,
                            ftier,
                            rel,
                            fn,
                            instr.Position.Value.LineNo,
                            spanStart,
                            spanEnd,
                            code.ToString().ToUpperInvariant(),
                            branchPath,
                            splitLarge ? currentBlock : null);
                    }
                    else if (HtmlPrintCodes.Contains(code))
                    {
                        string rawLine = GetRawLine(instr.Position);
                        var (payload, spanStart, spanEnd) = ExtractHtmlPrintPayload(instr, rawLine);
                        AddErbItemIfTranslatable(
                            outItems,
                            payload,
                            ftier,
                            rel,
                            fn,
                            instr.Position.Value.LineNo,
                            spanStart,
                            spanEnd,
                            code.ToString().ToUpperInvariant(),
                            branchPath,
                            splitLarge ? currentBlock : null);
                    }
                    else if (StandardPrintCodes.Contains(code))
                    {
                        string rawLine = GetRawLine(instr.Position);
                        var (payload, spanStart, spanEnd) = ExtractPayloadAfterKeyword(rawLine, code.ToString());
                        AddErbItemIfTranslatable(
                            outItems,
                            payload,
                            ftier,
                            rel,
                            fn,
                            instr.Position.Value.LineNo,
                            spanStart,
                            spanEnd,
                            code.ToString().ToUpperInvariant(),
                            branchPath,
                            splitLarge ? currentBlock : null);
                    }
                    else if (code is FunctionCode.CALL or FunctionCode.CALLFORM or FunctionCode.TRYCALL or FunctionCode.TRYCALLFORM
                        or FunctionCode.TRYCCALL or FunctionCode.TRYCCALLFORM or FunctionCode.CALLF or FunctionCode.CALLFORMF)
                    {
                        string rawLine = GetRawLine(instr.Position);
                        var (callee, argSpans) = SafeCallAnalyzer.ExtractCallQuotedArgs(rawLine);
                        if (!string.IsNullOrEmpty(callee) && argSpans.Count > 0)
                        {
                            foreach (var a in argSpans)
                            {
                                if (!JapaneseCharRegex().IsMatch(a.Payload) || IsNoiseOrAsciiArt(a.Payload))
                                    continue;
                                if (safeCallMap.TryGetValue(callee, out var safeIdx) && safeIdx.Contains(a.ArgIndex))
                                {
                                    safeCallArgCount++;
                                    AddErbItemIfTranslatable(
                                        outItems,
                                        a.Payload,
                                        ftier,
                                        rel,
                                        fn,
                                        instr.Position.Value.LineNo,
                                        a.SpanStart,
                                        a.SpanEnd,
                                        "SAFE_CALL_ARG",
                                        branchPath,
                                        splitLarge ? currentBlock : null);
                                }
                                else if (unsafeCallMap.TryGetValue(callee, out var badIdx) && badIdx.Contains(a.ArgIndex))
                                {
                                    blockedCallArgCount++;
                                }
                                else
                                {
                                    unresolvedCalls[callee] = unresolvedCalls.GetValueOrDefault(callee) + 1;
                                }
                            }
                        }
                    }

                    else if (safeReturnByLine != null && safeReturnByLine.TryGetValue(instr.Position.Value.LineNo, out var retSpans))
                    {
                        foreach (var sp in retSpans)
                        {
                            if (!JapaneseCharRegex().IsMatch(sp.Payload) || IsNoiseOrAsciiArt(sp.Payload))
                                continue;
                            safeReturnTextCount++;
                            AddErbItemIfTranslatable(
                                outItems,
                                sp.Payload,
                                ftier,
                                rel,
                                fn,
                                instr.Position.Value.LineNo,
                                sp.SpanStart,
                                sp.SpanEnd,
                                sp.CommandKind,
                                branchPath,
                                splitLarge ? currentBlock : null);
                        }
                    }

                    cur = cur.NextLine;
                }
            }
            localDiag = new ExtractionDiagnostics(
                SafeCallFuncCount: safeCallMap.Count,
                SafeCallArgCount: safeCallArgCount,
                BlockedCallArgCount: blockedCallArgCount,
                TopUnresolvedCalls: unresolvedCalls
                    .OrderByDescending(kv => kv.Value)
                    .Take(10)
                    .Select(kv => new UnresolvedCallStat(kv.Key, kv.Value))
                    .ToList(),
                SafeReturnFuncCount: safeReturnFuncs.Count,
                SafeReturnTextCount: safeReturnTextCount);
        });

        diagnostics = localDiag;
        return inspected;
    }

    private static void CollectCallTargets(InstructionLine instr, HashSet<string> targets, HashSet<string> dynamicPrefixes, string rawLine)
    {
        if (instr.Argument is SpCallArgment callArg)
        {
            if (callArg.CallFunc?.TopLabel != null)
                targets.Add(callArg.CallFunc.TopLabel.LabelName);
            else if (callArg.FuncnameTerm is SingleStrTerm sst)
                targets.Add(sst.Str);
        }
        else if (instr.Argument is SpCallFArgment callFArg)
        {
            if (callFArg.FuncnameTerm is SingleStrTerm sst)
                targets.Add(sst.Str);
        }

        if (instr.callList != null)
        {
            foreach (var sub in instr.callList)
            {
                if (sub.Argument is SpCallArgment subArg)
                {
                    if (subArg.CallFunc?.TopLabel != null)
                        targets.Add(subArg.CallFunc.TopLabel.LabelName);
                    else if (subArg.FuncnameTerm is SingleStrTerm sst)
                        targets.Add(sst.Str);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(rawLine))
        {
            string trimmed = rawLine.Trim();
            var dm = DynamicCallPrefixRegex().Match(trimmed);
            if (dm.Success)
            {
                dynamicPrefixes.Add(dm.Groups[1].Value);
            }
            else
            {
                var cm = CallTargetRegex().Match(trimmed);
                if (cm.Success)
                    targets.Add(cm.Groups[1].Value);
            }
        }
    }

    private static (string Payload, int SpanStart, int SpanEnd) ExtractPayloadAfterKeyword(string rawLine, string keyword)
    {
        if (string.IsNullOrEmpty(rawLine))
            return (string.Empty, 0, 0);

        int leading = 0;
        while (leading < rawLine.Length && char.IsWhiteSpace(rawLine[leading]))
            leading++;

        int start = leading;
        if (rawLine.AsSpan(leading).StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
            start = leading + keyword.Length;

        while (start < rawLine.Length && char.IsWhiteSpace(rawLine[start]))
            start++;

        int end = rawLine.Length;
        while (end > start && char.IsWhiteSpace(rawLine[end - 1]))
            end--;

        return (rawLine[start..end], start, end);
    }

    private static (string Payload, int SpanStart, int SpanEnd) ExtractPrintButtonPayload(InstructionLine instr, string rawLine)
    {
        if (instr.Argument is SpButtonArgument btnArg && btnArg.PrintStrTerm is SingleStrTerm sst)
        {
            string str = sst.Str;
            int idx = !string.IsNullOrEmpty(str) ? rawLine.IndexOf(str, StringComparison.Ordinal) : -1;
            if (idx >= 0)
                return (str, idx, idx + str.Length);
        }

        var (afterCmd, baseStart, _) = ExtractPayloadAfterKeyword(rawLine, instr.FunctionCode.ToString());
        string firstArg = ExtractFirstTopLevelArg(afterCmd);
        string unquoted = UnquoteEraString(firstArg);
        int pos = !string.IsNullOrEmpty(unquoted) ? rawLine.IndexOf(unquoted, baseStart, StringComparison.Ordinal) : -1;
        return pos >= 0 ? (unquoted, pos, pos + unquoted.Length) : (unquoted, baseStart, baseStart + unquoted.Length);
    }

    private static (string Payload, int SpanStart, int SpanEnd) ExtractHtmlPrintPayload(InstructionLine instr, string rawLine)
    {
        if (instr.Argument is SpHtmlPrint htmlArg)
        {
            if (htmlArg.IsConst && !string.IsNullOrEmpty(htmlArg.ConstStr))
            {
                int idx = rawLine.IndexOf(htmlArg.ConstStr, StringComparison.Ordinal);
                if (idx >= 0)
                    return (htmlArg.ConstStr, idx, idx + htmlArg.ConstStr.Length);
            }
            if (htmlArg.Str is SingleStrTerm sst)
            {
                int idx = rawLine.IndexOf(sst.Str, StringComparison.Ordinal);
                if (idx >= 0)
                    return (sst.Str, idx, idx + sst.Str.Length);
            }
        }

        var (afterCmd, baseStart, _) = ExtractPayloadAfterKeyword(rawLine, instr.FunctionCode.ToString());
        string firstArg = ExtractFirstTopLevelArg(afterCmd);
        string unquoted = UnquoteEraString(firstArg);
        int pos = !string.IsNullOrEmpty(unquoted) ? rawLine.IndexOf(unquoted, baseStart, StringComparison.Ordinal) : -1;
        return pos >= 0 ? (unquoted, pos, pos + unquoted.Length) : (unquoted, baseStart, baseStart + unquoted.Length);
    }

    private static string ExtractFirstTopLevelArg(string exprList)
    {
        bool inQuotes = false;
        int parenDepth = 0;
        for (int i = 0; i < exprList.Length; i++)
        {
            char c = exprList[i];
            if (c == '\\' && inQuotes && i + 1 < exprList.Length)
            {
                i++;
                continue;
            }
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes)
            {
                if (c == '(') parenDepth++;
                else if (c == ')' && parenDepth > 0) parenDepth--;
                else if (c == ',' && parenDepth == 0)
                    return exprList[..i].Trim();
            }
        }
        return exprList.Trim();
    }

    private static string UnquoteEraString(string s)
    {
        string trimmed = s.Trim();
        if (trimmed.StartsWith("@\"", StringComparison.Ordinal) && trimmed.EndsWith('"') && trimmed.Length >= 3)
            return trimmed[2..^1];
        if (trimmed.StartsWith('"') && trimmed.EndsWith('"') && trimmed.Length >= 2)
            return trimmed[1..^1];
        return trimmed;
    }

    private static bool UpdateAstBranchStack(
        FunctionCode code,
        string rawTrimmed,
        Stack<string> stack,
        bool trackTopBlock,
        ref string? currentBlock)
    {
        switch (code)
        {
            case FunctionCode.IF:
                stack.Push(rawTrimmed);
                if (trackTopBlock && stack.Count == 1) currentBlock = rawTrimmed;
                return true;
            case FunctionCode.ELSEIF:
            case FunctionCode.ELSE:
                if (stack.Count > 0) stack.Pop();
                stack.Push(rawTrimmed);
                if (trackTopBlock && stack.Count == 1) currentBlock = rawTrimmed;
                return true;
            case FunctionCode.ENDIF:
                if (stack.Count > 0) stack.Pop();
                if (trackTopBlock && stack.Count == 0) currentBlock = null;
                return true;
            case FunctionCode.SELECTCASE:
                stack.Push(rawTrimmed);
                return true;
            case FunctionCode.CASE:
            case FunctionCode.CASEELSE:
                if (stack.Count > 0 && (stack.Peek().StartsWith("CASE ", StringComparison.OrdinalIgnoreCase) ||
                                        stack.Peek().Equals("CASEELSE", StringComparison.OrdinalIgnoreCase)))
                {
                    stack.Pop();
                }
                stack.Push(rawTrimmed);
                if (trackTopBlock) currentBlock = rawTrimmed;
                return true;
            case FunctionCode.ENDSELECT:
                while (stack.Count > 0)
                {
                    string top = stack.Pop();
                    if (top.StartsWith("SELECTCASE ", StringComparison.OrdinalIgnoreCase)) break;
                }
                if (trackTopBlock && stack.Count == 0) currentBlock = null;
                return true;
            default:
                return false;
        }
    }

    private static HashSet<string> ComputeReachableFunctions(
        IEnumerable<string> allFuncs,
        Dictionary<string, HashSet<string>> callEdges,
        Func<string, bool>? extraRootPredicate = null,
        Dictionary<string, HashSet<string>>? dynamicCallPrefixes = null)
    {
        var funcSet = new HashSet<string>(allFuncs, StringComparer.OrdinalIgnoreCase);
        var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        var prefixMatches = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (dynamicCallPrefixes != null)
        {
            foreach (var prefixes in dynamicCallPrefixes.Values)
            {
                foreach (string p in prefixes)
                {
                    prefixMatches.TryAdd(p, new List<string>());
                }
            }
            if (prefixMatches.Count > 0)
            {
                var uniquePrefixes = prefixMatches.Keys.ToArray();
                foreach (string fn in funcSet)
                {
                    foreach (string p in uniquePrefixes)
                    {
                        if (fn.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                            prefixMatches[p].Add(fn);
                    }
                }
            }
        }

        foreach (string fn in funcSet)
        {
            if (EntryFunctions.Contains(fn) ||
                EntryPrefixes.Any(p => fn.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ||
                (extraRootPredicate?.Invoke(fn) ?? false))
            {
                reachable.Add(fn);
                queue.Enqueue(fn);
            }
        }

        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (callEdges.TryGetValue(cur, out var targets))
            {
                foreach (string nxt in targets)
                {
                    if (funcSet.Contains(nxt) && reachable.Add(nxt))
                        queue.Enqueue(nxt);
                }
            }
            if (dynamicCallPrefixes != null && dynamicCallPrefixes.TryGetValue(cur, out var prefixes))
            {
                foreach (string p in prefixes)
                {
                    if (!prefixMatches.TryGetValue(p, out var matched)) continue;
                    foreach (string nxt in matched)
                    {
                        if (reachable.Add(nxt))
                            queue.Enqueue(nxt);
                    }
                }
            }
        }

        return reachable;
    }

    public static Dictionary<string, int> ComputeSkeletonDepths(
        IEnumerable<string> allFuncs,
        Dictionary<string, HashSet<string>> callEdges,
        Dictionary<string, HashSet<string>>? dynamicCallPrefixes = null,
        int maxDepth = CoreSkeletonMaxDepth,
        int maxDynamicFanout = MaxDynamicFanoutForSkeleton)
    {
        var funcSet = new HashSet<string>(allFuncs, StringComparer.OrdinalIgnoreCase);
        var depths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        var prefixMatches = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (dynamicCallPrefixes != null)
        {
            foreach (var prefixes in dynamicCallPrefixes.Values)
            {
                foreach (string p in prefixes)
                    prefixMatches.TryAdd(p, new List<string>());
            }
            if (prefixMatches.Count > 0)
            {
                var uniquePrefixes = prefixMatches.Keys.ToArray();
                foreach (string fn in funcSet)
                {
                    foreach (string p in uniquePrefixes)
                    {
                        if (fn.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                            prefixMatches[p].Add(fn);
                    }
                }
            }
        }

        foreach (string fn in funcSet)
        {
            if (CoreSkeletonRoots.Contains(fn) && depths.TryAdd(fn, 0))
                queue.Enqueue(fn);
        }

        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            int curDepth = depths[cur];
            if (curDepth >= maxDepth) continue;

            if (callEdges.TryGetValue(cur, out var targets))
            {
                foreach (string nxt in targets)
                {
                    if (funcSet.Contains(nxt) && depths.TryAdd(nxt, curDepth + 1))
                        queue.Enqueue(nxt);
                }
            }

            if (dynamicCallPrefixes != null && dynamicCallPrefixes.TryGetValue(cur, out var prefixes))
            {
                foreach (string p in prefixes)
                {
                    if (!prefixMatches.TryGetValue(p, out var matched)) continue;
                    if (matched.Count == 0 || matched.Count > maxDynamicFanout) continue;
                    foreach (string nxt in matched)
                    {
                        if (depths.TryAdd(nxt, curDepth + 1))
                            queue.Enqueue(nxt);
                    }
                }
            }
        }

        return depths;
    }

    private static void AddErbItemIfTranslatable(
        List<ExtractedItem> outItems,
        string payload,
        TranslationTier ftier,
        string relFile,
        string funcName,
        int lineNo,
        int spanStart,
        int spanEnd,
        string commandKind,
        IReadOnlyList<string> branchPath,
        string? blockLabel)
    {
        if (string.IsNullOrEmpty(payload) || !JapaneseCharRegex().IsMatch(payload))
            return;

        bool isNoise = IsNoiseOrAsciiArt(payload);
        TextStage stage = isNoise ? TextStage.Ignored : TextStage.Pending;
        TranslationTier itemTier = isNoise ? TranslationTier.L0_DeadOrNoise : ftier;

        outItems.Add(new ExtractedItem(
            TextHash: ComputeTextHash(payload),
            Original: payload,
            Tier: itemTier,
            Stage: stage,
            PlaceholderSig: ExtractPlaceholderSignature(payload),
            RelFile: relFile,
            FuncName: funcName,
            LineNo: lineNo,
            SpanStart: spanStart,
            SpanEnd: spanEnd,
            CommandKind: commandKind,
            BranchPath: branchPath,
            CsvField: null,
            BlockLabel: blockLabel
        ));
    }

    private void ExtractErbWithRegexFallback(
        string gameDirectory,
        string erbRoot,
        List<ExtractedFunction> outFuncs,
        List<ExtractedItem> outItems)
    {
        var funcDefs = new Dictionary<string, (string RelFile, List<(int LineNo, string Line)> Lines)>(StringComparer.OrdinalIgnoreCase);
        var callEdges = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (string file in Directory.EnumerateFiles(erbRoot, "*.erb", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
        {
            string rel = Path.GetRelativePath(gameDirectory, file).Replace('\\', '/');
            string curFunc = $"__TOPLEVEL__:{rel}";
            funcDefs[curFunc] = (rel, new List<(int, string)>());
            callEdges.TryAdd(curFunc, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            string[] lines = ReadGameLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                string s = raw.Trim();
                if (s.StartsWith(';'))
                {
                    funcDefs[curFunc].Lines.Add((i + 1, raw));
                    continue;
                }

                var fm = FuncDefRegex().Match(s);
                if (fm.Success)
                {
                    curFunc = fm.Groups[1].Value;
                    funcDefs[curFunc] = (rel, new List<(int, string)> { (i + 1, raw) });
                    callEdges.TryAdd(curFunc, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    continue;
                }

                funcDefs[curFunc].Lines.Add((i + 1, raw));
                var cm = CallTargetRegex().Match(s);
                if (cm.Success)
                    callEdges[curFunc].Add(cm.Groups[1].Value);
            }
        }

        var reachable = ComputeReachableFunctions(funcDefs.Keys, callEdges);
        var skeletonDepths = ComputeSkeletonDepths(funcDefs.Keys, callEdges);

        foreach (var (fn, (rel, flines)) in funcDefs)
        {
            bool isReach = reachable.Contains(fn);
            int? depth = skeletonDepths.TryGetValue(fn, out int d) ? d : null;
            TranslationTier ftier = ClassifyTier(rel, isReach, depth);
            outFuncs.Add(new ExtractedFunction(fn, rel, isReach, ftier, flines.Count));

            bool splitLarge = flines.Count > 300;
            var branchStack = new Stack<string>();
            string? currentBlock = null;
            string? pendingSif = null;

            foreach (var (lineNo, raw) in flines)
            {
                string s = raw.Trim();
                if (string.IsNullOrEmpty(s) || s.StartsWith(';')) continue;

                if (s.StartsWith("SIF ", StringComparison.OrdinalIgnoreCase))
                {
                    pendingSif = s;
                    continue;
                }

                if (UpdateBranchStack(s, branchStack, splitLarge, ref currentBlock))
                {
                    pendingSif = null;
                    continue;
                }

                var pm = PrintCmdRegex().Match(s);
                if (!pm.Success)
                {
                    pendingSif = null;
                    continue;
                }

                string cmd = pm.Groups[1].Value.ToUpperInvariant();
                string payload = pm.Groups[2].Value.Trim();
                if (cmd.StartsWith("PRINTBUTTON", StringComparison.Ordinal) || cmd == "HTML_PRINT")
                    payload = UnquoteEraString(ExtractFirstTopLevelArg(payload));

                var branchItems = pendingSif != null
                    ? branchStack.Reverse().Append(pendingSif)
                    : branchStack.Reverse();
                var branchPath = BuildCollapsedBranchPath(branchItems);
                pendingSif = null;

                AddErbItemIfTranslatable(
                    outItems,
                    payload,
                    ftier,
                    rel,
                    fn,
                    lineNo,
                    0,
                    payload.Length,
                    cmd,
                    branchPath,
                    splitLarge ? currentBlock : null);
            }
        }
    }

    private static void ExtractCsvEntries(string gameDirectory, string csvRoot, List<ExtractedItem> outItems)
    {
        foreach (string file in Directory.EnumerateFiles(csvRoot, "*.csv", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
        {
            string fileStem = Path.GetFileNameWithoutExtension(file).ToUpperInvariant();
            if (SkippedCsvFiles.Contains(fileStem))
                continue;

            string rel = Path.GetRelativePath(gameDirectory, file).Replace('\\', '/');
            TranslationTier csvTier = ClassifyTier(rel, isReachable: true);
            bool isChara = fileStem.StartsWith("CHARA", StringComparison.OrdinalIgnoreCase) ||
                           rel.Contains("/Chara/", StringComparison.OrdinalIgnoreCase);
            bool isGameBase = string.Equals(fileStem, "GAMEBASE", StringComparison.OrdinalIgnoreCase);
            string charaNo = ExtractCharaNo(fileStem);

            string[] lines = ReadGameLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                int semi = raw.IndexOf(';');
                string withoutComment = semi >= 0 ? raw[..semi] : raw;
                string trimmed = withoutComment.Trim();
                if (string.IsNullOrEmpty(trimmed))
                    continue;

                string[] cols = trimmed.Split(',');
                if (cols.Length < 2)
                    continue;

                string col0 = cols[0].Trim();
                if (isChara)
                {
                    if (col0 is "番号" or "NO")
                    {
                        charaNo = cols[1].Trim();
                        continue;
                    }

                    (string fieldName, string value)? charaEntry = col0 switch
                    {
                        "名前" or "NAME" => ("NAME", cols[1].Trim()),
                        "呼び名" or "CALLNAME" => ("CALLNAME", cols[1].Trim()),
                        "あだ名" or "NICKNAME" => ("NICKNAME", cols[1].Trim()),
                        "主人の呼び方" or "MASTERNAME" => ("MASTERNAME", cols[1].Trim()),
                        "CSTR" when cols.Length >= 3 => ($"CSTR:{cols[1].Trim()}", cols[2].Trim()),
                        _ => null
                    };

                    if (charaEntry == null || !JapaneseCharRegex().IsMatch(charaEntry.Value.value))
                        continue;

                    string val = charaEntry.Value.value;
                    int spanStart = raw.IndexOf(val, StringComparison.Ordinal);
                    int spanEnd = spanStart >= 0 ? spanStart + val.Length : val.Length;
                    AddCsvItem(outItems, val, csvTier, rel, i + 1, Math.Max(0, spanStart), spanEnd, $"CHARA:{charaNo}:{charaEntry.Value.fieldName}");
                }
                else if (isGameBase)
                {
                    if (col0 is not ("タイトル" or "TITLE" or "作者" or "AUTHOR"))
                        continue;

                    string val = cols[1].Trim();
                    if (!JapaneseCharRegex().IsMatch(val))
                        continue;

                    int spanStart = raw.IndexOf(val, StringComparison.Ordinal);
                    int spanEnd = spanStart >= 0 ? spanStart + val.Length : val.Length;
                    AddCsvItem(outItems, val, csvTier, rel, i + 1, Math.Max(0, spanStart), spanEnd, $"GAMEBASE:{col0}");
                }
                else
                {
                    string val = cols[1].Trim();
                    if (!JapaneseCharRegex().IsMatch(val))
                        continue;

                    int spanStart = raw.IndexOf(val, StringComparison.Ordinal);
                    int spanEnd = spanStart >= 0 ? spanStart + val.Length : val.Length;
                    AddCsvItem(outItems, val, csvTier, rel, i + 1, Math.Max(0, spanStart), spanEnd, $"{fileStem}:{col0}");
                }
            }
        }
    }

    private static void AddCsvItem(
        List<ExtractedItem> outItems,
        string value,
        TranslationTier tier,
        string rel,
        int lineNo,
        int spanStart,
        int spanEnd,
        string csvField)
    {
        bool isNoise = IsNoiseOrAsciiArt(value);
        outItems.Add(new ExtractedItem(
            TextHash: ComputeTextHash(value),
            Original: value,
            Tier: isNoise ? TranslationTier.L0_DeadOrNoise : tier,
            Stage: isNoise ? TextStage.Ignored : TextStage.Pending,
            PlaceholderSig: ExtractPlaceholderSignature(value),
            RelFile: rel,
            FuncName: "__CSV__",
            LineNo: lineNo,
            SpanStart: spanStart,
            SpanEnd: spanEnd,
            CommandKind: "CSV",
            BranchPath: Array.Empty<string>(),
            CsvField: csvField
        ));
    }

    private static string ExtractCharaNo(string fileStem)
    {
        var sb = new StringBuilder();
        foreach (char c in fileStem)
        {
            if (char.IsDigit(c)) sb.Append(c);
            else if (sb.Length > 0) break;
        }
        return sb.Length > 0 ? sb.ToString() : fileStem;
    }

    private static string ResolveCaseInsensitivePath(string root, string relPath)
    {
        string current = root;
        foreach (string part in relPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            string direct = Path.Combine(current, part);
            if (File.Exists(direct) || Directory.Exists(direct))
            {
                current = direct;
                continue;
            }
            string? match = Directory.EnumerateFileSystemEntries(current)
                .FirstOrDefault(e => string.Equals(Path.GetFileName(e), part, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                return Path.Combine(root, relPath);
            current = match;
        }
        return current;
    }

    private static bool UpdateBranchStack(string s, Stack<string> stack, bool trackTopBlock, ref string? currentBlock)
    {
        if (s.StartsWith("IF ", StringComparison.OrdinalIgnoreCase))
        {
            stack.Push(s);
            if (trackTopBlock && stack.Count == 1) currentBlock = s;
            return true;
        }
        if (s.StartsWith("ELSEIF ", StringComparison.OrdinalIgnoreCase) || s.Equals("ELSE", StringComparison.OrdinalIgnoreCase))
        {
            if (stack.Count > 0) stack.Pop();
            stack.Push(s);
            if (trackTopBlock && stack.Count == 1) currentBlock = s;
            return true;
        }
        if (s.Equals("ENDIF", StringComparison.OrdinalIgnoreCase))
        {
            if (stack.Count > 0) stack.Pop();
            if (trackTopBlock && stack.Count == 0) currentBlock = null;
            return true;
        }
        if (s.StartsWith("SELECTCASE ", StringComparison.OrdinalIgnoreCase))
        {
            stack.Push(s);
            return true;
        }
        if (s.StartsWith("CASE ", StringComparison.OrdinalIgnoreCase) || s.Equals("CASEELSE", StringComparison.OrdinalIgnoreCase))
        {
            if (stack.Count > 0 && (stack.Peek().StartsWith("CASE ", StringComparison.OrdinalIgnoreCase) || stack.Peek().Equals("CASEELSE", StringComparison.OrdinalIgnoreCase)))
                stack.Pop();
            stack.Push(s);
            if (trackTopBlock) currentBlock = s;
            return true;
        }
        if (s.Equals("ENDSELECT", StringComparison.OrdinalIgnoreCase))
        {
            while (stack.Count > 0)
            {
                string top = stack.Pop();
                if (top.StartsWith("SELECTCASE ", StringComparison.OrdinalIgnoreCase)) break;
            }
            if (trackTopBlock && stack.Count == 0) currentBlock = null;
            return true;
        }
        return false;
    }

    private static string ResolveSubDir(string root, string target)
    {
        string direct = Path.Combine(root, target);
        if (Directory.Exists(direct)) return direct;
        return Directory.EnumerateDirectories(root)
            .FirstOrDefault(d => string.Equals(Path.GetFileName(d), target, StringComparison.OrdinalIgnoreCase))
            ?? direct;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static string[] ReadGameLines(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        string content;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            content = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            content = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            content = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }
        else
        {
            try
            {
                content = StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                content = Encoding.GetEncoding(932).GetString(bytes);
            }
        }
        return content.Split(["\r\n", "\n"], StringSplitOptions.None);
    }

    public static IReadOnlyList<string> BuildCollapsedBranchPath(IEnumerable<string> activeBranchStack) =>
        activeBranchStack
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Select(b => b.Trim())
            .ToArray();

    public static bool IsNoiseOrAsciiArt(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string trimmed = text.Trim();
        if (!JapaneseCharRegex().IsMatch(trimmed)) return true;
        return AsciiArtOnlyRegex().IsMatch(trimmed);
    }

    public static string ComputeTextHash(string original)
    {
        byte[] bytes = SHA1.HashData(Encoding.UTF8.GetBytes(original));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    public static string ExtractPlaceholderSignature(string text)
    {
        var matches = PlaceholderRegex().Matches(text);
        if (matches.Count == 0) return string.Empty;
        return string.Join("|", matches
            .Select(m => NormalizePlaceholderToken(m.Value))
            .OrderBy(v => v, StringComparer.Ordinal));
    }

    private static string NormalizePlaceholderToken(string token)
    {
        if (token.StartsWith(@"\@", StringComparison.Ordinal) && token.EndsWith(@"\@", StringComparison.Ordinal) && token.Length >= 4)
        {
            string inner = token[2..^2];
            int qIdx = inner.IndexOf('?');
            if (qIdx >= 0)
            {
                string cond = inner[..qIdx].Trim();
                string rest = inner[(qIdx + 1)..];
                int hashIdx = rest.IndexOf('#');
                if (hashIdx >= 0)
                {
                    string tNested = ExtractNestedPlaceholders(rest[..hashIdx]);
                    string fNested = ExtractNestedPlaceholders(rest[(hashIdx + 1)..]);
                    return $@"\@{cond}?{tNested}#{fNested}\@";
                }
                else
                {
                    string tNested = ExtractNestedPlaceholders(rest);
                    return $@"\@{cond}?{tNested}\@";
                }
            }
        }

        return QuotedLiteralInPlaceholderRegex().Replace(token, "\"\"");
    }

    private static string ExtractNestedPlaceholders(string branch)
    {
        var nested = NestedPlaceholderRegex().Matches(branch);
        if (nested.Count == 0) return string.Empty;
        return string.Join(",", nested
            .Select(m => QuotedLiteralInPlaceholderRegex().Replace(m.Value, "\"\""))
            .OrderBy(v => v, StringComparer.Ordinal));
    }

    public static TranslationTier ClassifyTier(string relFile, bool isReachable, int? skeletonDepth = null)
    {
        string norm = relFile.Replace('\\', '/');
        if (!isReachable)
            return TranslationTier.L0_DeadOrNoise;

        if (norm.StartsWith("CSV/", StringComparison.OrdinalIgnoreCase))
        {
            return norm.EndsWith("Str.csv", StringComparison.OrdinalIgnoreCase) ||
                   norm.Contains("/Chara", StringComparison.OrdinalIgnoreCase)
                ? TranslationTier.L3_BulkContentAndKojo
                : TranslationTier.L1_CoreSkeleton;
        }

        if (norm.Contains("口上", StringComparison.Ordinal) ||
            norm.Contains("初期セット", StringComparison.Ordinal) ||
            norm.Contains("/KOJO", StringComparison.OrdinalIgnoreCase))
        {
            return TranslationTier.L3_BulkContentAndKojo;
        }

        if (norm.Contains("/DEBUG/", StringComparison.OrdinalIgnoreCase))
        {
            return TranslationTier.L2_ReachableGameplay;
        }

        if (skeletonDepth is int depth && depth <= CoreSkeletonMaxDepth)
        {
            return TranslationTier.L1_CoreSkeleton;
        }

        return TranslationTier.L2_ReachableGameplay;
    }
}
