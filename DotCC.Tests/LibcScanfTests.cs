#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;
using static DotCC.Libc.Libc;

namespace DotCC.Tests;

/// <summary>
/// The <c>scanf</c> family's format loop (<c>ScanfReader</c>, C11 7.21.6.2), called in the fluent
/// form the emitter generates. End to end in the <c>scanf-format/</c> fixture.
/// </summary>
[Collection("Console")]
public sealed unsafe class LibcScanfTests
{
    private static string Str(byte* p) => System.Text.Encoding.UTF8.GetString(p, (int)strlen(p));
    private static string Wstr(char* p) => new(p, 0, (int)wcslen(p));

    // ---- directives -------------------------------------------------------

    [Fact]
    public void ordinary_characters_must_match()
    {
        int y = -1;
        sscanf(L("x=5\0"u8), L("x=%d\0"u8)).Read(&y).Done().ShouldBe(1);
        y.ShouldBe(5);
        int a = 0, m = 0, d = 0;
        sscanf(L("2026-12-25\0"u8), L("%d-%d-%d\0"u8)).Read(&a).Read(&m).Read(&d).Done().ShouldBe(3);
        (a, m, d).ShouldBe((2026, 12, 25));
        sscanf(L("y\0"u8), L("x%d\0"u8)).Read(&y).Done().ShouldBe(0);
        y.ShouldBe(5);
    }

    [Theory]
    [InlineData("", "x", 0, -1)]
    [InlineData("", " ", 0, 0)]
    [InlineData("", "", 0, 0)]
    [InlineData("12", "%*d %d", 1, -1)]
    [InlineData("12", "%d %d", 2, 1)]
    [InlineData("", "%d", 1, -1)]
    [InlineData("y", "x%d", 1, 0)]
    [InlineData("-", "%d", 1, 0)]
    [InlineData("   ", "%d", 1, -1)]
    [InlineData("12", "%*d", 0, 0)]
    public void eof_is_for_input_that_ran_out_before_anything_was_assigned(
        string input, string format, int targets, int result)
    {
        fixed (byte* s = System.Text.Encoding.UTF8.GetBytes(input + "\0"))
        fixed (byte* f = System.Text.Encoding.UTF8.GetBytes(format + "\0"))
        {
            int a = 0, b = 0;
            var reader = sscanf(s, f);
            if (targets > 0) { reader = reader.Read(&a); }
            if (targets > 1) { reader = reader.Read(&b); }
            reader.Done().ShouldBe(result);
        }
    }

    [Fact]
    public void s_at_the_end_of_input_is_eof()
    {
        var b = stackalloc byte[4];
        sscanf(L("\0"u8), L("%s\0"u8)).Read(b).Done().ShouldBe(-1);
    }

    [Fact]
    public void the_first_failure_ends_the_call()
    {
        int a = 7;
        var b = stackalloc byte[8];
        b[0] = 0;
        sscanf(L("x 5\0"u8), L("%d %7s\0"u8)).Read(&a).Read(b).Done().ShouldBe(0);
        a.ShouldBe(7);
        Str(b).ShouldBe("");
    }

    [Fact]
    public void a_suppressed_conversion_takes_no_target()
    {
        int y = 0;
        sscanf(L("12 34\0"u8), L("%*d %d\0"u8)).Read(&y).Done().ShouldBe(1);
        y.ShouldBe(34);
        var b = stackalloc byte[8];
        sscanf(L("key=val\0"u8), L("%*[a-z]=%7s\0"u8)).Read(b).Done().ShouldBe(1);
        Str(b).ShouldBe("val");
    }

    [Fact]
    public void percent_skips_space_and_must_match()
    {
        int d = 0;
        var w = stackalloc byte[8];
        sscanf(L("50% off\0"u8), L("%d%% %s\0"u8)).Read(&d).Read(w).Done().ShouldBe(2);
        d.ShouldBe(50);
        Str(w).ShouldBe("off");
        sscanf(L("5 \t%7\0"u8), L("%d%%%d\0"u8)).Read(&d).Read(&d).Done().ShouldBe(2);
        d.ShouldBe(7);
    }

    [Fact]
    public void whitespace_is_the_c_set()
    {
        var w = stackalloc byte[16];
        // U+00A0 is a space to char.IsWhiteSpace, and no space to C.
        sscanf(L("\v\fa\u00A0b c\0"u8), L(" %s\0"u8)).Read(w).Done().ShouldBe(1);
        Str(w).ShouldBe("a\u00A0b");
    }

    // ---- %n ---------------------------------------------------------------

