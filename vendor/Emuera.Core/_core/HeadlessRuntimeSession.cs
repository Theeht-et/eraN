using MinorShift.Emuera.Forms;
using MinorShift.Emuera.GameView;
using MinorShift.Emuera.Runtime;
using MinorShift.Emuera.Runtime.Config;
using MinorShift.Emuera.Runtime.Config.JSON;
using MinorShift.Emuera.Runtime.Script.Parser;
using MinorShift.Emuera.Runtime.Utils;
using MinorShift.Emuera.Runtime.Utils.EvilMask;
using MinorShift.Emuera.UI.Game;
using MinorShift.Emuera.UI.Game.Image;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using static MinorShift.Emuera.Runtime.Utils.EvilMask.Utils;
using EProcess = MinorShift.Emuera.GameProc.Process;

namespace MinorShift.Emuera.Headless;

public sealed record HeadlessButton(string Text, string Value, bool IsInteger);

public sealed record HeadlessStepResult(
    bool IsWaitingForInput,
    string? PendingInputType,
    int WaitSkippedCount,
    IReadOnlyList<string> OutputLines,
    IReadOnlyList<HeadlessButton> Buttons,
    IReadOnlyList<string> Errors
);

/// <summary>
/// 阶段 2 完整无头运行时控制台：
/// 1) 精确维护 LineCount / NewLine / deleteLine / ClearDisplay 状态，避免 WHILE LINECOUNT < N 死循环；
/// 2) 自动跳过 WAIT / TWAIT 阻塞并计数；
/// 3) 结构化捕获输出文本、按钮列表、运行时错误与待输入请求；
/// 4) 使用纯托管 StringMeasure，零 WinForms / Win32 PInvoke 依赖。
/// </summary>
internal sealed class HeadlessRuntimeConsole : IConsoleOutput
{
    private readonly StringMeasure _strMeasure = new();
    private int _lineCount;

    public List<string> Lines { get; } = [];
    public List<HeadlessButton> Buttons { get; } = [];
    public List<string> Errors { get; } = [];
    public InputRequest? PendingInput { get; private set; }
    public int WaitCount { get; private set; }
    public int InputCount { get; private set; }

    public bool IsRunning { get; set; } = true;
    public bool RunERBFromMemory { get; set; }
    public bool IsActive => true;
    public bool IsTimeOut => false;
    public bool Enabled => false;
    public bool EmptyLine => Lines.Count == 0;
    public bool noOutputLog { get; set; } = true;
    public bool MesSkip { get; set; } = true;
    public bool AlwaysRefresh { get; set; }
    public bool UseSetColorStyle { get; set; }
    public bool UseUserStyle { get; set; }
    public bool updatedGeneration { get; set; }
    public bool LastLineIsEmpty => false;
    public bool LastLineIsTemporary => false;
    public int LastButtonGeneration => 0;
    public int NewButtonGeneration => 0;
    public int GetLineNo => _lineCount;
    public long LineCount => _lineCount;
    public int ClientWidth => Config.WindowX > 0 ? Config.WindowX : 800;
    public int ClientHeight => Config.WindowY > 0 ? Config.WindowY : 600;
    public Color bgColor { get; set; }
    public DisplayLineAlignment Alignment { get; set; }
    public ConsoleRedraw Redraw => ConsoleRedraw.Normal;
    public StringStyle StringStyle => default;
    public StringMeasure StrMeasure => _strMeasure;
    public PrintStringBuffer PrintBuffer => null!;
    public List<ConsoleDisplayLine> DisplayLineList => [];
    public Dictionary<int, List<AConsoleDisplayNode>> EscapedParts => [];
    public ConsoleButtonString PointingSring => null!;
    public ConsoleDisplayLine[] GetDisplayLines(long lineNo) => [];
    public ConsoleDisplayLine[] PopDisplayingLines() => [];
    public int GetLinePointY(int lineNo) => 0;
    public MainWindow Window => null!;
    public ConsoleButtonString[] bitmapCacheArray => [];
    public nint bitmapCacheArrayIndex { get; set; }
    public bool bitmapCacheEnabledForNextLine { get; set; }

    public void BeginNewStep()
    {
        Lines.Clear();
        Buttons.Clear();
        Errors.Clear();
        PendingInput = null;
        WaitCount = 0;
        IsRunning = true;
    }

    public void UpdateGeneration() { }
    public void forceUpdateGeneration() { }
    public void SetRedraw(long i) { }
    public void setRedrawTimer(int tickcount) { }
    public void RefreshStrings(bool force_Paint) { }
    public void ReloadErbFinished() { }

