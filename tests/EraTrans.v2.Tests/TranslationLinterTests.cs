using EraTrans.Core.Models;
using EraTrans.Core.Validation;
using EraTrans.Emuera;
using EraTrans.Store;
using Xunit;

namespace EraTrans.v2.Tests;

public sealed class TranslationLinterTests
{
    [Fact]
    public void DisplayWidth_Counts_HalfWidth_FullWidth_And_Strips_Placeholders()
    {
        Assert.Equal(5, TranslationLinter.GetDisplayWidth("Hello"));
        Assert.Equal(4, TranslationLinter.GetDisplayWidth("中文"));
        Assert.Equal(9, TranslationLinter.GetDisplayWidth("HP: 100点"));
        // 动态占位符剥离后仅计算静态文本宽度
        Assert.Equal(6, TranslationLinter.GetStaticDisplayWidth("%CALLNAME:TARGET%你好呀"));
        Assert.Equal(4, TranslationLinter.GetStaticDisplayWidth("{LOCAL}经验"));
    }

    [Fact]
    public void ValidateFormat_Catches_Dangling_Delimiters_And_Raw_Newlines()
    {
        var rawNl = TranslationLinter.ValidateFormat("こんにちは", "你好\n世界", "PRINTL");
        Assert.Contains(rawNl, i => i.Code == "RAW_NEWLINE" && i.Severity == LintSeverity.Error);

        var unclosedPct = TranslationLinter.ValidateFormat("こんにちは", "%CALLNAME:MASTER 你好", "PRINTFORML");
        Assert.Contains(unclosedPct, i => i.Code == "UNCLOSED_PERCENT" && i.Severity == LintSeverity.Error);

        var unbalancedBrace = TranslationLinter.ValidateFormat("{LOCAL}歳", "{LOCAL岁", "PRINTFORML");
        Assert.Contains(unbalancedBrace, i => i.Code == "UNBALANCED_BRACE" && i.Severity == LintSeverity.Error);

        var unclosedTernary = TranslationLinter.ValidateFormat(@"\@TALENT:恋慕?好き#嫌い\@", @"\@TALENT:恋慕?喜欢#讨厌", "PRINTFORML");
        Assert.Contains(unclosedTernary, i => i.Code == "UNCLOSED_TERNARY" && i.Severity == LintSeverity.Error);

        // 非 FORM 的普通 PRINTL 中包含字面量 % 应放行
        var literalPct = TranslationLinter.ValidateFormat("確率50%", "概率50%", "PRINTL");
        Assert.Empty(literalPct);

        // 合法 FORM 字符串与转义 \% 应放行
        var validForm = TranslationLinter.ValidateFormat(@"%CALLNAME:MASTER%の確率50\%", @"%CALLNAME:MASTER%的概率50\%", "PRINTFORML");
        Assert.Empty(validForm);
    }

    [Fact]
    public void LintOccurrence_Is_CommandAware_No_False_Positive_On_Normal_Dialogue()
    {
        // 普通剧情长句（52 宽度 > 44）不应触发 UI_OVERFLOW 误报
        var dialogueIssues = TranslationLinter.LintOccurrence(
            "今日はとてもいい天気ですね、一緒に出かけましょうか。",
            "今天天气真好啊，要不要一起出去走走呢？顺便去买点东西吧。",
            "PRINTFORML");
        Assert.Empty(dialogueIssues);

        // PRINTC 固定栏宽溢出应报 PRINTC_OVERFLOW
        var printCIssues = TranslationLinter.LintOccurrence(
            "[0] 攻撃",
            "[0] 使用超强力必杀技进行连续攻击",
            "PRINTC",
            maxPrintCWidth: 28);
        Assert.Contains(printCIssues, i => i.Code == "PRINTC_OVERFLOW" && i.Severity == LintSeverity.Warning);

        // PRINTBUTTON 过度膨胀应报 BUTTON_EXPANSION
        var btnIssues = TranslationLinter.LintOccurrence(
            "はい",
            "好的，我完全同意并立刻执行这项操作",
            "PRINTBUTTON");
        Assert.Contains(btnIssues, i => i.Code == "BUTTON_EXPANSION" && i.Severity == LintSeverity.Warning);
    }

    [Fact]
    public void SqliteStore_Commit_Rejects_Format_Defects_And_LintTranslations_Reports_Overflow()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"eratrans_lint_test_{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteStore(dbPath);
            var bundle = new ExtractionBundle(
                Functions: [new ExtractedFunction("TEST_FUNC", "ERB/TEST.ERB", true, TranslationTier.L1_CoreSkeleton, 10)],
                Items:
                [
                    new ExtractedItem(
                        TextHash: "h_form",
                        Original: "こんにちは",
                        Tier: TranslationTier.L1_CoreSkeleton,
                        Stage: TextStage.Pending,
                        PlaceholderSig: "",
                        RelFile: "ERB/TEST.ERB",
                        FuncName: "TEST_FUNC",
                        LineNo: 2,
                        SpanStart: 11,
                        SpanEnd: 16,
                        CommandKind: "PRINTFORML",
                        BranchPath: [],
                        CsvField: null),
                    new ExtractedItem(
                        TextHash: "h_printc",
                        Original: "攻撃",
                        Tier: TranslationTier.L1_CoreSkeleton,
                        Stage: TextStage.Pending,
                        PlaceholderSig: "",
                        RelFile: "ERB/TEST.ERB",
                        FuncName: "TEST_FUNC",
                        LineNo: 3,
                        SpanStart: 7,
                        SpanEnd: 9,
                        CommandKind: "PRINTC",
                        BranchPath: [],
                        CsvField: null)
                ]);
            store.SaveExtraction(bundle);

            // 1. 严格提交应拦截未闭合 %
            var badCommit = store.CommitTranslations(
                [new AgentCommitItem("h_form", "你好%CALLNAME:MASTER")],
                strict: true);
            Assert.Equal(0, badCommit.AcceptedCount);
            Assert.Equal(1, badCommit.RejectedCount);
            Assert.Contains("UNCLOSED_PERCENT", badCommit.Rejections[0].Reason);

            // 2. 合法提交 + 超长 PRINTC 提交
            var goodCommit = store.CommitTranslations(
                [
                    new AgentCommitItem("h_form", "你好"),
                    new AgentCommitItem("h_printc", "使用超长名称的特殊物理连续攻击指令")
                ],
                strict: true);
            Assert.Equal(2, goodCommit.AcceptedCount);
            Assert.Equal(0, goodCommit.RejectedCount);

            // 3. 全库 Lint 应检出 PRINTC_OVERFLOW
            var lint = store.LintTranslations(maxPrintCWidth: 28);
            Assert.Equal(2, lint.CheckedOccurrences);
            Assert.Equal(0, lint.ErrorCount);
            Assert.Equal(1, lint.WarningCount);
            Assert.Equal("PRINTC_OVERFLOW", lint.Issues[0].Code);
            Assert.Equal("h_printc", lint.Issues[0].TextHash);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }
}