    [Fact]
    public void n_stores_the_units_read_and_is_not_counted()
    {
        int a = 0, k = -1;
        sscanf(L("42 rest\0"u8), L("%d%n\0"u8)).Read(&a).Read(&k).Done().ShouldBe(1);
        k.ShouldBe(2);
        sscanf(L("\0"u8), L("%n\0"u8)).Read(&k).Done().ShouldBe(0);
        k.ShouldBe(0);
        sscanf(L("ab\0"u8), L("ab%*n%n\0"u8)).Read(&k).Done().ShouldBe(0);
        k.ShouldBe(2);
        // Bytes for sscanf: a two-byte character counts twice.
        int n1 = 0, n2 = 0;
        sscanf(L("\u00E9 5\0"u8), L("%*s%n %d\0"u8)).Read(&n1).Read(&n2).Done().ShouldBe(1);
        (n1, n2).ShouldBe((2, 5));
        // UTF-16 units for swscanf.
        swscanf(L16("\u00E9 5\0"), L16("%*s%n %d\0")).Read(&n1).Read(&n2).Done().ShouldBe(1);
        (n1, n2).ShouldBe((1, 5));
    }

    // ---- numbers ----------------------------------------------------------

    [Fact]
    public void x_and_i_take_their_prefixes()
    {
        uint u = 0;
        sscanf(L("0x20\0"u8), L("%x\0"u8)).Read(&u).Done().ShouldBe(1);
        u.ShouldBe(32u);
        sscanf(L("4294967295\0"u8), L("%u\0"u8)).Read(&u).Done().ShouldBe(1);
        u.ShouldBe(uint.MaxValue);
        int a = 0, b = 0, c = 0;
        sscanf(L("0x1f 017 -9\0"u8), L("%i %i %i\0"u8)).Read(&a).Read(&b).Read(&c).Done().ShouldBe(3);
        (a, b, c).ShouldBe((31, 15, -9));
        sscanf(L("09\0"u8), L("%i%i\0"u8)).Read(&a).Read(&b).Done().ShouldBe(2);
        (a, b).ShouldBe((0, 9));
    }

    [Theory]
    [InlineData("0xg", "%x")]
    [InlineData("0x", "%i")]
    [InlineData("+", "%d")]
    [InlineData("- 5", "%d")]
    public void a_run_that_is_only_a_prefix_of_a_number_matches_nothing(string input, string format)
    {
        fixed (byte* s = System.Text.Encoding.UTF8.GetBytes(input + "\0"))
        fixed (byte* f = System.Text.Encoding.UTF8.GetBytes(format + "\0"))
        {
            int a = 99;
            sscanf(s, f).Read(&a).Done().ShouldBe(0);
            a.ShouldBe(99);
        }
    }

    [Theory]
    [InlineData("1e+x")]
    [InlineData("infi")]
    [InlineData("nan(12")]
    [InlineData(".")]
    [InlineData("0x.")]
    [InlineData("0x1p+")]
    public void a_float_run_that_is_only_a_prefix_matches_nothing(string input)
    {
        fixed (byte* s = System.Text.Encoding.UTF8.GetBytes(input + "\0"))
        {
            double d = 9;
            sscanf(s, L("%lf\0"u8)).Read(&d).Done().ShouldBe(0);
            d.ShouldBe(9);
        }
    }

    [Theory]
    [InlineData("inf", double.PositiveInfinity)]
    [InlineData("-INFINITY", double.NegativeInfinity)]
    [InlineData("0x1.8p1", 3.0)]
    [InlineData("-0x10", -16.0)]
    [InlineData(".5", 0.5)]
    [InlineData("5.", 5.0)]
    [InlineData("+2e3", 2000.0)]
    public void floats_read_as_strtod_reads_them(string input, double value)
    {
        fixed (byte* s = System.Text.Encoding.UTF8.GetBytes(input + "\0"))
        {
            double d = 0;
            sscanf(s, L("%lf\0"u8)).Read(&d).Done().ShouldBe(1);
            d.ShouldBe(value);
            float f = 0;
            sscanf(s, L("%g\0"u8)).Read(&f).Done().ShouldBe(1);
            f.ShouldBe((float)value);
            d = 0;
            sscanf(s, L("%Lf\0"u8)).Read(&d).Done().ShouldBe(1);
            d.ShouldBe(value);
        }
    }

