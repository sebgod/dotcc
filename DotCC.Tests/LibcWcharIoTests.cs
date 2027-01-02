#nullable enable

using System;
using System.IO;
using System.Text;
using Shouldly;
using Xunit;
using static DotCC.Libc.Libc;

namespace DotCC.Tests;

/// <summary>
/// Unit tests for the <c>&lt;wchar.h&gt;</c> wide I/O surface (WcharLib.cs): wide
/// character/line I/O (<c>fputwc</c>/<c>fgetwc</c>/<c>fputws</c>/<c>fgetws</c>/
/// <c>ungetwc</c>) and the wide formatted family (<c>swprintf</c>/<c>fwprintf</c>/
/// <c>swscanf</c>/<c>fwscanf</c>). The formatted functions are called in the fluent
/// form the emitter generates (<c>.Arg(…)</c>/<c>.Read(…)</c>/<c>.Done()</c>).
/// Stream cases use a unique temp file (avoiding any <c>Console</c> redirection,
/// which would race under xUnit parallelism); <c>wprintf</c>-to-stdout is covered by
/// the <c>wchar-io</c> functional fixture instead.
/// </summary>
[Collection("Console")]
public sealed unsafe class LibcWcharIoTests
{
    private static string Wstr(char* p) => p == null ? "<null>" : new string(p, 0, (int)wcslen(p));

