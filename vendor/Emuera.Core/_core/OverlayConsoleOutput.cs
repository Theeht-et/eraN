using MinorShift.Emuera.Forms;
using MinorShift.Emuera.Runtime;
using MinorShift.Emuera.Runtime.Utils;
using MinorShift.Emuera.UI.Game;
using MinorShift.Emuera.UI.Game.Image;
using static MinorShift.Emuera.Runtime.Utils.EvilMask.Utils;
using System;
using System.Collections.Generic;
using System.Drawing;

namespace MinorShift.Emuera.GameView;

/// <summary>
/// IConsoleOutput 的非破坏性运行时翻译装饰器：拦截文本、按钮与 HTML 输出并实时替换为译文。
/// </summary>
internal sealed class OverlayConsoleOutput : IConsoleOutput
{
	private readonly IConsoleOutput _inner;
	private readonly Func<string, string> _translate;

	public OverlayConsoleOutput(IConsoleOutput inner, Func<string, string> translate)
	{
		_inner = inner ?? throw new ArgumentNullException(nameof(inner));
		_translate = translate ?? (static s => s);
	}

	private string Tr(string str) => string.IsNullOrEmpty(str) ? str : _translate(str);

	public bool RunERBFromMemory { get => _inner.RunERBFromMemory; set => _inner.RunERBFromMemory = value; }
	public bool IsRunning => _inner.IsRunning;
	public bool IsActive => _inner.IsActive;
	public bool IsTimeOut => _inner.IsTimeOut;
	public bool Enabled => _inner.Enabled;
	public bool EmptyLine => _inner.EmptyLine;
	public bool noOutputLog { get => _inner.noOutputLog; set => _inner.noOutputLog = value; }
	public bool MesSkip { get => _inner.MesSkip; set => _inner.MesSkip = value; }
	public bool AlwaysRefresh { get => _inner.AlwaysRefresh; set => _inner.AlwaysRefresh = value; }
	public bool UseSetColorStyle { get => _inner.UseSetColorStyle; set => _inner.UseSetColorStyle = value; }
	public bool UseUserStyle { get => _inner.UseUserStyle; set => _inner.UseUserStyle = value; }
	public bool updatedGeneration { get => _inner.updatedGeneration; set => _inner.updatedGeneration = value; }
	public bool LastLineIsEmpty => _inner.LastLineIsEmpty;
	public bool LastLineIsTemporary => _inner.LastLineIsTemporary;
	public int LastButtonGeneration => _inner.LastButtonGeneration;
	public int NewButtonGeneration => _inner.NewButtonGeneration;
	public int GetLineNo => _inner.GetLineNo;
	public long LineCount => _inner.LineCount;
	public int ClientWidth => _inner.ClientWidth;
	public int ClientHeight => _inner.ClientHeight;
	public Color bgColor { get => _inner.bgColor; set => _inner.bgColor = value; }
	public DisplayLineAlignment Alignment { get => _inner.Alignment; set => _inner.Alignment = value; }
	public ConsoleRedraw Redraw => _inner.Redraw;

	public StringStyle StringStyle => _inner.StringStyle;
	public StringMeasure StrMeasure => _inner.StrMeasure;
	public PrintStringBuffer PrintBuffer => _inner.PrintBuffer;
	public List<ConsoleDisplayLine> DisplayLineList => _inner.DisplayLineList;
	public Dictionary<int, List<AConsoleDisplayNode>> EscapedParts => _inner.EscapedParts;
	public ConsoleButtonString PointingSring => _inner.PointingSring;
	public ConsoleDisplayLine[] GetDisplayLines(long lineNo) => _inner.GetDisplayLines(lineNo);
	public ConsoleDisplayLine[] PopDisplayingLines() => _inner.PopDisplayingLines();
	public int GetLinePointY(int lineNo) => _inner.GetLinePointY(lineNo);
	public MainWindow Window => _inner.Window;

