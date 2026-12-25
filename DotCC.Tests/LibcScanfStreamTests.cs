#nullable enable

using System;
using System.IO;
using System.Runtime.InteropServices;
using Shouldly;
using Xunit;
using static DotCC.Libc.Libc;

namespace DotCC.Tests;

/// <summary>
/// <c>fscanf</c>, <c>scanf</c> and <c>fwscanf</c> read their <c>FILE</c> as <c>fgetc</c> and
/// <c>fgetwc</c> do (dotcc #474): the same bytes, the same end-of-file and error indicators, and the one
/// unit read too far kept for the next reader.
/// </summary>
[Collection("Console")]
public sealed unsafe class LibcScanfStreamTests
{
    /// <summary>A console reader whose <see cref="Peek"/> never sees anything, as a redirected one may
    /// answer when it has nothing buffered.</summary>
    private sealed class NoPeekReader(string text) : TextReader
    {
        private int _at;
        public override int Peek() => -1;
        public override int Read() => _at < text.Length ? text[_at++] : -1;
    }

    /// <summary>Run <paramref name="body"/> with <paramref name="input"/> as the console, then drain it, so
    /// nothing a scan put back is left for the next test.</summary>
    private static void WithStdin(TextReader input, Action body)
    {
        var prev = Console.In;
        Console.SetIn(input);
        try
        {
            clearerr(stdin);
            body();
        }
        finally
        {
            while (getchar() != -1) { }
            clearerr(stdin);
            Console.SetIn(prev);
        }
    }

    /// <summary>A <c>tmpfile</c> holding <paramref name="text"/> as UTF-8, rewound.</summary>
    private static FILE* FileOf(string text)
    {
        FILE* f = tmpfile();
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        fixed (byte* p = bytes) { fwrite(p, 1, (ulong)bytes.Length, f); }
        rewind(f);
        return f;
    }

    private static string Utf8(byte* p) => System.Text.Encoding.UTF8.GetString(p, (int)strlen(p));

    /// <summary>The <c>while (fscanf(...) != EOF)</c> loop.</summary>
    private static (int Runs, int Sum) ReadToEnd(FILE* f)
    {
        int a = 0, runs = 0, sum = 0;
        while (runs < 10 && fscanf(f, L("%d\0"u8)).Read(&a).Done() != -1)
        {
            runs++;
            sum += a;
        }
        return (runs, sum);
    }

    [Fact]
    public void a_loop_on_EOF_ends_on_a_file_and_sets_feof()
    {
        FILE* f = FileOf("1 2\n3");
        ReadToEnd(f).ShouldBe((3, 6));
        feof(f).ShouldNotBe(0);
        ferror(f).ShouldBe(0);
        fclose(f);
    }

    [Fact]
    public void a_loop_on_EOF_ends_on_stdin_and_sets_feof() =>
        WithStdin(new StringReader("1 2\n3"), () =>
        {
            ReadToEnd(stdin).ShouldBe((3, 6));
            feof(stdin).ShouldNotBe(0);
        });

    [Fact]
    public void a_loop_on_feof_ends()
    {
        FILE* f = FileOf("1 2\n3\n");
        int a = 0, calls = 0, assigned = 0;
        while (feof(f) == 0 && calls < 10)
        {
            calls++;
            if (fscanf(f, L("%d\0"u8)).Read(&a).Done() == 1) { assigned++; }
        }
        (calls, assigned).ShouldBe((4, 3));
        fclose(f);
    }

    [Fact]
    public void a_utf8_word_from_a_file_keeps_its_bytes_and_percent_n_counts_them()
    {
        FILE* f = FileOf("é€😀 x");
        byte* word = stackalloc byte[32];
        int n = 0;
        fscanf(f, L("%s%n\0"u8)).Read(word).Read(&n).Done().ShouldBe(1);
        Utf8(word).ShouldBe("é€😀");
        n.ShouldBe(9);
        ftell(f).ShouldBe(9);
        fclose(f);
    }