    [Fact]
    public void nan_is_read_and_a_float_is_rounded_once()
    {
        double d = 0;
        sscanf(L("nan(1_a)\0"u8), L("%lf\0"u8)).Read(&d).Done().ShouldBe(1);
        double.IsNaN(d).ShouldBeTrue();
        float f = 0;
        // Just above a float halfway point; through a double it would round down.
        sscanf(L("1.00000005960464477539062501\0"u8), L("%f\0"u8)).Read(&f).Done().ShouldBe(1);
        f.ShouldBe(MathF.BitIncrement(1f));
    }

    [Fact]
    public void width_bounds_the_run_and_nothing_past_it_is_read()
    {
        int a = 0, b = 0, k = 0;
        sscanf(L("0x1f\0"u8), L("%2i%n\0"u8)).Read(&a).Read(&k).Done().ShouldBe(0);
        sscanf(L("-123\0"u8), L("%2d%d\0"u8)).Read(&a).Read(&b).Done().ShouldBe(2);
        (a, b).ShouldBe((-1, 23));
        var digits = stackalloc byte[201];
        for (int i = 0; i < 200; i++) { digits[i] = (byte)'0'; }
        digits[199] = (byte)'7';
        digits[200] = 0;
        sscanf(digits, L("%d%n\0"u8)).Read(&a).Read(&k).Done().ShouldBe(1);
        (a, k).ShouldBe((7, 200));
    }

    [Fact]
    public void the_length_modifier_sizes_the_store()
    {
        var bytes = stackalloc byte[4];
        new Span<byte>(bytes, 4).Fill(0xAA);
        sscanf(L("-1\0"u8), L("%hhd\0"u8)).Read((sbyte*)bytes).Done().ShouldBe(1);
        (bytes[0], bytes[1]).ShouldBe(((byte)0xFF, (byte)0xAA));
        short h = 0;
        ushort uh = 0;
        sscanf(L("-2 65535\0"u8), L("%hd %hu\0"u8)).Read(&h).Read(&uh).Done().ShouldBe(2);
        (h, uh).ShouldBe(((short)-2, ushort.MaxValue));
        long l = 0;
        ulong z = 0;
        nint t = 0;
        sscanf(L("-5000000000 7 8\0"u8), L("%ld %zu %td\0"u8)).Read(&l).Read(&z).Read(&t).Done().ShouldBe(3);
        (l, z, t).ShouldBe((-5000000000L, 7UL, (nint)8));
        long ll = 0;
        ulong j = 0;
        sscanf(L("1 ff\0"u8), L("%lld %jx\0"u8)).Read(&ll).Read(&j).Done().ShouldBe(2);
        (ll, j).ShouldBe((1L, 255UL));
        int i = 0;
        sscanf(L("99999999999\0"u8), L("%d\0"u8)).Read(&i).Done().ShouldBe(1);
        i.ShouldBe(1215752191);
    }

    private enum Colour { Red, Green }

    [Fact]
    public void every_pointer_type_c_passes_is_a_target()
    {
        Colour c = Colour.Red;
        sscanf(L("1\0"u8), L("%d\0"u8)).Read(&c).Done().ShouldBe(1);
        c.ShouldBe(Colour.Green);
        int i = 0;
        sscanf(L("3\0"u8), L("%d\0"u8)).Read((void*)&i).Done().ShouldBe(1);
        i.ShouldBe(3);
        void* p = null;
        sscanf(L("0x1f\0"u8), L("%p\0"u8)).Read(&p).Done().ShouldBe(1);
        ((nint)p).ShouldBe((nint)31);
        int* q = &i;
        sscanf(L("(nil)\0"u8), L("%p\0"u8)).Read(&q).Done().ShouldBe(1);
        ((nint)q).ShouldBe((nint)0);
    }

    // ---- text -------------------------------------------------------------

    [Fact]
    public void c_reads_exactly_its_width_with_no_skip_and_no_nul()
    {
        var b = stackalloc byte[4];
        new Span<byte>(b, 4).Fill((byte)'#');
        sscanf(L(" ab\0"u8), L("%2c\0"u8)).Read(b).Done().ShouldBe(1);
        (b[0], b[1], b[2]).ShouldBe(((byte)' ', (byte)'a', (byte)'#'));
        sscanf(L("a\0"u8), L("%5c\0"u8)).Read(b).Done().ShouldBe(0);
        sscanf(L("\0"u8), L("%c\0"u8)).Read(b).Done().ShouldBe(-1);
    }