	public ConsoleButtonString[] bitmapCacheArray => _inner.bitmapCacheArray;
	public nint bitmapCacheArrayIndex { get => _inner.bitmapCacheArrayIndex; set => _inner.bitmapCacheArrayIndex = value; }
	public bool bitmapCacheEnabledForNextLine { get => _inner.bitmapCacheEnabledForNextLine; set => _inner.bitmapCacheEnabledForNextLine = value; }

	public void UpdateGeneration() => _inner.UpdateGeneration();
	public void forceUpdateGeneration() => _inner.forceUpdateGeneration();
	public void SetRedraw(long i) => _inner.SetRedraw(i);
	public void setRedrawTimer(int tickcount) => _inner.setRedrawTimer(tickcount);
	public void RefreshStrings(bool force_Paint) => _inner.RefreshStrings(force_Paint);
	public void ReloadErbFinished() => _inner.ReloadErbFinished();

	// ===== 文本输出拦截 =====
	public void Print(string str, bool lineEnd = true) => _inner.Print(Tr(str), lineEnd);
	public void PrintC(string str, bool alignmentRight) => _inner.PrintC(Tr(str), alignmentRight);
	public void PrintSingleLine(string str) => _inner.PrintSingleLine(Tr(str));
	public void PrintSingleLine(string str, bool temporary) => _inner.PrintSingleLine(Tr(str), temporary);
	public void PrintPlain(string str) => _inner.PrintPlain(Tr(str));
	public void PrintPlainWithSingleLineFix(string str) => _inner.PrintPlainWithSingleLineFix(Tr(str));
	public void PrintError(string str) => _inner.PrintError(str);
	public void PrintErrorButton(string str, ScriptPosition? pos, int level = 0) => _inner.PrintErrorButton(str, pos, level);
	public void PrintSystemLine(string str) => _inner.PrintSystemLine(Tr(str));
	public void PrintWarning(string str, ScriptPosition? position, int level) => _inner.PrintWarning(str, position, level);
	public void PrintFlush(bool force) => _inner.PrintFlush(force);
	public void PrintTemporaryLine(string str) => _inner.PrintTemporaryLine(Tr(str));
	public void PrintBar() => _inner.PrintBar();
	public void printCustomBar(string barStr, bool isConst) => _inner.printCustomBar(barStr, isConst);
	public void PrintButton(string str, string p) => _inner.PrintButton(Tr(str), p);
	public void PrintButton(string str, long p) => _inner.PrintButton(Tr(str), p);
	public void PrintButtonC(string str, string p, bool isRight) => _inner.PrintButtonC(Tr(str), p, isRight);
	public void PrintButtonC(string str, long p, bool isRight) => _inner.PrintButtonC(Tr(str), p, isRight);
	public void PrintHtml(string str, bool toPrintBuffer) => _inner.PrintHtml(Tr(str), toPrintBuffer);
	public void PrintHTMLIsland(string html) => _inner.PrintHTMLIsland(Tr(html));
	public void ClearHTMLIsland() => _inner.ClearHTMLIsland();
	public void PrintImg(string name, string nameb, string namem, MixedNum height, MixedNum width, MixedNum ypos) =>
		_inner.PrintImg(name, nameb, namem, height, width, ypos);
	public void PrintShape(string type, MixedNum[] param) => _inner.PrintShape(type, param);
	public void NewLine() => _inner.NewLine();
	public void deleteLine(int argNum) => _inner.deleteLine(argNum);
	public void ClearText() => _inner.ClearText();
	public void ClearDisplay() => _inner.ClearDisplay();

