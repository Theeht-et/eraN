using System.Text;
using System.Text.Json;
using EraTrans.Core.Models;
using EraTrans.Emuera;
using EraTrans.Store;
using Xunit;

namespace EraTrans.v2.Tests;

public sealed class AstAndStoreTests
{
    [Fact]
    public void IsNoiseOrAsciiArt_FiltersPureSymbolsAndNonJapanese()
    {
        Assert.True(AstExtractor.IsNoiseOrAsciiArt("──────────"));
        Assert.True(AstExtractor.IsNoiseOrAsciiArt("1. New Game"));
        Assert.False(AstExtractor.IsNoiseOrAsciiArt("ニューゲーム"));
    }

    [Fact]
    public void ExtractPlaceholderSignature_PreservesOrderIndependentMatch()
    {
        string sig1 = AstExtractor.ExtractPlaceholderSignature("%CALLNAME:TARGET%的体力为{BASE:0}");
        string sig2 = AstExtractor.ExtractPlaceholderSignature("{BASE:0}：%CALLNAME:TARGET%");
        Assert.Equal(sig1, sig2);
        Assert.NotEmpty(sig1);
    }

    [Fact]
    public void EndToEnd_ExtractCallGraph_FoldBranches_Commit_AndExportOverlay()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_e2e_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB");
        string oldDir = Path.Combine(erbDir, "OLD FILE");
        string shopDir = Path.Combine(erbDir, "07_Shop");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(shopDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(shopDir, "Shop.erb"), """
            @SHOW_SHOP
            CALL ALIVE_OLD_FUNC
            IF TALENT:0 == 1
                PRINTFORML %CALLNAME:MASTER%が目を覚ました
            ENDIF
            PRINTL ──────────
            """);

        File.WriteAllText(Path.Combine(oldDir, "Old.erb"), """
            @ALIVE_OLD_FUNC
            PRINTL 生きている古い関数

            @DEAD_OLD_FUNC
            PRINTL 呼ばれない死んだ関数
            """);

        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n");