    [Fact]
    public void a_utf8_word_from_stdin_keeps_its_bytes_when_Peek_sees_nothing() =>
        WithStdin(new NoPeekReader("é😀 42\n"), () =>
        {
            byte* word = stackalloc byte[32];
            int n = 0, d = 0;
            scanf(L("%s%n\0"u8)).Read(word).Read(&n).Done().ShouldBe(1);
            Utf8(word).ShouldBe("é😀");
            n.ShouldBe(6);
            scanf(L("%d\0"u8)).Read(&d).Done().ShouldBe(1);
            d.ShouldBe(42);
        });

    [Fact]
    public void fgetc_and_ftell_carry_on_at_the_character_that_ended_the_item()
    {
        FILE* f = FileOf("12 34");
        int a = 0;
        fscanf(f, L("%d\0"u8)).Read(&a).Done().ShouldBe(1);
        ftell(f).ShouldBe(2);
        fgetc(f).ShouldBe(' ');
        ftell(f).ShouldBe(3);
        fscanf(f, L("%d\0"u8)).Read(&a).Done().ShouldBe(1);
        a.ShouldBe(34);
        fclose(f);
    }

    [Theory]
    [InlineData(0, '\n')]
    [InlineData(1, 'X')]
    [InlineData(-2, '1')]
    public void a_relative_fseek_after_a_scan_counts_from_ftell(long offset, char expected)
    {
        FILE* f = FileOf("12\nXYZ");
        int a = 0;
        fscanf(f, L("%d\0"u8)).Read(&a).Done().ShouldBe(1);
        ftell(f).ShouldBe(2);
        fseek(f, offset, SEEK_CUR).ShouldBe(0);
        ftell(f).ShouldBe(2 + offset);
        fgetc(f).ShouldBe(expected);
        fclose(f);
    }

    [Fact]
    public void a_relative_lseek_after_a_scan_counts_from_ftell()
    {
        FILE* f = FileOf("12\nXYZ");
        int a = 0;
        fscanf(f, L("%d\0"u8)).Read(&a).Done().ShouldBe(1);
        lseek(fileno(f), 0, SEEK_CUR).ShouldBe(2);
        lseek(fileno(f), 1, SEEK_CUR).ShouldBe(3);
        fgetc(f).ShouldBe('X');
        fclose(f);
    }

    /// <summary>A scan that gives back a pushed byte while an earlier scan's is still waiting holds both;
    /// a seek drops both.</summary>
    [Fact]
    public void a_seek_drops_every_byte_a_scan_gave_back()
    {
        FILE* f = FileOf("12 34");
        int a = 0;
        fscanf(f, L("%d\0"u8)).Read(&a).Done().ShouldBe(1);
        ungetc('Q', f).ShouldBe('Q');
        fscanf(f, L("%d\0"u8)).Read(&a).Done().ShouldBe(0);
        rewind(f);
        fgetc(f).ShouldBe('1');
        ftell(f).ShouldBe(1);
        fclose(f);
    }