    [Fact]
    public void scansets_take_members_ranges_and_negation()
    {
        var a = stackalloc byte[8];
        var b = stackalloc byte[8];
        int n = 0;
        sscanf(L("a]b-c\0"u8), L("%[]a]%[^c]%n\0"u8)).Read(a).Read(b).Read(&n).Done().ShouldBe(2);
        (Str(a), Str(b), n).ShouldBe(("a]", "b-", 4));
        sscanf(L("a-z!\0"u8), L("%[a-]\0"u8)).Read(a).Done().ShouldBe(1);
        Str(a).ShouldBe("a-");
        sscanf(L(" x\0"u8), L("%[x]\0"u8)).Read(a).Done().ShouldBe(0);
        sscanf(L("\0"u8), L("%[x]\0"u8)).Read(a).Done().ShouldBe(-1);
    }

    [Fact]
    public void text_converts_between_utf8_and_utf16()
    {
        var w = stackalloc char[8];
        sscanf(L("\u00E9\U0001F600 x\0"u8), L("%ls\0"u8)).Read(w).Done().ShouldBe(1);
        Wstr(w).ShouldBe("\u00E9\U0001F600");
        sscanf(L("\u00E9\u00E8z\0"u8), L("%l[\u00E8\u00E9]\0"u8)).Read(w).Done().ShouldBe(1);
        Wstr(w).ShouldBe("\u00E9\u00E8");

        var b = stackalloc byte[16];
        swscanf(L16("\u00E9\U0001F600 x\0"), L16("%s\0")).Read(b).Done().ShouldBe(1);
        Str(b).ShouldBe("\u00E9\U0001F600");
        swscanf(L16("\U0001F600\0"), L16("%c\0")).Read(b).Done().ShouldBe(1);
        b[0].ShouldBe((byte)0xF0);
    }

    [Fact]
    public void a_wide_format_reads_its_text_into_wchar_t_with_or_without_l()
    {
        var w = stackalloc char[16];
        var v = stackalloc char[16];
        int k = 0;
        swscanf(L16("ab cd12\0"), L16("%s %[a-z]%n\0")).Read(w).Read(v).Read(&k).Done().ShouldBe(2);
        (Wstr(w), Wstr(v), k).ShouldBe(("ab", "cd", 5));
        swscanf(L16("x=\u00E9\0"), L16("x=%lc\0")).Read(w).Done().ShouldBe(1);
        w[0].ShouldBe('\u00E9');
        swscanf(L16("\u00E9=1\0"), L16("\u00E9=%d\0")).Read(&k).Done().ShouldBe(1);
        k.ShouldBe(1);
    }

    [Fact]
    public void a_stream_reads_through_the_same_loop()
    {
        var prev = Console.In;
        Console.SetIn(new StringReader("\u00E9=12 \U0001F600\n"));
        try
        {
            int d = 0;
            var b = stackalloc byte[8];
            fscanf(stdin, L("\u00E9=%d %s\0"u8)).Read(&d).Read(b).Done().ShouldBe(2);
            (d, Str(b)).ShouldBe((12, "\U0001F600"));
            scanf(L("%d\0"u8)).Read(&d).Done().ShouldBe(-1);
        }
        finally { Console.SetIn(prev); }
    }

    // ---- what throws ------------------------------------------------------

    /// <summary>A scan of <c>"1"</c> by <paramref name="format"/> into one target, of the kind named.</summary>
    [Theory]
    [InlineData("%d", "short")]
    [InlineData("%d", "long")]
    [InlineData("%ld", "int")]
    [InlineData("%d", "float")]
    [InlineData("%f", "double")]
    [InlineData("%lf", "float")]
    [InlineData("%f", "int")]
    [InlineData("%s", "int")]
    [InlineData("%ls", "byte")]
    [InlineData("%s", "wchar")]
    [InlineData("%s", "pointer")]
    [InlineData("%d", "pointer")]
    [InlineData("%s", "voidpointer")]
    [InlineData("%p", "long")]
    [InlineData("%hhd", "bool")]
    [InlineData("%m", "int")]
    [InlineData("%1$d", "int")]
    [InlineData("%d %d", "int")]
    [InlineData("%[a", "byte")]
    public void a_target_or_conversion_that_cannot_be_honoured_throws(string format, string target)
    {
        fixed (byte* f = System.Text.Encoding.UTF8.GetBytes(format + "\0"))
        {
            var fp = (nint)f;
            var slot = (nint)calloc(1, 16);
            try
            {
                Should.Throw<FormatException>(() =>
                {
                    var r = sscanf(L("1 1\0"u8), (byte*)fp);
                    r = target switch
                    {
                        "short" => r.Read((short*)slot),
                        "long" => r.Read((long*)slot),
                        "int" => r.Read((int*)slot),
                        "float" => r.Read((float*)slot),
                        "double" => r.Read((double*)slot),
                        "byte" => r.Read((byte*)slot),
                        "wchar" => r.Read((char*)slot),
                        "pointer" => r.Read((byte**)slot),
                        "voidpointer" => r.Read((void**)slot),
                        _ => r.Read((DotCC.Libc.CBool*)slot),
                    };
                    r.Done();
                });
            }
            finally { free((void*)slot); }
        }
    }

