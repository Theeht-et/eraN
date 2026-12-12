using EraTrans.Core.Text;
using EraTrans.Core.Validation;
using EraTrans.Emuera;
using Xunit;

namespace EraTrans.v2.Tests;

public sealed class EraDisplayWidthAndFormParserTests
{
    [Theory]
    [InlineData("", 0)]
    [InlineData("abc", 3)]
    [InlineData("界", 2)]
    [InlineData("■", 2)]
    [InlineData("…", 2)]
    [InlineData("γ", 2)]
    [InlineData("о", 2)]
    [InlineData("´", 2)]
    [InlineData("║", 2)]
    [InlineData("▅", 1)]
    [InlineData("◀▶", 2)]
    [InlineData("ﾄ", 1)]
    [InlineData("｡", 1)]
    [InlineData("e\u0301", 1)]
    [InlineData("\u200b", 0)]
    [InlineData("😀", 2)]
    [InlineData("👨‍👩‍👧‍👦", 2)]
    [InlineData("☀", 2)]
    [InlineData("❤", 2)]
    [InlineData("❤❤❤❤", 8)]
    [InlineData("☀\uFE0E❤\uFE0E", 2)]
    [InlineData("☀\uFE0F❤\uFE0F", 4)]
    public void EraDisplayWidth_Matches_Emuera_Console_Column_Rules(string text, int expectedWidth)
    {
        Assert.Equal(expectedWidth, EraDisplayWidth.GetWidth(text));
    }

    [Fact]
    public void EraDisplayWidth_Is_Unified_Between_Linter_And_Compensator()
    {
        string sample = "│HP▅▅ ▶攻击…■❤";
        Assert.Equal(EraDisplayWidth.GetWidth(sample), TranslationLinter.GetDisplayWidth(sample));
        Assert.Equal(EraDisplayWidth.GetWidth(sample), AlignmentPaddingCompensator.GetDisplayWidth(sample));
    }

    [Fact]
    public void EraFormParser_Splits_Width_And_Alignment_Specifiers()
    {
        var parsed = EraFormParser.Parse(@"%CALLNAME:MASTER, 16, LEFT%：{BASE:0, 4, RIGHT}点");
        Assert.False(parsed.HasAnyFormatDefect);
        Assert.True(parsed.HasFixedWidthInterpolation);

        Assert.Equal(4, parsed.Segments.Count);

        var s0 = parsed.Segments[0];
        Assert.Equal(FormSegmentKind.StringInterpolation, s0.Kind);
        Assert.Equal("CALLNAME:MASTER", s0.Expression);
        Assert.Equal("16", s0.WidthSpec);
        Assert.Equal(FormAlignment.Left, s0.Alignment);

        var s1 = parsed.Segments[1];
        Assert.Equal(FormSegmentKind.Text, s1.Kind);
        Assert.Equal("：", s1.RawText);

        var s2 = parsed.Segments[2];
        Assert.Equal(FormSegmentKind.IntInterpolation, s2.Kind);
        Assert.Equal("BASE:0", s2.Expression);
        Assert.Equal("4", s2.WidthSpec);
        Assert.Equal(FormAlignment.Right, s2.Alignment);

        var s3 = parsed.Segments[3];
        Assert.Equal(FormSegmentKind.Text, s3.Kind);
        Assert.Equal("点", s3.RawText);

        Assert.Equal("：点", EraFormParser.ExtractStaticText(@"%CALLNAME:MASTER, 16, LEFT%：{BASE:0, 4, RIGHT}点"));
    }

