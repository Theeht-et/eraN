using EraTrans.Core.Models;
using EraTrans.Core.Text;
using EraTrans.Emuera;
using Xunit;

namespace EraTrans.v2.Tests;

public sealed class EraLineSpanScannerTests
{
    [Fact]
    public void ExtractFirstArgument_Avoids_Duplicate_String_Collision_And_Comments()
    {
        // "确认" 同时出现在第1个参数和第2个参数，以及行尾注释中；必须精确命中第1个参数区间
        string line = @"  PRINTBUTTON ""确认"", ""确认"" ; 确认按钮";
        var arg = EraLineSpanScanner.ExtractFirstArgument(line, "PRINTBUTTON");
        Assert.NotNull(arg);
        Assert.True(arg.IsQuoted);
        Assert.False(arg.IsFormString);
        Assert.Equal("确认", arg.Content);
        Assert.Equal(15, arg.ContentSpan.Start);
        Assert.Equal(17, arg.ContentSpan.End);
        Assert.Equal("确认", line[arg.ContentSpan.Start..arg.ContentSpan.End]);
    }

    [Fact]
    public void ExtractFirstArgument_Handles_FormString_EscapedQuotes_And_InlineComment()
    {
        string line = @"HTML_PRINT @""<button value='0'>\""%CALLNAME:MASTER%\""</button>"", 1 ; 按钮";
        var arg = EraLineSpanScanner.ExtractFirstArgument(line, "HTML_PRINT");
        Assert.NotNull(arg);
        Assert.True(arg.IsQuoted);
        Assert.True(arg.IsFormString);
        Assert.Equal(@"<button value='0'>\""%CALLNAME:MASTER%\""</button>", arg.Content);
        Assert.Equal(arg.Content, line[arg.ContentSpan.Start..arg.ContentSpan.End]);
    }

    [Fact]
    public void TryUnwrapQuotedLiteral_Does_Not_Misclassify_Concatenated_Strings()
    {
        string line = @"LOCALS = ""你好"" + ""世界""";
        int rhsStart = line.IndexOf('"');
        bool unwrapped = EraLineSpanScanner.TryUnwrapQuotedLiteral(line, rhsStart, line.Length, out _, out _);
        Assert.False(unwrapped);
    }

    [Fact]
    public void ExtractPayloadAfterKeyword_Preserves_Semicolon_In_PrintCommands()
    {
        string line = "  PRINTFORML こんにちは;世界  ";
        var (payload, start, end) = EraLineSpanScanner.ExtractPayloadAfterKeyword(line, "PRINTFORML");
        Assert.Equal("こんにちは;世界", payload);
        Assert.Equal(payload, line[start..end]);
    }

    [Fact]
    public void StripInlineComment_Handles_Escaped_Backslash_Before_Closing_Quote()
    {
        string line = @"CALL TEST(""abc\\"", 1) ; trailing comment";
        string stripped = EraLineSpanScanner.StripInlineComment(line);
        Assert.Equal(@"CALL TEST(""abc\\"", 1) ", stripped);
    }

    [Fact]
    public void SplitTopLevelArgs_Handles_NestedParens_QuotedComma_And_TrailingComment()
    {
        string line = @"  CALL SHOW_MSG, FUNC(""a,b""), ""你好"" ; 注释""";
        int afterComma = line.IndexOf(',') + 1;
        var args = EraLineSpanScanner.SplitTopLevelArgs(line, afterComma);

        Assert.Equal(2, args.Count);
        Assert.False(args[0].IsQuoted);
        Assert.Equal(@"FUNC(""a,b"")", args[0].RawSpan.Slice(line));

        Assert.True(args[1].IsQuoted);
        Assert.Equal("你好", args[1].Content);
        Assert.Equal("你好", line[args[1].ContentSpan.Start..args[1].ContentSpan.End]);
    }

    [Fact]
    public void AstExtractor_And_SourceWriteBack_Roundtrip_Duplicate_Button_Text_Accurately()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eratrans_span_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB");
        string csvDir = Path.Combine(root, "CSV");
        string outDir = Path.Combine(Path.GetTempPath(), $"eratrans_span_out_{Guid.NewGuid():N}");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        try
        {
            File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,Test\nバージョン,1\n");
            string erbPath = Path.Combine(erbDir, "MAIN.ERB");
            File.WriteAllText(erbPath, """
                @SYSTEM_TITLE
                PRINTBUTTON "開始", "開始" ; 開始ボタン
                HTML_PRINT @"<button value='0'>\"設定\"</button>", 1
                CALL SHOW_MSG, "テスト" ; 呼び出しテスト
                RETURN

                @SHOW_MSG(ARGS)
                PRINTFORML %ARGS%
                RETURN
                """);

            var bundle = new AstExtractor().ExtractFromGame(root);
            var btnItem = Assert.Single(bundle.Items, i => i.CommandKind == "PRINTBUTTON");
            Assert.Equal("開始", btnItem.Original);

            var htmlItem = Assert.Single(bundle.Items, i => i.CommandKind == "HTML_PRINT");
            Assert.Contains("設定", htmlItem.Original);

            var callItem = Assert.Single(bundle.Items, i => i.CommandKind == "SAFE_CALL_ARG");
            Assert.Equal("テスト", callItem.Original);

            var writeItems = new List<WriteBackOccurrence>
            {
                new(btnItem.RelFile, btnItem.LineNo, btnItem.SpanStart, btnItem.SpanEnd, btnItem.Original, "开始"),
                new(htmlItem.RelFile, htmlItem.LineNo, htmlItem.SpanStart, htmlItem.SpanEnd, htmlItem.Original, @"<button value='0'>\""设置\""</button>"),
                new(callItem.RelFile, callItem.LineNo, callItem.SpanStart, callItem.SpanEnd, callItem.Original, "测试")
            };

            var report = new SourceWriteBack().ApplyToDirectory(root, outDir, writeItems);
            Assert.Equal(3, report.AppliedOccurrences);
            Assert.Equal(0, report.SkippedOccurrences);

            string written = File.ReadAllText(Path.Combine(outDir, "ERB", "MAIN.ERB"));
            Assert.Contains(@"PRINTBUTTON ""开始"", ""開始"" ; 開始ボタン", written);
            Assert.Contains(@"HTML_PRINT @""<button value='0'>\""设置\""</button>"", 1", written);
            Assert.Contains(@"CALL SHOW_MSG, ""测试"" ; 呼び出しテスト", written);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
            if (Directory.Exists(outDir))
                Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void ExtractPayloadTextSpans_Maps_Form_And_Ternary_SubSegments_To_Absolute_Line_Spans()
    {
        string line = @"  PRINTFORML %CALLNAME:MASTER%は\@TALENT:恋慕?嬉しそうに#静かに\@微笑んだ";
        var spans = EraLineSpanScanner.ExtractPayloadTextSpans(line, "PRINTFORML");

        Assert.Equal(4, spans.Count);

        Assert.Equal("は", spans[0].Text);
        Assert.False(spans[0].IsInConditional);
        Assert.Null(spans[0].BranchRole);
        Assert.Equal("は", spans[0].AbsoluteSpan.Slice(line));

        Assert.Equal("嬉しそうに", spans[1].Text);
        Assert.True(spans[1].IsInConditional);
        Assert.Equal("then", spans[1].BranchRole);
        Assert.Equal("嬉しそうに", spans[1].AbsoluteSpan.Slice(line));

        Assert.Equal("静かに", spans[2].Text);
        Assert.True(spans[2].IsInConditional);
        Assert.Equal("else", spans[2].BranchRole);
        Assert.Equal("静かに", spans[2].AbsoluteSpan.Slice(line));

        Assert.Equal("微笑んだ", spans[3].Text);
        Assert.False(spans[3].IsInConditional);
        Assert.Null(spans[3].BranchRole);
        Assert.Equal("微笑んだ", spans[3].AbsoluteSpan.Slice(line));
    }

    [Fact]
    public void ExtractFirstArgTextSpans_Handles_PrintButton_FormString_And_Nested_Ternary()
    {
        string line = @"PRINTBUTTON @""%CALLNAME:TARGET%に\@FLAG:0?\@FLAG:1?深く#軽く\@#普通\@話す"", 1 ; 注释";
        var spans = EraLineSpanScanner.ExtractFirstArgTextSpans(line, "PRINTBUTTON");

        Assert.Equal(5, spans.Count);
        Assert.Equal(["に", "深く", "軽く", "普通", "話す"], spans.Select(s => s.Text).ToArray());
        Assert.Equal(new string?[] { null, "then.then", "then.else", "else", null }, spans.Select(s => s.BranchRole).ToArray());

        foreach (var s in spans)
        {
            Assert.Equal(s.Text, s.AbsoluteSpan.Slice(line));
        }

        var topOnly = EraLineSpanScanner.ExtractFirstArgTextSpans(line, "PRINTBUTTON", includeConditionalBranches: false);
        Assert.Equal(["に", "話す"], topOnly.Select(s => s.Text).ToArray());
    }

    [Fact]
    public void SubSegment_AbsoluteSpans_Enable_Partial_Line_WriteBack_Preserving_Form_Syntax()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eratrans_subspan_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB");
        string csvDir = Path.Combine(root, "CSV");
        string outDir = Path.Combine(Path.GetTempPath(), $"eratrans_subspan_out_{Guid.NewGuid():N}");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        try
        {
            File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,Test\nバージョン,1\n");
            string line = @"PRINTFORML %CALLNAME:MASTER%は\@TALENT:恋慕?嬉しそうに#静かに\@微笑んだ";
            File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), $"@SYSTEM_TITLE\n{line}\nRETURN\n");

            var subSpans = EraLineSpanScanner.ExtractPayloadTextSpans(line, "PRINTFORML");
            var translations = new Dictionary<string, string>
            {
                ["は"] = "",
                ["嬉しそうに"] = "开心地",
                ["静かに"] = "平静地",
                ["微笑んだ"] = "笑了"
            };

            var writeItems = subSpans
                .Select(s => new WriteBackOccurrence(
                    "ERB/MAIN.ERB",
                    LineNo: 2,
                    s.AbsoluteSpan.Start,
                    s.AbsoluteSpan.End,
                    s.Text,
                    translations[s.Text]))
                .ToList();

            var report = new SourceWriteBack().ApplyToDirectory(root, outDir, writeItems);
            Assert.Equal(4, report.AppliedOccurrences);
            Assert.Equal(0, report.SkippedOccurrences);

            string written = File.ReadAllText(Path.Combine(outDir, "ERB", "MAIN.ERB"));
            Assert.Contains(@"PRINTFORML %CALLNAME:MASTER%\@TALENT:恋慕?开心地#平静地\@笑了", written);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
            if (Directory.Exists(outDir))
                Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void ExtractFirstArgument_Handles_Quoted_Condition_Inside_Form_Conditional()
    {
        string line = @"PRINTBUTTON @""\@ STR == ""はい"" ? 同意 # 拒否 \@"", 1 ; 注释";
        var arg = EraLineSpanScanner.ExtractFirstArgument(line, "PRINTBUTTON");
        Assert.NotNull(arg);
        Assert.True(arg.IsQuoted);
        Assert.True(arg.IsFormString);
        Assert.Equal(@"\@ STR == ""はい"" ? 同意 # 拒否 \@", arg.Content);
        Assert.Equal(arg.Content, line[arg.ContentSpan.Start..arg.ContentSpan.End]);
    }

    [Fact]
    public void FindStatementKeywordEnd_Enforces_Word_Boundary()
    {
        var (payload, start, _) = EraLineSpanScanner.ExtractPayloadAfterKeyword("PRINTL こんにちは", "PRINT");
        Assert.Equal("PRINTL こんにちは", payload);
        Assert.Equal(0, start);

        var arg = EraLineSpanScanner.ExtractFirstArgument(@"PRINTBUTTONS ""はい"", 1", "PRINTBUTTON");
        Assert.NotNull(arg);
        Assert.False(arg.IsQuoted);
    }

    [Fact]
    public void AstExtractor_Skips_Concatenated_NonLiteral_PrintButton_And_HtmlPrint()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eratrans_concat_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        try
        {
            File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,Test\nバージョン,1\n");
            File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
                @SYSTEM_TITLE
                PRINTBUTTON "開始" + "する", 1
                HTML_PRINT @"<p>" + "本文" + @"</p>"
                PRINTBUTTON "単独", 2
                RETURN
                """);

            var bundle = new AstExtractor().ExtractFromGame(root);
            var btn = Assert.Single(bundle.Items, i => i.CommandKind == "PRINTBUTTON");
            Assert.Equal("単独", btn.Original);
            Assert.DoesNotContain(bundle.Items, i => i.CommandKind == "HTML_PRINT");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
