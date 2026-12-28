#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;
using static DotCC.Libc.Libc;

namespace DotCC.Tests;

/// <summary>
/// One pushback buffer per stream (dotcc #400): what <c>ungetc</c>, <c>ungetwc</c> and the
/// <c>scanf</c> family give back is read first by every reader, dropped by a seek and counted by
/// <c>ftell</c>. The narrow values are what gcc with glibc answers on the same file; the wide ones have
/// no oracle, as glibc aborts on several of these sequences.
/// </summary>
[Collection("Console")]
public sealed unsafe class LibcPushbackTests
{
    /// <summary>A <c>tmpfile</c> holding <paramref name="bytes"/>, rewound.</summary>
    private static FILE* FileOfBytes(ReadOnlySpan<byte> bytes)
    {
        FILE* f = tmpfile();
        fixed (byte* p = bytes) { fwrite(p, 1, (ulong)bytes.Length, f); }
        rewind(f);
        return f;
    }

    /// <summary>A <c>tmpfile</c> holding <paramref name="text"/> as UTF-8, rewound.</summary>
    private static FILE* FileOf(string text) => FileOfBytes(System.Text.Encoding.UTF8.GetBytes(text));

    [Fact]
    public void a_seek_drops_the_byte_ungetc_pushed()
    {
        FILE* f = FileOf("12 34");
        fgetc(f).ShouldBe('1');
        ungetc('9', f).ShouldBe('9');
        fseek(f, 0, SEEK_SET).ShouldBe(0);
        fgetc(f).ShouldBe('1');
        fclose(f);
    }

    [Fact]
    public void a_scan_reads_the_byte_ungetc_pushed()
    {
        FILE* f = FileOf("12 34");
        fgetc(f).ShouldBe('1');
        ungetc('7', f).ShouldBe('7');
        int a = 0;
        fscanf(f, L("%d\0"u8)).Read(&a).Done().ShouldBe(1);
        a.ShouldBe(72);
        ftell(f).ShouldBe(2);
        fclose(f);
    }

    [Fact]
    public void ftell_and_SEEK_CUR_count_the_pushed_byte()
    {
        FILE* f = FileOf("12 34");
        fgetc(f);
        int two = fgetc(f);
        ungetc(two, f);
        ftell(f).ShouldBe(1);
        fseek(f, 0, SEEK_CUR).ShouldBe(0);
        ftell(f).ShouldBe(1);
        fgetc(f).ShouldBe('2');
        fclose(f);
    }

    [Fact]
    public void a_seek_to_the_end_leaves_nothing_pushed()
    {
        FILE* f = FileOf("12 34");
        ungetc('9', f);
        fseek(f, 0, SEEK_END).ShouldBe(0);
        fgetc(f).ShouldBe(-1);
        fclose(f);
    }

    [Fact]
    public void several_pushed_bytes_are_read_last_one_first()
    {
        FILE* f = FileOf("12 34");
        fgetc(f).ShouldBe('1');
        ungetc('a', f).ShouldBe('a');
        ungetc('b', f).ShouldBe('b');
        ungetc('c', f).ShouldBe('c');
        fgetc(f).ShouldBe('c');
        fgetc(f).ShouldBe('b');
        fgetc(f).ShouldBe('a');
        fgetc(f).ShouldBe('2');
        fclose(f);
    }

    [Fact]
    public void there_is_no_fixed_limit_on_what_is_pushed()
    {
        FILE* f = FileOf("z");
        for (int i = 0; i < 1000; i++) { ungetc(i, f).ShouldBe(i & 0xFF); }
        for (int i = 999; i >= 0; i--) { fgetc(f).ShouldBe(i & 0xFF); }
        fgetc(f).ShouldBe('z');
        fclose(f);
    }

    [Fact]
    public void ungetc_after_a_scan_is_read_before_what_the_scan_gave_back()
    {
        FILE* f = FileOf("12 34");
        int a = 0;
        fscanf(f, L("%d\0"u8)).Read(&a).Done().ShouldBe(1);
        ungetc('Q', f).ShouldBe('Q');
        ftell(f).ShouldBe(1);
        fgetc(f).ShouldBe('Q');
        fgetc(f).ShouldBe(' ');
        fclose(f);
    }

