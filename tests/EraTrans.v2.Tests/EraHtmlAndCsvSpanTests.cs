using EraTrans.Core.Models;
using EraTrans.Core.Text;
using EraTrans.Core.Validation;
using EraTrans.Emuera;
using EraTrans.Host.Translation;
using Xunit;

namespace EraTrans.v2.Tests;

public sealed class EraHtmlAndCsvSpanTests
{
    [Fact]
    public void EraHtmlParser_Handles_Quoted_GreaterThan_And_Void_Tags()
    {
        string html = @"<button value='0' title='HP > 0 確認'><font color='#FF0000'>はい</font></button><br>";
        var parsed = EraHtmlParser.Parse(html);

        Assert.False(parsed.HasStructureError);
        Assert.Equal("はい", EraHtmlParser.ExtractPlainText(html));

        var sig = EraHtmlParser.ExtractStructureSignature(html);
        Assert.Equal(["<button value=0>", "<font color=#FF0000>", "</font>", "</button>", "<br/>"], sig);

        var spans = EraHtmlParser.ExtractTranslatableSpans(html);
        Assert.Equal(2, spans.Count);
        Assert.True(spans[0].IsAttribute);
        Assert.Equal("title", spans[0].AttributeName);
        Assert.Equal("HP > 0 確認", spans[0].AbsoluteSpan.Slice(html));
        Assert.False(spans[1].IsAttribute);
        Assert.Equal("はい", spans[1].AbsoluteSpan.Slice(html));
    }

    [Fact]
    public void HtmlLint_Allows_Title_Translation_And_Rejects_Locked_Attr_Or_Unclosed_Tag()
    {
        string orig = @"<button value='10' title='詳細を見る'>決定</button>";
        string goodTrans = @"<button value='10' title='查看详情'>决定</button>";
        string badAttrTrans = @"<button value='99' title='查看详情'>决定</button>";
        string unclosedTrans = @"<button value='10' title='查看详情'>决定";

        Assert.Null(PrunedIrProtocol.LintTranslation(orig, goodTrans, "HTML_PRINT"));
        Assert.Empty(TranslationLinter.ValidateFormat(orig, goodTrans, "HTML_PRINT"));

        Assert.NotNull(PrunedIrProtocol.LintTranslation(orig, badAttrTrans, "HTML_PRINT"));
        Assert.Contains(TranslationLinter.ValidateFormat(orig, badAttrTrans, "HTML_PRINT"),
            i => i.Code == "HTML_STRUCTURE_MISMATCH");

        Assert.NotNull(PrunedIrProtocol.LintTranslation(orig, unclosedTrans, "HTML_PRINT"));
        Assert.Contains(TranslationLinter.ValidateFormat(orig, unclosedTrans, "HTML_PRINT"),
            i => i.Code == "HTML_UNBALANCED_TAG");
    }

    [Fact]
    public void TranslationLinter_Measures_HtmlPrint_Visible_Width_Only()
    {
        string html = @"<button value='0' title='tooltip'><font color='#123456'>はい</font></button>";
        // 可见文本仅 "はい"（全角2字 = 4列）
        Assert.Equal(4, TranslationLinter.GetStaticDisplayWidth(html, "HTML_PRINT"));
    }

    [Fact]
    public void PrunedIrProtocol_Does_Not_FalsePositive_Percent_In_NonForm_PrintL()
    {
        string orig = "確率50%で成功（100%保証なし）";
        string trans = "50%概率成功（无100%保证）";
        Assert.Null(PrunedIrProtocol.LintTranslation(orig, trans, "PRINTL"));
    }

    [Fact]
    public void TryGetCsvColumnSpan_Targets_Exact_Column_Despite_Duplicate_Names()
    {
        string line = "名前, 名前 ; 名前";
        Assert.True(EraLineSpanScanner.TryGetCsvColumnSpan(line, 1, out var span, out string val));
        Assert.Equal("名前", val);
        Assert.Equal(4, span.Start);
        Assert.Equal(6, span.End);
        Assert.Equal("名前", span.Slice(line));
    }

