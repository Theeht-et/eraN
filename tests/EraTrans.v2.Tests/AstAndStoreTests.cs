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
            IF TALENT:捕虜 == 1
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
            Assert.Equal(["IF TALENT:捕虜 == 1"], branchItem.BranchPath);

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
            // UTF-8 without BOM
            File.WriteAllText(Path.Combine(erbDir, "Utf8NoBom.erb"),
                "@SHOW_SHOP\nPRINTL ニューゲーム\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            // Shift-JIS (CP932)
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
}