    [Fact]
    public void EraFormParser_Handles_Escapes_Quotes_And_Nested_Ternary()
    {
        // 引号内的 % 和 # 不应截断外层结构
        string input = @"確率50\% \@ TALENT:恋慕 ? %CALLNAME:MASTER, 10, LEFT%好き # ""#""嫌い \@";
        var parsed = EraFormParser.Parse(input);
        Assert.False(parsed.HasAnyFormatDefect);

        var cond = Assert.Single(parsed.Segments, s => s.Kind == FormSegmentKind.Conditional);
        Assert.Equal("TALENT:恋慕", cond.Condition);
        Assert.NotNull(cond.ThenSegments);
        Assert.Contains(cond.ThenSegments, s => s.Kind == FormSegmentKind.StringInterpolation && s.WidthSpec == "10");
        Assert.NotNull(cond.ElseSegments);

        // 静态文本提取应保留转义后的字面量片段而不包含动态块
        Assert.Equal(@"確率50\% ", EraFormParser.ExtractStaticText(input));
    }

    [Fact]
    public void EraFormParser_Handles_Quotes_Containing_Percent_Inside_Interpolation()
    {
        string input = @"%REPLACE(LOCALS, ""50%"", ""100%"")%完了";
        var parsed = EraFormParser.Parse(input);
        Assert.False(parsed.HasAnyFormatDefect);
        Assert.Equal(2, parsed.Segments.Count);
        Assert.Equal(FormSegmentKind.StringInterpolation, parsed.Segments[0].Kind);
        Assert.Equal("完了", parsed.Segments[1].RawText);
        Assert.Equal(@"%REPLACE(LOCALS, """", """")%", EraTextUtils.ExtractPlaceholderSignature(input));
    }

    [Fact]
    public void TranslationLinter_Detects_Unbalanced_And_Dropped_Ternary_Without_Regex_False_Positives()
    {
        // 原文含三元、译文丢掉三元 -> 报错
        var dropped = TranslationLinter.ValidateFormat(
            @"\@FLAG:0?はい#いいえ\@",
            "是",
            "PRINTFORML");
        Assert.Contains(dropped, i => i.Code == "UNCLOSED_TERNARY");

        // 多余的闭合花括号 -> 报错
        var extraBrace = TranslationLinter.ValidateFormat(
            "{LOCAL}点",
            "{LOCAL}}点",
            "PRINTFORML");
        Assert.Contains(extraBrace, i => i.Code == "UNBALANCED_BRACE");

        // 合法的嵌套引号与转义 \% -> 放行
        var valid = TranslationLinter.ValidateFormat(
            @"成功率50\% %CALLNAME:MASTER, 12, LEFT%",
            @"成功率50\% %CALLNAME:MASTER, 12, LEFT%",
            "PRINTFORML");
        Assert.Empty(valid);
    }

    [Fact]
    public void AlignmentPaddingCompensator_Uses_Accurate_BoxDrawing_And_CP932_Widths()
    {
        // "│…■" 宽度为 2 + 2 + 2 = 6；"│测试" 宽度为 2 + 4 = 6 -> delta = 0，无需增删空格
        string line = "PRINTFORML │…■  | 次の列";
        var (adjusted, consumed) = AlignmentPaddingCompensator.CompensateSpan(
            line,
            spanStart: 11,
            spanEnd: 14,
            original: "│…■",
            translation: "│测试");
        Assert.Equal("│测试", adjusted);
        Assert.Equal(0, consumed);

        // "▶HP▅" 宽度为 1 + 2 + 1 = 4；"▶血" 宽度为 1 + 2 = 3 -> 后续有分栏 "|"，应补 1 个空格
        string line2 = "PRINTFORML ▶HP▅  | 状态";
        var (adjusted2, consumed2) = AlignmentPaddingCompensator.CompensateSpan(
            line2,
            spanStart: 11,
            spanEnd: 15,
            original: "▶HP▅",
            translation: "▶血");
        Assert.Equal("▶血 ", adjusted2);
        Assert.Equal(0, consumed2);
    }