	public void ResetStyle() => _inner.ResetStyle();
	public void SetStringStyle(FontStyle fs) => _inner.SetStringStyle(fs);
	public void SetStringStyle(Color color) => _inner.SetStringStyle(color);
	public void SetBgColor(Color color) => _inner.SetBgColor(color);
	public void SetFont(string fontname) => _inner.SetFont(fontname);
	public void SetToolTipColor(Color foreColor, Color backColor) => _inner.SetToolTipColor(foreColor, backColor);
	public void SetToolTipDelay(int delay) => _inner.SetToolTipDelay(delay);
	public void SetToolTipDuration(int duration) => _inner.SetToolTipDuration(duration);
	public void SetToolTipFontName(string fn) => _inner.SetToolTipFontName(fn);
	public void SetToolTipFontSize(long fs) => _inner.SetToolTipFontSize(fs);
	public void SetToolTipFormat(long f) => _inner.SetToolTipFormat(f);
	public void SetToolTipImg(bool b) => _inner.SetToolTipImg(b);
	public void CustomToolTip(bool b) => _inner.CustomToolTip(b);

	public void AddBackgroundImage(string name, long depth, float opacity) => _inner.AddBackgroundImage(name, depth, opacity);
	public void RemoveBackground(string key) => _inner.RemoveBackground(key);
	public void ClearBackgroundImage() => _inner.ClearBackgroundImage();

	public void CBG_Clear() => _inner.CBG_Clear();
	public void CBG_ClearBMap() => _inner.CBG_ClearBMap();
	public void CBG_ClearButton() => _inner.CBG_ClearButton();
	public void CBG_ClearRange(int zmin, int zmax) => _inner.CBG_ClearRange(zmin, zmax);
	public bool CBG_SetButtonImage(int buttonValue, ASprite imageN, ASprite imageB, int x, int y, int zdepth, string tooltip = null) =>
		_inner.CBG_SetButtonImage(buttonValue, imageN, imageB, x, y, zdepth, tooltip);
	public bool CBG_SetButtonMap(GraphicsImage gra) => _inner.CBG_SetButtonMap(gra);
	public bool CBG_SetGraphics(GraphicsImage gra, int x, int y, int zdepth) => _inner.CBG_SetGraphics(gra, x, y, zdepth);
	public bool CBG_SetImage(ASprite image, int x, int y, int zdepth) => _inner.CBG_SetImage(image, x, y, zdepth);

	public bool ButtonIsPointing(ConsoleButtonString button) => _inner.ButtonIsPointing(button);
	public bool ButtonIsSelected(ConsoleButtonString button) => _inner.ButtonIsSelected(button);
	public Point GetMousePosition() => _inner.GetMousePosition();
	public bool MoveMouse(Point point) => _inner.MoveMouse(point);

	public void setStBar(string barStr) => _inner.setStBar(Tr(barStr));
	public string getStBar(string barStr) => _inner.getStBar(barStr);
	public string getDefStBar() => _inner.getDefStBar();
	public void SetWindowTitle(string str) => _inner.SetWindowTitle(Tr(str));
	public string GetWindowTitle() => _inner.GetWindowTitle();

	public void ThrowError(bool playSound) => _inner.ThrowError(playSound);
	public void ThrowTitleError(bool error) => _inner.ThrowTitleError(error);
	public void WaitInput(InputRequest req) => _inner.WaitInput(req);
	public void ReadAnyKey(bool anykey = false, bool stopMesskip = false) => _inner.ReadAnyKey(anykey, stopMesskip);
	public void Await(int time) => _inner.Await(time);
	public void forceStopTimer() => _inner.forceStopTimer();
	public void Quit() => _inner.Quit();
	public void ForceQuit() => _inner.ForceQuit();

	public bool OutputLog(string filename, bool hideInfo) => _inner.OutputLog(filename, hideInfo);
	public bool OutputSystemLog(string filename) => _inner.OutputSystemLog(filename);

	public void DebugAddTraceLog(string str) => _inner.DebugAddTraceLog(str);
	public void DebugRemoveTraceLog() => _inner.DebugRemoveTraceLog();
	public void DebugClearTraceLog() => _inner.DebugClearTraceLog();
	public void DebugClear() => _inner.DebugClear();
	public void DebugNewLine() => _inner.DebugNewLine();
	public void DebugPrint(string str) => _inner.DebugPrint(str);

	public void Dispose() => _inner.Dispose();
}