    [Fact]
    public void CsvExtractor_And_SourceWriteBack_Preserve_Column0_And_Comments_On_Duplicate_Text()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eratrans_csvspan_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB");
        string csvDir = Path.Combine(root, "CSV");
        string outDir = Path.Combine(Path.GetTempPath(), $"eratrans_csvspan_out_{Guid.NewGuid():N}");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        try
        {
            File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,タイトル\nバージョン,1\n");
            File.WriteAllText(Path.Combine(csvDir, "Chara001.csv"), "番号,1\n名前,名前 ; 名前\nCSTR,肩書,肩書 ; 肩書\n");
            File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), "@SYSTEM_TITLE\nRETURN\n");

            var bundle = new AstExtractor().ExtractFromGame(root);
            var gbTitle = Assert.Single(bundle.Items, i => i.CsvField == "GAMEBASE:タイトル");
            var charaName = Assert.Single(bundle.Items, i => i.CsvField == "CHARA:1:NAME");
            var charaCstr = Assert.Single(bundle.Items, i => i.CsvField == "CHARA:1:CSTR:肩書");

            var writes = new List<WriteBackOccurrence>
            {
                new(gbTitle.RelFile, gbTitle.LineNo, gbTitle.SpanStart, gbTitle.SpanEnd, gbTitle.Original, "标题"),
                new(charaName.RelFile, charaName.LineNo, charaName.SpanStart, charaName.SpanEnd, charaName.Original, "名字"),
                new(charaCstr.RelFile, charaCstr.LineNo, charaCstr.SpanStart, charaCstr.SpanEnd, charaCstr.Original, "头衔")
            };

            var report = new SourceWriteBack().ApplyToDirectory(root, outDir, writes);
            Assert.Equal(3, report.AppliedOccurrences);
            Assert.Equal(0, report.SkippedOccurrences);

            string gbWritten = File.ReadAllText(Path.Combine(outDir, "CSV", "GameBase.csv"));
            Assert.Contains("タイトル,标题", gbWritten);

            string charaWritten = File.ReadAllText(Path.Combine(outDir, "CSV", "Chara001.csv"));
            Assert.Contains("名前,名字 ; 名前", charaWritten);
            Assert.Contains("CSTR,肩書,头衔 ; 肩書", charaWritten);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void EraHtmlParser_Ignores_ComparisonOperators_In_Ternary_Condition()
    {
        string text = @"結果：\@ A < B ? x # y \@ > z";
        var parsed = EraHtmlParser.Parse(text);
        Assert.False(parsed.HasStructureError);
        Assert.False(parsed.HasHtmlTags);
        Assert.Equal(text, EraHtmlParser.ExtractPlainText(text));

        string branchHtml = @"\@ A < B ? <font color='#FF0000'>はい</font> # いいえ \@";
        var branchParsed = EraHtmlParser.Parse(branchHtml);
        Assert.False(branchParsed.HasStructureError);
        Assert.Equal(["<font color=#FF0000>", "</font>"], EraHtmlParser.ExtractStructureSignature(branchHtml));
    }

    [Fact]
    public void EraHtmlParser_Handles_Unquoted_Percent_With_Inner_Quotes_And_Decodes_Entities_Width()
    {
        string html = @"<button value=%FUNC(""50%>"")%>go</button>";
        var parsed = EraHtmlParser.Parse(html);
        Assert.False(parsed.HasStructureError);
        Assert.Equal("go", EraHtmlParser.ExtractPlainText(html));

        string braceHtml = @"<button value={FUNC(""50%>"", x % 2)}>go</button>";
        var braceParsed = EraHtmlParser.Parse(braceHtml);
        Assert.False(braceParsed.HasStructureError);
        Assert.Equal("go", EraHtmlParser.ExtractPlainText(braceHtml));

        string entities = @"<font color='#123456'>&lt;100&gt; &amp; &quot;OK&quot;</font>";
        Assert.Equal("<100> & \"OK\"", EraHtmlParser.ExtractPlainText(entities));
        Assert.Equal(12, TranslationLinter.GetStaticDisplayWidth(entities, "HTML_PRINT"));
    }
}
