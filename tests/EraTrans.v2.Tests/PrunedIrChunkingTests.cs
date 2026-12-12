using EraTrans.Core.Models;
using EraTrans.Emuera;
using EraTrans.Host.Translation;
using EraTrans.Store;
using Xunit;

namespace EraTrans.v2.Tests;

[Collection("EmueraEngine")]
public sealed class PrunedIrChunkingTests
{
    [Fact]
    public void BuildNextIr_SeparatesCsvFromErb_AndEmitsPerFileHeadersAcrossErbFiles()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_ir_chunk_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        string dbPath = Path.Combine(root, "eratrans.db");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(csvDir, "Exp.csv"), "0,絶頂経験\n1,精液経験\n");
        File.WriteAllText(Path.Combine(erbDir, "A_MENU.ERB"), """
            @SYSTEM_TITLE
            IF FLAG:0 == 1
                PRINT テストの
                PRINT 画面です
            ENDIF
            """);
        File.WriteAllText(Path.Combine(erbDir, "B_SHOP.ERB"), """
            @SHOW_SHOP
            PRINTL ショップへようこそ
            """);

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var proto = new PrunedIrProtocol();

            // 1. 第一个 chunk 只应包含 CSV/Exp.csv，绝不把后面的 ERB 混进来
            var csvPayload = proto.BuildNextIr(store, TranslationTier.L1_CoreSkeleton, maxChars: 12000, maxEntries: 200);
            Assert.NotNull(csvPayload);
            Assert.Equal("__CSV__", csvPayload!.FuncName);
            Assert.Equal("CSV/Exp.csv", csvPayload.RelFile);
            Assert.Equal(2, csvPayload.ItemCount);
            Assert.Contains("[FUNC] @__CSV__ (CSV/Exp.csv)", csvPayload.IrPrompt);
            Assert.DoesNotContain("SYSTEM_TITLE", csvPayload.IrPrompt);
            Assert.DoesNotContain("SHOW_SHOP", csvPayload.IrPrompt);

            // 提交 CSV 译文后，下一个 chunk 跨越两个 ERB 文件
            var csvCommits = csvPayload.IdMap.Select(kv => new AgentCommitItem(kv.Key == "1" ? kv.Value.Hash : kv.Value.Hash, kv.Value.Original + "_译")).ToList();
            store.CommitTranslations(csvCommits, strict: true);

            // 2. 第二个 chunk 跨越 A_MENU.ERB 和 B_SHOP.ERB，正文中应分段输出各自 [FUNC] 标题并正确闭合前一个分支
            var erbPayload = proto.BuildNextIr(store, TranslationTier.L1_CoreSkeleton, maxChars: 12000, maxEntries: 200);
            Assert.NotNull(erbPayload);
            Assert.Equal("SYSTEM_TITLE (+1 funcs)", erbPayload!.FuncName);
            Assert.Equal("ERB/SYSTEM/A_MENU.ERB (+1 files)", erbPayload.RelFile);
            Assert.Equal(3, erbPayload.ItemCount);
            Assert.Contains("[FUNC] @SYSTEM_TITLE (ERB/SYSTEM/A_MENU.ERB)", erbPayload.IrPrompt);
            Assert.Contains("[/CONCAT_GROUP]", erbPayload.IrPrompt);
            Assert.Contains("# ENDIF", erbPayload.IrPrompt);
            Assert.Contains("[FUNC] @SHOW_SHOP (ERB/SYSTEM/B_SHOP.ERB)", erbPayload.IrPrompt);

            int ifCloseIdx = erbPayload.IrPrompt.IndexOf("# ENDIF", StringComparison.Ordinal);
            int secondFuncIdx = erbPayload.IrPrompt.IndexOf("[FUNC] @SHOW_SHOP", StringComparison.Ordinal);
            Assert.True(ifCloseIdx > 0 && secondFuncIdx > ifCloseIdx);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
