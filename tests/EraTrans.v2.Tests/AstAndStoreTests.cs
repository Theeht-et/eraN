using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EraTrans.Core.Models;
using EraTrans.Emuera;
using EraTrans.Host;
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

    [Fact]
    public void McpServer_FullJsonRpcWorkflow_InitStatsNextCommitExport()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_mcp_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(erbDir, "NEWGAME.ERB"), """
            @EVENTFIRST
            PRINTFORML %CALLNAME:MASTER%の冒険が始まる
            """);
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n");

        string dbPath = Path.Combine(root, "eratrans.db");
        string outPath = Path.Combine(root, "overlay.json");

        try
        {
            var server = new McpServer(dbPath);

            // 1. initialize
            var initResp = JsonNode.Parse(server.ProcessLine("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""")!)!;
            Assert.Equal("2024-11-05", initResp["result"]!["protocolVersion"]!.GetValue<string>());

            // 2. notification returns null
            Assert.Null(server.ProcessLine("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));

            // 3. tools/list
            var listResp = JsonNode.Parse(server.ProcessLine("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""")!)!;
            Assert.Equal(5, listResp["result"]!["tools"]!.AsArray().Count);

            // 4. eratrans_init
            string callInit = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new { name = "eratrans_init", arguments = new { gameDir = root, dbPath } }
            });
            var rInit = JsonNode.Parse(server.ProcessLine(callInit)!)!;
            Assert.False(rInit["result"]!["isError"]!.GetValue<bool>());

            // 5. eratrans_stats
            string callStats = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 4,
                method = "tools/call",
                @params = new { name = "eratrans_stats", arguments = new { dbPath } }
            });
            var rStats = JsonNode.Parse(server.ProcessLine(callStats)!)!;
            var statsPayload = JsonNode.Parse(rStats["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Equal(2, statsPayload["stats"]!["PendingUnique"]!.GetValue<int>());

            // 6. eratrans_next
            string callNext = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 5,
                method = "tools/call",
                @params = new { name = "eratrans_next", arguments = new { dbPath, tier = "L1_CoreSkeleton" } }
            });
            var rNext = JsonNode.Parse(server.ProcessLine(callNext)!)!;
            var nextPayload = JsonNode.Parse(rNext["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            var items = nextPayload["chunk"]!["Items"]!.AsArray();
            string erbHash = items.First(i => i!["Original"]!.GetValue<string>().Contains("冒険"))!["Hash"]!.GetValue<string>();

            // 7. eratrans_commit
            string callCommit = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 6,
                method = "tools/call",
                @params = new
                {
                    name = "eratrans_commit",
                    arguments = new
                    {
                        dbPath,
                        items = new[] { new { hash = erbHash, translation = "%CALLNAME:MASTER%的冒险开始了" } }
                    }
                }
            });
            var rCommit = JsonNode.Parse(server.ProcessLine(callCommit)!)!;
            var commitPayload = JsonNode.Parse(rCommit["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.True(commitPayload["ok"]!.GetValue<bool>());
            Assert.Equal(1, commitPayload["report"]!["AcceptedCount"]!.GetValue<int>());

            // 8. eratrans_export
            string callExport = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 7,
                method = "tools/call",
                @params = new { name = "eratrans_export", arguments = new { dbPath, outPath } }
            });
            var rExport = JsonNode.Parse(server.ProcessLine(callExport)!)!;
            var exportPayload = JsonNode.Parse(rExport["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Equal(1, exportPayload["exported"]!.GetValue<int>());
            Assert.True(File.Exists(outPath));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
