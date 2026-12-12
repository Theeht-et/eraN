using EraTrans.Core.Models;
using MinorShift.Emuera.Analysis;

namespace EraTrans.Emuera;

/// <summary>
/// 无头 Emuera 引擎校验器：对原始或导出后的游戏目录执行完整加载与解析，
/// 用于验证翻译写回是否引入新的标识符错误或脚本语法错误。
/// </summary>
public sealed class EmueraVerifier
{
    public EmueraVerifyReport Verify(string gameDirectory, int sampleLimit = 30)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDirectory}");

        var res = EmueraAnalyzer.AnalyzeProject(gameDirectory);
        int l1 = res.Diagnostics.Count(d => d.Level == 1);
        int l2 = res.Diagnostics.Count(d => d.Level == 2);
        int l3 = res.Diagnostics.Count(d => d.Level >= 3);

        var samples = res.Diagnostics
            .OrderByDescending(d => d.Level)
            .Take(Math.Max(0, sampleLimit))
            .Select(d => new EmueraDiagnosticItem(d.Level, d.File, d.Line, d.Message ?? string.Empty))
            .ToList();

        return new EmueraVerifyReport(
            Success: res.Success,
            FileCount: res.FileCount,
            ElapsedMs: res.ElapsedMs,
            Level1Count: l1,
            Level2Count: l2,
            Level3Count: l3,
            SampleDiagnostics: samples
        );
    }
}