    /// <summary>A wrong target throws when the input has nothing to match, or nothing at all, just as it
    /// does when the input matches.</summary>
    [Theory]
    [InlineData("%d", "x")]
    [InlineData("%d", "")]
    [InlineData("%p", "x")]
    [InlineData("%f", "x")]
    [InlineData("%ls", "")]
    public void a_wrong_target_throws_whatever_the_input(string format, string input)
    {
        fixed (byte* f = System.Text.Encoding.UTF8.GetBytes(format + "\0"))
        fixed (byte* s = System.Text.Encoding.UTF8.GetBytes(input + "\0"))
        {
            nint fp = (nint)f, sp = (nint)s;
            Should.Throw<FormatException>(() =>
            {
                short target = 0;
                sscanf((byte*)sp, (byte*)fp).Read((long*)&target).Done();
            });
        }
    }

    // ---- emitted shape ----------------------------------------------------

    [Fact]
    public void void_and_unsigned_targets_are_emitted_as_reads()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-scanf-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, """
            #include <stdio.h>
            int main(void) {
                void *p; unsigned u;
                return sscanf("1 2", "%p %u", &p, &u);
            }
            """);
        try
        {
            Compiler.EmitCSharp(new[] { path }).ShouldContain(".Read(&p).Read(&u).Done()");
        }
        finally { File.Delete(path); }
    }

    // ---- the forms behind a pointer (#462) --------------------------------

    [Fact]
    public void sscanf_behind_a_pointer_stores_by_the_format()
    {
        delegate*<byte*, byte*, VaArg[], int> scan = &sscanf;
        int number = 0;
        double real = 0;
        byte* word = stackalloc byte[16];
        scan(L("12 2.5 word\0"u8), L("%d %lf %15s\0"u8), [&number, &real, word]).ShouldBe(3);
        number.ShouldBe(12);
        real.ShouldBe(2.5);
        Str(word).ShouldBe("word");
    }

    [Fact]
    public void swscanf_behind_a_pointer_stores_by_the_format()
    {
        delegate*<char*, char*, VaArg[], int> scan = &swscanf;
        int number = 0;
        char* word = stackalloc char[16];
        scan(L16("7 wide\0"), L16("%d %ls\0"), [&number, word]).ShouldBe(2);
        number.ShouldBe(7);
        Wstr(word).ShouldBe("wide");
    }

    [Fact]
    public void scanf_and_wscanf_behind_a_pointer_read_stdin_by_the_format()
    {
        delegate*<byte*, VaArg[], int> fromIn = &scanf;
        delegate*<char*, VaArg[], int> wideIn = &wscanf;
        var prev = Console.In;
        Console.SetIn(new StringReader("12 word 34 wide\n"));
        try
        {
            clearerr(stdin);
            int number = 0;
            byte* word = stackalloc byte[16];
            fromIn(L("%d %15s\0"u8), [&number, word]).ShouldBe(2);
            (number, Str(word)).ShouldBe((12, "word"));
            char* units = stackalloc char[16];
            wideIn(L16("%d %15ls\0"), [&number, units]).ShouldBe(2);
            (number, Wstr(units)).ShouldBe((34, "wide"));
        }
        finally
        {
            while (getchar() != -1) { }
            clearerr(stdin);
            Console.SetIn(prev);
        }
    }

    [Fact]
    public void fscanf_and_fwscanf_behind_a_pointer_read_the_stream_by_the_format()
    {
        delegate*<FILE*, byte*, VaArg[], int> fromStream = &fscanf;
        delegate*<FILE*, char*, VaArg[], int> wideStream = &fwscanf;
        FILE* file = tmpfile();
        try
        {
            fputs(L("12 word 34 wide\0"u8), file);
            rewind(file);
            int number = 0;
            byte* word = stackalloc byte[16];
            fromStream(file, L("%d %15s\0"u8), [&number, word]).ShouldBe(2);
            (number, Str(word)).ShouldBe((12, "word"));
            char* units = stackalloc char[16];
            wideStream(file, L16("%d %15ls\0"), [&number, units]).ShouldBe(2);
            (number, Wstr(units)).ShouldBe((34, "wide"));
        }
        finally { fclose(file); }
    }
}
