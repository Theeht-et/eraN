using MinorShift.Emuera.Runtime.Script.Data;
using MinorShift.Emuera.Runtime.Script.Parser;
using MinorShift.Emuera.Runtime.Script.Statements;
using MinorShift.Emuera.Runtime.Script.Statements.Expression;
using MinorShift.Emuera.Runtime.Script.Statements.Variable;
using MinorShift.Emuera.Runtime.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MinorShift.Emuera.Headless;

public sealed record BatchTestCase(
    string? CaseId,
    string FuncName,
    IReadOnlyDictionary<string, object?>? VarOverrides = null,
    IReadOnlyList<long>? ForcedRand = null,
    IReadOnlyList<string>? Inputs = null,
    bool UseTitleFlow = false,
    bool AutoEnsureCharacter = true
);

public sealed record BatchRunRequest(
    IReadOnlyList<BatchTestCase> Cases,
    int MaxLineWidthChars = 0,
    int MaxLineWidthPx = 0,
    bool CheckUnresolvedPlaceholders = true,
    IReadOnlyList<string>? CoverageScopeFunctions = null
);

public sealed record BatchIssue(
    string Code,
    string Message,
    string? LineText = null
);

public sealed record BatchCaseFailure(
    string CaseId,
    string FuncName,
    IReadOnlyList<BatchIssue> Issues
);

public sealed record FileUncoveredLines(
    string File,
    IReadOnlyList<int> UncoveredLines
);

public sealed record BatchCoverageReport(
    int TotalExecutableLines,
    int CoveredLinesCount,
    double CoveragePercent,
    IReadOnlyList<FileUncoveredLines> UncoveredByFile
);

public sealed record BatchRunReport(
    int TotalCases,
    int PassedCases,
    int FailedCases,
    double ElapsedMs,
    IReadOnlyList<BatchCaseFailure> Failures,
    BatchCoverageReport Coverage
);

public sealed partial class HeadlessRuntimeSession
{
    private static readonly Regex UnresolvedPercentPlaceholderRegex = new(
        @"%(?=[^%\r\n]*?(?:[:+\-*/()]|CALLNAME|NAME|MASTER|TARGET|PLAYER|ASSI|DAY|TIME|MONEY|FLAG|CFLAG|TALENT|ABL|EXP|MARK|JUEL|BASE|MAXBASE|STR|SAVESTR|RESULTS|RESULT|TSTR|ARGS|LOCAL|LOCALS|^[A-Za-z_][A-Za-z0-9_:]*$))[^%\r\n]{1,64}%",
        RegexOptions.Compiled);

    private readonly HashSet<(string File, int Line)> _coveredLines = [];
    private bool _coverageEnabled;

    public HeadlessStepResult CallFunction(
        string functionName,
        IReadOnlyList<string>? inputs = null,
        IReadOnlyDictionary<string, object?>? localOverrides = null,
        bool autoEnsureCharacter = true)
    {
        EnsureReady();
        if (string.IsNullOrWhiteSpace(functionName))
            throw new ArgumentException("Function name cannot be empty.", nameof(functionName));

        lock (EngineLock)
        {
            _console!.BeginNewStep();
            Action? afterInto = localOverrides is { Count: > 0 }
                ? () => SetVariables(localOverrides, autoEnsureCharacter)
                : null;
            bool found = _process!.CallAndRunFunction(
                functionName.TrimStart('@'),
                inputs,
                err => _console.PrintError(err),
                () => _console.IsRunning = true,
                afterInto);
            if (!found)
                _console.PrintError($"Function not found: @{functionName.TrimStart('@')}");
            return BuildStepResult();
        }
    }

    public void SetVariables(IReadOnlyDictionary<string, object?> overrides, bool autoEnsureCharacter = true)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(overrides);