    [Fact]
    public void fread_and_fgets_see_the_pushed_byte()
    {
        FILE* f = FileOf("12 34");
        byte* buf = stackalloc byte[16];
        ungetc('x', f);
        fread(buf, 1, 3, f).ShouldBe(3UL);
        (buf[0], buf[1], buf[2]).ShouldBe(((byte)'x', (byte)'1', (byte)'2'));
        ungetc('y', f);
        (fgets(buf, 16, f) == buf).ShouldBeTrue();
        System.Text.Encoding.UTF8.GetString(buf, (int)strlen(buf)).ShouldBe("y 34");
        fclose(f);
    }

    [Fact]
    public void ungetc_clears_feof_and_the_next_read_past_the_end_sets_it_again()
    {
        FILE* f = FileOf("1");
        fgetc(f).ShouldBe('1');
        fgetc(f).ShouldBe(-1);
        feof(f).ShouldNotBe(0);
        ungetc('k', f).ShouldBe('k');
        feof(f).ShouldBe(0);
        fgetc(f).ShouldBe('k');
        feof(f).ShouldBe(0);
        fgetc(f).ShouldBe(-1);
        feof(f).ShouldNotBe(0);
        fclose(f);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0xE9)]
    public void a_zero_or_high_byte_comes_back_as_it_was(int c)
    {
        FILE* f = FileOf("12 34");
        ungetc(c, f).ShouldBe(c);
        fgetc(f).ShouldBe(c);
        fclose(f);
    }

    [Fact]
    public void ungetc_of_EOF_fails_and_changes_nothing()
    {
        FILE* f = FileOf("1");
        fgetc(f);
        fgetc(f);
        ungetc(-1, f).ShouldBe(-1);
        feof(f).ShouldNotBe(0);
        ftell(f).ShouldBe(1);
        fgetc(f).ShouldBe(-1);
        fclose(f);
    }

    [Fact]
    public void lseek_drops_the_pushed_byte()
    {
        FILE* f = FileOf("12 34");
        fgetc(f);
        ungetc('9', f);
        lseek(fileno(f), 0, SEEK_CUR).ShouldBe(0);
        fgetc(f).ShouldBe('1');
        ungetc('9', f);
        lseek(fileno(f), 3, SEEK_SET).ShouldBe(3);
        fgetc(f).ShouldBe('3');
        fclose(f);
    }

    [Fact]
    public void stdin_takes_several_pushed_bytes()
    {
        var prev = Console.In;
        Console.SetIn(new StringReader("z"));
        try
        {
            clearerr(stdin);
            ungetc('b', stdin).ShouldBe('b');
            ungetc('a', stdin).ShouldBe('a');
            getchar().ShouldBe('a');
            getchar().ShouldBe('b');
            getchar().ShouldBe('z');
        }
        finally
        {
            while (getchar() != -1) { }
            clearerr(stdin);
            Console.SetIn(prev);
        }
    }

    [Fact]
    public void a_seek_drops_what_ungetwc_pushed()
    {
        FILE* f = FileOf("12 34");
        ungetwc('Q', f).ShouldBe('Q');
        fseek(f, 0, SEEK_SET).ShouldBe(0);
        fgetwc(f).ShouldBe('1');
        fclose(f);
    }

    [Fact]
    public void fgetc_and_ftell_see_the_bytes_of_what_ungetwc_pushed()
    {
        FILE* f = FileOf("12 34");
        fgetc(f);
        fgetc(f);
        ungetwc('é', f).ShouldBe('é');
        ftell(f).ShouldBe(0);
        fgetc(f).ShouldBe(0xC3);
        fgetc(f).ShouldBe(0xA9);
        fgetc(f).ShouldBe(' ');
        fclose(f);
    }

    [Fact]
    public void fwscanf_reads_what_ungetwc_pushed()
    {
        FILE* f = FileOf("2 x");
        ungetwc('7', f).ShouldBe('7');
        int a = 0;
        fixed (char* format = "%d\0") { fwscanf(f, format).Read(&a).Done().ShouldBe(1); }
        a.ShouldBe(72);
        fgetwc(f).ShouldBe(' ');
        fclose(f);
    }

    [Fact]
    public void two_ungetwc_come_back_last_one_first()
    {
        FILE* f = FileOf("z");
        ungetwc('é', f).ShouldBe('é');
        ungetwc('€', f).ShouldBe('€');
        fgetwc(f).ShouldBe('€');
        fgetwc(f).ShouldBe('é');
        fgetwc(f).ShouldBe('z');
        fclose(f);
    }

    [Fact]
    public void a_high_surrogate_pushed_back_gives_its_pair_again()
    {
        FILE* f = FileOf("😀b");
        fgetwc(f).ShouldBe(0xD83D);
        ungetwc(0xD83D, f).ShouldBe(0xD83D);
        ftell(f).ShouldBe(0);
        fgetwc(f).ShouldBe(0xD83D);
        fgetwc(f).ShouldBe(0xDE00);
        fgetwc(f).ShouldBe('b');
        fclose(f);
    }

    [Fact]
    public void both_halves_of_a_pair_can_be_pushed_back()
    {
        FILE* f = FileOf("😀b");
        fgetwc(f).ShouldBe(0xD83D);
        fgetwc(f).ShouldBe(0xDE00);
        ungetwc(0xDE00, f).ShouldBe(0xDE00);
        ungetwc(0xD83D, f).ShouldBe(0xD83D);
        fgetwc(f).ShouldBe(0xD83D);
        fgetwc(f).ShouldBe(0xDE00);
        fgetwc(f).ShouldBe('b');
        fclose(f);
    }

    [Fact]
    public void a_lone_surrogate_pushed_back_is_read_again()
    {
        FILE* f = FileOf("b");
        ungetwc(0xD83D, f).ShouldBe(0xD83D);
        fgetwc(f).ShouldBe(0xD83D);
        fgetwc(f).ShouldBe('b');
        fclose(f);
    }

    [Fact]
    public void ungetwc_beside_a_waiting_low_half_is_read_first()
    {
        FILE* f = FileOf("😀b");
        fgetwc(f).ShouldBe(0xD83D);
        ungetwc('x', f).ShouldBe('x');
        fgetwc(f).ShouldBe('x');
        fgetwc(f).ShouldBe(0xDE00);
        fgetwc(f).ShouldBe('b');
        fclose(f);
    }

    [Fact]
    public void ungetwc_after_a_low_half_was_pushed_is_read_first()
    {
        FILE* f = FileOf("😀b");
        fgetwc(f);
        fgetwc(f);
        ungetwc(0xDE00, f).ShouldBe(0xDE00);
        ungetwc('x', f).ShouldBe('x');
        fgetwc(f).ShouldBe('x');
        fgetwc(f).ShouldBe(0xDE00);
        fgetwc(f).ShouldBe('b');
        fclose(f);
    }

    [Fact]
    public void fgetc_sees_a_low_half_that_was_pushed_as_its_three_bytes()
    {
        FILE* f = FileOf("😀b");
        fgetwc(f);
        fgetwc(f);
        ungetwc(0xDE00, f).ShouldBe(0xDE00);
        ftell(f).ShouldBe(1);
        fgetc(f).ShouldBe(0xED);
        fgetc(f).ShouldBe(0xB8);
        fgetc(f).ShouldBe(0x80);
        fgetc(f).ShouldBe('b');
        fclose(f);
    }

    [Fact]
    public void ungetc_beside_a_waiting_low_half_is_read_first()
    {
        FILE* f = FileOf("😀b");
        fgetwc(f).ShouldBe(0xD83D);
        ungetc('x', f).ShouldBe('x');
        fgetwc(f).ShouldBe('x');
        fgetwc(f).ShouldBe(0xDE00);
        fgetwc(f).ShouldBe('b');
        fclose(f);
    }

    [Fact]
    public void a_seek_that_fails_keeps_the_pushed_byte()
    {
        FILE* f = FileOf("12 34");
        ungetc('x', f);
        fseek(f, 0, SEEK_CUR).ShouldBe(-1);
        fgetc(f).ShouldBe('x');
        fclose(f);
    }

    [Fact]
    public void a_seek_between_the_halves_drops_the_low_one()
    {
        FILE* f = FileOf("😀b");
        fgetwc(f).ShouldBe(0xD83D);
        fseek(f, 0, SEEK_CUR).ShouldBe(0);
        fgetwc(f).ShouldBe('b');
        fclose(f);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void a_wide_scan_gives_back_the_malformed_byte_it_refused(bool pushed)
    {
        FILE* f = FileOfBytes(pushed ? "a"u8 : [(byte)'a', 0xFF]);
        if (pushed)
        {
            fgetc(f);
            ungetc(0xFF, f);
            ungetc('a', f);
        }
        char* w = stackalloc char[8];
        fixed (char* format = "%l[a]\0") { fwscanf(f, format).Read(w).Done().ShouldBe(1); }
        ftell(f).ShouldBe(pushed ? 0 : 1);
        fgetc(f).ShouldBe(0xFF);
        fgetc(f).ShouldBe(-1);
        fclose(f);
    }
}
