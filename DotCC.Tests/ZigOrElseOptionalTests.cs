#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Emit pins for zig <c>orelse</c> over the optionals besides a plain value or data pointer (GH #480), one per shape: a
/// chain, whose first <c>orelse</c> is itself an optional, and an optional function pointer, under <c>orelse</c> and a
/// payload capture. That the emitted C# compiles and runs is <c>ZigOptionalRunTests</c>' job.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigOrElseOptionalTests
{
    private const string Prelude = """
        fn o(x: u8) ?u8 { return x; }
        fn q(x: u8) ?[]const u8 { return if (x == 0) null else "abc"; }
        fn g() u8 { return 5; }
        fn f(x: u8) ?*const fn () u8 { return if (x == 0) null else &g; }

        """;

    /// <summary>The user part of the program <paramref name="body"/> emits (the runtime block left out).</summary>
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigorelse-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, Prelude + body);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path });
            return cs[..cs.IndexOf("class Libc", StringComparison.Ordinal)];
        }
        finally { File.Delete(path); }
    }

    private static string EmitMain(string body) => EmitZig($"pub fn main() u8 {{ {body} }}\n");

    [Fact]
    public void An_orelse_with_an_optional_fallback_declares_an_optional()
        => EmitMain("const a = o(0) orelse o(1); return a orelse 0;").ShouldContain("byte? a = (o(0) ?? o(1));");

    [Fact]
    public void A_typed_and_returned_chain_stays_optional()
    {
        var cs = EmitZig("fn p(x: u8) ?u8 { return o(x) orelse o(x); }\npub fn main() u8 { const b: ?u8 = o(0) orelse o(1); return p(1) orelse b orelse 0; }\n");
        cs.ShouldContain("return (o(x) ?? o(x));");
        cs.ShouldContain("byte? b = (o(0) ?? o(1));");
    }

    [Theory]
    [InlineData("return o(0) orelse o(1) orelse 4;", "((o(0) ?? o(1)) ?? ")]
    [InlineData("return o(0) orelse o(1) orelse unreachable;", "((o(0) ?? o(1)) ?? throw ")]
    public void A_chain_ends_in_a_value_or_a_trap(string main, string expected)
        => EmitMain(main).ShouldContain(expected);

    [Fact]
    public void A_chain_ends_in_return()
        => EmitMain("const v = o(0) orelse o(1) orelse return 9; return v;").ShouldContain("= (o(0) ?? o(1));");

    [Fact]
    public void A_slice_chain_keeps_the_optional_slice()
        => EmitMain("const s = q(0) orelse q(1) orelse unreachable; return @intCast(s.len);").ShouldContain("((q(0) ?? q(1)) ?? throw ");

    [Theory]
    [InlineData("const k = f(1) orelse unreachable; return k();")]
    [InlineData("const k = f(0) orelse &g; return k();")]
    public void An_optional_function_pointer_orelse_is_a_null_test_over_one_call(string main)
    {
        var cs = EmitMain(main);
        cs.ShouldContain("= f(");
        cs.ShouldContain("!= null ? __anf");
    }

    [Fact]
    public void An_optional_function_pointer_orelse_return_tests_null()
        => EmitMain("const k = f(1) orelse return 9; return k();").ShouldContain("== null");

    [Theory]
    [InlineData("if (f(1)) |k| return k(); return 0;")]
    [InlineData("return if (f(1)) |k| k() else 0;")]
    [InlineData("var r: u8 = 0; while (f(r)) |k| { r += k(); break; } return r;")]
    public void A_capture_of_an_optional_function_pointer_tests_null(string main)
        => EmitMain(main).ShouldContain("!= null)");
}
