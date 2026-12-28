#nullable enable

using System;
using System.IO;
using DotCC.Libc;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Emit pins for a zig value that is one of several when one of them is <c>null</c> or an optional (GH #534), also behind
/// <c>orelse</c> (GH #516) and <c>catch</c> (GH #515): the whole is an optional. And for the type that the fallback of those two
/// is lowered at: the one of the place, not the payload's. That the emitted C# runs and agrees with zig is the job of
/// <c>ZigPeerOptionalPrograms</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigPeerOptionalTests
{
    private const string Decls = """
        const E = enum { a, b, c };
        const S = struct { v: u8 };
        fn o(k: u8) ?u8 { return if (k == 1) k else null; }
        fn w(k: u8) ?u16 { return if (k == 1) k else null; }
        fn e(k: u8) !u8 { return if (k == 1) k else error.Bad; }
        fn q(k: u8) ?[]const u8 { return if (k == 1) "abc" else null; }
        fn oe(k: u8) ?E { return if (k == 1) .a else null; }

        """;

    /// <summary>The C# of the program whose <c>main</c> holds <paramref name="main"/> after <c>var k: u8 = 1;</c>, the runtime
    /// block left out.</summary>
    private static string EmitZig(string main)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigpeeropt-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, $"{Decls}pub fn main() void {{ var k: u8 = 1; _ = &k;\n{main}\n}}\n");
        try
        {
            var cs = Compiler.EmitCSharp([path]);
            return cs[..cs.IndexOf("class Libc", StringComparison.Ordinal)];
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("if (k == 1) k else null", "byte? a = (k == 1 ? (byte?)k : null);")]
    [InlineData("if (k == 1) null else k", "byte? a = (k == 1 ? null : (byte?)k);")]
    [InlineData("if (k == 1) k else o(k)", "a = (k == 1 ? (byte?)k : o(k));")]
    [InlineData("if (k == 1) o(k) else null", "a = (k == 1 ? o(k) : null);")]
    [InlineData("switch (k) { 1 => k, 2 => o(k), else => null }", "a = (k switch { 1 => (byte?)k, 2 => o(k), _ => null });")]
    [InlineData("if (k == 1) S{ .v = k } else null", "S? a = (k == 1 ? (S?)new S { v = k } : null);")]
    [InlineData("if (k == 1) k else if (k == 2) null else @as(u16, 1000)", "ushort? a = (k == 1 ? (ushort?)k : (k == 2 ? null : (ushort?)(ushort)1000));")]
    [InlineData("if (k == 1) k else if (k == 2) unreachable else null", " : (byte?)null));")]
    [InlineData("if (k == 1) &k else null", "byte* a = (k == 1 ? &k : null);")]
    public void A_value_beside_null_or_an_optional_is_an_optional(string choice, string expected)
        => EmitZig($"const a = {choice}; _ = a;").ShouldContain(expected);

    [Fact]
    public void A_declared_optional_is_chosen_in_the_same_way()
        => EmitZig("const a: ?u8 = if (k == 1) k else null; _ = a;").ShouldContain("byte? a = (k == 1 ? (byte?)k : null);");

    [Theory]
    [InlineData("blk: { if (k == 1) break :blk k; break :blk null; }")]
    [InlineData("while (k == 1) { break k; } else null")]
    [InlineData("for ([_]u8{ 1, 2 }) |x| { if (x == k) break x; } else null")]
    [InlineData("if (o(k)) |x| x else null")]
    [InlineData("sw: switch (k) { 1 => break :sw k, else => break :sw null }")]
    [InlineData("o(k) orelse blk: { if (k == 2) break :blk o(2); break :blk null; }")]
    [InlineData("o(k) orelse switch (k) { 1 => null, else => k }")]
    [InlineData("e(k) catch |err| switch (err) { error.Bad => null }")]
    [InlineData("e(k) catch |err| blk: { if (err == error.Bad) k += 1; break :blk null; }")]
    public void A_choice_made_by_statements_is_stored_as_an_optional(string choice)
    {
        var cs = EmitZig($"const a = {choice}; _ = a;");
        cs.ShouldMatch(@"byte\? (__\w+) = default(\(byte\?\))?;");
        cs.ShouldMatch(@"__\w+ = null;");
        cs.ShouldMatch(@"byte\? a = ");
    }

    [Theory]
    [InlineData("o(k) orelse null", "byte? a = o(k);")]
    [InlineData("q(k) orelse null", "ConstSlice<byte>? a = q(k);")]
    [InlineData("o(k) orelse if (k == 1) k else null", "(o(k) ?? (k == 1 ? (byte?)k : null));")]
    [InlineData("e(k) catch null", "a = ErrUnion.OrNull(e(k));")]
    [InlineData("e(k) catch o(k)", "a = (ErrUnion.OrNull(e(k)) ?? o(k));")]
    [InlineData("(e(k) catch null) orelse 4", "byte a = (ErrUnion.OrNull(e(k)) ?? 4);")]
    public void An_optional_fallback_is_taken_in_place_and_only_when_it_is_wanted(string choice, string expected)
        => EmitZig($"const a = {choice}; _ = a;").ShouldContain(expected);

    [Fact]
    public void A_loop_condition_needs_no_statement_for_a_caught_null()
        => EmitZig("while (e(k) catch null) |v| k += v;").ShouldContain("byte? __cap = ErrUnion.OrNull(e(k));");

    [Theory]
    [InlineData("const a: u32 = o(k) orelse 70000;", "a = ((uint?)o(k) ?? 70000);")]
    [InlineData("const a: u32 = e(k) catch 70000;", "a = ((uint?)ErrUnion.OrNull(e(k)) ?? 70000);")]
    [InlineData("const a: ?u32 = o(k) orelse 70000;", "a = ((uint?)o(k) ?? (uint)70000);")]
    [InlineData("const y = @as(u16, 300) + k; const a: u32 = o(k) orelse @intCast(y);", "a = ((uint?)o(k) ?? (uint)y);")]
    [InlineData("const y = @as(u16, 300) + k; const a = o(k) orelse y;", "a = ((ushort?)o(k) ?? y);")]
    [InlineData("const a: u8 = o(k) orelse 5;", "a = (o(k) ?? 5);")]
    [InlineData("const a: u8 = e(k) catch 5;", "a = ErrUnion.Catch<byte>(e(k), 5);")]
    public void A_fallback_has_the_type_of_its_place_and_not_the_payloads(string main, string expected)
        => EmitZig(main + " _ = a;").ShouldContain(expected);

    [Theory]
    [InlineData("const a: ?f32 = 0.5;", "float? a = 0.5f;")]
    [InlineData("const a: ?f32 = -0.5;", "float? a = (float)-0.5;")]
    [InlineData("const a: ?f32 = if (k == 1) 0.5 else null;", "float? a = (k == 1 ? (float?)0.5f : null);")]
    [InlineData("const a: ?u64 = k;", "ulong? a = (ulong)k;")]
    [InlineData("const a: ?bool = k > 1;", "CBool? a = (CBool)((CBool)(k > 1));")]
    public void A_number_at_an_optional_place_has_the_type_that_the_optional_holds(string main, string expected)
        => EmitZig(main + " _ = a;").ShouldContain(expected);

    [Theory]
    [InlineData("const a = if (k == 1) k else 300;", "type 'u8' cannot represent integer value '300'")]
    [InlineData("const a = o(k) orelse 300;", "type 'u8' cannot represent integer value '300'")]
    [InlineData("const a: u8 = w(k) orelse 5;", "expected type 'u8', found 'u16'")]
    [InlineData("const a: u8 = w(k) orelse switch (k) { 1 => k, else => 5 };", "expected type 'u8', found 'u16'")]
    [InlineData("const a: u8 = o(k) orelse null;", "expected type 'unsigned char', found '@TypeOf(null)'")]
    [InlineData("const a: u8 = o(k) orelse o(k);", "expected type 'unsigned char', found '?unsigned char'")]
    [InlineData("const a: u8 = if (k == 1) k else null;", "expected type 'unsigned char', found '@TypeOf(null)'")]
    [InlineData("const a: u8 = if (k == 1) o(k) else k;", "expected type 'unsigned char', found '?unsigned char'")]
    [InlineData("const a = if (k == 1) o(k) else w(k);", "expected type '?u16', found '?u8'")]
    [InlineData("const a = if (k == 1) .a else .b;", "value with comptime-only type '@EnumLiteral()' depends on runtime control flow")]
    public void What_zig_refuses_is_refused(string main, string message)
        => Should.Throw<CompileException>(() => EmitZig(main + " _ = a;")).Message.ShouldContain(message);

    [Theory]
    [InlineData("const a = if (k == 1) E.a else .b; _ = a;", "E a = (k == 1 ? E.a : E.b);")]
    [InlineData("const a = if (k == 1) .a else E.b; _ = a;", "E a = (k == 1 ? E.a : E.b);")]
    [InlineData("const a: E = (if (k == 1) .a else .b); _ = a;", "E a = (k == 1 ? E.a : E.b);")]
    [InlineData("const a = oe(k); if (a == .a) k = 2;", "if (a == E.a)")]
    public void An_enum_literal_takes_the_type_of_what_it_stands_beside(string main, string expected)
        => EmitZig(main).ShouldContain(expected);

    [Theory]
    [InlineData("if (k == 1) S{ .v = 3 } else undefined", "S a = (k == 1 ? new S { v = 3 } : default(S));")]
    [InlineData("if (k == 1) undefined else k", "byte a = (k == 1 ? default(byte) : k);")]
    [InlineData("blk: { if (k == 1) break :blk undefined; break :blk k; }", "__blk0 = default(byte);")]
    public void An_undefined_has_the_type_of_the_others(string choice, string expected)
        => EmitZig($"const a = {choice}; _ = a;").ShouldContain(expected);

    [Fact]
    public void A_choice_between_errors_is_an_error_code()
        => EmitZig("const a = if (k == 1) error.One else error.Two; k = @intFromBool(a == error.One);").ShouldMatch(@"ushort a = \(k == 1 \? \(ushort\)\d+ : \(ushort\)\d+\);");

    [Fact]
    public void The_payload_as_an_optional_is_none_on_error()
    {
        ErrUnion.OrNull(ErrUnion<byte>.Ok(5)).ShouldBe((byte)5);
        ErrUnion.OrNull(ErrUnion<byte>.Err(3)).ShouldBeNull();
    }
}
