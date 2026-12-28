#nullable enable

using System;
using System.IO;
using DotCC.Ir;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Emit pins for zig <c>unreachable</c> standing where a value may (GH #480), one per shape: after <c>orelse</c>, in an
/// arm of a value <c>if</c> / <c>switch</c> / <c>catch</c>, as a value loop's <c>else</c>, at a slice sink and as a call
/// argument. The backend writes the trap as a C# throw (statement or throw expression), or, where C# takes no throw
/// expression, as a typed conditional; no temp is ever assigned it. That the emitted C# compiles and runs is
/// <c>ZigOptionalRunTests</c>' job.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigUnreachableValueTests
{
    private const string Throw = "throw new System.Diagnostics.UnreachableException(\"unreachable() reached\")";

    private const string Prelude = """
        const C = enum { red, green };
        const S = struct { v: u8 };
        const U = union(enum) { a: u8, b: void };
        const P = struct { x: u8, y: u8 };
        fn o(x: u8) ?u8 { return x; }
        fn o5(x: u5) ?u5 { return x; }
        fn of(x: f32) ?f32 { return x; }
        fn ob(x: bool) ?bool { return x; }
        fn oc(x: C) ?C { return x; }
        fn os(x: u8) ?S { return .{ .v = x }; }
        fn ou(x: u8) ?U { return .{ .a = x }; }
        fn ot(x: u8) ?struct { u8, u8 } { return .{ x, x }; }
        fn str(x: u8) ?[]const u8 { return if (x == 0) null else "abc"; }
        fn id(comptime T: type, x: T) ?T { return x; }
        fn dbl(x: u8) u8 { return x * 2; }
        fn e(x: u8) !u8 { if (x == 9) return error.N; return x; }
        fn es(x: u8) ![]const u8 { if (x == 9) return error.N; return "abcd"; }

        """;

    /// <summary>The user part of the program <paramref name="body"/> emits (the runtime block, which names the helper,
    /// left out), asserting that no temp and no expression holds the bare call.</summary>
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigunr-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, Prelude + body);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path });
            var user = cs[..cs.IndexOf("class Libc", StringComparison.Ordinal)];
            user.ShouldNotContain("?? __dotcc_unreachable()");
            user.ShouldNotContain("= __dotcc_unreachable()");
            user.ShouldNotContain("(__dotcc_unreachable())");
            return user;
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("const a = o(1) orelse unreachable; return a;")]
    [InlineData("const a = o5(1) orelse unreachable; return a;")]
    [InlineData("const a = of(1.5) orelse unreachable; return @intFromFloat(a);")]
    [InlineData("const a = ob(true) orelse unreachable; return @intFromBool(a);")]
    [InlineData("const a = oc(.red) orelse unreachable; return @intFromEnum(a);")]
    [InlineData("return (os(1) orelse unreachable).v;")]
    [InlineData("return switch (ou(1) orelse unreachable) { .a => |q| q, .b => 0 };")]
    [InlineData("const a, const b = ot(1) orelse unreachable; return a + b;")]
    [InlineData("const s = str(1) orelse unreachable; return @intCast(s.len);")]
    [InlineData("return id(u8, 7) orelse unreachable;")]
    [InlineData("return dbl(o(1) orelse unreachable);")]
    [InlineData("const p = P{ .x = o(1) orelse unreachable, .y = 2 }; return p.x;")]
    [InlineData("var a: u8 = 0; a = o(1) orelse unreachable; a += o(1) orelse unreachable; return a;")]
    [InlineData("_ = o(1) orelse unreachable; return 0;")]
    [InlineData("var w: u8 = 3; while (o(w) orelse unreachable > 0) w -= 1; return w;")]
    [InlineData("return o(1) orelse (unreachable);")]
    [InlineData("return o(0) orelse (o(1) orelse unreachable);")]
    public void Orelse_unreachable_throws_on_the_right_of_the_coalesce(string main)
        => EmitZig($"pub fn main() u8 {{ {main} }}\n").ShouldContain("?? " + Throw);

    [Theory]
    [InlineData("return if (o(1)) |x| x else unreachable;")]
    [InlineData("return if (o(1)) |_| unreachable else 2;")]
    [InlineData("return if (e(1)) |x| x else |_| unreachable;")]
    [InlineData("return if (e(1)) |_| unreachable else |_| 2;")]
    [InlineData("const c: u8 = if (o(1)) |x| x else unreachable; return c;")]
    [InlineData("const s: []const u8 = if (o(1)) |_| \"ab\" else unreachable; return @intCast(s.len);")]
    public void A_capture_if_arm_traps_as_a_statement(string main)
        => EmitZig($"pub fn main() u8 {{ {main} }}\n").ShouldContain(Throw + ";");

    [Theory]
    [InlineData("var k: u8 = 1; _ = &k; const s: []const u8 = if (k == 1) \"ab\" else unreachable; return @intCast(s.len);")]
    [InlineData("var k: u8 = 1; _ = &k; const s: []const u8 = switch (k) { 1 => \"ab\", else => unreachable }; return @intCast(s.len);")]
    [InlineData("const s: []const u8 = es(1) catch unreachable; return @intCast(s.len);")]
    [InlineData("const s: []const u8 = str(1) orelse unreachable; return @intCast(s.len);")]
    public void A_slice_sink_takes_the_trap_as_it_is(string main)
        => EmitZig($"pub fn main() u8 {{ {main} }}\n").ShouldContain(Throw);

    [Theory]
    [InlineData("const arr = [_]u8{ 1, 2 }; const g = for (arr) |x| { if (x == 2) break x; } else unreachable; return g;")]
    [InlineData("var i: u8 = 0; const h = while (i < 9) : (i += 1) { if (i == 5) break i; } else unreachable; return h;")]
    public void A_value_loops_else_traps_as_a_statement(string main)
        => EmitZig($"pub fn main() u8 {{ {main} }}\n").ShouldContain(Throw + ";");

    [Theory]
    [InlineData("var k: u8 = 1; _ = &k; if (k == 0) return dbl(unreachable); return 0;")]
    [InlineData("var k: u8 = 1; _ = &k; const f: *const fn (u8) u8 = &dbl; if (k == 0) return f(unreachable); return 0;")]
    public void An_unreachable_call_argument_is_a_typed_conditional(string main)
        => EmitZig($"pub fn main() u8 {{ {main} }}\n").ShouldContain($"(true ? {Throw} : default(byte))");

    [Fact]
    public void The_array_of_a_string_literal_is_copied_and_the_pointer_is_not()
    {
        var cs = EmitZig("pub fn main() u8 { const s = \"abc\"; var a = s.*; a[0] = 'x'; var t = s; _ = &t; return a[0] + t[0]; }\n");
        cs.ShouldContain("byte* a = stackalloc byte[4]");
        cs.ShouldContain("byte* t = s;");
    }

    [Theory]
    [InlineData("var x: [3:7]u8 = blk: { break :blk .{ 1, 2, 3 }; }; _ = &x; return x[0];")]
    [InlineData("const y: [3:7]u8 = .{ 1, 2, 3 }; var x = blk: { break :blk y; }; _ = &x; return x[0];")]
    [InlineData("const y: [3:7]u8 = .{ 1, 2, 3 }; var x = if (o(1)) |_| y else unreachable; _ = &x; return x[0];")]
    [InlineData("var k: u8 = 1; _ = &k; const y: [3:7]u8 = .{ 1, 2, 3 }; var x = switch (k) { 1 => y, else => unreachable }; _ = &x; return x[0];")]
    public void A_copied_array_keeps_its_sentinel_slot_and_its_value(string main)
    {
        var cs = EmitZig($"pub fn main() u8 {{ {main} }}\n");
        cs.ShouldContain("byte* x = stackalloc byte[4]");
        cs.ShouldContain("ZigMem.CopyForwards<byte>(new Slice<byte>(x, 4UL)");
        cs.ShouldMatch(@"stackalloc byte\[\]\{ ?1, 2, 3, 7 ?\}");
    }

    [Theory]
    [InlineData("const x: [3:0]u8 = y; return x[0];")]
    [InlineData("var x: [3:0]u8 = undefined; x = y; return x[0];")]
    [InlineData("const x: ?[3:0]u8 = y; return x.?[0];")]
    [InlineData("return taken(y);")]
    [InlineData("const h = Held{ .t = y }; return h.t[0];")]
    [InlineData("const z: [3:1]u8 = .{ 1, 2, 3 }; return taken(z);")]
    public void An_array_with_another_sentinel_or_none_is_not_one_that_a_sentinel_array_takes(string main)
        => Should.Throw<CompileException>(() => EmitZig("const Held = struct { t: [3:0]u8 };\nfn taken(v: [3:0]u8) u8 { return v[0]; }\n"
                + $"pub fn main() u8 {{ const y: [3]u8 = .{{ 1, 2, 3 }}; _ = &y; {main} }}\n"))
            .Message.ShouldMatch(@"expected type '\??\[3:0\]u8', found '\[3(:1)?\]u8'");

    [Fact]
    public void A_global_a_result_and_a_field_store_the_sentinel()
    {
        var cs = EmitZig("const y: [3:7]u8 = .{ 1, 2, 3 };\nvar g: @TypeOf(y) = .{ 4, 5, 6 };\nvar u: @TypeOf(y) = undefined;\n"
            + "const H = struct { t: [3:7]u8 };\nfn make() [3:7]u8 { return g; }\n"
            + "pub fn main() u8 { const h = H{ .t = make() }; return h.t[0] + u[0]; }\n");
        cs.ShouldMatch(@"new byte\[\]\{ ?4, 5, 6, 7 ?\}");
        cs.ShouldMatch(@"new byte\[\]\{ ?0, 0, 0, 7 ?\}");
        cs.ShouldContain("ZigAlloc.CopyArrayResult<byte>(g, 4)");
        cs.ShouldContain("fixed byte t[4]");
    }

    [Theory]
    [InlineData("const h = H{ .t = undefined, .b = 9 }; return h.b;")]
    [InlineData("const d: D = .{}; return d.b;")]
    [InlineData("var h = H{ .t = .{ 1, 2, 3 }, .b = 9 }; h.t = undefined; return h.b;")]
    [InlineData("return taken(undefined);")]
    [InlineData("return blank()[0];")]
    public void An_undefined_array_is_never_a_null_pointer(string main)
        => EmitZig("const H = struct { t: [3:7]u8, b: u8 };\nconst D = struct { t: [3:7]u8 = undefined, b: u8 = 9 };\n"
                + "fn taken(v: [3:7]u8) u8 { return v[0]; }\nfn blank() [3:7]u8 { return undefined; }\n"
                + $"pub fn main() u8 {{ {main} }}\n")
            .ShouldNotContain("default(byte*)");

    [Theory]
    [InlineData("[2:.green]Color", ".{ .none, .red }", "Color[]{ Color.none, Color.red, (Color)2 }")]
    [InlineData("[2:true]bool", ".{ false, false }", "CBool[]{ false, false, true }")]
    [InlineData("[2:1.5]f32", ".{ 2.5, 3.5 }", "float[]{ 2.5F, 3.5F, 1.5F }")]
    [InlineData("[2:null]?u8", ".{ 1, 2 }", "byte?[]{ 1, 2, default(byte?) }")]
    public void A_sentinel_has_the_type_of_the_elements(string type, string value, string stored)
        => EmitZig($"const Color = enum {{ none, red, green }};\npub fn main() u8 {{ const x: {type} = {value}; _ = &x; return 0; }}\n")
            .Replace("(byte)", "").ShouldContain("stackalloc " + stored);

    [Fact]
    public void A_sentinel_that_is_no_scalar_is_refused()
        => Should.Throw<IrUnsupportedException>(() => EmitZig(
                "const Point = struct { x: u8 };\nconst Held = struct { t: [2:.{ .x = 1 }]Point };\npub fn main() u8 { var h: Held = undefined; _ = &h; return 0; }\n"))
            .Message.ShouldContain("the sentinel must be a compile-time number");

    [Fact]
    public void A_string_literal_is_a_pointer_that_no_sentinel_array_takes()
        => Should.Throw<CompileException>(() => EmitZig("fn last(v: [4:0]u8) u8 { return v[3]; }\npub fn main() u8 { return last(\"ab\" ++ \"cd\"); }\n"))
            .Message.ShouldContain("expected type '[4:0]u8'");

    [Fact]
    public void An_array_of_function_pointers_is_copied_as_words()
        => EmitZig("fn f() u8 { return 1; }\npub fn main() u8 { const u = [_]*const fn () u8{&f}; var t = blk: { break :blk u; }; _ = &t; const h = t[0]; return h(); }\n")
            .ShouldContain("ZigMem.CopyForwards<nint>(new Slice<nint>((nint*)t, ");

    [Fact]
    public void A_store_through_a_string_literal_is_refused()
        => Should.Throw<CompileException>(() => EmitZig("pub fn main() u8 { const s = \"abc\"; var k: usize = 0; _ = &k; s.*[k] = 'x'; return s[k]; }\n"));
}