    /// <summary>What the old stream left to be read is not the new one's: the unit that ended a scan, a
    /// byte from <c>ungetc</c>, one from <c>ungetwc</c>, and the rest of a character half read.</summary>
    [Theory]
    [InlineData("scan")]
    [InlineData("ungetc")]
    [InlineData("ungetwc")]
    [InlineData("half")]
    public void freopen_on_stdin_starts_at_the_new_file(string left)
    {
        var path = Path.Combine(Path.GetTempPath(), "dotcc_reopen_" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, "first line\nsecond\n");
        var p = (byte*)Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            WithStdin(new StringReader(left == "half" ? "é" : "5\n"), () =>
            {
                int n = 0;
                switch (left)
                {
                    case "scan": scanf(L("%d\0"u8)).Read(&n).Done().ShouldBe(1); break;
                    case "ungetc": ungetc('Q', stdin).ShouldBe('Q'); break;
                    case "ungetwc": ungetwc('Q', stdin).ShouldBe('Q'); break;
                    default: getchar().ShouldBe(0xC3); break;
                }
                try
                {
                    (freopen(p, L("r\0"u8), stdin) == stdin).ShouldBeTrue();
                    fgetwc(stdin).ShouldBe('f');
                    byte* line = stackalloc byte[32];
                    (fgets(line, 32, stdin) == line).ShouldBeTrue();
                    Utf8(line).ShouldBe("irst line\n");
                }
                finally
                {
                    // Closes the file and leaves fd 0 on the console, for the tests after this one.
                    close(0);
                    if (ScanSlot(stdin) is { } slot) { slot.Kind = FileSlot.K.In; }
                }
            });
        }
        finally
        {
            Marshal.FreeCoTaskMem((nint)p);
            File.Delete(path);
        }
    }

    [Fact]
    public void two_scans_go_over_one_line_of_stdin() =>
        WithStdin(new StringReader("12x34\nrest"), () =>
        {
            int a = 0, b = 0;
            scanf(L("%d\0"u8)).Read(&a).Done().ShouldBe(1);
            getchar().ShouldBe('x');
            scanf(L("%d\0"u8)).Read(&b).Done().ShouldBe(1);
            (a, b).ShouldBe((12, 34));
            getchar().ShouldBe('\n');
        });

    [Fact]
    public void a_wide_scanset_that_refuses_a_multibyte_character_leaves_its_bytes_in_a_file()
    {
        FILE* f = FileOf("aé");
        char* w = stackalloc char[8];
        fscanf(f, L("%l[a]\0"u8)).Read(w).Done().ShouldBe(1);
        ftell(f).ShouldBe(1);
        fgetc(f).ShouldBe(0xC3);
        fgetc(f).ShouldBe(0xA9);
        fclose(f);
    }

    [Fact]
    public void a_wide_scanset_that_refuses_a_multibyte_character_leaves_its_bytes_in_stdin() =>
        WithStdin(new StringReader("a€b"), () =>
        {
            char* w = stackalloc char[8];
            scanf(L("%l[a]\0"u8)).Read(w).Done().ShouldBe(1);
            getchar().ShouldBe(0xE2);
            getchar().ShouldBe(0x82);
            getchar().ShouldBe(0xAC);
            getchar().ShouldBe('b');
        });

    /// <summary>A non-ASCII word through <c>fwscanf</c>, then the space that ended it.</summary>
    private static void ScanWideWord(FILE* f)
    {
        char* w = stackalloc char[16];
        fixed (char* format = "%ls\0") { fwscanf(f, format).Read(w).Done().ShouldBe(1); }
        new string(w).ShouldBe("héllo€");
        fgetwc(f).ShouldBe(' ');
        fgetwc(f).ShouldBe('x');
    }

    [Fact]
    public void fwscanf_reads_a_non_ascii_word_from_a_file()
    {
        FILE* f = FileOf("héllo€ x");
        ScanWideWord(f);
        fclose(f);
    }

    [Fact]
    public void fwscanf_reads_a_non_ascii_word_from_stdin() =>
        WithStdin(new StringReader("héllo€ x"), () => ScanWideWord(stdin));

    /// <summary>A scan that stops at a character outside the BMP gives back both halves of it.</summary>
    private static void StopAtASurrogatePair(FILE* f)
    {
        char* w = stackalloc char[8];
        fixed (char* format = "%l[a]\0") { fwscanf(f, format).Read(w).Done().ShouldBe(1); }
        new string(w).ShouldBe("aa");
        fgetwc(f).ShouldBe(0xD83D);
        fgetwc(f).ShouldBe(0xDE00);
        fgetwc(f).ShouldBe('b');
    }

    [Fact]
    public void fwscanf_keeps_a_surrogate_pair_whole_in_a_file()
    {
        FILE* f = FileOf("aa😀b");
        StopAtASurrogatePair(f);
        rewind(f);
        StopAtASurrogatePair(f);
        fclose(f);
    }

    [Fact]
    public void fwscanf_keeps_a_surrogate_pair_whole_in_stdin() =>
        WithStdin(new StringReader("aa😀b"), () => StopAtASurrogatePair(stdin));

    [Fact]
    public void a_write_only_file_fails_the_scan_and_sets_ferror()
    {
        var path = Path.Combine(Path.GetTempPath(), "dotcc_scan_" + Guid.NewGuid().ToString("N") + ".txt");
        var p = (byte*)Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            FILE* f = fopen(p, L("w\0"u8));
            int a = 0;
            fscanf(f, L("%d\0"u8)).Read(&a).Done().ShouldBe(-1);
            ferror(f).ShouldNotBe(0);
            feof(f).ShouldBe(0);
            fclose(f);
        }
        finally
        {
            Marshal.FreeCoTaskMem((nint)p);
            File.Delete(path);
        }
    }
}
