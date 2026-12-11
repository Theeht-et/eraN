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
    public void SqliteStore_DeduplicatesAndAutoPropagatesWithStrictValidation()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"eratrans_test_{Guid.NewGuid():N}.db");
        try
        {
            string orig = "%CALLNAME:MASTER%が目を覚ました";
            string hash = AstExtractor.ComputeTextHash(orig);
            string sig = AstExtractor.ExtractPlaceholderSignature(orig);

            var bundle = new ExtractionBundle(
                Functions: [new ExtractedFunction("MORNING_EVENT", "ERB/07_Shop/00_ShopMain.erb", true, TranslationTier.L1_CoreSkeleton, 12)],
                Items:
                [
                    new ExtractedItem(hash, orig, TranslationTier.L1_CoreSkeleton, TextStage.Pending, sig,
                        "ERB/07_Shop/00_ShopMain.erb", "MORNING_EVENT", 5, 0, orig.Length, "PRINTFORML",
                        ["IF TALENT:捕虜 == 1"], null),
                    new ExtractedItem(hash, orig, TranslationTier.L2_ReachableGameplay, TextStage.Pending, sig,
                        "ERB/OLD FILE/EVENT.erb", "OLD_EVENT", 20, 0, orig.Length, "PRINTFORML",
                        [], null)
                ]
            );

            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var chunk = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton);
            Assert.NotNull(chunk);
            Assert.Single(chunk!.Items);
            Assert.Equal(["IF TALENT:捕虜 == 1"], chunk.Items[0].BranchPath);

            var badReport = store.CommitTranslations([new AgentCommitItem(hash, "醒来了")], strict: true);
            Assert.Equal(0, badReport.AcceptedCount);
            Assert.Equal(1, badReport.RejectedCount);

            var okReport = store.CommitTranslations([new AgentCommitItem(hash, "%CALLNAME:MASTER%醒来了")], strict: true);
            Assert.Equal(1, okReport.AcceptedCount);
            Assert.Equal(0, okReport.RejectedCount);
            Assert.Equal(2, okReport.PropagatedOccurrences);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }
}
