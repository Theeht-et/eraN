using System.Text.Json;
using System.Text.Json.Nodes;
using EraTrans.Emuera;
using EraTrans.Host;
using MinorShift.Emuera.Headless;
using Xunit;

namespace EraTrans.v2.Tests;

[Collection("EmueraEngine")]
public sealed class Phase3BatchAndVectorTests
{
    private static string CreateSyntheticBenchGame(string root)
    {
        string csvDir = Path.Combine(root, "CSV");
        string erbDir = Path.Combine(root, "ERB");
        Directory.CreateDirectory(csvDir);
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,ベンチマーク\n");
        File.WriteAllText(Path.Combine(csvDir, "Talent.csv"), "0,恋慕\n1,反発\n");
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,従順\n");
        File.WriteAllText(Path.Combine(csvDir, "Cflag.csv"), "0,好感度\n1,イベント\n");

        // Bug 1: SHOP_ITEM_0 UI_OVERFLOW (width > 44)
        File.WriteAllText(Path.Combine(erbDir, "SHOP.ERB"), """
            @SHOP_MENU
            PRINTL 这是一件名字超级无敌长到会直接撑爆四十四字符栏宽的神秘魔法道具
            RETURN 0
            """);

        // Bug 2: KOJO_LOVE_D10 (%CALLNAME: MASTER% unresolved space)
        // Bug 3: KOJO_LOVE_RARE (nested RAND:4 == 0 inside TALENT:恋慕 == 1 && DAY >= 10, width > 44)
        File.WriteAllText(Path.Combine(erbDir, "KOJO.ERB"), """
            @KOJO_TALK
            IF TALENT:反発 == 1
                PRINTL 别碰我。
            ELSEIF TALENT:恋慕 == 1 && DAY >= 10
                PRINTL %CALLNAME:MASTER%温柔地看着你。
                IF RAND:4 == 0
                    PRINTL 这是一句只有在百分之二十五稀有随机分支才会触发的超级无敌冗长到肯定会超出栏宽的隐藏台词
                ELSE
                    PRINTL 平时的话语。
                ENDIF
            ELSEIF CFLAG:好感度 >= 100
                PRINTL 关系还不错。
            ELSE
                PRINTL 普通对话。
            ENDIF
            RETURN 0
            """);

        // Bug 4: END_TRUE (TALENT:恋慕 == 1 && ABL:従順 >= 3 && CFLAG:イベント == 1 -> unresolved placeholder)
        File.WriteAllText(Path.Combine(erbDir, "ENDING.ERB"), """
            @ENDING_CHECK
            IF TALENT:恋慕 == 1 && ABL:従順 >= 3 && CFLAG:イベント == 1
                PRINTFORML %BROKEN_PLACEHOLDER%真结局达成
            ELSE
                PRINTL 普通结局
            ENDIF
            RETURN 0
            """);

        // SELECTCASE test
        File.WriteAllText(Path.Combine(erbDir, "SELECT_DEMO.ERB"), """
            @SELECT_DEMO
            SELECTCASE ARG
                CASE 1
                    PRINTL 分支一
                CASE 2 TO 5
                    PRINTL 分支二到五
                CASEELSE
                    PRINTL 其他分支
            ENDSELECT
            RETURN 0
            """);

        return root;
    }

