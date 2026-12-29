#nullable enable

using System;
using System.IO;
using DotCC.Ir;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Emit pins for the type of a zig value that is one of several (GH #513): strings and pointers to arrays of different
/// lengths meet at a slice, wherever the choice is made, and each is stored at the type that the last one settles. And for
/// string literals as the pointers they are, behind <c>comptime</c> (GH #514), in a <c>var</c> and in a <c>{s}</c>. That
/// the emitted C# runs and agrees with zig is the job of <c>ZigPeerTypePrograms</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigPeerTypeTests
{
    private const string Short = """new ConstSlice<byte>(Libc.L("abc\0"u8), 3UL)""";
    private const string Long = """new ConstSlice<byte>(Libc.L("vwxyz\0"u8), 5UL)""";

    private static T Compile<T>(string main, string decls, Func<string[], T> emit)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigpeer-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, $"const std = @import(\"std\");\n{decls}\npub fn main() void {{ var k: u8 = 1; _ = &k;\n{main}\n}}\n");
        try { return emit([path]); }
        finally { File.Delete(path); }
    }

    /// <summary>The C# of the program whose <c>main</c> holds <paramref name="main"/> after <c>var k: u8 = 1;</c>, the runtime
    /// block left out.</summary>
    private static string EmitZig(string main, string decls = "") => Compile(main, decls, paths =>
    {
        var cs = Compiler.EmitCSharp(paths);
        return cs[..cs.IndexOf("class Libc", StringComparison.Ordinal)];
    });

    [Theory]
    [InlineData("if (k == 1) \"abc\" else \"vwxyz\"")]
    [InlineData("switch (k) { 1 => \"abc\", else => \"vwxyz\" }")]
    [InlineData("blk: { if (k == 1) break :blk \"abc\"; break :blk \"vwxyz\"; }")]
    [InlineData("while (k == 1) { break \"abc\"; } else \"vwxyz\"")]
    [InlineData("for ([_]u8{ 1, 2 }) |x| { if (x == k) break \"abc\"; } else \"vwxyz\"")]
    [InlineData("sw: switch (k) { 1 => break :sw \"abc\", else => break :sw \"vwxyz\" }")]
    [InlineData("if (k == 1) blk: { break :blk \"abc\"; } else \"vwxyz\"")]
    [InlineData("if (opt(k)) |_| \"abc\" else \"vwxyz\"")]
    [InlineData("ptr(k) orelse if (k == 2) \"abc\" else \"vwxyz\"")]
    public void Strings_of_two_lengths_meet_at_a_slice(string choice)
    {
        var cs = EmitZig($"const a = {choice}; _ = a;",
            "fn opt(k: u8) ?u8 { if (k == 1) return k; return null; }\nfn ptr(k: u8) ?*const [3:0]u8 { if (k == 1) return \"abc\"; return null; }");
        cs.ShouldMatch(@"new ConstSlice<byte>\((Libc\.L\(""abc\\0""u8\)|__blk\d), 3UL\)");
        cs.ShouldContain(Long);
        cs.ShouldContain("ConstSlice<byte> a = ");
        cs.ShouldNotContain("byte* a = ");
    }

    [Fact]
    public void Strings_of_one_length_stay_a_pointer()
        => EmitZig("const a = if (k == 1) \"abc\" else \"xyz\"; _ = a;")
            .ShouldContain("""byte* a = (k == 1 ? Libc.L("abc\0"u8) : Libc.L("xyz\0"u8));""");

    [Fact]
    public void A_store_is_made_at_the_type_that_the_last_one_settles()
    {
        var text = EmitZig("const a = blk: { if (k == 1) break :blk \"abc\"; if (k == 2) break :blk \"xyz\"; break :blk \"vwxyz\"; }; _ = a;");
        text.ShouldContain("ConstSlice<byte> __blk0 = default(ConstSlice<byte>);");
        text.ShouldContain($"__blk0 = {Short};");
        text.ShouldContain("""__blk0 = new ConstSlice<byte>(Libc.L("xyz\0"u8), 3UL);""");
        text.ShouldContain($"__blk0 = {Long};");
        EmitZig("const a = blk: { if (k == 1) break :blk k; break :blk @as(u16, 1000); }; _ = a;").ShouldContain("ushort __blk0 = default(ushort);");
    }

    [Theory]
    [InlineData("const s: []const u8 = \"q\"; const a = if (k == 1) \"abc\" else s;", "ConstSlice<byte> a = (k == 1 ? " + Short + " : s);")]
    [InlineData("const s: []const u8 = \"q\"; const a = if (k == 1) s else \"abc\";", "ConstSlice<byte> a = (k == 1 ? s : " + Short + ");")]
    [InlineData("const p: [*:0]const u8 = \"q\"; const a = if (k == 1) \"abc\" else p;", "byte* a = (k == 1 ? Libc.L(\"abc\\0\"u8) : p);")]
    [InlineData("const a = if (k == 1) \"abc\" else null;", "byte* a = (k == 1 ? Libc.L(\"abc\\0\"u8) : null);")]
    [InlineData("const o: ?*const [3:0]u8 = \"abc\"; const a = o orelse \"vwxyz\";", "ConstSlice<byte> a = (o != null ? new ConstSlice<byte>(o, 3UL) : " + Long + ");")]
    public void A_string_meets_a_slice_a_pointer_and_null(string main, string expected) => EmitZig(main + " _ = a;").ShouldContain(expected);

    /// <summary>Each of the strings goes where a <c>[*:0]const u8</c> does, but not the slice that the two meet at, so a pointer that
    /// comes after them is seen before.</summary>
    [Theory]
    [InlineData("switch (k) { 1 => \"\", 2 => \"abc\", else => p }", "byte* a = ")]
    [InlineData("switch (k) { 1 => .{ \"\", p }, 2 => .{ \"abc\", \"\" }, else => .{ p, \"vwxyz\" } }", "System.ValueTuple<nint, nint> a = ")]
    public void Strings_of_two_lengths_meet_a_pointer_that_comes_last(string choice, string expected)
        => EmitZig($"const p: [*:0]const u8 = \"q\"; const a = {choice}; _ = a;").ShouldContain(expected);

    [Fact]
    public void A_string_beside_an_undefined_stays_a_pointer()
    {
        var cs = EmitZig("const a = if (k == 1) \"abc\" else undefined; k = a.len;");
        cs.ShouldContain("byte* a = (k == 1 ? ");
        cs.ShouldContain("k = (byte)(3UL);");
    }

    /// <summary>The operands of <c>@TypeOf</c> meet as the arms of a value do, but none is converted.</summary>
    [Theory]
    [InlineData("k, i", "i16")]
    [InlineData("k, 1, 300", "u8")]
    [InlineData("1, 2", "comptime_int")]
    [InlineData("k, null", "?u8")]
    [InlineData("i, o", "?i16")]
    [InlineData("k, s, 1", "u8")]
    [InlineData("s, k, 1", "i8")]
    [InlineData("undefined, i", "i16")]
    [InlineData("\"ab\", \"cd\"", "*const [2:0]u8")]
    [InlineData("\"ab\", \"cde\"", "[:0]const u8")]
    [InlineData("\"\", \"cde\", p", "[*:0]const u8")]
    [InlineData("k == 1, true", "bool")]
    public void Several_operands_of_TypeOf_meet(string operands, string type)
        => EmitZig($"var i: i16 = 1; var s: i8 = 1; var o: ?u8 = 1; const p: [*:0]const u8 = \"q\"; _ = .{{ &i, &s, &o, p }}; if (@TypeOf({operands}) == {type}) {{ k = 41; }} else {{ k = 42; }}")
            .ShouldNotContain("k = 42;");

    [Theory]
    [InlineData("k, s", "'u8' and 'i8'")]
    [InlineData("k, true", "'u8' and 'bool'")]
    [InlineData("\"ab\", k", "'*const [2:0]u8' and 'u8'")]
    public void Operands_of_TypeOf_that_do_not_meet_are_refused(string operands, string types)
        => Should.Throw<CompileException>(() => EmitZig($"var s: i8 = 1; _ = &s; const T = @TypeOf({operands}); _ = T;")).Message.ShouldContain($"incompatible types: {types}");

    [Fact]
    public void Pointers_to_arrays_of_two_lengths_meet_at_a_slice()
        => EmitZig("const a = if (k == 1) &[_]i32{ 1, 2, 3 } else &[_]i32{ 4, 5 }; _ = a;")
            .ShouldMatch(@"ConstSlice<int> a = \(k == 1 \? new ConstSlice<int>\(\w+, 3UL\) : new ConstSlice<int>\(\w+, 2UL\)\);");

    [Fact]
    public void Tuples_meet_element_by_element()
        => EmitZig("const t = if (k == 1) .{ \"abc\", k } else .{ \"vwxyz\", k }; _ = t;")
            .ShouldContain($"System.ValueTuple<ConstSlice<byte>, byte> t = (k == 1 ? new System.ValueTuple<ConstSlice<byte>, byte>({Short}, k) : new System.ValueTuple<ConstSlice<byte>, byte>({Long}, k));");

    [Fact]
    public void A_tuple_from_a_call_that_would_have_to_change_is_refused()
        => Should.Throw<IrUnsupportedException>(() => EmitZig("const t = if (k == 1) .{ \"vwxyz\", k } else f(); _ = t;", "fn f() struct { *const [3:0]u8, u8 } { return .{ \"abc\", 1 }; }"))
            .Message.ShouldContain("bind it to a `const` first");

    [Theory]
    [InlineData("comptime \"abc\"")]
    [InlineData("comptime (\"ab\" ++ \"c\")")]
    [InlineData("comptime blk: { break :blk \"abc\"; }")]
    public void A_string_behind_comptime_is_the_literal(string text)
    {
        var cs = EmitZig($"const a = {text}; std.debug.print(\"{{d}}\", .{{a.len}});");
        cs.ShouldMatch(@"byte\* a = Libc\.L\(""(abc|\\x61\\x62\\x63)\\0""u8\);");
        cs.ShouldContain(".Arg(3UL)");
        cs.ShouldNotContain("stackalloc");
    }

    [Theory]
    [InlineData("var h = \"abc\"; h = \"xyz\";", """h = Libc.L("xyz\0"u8);""")]
    [InlineData("var h = \"abc\"; h = if (k == 1) \"xyz\" else \"uvw\";", """h = (k == 1 ? Libc.L("xyz\0"u8) : Libc.L("uvw\0"u8));""")]
    public void A_store_into_a_var_that_holds_a_literal_moves_the_pointer(string main, string expected)
    {
        var cs = EmitZig(main + " _ = &h;");
        cs.ShouldContain(expected);
        cs.ShouldNotContain("CopyForwards");
    }

    [Theory]
    [InlineData("var h = \"abc\"; h = \"vwxyz\";", "*const [5:0]u8")]
    [InlineData("var h = \"abc\"; const s: []const u8 = \"xyz\"; h = s;", "[]const u8")]
    public void A_var_that_holds_a_literal_takes_none_of_another_length_and_no_slice(string main, string found)
        => Should.Throw<CompileException>(() => EmitZig(main + " _ = &h;")).Message.ShouldContain($"expected type '*const [3:0]u8', found '{found}'");

    [Theory]
    [InlineData("if (k == 1) \"abc\" else \"vwxyz\"", """.Arg((k == 1 ? Libc.L("abc\0"u8) : Libc.L("vwxyz\0"u8)))""")]
    [InlineData("\"a\\x00b\"", """.Arg(new ConstSlice<byte>(Libc.L("a\x00\x62\0"u8), 3UL))""")]
    [InlineData("[_]u8{ 65, k }", ", 2UL))")]
    public void A_printed_text_is_a_pointer_where_its_first_NUL_ends_it_and_a_slice_elsewhere(string text, string expected)
        => EmitZig($"std.debug.print(\"{{s}}\", .{{{text}}});").ShouldContain(expected);

    [Fact]
    public void The_wat_target_which_has_no_slices_prints_a_chosen_text()
        => Compile("std.debug.print(\"{s}\\n\", .{if (k == 1) \"abc\" else \"vwxyz\"});", "", paths => Compiler.EmitWat(paths)).ShouldContain("(module");
}
