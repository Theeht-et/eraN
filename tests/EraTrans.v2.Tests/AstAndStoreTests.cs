using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EraTrans.Core.Models;
using EraTrans.Core.Overlay;
using MinorShift.Emuera.GameView;
using EraTrans.Emuera;
using EraTrans.Host;
using EraTrans.Store;
using Xunit;

namespace EraTrans.v2.Tests;

[Collection("EmueraEngine")]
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
    public void ExtractPlaceholderSignature_AllowsTernaryBranchTextTranslation_WhileProtectingConditionAndNestedPlaceholders()
    {
        string orig = @"[\@ 降順ソート ? 降順 # 昇順\@]";
        string validTr = @"[\@ 降順ソート ? 降序 # 升序\@]";
        string badCond = @"[\@ OTHER ? 降序 # 升序\@]";
        string missingBranch = @"[\@ 降順ソート ? 降序\@]";

        Assert.Equal(AstExtractor.ExtractPlaceholderSignature(orig), AstExtractor.ExtractPlaceholderSignature(validTr));
        Assert.NotEqual(AstExtractor.ExtractPlaceholderSignature(orig), AstExtractor.ExtractPlaceholderSignature(badCond));
        Assert.NotEqual(AstExtractor.ExtractPlaceholderSignature(orig), AstExtractor.ExtractPlaceholderSignature(missingBranch));

        string nestedOrig = @"\@ FLAG:1 ? %CALLNAME:MASTER%は強い # まだ弱い\@";
        string nestedValid = @"\@ FLAG:1 ? %CALLNAME:MASTER%很强 # 还很弱\@";
        string nestedDropped = @"\@ FLAG:1 ? 很强 # 还很弱\@";

        Assert.Equal(AstExtractor.ExtractPlaceholderSignature(nestedOrig), AstExtractor.ExtractPlaceholderSignature(nestedValid));
        Assert.NotEqual(AstExtractor.ExtractPlaceholderSignature(nestedOrig), AstExtractor.ExtractPlaceholderSignature(nestedDropped));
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
            Assert.Equal(TranslationTier.L1_CoreSkeleton, aliveOld.Tier);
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
        Directory.CreateDirectory(csvDir);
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
    public void ClassifyTier_UsesSkeletonDepthWithoutFilenameWhitelist()
    {
        Assert.Equal(TranslationTier.L1_CoreSkeleton, AstExtractor.ClassifyTier("ERB/ANY_NAME.ERB", true, skeletonDepth: 0));
        Assert.Equal(TranslationTier.L1_CoreSkeleton, AstExtractor.ClassifyTier("ERB/OPENING.ERB", true, skeletonDepth: 2));
        Assert.Equal(TranslationTier.L2_ReachableGameplay, AstExtractor.ClassifyTier("ERB/SYSTEM/NEWGAME.ERB", true, skeletonDepth: 3));
        Assert.Equal(TranslationTier.L2_ReachableGameplay, AstExtractor.ClassifyTier("ERB/SHOP/SHOP.ERB", true, skeletonDepth: null));
        Assert.Equal(TranslationTier.L2_ReachableGameplay, AstExtractor.ClassifyTier("ERB/DEBUG/CONFIG/CONFIG_DATA_EDIT.ERB", true, skeletonDepth: 1));
        Assert.Equal(TranslationTier.L3_BulkContentAndKojo, AstExtractor.ClassifyTier("ERB/KOJO/K1.ERB", true, skeletonDepth: 1));
        Assert.Equal(TranslationTier.L0_DeadOrNoise, AstExtractor.ClassifyTier("ERB/old_backup/TEST.ERB", false, skeletonDepth: 0));
    }

    [Fact]
    public void ComputeSkeletonDepths_TracksCoreRootsAndCapsPolymorphicFanout()
    {
        var allFuncs = new[]
        {
            "EVENTFIRST", "MASTER_MAKE", "SET_MASTER_NAME", "DEEP_SCENE",
            "EVENTTURNEND", "NIGHT_EVENT",
            "SCENARIO_1", "SCENARIO_2", "SCENARIO_3", "SCENARIO_4", "SCENARIO_5", "SCENARIO_6"
        };
        var callEdges = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["EVENTFIRST"] = new(StringComparer.OrdinalIgnoreCase) { "MASTER_MAKE" },
            ["MASTER_MAKE"] = new(StringComparer.OrdinalIgnoreCase) { "SET_MASTER_NAME" },
            ["SET_MASTER_NAME"] = new(StringComparer.OrdinalIgnoreCase) { "DEEP_SCENE" },
            ["EVENTTURNEND"] = new(StringComparer.OrdinalIgnoreCase) { "NIGHT_EVENT" }
        };
        var dynPrefixes = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["EVENTFIRST"] = new(StringComparer.OrdinalIgnoreCase) { "SCENARIO_" }
        };

        var depths = AstExtractor.ComputeSkeletonDepths(allFuncs, callEdges, dynPrefixes);

        Assert.Equal(0, depths["EVENTFIRST"]);
        Assert.Equal(1, depths["MASTER_MAKE"]);
        Assert.Equal(2, depths["SET_MASTER_NAME"]);
        Assert.False(depths.ContainsKey("DEEP_SCENE"));
        Assert.False(depths.ContainsKey("EVENTTURNEND"));
        Assert.False(depths.ContainsKey("NIGHT_EVENT"));
        Assert.False(depths.ContainsKey("SCENARIO_1"));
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
            Assert.Equal(14, listResp["result"]!["tools"]!.AsArray().Count);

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

    [Fact]
    public void I18nOverlay_And_OverlayConsoleOutput_TranslatesStaticAndInterpolatedText()
    {
        string json = """
            {
              "schemaVersion": 2,
              "format": "eratrans-runtime-overlay",
              "entryCount": 2,
              "globalStrings": {
                "h1": { "o": "ニューゲーム", "t": "新游戏" },
                "h2": { "o": "%CALLNAME:MASTER%の体力:{BASE:0}", "t": "%CALLNAME:MASTER%的体力:{BASE:0}" }
              }
            }
            """;

        var overlay = I18nOverlay.LoadFromJson(json);
        Assert.Equal("新游戏", overlay.Translate("ニューゲーム"));
        Assert.Equal("主角的体力:1200", overlay.Translate("主角の体力:1200"));
        Assert.Equal("未翻译原文", overlay.Translate("未翻译原文"));

        var inner = new HeadlessConsole();
        var decorated = new OverlayConsoleOutput(inner, overlay.Translate);
        // Ensure decorated console intercepts without throwing in headless mode
        decorated.Print("ニューゲーム");
        decorated.PrintButton("ニューゲーム", 1);
        decorated.PrintHtml("<b>ニューゲーム</b>", false);
    }

    [Fact]
    public void SourceWriteBack_AppliesExactSpansNonDestructively_AndRefusesInPlaceOverwrite()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_wb_src_{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"era_wb_out_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(erbDir, "NEWGAME.ERB"), """
            @EVENTFIRST
            PRINTFORML %CALLNAME:MASTER%の冒険が始まる
            PRINTBUTTON "選択肢Ａ", 1
            """);
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力,\n");
        string dbPath = Path.Combine(root, "eratrans.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var chunk = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton)!;
            var commits = new List<AgentCommitItem>();
            foreach (var item in chunk.Items)
            {
                if (item.Original.Contains("冒険"))
                    commits.Add(new AgentCommitItem(item.Hash, "%CALLNAME:MASTER%的冒险开始了"));
                else if (item.Original == "選択肢Ａ")
                    commits.Add(new AgentCommitItem(item.Hash, "选项A"));
                else if (item.Original == "体力")
                    commits.Add(new AgentCommitItem(item.Hash, "体力值"));
            }

            var commitReport = store.CommitTranslations(commits, strict: true);
            Assert.Equal(3, commitReport.AcceptedCount);

            var wb = new SourceWriteBack();
            var occs = store.GetWriteBackOccurrences();

            Assert.Throws<InvalidOperationException>(() => wb.ApplyToDirectory(root, root, occs));

            var report = wb.ApplyToDirectory(root, outDir, occs);
            Assert.Equal(2, report.PatchedFiles);
            Assert.Equal(3, report.AppliedOccurrences);
            Assert.Equal(0, report.SkippedOccurrences);

            // Original source remains untouched
            string origErb = File.ReadAllText(Path.Combine(erbDir, "NEWGAME.ERB"));
            Assert.Contains("冒険が始まる", origErb);

            // Patched copy has Chinese translations and remains valid ERB/CSV
            string patchedErb = File.ReadAllText(Path.Combine(outDir, "ERB", "SYSTEM", "NEWGAME.ERB"));
            string patchedCsv = File.ReadAllText(Path.Combine(outDir, "CSV", "Abl.csv"));
            Assert.Contains("%CALLNAME:MASTER%的冒险开始了", patchedErb);
            Assert.Contains("PRINTBUTTON \"选项A\", 1", patchedErb);
            Assert.Contains("0,体力值,", patchedCsv);

            // Re-extracting patched directory succeeds cleanly
            var reparsed = new AstExtractor().ExtractFromGame(outDir);
            Assert.Contains(reparsed.Items, i => i.Original == "选项A");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void Glossary_AutoSeedsFromCsv_SyncsOnCommit_AndInjectsHintsIntoNextChunk()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_glos_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        string charaDir = Path.Combine(csvDir, "Chara");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(charaDir);

        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,気力,\n");
        File.WriteAllText(Path.Combine(csvDir, "Talent.csv"), "0,恋慕,\n");
        File.WriteAllText(Path.Combine(charaDir, "Chara001.csv"), "番号,1\n名前,博麗霊夢\n呼び名,霊夢\n");
        File.WriteAllText(Path.Combine(erbDir, "NEWGAME.ERB"), """
            @EVENTFIRST
            IF TALENT:恋慕 == 1
                PRINTFORML 霊夢の気力が満ちた
            ENDIF
            """);

        string dbPath = Path.Combine(root, "eratrans.db");
        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            // 1. Auto-seeded from CSV (ABL, TALENT, CHARA)
            var seeded = store.GetGlossaryEntries();
            Assert.Contains(seeded, g => g.Table == "ABL" && g.Original == "気力");
            Assert.Contains(seeded, g => g.Table == "TALENT" && g.Original == "恋慕");
            Assert.Contains(seeded, g => g.Table == "CHARA" && g.Original == "霊夢");

            // 2. Commit translation for "気力" -> automatically syncs to glossary
            var l1 = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton)!;
            var ablItem = l1.Items.Single(i => i.Original == "気力");
            var commitRep = store.CommitTranslations([new AgentCommitItem(ablItem.Hash, "精力")], strict: true);
            Assert.Equal(1, commitRep.AcceptedCount);

            // 3. Upsert verified glossary entry for "恋慕" and "霊夢" via McpServer
            var server = new McpServer(dbPath);
            string upsertCall = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 10,
                method = "tools/call",
                @params = new
                {
                    name = "eratrans_glossary_upsert",
                    arguments = new
                    {
                        dbPath,
                        entries = new[]
                        {
                            new { table = "TALENT", original = "恋慕", translation = "爱慕", verified = true },
                            new { table = "CHARA", original = "霊夢", translation = "灵梦", verified = true }
                        }
                    }
                }
            });
            var upsertResp = JsonNode.Parse(server.ProcessLine(upsertCall)!)!;
            Assert.False(upsertResp["result"]!["isError"]!.GetValue<bool>());

            // 4. Next ERB chunk should receive GlossaryHints from both Original and BranchPath
            var nextChunk = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton)!;
            Assert.Contains(nextChunk.GlossaryHints, h => h.Table == "ABL" && h.Original == "気力" && h.Translation == "精力");
            Assert.Contains(nextChunk.GlossaryHints, h => h.Table == "CHARA" && h.Original == "霊夢" && h.Translation == "灵梦");
            Assert.Contains(nextChunk.GlossaryHints, h => h.Table == "TALENT" && h.Original == "恋慕" && h.Translation == "爱慕");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PrintButton_ConstantFoldedInterpolation_ExtractsRawSpanAndWritesBackCleanly()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_btn_src_{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"era_btn_out_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(erbDir, "NEWGAME.ERB"), """
            @EVENTFIRST
            PRINTBUTTON @"%"1.　一人減らす　　",30,LEFT%%"(二人で開始)",40,RIGHT%", 1
            """);
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n");
        string dbPath = Path.Combine(root, "eratrans.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var chunk = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton)!;
            var btnItem = chunk.Items.Single(i => i.CommandKind == "PRINTBUTTON");
            Assert.Equal("""%"1.　一人減らす　　",30,LEFT%%"(二人で開始)",40,RIGHT%""", btnItem.Original);

            var commitReport = store.CommitTranslations(
                [new AgentCommitItem(btnItem.Hash, """%"1.　减少一人　　",30,LEFT%%"(两人开始)",40,RIGHT%""")],
                strict: true);
            Assert.Equal(1, commitReport.AcceptedCount);

            var wbReport = new SourceWriteBack().ApplyToDirectory(root, outDir, store.GetWriteBackOccurrences());
            Assert.Equal(1, wbReport.AppliedOccurrences);
            Assert.Equal(0, wbReport.SkippedOccurrences);
            Assert.Empty(wbReport.Warnings);

            string patched = File.ReadAllText(Path.Combine(outDir, "ERB", "SYSTEM", "NEWGAME.ERB"));
            Assert.Contains("""PRINTBUTTON @"%"1.　减少一人　　",30,LEFT%%"(两人开始)",40,RIGHT%", 1""", patched);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void DisplayNameTranslationInjector_WrapsOnlySafeDisplayTokens()
    {
        string src = string.Join("\n",
        [
            "; %TALENTNAME:0% comment",
            "PRINTFORML 素質: %TALENTNAME:0, 12, LEFT%",
            "PRINTBUTTON @\"%ABLNAME:LOCAL%\", 10",
            "PRINT そのまま%TALENTNAME:0%",
            "LOCALS = %TALENTNAME:0%",
            "IF TALENTNAME:0 == \"処女\"",
            "SELECTCASE %EXPNAME:0%",
            "PRINTFORML 複合: %TALENTNAME:0 + ABLNAME:0%"
        ]);

        string rewritten = DisplayNameTranslationInjector.RewriteContent(src, out int count);
        Assert.Equal(2, count);
        Assert.Contains("PRINTFORML 素質: %ERATRANS_TR_NAME(TALENTNAME:0), 12, LEFT%", rewritten);
        Assert.Contains("PRINTBUTTON @\"%ERATRANS_TR_NAME(ABLNAME:LOCAL)%\", 10", rewritten);
        Assert.Contains("PRINT そのまま%TALENTNAME:0%", rewritten);
        Assert.Contains("LOCALS = %TALENTNAME:0%", rewritten);
        Assert.Contains("IF TALENTNAME:0 == \"処女\"", rewritten);
        Assert.Contains("SELECTCASE %EXPNAME:0%", rewritten);
        Assert.Contains("PRINTFORML 複合: %TALENTNAME:0 + ABLNAME:0%", rewritten);

        // Idempotent second pass
        string again = DisplayNameTranslationInjector.RewriteContent(rewritten, out int count2);
        Assert.Equal(0, count2);
        Assert.Equal(rewritten, again);
    }

    [Fact]
    public void SourceWriteBack_PreserveCsvAndInjectDisplayNames_PassesEmueraVerifier()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eratrans_v2_safe_{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"eratrans_v2_safe_out_{Guid.NewGuid():N}");
        string dbPath = Path.Combine(root, "test.db");

        try
        {
            string csvDir = Path.Combine(root, "CSV");
            string erbDir = Path.Combine(root, "ERB");
            Directory.CreateDirectory(csvDir);
            Directory.CreateDirectory(erbDir);

            File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,テストゲーム\n");
            File.WriteAllText(Path.Combine(csvDir, "Talent.csv"), "0,処女\n");
            File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
                @SYSTEM_TITLE
                PRINTFORML タイトル：%TALENTNAME:0%
                IF TALENT:処女
                    PRINTL 処女です
                ENDIF
                """);

            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var commits = new List<AgentCommitItem>();
            foreach (var entry in bundle.Items.GroupBy(i => i.TextHash).Select(g => g.First()))
            {
                if (entry.Original == "テストゲーム") commits.Add(new AgentCommitItem(entry.TextHash, "测试游戏"));
                else if (entry.Original == "処女") commits.Add(new AgentCommitItem(entry.TextHash, "处女"));
                else if (entry.Original == "タイトル：%TALENTNAME:0%") commits.Add(new AgentCommitItem(entry.TextHash, "标题：%TALENTNAME:0%"));
                else if (entry.Original == "処女です") commits.Add(new AgentCommitItem(entry.TextHash, "是处女"));
            }
            var commitReport = store.CommitTranslations(commits, strict: true);
            Assert.Equal(0, commitReport.RejectedCount);

            var wbReport = new SourceWriteBack().ApplyToDirectory(
                root,
                outDir,
                store.GetWriteBackOccurrences(),
                new WriteBackOptions(PreserveCsvIdentifiers: true, InjectDisplayNames: true),
                store.GetGlossaryEntries(onlyTranslated: true));

            Assert.Equal(0, wbReport.SkippedOccurrences);
            Assert.NotNull(wbReport.DisplayNameInjection);
            Assert.Equal(1, wbReport.DisplayNameInjection!.WrappedTokenCount);
            Assert.True(File.Exists(Path.Combine(outDir, "ERB", DisplayNameTranslationInjector.HelperFileName)));

            // Talent.csv remains Japanese so TALENT:処女 never breaks, while GameBase.csv is localized
            Assert.Contains("0,処女", File.ReadAllText(Path.Combine(outDir, "CSV", "Talent.csv")));
            Assert.Contains("タイトル,测试游戏", File.ReadAllText(Path.Combine(outDir, "CSV", "GameBase.csv")));
            Assert.Contains("%ERATRANS_TR_NAME(TALENTNAME:0)%", File.ReadAllText(Path.Combine(outDir, "ERB", "MAIN.ERB")));

            var verifyReport = new EmueraVerifier().Verify(outDir);
            Assert.True(verifyReport.Success);
            Assert.Equal(0, verifyReport.Level2Count);
            Assert.Equal(0, verifyReport.Level3Count);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void McpServer_NextIrAndCommitIr_AndDiagnosticsInInit()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_mcp_ir_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB");
        string csvDir = Path.Combine(root, "CSV");
        string dbPath = Path.Combine(root, "eratrans.db");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,テストゲーム\n");
        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @SYSTEM_TITLE
            PRINTL タイトル画面へようこそ
            PRINTL %CALLNAME:MASTER%の冒険
            """);

        try
        {
            var server = new McpServer(dbPath);

            // 1. eratrans_init includes diagnostics
            string callInit = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new { name = "eratrans_init", arguments = new { gameDir = root, dbPath } }
            });
            var rInit = JsonNode.Parse(server.ProcessLine(callInit)!)!;
            var initPayload = JsonNode.Parse(rInit["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.True(initPayload["ok"]!.GetValue<bool>());
            Assert.NotNull(initPayload["diagnostics"]);

            // 2. eratrans_next_ir
            string callNextIr = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "tools/call",
                @params = new { name = "eratrans_next_ir", arguments = new { dbPath, tier = "L1_CoreSkeleton" } }
            });
            var rNextIr = JsonNode.Parse(server.ProcessLine(callNextIr)!)!;
            var nextPayload = JsonNode.Parse(rNextIr["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.True(nextPayload["ok"]!.GetValue<bool>());
            var payload = nextPayload["payload"]!;
            var idMap = payload["IdMap"]!.AsObject();
            Assert.True(idMap.Count >= 1);

            // 3. eratrans_commit_ir
            var translations = new JsonObject();
            foreach (var kv in idMap)
            {
                string orig = kv.Value!["Original"]!.GetValue<string>();
                translations[kv.Key] = orig == "テストゲーム" ? "测试游戏"
                    : orig == "タイトル画面へようこそ" ? "欢迎来到标题界面"
                    : "%CALLNAME:MASTER%的冒险";
            }

            string callCommitIr = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new { name = "eratrans_commit_ir", arguments = new { dbPath, translations, idMap } }
            });
            var rCommitIr = JsonNode.Parse(server.ProcessLine(callCommitIr)!)!;
            var commitPayload = JsonNode.Parse(rCommitIr["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.True(commitPayload["ok"]!.GetValue<bool>());
            Assert.Equal(idMap.Count, commitPayload["acceptedCount"]!.GetValue<int>());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SafeCallAnalyzer_BlocksStrformAndMultiArgEvaluateChain_WhileAllowingPureDisplayElement()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_safecall_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(csvDir, "Mark.csv"), "0,快楽刻印\n");
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,欲望\n");
        File.WriteAllText(Path.Combine(csvDir, "Palam.csv"), "0,崩壊\n");

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @SHOW_SHOP
            CALL DISPLAY_FALLEN_PARTS(0, "MARK", "快楽刻印", 3)
            CALL COM_ORDER_CALC_VALUE_BY_MARK(0, "快楽刻印", 2)
            CALL COM_ORDER_ELEMENT(0, "欲望", ABL:0:欲望 * 4)
            CALL COLOR_PRINT_S("崩壊", 0xF03333)

            @DISPLAY_FALLEN_PARTS(targetChara, ruleType = "", ruleName = "", minRuleValue = 0)
            #DIM targetChara
            #DIMS ruleType
            #DIMS ruleName
            #DIM minRuleValue
            #DIMS ruleText
            #DIMS displayText
            ruleText = %ruleType%:%TOSTR(targetChara)%:%ruleName%
            displayText = %ruleName%
            CALL DISPLAY_FALLEN_PARTS_CORE(displayText, ruleText, targetChara)

            @DISPLAY_FALLEN_PARTS_CORE(displayText, ruleText, targetChara)
            #DIMS displayText
            #DIMS ruleText
            #DIM targetChara
            #DIM calcResult
            calcResult = EVALUATE(ruleText, targetChara)
            PRINTFORML %displayText%:{calcResult}

            @EVALUATE(evalString, targetChara)
            #FUNCTION
            #DIMS evalString
            #DIM targetChara
            RETURNF TOINT(STRFORM("{" + evalString + "}"))

            @COM_ORDER_CALC_VALUE_BY_MARK(comValue, markKey, mult)
            #DIM REF comValue
            #DIMS markKey
            #DIM mult
            PRINTFORML %markKey%

            @COM_ORDER_ELEMENT(chara, labelText, val)
            #DIM chara
            #DIMS labelText
            #DIM val
            PRINTFORML %labelText%({val})

            @COLOR_PRINT_S(text, col)
            #DIMS text
            #DIM col
            PRINTFORML %text%
            """);

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            var safeCallArgs = bundle.Items.Where(i => i.CommandKind == "SAFE_CALL_ARG").Select(i => i.Original).ToList();

            Assert.DoesNotContain("快楽刻印", safeCallArgs);
            Assert.Contains("欲望", safeCallArgs);
            Assert.Contains("崩壊", safeCallArgs);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AlignmentPaddingCompensator_PadsNarrowerAndTrimsWiderColumns_PreservingDialogue()
    {
        string btnLine = "PRINTBUTTON \"体力強化　　\", 1";
        var (narrowAdj, narrowConsumed) = AlignmentPaddingCompensator.CompensateSpan(
            btnLine, 13, 19, "体力強化　　", "强化");
        Assert.Equal("强化        ", narrowAdj);
        Assert.Equal(0, narrowConsumed);
        Assert.Equal(
            AlignmentPaddingCompensator.GetDisplayWidth("体力強化　　"),
            AlignmentPaddingCompensator.GetDisplayWidth(narrowAdj));

        string colLine = "PRINTFORML 体力強化    [11] 気力";
        var (wideAdj, wideConsumed) = AlignmentPaddingCompensator.CompensateSpan(
            colLine, 11, 15, "体力強化", "强化体力上限");
        Assert.Equal("强化体力上限", wideAdj);
        Assert.Equal(3, wideConsumed);

        string dlgLine = "PRINTFORML 「おはようございます」";
        var (dlgAdj, dlgConsumed) = AlignmentPaddingCompensator.CompensateSpan(
            dlgLine, 11, 22, "「おはようございます」", "「早上好」");
        Assert.Equal("「早上好」", dlgAdj);
        Assert.Equal(0, dlgConsumed);
    }
}
