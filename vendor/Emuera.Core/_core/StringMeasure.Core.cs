using MinorShift.Emuera.Runtime.Config;
using System;
using System.Drawing;
using System.Text;

namespace MinorShift.Emuera.UI.Game;

/// <summary>
/// 跨平台无头文本宽度测量器（纯托管东亚等宽计算，不依赖 Win32 PInvoke / GDI+）。
/// </summary>
internal sealed class StringMeasure : IDisposable
{
    private readonly float _halfWidthPx;

    public StringMeasure()
    {
        float fontSize = Config.FontSize > 0 ? Config.FontSize : 18f;
        _halfWidthPx = Math.Max(1f, fontSize / 2f);
    }

    public int GetDisplayLength(ReadOnlySpan<char> chars, Font? f)
    {
        if (chars.IsEmpty) return 0;
        int cells = 0;
        foreach (Rune rune in chars.EnumerateRunes())
        {
            int v = rune.Value;
            if (v is '\r' or '\n') continue;
            if (v == '\t') { cells += 8; continue; }
            cells += IsEastAsianWide(v) ? 2 : 1;
        }
        return (int)Math.Ceiling(cells * _halfWidthPx);
    }

    public int GetDisplayLength(string? s, Font? font)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        return GetDisplayLength(s.AsSpan(), font);
    }

    public void Dispose() { }

    private static bool IsEastAsianWide(int v)
    {
        return (v >= 0x1100 && v <= 0x115F)
            || v == 0x2329 || v == 0x232A
            || (v >= 0x2E80 && v <= 0x303E)
            || (v >= 0x3040 && v <= 0xA4CF)
            || (v >= 0xAC00 && v <= 0xD7A3)
            || (v >= 0xF900 && v <= 0xFAFF)
            || (v >= 0xFE10 && v <= 0xFE19)
            || (v >= 0xFE30 && v <= 0xFE6F)
            || (v >= 0xFF01 && v <= 0xFF60)
            || (v >= 0xFFE0 && v <= 0xFFE6)
            || (v >= 0x20000 && v <= 0x2FFFD)
            || (v >= 0x30000 && v <= 0x3FFFD);
    }
}
