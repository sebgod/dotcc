#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// What zig takes at a place of another type, and which type two values meet at: the answers of a real zig for every pair of the
/// types here, and its messages for what it refuses (GH #541, #542, #553, #554). That what is taken has the right value is the
/// job of <c>ZigPlacePrograms</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigCoercionTests
{
    private const string Decls = """
        const E = enum { a, b };
        const S = struct { v: u8, arr: [3]u8 = .{ 1, 2, 3 }, items: []u8 = &.{}, name: []const u8 = "n",
            fn data(self: *const S) []const u8 { return &self.arr; }
            fn all(self: *S) []u8 { return &self.arr; }
        };
        const U = union(E) { a: u8, b };
        const Pair = struct { u8, u8 };
        const table = [_]u8{ 4, 5, 6 };
        var store = [_]u8{ 7, 8, 9 };
        fn put(s: []u8) void { s[0] = 1; }
        fn set(s: *S) void { s.v = 1; }
        fn get(s: *const S) u8 { return s.v; }

        """;

    private static readonly string[] Types =
    [
        "bool", "u8", "i8", "u16", "f32", "E", "S", "U", "[]u8", "[]const u8", "[:0]const u8", "[2]u8", "[3]u8",
        "*[2]u8", "*const [2]u8", "*u8", "*const u8", "*anyopaque", "?u8", "anyerror", "anyerror!u8", "Pair",
    ];

    /// <summary>What zig takes at a place, besides a value of its own type.</summary>
    private const string Taken = """
        u16 <- u8
        f32 <- u8 | i8 | u16
        E <- U
        []u8 <- *[2]u8
        []const u8 <- []u8 | [:0]const u8 | *[2]u8 | *const [2]u8
        [2]u8 <- Pair
        *const [2]u8 <- *[2]u8
        *const u8 <- *u8
        *anyopaque <- *u8 | *[2]u8
        ?u8 <- u8
        anyerror!u8 <- u8 | anyerror
        """;

    /// <summary>The type that two values meet at, or a <c>?</c> for one that is not among <see cref="Types"/>: with an error, the
    /// error union of the other's.</summary>
    private const string Met = """
        bool + anyerror = ?
        u8 + u16 = u16 | f32 = f32 | ?u8 = ?u8 | anyerror = anyerror!u8 | anyerror!u8 = anyerror!u8
        i8 + f32 = f32 | anyerror = ?
        u16 + f32 = f32 | anyerror = ?
        f32 + anyerror = ?
        E + anyerror = ?
        S + anyerror = ?
        U + anyerror = ?
        []u8 + []const u8 = []const u8 | [:0]const u8 = []const u8 | *[2]u8 = []u8 | *const [2]u8 = []const u8 | anyerror = ?
        []const u8 + [:0]const u8 = []const u8 | *[2]u8 = []const u8 | *const [2]u8 = []const u8 | anyerror = ?
        [:0]const u8 + *[2]u8 = []const u8 | *const [2]u8 = []const u8 | anyerror = ?
        [2]u8 + anyerror = ? | Pair = [2]u8
        [3]u8 + anyerror = ?
        *[2]u8 + *const [2]u8 = *const [2]u8 | anyerror = ?
        *const [2]u8 + anyerror = ?
        *u8 + *const u8 = *const u8 | anyerror = ?
        *const u8 + anyerror = ?
        *anyopaque + anyerror = ?
        ?u8 + anyerror = ?
        anyerror + anyerror!u8 = anyerror!u8 | Pair = ?
        """;

    /// <summary>zig refuses these because a <c>*u8</c> is one byte's pointer. dotcc has one type for it and a <c>[*]u8</c>, and takes
    /// them (GH #418).</summary>
    private static readonly HashSet<(string, string)> OnePointerOrMany =
    [
        ("*u8", "*[2]u8"), ("*const u8", "*[2]u8"), ("*const u8", "*const [2]u8"), ("*const u8", "[:0]const u8"), ("[:0]const u8", "*const u8"),
        ("*[2]u8", "*u8"), ("*[2]u8", "*const u8"), ("*const [2]u8", "*u8"), ("*const [2]u8", "*const u8"),
    ];

    /// <summary>The C# of a program with <paramref name="code"/> after the declarations, the runtime block left out.</summary>
    private static string EmitZig(string code)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigcoerce-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, Decls + code);
        try
        {
            var cs = Compiler.EmitCSharp([path]);
            return cs[..cs.IndexOf("class Libc", StringComparison.Ordinal)];
        }
        finally { File.Delete(path); }
    }

    /// <summary>The message that a program is refused with, or null when it is taken.</summary>
    private static string? Refusal(string code)
    {
        try { EmitZig(code); return null; }
        catch (CompileException refused) { return refused.Message; }
    }

    /// <summary>The rows of a table above, each cell as (left, right, what stands behind its <c>=</c>).</summary>
    private static Dictionary<(string, string), string?> Table(string text, string mark) => text.ReplaceLineEndings("\n").Split('\n')
        .Select(row => row.Split($" {mark} ", 2))
        .SelectMany(row => row[1].Split(" | ").Select(cell => cell.Split(" = ")).Select(cell => (Key: (row[0], cell[0]), Result: cell.Length > 1 ? cell[1] : null)))
        .ToDictionary(cell => cell.Key, cell => cell.Result);

    /// <summary>One function for each of <paramref name="bodies"/>, and a <c>main</c> that every one of them is reached from.</summary>
    private static string Program(params IReadOnlyList<string> bodies)
        => string.Concat(bodies.Select((body, i) => $"fn t{i}{body}\n")) + "pub fn main() void {" + string.Concat(bodies.Select((_, i) => $" _ = &t{i};")) + " }\n";

    [Fact]
    public void A_place_takes_what_zig_converts_and_refuses_everything_else()
    {
        var table = Table(Taken, "<-");
        string At(string place, string value) => $"(v: {value}) void {{ const x: {place} = v; _ = &x; }}";
        var pairs = Types.SelectMany(place => Types.Select(value => (place, value))).Where(pair => !OnePointerOrMany.Contains(pair)).ToList();
        var taken = pairs.Where(pair => pair.place == pair.value || table.ContainsKey(pair)).ToList();
        Refusal(Program(taken.Select(pair => At(pair.place, pair.value)).ToList())).ShouldBeNull();
        pairs.Except(taken).Select(pair => (pair, Message: Refusal(Program(At(pair.place, pair.value)))))
            .Where(refused => refused.Message?.StartsWith("zig: ") != true).ShouldBeEmpty();   // an error of zig's, not something unsupported
    }

    [Fact]
    public void Two_values_meet_at_the_type_that_zig_gives_them_or_are_refused()
    {
        var table = Table(Met, "+");
        string Beside(string a, string b, string? type)
            => $"(c: bool, a: {a}, b: {b}) void {{ const x = if (c) a else b; {(type is null or "?" ? "" : $"if (@TypeOf(x) != {type}) @compileError(\"another type\"); ")}_ = &x; }}";
        var pairs = Types.SelectMany((a, i) => Types.Skip(i + 1).Select(b => (a, b))).Where(pair => !OnePointerOrMany.Contains(pair)).ToList();
        var met = pairs.Where(table.ContainsKey).ToList();
        Refusal(Program(met.SelectMany(pair => new[] { Beside(pair.a, pair.b, table[pair]), Beside(pair.b, pair.a, table[pair]) }).ToList())).ShouldBeNull();
        pairs.Except(met).Select((pair, i) => (pair, Message: Refusal(Program(i % 2 == 0 ? Beside(pair.a, pair.b, null) : Beside(pair.b, pair.a, null)))))
            .Where(refused => refused.Message?.StartsWith("zig: ") != true).ShouldBeEmpty();   // an error of zig's, not something unsupported
    }

    [Theory]
    // constant data at a place that writes (GH #541)
    [InlineData("put(\"abc\");", "expected type '[]u8', found '*const [3:0]u8'")]
    [InlineData("const a: []u8 = \"abc\"; _ = a;", "expected type '[]u8', found '*const [3:0]u8'")]
    [InlineData("const a: ?[]u8 = \"abc\"; _ = a;", "expected type '?[]u8', found '*const [3:0]u8'")]
    [InlineData("const x = [_]u8{ 1, 2 }; const a: []u8 = &x; _ = a;", "expected type '[]u8', found '*const [2]u8'")]
    [InlineData("const x = [_]u8{ 1, 2 }; put(x[0..1]);", "expected type '[]u8', found '[]const u8'")]
    [InlineData("const s: []const u8 = \"abc\"; const a: []u8 = s; _ = a;", "expected type '[]u8', found '[]const u8'")]
    [InlineData("put(&table);", "expected type '[]u8', found '*const [3]u8'")]
    [InlineData("const m: [*]u8 = &table; _ = m;", "found '*const [3]u8'")]
    [InlineData("var s = S{ .v = 1 }; s.items = &table;", "expected type '[]u8', found '*const [3]u8'")]
    [InlineData("const s = S{ .v = 1 }; set(&s);", "expected type '*S', found '*const S'")]
    [InlineData("const s = S{ .v = 1 }; put(s.all());", "expected type '*S', found '*const S'")]
    [InlineData("const s = S{ .v = 1 }; put(s.data());", "expected type '[]u8', found '[]const u8'")]
    [InlineData("const list = [_]S{.{ .v = 1 }}; for (&list) |*e| set(e);", "expected type '*S', found '*const S'")]
    [InlineData("var list = [_]S{.{ .v = 1 }}; _ = &list; for (list) |e| set(&e);", "expected type '*S', found '*const S'")]
    [InlineData("set(&.{ .v = 1 });", "expected type '*S', found '*const S'")]
    [InlineData("put(&.{ 1, 2 });", "expected type '[]u8', found '*const [2]u8'")]
    // nor is a value that a literal, a call or an operator makes where it stands, or a capture that points into a constant
    [InlineData("set(&S{ .v = k });", "expected type '*S', found '*const S'")]
    [InlineData("put(&[_]u8{ k, 2 });", "expected type '[]u8', found '*const [2]u8'")]
    [InlineData("const p: *u8 = &(k + 1); _ = p;", "expected type '*u8', found '*const u8'")]
    [InlineData("const p = &S{ .v = k }; p.v = 2;", "cannot assign to constant")]
    [InlineData("_ = (S{ .v = k }).all();", "expected type '*S', found '*const S'")]
    [InlineData("for (\"abc\") |*c| c.* = 1;", "cannot assign to constant")]
    [InlineData("const text = \"abc\"; for (text, 0..) |*c, i| { _ = i; const p: *u8 = c; _ = p; }", "expected type '*u8', found '*const u8'")]
    [InlineData("const o: ?S = if (k == 1) .{ .v = 1 } else null; if (o) |*s| set(s);", "expected type '*S', found '*const S'")]
    [InlineData("const u: U = if (k == 1) .{ .a = 1 } else .b; switch (u) { .a => |*v| v.* = 2, .b => {} }", "cannot assign to constant")]
    [InlineData("const f = struct { fn u(n: u8) U { return .{ .a = n }; } }.u; switch (f(k)) { .a => |*v| v.* = 2, .b => {} }", "cannot assign to constant")]
    [InlineData("const p: *[2]u8 = &.{ 1, 2 }; _ = p;", "expected type '*[2]u8', found '*const [2]u8'")]
    [InlineData("var a: u8 = 1; const p: *const u8 = &a; const q: *u8 = p; _ = q;", "expected type '*u8', found '*const u8'")]
    // an array of another length (GH #542)
    [InlineData("var x = [_]u8{ 1, 2 }; const y = [_]u8{ 1, 2, 3 }; x = y;", "expected type '[2]u8', found '[3]u8'")]
    [InlineData("const x = [_]u8{ 1, 2 }; const y = [_]u8{ 1, 2, 3 }; const a = if (k == 1) x else y; _ = a;", "incompatible types: '[2]u8' and '[3]u8'")]
    [InlineData("const a = blk: { if (k == 1) break :blk [_]u8{ 1, 2 }; break :blk [_]u8{ 1, 2, 3 }; }; _ = a;", "incompatible types: '[2]u8' and '[3]u8'")]
    [InlineData("const a: *const [2]u8 = store[0..3]; _ = a;", "expected type '*const [2]u8'")]
    // values that do not go together (GH #554)
    [InlineData("const v = if (k == 1) k else (k == 2); _ = v;", "incompatible types: 'u8' and 'bool'")]
    [InlineData("const v = switch (k) { 1 => k, else => @as(i8, @intCast(k)) }; _ = v;", "incompatible types: 'u8' and 'i8'")]
    [InlineData("const v = if (k == 1) S{ .v = 1 } else k; _ = v;", "incompatible types: 'S' and 'u8'")]
    [InlineData("const v = @as(?u8, null) orelse (k == 2); _ = v;", "incompatible types: 'u8' and 'bool'")]
    [InlineData("const v = @as(anyerror!u8, k) catch S{ .v = 1 }; _ = v;", "incompatible types: 'u8' and 'S'")]
    [InlineData("const v = if (k == 1) k else 1.5; _ = v;", "incompatible types: 'u8' and 'comptime_float'")]
    // numbers, null and what is no value
    [InlineData("const v: bool = 5; _ = v;", "expected type 'bool', found 'comptime_int'")]
    [InlineData("const v: u8 = 1.5; _ = v;", "fractional component prevents float value '1.5' from coercion to type 'u8'")]
    [InlineData("const v: u8 = 300.0; _ = v;", "float value '300' cannot be stored in integer type 'u8'")]
    [InlineData("const v: i128 = 2e38; _ = v;", "' cannot be stored in integer type 'i128'")]
    [InlineData("const v: f32 = 16777217; _ = v;", "type 'f32' cannot represent integer value '16777217'")]
    [InlineData("const v: f32 = @as(u32, k) * 7; _ = v;", "expected type 'f32', found 'u32'")]
    [InlineData("const v: u8 = null; _ = v;", "expected type 'u8', found '@TypeOf(null)'")]
    [InlineData("const v: u8 = .{ 1, 2 }; _ = v;", "expected type 'u8', found 'struct { i32, i32 }'")]
    [InlineData("const f = struct { fn g() u8 { return {}; } }.g; _ = &f;", "expected type 'u8', found 'void'")]
    // an i32, an i64 or a float that an operator, a builtin or a name without a type hands on
    [InlineData("const n = @as(i32, k) * 300; const v: u8 = n; _ = v;", "expected type 'u8', found 'i32'")]
    [InlineData("const n: i32 = k; const v: u8 = -n; _ = v;", "expected type 'u8', found 'i32'")]
    [InlineData("const n: i64 = k; const v: i32 = (n +| 1) >> 1; _ = v;", "expected type 'i32', found 'i64'")]
    [InlineData("const n: i32 = k; const v: i16 = @divTrunc(n, 2); _ = v;", "expected type 'i16', found 'i32'")]
    [InlineData("const d: f64 = k; const v: f32 = d * 0.1; _ = v;", "expected type 'f32', found 'f64'")]
    [InlineData("const v: u8 = k + 0.5; _ = v;", "expected type 'u8', found 'f64'")]   // zig: incompatible types
    // a tag at its union (GH #508)
    [InlineData("const u: U = E.a; _ = u;", "coercion from enum 'E' to union 'U' must initialize 'u8' field 'a'")]
    [InlineData("var t: E = .b; _ = &t; const u: U = t; _ = u;", "runtime coercion from enum 'E' to union 'U' which has non-void fields")]
    public void What_zig_refuses_is_refused_with_its_message(string main, string message)
        => Should.Throw<CompileException>(() => EmitZig($"pub fn main() void {{ var k: u8 = 1; _ = &k;\n{main}\n}}\n")).Message.ShouldContain(message);

    [Theory]
    // the arms of a value at a place have its type, not the first one's
    [InlineData("const x: u32 = if (k == 1) k else 70000; _ = x;", "uint x = (k == 1 ? (uint)(k) : (uint)(70000));")]
    [InlineData("const x: u16 = if (k == 1) k else @as(u16, k) * 300; _ = x;", "(k == 1 ? (ushort)(k) : ")]
    // a slice with a sentinel, or of a known length, as a pointer (GH #553)
    [InlineData("const s: [:0]const u8 = \"abc\"; const p: [*:0]const u8 = s; _ = p;", "byte* p = s.Ptr;")]
    [InlineData("const p: [*]u8 = store[0..2]; _ = p;", "byte* p = new Slice<byte>(store + 0, (ulong)(2 - 0)).Ptr;")]
    [InlineData("const h: [2]u8 = store[1..3].*; _ = h;", "ZigMem.CopyForwards<byte>(new Slice<byte>(h, 2UL)")]
    // what a slice leads to may become constant inside an error union
    [InlineData("const r: anyerror![]const u8 = @as(anyerror![]u8, &store); _ = r;", "ErrUnion.Const(")]
    [InlineData("const u: U = E.b; _ = u;", "U u = new U { __tag = E.b };")]
    [InlineData("const o: ?E = @as(U, .b); _ = o;", ".__tag;")]
    [InlineData("const p: Pair = .{ k, 2 }; const a: [2]u8 = p; _ = a;", "stackalloc byte[]{ p.Item1, p.Item2 }")]
    public void What_zig_takes_becomes_what_the_place_holds(string main, string expected)
        => EmitZig($"pub fn main() void {{ var k: u8 = 1; _ = &k;\n{main}\n}}\n").ShouldContain(expected);

    [Theory]
    [InlineData("const none: []u8 = &.{}; const empty: []u8 = \"\"; put(none); put(empty);")]
    [InlineData("var a = [_]u8{ 1, 2 }; put(&a); put(a[1..]); const p = &a; put(p); const s: []u8 = &a; put(s[0..1]);")]
    [InlineData("var s = S{ .v = 1 }; const p: *const S = &s; put(p.items); put(s.all()); _ = p.data(); _ = get(&.{ .v = 2 });")]
    [InlineData("var list = [_]S{.{ .v = 1 }}; for (&list) |*e| set(e); var o: ?S = .{ .v = 1 }; if (o) |*e| set(e);")]
    [InlineData("const p = &S{ .v = k }; _ = p.v + get(p) + (S{ .v = k }).data()[0]; const s: []const u8 = &[_]u8{ k, 2 }; _ = s; for (\"abc\") |*c| { const q: *const u8 = c; _ = q; }")]
    [InlineData("var u: U = .{ .a = k }; const p = &u; switch (p.*) { .a => |*v| v.* = 2, .b => {} } switch (u) { .a => |*v| v.* = 3, .b => {} }")]
    [InlineData("const T = struct { x: u8, fn f(s: anyerror!@This()) u8 { return (s catch return 0).x; } fn o(s: ?@This()) u8 { return s.?.x; } }; const t: T = .{ .x = k }; _ = t.f() + t.o();")]
    [InlineData("switch (k > 2) { true => put(&store), false => {} } const b = switch (k > 2) { true => k, false => 5 }; _ = b;")]
    [InlineData("var p: [*]u8 = &store; p += 1; p += k; p[0] = 2;")]
    [InlineData("const a = k == 1; const b: bool = a & (k < 3) | ~a; var c = b; c ^= a; const d: ?bool = a ^ b; _ = d;")]
    [InlineData("const n = @as(i32, k); const a: i32 = -n; const b: i64 = n +| 1; const c: i32 = @min(n, 3); const d: u2 = @min(k, 3); const e: i128 = ~n; _ = .{ a, b, c, d, e };")]
    [InlineData("inline for (@typeInfo(S).@\"struct\".field_names) |f| { const n: [:0]const u8 = f; _ = n; }")]   // zig 0.16 has other names there
    public void What_is_valid_stays_valid(string main)
        => Refusal($"pub fn main() void {{ var k: u8 = 1; _ = &k;\n{main}\n}}\n").ShouldBeNull();
}