    public void Print(string str, bool lineEnd = true)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
    }

    public void PrintC(string str, bool alignmentRight)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
    }

    public void PrintSingleLine(string str)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
        _lineCount++;
    }

    public void PrintSingleLine(string str, bool temporary)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
        if (!temporary) _lineCount++;
    }

    public void PrintPlain(string str)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
    }

    public void PrintPlainWithSingleLineFix(string str)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
        _lineCount++;
    }

    public void PrintError(string str)
    {
        if (!string.IsNullOrEmpty(str)) Errors.Add(str);
    }

    public void PrintSystemLine(string str)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
    }

    public void PrintWarning(string str, ScriptPosition? position, int level)
    {
        if (level >= 2)
            Errors.Add($"L{level} {position?.Filename}:{position?.LineNo} {str}");
    }

    public void PrintErrorButton(string str, ScriptPosition? pos, int level = 0)
    {
        Errors.Add($"ERRBTN L{level} {pos?.Filename}:{pos?.LineNo} {str}");
    }

    public void PrintFlush(bool force) { }
    public void PrintTemporaryLine(string str) { }
    public void PrintBar() { Lines.Add("----"); }
    public void printCustomBar(string barStr, bool isConst) { Lines.Add(barStr); }

    public void PrintButton(string str, string p)
    {
        Buttons.Add(new HeadlessButton(str, p, false));
        Lines.Add(str);
    }

    public void PrintButton(string str, long p)
    {
        Buttons.Add(new HeadlessButton(str, p.ToString(CultureInfo.InvariantCulture), true));
        Lines.Add(str);
    }

    public void PrintButtonC(string str, string p, bool isRight)
    {
        Buttons.Add(new HeadlessButton(str, p, false));
        Lines.Add(str);
    }

    public void PrintButtonC(string str, long p, bool isRight)
    {
        Buttons.Add(new HeadlessButton(str, p.ToString(CultureInfo.InvariantCulture), true));
        Lines.Add(str);
    }

    public void PrintHtml(string str, bool toPrintBuffer)
    {
        if (!string.IsNullOrEmpty(str)) Lines.Add(str);
        if (!toPrintBuffer) _lineCount++;
    }

    public void PrintHTMLIsland(string html) { }
    public void ClearHTMLIsland() { }
    public void PrintImg(string name, string nameb, string namem, MixedNum height, MixedNum width, MixedNum ypos) { }
    public void PrintShape(string type, MixedNum[] param) { }

    public void NewLine()
    {
        _lineCount++;
    }

    public void deleteLine(int argNum)
    {
        _lineCount = Math.Max(0, _lineCount - Math.Max(0, argNum));
    }

    public void ClearText()
    {
        _lineCount = 0;
        Lines.Clear();
        Buttons.Clear();
    }

    public void ClearDisplay()
    {
        _lineCount = 0;
        Lines.Clear();
        Buttons.Clear();
    }

    public void ResetStyle() { }
    public void SetStringStyle(FontStyle fs) { }
    public void SetStringStyle(Color color) { }
    public void SetBgColor(Color color) { }
    public void SetFont(string fontname) { }
    public void SetToolTipColor(Color foreColor, Color backColor) { }
    public void SetToolTipDelay(int delay) { }
    public void SetToolTipDuration(int duration) { }
    public void SetToolTipFontName(string fn) { }
    public void SetToolTipFontSize(long fs) { }
    public void SetToolTipFormat(long f) { }
    public void SetToolTipImg(bool b) { }
    public void CustomToolTip(bool b) { }
    public void AddBackgroundImage(string name, long depth, float opacity) { }
    public void RemoveBackground(string key) { }
    public void ClearBackgroundImage() { }
    public void CBG_Clear() { }
    public void CBG_ClearBMap() { }
    public void CBG_ClearButton() { }
    public void CBG_ClearRange(int zmin, int zmax) { }
    public bool CBG_SetButtonImage(int buttonValue, ASprite imageN, ASprite imageB, int x, int y, int zdepth, string tooltip = null!) => false;
    public bool CBG_SetButtonMap(GraphicsImage gra) => false;
    public bool CBG_SetGraphics(GraphicsImage gra, int x, int y, int zdepth) => false;
    public bool CBG_SetImage(ASprite image, int x, int y, int zdepth) => false;
    public bool ButtonIsPointing(ConsoleButtonString button) => false;
    public bool ButtonIsSelected(ConsoleButtonString button) => false;
    public Point GetMousePosition() => Point.Empty;
    public bool MoveMouse(Point point) => false;
    public void setStBar(string barStr) { }
    public string getStBar(string barStr) => string.Empty;
    public string getDefStBar() => string.Empty;
    public void SetWindowTitle(string str) { }
    public string GetWindowTitle() => string.Empty;

    public void ThrowError(bool playSound)
    {
        IsRunning = false;
    }

    public void ThrowTitleError(bool error)
    {
        IsRunning = false;
    }

    public void WaitInput(InputRequest req)
    {
        if (req.InputType is InputType.EnterKey or InputType.AnyKey or InputType.Void)
        {
            WaitCount++;
            return;
        }
        InputCount++;
        PendingInput = req;
        IsRunning = false;
    }

    public void ReadAnyKey(bool anykey = false, bool stopMesskip = false)
    {
        WaitCount++;
    }

    public void Await(int time)
    {
        WaitCount++;
    }

    public void forceStopTimer() { }
    public void Quit() { IsRunning = false; }
    public void ForceQuit() { IsRunning = false; }
    public bool OutputLog(string filename, bool hideInfo) => true;
    public bool OutputSystemLog(string filename) => true;
    public void DebugAddTraceLog(string str) { }
    public void DebugRemoveTraceLog() { }
    public void DebugClearTraceLog() { }
    public void DebugClear() { }
    public void DebugNewLine() { }
    public void DebugPrint(string str) { }
    public void Dispose() => _strMeasure.Dispose();
}

