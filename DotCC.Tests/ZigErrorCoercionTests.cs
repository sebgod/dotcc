#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// An error value or a plain value at a typed error-union place (GH #433) is emitted as <c>ErrUnion&lt;T&gt;.Err</c> or
/// <c>ErrUnion&lt;T&gt;.Ok</c>, never as the bare code. The end-to-end side is <c>ZigErrorCoercionRunTests</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigErrorCoercionTests
{
    private static string Emit(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigerr-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, "const E = error{ A, B };\n" + body);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_local_takes_an_error_as_the_failure_and_a_value_as_the_success()
    {
        var cs = Emit("pub fn main() u8 { const r: E!u8 = E.A; const s: E!u8 = 5; return (r catch 4) + (s catch 0); }");
        cs.ShouldContain("ErrUnion<byte>.Err(");
        cs.ShouldContain("ErrUnion<byte>.Ok(");
    }

    [Fact]
    public void A_field_takes_both()
    {
        var cs = Emit("const S = struct { r: E!u8, s: E!u8 };\npub fn main() u8 { const v = S{ .r = error.A, .s = 3 }; return (v.r catch 4) + (v.s catch 0); }");
        cs.ShouldContain("r = ErrUnion<byte>.Err(");
        cs.ShouldContain("s = ErrUnion<byte>.Ok(");
    }

    [Fact]
    public void An_argument_takes_both()
    {
        var cs = Emit("fn f(x: E!u8) u8 { return x catch 4; }\npub fn main() u8 { return f(error.A) + f(3); }");
        cs.ShouldContain("f(ErrUnion<byte>.Err(");
        cs.ShouldContain("f(ErrUnion<byte>.Ok(");
    }

    [Fact]
    public void Each_arm_of_an_if_takes_the_union()
    {
        var cs = Emit("pub fn main() u8 { var c = true; _ = &c; const r: E!u8 = if (c) error.A else 5; return r catch 4; }");
        cs.ShouldContain("? ErrUnion<byte>.Err(");
        cs.ShouldContain(": ErrUnion<byte>.Ok(");
    }

    [Fact]
    public void An_orelse_an_error_member_is_a_union()
    {
        var cs = Emit("pub fn main() u8 { var o: ?u8 = null; _ = &o; const r = o orelse E.A; return r catch 4; }");
        cs.ShouldContain("ErrUnion<byte>.Err(");
        cs.ShouldContain("ErrUnion<byte>.Ok(");
    }

    [Theory]
    [InlineData("o orelse error.A")]
    [InlineData("o orelse blk: { break :blk error.A; }")]
    [InlineData("o orelse if (c) error.A else 5")]
    public void An_orelse_over_another_payload_takes_the_declared_union(string value)
    {
        var cs = Emit($"fn f(o: ?u8, c: bool) E!u32 {{ _ = &c; return {value}; }}\npub fn main() u8 {{ return @intCast(f(1, true) catch 9); }}");
        cs.ShouldContain("ErrUnion<uint>.Err(");
        cs.ShouldNotContain("ErrUnion<byte>");
    }

    [Fact]
    public void A_catch_with_a_plain_fallback_of_the_same_payload_stays_one_call()
        => Emit("fn g() E!u8 { return 1; }\nfn f() E!u8 { return g() catch 5; }\npub fn main() u8 { return f() catch 9; }")
            .ShouldContain("ErrUnion<byte>.Ok(ErrUnion.Catch<byte>(g(), ");

    [Theory]
    [InlineData("fn g() E!u8 { return 1; }\nfn f() E!u32 { return g(); }")]
    [InlineData("fn g() E!u8 { return 1; }\nfn f(c: bool) E!u32 { return if (c) g() else 5; }")]
    public void A_union_of_another_payload_is_refused(string functions)
        => Should.Throw<Exception>(() => Emit(functions + "\npub fn main() u8 { _ = &f; return 0; }"))
            .Message.ShouldContain("expected type 'error{A,B}!u32', found 'error{A,B}!u8'");

    [Theory]
    [InlineData("fn f(o: ?u16) E!u8 { return o orelse error.A; }\npub fn main() u8 { return f(1) catch 9; }")]
    [InlineData("fn g() E!u16 { return 1; }\nfn f() E!u8 { return g() catch error.A; }\npub fn main() u8 { return f() catch 9; }")]
    public void An_operand_payload_too_wide_for_the_place_is_refused(string program)
        => Should.Throw<CompileException>(() => Emit(program)).Message.ShouldContain("expected type 'u8', found 'u16'");

    [Theory]
    [InlineData("?u24", "E!f32")]
    [InlineData("?i25", "E!f32")]
    [InlineData("?u53", "E!f64")]
    [InlineData("?i54", "E!f64")]
    [InlineData("?u113", "E!f128")]
    [InlineData("?f32", "E!f64")]
    [InlineData("?u8", "?E!f64")]
    [InlineData("?u8", "E!?f64")]
    public void A_float_union_takes_an_operand_payload_it_holds_every_value_of(string operand, string place)
        => Emit($"fn f(o: {operand}) {place} {{ return o orelse error.A; }}\nfn g(o: {operand}) void {{ const r: {place} = o orelse return; _ = &r; }}\npub fn main() u8 {{ _ = &f; _ = &g; return 0; }}")
            .ShouldContain(".Err(");

    [Theory]
    [InlineData("u32", "f32")]
    [InlineData("u25", "f32")]
    [InlineData("i26", "f32")]
    [InlineData("u64", "f64")]
    [InlineData("u54", "f64")]
    [InlineData("i55", "f64")]
    [InlineData("u114", "f128")]
    [InlineData("f64", "f32")]
    [InlineData("f128", "f64")]
    public void A_float_union_refuses_an_operand_payload_it_does_not_hold_every_value_of(string operand, string place)
    {
        foreach (var function in new[]
        {
            $"fn f(o: ?{operand}) E!{place} {{ return o orelse error.A; }}",
            $"fn f(o: ?{operand}) void {{ const r: E!{place} = o orelse return; _ = &r; }}",
            $"fn g() E!{operand} {{ return 1; }}\nfn f() E!{place} {{ return g() catch 1.0; }}",
        })
        {
            Should.Throw<CompileException>(() => Emit(function + "\npub fn main() u8 { _ = &f; return 0; }"))
                .Message.ShouldContain($"expected type '{place}', found '{operand}'");
        }
    }

    [Theory]
    [InlineData("fn f(o: ?u32) E!u25 { return o orelse error.A; }", "expected type 'u25', found 'u32'")]
    [InlineData("fn f(o: ?u128) E!u113 { return o orelse error.A; }", "expected type 'u113', found 'u128'")]
    [InlineData("fn g() E!u32 { return 1; }\nfn f() E!u25 { return g() catch 2; }", "expected type 'u25', found 'u32'")]
    [InlineData("fn g() E!u32 { return 1; }\nfn f() E!u25 { return g(); }", "expected type 'error{A,B}!u25', found 'error{A,B}!u32'")]
    [InlineData("fn g() E!?u32 { return 1; }\nfn f() E!?u25 { return g() catch error.B; }", "expected type 'error{A,B}!?u25', found '?u32'")]
    public void An_integer_payload_is_told_by_its_width_not_by_what_carries_it(string functions, string message)
        => Should.Throw<CompileException>(() => Emit(functions + "\npub fn main() u8 { _ = &f; return 0; }")).Message.ShouldContain(message);

    [Theory]
    [InlineData("?bool", "*u8")]
    [InlineData("?bool", "K")]
    [InlineData("?*u8", "bool")]
    [InlineData("?K", "bool")]
    [InlineData("?K", "S")]
    [InlineData("?S", "K")]
    [InlineData("?S", "*u8")]
    [InlineData("?[]const u8", "bool")]
    [InlineData("?[]const u8", "S")]
    [InlineData("?[]const u8", "*const u8")]
    public void An_operand_payload_of_an_unrelated_kind_is_refused(string operand, string place)
        => Should.Throw<CompileException>(() => Emit("const S = struct { a: u8 };\nconst K = enum { x, y };\n"
            + $"fn f(o: {operand}) E!{place} {{ return o orelse error.A; }}\npub fn main() u8 {{ _ = &f; return 0; }}")).Message.ShouldContain("expected type '");

    [Fact]
    public void A_tagged_union_operand_is_its_tag_at_a_union_of_the_tag()
        => Emit("const K = enum { x, y };\nconst U = union(K) { x: u8, y };\nfn f(o: ?U) E!K { return o orelse error.A; }\npub fn main() u8 { _ = &f; return 0; }")
            .ShouldContain("ErrUnion<K>.Ok(");

    [Theory]
    [InlineData("fn f(o: ?u8) void { const r: ?E!u8 = o; _ = &r; }")]
    [InlineData("fn f(o: ?u8) E!u8 { return o; }")]
    [InlineData("fn f(o: ?u8, c: bool) E!u8 { return if (c) error.A else o; }")]
    public void An_optional_is_no_success_of_a_union_whose_payload_is_none(string function)
        => Should.Throw<CompileException>(() => Emit(function + "\npub fn main() u8 { _ = &f; return 0; }"))
            .Message.ShouldContain("found '?u8'");

    [Theory]
    [InlineData("pub fn main() u8 { const r: E!u8 = h() catch {}; return r catch 9; }", "void")]
    [InlineData("fn f() E!u8 { return h() catch {}; }\npub fn main() u8 { return f() catch 9; }", "void")]
    [InlineData("pub fn main() u8 { const r: E!u8 = h() catch |e| switch (e) { else => 5 }; return r catch 9; }", "void")]
    [InlineData("pub fn main() u8 { const r: E!u8 = h() catch 5; return r catch 9; }", "void")]
    [InlineData("pub fn main() u8 { const r: ?E!u8 = h() catch null; return if (r) |u| u catch 9 else 8; }", "void")]
    [InlineData("fn g() E![]const u8 { return \"ab\"; }\npub fn main() u8 { const r: E!u8 = g() catch error.B; return r catch 9; }", "[]const u8")]
    [InlineData("fn g() E!?u8 { return 5; }\npub fn main() u8 { const r: E!u8 = g() catch 5; return r catch 9; }", "?u8")]
    public void An_operand_payload_of_another_kind_than_the_place_is_refused(string program, string found)
        => Should.Throw<CompileException>(() => Emit("fn h() E!void {}\n" + program)).Message.ShouldContain($"found '{found}'");

    [Theory]
    [InlineData("fn f() E!u8 { return {}; }\npub fn main() u8 { return f() catch 9; }", "found 'void'")]
    [InlineData("fn f() ?E!u8 { return; }\npub fn main() u8 { _ = &f; return 0; }", "found 'void'")]
    [InlineData("fn v() void {}\npub fn main() u8 { const r: E!u8 = v(); return r catch 9; }", "found 'void'")]
    [InlineData("fn f(n: u8) E!void { return n; }\npub fn main() u8 { f(1) catch return 9; return 0; }", "expected type 'error{A,B}!void', found 'u8'")]
    [InlineData("pub fn main() u8 { const r: ?E!void = 5; _ = r; return 0; }", "expected type 'error{A,B}!void', found 'comptime_int'")]
    public void A_void_and_a_value_are_not_each_other_s_payload(string program, string message)
        => Should.Throw<CompileException>(() => Emit(program)).Message.ShouldContain(message);

    [Theory]
    [InlineData("E!?u8", "error{A,B}!?u8", "?u32")]
    [InlineData("?E!?u8", "error{A,B}!?u8", "?u32")]
    [InlineData("E!?u32", "error{A,B}!?u32", "?u8")]
    public void An_optional_operand_payload_keeps_its_integer_type(string place, string expected, string found)
        => Should.Throw<CompileException>(() => Emit($"fn g() E!{found} {{ return 5; }}\nfn f() {place} {{ return g() catch error.B; }}\npub fn main() u8 {{ _ = &f; return 0; }}"))
            .Message.ShouldContain($"expected type '{expected}', found '{found}'");

    [Fact]
    public void A_null_fallback_at_an_optional_of_a_union_is_none()
    {
        var cs = Emit("fn f(o: ?u8) ?E!?u8 { return o orelse null; }\npub fn main() u8 { return if (f(1)) |_| 5 else 4; }");
        cs.ShouldContain("default(ErrUnion<byte?>?)");
        cs.ShouldNotContain("ErrUnion<byte?>.Ok(null)");
    }

    [Fact]
    public void A_returned_value_without_an_errdefer_is_returned_as_it_is()
    {
        var cs = Emit("fn g() E!u8 { return 1; }\nfn f(c: bool) E!u8 { return if (c) g() else error.A; }\npub fn main() u8 { return f(true) catch 9; }");
        cs.ShouldNotContain("throw new ZigErrorReturn((ushort)");
        cs.ShouldNotContain("ErrUnion.Try(g(");
    }

    [Fact]
    public void A_returned_value_that_may_be_an_error_propagates_through_an_errdefer()
    {
        var cs = Emit("var n: u8 = 0;\nfn g() E!u8 { return 1; }\nfn f() E!u8 { errdefer n += 1; return g(); }\npub fn main() u8 { return f() catch 9; }");
        cs.ShouldContain("ErrUnion<byte>.Ok(ErrUnion.Try(g()))");
    }
}
