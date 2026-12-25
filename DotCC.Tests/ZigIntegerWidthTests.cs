#nullable enable

using System;
using System.IO;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// zig's integers of any width in the emitted program: a <c>u5</c> is carried in a C# <c>byte</c>, so an operation that can
/// leave its five bits brings the result back, and one that cannot is left alone. What zig refuses to mix is refused in its
/// words, unless only the compiler ever runs it. The rules themselves are in <see cref="IntegerTypeTests"/>, and whole
/// programs against real zig in the <c>integer_*</c> rows of the zig oracle.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigIntegerWidthTests
{
    private static T Compile<T>(string body, Func<string[], T> compile)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigint-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, body);
        try { return compile([path]); }
        finally { File.Delete(path); }
    }

    /// <summary>The C# of a program with one function beside an empty <c>main</c>.</summary>
    private static string EmitFunction(string function) => EmitZig(function + "\npub fn main() void {}\n");

    /// <summary>What the function <c>f</c> of a program returns, a body of one statement.</summary>
    private static string ReturnedByF(string functions) =>
        Regex.Match(EmitFunction(functions), @" f\(\)\s*\{\s*return ([^;]*);\s*\}").Groups[1].Value;

    private static string EmitZig(string body) => Compile(body, paths => Compiler.EmitCSharp(paths));

    [Theory]
    [InlineData("fn f(a: u5, b: u5) u5 { return a +% b; }", "return (byte)(a + b & 31);")]
    [InlineData("fn f(a: i5, b: i5) i5 { return a *% b; }", "return (sbyte)(a * b << 27 >> 27);")]
    [InlineData("fn f(a: u37, b: u37) u37 { return a -% b; }", "return a - b & 137438953471UL;")]
    [InlineData("fn f(a: u5) u5 { return ~a; }", "return (byte)(~a & 31);")]
    [InlineData("fn f(a: u5) u5 { return a << 1; }", "return (byte)(a << 1 & 31);")]
    [InlineData("fn f(a: u32) u5 { return @truncate(a); }", "return (byte)(a & 31);")]
    [InlineData("fn f(a: i32) i5 { return @truncate(a); }", "return (sbyte)(a << 27 >> 27);")]
    // A type as wide as the C# one that carries it wraps by itself.
    [InlineData("fn f(a: u8, b: u8) u8 { return a +% b; }", "return (byte)(a + b);")]
    [InlineData("fn f(a: u32, b: u32) u32 { return a +% b; }", "return a + b;")]
    public void A_result_that_can_leave_its_type_wraps_at_its_width(string function, string expected) =>
        EmitFunction(function).ShouldContain(expected);

    [Theory]
    [InlineData("fn f(a: u5, b: u5) u5 { return a + b; }", "return (byte)(a + b);")]
    [InlineData("fn f(a: u5, b: u5, c: u5) u5 { return a + b * c - 1; }", "return (byte)(a + b * c - 1);")]
    [InlineData("fn f(a: u21, b: u21) u21 { return a + b; }", "return a + b;")]
    [InlineData("fn f(a: u32) u5 { return @intCast(a); }", "return (byte)a;")]
    [InlineData("fn f(t: []const u8, a: u5, b: u5) u8 { return t[a + b]; }", "return t.Ptr[a + b];")]
    [InlineData("fn f(a: u5, b: u5) bool { return a + b == 9; }", "return ((CBool)(a + b == 9));")]
    public void A_result_that_zig_says_fits_is_not_masked(string function, string expected) =>
        EmitFunction(function).ShouldContain(expected);

    [Theory]
    [InlineData("a +| b", "ZigMath.SatAdd(a, b, 5)")]
    [InlineData("a -| 3", "ZigMath.SatSub(a, (byte)3, 5)")]
    [InlineData("a <<| b", "ZigMath.SatShl(a, b, 5)")]
    [InlineData("@addWithOverflow(a, b)[0]", "ZigMath.AddWithOverflow(a, b, 5)")]
    public void The_runtime_helpers_are_told_a_width_that_the_C_sharp_type_does_not_have(string expression, string expected)
    {
        EmitFunction($"fn f(a: u5, b: u5) u5 {{ return {expression}; }}").ShouldContain(expected);
        EmitFunction($"fn f(a: u8, b: u8) u8 {{ return {expression}; }}").ShouldContain(expected.Replace(", 5)", ")"));
    }

    /// <summary>The exact result is found first, which an <c>Int128</c> does not always hold, and an untyped integer has no
    /// bounds to stop at.</summary>
    [Theory]
    [InlineData("u64", "@as(u64, 0xFFFF_FFFF_FFFF_FFFF) *| 0xFFFF_FFFF_FFFF_FFFF", "18446744073709551615UL")]
    [InlineData("i64", "@as(i64, -0x7FFF_FFFF_FFFF_FFFF) *| 0x7FFF_FFFF_FFFF_FFFF", "-9223372036854775808L")]
    [InlineData("usize", "none.len -| 1", "0UL")]
    [InlineData("u64", "0xFFFF_FFFF *| 0xFFFF_FFFF", "unchecked((ulong)((System.Int128)18446744065119617025UL))")]
    [InlineData("i32", "2 -| 5", "-3")]
    public void A_saturating_operator_over_known_values_is_worked_out(string type, string expression, string expected) =>
        ReturnedByF($"const none = [_]u8{{}};\nfn f() {type} {{ return {expression}; }}").ShouldBe(expected);

    /// <summary>A function that the compiler runs, for 20 and 13: their sum is 33, their product 260.</summary>
    [Theory]
    [InlineData("a +| b", 31)]
    [InlineData("b -| a", 0)]
    [InlineData("a *| b", 31)]
    [InlineData("a <<| 1", 31)]
    [InlineData("@addWithOverflow(a, b)[0]", 1)]
    [InlineData("@addWithOverflow(a, b)[1]", 1)]
    [InlineData("@subWithOverflow(a, b)[1]", 0)]
    [InlineData("@mulWithOverflow(a, b)[0]", 4)]
    [InlineData("@shlWithOverflow(a, 1)[0]", 8)]
    public void The_compiler_runs_a_checked_operator_at_its_width(string expression, int expected) =>
        ReturnedByF($"fn g(a: u5, b: u5) u5 {{ return {expression}; }}\nfn f() u5 {{ return comptime g(20, 13); }}").ShouldBe($"(byte){expected}");

    /// <summary>A constant is written out where its name is read, and a literal alone does not say what type it is declared
    /// with. For an <c>i32</c> the C# shows nothing, but the sum has to wrap while compiling, which C# refuses to do.</summary>
    [Theory]
    [InlineData("const L = struct { const c: u5 = 20; };", "L.c")]
    [InlineData("const L = struct { const c: u5 = 20; const d = c; };", "L.d")]
    [InlineData("const L = struct { const I = struct { const c: u5 = 4 * 5; }; };", "L.I.c")]
    [InlineData("const L = struct { const c = @as(u5, 20); };", "L.c")]
    [InlineData("fn G(comptime n: u5) type { return struct { const c = n; }; }", "G(20).c")]
    [InlineData("const E = enum(u5) { a = 20 };", "@intFromEnum(E.a)")]
    public void A_constant_keeps_the_type_it_is_declared_with(string declarations, string constant)
    {
        ReturnedByF($"{declarations}\nfn f() u5 {{ return {constant} +% 20; }}").ShouldBe("8");
        var wider = declarations.Replace("u5", "i32").Replace("4 * 5", "20");
        ReturnedByF($"{wider}\nfn f() i32 {{ return {constant} +% 2147483647; }}").ShouldBe("-2147483629");
        ReturnedByF($"{wider}\nfn f() i32 {{ return {constant} +| 2147483647; }}").ShouldBe("2147483647");
    }

    /// <summary>A <c>comptime var</c> is stepped while compiling, and its value stays in its type.</summary>
    [Theory]
    [InlineData("u5", "20", "x +%= 20;", "8")]
    [InlineData("u5", "20", "x <<= 1;", "8")]
    [InlineData("i32", "2147483647", "x +%= 1;", "-2147483648")]
    [InlineData("u8", "250", "x +|= 10;", "255")]
    [InlineData("u3", "5", "comptime { var i: u8 = 0; while (i < 5) : (i += 1) x +%= 1; }", "2")]
    public void A_compile_time_variable_stays_in_its_type(string type, string start, string step, string expected) =>
        ReturnedByF($"fn f() {type} {{ comptime var x: {type} = {start}; {step} return x; }}").ShouldBe(expected);

    [Fact]
    public void A_compound_assignment_wraps_as_the_operator_does()
    {
        var cs = EmitFunction("""
            fn f(b: u5, c: u8) u5 {
                var x = b;
                var y = c;
                x +%= b;
                x <<= 1;
                x ^= b;
                x -|= 1;
                y +%= c;
                return x + @as(u5, @truncate(y));
            }
            """);
        cs.ShouldContain("x = (byte)(x + b & 31);");
        cs.ShouldContain("x = (byte)(x << 1 & 31);");
        cs.ShouldContain("x ^= b;");                            // cannot leave the five bits
        cs.ShouldContain("x = ZigMath.SatSub(x, (byte)1, 5);");
        cs.ShouldContain("y += c;");                            // the byte's own width
    }

    [Theory]
    [InlineData("a: i32, b: u32", "a < b", "(long)a < (long)b")]
    [InlineData("a: i64, b: u64", "a < b", "a < 0 || (ulong)a < b")]
    [InlineData("a: i64, b: u64", "b < a", "a >= 0 && (ulong)a > b")]
    [InlineData("a: i64, b: usize", "a == b", "a >= 0 && (ulong)a == b")]
    [InlineData("a: i8, b: u8", "a < b", "a < b")]                         // C# compares both in int
    [InlineData("a: i64, b: u32", "a < b", "a < b")]                       // and these in long
    public void Integers_compare_by_value(string parameters, string comparison, string expected) =>
        EmitFunction($"fn f({parameters}) bool {{ return {comparison}; }}").ShouldContain($"return ((CBool)({expected}));");

    [Fact]
    public void A_comparison_every_value_answers_alike_is_known_while_compiling()
    {
        // zig does not analyse a branch that a u8 above 255 would take.
        var cs = EmitFunction("""
            fn f(a: u8) u8 {
                if (a > 255) @compileError("a u8 is at most 255");
                if (-1 >= a) @compileError("a u8 is at least 0");
                return if (a < 256) a else @compileError("a u8 is at most 255");
            }
            """);
        cs.ShouldContain("return a;");
    }

    [Theory]
    [InlineData("a: i16, b: u16", "_ = a + b;", "incompatible types: 'i16' and 'u16'")]
    [InlineData("a: i16, b: u16", "_ = a +% b;", "incompatible types: 'i16' and 'u16'")]
    [InlineData("a: i16, b: u16", "_ = a +| b;", "incompatible types: 'i16' and 'u16'")]
    [InlineData("a: i16, b: u16", "_ = @divTrunc(a, b);", "incompatible types: 'i16' and 'u16'")]
    [InlineData("a: u8, b: u8", "_ = a +% 300 +% b;", "type 'u8' cannot represent integer value '300'")]
    [InlineData("a: u8, b: u8", "_ = a -| -1 -| b;", "type 'u8' cannot represent integer value '-1'")]
    [InlineData("a: u5, b: u5", "_ = a + 32 + b;", "type 'u5' cannot represent integer value '32'")]
    [InlineData("a: u8, b: u16", "var x = a; x += b;", "expected type 'u8', found 'u16'")]
    [InlineData("a: u8, b: u16", "var x = a; x +|= b;", "expected type 'u8', found 'u16'")]
    [InlineData("a: u5, b: u8", "var x = a; x = b;", "expected type 'u5', found 'u8'")]
    [InlineData("a: *u8, b: u16", "a.* = b;", "expected type 'u8', found 'u16'")]
    [InlineData("a: u8, b: u8", "var x = a; x +%= 256; x = b;", "type 'u8' cannot represent integer value '256'")]
    [InlineData("a: u8, b: u8", "_ = b; _ = -a;", "negation of type 'u8'")]
    public void What_zig_does_not_mix_is_refused_in_its_words(string parameters, string body, string message) =>
        Should.Throw<CompileException>(() => EmitZig($"fn f({parameters}) void {{ {body} }}\npub fn main() void {{ _ = &f; }}\n"))
            .Message.ShouldContain("zig: " + message);

    /// <summary>What the compiler may know, whether or not dotcc works it out, is not refused for its type.</summary>
    [Theory]
    [InlineData("t += arr[1];")]
    [InlineData("t = arr[2] + 1;")]
    [InlineData("t += table[0] + names[1].len;")]
    [InlineData("t += s.n;")]
    [InlineData("const first = arr[0]; const next = first + 1; t = next;")]
    [InlineData("inline for (names) |name| t += name.len;")]
    [InlineData("inline for (arr) |x| t = x;")]
    [InlineData("const a, const b = .{ arr[0], names[0].len }; t = a; t += b;")]
    [InlineData("const p = &arr; t = p[1];")]
    [InlineData("t = Sizes(1600).rounds;")]
    public void A_value_the_compiler_knows_goes_where_it_fits(string body) => EmitZig(Known.Replace("BODY", body)).ShouldContain("(byte)");

    /// <summary>And what depends on the running program is, however little of it does.</summary>
    [Theory]
    [InlineData("t += arr[i];")]
    [InlineData("for (arr) |x| t += x;")]
    [InlineData("t = t + arr[1];")]
    [InlineData("const x = half(6); t = x;")]
    [InlineData("const own = [_]u16{ half(6), 2 }; t = own[1] + own[0];")]
    [InlineData("const x = if (i == 1) arr[0] else arr[1]; t = x;")]
    [InlineData("const a, const b = .{ arr[0], half(6) }; t = a; t += b;")]
    [InlineData("var v: u11 = 1; const p = &v; t = p.*;")]
    [InlineData("while (i < 3) : (i += 1) { t += i; }")]
    public void A_value_only_the_running_program_has_goes_by_its_type(string body) =>
        Should.Throw<CompileException>(() => EmitZig(Known.Replace("BODY", body))).Message.ShouldContain("zig: expected type 'u8', found 'u");

    [Theory]
    [InlineData("t = 300;", "300")]
    [InlineData("t = -1;", "-1")]
    [InlineData("const k = 300; t = k;", "300")]
    [InlineData("const k: u16 = 300; t = k;", "300")]
    [InlineData("t = @as(u16, 300);", "300")]
    [InlineData("t = ~@as(u16, 0);", "65535")]
    [InlineData("t = narrow(300);", "300")]
    [InlineData("t = narrow(-1);", "-1")]
    [InlineData("const o: ?u8 = 300; t = o.?;", "300")]
    [InlineData("const o = [_]u8{ 1, 300 }; t = o[0];", "300")]
    [InlineData("t = @intCast(300);", "300")]
    public void A_value_the_compiler_knows_has_to_fit(string body, string value) =>
        Should.Throw<CompileException>(() => EmitZig(Known.Replace("BODY", body))).Message
            .ShouldContain($"zig: type 'u8' cannot represent integer value '{value}'");

    [Fact]
    public void A_returned_constant_has_to_fit() =>
        Should.Throw<CompileException>(() => EmitZig("fn f() u5 {\n    return 32;\n}\npub fn main() void {\n    _ = f();\n}\n")).Message
            .ShouldContain("zig: type 'u5' cannot represent integer value '32'");

    private const string Known = """
        const table = [_]u16{ 1, 2, 300 };
        const names = [_][]const u8{ "a", "bb", "ccc" };
        const S = struct { n: u32 };
        fn half(x: u11) u11 {
            return x / 2;
        }
        fn narrow(x: u8) u8 {
            return x;
        }
        fn Sizes(comptime f: u11) type {
            return struct {
                pub const rounds = 12 + half(f / 100);
            };
        }
        pub fn main() u8 {
            const arr = [_]u16{ 1, 2, 3 };
            const s = S{ .n = 4 };
            var i: usize = 0;
            i += 1;
            var t: u8 = 0;
            BODY
            _ = .{ &arr, s };
            return t;
        }
        """;

    [Fact]
    public void A_function_that_only_the_compiler_runs_narrows_by_value()
    {
        // The compiler knows each value, so what fits goes into a narrower type, as in zig.
        var cs = EmitZig("""
            fn total(names: []const []const u8) u8 {
                var t: u8 = 0;
                for (names) |n| t += n.len;
                return t;
            }
            const T = total(&.{ "ab", "cde" });
            pub fn main() u8 {
                return T;
            }
            """);
        cs.ShouldContain("byte T = total(");
    }

    [Theory]
    [InlineData("_ = f(b);")]
    [InlineData("const g: *const fn (u16) u8 = &f; _ = g(b);")]
    [InlineData("_ = S.g(b);")]
    public void A_function_that_a_running_program_can_reach_does_not(string use) =>
        Should.Throw<CompileException>(() => EmitZig($$"""
            fn f(x: u16) u8 {
                return x;
            }
            const S = struct {
                fn g(x: u16) u8 {
                    return f(x);
                }
            };
            pub fn main() void {
                var b: u16 = 1;
                b += 1;
                {{use}}
            }
            """)).Message.ShouldContain("zig: expected type 'u8', found 'u16'");

    [Fact]
    public void Wasm_wraps_at_the_width_too()
    {
        var wat = Compile("""
            fn low(a: u5, b: u5) u5 {
                return a +% b;
            }
            fn sign(a: i5, b: i5) i5 {
                return a *% b;
            }
            pub fn main() u8 {
                return low(30, 5) + @as(u8, @bitCast(@as(i8, sign(7, 3))));
            }
            """, paths => Compiler.EmitWat(paths));
        wat.ShouldMatch(@"i32\.add\s+i32\.const 255\s+i32\.and\s+i32\.const 31\s+i32\.and|i32\.add\s+i32\.const 31\s+i32\.and");
        wat.ShouldMatch(@"i32\.const 27\s+i32\.shl\s+i32\.const 27\s+i32\.shr_s");
    }
}