    [Fact]
    public void ConditionStackVectorGenerator_SolvesNestedIfElseIfAndForcedRand()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_p3_vec_{Guid.NewGuid():N}");
        try
        {
            CreateSyntheticBenchGame(root);

            var gen = new ConditionStackVectorGenerator();
            var report = gen.Generate(root, new VectorGenOptions(Functions: ["KOJO_TALK", "ENDING_CHECK", "SELECT_DEMO"]));

            Assert.Equal(3, report.TotalFunctionsScanned);
            Assert.Equal(0, report.UnsolvableBranchesSkipped);

            // Verify nested RAND:4 == 0 inside ELSEIF TALENT:恋慕 == 1 && DAY >= 10 inherited outer conditions AND negated TALENT:反発 == 1
            var rareCase = report.Vectors.FirstOrDefault(v =>
                v.FuncName == "KOJO_TALK" &&
                v.ForcedRand is { Count: > 0 } &&
                v.ForcedRand[0] == 0);

            Assert.NotNull(rareCase);
            Assert.NotNull(rareCase!.VarOverrides);
            Assert.Equal(1L, Convert.ToInt64(rareCase.VarOverrides!["TALENT:恋慕"]));
            Assert.True(Convert.ToInt64(rareCase.VarOverrides["DAY"]) >= 10);
            Assert.NotEqual(1L, Convert.ToInt64(rareCase.VarOverrides["TALENT:反発"]));

            // Verify END_TRUE multi-condition vector
            var endTrue = report.Vectors.FirstOrDefault(v =>
                v.FuncName == "ENDING_CHECK" &&
                v.VarOverrides != null &&
                v.VarOverrides.ContainsKey("ABL:従順") &&
                Convert.ToInt64(v.VarOverrides["ABL:従順"]) >= 3);
            Assert.NotNull(endTrue);
            Assert.Equal(1L, Convert.ToInt64(endTrue!.VarOverrides!["TALENT:恋慕"]));
            Assert.Equal(1L, Convert.ToInt64(endTrue.VarOverrides["CFLAG:イベント"]));

            // Verify SELECTCASE vectors
            var selectVectors = report.Vectors.Where(v => v.FuncName == "SELECT_DEMO").ToList();
            Assert.Equal(3, selectVectors.Count);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ConditionStackAndRunBatch_Reaches100PercentCoverage_AndCatchesAll4Bugs()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_p3_bench_{Guid.NewGuid():N}");
        try
        {
            CreateSyntheticBenchGame(root);

            var vecReport = new ConditionStackVectorGenerator().Generate(root);
            Assert.True(vecReport.Vectors.Count >= 9);

            using var session = new HeadlessRuntimeSession();
            session.Initialize(root);

            var batchReport = session.RunBatch(new BatchRunRequest(
                Cases: vecReport.Vectors,
                MaxLineWidthChars: 44,
                CheckUnresolvedPlaceholders: true,
                CoverageScopeFunctions: ["SHOP_MENU", "KOJO_TALK", "ENDING_CHECK", "SELECT_DEMO"]));

            // 100% executable line coverage across all 4 functions including nested RAND:4 == 0!
            Assert.Equal(100.0, batchReport.Coverage.CoveragePercent);
            Assert.Empty(batchReport.Coverage.UncoveredByFile);

            // All 4 bugs detected as structured issues
            var allIssues = batchReport.Failures.SelectMany(f => f.Issues.Select(i => (f.FuncName, i.Code, i.LineText ?? i.Message))).ToList();

            Assert.Contains(allIssues, x => x.FuncName == "SHOP_MENU" && x.Code == "UI_OVERFLOW");
            Assert.Contains(allIssues, x => x.FuncName == "KOJO_TALK" && x.Code == "PLACEHOLDER_UNRESOLVED" && x.Item3.Contains("%CALLNAME:MASTER%"));
            Assert.Contains(allIssues, x => x.FuncName == "KOJO_TALK" && x.Code == "UI_OVERFLOW" && x.Item3.Contains("隐藏台词"));
            Assert.Contains(allIssues, x => x.FuncName == "ENDING_CHECK" && x.Code == "RUNTIME_ERROR" && x.Item3.Contains("BROKEN_PLACEHOLDER"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void McpServer_GenVectorsAndRunBatch_WorksEndToEnd()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_p3_mcp_{Guid.NewGuid():N}");
        try
        {
            CreateSyntheticBenchGame(root);
            var server = new McpServer(Path.Combine(root, "eratrans.db"));

            // 1. eratrans_gen_vectors
            string genReq = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 101,
                method = "tools/call",
                @params = new
                {
                    name = "eratrans_gen_vectors",
                    arguments = new { gameDir = root, functions = new[] { "KOJO_TALK", "ENDING_CHECK" } }
                }
            });
            var genResp = JsonNode.Parse(server.ProcessLine(genReq)!)!;
            Assert.False(genResp["result"]!["isError"]!.GetValue<bool>());
            var genPayload = JsonNode.Parse(genResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.True(genPayload["ok"]!.GetValue<bool>());
            Assert.True(genPayload["report"]!["Vectors"]!.AsArray().Count >= 6);

            // 2. eratrans_run_batch with autoGenerate: true
            string batchReq = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 102,
                method = "tools/call",
                @params = new
                {
                    name = "eratrans_run_batch",
                    arguments = new
                    {
                        gameDir = root,
                        autoGenerate = true,
                        maxLineWidthChars = 44,
                        coverageScopeFunctions = new[] { "SHOP_MENU", "KOJO_TALK", "ENDING_CHECK", "SELECT_DEMO" }
                    }
                }
            });
            var batchResp = JsonNode.Parse(server.ProcessLine(batchReq)!)!;
            Assert.False(batchResp["result"]!["isError"]!.GetValue<bool>());
            var batchPayload = JsonNode.Parse(batchResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.False(batchPayload["ok"]!.GetValue<bool>()); // Failures expected because of the 4 seeded bugs
            Assert.Equal(100.0, batchPayload["report"]!["Coverage"]!["CoveragePercent"]!.GetValue<double>());
            Assert.True(batchPayload["report"]!["FailedCases"]!.GetValue<int>() >= 3);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