/// <summary>
/// 无头 Emuera 运行时会话：支持加载游戏、启动标题、单步/批量输入、以及基于 MemoryStream 的内存快照与恢复。
/// </summary>
public sealed partial class HeadlessRuntimeSession : IDisposable
{
    private static object EngineLock => MinorShift.Emuera.Analysis.EmueraAnalyzer.Gate;
    private GlobalStatic.ScopeHandle? _globalScope;
    private HeadlessRuntimeConsole? _console;
    private EProcess? _process;
    private bool _initialized;
    private string? _gameDirectory;

    public bool Initialize(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDirectory}");

        lock (EngineLock)
        {
            _globalScope?.Dispose();
            _globalScope = GlobalStatic.OpenScope();
            _gameDirectory = Path.GetFullPath(gameDirectory);
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;

            GlobalStatic.Reset();
            ParserMediator.ClearWarningList();
            ParserMediator.RenameDic.Clear();
            LexicalAnalyzer.UseMacro = false;
            Program.AnalysisFiles = null;
            Program.AnalysisMode = false;

            Program.SetDirPaths(gameDirectory);
            Program.CsvDir = CaseInsensitivePath.Resolve(Program.CsvDir);
            Program.ErbDir = CaseInsensitivePath.Resolve(Program.ErbDir);

            ConfigData.Instance.LoadConfig();
            ConfigData.Instance.GetConfigItem(ConfigCode.IgnoreUncalledFunction).SetValue(false);
            Config.SetConfig(ConfigData.Instance);
            JSONConfig.Load();
            Lang.LoadLanguageFiles();
            Lang.SetLanguage();

            _console?.Dispose();
            _console = new HeadlessRuntimeConsole();
            ParserMediator.Initialize(_console);
            Preload.Clear();
            Preload.Load(Program.ErbDir).GetAwaiter().GetResult();
            Preload.Load(Program.CsvDir).GetAwaiter().GetResult();

            GlobalStatic.Console = _console;
            _process = new EProcess(_console);
            GlobalStatic.Process = _process;

            _initialized = _process.Initialize(null).GetAwaiter().GetResult();
            return _initialized;
        }
    }

    public HeadlessStepResult BeginTitle()
    {
        EnsureReady();
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            _console!.BeginNewStep();
            _process!.BeginTitle();
            _process.DoScript();
            return BuildStepResult();
        }
    }

    public HeadlessStepResult SendInteger(long value)
    {
        EnsureReady();
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            _console!.BeginNewStep();
            _process!.InputInteger(value);
            _process.DoScript();
            return BuildStepResult();
        }
    }

    public HeadlessStepResult SendString(string value)
    {
        EnsureReady();
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            _console!.BeginNewStep();
            _process!.InputString(value);
            _process.DoScript();
            return BuildStepResult();
        }
    }

    public byte[] CaptureSnapshot()
    {
        EnsureReady();
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            var vData = GlobalStatic.VEvaluator.VariableData;
            using var ms = new MemoryStream();
            using (var writer = new EraDataWriter(ms, leaveOpen: true))
            {
                vData.SaveToStreamExtended(writer);
            }
            return ms.ToArray();
        }
    }

    public void RestoreSnapshot(byte[] snapshot)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (EngineLock)
        {
            using var _ = _globalScope?.Enter();
            var vData = GlobalStatic.VEvaluator.VariableData;
            using var ms = new MemoryStream(snapshot, writable: false);
            using var reader = new EraDataReader(ms, leaveOpen: true);
            vData.LoadFromStreamExtended(reader, 1808);
        }
    }

    public int MeasureDisplayWidth(string text)
    {
        EnsureReady();
        return _console!.StrMeasure.GetDisplayLength(text, null);
    }

    private HeadlessStepResult BuildStepResult()
    {
        return new HeadlessStepResult(
            IsWaitingForInput: _console!.PendingInput != null,
            PendingInputType: _console.PendingInput?.InputType.ToString(),
            WaitSkippedCount: _console.WaitCount,
            OutputLines: _console.Lines.ToArray(),
            Buttons: _console.Buttons.ToArray(),
            Errors: _console.Errors.ToArray()
        );
    }

    private void EnsureReady()
    {
        if (!_initialized || _console == null || _process == null)
            throw new InvalidOperationException("HeadlessRuntimeSession is not initialized.");
    }

    public void Dispose()
    {
        lock (EngineLock)
        {
            _globalScope?.Dispose();
            _globalScope = null;
            ParserMediator.ClearWarningList();
            ParserMediator.Initialize(null);
            Preload.Clear();
            MinorShift.Emuera.UI.FontFactory.ClearFont();
            _console?.Dispose();
            _console = null;
            _process = null;
            _initialized = false;
        }
    }
}
