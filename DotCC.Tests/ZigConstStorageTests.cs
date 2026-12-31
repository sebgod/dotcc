#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Where a zig compile-time constant lives when something takes its address (GH #163). zig keeps it in static memory;
/// dotcc had put it on the reading function's frame, so <c>return &amp;.{ 1, 2, 3 };</c> handed out dead stack memory and
/// <c>&amp;builtin.cpu</c> a dangling pointer. End to end in the <c>const_literals_outlive_the_frame</c>,
/// <c>const_locals_outlive_the_frame</c> and <c>module_const_address</c> zig-oracle programs, and the real-std
/// <c>builtincpuvalue</c> differential.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigConstStorageTests
{
    private static string EmitZig(string body) => EmitZigWithSibling(body, null, "");

    /// <summary>The C# emitted for <paramref name="main"/>, next to an optional module it imports.</summary>
    private static string EmitZigWithSibling(string main, string? siblingName, string sibling)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dotcc-zigcs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "main.zig");
            File.WriteAllText(path, main);
            if (siblingName is not null) { File.WriteAllText(Path.Combine(dir, siblingName), sibling); }
            return Compiler.EmitCSharp(new[] { path });
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void The_address_of_a_comptime_known_literal_is_a_static()
    {
        var cs = EmitZig("""
            const P = struct { x: u8, y: u8 = 4 };
            fn list() []const u8 { return &.{ 1, 2, 3 }; }
            fn typed() []const u8 { return &[_]u8{ 4, 5 }; }
            fn array() *const [2]u8 { return &.{ 6, 7 }; }
            fn one() *const P { return &P{ .x = 8 }; }
            pub fn main() u8 { return list()[2] + typed()[1] + array()[0] + one().x; }
            """);
        cs.ShouldNotContain("stackalloc byte[]{");
        cs.ShouldContain("return new ConstSlice<byte>(root__anon0, 3UL);");
        cs.ShouldContain("return new ConstSlice<byte>(root__anon1, 2UL);");
        cs.ShouldContain("return root__anon2;");
        cs.ShouldContain("return (P*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref root__anon3);");
        cs.ShouldContain("(new byte[]{ 1, 2, 3 });");
    }

    [Fact]
    public void A_literal_with_a_runtime_element_stays_on_the_frame()
    {
        var cs = EmitZig("""
            fn first(xs: []const u8) u8 { return xs[0]; }
            fn wrap(x: u8) u8 { return first(&.{ x, 2 }); }
            pub fn main() u8 { return wrap(42); }
            """);
        cs.ShouldContain("stackalloc byte[]{ x, 2 }");
        cs.ShouldNotContain("root__anon");
    }

    [Theory]
    [InlineData("?[]const u8", "return new ConstSlice<byte>(root__anon0, 2UL);")]
    [InlineData("anyerror![]const u8", "return ErrUnion<ConstSlice<byte>>.Ok(new ConstSlice<byte>(root__anon0, 2UL));")]
    [InlineData("?*const [2]u8", "return root__anon0;")]
    public void An_anonymous_list_address_is_result_located_through_a_wrapper(string result, string emitted)
    {
        var cs = EmitZig($$"""
            fn make() {{result}} { return &.{ 4, 5 }; }
            pub fn main() u8 { _ = make() {{(result.StartsWith("anyerror", StringComparison.Ordinal) ? "catch return 1" : "orelse return 1")}}; return 0; }
            """);
        cs.ShouldContain(emitted);
    }

    [Fact]
    public void A_const_local_whose_address_is_taken_is_read_from_a_static()
    {
        var cs = EmitZig("""
            fn number() *const u32 { const x: u32 = 5; return &x; }
            fn tail() []const u8 { const digits = [_]u8{ 7, 8, 9 }; return digits[1..]; }
            fn count(n: u32) *const u32 { const twice = n * 2; return if (twice == 0) &twice else number(); }
            pub fn main() u8 { return tail()[0] + @as(u8, @intCast(number().* + count(1).*)); }
            """);
        cs.ShouldContain("return (uint*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref root__anon0);");
        cs.ShouldContain("new ConstSlice<byte>(root__anon1 + 1,");
        cs.ShouldContain("&twice");   // not comptime-known: the frame's own variable, as in zig
    }

    [Fact]
    public void A_module_const_has_one_static_every_address_of_it_shares()
    {
        const string Lib = """
            pub const Opt = struct { items: []const u8, n: u8 = 0 };
            pub const rich: Opt = .{ .items = &.{ 1, 2, 3 }, .n = 9 };
            pub const Pair = struct { a: *const Opt, sum: u8 };
            fn total(xs: []const u8) u8 { var t: u8 = 0; for (xs) |x| t += x; return t; }
            pub const pair: Pair = .{ .a = &rich, .sum = total(&.{ 4, 5 }) };
            pub const ns = struct { pub const deep: Opt = .{ .items = "xy" }; };
            pub const unread: Pair = .{ .a = &rich, .sum = total(&.{ 200, 1 }) };
            """;
        var cs = EmitZigWithSibling("""
            const lib = @import("lib.zig");
            fn addr() *const lib.Opt { return &lib.rich; }
            fn deep() *const lib.Opt { return &lib.ns.deep; }
            pub fn main() u8 { return addr().n + lib.pair.sum + @as(u8, @intCast(deep().items.len)); }
            """, "lib.zig", Lib);
        cs.ShouldContain("return (lib__Opt*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref lib__rich);");
        cs.ShouldContain("__o->a = (lib__Opt*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref lib__rich);");
        cs.ShouldContain("lib__pair.sum");           // a computed const is evaluated once, not at each read
        cs.ShouldContain("ref lib__ns__deep__static");
        cs.ShouldNotContain("lib__unread");          // and only a const the program reads is emitted
        cs.ShouldNotContain("new byte[]{ 200, 1 }");
    }

    [Fact]
    public void Constant_statics_initialize_before_a_global_whose_initializer_reads_one()
    {
        var cs = EmitZig("""
            const T = struct { xs: []const u8, next: ?*const T = null };
            fn total(t: *const T) u8 { return t.xs[0] + if (t.next) |n| total(n) else 0; }
            fn compute() u8 { return total(&.{ .xs = &.{40}, .next = &.{ .xs = &.{2} } }); }
            var answer: u8 = compute();
            pub fn main() u8 { return answer; }
            """);
        cs.IndexOf("byte answer = compute()", StringComparison.Ordinal)
            .ShouldBeGreaterThan(cs.LastIndexOf("__filled = root__anon", StringComparison.Ordinal));
    }

    [Fact]
    public void A_computed_const_still_folds_after_a_read_that_ran_no_calls()
    {
        // std.crypto's Sha2 round: the switch's subject is tried without running calls, which `cpu`'s initializer needs,
        // and that miss had been remembered for good, so the `comptime` guard no longer folded and its dead arm was lowered.
        var cs = EmitZigWithSibling("""
            const lib = @import("lib.zig");
            pub fn main() u8 { return lib.Round(1).go(41); }
            """, "lib.zig", """
            const Arch = enum { one, two };
            const Cpu = struct {
                arch: Arch,
                bits: u8,
                fn has(c: Cpu, bit: u8) bool { return c.bits & bit != 0; }
            };
            fn features() u8 { return 2; }
            const cpu: Cpu = .{ .arch = .one, .bits = features() };
            pub fn Round(comptime n: u8) type {
                return struct {
                    pub fn go(x: u8) u8 {
                        switch (cpu.arch) {
                            .one => if (comptime cpu.has(1)) { @compileError("the dead arm"); },
                            else => {},
                        }
                        return x + n;
                    }
                };
            }
            """);
        cs.ShouldContain("return (byte)(x + 1);");
    }

    private const string ListRoot = """
        extern fn other() u8;
        fn list() []const u8 { return &.{ 1, 2, 3 }; }
        pub fn main() u8 { return list()[2] + other(); }
        """;

    private const string OtherRoot = """
        fn list2() []const u8 { return &.{ 30, 39 }; }
        export fn other() u8 { return list2()[1]; }
        """;

    /// <summary>Run <paramref name="body"/> over two root units on disk, each holding a literal of its own.</summary>
    private static void WithTwoRoots(Action<string, string> body)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dotcc-zigcs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var (a, b) = (Path.Combine(dir, "a.zig"), Path.Combine(dir, "b.zig"));
            File.WriteAllText(a, ListRoot);
            File.WriteAllText(b, OtherRoot);
            body(a, b);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Two_root_units_number_their_literals_together()
        => WithTwoRoots((a, b) =>
        {
            var cs = Compiler.EmitCSharp(new[] { a, b });
            cs.ShouldContain("return new ConstSlice<byte>(root__anon0, 3UL);");
            cs.ShouldContain("return new ConstSlice<byte>(b__root__anon1, 2UL);");
        });

    [Fact]
    public void An_object_qualifies_the_statics_of_its_constants()
        => WithTwoRoots((a, b) =>
        {
            // Linked together, both had defined `root__anon0`: a "multiple definition" error.
            foreach (var path in new[] { a, b })
            {
                var fragment = Compiler.EmitObject(path);
                fragment.ShouldContain($"root__anon0__{Path.GetFileNameWithoutExtension(path)}_");
                fragment.ShouldNotContain("(root__anon0, ");
            }
        });

    [Fact]
    public void Pointers_a_comptime_block_hands_out_into_one_array_share_its_static()
    {
        // GH #151: each had been given a copy of the array.
        var cs = EmitZig("""
            const Views = struct { all: []const u16, tail: []const u16, ptr: *const [3]u16 };
            const views: Views = blk: {
                var t: [3]u16 = undefined;
                for (&t, 0..) |*e, i| e.* = @intCast(i + 4);
                const done = t;
                break :blk .{ .all = &done, .tail = done[1..], .ptr = &done };
            };
            pub fn main() u8 { return @intCast(views.all[0] + views.tail[0] + views.ptr[2]); }
            """);
        cs.ShouldContain("__o->all = new ConstSlice<ushort>(comptime__anon0, 3UL);");
        cs.ShouldContain("__o->tail = new ConstSlice<ushort>(comptime__anon0 + 1L, 2UL);");
        cs.ShouldContain("__o->ptr = comptime__anon0;");
        cs.ShouldNotContain("comptime__anon1");
    }

    [Fact]
    public void Comptime_data_points_at_the_global_of_the_const_it_was_taken_from()
    {
        // A row of a nested array is as many elements on as a row holds.
        var cs = EmitZig("""
            const xs = [_]u16{ 4, 5, 6 };
            const grid = [2][2]u8{ .{ 1, 2 }, .{ 3, 4 } };
            const T = struct { a: []const u16, row: *const [2]u8 };
            const t: T = blk: {
                const n = 1;
                break :blk .{ .a = xs[n..], .row = &grid[n] };
            };
            pub fn main() u8 { return @intCast(t.a[0] + t.row[1]); }
            """);
        cs.ShouldContain("(xs + 1L, 2UL);");
        cs.ShouldContain("__o->row = grid + 1L * 2;");
        cs.ShouldNotContain("comptime__anon");
    }

    [Fact]
    public void A_pointer_to_part_of_a_constant_points_into_its_static()
    {
        // The local's element pointer had dangled, and the container's went into a copy.
        var cs = EmitZig("""
            const Pair = struct { x: u8, y: u8 };
            const K = struct {
                const tab = [_]u8{ 11, 22, 33 };
                const cfg: Pair = .{ .x = 4, .y = 5 };
            };
            fn element() *const u8 { return &K.tab[1]; }
            fn view() []const u8 { return K.tab[2..]; }
            fn field() *const u8 { return &K.cfg.y; }
            fn local() *const u8 {
                const a = [_]u8{ 1, 2, 3 };
                return &a[2];
            }
            pub fn main() u8 { return element().* + view()[0] + field().* + local().*; }
            """);
        cs.ShouldContain("return &K__tab__static[1];");
        cs.ShouldMatch(@"return new (Const)?Slice<byte>\(K__tab__static \+ 2, ");
        cs.ShouldContain("ref K__cfg__static.y);");
        cs.ShouldContain("return &root__anon0[2];");
    }

    [Fact]
    public void A_struct_stored_at_comptime_is_a_copy()
        => EmitZig("""
            const S = struct { n: u8 };
            const r = blk: {
                var s = S{ .n = 1 };
                const t = s;
                s.n = 5;
                break :blk t.n * 10 + s.n;
            };
            pub fn main() u8 { return r; }
            """).ShouldContain("r = 15;");

    [Fact]
    public void A_store_through_a_module_const_is_rejected()
        => Should.Throw<CompileException>(() => EmitZigWithSibling("""
            const lib = @import("lib.zig");
            pub fn main() u8 { lib.box.n = 1; return 0; }
            """, "lib.zig", """
            fn three() u8 { return 3; }
            pub const Box = struct { v: []const u8, n: u8 };
            pub const box: Box = .{ .v = &.{ 1, 2 }, .n = three() };
            """)).Message.ShouldContain("cannot assign to constant");

    [Fact]
    public void A_constant_struct_that_holds_an_array_is_static_when_its_address_is_taken()
    {
        // GH #374: the array was filled by statements after the literal, so the local no longer looked constant and the
        // pointer into it dangled. Constants it reads by value, a local and a root table here, are followed to their values.
        var cs = EmitZig("""
            const table = [3]u8{ 21, 22, 23 };
            const S = struct { x: u8, k: [3]u8, m: [2]u8 = .{ 1, 2 } };
            fn field() *const u8 {
                const n: u8 = 5;
                const s = S{ .x = n, .k = table };
                return &s.k[1];
            }
            pub fn main() u8 { return field().*; }
            """);
        cs.ShouldContain("ref root__anon0.k[0]))[1];");
        cs.ShouldContain("__o->x = 5;");
        cs.ShouldContain("CopyBlockUnaligned(__o->k, Libc.L(\"\\x15\\x16\\x17\"u8), 3 * (uint)sizeof(byte));");
    }

    [Fact]
    public void A_struct_literal_with_an_array_field_is_one_expression()
    {
        // GH #374: as the C front end writes one, through the struct's init helper; an array that lives somewhere is copied.
        var cs = EmitZig("""
            const S = struct { x: u8, k: [2]u8, r: [2]u8 };
            fn f(n: u8, r: [2]u8) S { return .{ .x = n, .k = .{ n, n + 1 }, .r = r }; }
            pub fn main() u8 { return f(1, .{ 2, 3 }).k[1]; }
            """);
        cs.ShouldContain("S.__dotcc_init(new S { x = n }, k: [n, (byte)(n + 1)], r: new System.ReadOnlySpan<byte>(r, 2))");
        cs.ShouldNotContain("__anf");
    }

    [Fact]
    public void A_struct_with_a_runtime_field_stays_on_the_frame()
        => EmitZig("""
            const S = struct { x: u8, k: [2]u8 };
            fn f(n: u8) u8 {
                const s = S{ .x = n, .k = .{ 1, 2 } };
                const p = &s;
                return p.x;
            }
            pub fn main() u8 { return f(1); }
            """).ShouldNotContain("root__anon");
}
