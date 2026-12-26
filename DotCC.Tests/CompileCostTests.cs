#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// How the work of a compile grows with the program. Each shape here once cost twice as much, or five times, with every
/// level: a chain of conditions whose operands need statements (GH #423), a call inside a call's argument in zig (#424),
/// a chain of constants in an imported zig file (#425). A text joined from lines with zig's <c>++</c> cost the cube of its
/// lines (#480). A program twice as deep, or as long, may cost twice as much, not the square.
/// The measure is what the compiling thread allocates, which does not depend on how busy the machine is.
/// </summary>
[Collection("ZigFrontend")]
public sealed class CompileCostTests
{
    private const string ZigFunctions = """
        const S = struct { v: u8, fn add(s: S, k: u8) u8 { return s.v +% k; } };
        fn f(x: u8) u8 { return x; }
        fn any(x: anytype) @TypeOf(x) { return x; }
        fn of(comptime T: type, x: T) T { return x; }
        fn field(s: S) u8 { return s.v; }
        fn make(v: u8) S { return .{ .v = v }; }
        fn run(x: u8, s: S, a: [4]u8) u8 { _ = s; _ = a; return EXPR; }
        pub fn main() u8 { return run(1, .{ .v = 1 }, .{ 0, 1, 2, 3 }); }
        """;

    /// <summary>Compile <paramref name="files"/> (name and text, the program first) to its own code only.</summary>
    private static string Emit(params (string Name, string Text)[] files)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dotcc-cost-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var (name, text) in files) { File.WriteAllText(Path.Combine(dir, name), text); }
            return Compiler.EmitCSharp(new[] { Path.Combine(dir, files[0].Name) }, emit: EmitMode.Translation);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>A program of <paramref name="depth"/> levels must cost less than three times what one of half as many does.</summary>
    private static void ShouldNotExplode(int depth, Func<int, (string, string)[]> program)
    {
        Emit(program(2)); // what a first compile allocates once
        var half = Cost(program(depth / 2));
        Cost(program(depth)).ShouldBeLessThan(3 * half);

        static long Cost((string, string)[] files)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            Emit(files);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    private static string Nested(string open, string core, string close, int depth) =>
        string.Concat(Enumerable.Repeat(open, depth)) + core + string.Concat(Enumerable.Repeat(close, depth));

    [Theory]
    [InlineData(18, "f(", ")")]
    [InlineData(18, "(f(", ") +% 1)")]
    [InlineData(18, "of(u8, ", ")")]
    [InlineData(18, "s.add(", ")")]
    [InlineData(18, "field(make(", "))")]
    [InlineData(18, "a[f(", ") & 3]")]
    [InlineData(10, "any(", ")")]
    [InlineData(10, "(any(", ") +% 1)")]
    public void Zig_calls_nest_without_doubling_the_work(int depth, string open, string close) =>
        ShouldNotExplode(depth, n => [("main.zig", ZigFunctions.Replace("EXPR", Nested(open, "x", close, n)))]);

    [Theory]
    [InlineData("&&")]
    [InlineData("||")]
    public void A_chain_of_conditions_that_need_statements_does_not_double_the_work(string op) =>
        ShouldNotExplode(18, n => [("main.c", $$"""
            void fail(void) {}
            int f(int i, int n) { if ({{string.Join($" {op} ", Enumerable.Range(0, n).Select(k => $"(i < n + {k} ? 1 : (fail(), 0))"))}}) return 1; return 0; }
            int main(void) { return f(1, 0); }
            """)]);

    /// <summary>Constants, each the sum of the one before with itself.</summary>
    private static string Constants(string visibility, string op, int count) => $"{visibility}const k0: u32 = 1;\n"
        + string.Concat(Enumerable.Range(1, count).Select(i => $"{visibility}const k{i} = k{i - 1} {op} k{i - 1};\n"));

    [Theory]
    [InlineData("+")]
    [InlineData("+%")]
    public void Constants_of_an_imported_zig_file_are_lowered_once(string op) =>
        ShouldNotExplode(18, n =>
        [
            ("main.zig", $"const m = @import(\"m.zig\");\npub fn main() u8 {{ return @truncate(m.k{n}); }}\n"),
            ("m.zig", Constants("pub ", op, n)),
        ]);

    [Theory]
    [InlineData("+")]
    [InlineData("+%")]
    public void Constants_of_a_zig_container_are_lowered_once(string op) =>
        ShouldNotExplode(18, n => [("main.zig", $"const C = struct {{\n{Constants("", op, n)}}};\npub fn main() u8 {{ return @truncate(C.k{n}); }}\n")]);

    /// <summary>A usage text is one line after another. Each line is read once, however many follow it.</summary>
    [Theory]
    [InlineData("\"a line of the usage text\\n\"")]
    [InlineData("\"a line of the usage text\\n\".*")]
    [InlineData("line")]
    [InlineData("(\"a line of the \" ++ \"usage text\\n\")")]
    [InlineData("\"usage \" ** 4")]
    public void A_zig_text_joined_from_lines_costs_its_length(string line) =>
        ShouldNotExplode(200, n => [("main.zig", "const line = \"a line of the usage text\\n\".*;\n"
            + $"const help = {string.Join(" ++ ", Enumerable.Repeat(line, n))};\npub fn main() u8 {{ return help[0]; }}\n")]);

    /// <summary>A constant is the number it comes to where it is read, in the type it has.</summary>
    [Fact]
    public void A_zig_constant_computed_from_others_is_inlined_as_its_value()
    {
        var cs = Emit(
            ("main.zig", """
                const m = @import("m.zig");
                const C = struct { const a: u32 = 3; const b = a * a - 1; };
                fn sink(x: i64) void { _ = x; }
                pub fn main() u8 { sink(m.big); sink(m.below); sink(C.b); return m.small; }
                """),
            ("m.zig", """
                pub const one: i64 = 1;
                pub const big = (one << 40) + one;
                pub const below = one - 6;
                const three: u8 = 3;
                pub const small = three * three + three;
                """));
        cs.ShouldContain("sink(1099511627777L);");
        cs.ShouldContain("sink(-5L);");
        cs.ShouldContain("sink(8u);");
        cs.ShouldContain("return 12;");
    }

    /// <summary>An <c>anytype</c> argument is lowered ahead of its call, for its type. Where that needs statements of its
    /// own, they must stand before the call once, and in the order of the arguments.</summary>
    [Fact]
    public void An_anytype_argument_is_evaluated_once()
    {
        var cs = Emit(("main.zig", """
            var count: u8 = 0;
            fn next() u8 { count += 1; return count; }
            fn maybe() !u8 { return next(); }
            fn pair(a: anytype, b: anytype) u8 { return a * 10 + b; }
            pub fn main() u8 {
                const first = pair(next(), next());
                const second = pair(maybe() catch 9, @as(u8, 1));
                return first + second;
            }
            """));
        var main = cs[cs.IndexOf(" main(", StringComparison.Ordinal)..];
        main = main[..main.IndexOf("\n    }", StringComparison.Ordinal)];
        Regex.Matches(main, @"\bnext\(\)").Count.ShouldBe(2);
        Regex.Matches(main, @"\bmaybe\(\)").Count.ShouldBe(1);
    }
}