        lock (EngineLock)
        {
            var exm = GlobalStatic.EMediator;
            var vEval = GlobalStatic.VEvaluator;
            var vData = GlobalStatic.VariableData;

            foreach (var (rawKey, rawVal) in overrides)
            {
                if (string.IsNullOrWhiteSpace(rawKey) || rawVal is null)
                    continue;

                string key = rawKey.Trim();
                var wc = LexicalAnalyzer.Analyse(new CharStream(key), LexEndWith.EoL, LexAnalyzeFlag.None);
                var expr = ExpressionParser.ReduceExpressionTerm(wc, TermEndWith.EoL);
                if (expr is not VariableTerm varTerm)
                    throw new ArgumentException($"Invalid variable override expression: {rawKey}");

                if (autoEnsureCharacter && varTerm.Identifier.IsCharacterData && vData.CharacterList.Count == 0)
                {
                    vEval.AddCharacterFromCsvNo(0);
                    vEval.TARGET = 0;
                }

                object? normalized = NormalizeOverrideValue(rawVal);
                if (normalized is null)
                    continue;

                if (normalized is string strVal)
                {
                    if (varTerm.IsString)
                        varTerm.SetValue(strVal, exm);
                    else if (long.TryParse(strVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedNum))
                        varTerm.SetValue(parsedNum, exm);
                    else
                        throw new ArgumentException($"Cannot assign string '{strVal}' to integer variable '{rawKey}'.");
                }
                else if (normalized is long longVal)
                {
                    if (varTerm.IsInteger)
                        varTerm.SetValue(longVal, exm);
                    else
                        varTerm.SetValue(longVal.ToString(CultureInfo.InvariantCulture), exm);
                }
            }
        }
    }

    public void SetForcedRand(IReadOnlyList<long>? values)
    {
        EnsureReady();
        lock (EngineLock)
        {
            if (values == null || values.Count == 0)
            {
                GlobalStatic.VEvaluator.ForcedRandProvider = null;
                return;
            }

            if (values.Count == 1)
            {
                long fixedVal = values[0];
                GlobalStatic.VEvaluator.ForcedRandProvider = _ => fixedVal;
                return;
            }

            var queue = new Queue<long>(values);
            GlobalStatic.VEvaluator.ForcedRandProvider = _ => queue.Count > 0 ? queue.Dequeue() : null;
        }
    }

    public void EnableCoverageTracking(bool enabled)
    {
        EnsureReady();
        lock (EngineLock)
        {
            _coverageEnabled = enabled;
            _process!.OnLineExecuted = enabled ? RecordExecutedLine : null;
        }
    }

    public void ResetCoverage()
    {
        lock (EngineLock)
        {
            _coveredLines.Clear();
        }
    }

    public IReadOnlyCollection<(string File, int Line)> GetCoveredLines()
    {
        lock (EngineLock)
        {
            return _coveredLines.ToArray();
        }
    }

    public BatchRunReport RunBatch(BatchRunRequest request)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(request);

        lock (EngineLock)
        {
            var sw = Stopwatch.StartNew();
            byte[] baseline = CaptureSnapshot();
            bool prevCoverage = _coverageEnabled;
            _coveredLines.Clear();
            EnableCoverageTracking(true);

            var failures = new List<BatchCaseFailure>();
            int passed = 0;

            try
            {
                for (int i = 0; i < request.Cases.Count; i++)
                {
                    var tc = request.Cases[i];
                    string caseId = string.IsNullOrWhiteSpace(tc.CaseId)
                        ? $"case_{i + 1}_{tc.FuncName}"
                        : tc.CaseId!;

                    RestoreSnapshot(baseline);
                    SetForcedRand(tc.ForcedRand);

                    var issues = new List<BatchIssue>();

                    try
                    {
                        Dictionary<string, object?>? globalOverrides = null;
                        Dictionary<string, object?>? localOverrides = null;
                        if (tc.VarOverrides != null && tc.VarOverrides.Count > 0)
                        {
                            foreach (var (k, v) in tc.VarOverrides)
                            {
                                if (IsFunctionLocalVar(k))
                                {
                                    localOverrides ??= new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                                    localOverrides[k] = v;
                                }
                                else
                                {
                                    globalOverrides ??= new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                                    globalOverrides[k] = v;
                                }
                            }
                        }

                        if (globalOverrides != null)
                            SetVariables(globalOverrides, tc.AutoEnsureCharacter);

                        HeadlessStepResult step;
                        if (tc.UseTitleFlow)
                        {
                            step = BeginTitle();
                            if (tc.Inputs != null)
                            {
                                foreach (string inp in tc.Inputs)
                                {
                                    if (!step.IsWaitingForInput) break;
                                    step = long.TryParse(inp, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num)
                                        ? SendInteger(num)
                                        : SendString(inp);
                                }
                            }
                        }
                        else
                        {
                            step = CallFunction(tc.FuncName, tc.Inputs, localOverrides, tc.AutoEnsureCharacter);
                        }

                        foreach (string err in step.Errors)
                        {
                            issues.Add(new BatchIssue("RUNTIME_ERROR", err));
                        }

                        foreach (string line in step.OutputLines)
                        {
                            if (request.CheckUnresolvedPlaceholders && UnresolvedPercentPlaceholderRegex.IsMatch(line))
                            {
                                issues.Add(new BatchIssue(
                                    "PLACEHOLDER_UNRESOLVED",
                                    $"Unresolved placeholder in output: {line}",
                                    line));
                            }

                            if (request.MaxLineWidthChars > 0)
                            {
                                int charWidth = MeasureDisplayChars(line);
                                if (charWidth > request.MaxLineWidthChars)
                                {
                                    issues.Add(new BatchIssue(
                                        "UI_OVERFLOW",
                                        $"Display width {charWidth} > {request.MaxLineWidthChars} chars",
                                        line));
                                }
                            }

                            if (request.MaxLineWidthPx > 0)
                            {
                                int pxWidth = MeasureDisplayWidth(line);
                                if (pxWidth > request.MaxLineWidthPx)
                                {
                                    issues.Add(new BatchIssue(
                                        "UI_OVERFLOW_PX",
                                        $"Display width {pxWidth}px > {request.MaxLineWidthPx}px",
                                        line));
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        issues.Add(new BatchIssue("RUNTIME_ERROR", ex.Message));
                    }

                    if (issues.Count > 0)
                        failures.Add(new BatchCaseFailure(caseId, tc.FuncName, issues));
                    else
                        passed++;
                }
            }
            finally
            {
                SetForcedRand(null);
                RestoreSnapshot(baseline);
                EnableCoverageTracking(prevCoverage);
            }

            sw.Stop();
            var scopeSet = request.CoverageScopeFunctions is { Count: > 0 }
                ? new HashSet<string>(request.CoverageScopeFunctions.Select(f => f.TrimStart('@')), StringComparer.OrdinalIgnoreCase)
                : null;
            var coverage = BuildCoverageReport(scopeSet);

            return new BatchRunReport(
                TotalCases: request.Cases.Count,
                PassedCases: passed,
                FailedCases: failures.Count,
                ElapsedMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                Failures: failures,
                Coverage: coverage
            );
        }
    }

    private void RecordExecutedLine(LogicalLine line)
    {
        if (line?.Position is not { } pos)
            return;

        if (line is InstructionLine || line is FunctionLabelLine)
        {
            string rel = NormalizeFilePath(pos.Filename);
            _coveredLines.Add((rel, pos.LineNo));
        }
    }

    private BatchCoverageReport BuildCoverageReport(HashSet<string>? scopeFunctions)
    {
        var labelDic = GlobalStatic.LabelDictionary;
        if (labelDic == null)
            return new BatchCoverageReport(0, 0, 0, []);

        var executableByFile = new Dictionary<string, SortedSet<int>>(StringComparer.OrdinalIgnoreCase);

        foreach (FunctionLabelLine label in labelDic.GetAllLabels(false))
        {
            if (scopeFunctions != null && !scopeFunctions.Contains(label.LabelName))
                continue;

            LogicalLine? cur = label.NextLine;
            while (cur != null && cur is not FunctionLabelLine && cur is not NullLine)
            {
                if (cur is InstructionLine inst && inst.Position is { } pos)
                {
                    if (!inst.Function.IsFlowContorol() ||
                        inst.FunctionCode is FunctionCode.RETURN or FunctionCode.RETURNFORM or FunctionCode.RETURNF or FunctionCode.CALL or FunctionCode.JUMP)
                    {
                        string file = NormalizeFilePath(pos.Filename);
                        if (!executableByFile.TryGetValue(file, out var set))
                        {
                            set = [];
                            executableByFile[file] = set;
                        }
                        set.Add(pos.LineNo);
                    }
                }
                cur = cur.NextLine;
            }
        }

        int totalExec = 0;
        int totalCovered = 0;
        var uncoveredList = new List<FileUncoveredLines>();

        foreach (var (file, execLines) in executableByFile.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            totalExec += execLines.Count;
            var uncovered = new List<int>();
            foreach (int ln in execLines)
            {
                if (_coveredLines.Contains((file, ln)))
                    totalCovered++;
                else
                    uncovered.Add(ln);
            }
            if (uncovered.Count > 0)
                uncoveredList.Add(new FileUncoveredLines(file, uncovered));
        }

        double pct = totalExec == 0 ? 100.0 : Math.Round(totalCovered * 100.0 / totalExec, 2);
        return new BatchCoverageReport(totalExec, totalCovered, pct, uncoveredList);
    }

    private string NormalizeFilePath(string? filename)
    {
        if (string.IsNullOrEmpty(filename))
            return string.Empty;
        if (!string.IsNullOrEmpty(_gameDirectory))
        {
            try
            {
                string full = Path.GetFullPath(filename);
                if (full.StartsWith(_gameDirectory, StringComparison.OrdinalIgnoreCase))
                    return Path.GetRelativePath(_gameDirectory, full).Replace('\\', '/');
            }
            catch
            {
                // Ignore invalid path characters
            }
        }
        return filename.Replace('\\', '/');
    }

    private static bool IsFunctionLocalVar(string key)
    {
        string trimmed = key.Trim();
        int colon = trimmed.IndexOf(':');
        string head = (colon >= 0 ? trimmed[..colon] : trimmed).Trim();
        return head.Equals("ARG", StringComparison.OrdinalIgnoreCase)
            || head.Equals("ARGS", StringComparison.OrdinalIgnoreCase)
            || head.Equals("LOCAL", StringComparison.OrdinalIgnoreCase)
            || head.Equals("LOCALS", StringComparison.OrdinalIgnoreCase);
    }

    private static int MeasureDisplayChars(string text)
    {
        int width = 0;
        foreach (char c in text)
        {
            width += (c <= 0x7F || (c >= 0xFF61 && c <= 0xFF9F)) ? 1 : 2;
        }
        return width;
    }

    private static object? NormalizeOverrideValue(object? rawVal)
    {
        if (rawVal is null) return null;
        if (rawVal is JsonElement je)
        {
            return je.ValueKind switch
            {
                JsonValueKind.Number => je.TryGetInt64(out long l) ? l : (long)je.GetDouble(),
                JsonValueKind.String => je.GetString(),
                JsonValueKind.True => 1L,
                JsonValueKind.False => 0L,
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => je.ToString()
            };
        }
        return rawVal switch
        {
            bool b => b ? 1L : 0L,
            int i => (long)i,
            long l => l,
            short s => (long)s,
            double d => (long)d,
            float f => (long)f,
            string str => str,
            _ => rawVal.ToString()
        };
    }
}
