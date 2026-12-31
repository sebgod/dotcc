#nullable enable

using System;
using System.IO;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Emit pins for curated <c>std.debug.print</c> (wall-plan W6) — the biggest remaining <c>std</c> idiom,
/// and the last brick of the monomorphization arc. Like real Zig, <c>std.debug.print("{d}\n", .{n})</c>
/// writes to STDERR: it lowers to <c>Libc.fprintf(Libc.stderr, "&lt;C-fmt&gt;").Arg(…).Done()</c> over dotcc's
/// existing printf-builder. The comptime format string is parsed AT LOWERING TIME (no reflection) and its
/// <c>{…}</c> placeholders paired positionally with the tuple elements, each translated to the equivalent
/// C conversion (<c>{d}</c>/<c>{}</c> → <c>%d</c>, <c>{s}</c> → <c>%s</c>, <c>{c}</c> → <c>%c</c>,
/// <c>{x}</c> → <c>%x</c>); <c>{{</c>/<c>}}</c> fold to literal braces and a literal <c>%</c> is doubled.
/// V1 cuts (loud): a float / bool / slice argument, a width/named specifier, <c>{any}</c>, a non-literal
/// format, and any non-<c>print</c> <c>std.debug</c> member. End-to-end in the <c>debug-print</c>
/// zig-oracle program (which asserts against real zig's stderr).
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigDebugPrintTests
{
    private static string EmitZig(string body) => Compile(body, path => Compiler.EmitCSharp(new[] { path }));

    private static string Compile(string body, Func<string, string> emit)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigdbg-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, body);
        try { return emit(path); }
        finally { File.Delete(path); }
    }

    private const string StdImport = "const std = @import(\"std\");\n";

    [Fact]
    public void Print_lowers_to_an_fprintf_stderr_fluent_chain()
    {
        // std.debug.print → fprintf(stderr, …).Arg(…).Done() — the existing printf-builder path, but
        // targeting stderr (WriterFor(stderr) == Console.Error), exactly as real Zig's std.debug.print.
        var cs = EmitZig(StdImport + """
            pub fn main() void {
                const n: i32 = 42;
                std.debug.print("n={d}\n", .{n});
            }
            """);
        cs.ShouldContain("Libc.fprintf(Libc.stderr, ");     // stderr stream, not stdout
        cs.ShouldContain("%d");                     // {d} → %d
        cs.ShouldContain(".Arg(");                  // the argument rides the fluent builder
        cs.ShouldContain(".Done()");
    }

    /// <summary>What dotcc itself uses of the C library, for a print and for a <c>@bitCast</c> to an array, is the library's,
    /// also where the program has something of that name (GH #644).</summary>
    [Fact]
    public void What_dotcc_uses_by_itself_is_the_library_s()
    {
        const string source = StdImport + """
            var stderr: u8 = 2;
            fn memcpy(x: u8) u8 { return x; }
            pub fn main() void {
                const bits: u32 = 0x01020304;
                const bytes: [4]u8 = @bitCast(bits);
                std.debug.print("{d} {d} {d}\n", .{ bytes[0], stderr, memcpy(7) });
            }
            """;
        var cs = EmitZig(source);
        cs.ShouldContain("Libc.memcpy(bytes, ");
        cs.ShouldContain("Libc.fprintf(Libc.stderr, ");
        cs.ShouldContain(".Arg(stderr).Arg(memcpy(");
        // The wasm target has an instruction for the first, and calls the program's own.
        var wat = Compile(source, path => Compiler.EmitWat(new[] { path }));
        Regex.Count(wat, @"^\s*memory\.copy\r?$", RegexOptions.Multiline).ShouldBe(1);
        Regex.Count(wat, @"^\s*call \$memcpy\r?$", RegexOptions.Multiline).ShouldBe(1);
    }

    [Fact]
    public void Placeholders_translate_to_c_printf_conversions()
    {
        // {d}/{s}/{c}/{x} → %d/%s/%c/%x (the runtime builder keys off the .Arg overload, so no length
        // modifier is needed — {d} on an i64 is still %d and prints the full 64-bit value).
        var cs = EmitZig(StdImport + """
            pub fn main() void {
                std.debug.print("d={d} s={s} c={c} x={x}\n", .{ 42, "hi", 65, 255 });
            }
            """);
        cs.ShouldContain("d=%d s=%s c=%c x=%x\\n");
    }

    [Fact]
    public void An_unsigned_argument_prints_with_percent_u()
    {
        // The conversion decides the sign, so {d} and {} of an unsigned integer are %u, a signed one %d.
        var cs = EmitZig(StdImport + """
            pub fn main() void {
                const a: u32 = 4294967295;
                const b: u64 = 18446744073709551615;
                const c: i32 = -1;
                std.debug.print("a={d} b={} c={d}\n", .{ a, b, c });
            }
            """);
        cs.ShouldContain("a=%u b=%u c=%d\\n");
    }

    [Fact]
    public void An_int128_above_long_max_keeps_its_value_under_percent_d()
    {
        // A zig comptime_int is a signed Int128, so {d} is %d; above long.MaxValue it must not come out negative.
        unsafe
        {
            var dst = stackalloc byte[32];
            DotCC.Libc.Libc.snprintf(dst, 32, DotCC.Libc.Libc.L("%d\0"u8)).Arg((Int128)ulong.MaxValue).Done().ShouldBe(20);
            System.Text.Encoding.ASCII.GetString(dst, 20).ShouldBe("18446744073709551615");
        }
    }

    [Fact]
    public void Braces_and_percent_are_escaped_for_printf()
    {
        // {{ / }} fold to literal braces; a literal % is doubled to %% (printf-escaped, so the runtime
        // builder folds it back to a single %).
        var cs = EmitZig(StdImport + """
            pub fn main() void {
                std.debug.print("{{literal}} 50% done\n", .{});
            }
            """);
        cs.ShouldContain("{literal} 50%% done\\n");
    }

    [Fact]
    public void Empty_argument_tuple_emits_no_Arg()
    {
        // std.debug.print("…", .{}) — a bare format with no arguments: fprintf(stderr, …).Done() with
        // no `.Arg(…)` between them. (Pin the exact chain rather than a global `.Arg(` absence — the
        // spliced Libc runtime block naturally contains `.Arg(` elsewhere.)
        var cs = EmitZig(StdImport + """
            pub fn main() void {
                std.debug.print("hello\n", .{});
            }
            """);
        cs.ShouldContain("Libc.fprintf(Libc.stderr, Libc.L(\"hello\\n\\0\"u8)).Done()");
    }

    [Fact]
    public void Argument_count_mismatch_is_rejected()
    {
        // Two placeholders, one argument — real Zig errors at comptime; dotcc rejects it at lowering.
        var ex = Should.Throw<Exception>(() => EmitZig(StdImport + """
            pub fn main() void {
                std.debug.print("{d} {d}\n", .{42});
            }
            """));
        ex.Message.ShouldContain("placeholder");
    }

    [Fact]
    public void Unsupported_placeholder_is_rejected()
    {
        // A width/alignment specifier ({d:0>5}) is a V1 cut.
        var ex = Should.Throw<Exception>(() => EmitZig(StdImport + """
            pub fn main() void {
                std.debug.print("{d:0>5}\n", .{42});
            }
            """));
        ex.Message.ShouldContain("not supported");
    }

    [Fact]
    public void Float_argument_is_rejected()
    {
        // Zig's {d} on a float prints decimal in a way C's %f can't match byte-for-byte, so a float
        // argument is a loud cut in V1 (use printf for floats).
        var ex = Should.Throw<Exception>(() => EmitZig(StdImport + """
            pub fn main() void {
                const f: f64 = 1.5;
                std.debug.print("{d}\n", .{f});
            }
            """));
        ex.Message.ShouldContain("integer");
    }

    [Fact]
    public void String_placeholder_on_a_non_byte_slice_is_rejected()
    {
        // A byte slice {s} prints exactly .len bytes (task #65); a slice of wider elements is no string at all.
        var ex = Should.Throw<Exception>(() => EmitZig(StdImport + """
            pub fn main() void {
                const words = [_]u32{ 1, 2 };
                const s: []const u32 = &words;
                std.debug.print("{s}\n", .{s});
            }
            """));
        ex.Message.ShouldContain("{s}");
    }

    [Fact]
    public void Non_print_std_debug_member_is_rejected()
    {
        // std.debug is a curated path — only `print` is modeled; any other member is a clear cut.
        var ex = Should.Throw<Exception>(() => EmitZig(StdImport + """
            pub fn main() void {
                std.debug.assert(true);
            }
            """));
        ex.Message.ShouldContain("std.debug");
    }
}