    private static FILE* Fopen(string path, string mode)
    {
        var pb = Encoding.UTF8.GetBytes(path + "\0");
        var mb = Encoding.UTF8.GetBytes(mode + "\0");
        fixed (byte* pp = pb)
        fixed (byte* mm = mb)
        {
            return fopen(pp, mm);   // fopen copies the path immediately
        }
    }

    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), $"dotcc-wio-{Guid.NewGuid():N}.txt");

    // ---- swprintf (wide formatted output into a buffer) ------------------

    /// <summary>A bound past <c>int.MaxValue</c> is clamped, not narrowed to a negative one.</summary>
    [Fact]
    public void swprintf_takes_a_bound_past_int_MaxValue()
    {
        char* buf = stackalloc char[16];
        swprintf(buf, (ulong)int.MaxValue + 5, L16("v=%d\0")).Arg(7).Done().ShouldBe(3);
        Wstr(buf).ShouldBe("v=7");
        swprintf(buf, ulong.MaxValue, L16("v=%d\0")).Arg(8).Done().ShouldBe(3);
        Wstr(buf).ShouldBe("v=8");
    }

    [Fact]
    public void swprintf_formats_into_wide_buffer()
    {
        char* buf = stackalloc char[32];
        int n = swprintf(buf, 32, L16("v=%d!\0")).Arg(42).Done();
        Wstr(buf).ShouldBe("v=42!");
        n.ShouldBe(5);
    }

    [Fact]
    public void swprintf_wide_string_and_float()
    {
        char* buf = stackalloc char[32];
        swprintf(buf, 32, L16("[%ls %.1f]\0")).Arg(L16("hi\0")).Arg(3.5).Done();
        Wstr(buf).ShouldBe("[hi 3.5]");
    }

    [Fact]
    public void swprintf_returns_negative_when_truncated()
    {
        char* buf = stackalloc char[4];
        // "abcdef" needs 6 + NUL but only 4 wide slots — C swprintf returns negative.
        int n = swprintf(buf, 4, L16("%ls\0")).Arg(L16("abcdef\0")).Done();
        n.ShouldBeLessThan(0);
        Wstr(buf).ShouldBe("abc");   // 3 chars + NUL fit
    }

    [Fact]
    public void swprintf_counts_wide_characters_and_keeps_a_lone_surrogate()
    {
        char* buf = stackalloc char[32];
        swprintf(buf, 32, L16("w:%ls %d\n\0")).Arg(L16("\u00e9\0")).Arg(5).Done().ShouldBe(6);
        Wstr(buf).ShouldBe("w:\u00e9 5\n");
        char* lone = stackalloc char[2] { '\ud800', '\0' };
        swprintf(buf, 32, L16("[%ls|%lc]\0")).Arg(lone).Arg((int)'\udc00').Done().ShouldBe(5);
        Wstr(buf).ShouldBe("[\ud800|\udc00]");
    }

    /// <summary>In the wide functions the argument's type says whether <c>%s</c> is wide: a byte string is
    /// decoded from UTF-8, and its width and precision count wide characters.</summary>
    [Fact]
    public void swprintf_takes_a_byte_string_in_wide_characters()
    {
        char* buf = stackalloc char[32];
        swprintf(buf, 32, L16("[%4s|%.1s]\0")).Arg(L("\u00e9a\0"u8)).Arg(L("\u00e9a\0"u8)).Done().ShouldBe(8);
        Wstr(buf).ShouldBe("[  \u00e9a|\u00e9]");
    }

    [Fact]
    public void fwprintf_writes_utf8_and_returns_wide_characters()
    {
        var path = TempPath();
        var w = Fopen(path, "w");
        fwprintf(w, L16("w:%ls %d\n\0")).Arg(L16("\u00e9\0")).Arg(5).Done().ShouldBe(6);
        fclose(w);
        try
        {
            File.ReadAllBytes(path).ShouldBe(Encoding.UTF8.GetBytes("w:\u00e9 5\n"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void wprintf_returns_wide_characters()
    {
        var saved = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        var n = 0;
        try { n = wprintf(L16("w:%ls %d\n\0")).Arg(L16("\u00e9\0")).Arg(5).Done(); }
        finally { Console.SetOut(saved); }
        n.ShouldBe(6);
        captured.ToString().ShouldBe("w:\u00e9 5\n");
    }

    // ---- swscanf (wide formatted input from a string) --------------------

    [Fact]
    public void swscanf_parses_int_and_wide_token()
    {
        int a;
        char* word = stackalloc char[16];
        int got = swscanf(L16("42 yo\0"), L16("%d %ls\0")).Read(&a).Read(word).Done();
        got.ShouldBe(2);
        a.ShouldBe(42);
        Wstr(word).ShouldBe("yo");
    }

    [Fact]
    public void swscanf_wide_char()
    {
        char* c = stackalloc char[2];
        int got = swscanf(L16("Q\0"), L16("%lc\0")).Read(c).Done();
        got.ShouldBe(1);
        c[0].ShouldBe('Q');
    }

    // ---- file round-trips (UTF-8 on disk <-> UTF-16) ---------------------

    [Fact]
    public void file_roundtrip_fputws_fgetws()
    {
        var path = TempPath();
        var w = Fopen(path, "w");
        fputws(L16("hello\n\0"), w);
        fputws(L16("world\n\0"), w);
        fclose(w);
        try
        {
            var r = Fopen(path, "r");
            char* buf = stackalloc char[32];
            Wstr(fgetws(buf, 32, r)).ShouldBe("hello\n");
            Wstr(fgetws(buf, 32, r)).ShouldBe("world\n");
            (fgetws(buf, 32, r) == null).ShouldBeTrue();   // EOF before any char
            fclose(r);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void file_roundtrip_fputwc_fgetwc()
    {
        var path = TempPath();
        var w = Fopen(path, "w");
        fputwc('A', w);
        fputwc('B', w);
        fputwc('\n', w);
        fclose(w);
        try
        {
            var r = Fopen(path, "r");
            fgetwc(r).ShouldBe((int)'A');
            fgetwc(r).ShouldBe((int)'B');
            fgetwc(r).ShouldBe((int)'\n');
            fgetwc(r).ShouldBe(-1);   // WEOF
            fclose(r);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ungetwc_pushes_one_back()
    {
        var path = TempPath();
        var w = Fopen(path, "w");
        fputws(L16("xy\0"), w);
        fclose(w);
        try
        {
            var r = Fopen(path, "r");
            int c = fgetwc(r);            // 'x'
            c.ShouldBe((int)'x');
            ungetwc(c, r).ShouldBe((int)'x');
            fgetwc(r).ShouldBe((int)'x'); // pushed-back char returned again
            fgetwc(r).ShouldBe((int)'y');
            fclose(r);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void fwprintf_then_fwscanf_roundtrip()
    {
        var path = TempPath();
        var w = Fopen(path, "w");
        fwprintf(w, L16("%d %ls\0")).Arg(7).Arg(L16("zz\0")).Done();
        fclose(w);
        try
        {
            var r = Fopen(path, "r");
            int a;
            char* word = stackalloc char[8];
            int got = fwscanf(r, L16("%d %ls\0")).Read(&a).Read(word).Done();
            got.ShouldBe(2);
            a.ShouldBe(7);
            Wstr(word).ShouldBe("zz");
            fclose(r);
        }
        finally { File.Delete(path); }
    }

    // ---- the forms behind a pointer (#462) -------------------------------

    /// <summary>The format says what each argument is, so a <c>%s</c> takes a narrow string, as C has it.</summary>
    [Fact]
    public void swprintf_behind_a_pointer_formats_by_the_format()
    {
        delegate*<char*, ulong, char*, VaArg[], int> into = &swprintf;
        char* buf = stackalloc char[32];
        into(buf, 32, L16("%s %ls %lc %d\0"), [L("narrow\0"u8), L16("wide\0"), 'w', 9]).ShouldBe(15);
        Wstr(buf).ShouldBe("narrow wide w 9");
    }

    [Fact]
    public void wprintf_and_fwprintf_behind_a_pointer_format_by_the_format()
    {
        delegate*<char*, VaArg[], int> toOut = &wprintf;
        delegate*<FILE*, char*, VaArg[], int> toStream = &fwprintf;
        var saved = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        try { toOut(L16("%d %ls\0"), [7, L16("out\0")]).ShouldBe(5); }
        finally { Console.SetOut(saved); }
        captured.ToString().ShouldBe("7 out");
        var path = TempPath();
        var file = Fopen(path, "w");
        try { toStream(file, L16("%d\0"), [42]).ShouldBe(2); }
        finally { fclose(file); }
        File.ReadAllText(path).ShouldBe("42");
        File.Delete(path);
    }
}