        string dbPath = Path.Combine(root, "eratrans.db");
        string overlayPath = Path.Combine(root, "overlay.json");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);

            var aliveOld = bundle.Functions.Single(f => f.FuncName == "ALIVE_OLD_FUNC");
            var deadOld = bundle.Functions.Single(f => f.FuncName == "DEAD_OLD_FUNC");
            Assert.True(aliveOld.IsReachable);
            Assert.Equal(TranslationTier.L2_ReachableGameplay, aliveOld.Tier);
            Assert.False(deadOld.IsReachable);
            Assert.Equal(TranslationTier.L0_DeadOrNoise, deadOld.Tier);

            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var l1Chunk = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton);
            Assert.NotNull(l1Chunk);

            var branchItem = l1Chunk!.Items.Single(i => i.Original.Contains("目を覚ました"));
            Assert.Equal(["IF TALENT:0 == 1"], branchItem.BranchPath);

            var badReport = store.CommitTranslations([new AgentCommitItem(branchItem.Hash, "醒来了")], strict: true);
            Assert.Equal(1, badReport.RejectedCount);

            var okReport = store.CommitTranslations([new AgentCommitItem(branchItem.Hash, "%CALLNAME:MASTER%醒来了")], strict: true);
            Assert.Equal(1, okReport.AcceptedCount);

            int exportedCount = store.ExportOverlayPack(overlayPath);
            Assert.Equal(1, exportedCount);
            using var doc = JsonDocument.Parse(File.ReadAllText(overlayPath));
            Assert.Equal(2, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReadGameLines_SupportsUtf8WithoutBomAndShiftJis()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string root = Path.Combine(Path.GetTempPath(), $"era_enc_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "07_Shop");
        Directory.CreateDirectory(erbDir);

        try
        {
            File.WriteAllText(Path.Combine(erbDir, "Utf8NoBom.erb"),
                "@SHOW_SHOP\nPRINTL ニューゲーム\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            byte[] sjisBytes = Encoding.GetEncoding(932).GetBytes("@EVENTFIRST\nPRINTL はじめる\n");
            File.WriteAllBytes(Path.Combine(erbDir, "ShiftJis.erb"), sjisBytes);

            var bundle = new AstExtractor().ExtractFromGame(root);
            Assert.Contains(bundle.Items, i => i.Original == "ニューゲーム");
            Assert.Contains(bundle.Items, i => i.Original == "はじめる");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void EmueraAst_ExtractsPrintData_PrintButton_HtmlPrint_Sif_AndCleanCsv()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_ast_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "07_Shop");
        string csvDir = Path.Combine(root, "CSV");
        string charaDir = Path.Combine(csvDir, "Chara");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(charaDir);

        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), """
            0,Ｃ感覚,
            20,触手中毒,;恭順,欲情,屈服に補正
            """);

        File.WriteAllText(Path.Combine(charaDir, "Chara000.csv"), """
            番号,0,;キャラ番号
            名前,汎用キャラ(女),;本名
            呼び名,汎用キャラ,;呼び名
            基礎,0,1000,;体力
            CSTR,0,初期テスト文字列
            """);

        File.WriteAllText(Path.Combine(erbDir, "AstFeatures.erb"), """
            @SHOW_SHOP
            SIF FLAG:0 == 1
                PRINTL 条件付きの一行
            PRINTL 通常の次の行

            IF FLAG:1 == 2
                PRINTDATAL
                    DATA 最初のランダム文
                    DATALIST
                        DATAFORM %CALLNAME:MASTER%が微笑んだ
                    ENDLIST
                ENDDATA
            ENDIF

            PRINTBUTTON "選択肢Ａ", 1
            PRINTBUTTONLC @"%CALLNAME:MASTER%を呼ぶ", 2
            HTML_PRINT "<button value='3'>HTMLボタン</button>"
            """);

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);

            // 1. SIF applies ONLY to the immediately following line
            var sifItem = bundle.Items.Single(i => i.Original == "条件付きの一行");
            Assert.Equal(["SIF FLAG:0 == 1"], sifItem.BranchPath);

            var normalItem = bundle.Items.Single(i => i.Original == "通常の次の行");
            Assert.Empty(normalItem.BranchPath);

            // 2. PRINTDATA / DATALIST / DATA / DATAFORM extracted once with enclosing IF branch
            var dataItems = bundle.Items.Where(i => i.Original == "最初のランダム文").ToList();
            Assert.Single(dataItems);
            Assert.Equal("DATA", dataItems[0].CommandKind);
            Assert.Equal(["IF FLAG:1 == 2"], dataItems[0].BranchPath);

            var dataFormItems = bundle.Items.Where(i => i.Original == "%CALLNAME:MASTER%が微笑んだ").ToList();
            Assert.Single(dataFormItems);
            Assert.Equal("DATAFORM", dataFormItems[0].CommandKind);
            Assert.Equal(["IF FLAG:1 == 2"], dataFormItems[0].BranchPath);

            // 3. PRINTBUTTON / PRINTBUTTONLC extract button text only (without ", value")
            var btn1 = bundle.Items.Single(i => i.CommandKind == "PRINTBUTTON");
            Assert.Equal("選択肢Ａ", btn1.Original);

            var btn2 = bundle.Items.Single(i => i.CommandKind == "PRINTBUTTONLC");
            Assert.Equal("%CALLNAME:MASTER%を呼ぶ", btn2.Original);

            // 4. HTML_PRINT extracts HTML payload cleanly
            var htmlItem = bundle.Items.Single(i => i.CommandKind == "HTML_PRINT");
            Assert.Equal("<button value='3'>HTMLボタン</button>", htmlItem.Original);

            // 5. Clean CSV extraction (no numeric index or ;comment pollution)
            var abl20 = bundle.Items.Single(i => i.CsvField == "ABL:20");
            Assert.Equal("触手中毒", abl20.Original);

            var charaName = bundle.Items.Single(i => i.CsvField == "CHARA:0:NAME");
            Assert.Equal("汎用キャラ(女)", charaName.Original);

            var charaCall = bundle.Items.Single(i => i.CsvField == "CHARA:0:CALLNAME");
            Assert.Equal("汎用キャラ", charaCall.Original);

            var charaCstr = bundle.Items.Single(i => i.CsvField == "CHARA:0:CSTR:0");
            Assert.Equal("初期テスト文字列", charaCstr.Original);

            Assert.DoesNotContain(bundle.Items, i => i.Original.Contains("体力") || i.Original.Contains("恭順"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ClassifyTier_SupportsStandardEraLayoutAndDebugExclusion()
    {
        Assert.Equal(TranslationTier.L1_CoreSkeleton, AstExtractor.ClassifyTier("ERB/SYSTEM/NEWGAME.ERB", true));
        Assert.Equal(TranslationTier.L1_CoreSkeleton, AstExtractor.ClassifyTier("ERB/SHOP/SHOP.ERB", true));
        Assert.Equal(TranslationTier.L2_ReachableGameplay, AstExtractor.ClassifyTier("ERB/DEBUG/CONFIG/CONFIG_DATA_EDIT.ERB", true));
        Assert.Equal(TranslationTier.L3_BulkContentAndKojo, AstExtractor.ClassifyTier("ERB/KOJO/K1.ERB", true));
        Assert.Equal(TranslationTier.L0_DeadOrNoise, AstExtractor.ClassifyTier("ERB/old_backup/TEST.ERB", false));
    }
}
