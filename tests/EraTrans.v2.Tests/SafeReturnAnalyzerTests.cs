using EraTrans.Core.Models;
using EraTrans.Emuera;
using EraTrans.Host;
using EraTrans.Store;
using Xunit;

namespace EraTrans.v2.Tests;

public sealed class SafeReturnAnalyzerTests
{
    [Fact]
    public void SafeDisplayFunctions_ExtractReturnfAndLocalStrings_WriteBackAndPassVerifier()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eratrans_ret_safe_{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"eratrans_ret_safe_out_{Guid.NewGuid():N}");
        string dbPath = Path.Combine(root, "test.db");

        try
        {
            string csvDir = Path.Combine(root, "CSV");
            string erbDir = Path.Combine(root, "ERB");
            Directory.CreateDirectory(csvDir);
            Directory.CreateDirectory(erbDir);

            File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,テスト\n");
            File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
                @SYSTEM_TITLE
                PRINTFORML %GET_GREETING(1)%
                PRINTFORML %GET_WRAPPER()%
                PRINTFORML %GET_LOCAL_MSG()%

                @GET_GREETING(ARG)
                #FUNCTIONS
                IF ARG == 1
                    RETURNF "おはようございます"
                ELSE
                    RETURNF @"こんばんは、%CALLNAME:MASTER%"
                ENDIF

                @GET_WRAPPER
                #FUNCTIONS
                RETURNF GET_INNER_TITLE()

                @GET_INNER_TITLE
                #FUNCTIONS
                RETURNF "内部タイトル"

                @GET_LOCAL_MSG
                #FUNCTIONS
                #DIMS MSG
                MSG = ローカルメッセージ
                RETURNF MSG
                """);

            var bundle = new AstExtractor().ExtractFromGame(root);

            Assert.Contains(bundle.Items, i => i.Original == "おはようございます" && i.CommandKind == "RETURNF");
            Assert.Contains(bundle.Items, i => i.Original == "こんばんは、%CALLNAME:MASTER%" && i.CommandKind == "RETURNF");
            Assert.Contains(bundle.Items, i => i.Original == "内部タイトル" && i.CommandKind == "RETURNF");
            Assert.Contains(bundle.Items, i => i.Original == "ローカルメッセージ" && i.CommandKind == "RETURNF_LOCAL");
            Assert.NotNull(bundle.Diagnostics);
            Assert.True(bundle.Diagnostics!.SafeReturnFuncCount >= 4);
            Assert.True(bundle.Diagnostics!.SafeReturnTextCount >= 4);

            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var commits = new List<AgentCommitItem>();
            foreach (var entry in bundle.Items.GroupBy(i => i.TextHash).Select(g => g.First()))
            {
                if (entry.Original == "おはようございます") commits.Add(new AgentCommitItem(entry.TextHash, "早上好"));
                else if (entry.Original == "こんばんは、%CALLNAME:MASTER%") commits.Add(new AgentCommitItem(entry.TextHash, "晚上好，%CALLNAME:MASTER%"));
                else if (entry.Original == "内部タイトル") commits.Add(new AgentCommitItem(entry.TextHash, "内部标题"));
                else if (entry.Original == "ローカルメッセージ") commits.Add(new AgentCommitItem(entry.TextHash, "本地消息"));
            }

            var commitReport = store.CommitTranslations(commits, strict: true);
            Assert.Equal(0, commitReport.RejectedCount);
            Assert.Equal(4, commitReport.AcceptedCount);

            var wbReport = new SourceWriteBack().ApplyToDirectory(
                root,
                outDir,
                store.GetWriteBackOccurrences(),
                new WriteBackOptions(PreserveCsvIdentifiers: true, InjectDisplayNames: false));

            Assert.Equal(0, wbReport.SkippedOccurrences);

            string rewritten = File.ReadAllText(Path.Combine(outDir, "ERB", "MAIN.ERB"));
            Assert.Contains("RETURNF \"早上好\"", rewritten);
            Assert.Contains("RETURNF @\"晚上好，%CALLNAME:MASTER%\"", rewritten);
            Assert.Contains("RETURNF \"内部标题\"", rewritten);
            Assert.Contains("MSG = 本地消息", rewritten);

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
    public void UnsafeKeyAndLogicFunctions_AreBlockedFromExtraction()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eratrans_ret_unsafe_{Guid.NewGuid():N}");

        try
        {
            string csvDir = Path.Combine(root, "CSV");
            string erbDir = Path.Combine(root, "ERB");
            Directory.CreateDirectory(csvDir);
            Directory.CreateDirectory(erbDir);

            File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,テスト\n");
            File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n");
            File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
                @SYSTEM_TITLE
                IF GET_KEY_FLAG() == "はい"
                    PRINTL OK
                ENDIF
                LOCAL = GETNUM(ABL, GET_ABL_KEY())
                PRINTFORML %GET_KEY_LOCAL()%
                PRINTFORML %GET_DYNAMIC_DESC()%
                LOCALS = %CALC_INTERNAL_CODE()%

                @GET_KEY_FLAG
                #FUNCTIONS
                RETURNF "はい"

                @GET_ABL_KEY
                #FUNCTIONS
                RETURNF "体力"

                @GET_KEY_LOCAL
                #FUNCTIONS
                #DIMS KEYNAME
                KEYNAME = 気力
                LOCAL = GETNUM(ABL, KEYNAME)
                RETURNF KEYNAME

                @GET_DYNAMIC_DESC
                #FUNCTIONS
                RETURNF "動的説明文"

                @CALC_INTERNAL_CODE
                #FUNCTIONS
                RETURNF "内部コード"
                """);

            var bundle = new AstExtractor().ExtractFromGame(root);

            Assert.DoesNotContain(bundle.Items, i => i.Original == "はい");
            Assert.DoesNotContain(bundle.Items, i => i.Original == "体力" && i.CommandKind == "RETURNF");
            Assert.DoesNotContain(bundle.Items, i => i.Original == "気力" && i.CommandKind == "RETURNF_LOCAL");
            Assert.Contains(bundle.Items, i => i.Original == "動的説明文" && i.CommandKind == "RETURNF");
            Assert.DoesNotContain(bundle.Items, i => i.Original == "内部コード");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ZeroCallSiteFunctions_RespectDisplaySemanticFallback()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eratrans_ret_fallback_{Guid.NewGuid():N}");

        try
        {
            string csvDir = Path.Combine(root, "CSV");
            string erbDir = Path.Combine(root, "ERB");
            Directory.CreateDirectory(csvDir);
            Directory.CreateDirectory(erbDir);

            File.WriteAllText(Path.Combine(csvDir, "GameBase.csv"), "タイトル,テスト\n");
            File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
                @SYSTEM_TITLE
                PRINTL テスト

                @ITEM_DESCRIPTION_1
                #FUNCTIONS
                RETURNF "これは説明テキストです"

                @SYS_MODE_TAG
                #FUNCTIONS
                RETURNF "モード識別子"
                """);

            var bundle = new AstExtractor().ExtractFromGame(root);

            Assert.Contains(bundle.Items, i => i.Original == "これは説明テキストです" && i.CommandKind == "RETURNF");
            Assert.DoesNotContain(bundle.Items, i => i.Original == "モード識別子");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
