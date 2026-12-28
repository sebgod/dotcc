#nullable enable

using System;
using System.IO;
using DotCC.Ir;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Emit pins for the variants of a zig tagged union: a <c>switch</c> used as a value without a capture compares the tag,
/// as the statement form does (GH #492), and a variant whose type is <c>void</c> is a bare one (GH #497). That the
/// emitted C# compiles and runs is <c>ZigOptionalRunTests</c>' job.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigUnionVariantTests
{
    private const string Prelude = "const U = union(enum) { a: u32, b, c: u8 };\n";

    private const string VoidPrelude = "const U = union(enum) { a: u8, b: void };\n";

    /// <summary>The user part of the program <paramref name="body"/> emits after <paramref name="prelude"/>, the runtime
    /// block left out.</summary>
    private static string EmitZig(string body, string prelude = Prelude)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigunion-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, prelude + body);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path });
            return cs[..cs.IndexOf("class Libc", StringComparison.Ordinal)];
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("return switch (u) { .a => 1, .b => 2, .c => 3 };")]
    [InlineData("const r: u8 = switch (u) { .a => 1, .b => 2, .c => 3 }; return r;")]
    [InlineData("return dbl(switch (u) { .a => 1, .b => 2, .c => 3 });")]
    public void A_value_switch_compares_the_tag(string main)
    {
        var cs = EmitZig($"fn dbl(x: u8) u8 {{ return x * 2; }}\npub fn main() u8 {{ var u: U = .b; _ = &u; {main} }}\n");
        cs.ShouldContain("((int)u.__tag) switch {");
        cs.ShouldContain("(int)U_Tag.a => ");
        cs.ShouldContain("(int)U_Tag.b => ");
        cs.ShouldContain("_ => ");
    }

    [Fact]
    public void Several_labels_and_an_else_are_tag_patterns()
    {
        var cs = EmitZig("pub fn main() u8 { var u: U = .b; _ = &u; return switch (u) { .a, .b => 1, else => 2 }; }\n");
        cs.ShouldContain("(int)U_Tag.a or (int)U_Tag.b => ");
        cs.ShouldContain("_ => ");
    }

    [Fact]
    public void A_pointer_subject_reads_the_tag_through_it()
        => EmitZig("fn n(p: *const U) u8 { return switch (p.*) { .a => 1, .b => 2, .c => 3 }; }\n"
                + "pub fn main() u8 { var u: U = .b; _ = &u; return n(&u); }\n")
            .ShouldContain("((int)(*p).__tag) switch {");

    [Fact]
    public void A_range_label_is_refused_as_in_the_statement_form()
        => Should.Throw<IrUnsupportedException>(() => EmitZig(
                "pub fn main() u8 { var u: U = .b; _ = &u; return switch (u) { .a ... .b => 1, .c => 2 }; }\n"))
            .Message.ShouldContain("an inclusive range (`lo...hi`) isn't valid in a switch on the tagged union 'U'");

    [Fact]
    public void An_unknown_variant_in_a_label_is_refused()
        => Should.Throw<IrUnsupportedException>(() => EmitZig(
                "pub fn main() u8 { var u: U = .b; _ = &u; return switch (u) { .a => 1, .z => 2 }; }\n"))
            .Message.ShouldContain("has no member 'z'");

    [Fact]
    public void A_variant_declared_void_is_set_by_its_tag_alone()
    {
        var cs = EmitZig("pub fn main() u8 { var u: U = .b; _ = &u; return 0; }\n", VoidPrelude);
        cs.ShouldContain("new U { __tag = U_Tag.b }");
    }

    [Theory]
    [InlineData("switch (u) { .a => return 1, .b => |x| return g(x) }")]
    [InlineData("const r = switch (u) { .a => |v| v, .b => |x| g(x) }; return r;")]
    public void A_void_capture_declares_nothing(string main)
    {
        var cs = EmitZig($"fn g(x: void) u8 {{ _ = x; return 9; }}\npub fn main() u8 {{ var u: U = .b; _ = &u; {main} }}\n", VoidPrelude);
        cs.ShouldNotContain("void x");
        cs.ShouldNotContain("__payload.b");
    }

    [Fact]
    public void A_void_capture_by_reference_is_refused()
        => Should.Throw<IrUnsupportedException>(() => EmitZig(
                "pub fn main() u8 { var u: U = .b; _ = &u; switch (u) { .a => return 1, .b => |*x| { _ = x; return 9; } } }\n",
                VoidPrelude))
            .Message.ShouldContain("variant 'b' is void, so it has no storage for `|*x|` to point at");

    [Fact]
    public void A_void_value_with_an_effect_runs_before_the_union_is_built()
    {
        var cs = EmitZig("fn f() void {}\npub fn main() u8 { const u: U = .{ .b = f() }; _ = u; return 0; }\n", VoidPrelude);
        var call = cs.IndexOf("f();", cs.IndexOf("main()", StringComparison.Ordinal), StringComparison.Ordinal);
        call.ShouldBeGreaterThan(0);
        cs.IndexOf("new U { __tag = U_Tag.b }", StringComparison.Ordinal).ShouldBeGreaterThan(call);
    }

    [Fact]
    public void A_void_value_with_an_effect_is_refused_where_nothing_can_be_hoisted()
        => Should.Throw<IrUnsupportedException>(() => EmitZig(
                "fn f() void {}\nfn g(x: u8, u: U) u8 { _ = u; return x; }\nfn one() u8 { return 1; }\n"
                + "pub fn main() u8 { return g(one(), .{ .b = f() }); }\n", VoidPrelude))
            .Message.ShouldContain("can't be hoisted past an earlier side-effecting operand");

    [Theory]
    [InlineData("_ = mk().b; return 0;")]
    [InlineData("const u: U = .{ .b = mk().b }; _ = u; return 0;")]
    [InlineData("const x = mk().b; _ = x; return 0;")]
    public void A_void_variant_read_through_a_call_keeps_the_call(string main)
    {
        var cs = EmitZig($"fn mk() U {{ return .b; }}\npub fn main() u8 {{ {main} }}\n", VoidPrelude);
        cs.IndexOf("= mk();", StringComparison.Ordinal).ShouldBeGreaterThan(0);
        cs.ShouldNotContain("void x");
    }

    [Fact]
    public void A_void_variant_read_through_a_call_is_refused_where_nothing_can_be_hoisted()
        => Should.Throw<IrUnsupportedException>(() => EmitZig(
                "fn mk() U { return .b; }\nfn g(x: u8, v: void) u8 { _ = v; return x; }\nfn one() u8 { return 1; }\n"
                + "pub fn main() u8 { return g(one(), mk().b); }\n", VoidPrelude))
            .Message.ShouldContain("can't be hoisted past an earlier side-effecting operand");

    [Theory]
    [InlineData("l[i].b")]
    [InlineData("p.*.b")]
    public void A_void_variant_read_through_a_plain_path_needs_no_hoist(string read)
        => EmitZig("fn g(x: u8, u: U) u8 { _ = u; return x; }\nfn one() u8 { return 1; }\n"
                + "pub fn main() u8 { var l = [_]U{ .b, .b }; var i: usize = 1; const p = &l[0]; _ = &i; _ = p; "
                + $"return g(one(), .{{ .b = {read} }}); }}\n", VoidPrelude)
            .ShouldContain("g(one(), new U { __tag = U_Tag.b })");

    [Theory]
    [InlineData("return switch (x) { else => 1, 2 => 9 };", "2 => 9, _ => 1 }")]
    [InlineData("return switch (x) { 1 => 3, else => 1, 2 => 9 };", "1 => 3, 2 => 9, _ => 1 }")]
    public void The_else_arm_of_a_value_switch_is_written_last(string main, string arms)
        => EmitZig($"pub fn main() u8 {{ var x: u8 = 2; _ = &x; {main} }}\n").ShouldContain(arms);

    [Fact]
    public void A_value_switch_of_void_calls_is_a_statement_switch()
    {
        var cs = EmitZig("fn f() void {}\npub fn main() u8 { var u: U = .b; _ = &u; _ = switch (u) { .a => f(), .b => f() }; return 0; }\n", VoidPrelude);
        cs.ShouldContain("switch (");
        cs.ShouldNotContain(" switch {");
    }

    [Theory]
    [InlineData("g(switch (x) { 1 => 4, else => {} })")]
    [InlineData("g(switch (x) { 1 => {}, else => 4 })")]
    [InlineData("switch (x) { 1 => 4, else => {} }")]
    [InlineData("switch (x) { 1 => {}, else => 4 }")]
    public void A_block_prong_is_refused_where_the_switch_has_a_value(string value)
        => Should.Throw<IrUnsupportedException>(() => EmitZig(
                $"fn g(x: u8) u8 {{ return x; }}\npub fn main() u8 {{ var x: u8 = 2; _ = &x; const r = {value}; return r; }}\n"));

    [Theory]
    [InlineData("break :blk {};")]
    [InlineData("break :blk;")]
    [InlineData("break :blk f();")]
    public void A_labeled_block_that_yields_void_has_no_temp(string jump)
    {
        var cs = EmitZig($"fn f() void {{}}\npub fn main() u8 {{ const u: U = .{{ .b = blk: {{ f(); {jump} }} }}; _ = u; return 0; }}\n", VoidPrelude);
        cs.ShouldContain("goto __blk0_end;");
        cs.ShouldNotContain("void __blk");
        cs.ShouldNotContain("__blk0 =");
    }

    [Fact]
    public void An_error_beside_a_void_arm_is_not_dropped()
    {
        var cs = EmitZig("fn f() void {}\nfn n(c: bool) !void { return if (c) blk: { f(); break :blk {}; } else error.Bad; }\n"
            + "pub fn main() u8 { n(false) catch return 9; return 0; }\n");
        cs.ShouldContain("ZeroErrUnion<Unit>.Err(");
        cs.ShouldContain("ZeroErrUnion<Unit>.Ok(");
    }

    [Fact]
    public void A_value_that_is_not_void_is_refused_for_a_void_variant()
        => Should.Throw<IrUnsupportedException>(() => EmitZig(
                "pub fn main() u8 { const u: U = .{ .b = 5 }; _ = u; return 0; }\n", VoidPrelude))
            .Message.ShouldContain("union 'U' variant 'b' is void, but its value has type");

    [Fact]
    public void A_variant_with_a_payload_is_not_made_by_its_name_alone()
        => Should.Throw<IrUnsupportedException>(() => EmitZig(
                "pub fn main() u8 { var u: U = .a; _ = &u; return 0; }\n", VoidPrelude))
            .Message.ShouldContain("variant 'a' carries a payload");
}
