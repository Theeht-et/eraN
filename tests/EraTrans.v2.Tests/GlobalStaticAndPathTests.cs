using MinorShift.Emuera;
using MinorShift.Emuera.Runtime.Utils;
using Xunit;

namespace EraTrans.v2.Tests;

[Collection("EmueraEngine")]
public sealed class GlobalStaticAndPathTests
{
    [Fact]
    public void GlobalStatic_OpenScope_Isolates_And_Restores_On_Dispose()
    {
        Assert.False(GlobalStatic.HasActiveScope);
        GlobalStatic.tempDic["outer"] = 1;

        try
        {
            using (GlobalStatic.OpenScope())
            {
                Assert.True(GlobalStatic.HasActiveScope);
                Assert.False(GlobalStatic.tempDic.ContainsKey("outer"));
                GlobalStatic.tempDic["inner"] = 42;
                GlobalStatic.ForceQuitAndRestart = true;
                GlobalStatic.ExistPlugin = true;
            }

            Assert.False(GlobalStatic.HasActiveScope);
            Assert.False(GlobalStatic.tempDic.ContainsKey("inner"));
            Assert.False(GlobalStatic.ForceQuitAndRestart);
            Assert.False(GlobalStatic.ExistPlugin);
            Assert.Equal(1, GlobalStatic.tempDic["outer"]);
        }
        finally
        {
            GlobalStatic.Reset();
        }
    }

    [Fact]
    public async Task GlobalStatic_OpenScope_Is_ExceptionSafe_And_ConcurrentTasks_Are_Isolated()
    {
        Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            using var scope = GlobalStatic.OpenScope();
            GlobalStatic.tempDic["boom"] = 7;
            throw new InvalidOperationException("simulated");
        }));
        Assert.False(GlobalStatic.HasActiveScope);

        using var gate = new Barrier(2);
        var t1 = Task.Run(() =>
        {
            using var scope = GlobalStatic.OpenScope();
            GlobalStatic.tempDic["id"] = 101;
            GlobalStatic.ForceQuitAndRestart = true;
            gate.SignalAndWait(TimeSpan.FromSeconds(5));
            Assert.Equal(101, GlobalStatic.tempDic["id"]);
            Assert.True(GlobalStatic.ForceQuitAndRestart);
        });

        var t2 = Task.Run(() =>
        {
            using var scope = GlobalStatic.OpenScope();
            GlobalStatic.tempDic["id"] = 202;
            GlobalStatic.ForceQuitAndRestart = false;
            gate.SignalAndWait(TimeSpan.FromSeconds(5));
            Assert.Equal(202, GlobalStatic.tempDic["id"]);
            Assert.False(GlobalStatic.ForceQuitAndRestart);
        });

        await Task.WhenAll(t1, t2);
        Assert.False(GlobalStatic.HasActiveScope);
    }

    [Fact]
    public async Task GlobalStatic_ScopeHandle_Enter_Works_Across_ExecutionContext()
    {
        using var scope = GlobalStatic.OpenScope();
        GlobalStatic.tempDic["session"] = 99;

        bool seenInDetachedTask = false;
        Task task;
        using (ExecutionContext.SuppressFlow())
        {
            task = Task.Run(() =>
            {
                Assert.False(GlobalStatic.HasActiveScope);
                using (scope.Enter())
                {
                    Assert.True(GlobalStatic.HasActiveScope);
                    seenInDetachedTask = GlobalStatic.tempDic.TryGetValue("session", out long val) && val == 99;
                }
                Assert.False(GlobalStatic.HasActiveScope);
            });
        }
        await task;

        Assert.True(seenInDetachedTask);
    }

    [Fact]
    public void CaseInsensitivePath_Resolve_Prioritizes_Exact_Rejects_Ambiguous_And_Skips_Dot_Segments()
    {
        if (OperatingSystem.IsWindows())
            return;

        string tmpDir = Path.Combine(Path.GetTempPath(), $"era_path_test_{Guid.NewGuid():N}");
        string subDir = Path.Combine(tmpDir, "SubDir");
        Directory.CreateDirectory(subDir);

        try
        {
            string exactFile = Path.Combine(subDir, "Abl.csv");
            File.WriteAllText(exactFile, "test");

            // 1. Case-insensitive parent + filename resolution
            string resolved = CaseInsensitivePath.Resolve(Path.Combine(tmpDir, "subdir", "ABL.CSV"));
            Assert.Equal(exactFile, resolved);

            // 2. Dot segments are not matched as filenames
            string dotPath = Path.Combine(tmpDir, "NonExistent", ".");
            Assert.Equal(dotPath, CaseInsensitivePath.Resolve(dotPath));
            string dotDotPath = Path.Combine(tmpDir, "NonExistent", "..");
            Assert.Equal(dotDotPath, CaseInsensitivePath.Resolve(dotDotPath));

            // 3. Ambiguous case-only siblings: non-exact variant must not guess
            string lowerSibling = Path.Combine(subDir, "abl.csv");
            File.WriteAllText(lowerSibling, "test2");
            string ambiguousQuery = Path.Combine(tmpDir, "SubDir", "AbL.Csv");
            Assert.Equal(ambiguousQuery, CaseInsensitivePath.Resolve(ambiguousQuery));

            // 4. Exact Ordinal filename match still wins even when sibling differs only in case
            string exactNameUnderMismatchedParent = Path.Combine(tmpDir, "subdir", "Abl.csv");
            Assert.Equal(exactFile, CaseInsensitivePath.Resolve(exactNameUnderMismatchedParent));
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, true);
        }
    }
}
