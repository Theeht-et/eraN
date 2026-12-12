namespace EraTrans.Core.Models;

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

public sealed record UnresolvedCallStat(string FuncName, int Count);

public sealed record ExtractionDiagnostics(
    int SafeCallFuncCount,
    int SafeCallArgCount,
    int BlockedCallArgCount,
    IReadOnlyList<UnresolvedCallStat> TopUnresolvedCalls,
    int SafeReturnFuncCount = 0,
    int SafeReturnTextCount = 0
);

public sealed record ExtractionBundle(
    IReadOnlyList<ExtractedFunction> Functions,
    IReadOnlyList<ExtractedItem> Items,
    ExtractionDiagnostics? Diagnostics = null
);