    [Fact]
    public void EraFormParser_Handles_Sequential_Ternaries_With_Question_Mark_Between_Them()
    {
        string orig = @"\@ A ? 1 # 2 \@ 元気? \@ B ? 3 # 4 \@";
        string trans = @"\@ A ? 1 # 2 \@ 还好吗? \@ B ? 3 # 4 \@";

        var parsed = EraFormParser.Parse(orig);
        Assert.False(parsed.HasAnyFormatDefect);
        Assert.Equal(3, parsed.Segments.Count);
        Assert.Equal(FormSegmentKind.Conditional, parsed.Segments[0].Kind);
        Assert.Equal(" 元気? ", parsed.Segments[1].RawText);
        Assert.Equal(FormSegmentKind.Conditional, parsed.Segments[2].Kind);

        Assert.Empty(TranslationLinter.ValidateFormat(orig, trans, "PRINTFORML"));
    }

    [Fact]
    public void EraFormParser_Handles_Odd_DoubleQuote_Inside_Ternary_Branch_Text()
    {
        string orig = @"\@ FLAG:0 ? セリフ"" # 別れ \@";
        string trans = @"\@ FLAG:0 ? 台词"" # 告别 \@";

        var parsed = EraFormParser.Parse(orig);
        Assert.False(parsed.HasAnyFormatDefect);
        var cond = Assert.Single(parsed.Segments, s => s.Kind == FormSegmentKind.Conditional);
        Assert.Equal("FLAG:0", cond.Condition);
        Assert.Equal(@" セリフ"" ", cond.ThenSegments![0].RawText);
        Assert.Equal(" 別れ ", cond.ElseSegments![0].RawText);

        Assert.Empty(TranslationLinter.ValidateFormat(orig, trans, "PRINTFORML"));
    }

    [Fact]
    public void TranslationLinter_GetStaticDisplayWidth_Unescapes_Form_Escapes()
    {
        // FORM 字符串中的 \% 实际渲染为 % (宽度 1)，而非 \% (宽度 2)
        Assert.Equal(3, TranslationLinter.GetStaticDisplayWidth(@"50\%", "PRINTFORML"));
        // 非 FORM 命令中的 \ 是字面量
        Assert.Equal(4, TranslationLinter.GetStaticDisplayWidth(@"50\%", "PRINTL"));
    }

    [Fact]
    public void SqliteStore_CommitTranslations_Allows_NonForm_PrintL_With_Literal_Percent()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"eratrans_nonform_{Guid.NewGuid():N}.db");
        try
        {
            using var store = new EraTrans.Store.SqliteStore(dbPath);
            string orig = "確率50%で成功（100%保証なし）";
            string trans = "概率50%成功（无100%保证）";
            var bundle = new EraTrans.Core.Models.ExtractionBundle(
                Functions: [new EraTrans.Core.Models.ExtractedFunction("TEST_FUNC", "ERB/TEST.ERB", true, EraTrans.Core.Models.TranslationTier.L1_CoreSkeleton, 10)],
                Items:
                [
                    new EraTrans.Core.Models.ExtractedItem(
                        TextHash: "hash_printl_pct",
                        Original: orig,
                        Tier: EraTrans.Core.Models.TranslationTier.L1_CoreSkeleton,
                        Stage: EraTrans.Core.Models.TextStage.Pending,
                        PlaceholderSig: EraTextUtils.ExtractPlaceholderSignature(orig),
                        RelFile: "ERB/TEST.ERB",
                        FuncName: "TEST_FUNC",
                        LineNo: 1,
                        SpanStart: 7,
                        SpanEnd: 7 + orig.Length,
                        CommandKind: "PRINTL",
                        BranchPath: [],
                        CsvField: null)
                ]);
            store.SaveExtraction(bundle);

            var result = store.CommitTranslations(
                [new EraTrans.Core.Models.AgentCommitItem("hash_printl_pct", trans)],
                strict: true);
            Assert.Equal(1, result.AcceptedCount);
            Assert.Equal(0, result.RejectedCount);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }
}
