using System.Text.Json.Serialization;

namespace EraTrans.Core.Models;

/// <summary>
/// 调用图可达性与优先级分层（L0 自动隔离，L1-L3 按游玩优先级推进）
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TranslationTier
{
    /// <summary>不可达死代码或纯 ASCII Art / 无日文噪点</summary>
    L0_DeadOrNoise = 0,
    /// <summary>核心骨架：标题、系统设置、商店、主界面、基础 CSV</summary>
    L1_CoreSkeleton = 1,
    /// <summary>可达主玩法：战斗、事件、系统提示（含 OLD FILE 中被调用的活函数）</summary>
    L2_ReachableGameplay = 2,
    /// <summary>扩展词库与角色口上：Str.csv、预设、各角色独立口上</summary>
    L3_BulkContentAndKojo = 3
}

public enum TextStage
{
    Ignored = -1,
    Pending = 0,
    Translated = 1,
    Verified = 2
}

/// <summary>
/// 数据库全局去重后的唯一文本词条（不再使用旧版文件路径+序号 Key）
/// </summary>
public sealed record TextEntry(
    string TextHash,
    string Original,
    string Translation,
    TranslationTier Tier,
    TextStage Stage,
    int CharLen,
    string PlaceholderSig
);

/// <summary>
/// 文本在源码中的具体出现位置与轻量语义上下文（专为 AI Agent 理解语境设计）
/// </summary>
public sealed record TextOccurrence(
    long Id,
    string TextHash,
    string RelFile,
    string FuncName,
    int LineNo,
    int SpanStart,
    int SpanEnd,
    string CommandKind,
    IReadOnlyList<string> BranchPath,
    string? CsvField
);

/// <summary>
/// 下发给 AI Agent 的工作块：带折叠条件分支骨架，剥离无用运算/排版代码，巨型函数按 CASE/IF 块切分
/// </summary>
public sealed record AgentWorkChunk(
    string ChunkId,
    string FuncName,
    string RelFile,
    TranslationTier Tier,
    string? BlockLabel,
    int EstimatedTokens,
    IReadOnlyList<AgentWorkItem> Items,
    IReadOnlyList<GlossaryHint> GlossaryHints
);

public sealed record AgentWorkItem(
    string Hash,
    string Original,
    IReadOnlyList<string> BranchPath,
    string? CsvField,
    string CommandKind,
    string? RelFile = null,
    string? FuncName = null
);

public sealed record GlossaryHint(
    string Table,
    string Original,
    string Translation
);

public sealed record GlossaryEntry(
    string Table,
    string Original,
    string Translation,
    bool Verified = false
);

/// <summary>
/// AI Agent 回填负载：仅需 hash 与 translation，写入即自动跨全库传播
/// </summary>
public sealed record AgentCommitItem(
    string Hash,
    string Translation,
    TextStage Stage = TextStage.Translated
);

public sealed record CommitReport(
    int AcceptedCount,
    int RejectedCount,
    int PropagatedOccurrences,
    IReadOnlyList<CommitRejection> Rejections
);

public sealed record CommitRejection(
    string Hash,
    string Reason
);

public sealed record TierStats(
    TranslationTier Tier,
    int TotalUnique,
    int Pending,
    int Translated,
    int Verified,
    int Ignored,
    int PendingChars,
    int DoneChars
);

public sealed record ProjectStatsReport(
    int TotalFunctions,
    int ReachableFunctions,
    int TotalOccurrences,
    int TotalUniqueTexts,
    int PendingUnique,
    int DoneUnique,
    int IgnoredUnique,
    double CompletionPercent,
    IReadOnlyList<TierStats> Tiers
);

public sealed record WriteBackOccurrence(
    string RelFile,
    int LineNo,
    int SpanStart,
    int SpanEnd,
    string Original,
    string Translation
);

public sealed record WriteBackOptions(
    bool PreserveCsvIdentifiers = true,
    bool InjectDisplayNames = true,
    bool CompensateAlignmentPadding = true
);

public sealed record WriteBackReport(
    string OutDir,
    int CopiedFiles,
    int PatchedFiles,
    int AppliedOccurrences,
    int SkippedOccurrences,
    IReadOnlyList<string> Warnings,
    DisplayNameInjectionReport? DisplayNameInjection = null
);

public sealed record DisplayNameInjectionReport(
    int MappedTermCount,
    int ModifiedFileCount,
    int WrappedTokenCount,
    string? HelperFilePath
);

public sealed record EmueraDiagnosticItem(
    int Level,
    string? File,
    int Line,
    string Message
);

public sealed record EmueraVerifyReport(
    bool Success,
    int FileCount,
    long ElapsedMs,
    int Level1Count,
    int Level2Count,
    int Level3Count,
    IReadOnlyList<EmueraDiagnosticItem> SampleDiagnostics
);
