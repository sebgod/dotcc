#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Pins for the shapes std's small helpers needed (road-to-zig-std, tasks #57 to #59): <c>@TypeOf(a, b, c)</c> as the
/// operands' peer type (std.math.clamp), an empty array literal and <c>allocator.dupe</c> in a value <c>if</c> at a
/// <c>![]u8</c> return (std.mem.join), a local <c>const M = switch (T) { f16, f32, f64 => u64, … }</c> and
/// <c>T == f16 or T == f32</c> over zig floats dotcc does not lower, a value <c>if</c> / <c>switch</c> as a named
/// field's value, <c>&amp;.{ i.base + 'a' }</c> as a comptime string, <c>inline for</c> over a comptime string, and a
/// value <c>if (c) return x else y</c> (std.fmt.parse_float). End to end in the <c>std_helper_shapes</c> zig-oracle
/// program and the real-std helpers differential.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigStdHelperShapesTests
{
    [Fact]
    public void A_tagged_enum_with_methods_is_an_arm_of_a_type_choosing_if()
    {
        // GH #282 (std.Io.File's Permissions): the chosen arm reifies as an enum on its tag type, its const registers and
        // its methods lower as a named enum's would.
        var cs = EmitZig("""
            const small = true;
            const P = if (small) enum(u8) {
                b = 2,
                c = 5,
                _,
                pub const default: @This() = .c;
                pub fn code(p: @This()) u8 {
                    return @intFromEnum(p);
                }
            } else enum(u16) {
                d = 0,
            };
            pub fn main() u8 {
                const p: P = .b;
                return p.code() + P.default.code();
            }
            """);
        cs.ShouldContain("enum __AnonEnum0 : byte");
        cs.ShouldContain("__AnonEnum0_code(p) + __AnonEnum0_code(__AnonEnum0.c)");
    }

    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zighelp-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    private const string Program = """
        const std = @import("std");

        fn clampLike(val: anytype, lower: anytype, upper: anytype) @TypeOf(val, lower, upper) {
            return @max(lower, @min(val, upper));
        }

        fn mantissaSize(comptime T: type) usize {
            const M = switch (T) {
                f16, f32, f64 => u64,
                f80, f128 => u128,
                else => unreachable,
            };
            if (T == f16 or T == f32 or T == f64) {
                return @sizeOf(M);
            }
            return 1;
        }

        const Info = struct { base: u8, max: u8 };

        fn info(comptime T: type) Info {
            return .{ .base = switch (T) {
                u64 => 10,
                else => 16,
            }, .max = if (T == u64) 19 else 38 };
        }

        fn hasAny(s: []const u8, comptime cs: []const u8) bool {
            for (s) |c| {
                inline for (cs) |d| if (c == d) return true;
            }
            return false;
        }

        fn hasSep(s: []const u8, comptime i: Info) bool {
            return hasAny(s, &.{i.base + 'a'});
        }

        fn firstOrNull(s: []const u8) ?u8 {
            return if (s.len > 0) return s[0] else null;
        }

        fn dupeOrEmpty(a: std.mem.Allocator, z: bool) ![]u8 {
            return if (z) try a.dupe(u8, &[1]u8{7}) else &[0]u8{};
        }

        pub fn main() !u8 {
            const a = std.heap.page_allocator;
            const d = try dupeOrEmpty(a, true);
            defer a.free(d);
            const e = try dupeOrEmpty(a, false);
            const none = [_]u8{};
            const i = comptime info(u64);
            const c: u16 = clampLike(@as(u16, 300), 1, 250);
            var total: usize = c - 200;
            total += mantissaSize(f64) + i.base + i.max + d[0] + e.len + none.len;
            total += @intFromBool(hasSep("xk", i)) + @intFromBool(hasSep("xy", i));
            total += (firstOrNull("A") orelse 0) - 'A' + 1;
            return @intCast(total);
        }
        """;

    [Fact]
    public void TypeOf_over_several_operands_is_their_peer_type()
    {
        var cs = EmitZig(Program);
        cs.ShouldContain("internal static ushort clampLike__u16_ci1_ci250(ushort val)");
    }

    [Fact]
    public void A_type_switch_and_type_comparisons_pass_over_floats_dotcc_does_not_lower()
    {
        var cs = EmitZig(Program);
        cs.ShouldMatch(@"ulong mantissaSize__f64\(\)\s*\{\s*\{\s*return \(\(ulong\)\(sizeof\(ulong\)\)\);");
    }

    [Fact]
    public void A_named_field_value_may_be_a_value_switch_or_if()
    {
        var cs = EmitZig(Program);
        cs.ShouldContain("return new Info { @base = 10, max = 19 };");
    }

    [Fact]
    public void An_anonymous_list_of_comptime_bytes_is_a_comptime_string_an_inline_for_unrolls()
    {
        var cs = EmitZig(Program);
        cs.ShouldContain("byte d = 107;");   // `i.base + 'a'` = 10 + 97
    }

    [Fact]
    public void A_value_if_whose_then_arm_returns_hoists_the_return()
    {
        var cs = EmitZig(Program);
        cs.ShouldMatch(@"byte\? firstOrNull\(ConstSlice<byte> s\)\s*\{\s*if \(s\.Len > \(ulong\)\(0\)\)\s*return s\.Ptr\[0\];\s*return null;");
    }

    [Fact]
    public void Dupe_and_an_empty_array_at_an_error_union_slice_return()
    {
        var cs = EmitZig(Program);
        cs.ShouldContain("return (Cond.B(z) ? ErrUnion<Slice<byte>>.Ok(ErrUnion.Try(ZigAlloc.Dupe<byte>(a, new ConstSlice<byte>(root__anon0, 1UL), 1))) : ErrUnion<Slice<byte>>.Ok(new Slice<byte>(null, 0UL)));");
    }

    [Fact]
    public void An_empty_inferred_array_literal_is_a_zero_length_array()
    {
        var cs = EmitZig(Program);
        cs.ShouldContain("stackalloc byte[]{  };");
    }

    private const string CompoundProgram = """
        fn firstOrNull(s: []const u8) ?u8 {
            if (s.len == 0) return null;
            return s[0];
        }

        pub fn main() u8 {
            var total: u8 = 1;
            total += if (firstOrNull("")) |_| 100 else 2;
            total *= if (firstOrNull("B")) |_| 2 else 3;
            return total;
        }
        """;

    [Fact]
    public void A_compound_assignment_hoists_a_captured_value_if()
    {
        var cs = EmitZig(CompoundProgram);
        cs.ShouldContain("total += __ifcap1;");
        cs.ShouldContain("total *= __ifcap3;");
    }

    [Fact]
    public void A_compound_assignment_reaches_and_reads_its_target_before_its_value()
    {
        // The index is evaluated and the old value read, then the value runs (GH #628). zig returns 120.
        string.Join(' ', EmitZig("""
            fn firstOrNull(s: []const u8) ?u8 {
                if (s.len == 0) return null;
                return s[0];
            }
            var calls: u8 = 0;
            fn bump() u8 {
                calls += 1;
                return calls;
            }
            pub fn main() u8 {
                var buf = [_]u8{ 0, 0 };
                buf[bump() - 1] += if (firstOrNull("x")) |c| c else 0;
                return buf[0];
            }
            """).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ShouldMatch(@"byte (\w+) = \(byte\)\(bump\(\) - 1\); byte (\w+) = buf\[\1\]; byte\? \w+ = firstOrNull\(.*?\} buf\[\1\] = \(byte\)\(\2 \+ \w+\);");
    }

    private const string BiasedProgram = """
        fn assert(ok: bool) void {
            if (!ok) unreachable;
        }

        fn mantissaType(comptime T: type) type {
            return switch (T) {
                f16, f32, f64 => u64,
                f80, f128 => u128,
                else => unreachable,
            };
        }

        fn Biased(comptime T: type) type {
            const MantissaT = mantissaType(T);
            return struct {
                const Self = @This();
                f: MantissaT,
                e: i32,

                pub fn word(self: Self) MantissaT {
                    var w: MantissaT = self.f;
                    w |= @as(MantissaT, @intCast(self.e)) << 8;
                    return w;
                }

                pub fn scaled(self: Self, comptime k: u8) MantissaT {
                    return self.f * @as(MantissaT, k);
                }
            };
        }

        fn check(comptime T: type) bool {
            assert(T == f16 or T == f32 or T == f64);
            return @sizeOf(T) == 8;
        }

        pub fn main() u8 {
            const b = Biased(f64){ .f = 3, .e = 1 };
            const w = b.word();
            return @intCast(w % 256 + (w >> 8) + b.scaled(4) + @intFromBool(check(f64)));
        }
        """;

    [Fact]
    public void A_type_bodys_own_type_alias_reaches_its_methods_and_generic_method_instances()
    {
        var cs = EmitZig(BiasedProgram);
        cs.ShouldContain("w |= (ulong)(ulong)self.e << 8;");                  // `@as(MantissaT, …)` in a deferred method
        cs.ShouldMatch(@"ulong Biased__f64_scaled__4\(Biased__f64 self\)\s*\{\s*return self\.f \* \(ulong\)4;");   // a generic method
    }

    [Fact]
    public void A_type_comparison_folds_as_a_call_argument()
    {
        var cs = EmitZig(BiasedProgram);
        cs.ShouldContain("assert(((CBool)(false || false || true)));");
    }

    [Fact]
    public void A_switch_prong_body_may_be_a_compound_assignment()
    {
        var cs = EmitZig("""
            var hits: u32 = 0;
            pub fn main() u8 {
                var bits: u8 = 0b0001;
                for ([_]u8{ 0, 1, 2, 3, 1, 0 }) |x| {
                    switch (x) {
                        0 => hits += 1,
                        1 => hits *= 3,
                        2 => bits |= 0b1000,
                        else => hits -%= 1,
                    }
                }
                var v: u8 = 7;
                switch (bits) {
                    9 => v <<= 2,
                    else => v = 0,
                }
                return @intCast(hits + bits + v);
            }
            """);
        cs.ShouldContain("hits += (uint)(1);");
        cs.ShouldContain("hits *= (uint)(3);");
        cs.ShouldContain("bits |= (byte)(8);");
        cs.ShouldContain("v <<= 2;");
    }

    [Fact]
    public void Debug_print_s_of_a_byte_slice_passes_the_slice_itself()
    {
        var cs = EmitZig("""
            const std = @import("std");
            pub fn main() void {
                const word: []const u8 = "hello world";
                var buf = [_]u8{ 'a', 'b', 'c', 'd' };
                const mut: []u8 = buf[1..3];
                std.debug.print("[{s}] [{s}] [{s}]\n", .{ word[0..5], mut, word[6..] });
            }
            """);
        // The runtime builder's slice overload prints exactly `.len` bytes; no NUL is read.
        cs.ShouldContain(".Arg(new ConstSlice<byte>(word.Ptr + 0, (ulong)(5 - 0))).Arg(mut)");
    }

    [Fact]
    public void Float_builtins_route_to_System_Math_with_zigs_rounding()
    {
        var cs = EmitZig("""
            pub fn main() u8 {
                @setRuntimeSafety(false);
                var x: f64 = 2.5;
                var y: f32 = 6.25;
                _ = .{ &x, &y };
                const r = @round(x) + @sqrt(x * 10.0) + @abs(-x);
                const q = @sqrt(y);
                const f: u8 = @intFromFloat(r + q);
                return f;
            }
            """);
        // @round rounds half away from zero (C# Math.Round would round 2.5 to even); f32 keeps MathF.
        cs.ShouldContain("double r = ZigMath.RoundAway(x) + System.Math.Sqrt(x * 10.0) + System.Math.Abs(-x);");
        cs.ShouldContain("float q = System.MathF.Sqrt(y);");
        cs.ShouldNotContain("setRuntimeSafety");
    }

    [Fact]
    public void A_folded_if_returning_through_a_hoisted_catch_makes_the_rest_dead()
    {
        var cs = EmitZig("""
            fn powi(comptime T: type, x: T, y: T) error{Overflow}!T {
                if (y > 30) return error.Overflow;
                var acc: T = if (@typeInfo(T).int.bits < 1) unreachable else 1;
                const guard: T = if (y > 31) unreachable else 1;
                var i: T = 0;
                while (i < y) : (i += 1) acc *= x;
                return acc * guard;
            }
            fn pow(comptime T: type, x: T, y: T) T {
                if (@typeInfo(T) == .int) {
                    return powi(T, x, y) catch unreachable;
                }
                if (T != f32 and T != f64) {
                    @compileError("pow not implemented");
                }
                return x;
            }
            pub fn main() u8 {
                return @intCast(pow(u32, 3, 4));
            }
            """);
        // zig never analyses the `@compileError` after the taken prong's return (task #66), and the
        // `unreachable` arm leaves the ternary at the sink's type so the literal arm is cast. A comptime-false condition
        // (`@typeInfo(T).int.bits < 1`) keeps only the literal arm, as zig analyses no other (task #171).
        cs.ShouldContain("? throw new System.Diagnostics.UnreachableException(\"unreachable() reached\") : (uint)(1))");
        cs.ShouldContain("uint acc = 1;");
    }

    [Fact]
    public void A_struct_layout_folds_and_a_packed_struct_compares_by_its_backing_integer()
    {
        var cs = EmitZig("""
            const Flags = packed struct { lo: u4, hi: u4 };
            const Ext = extern struct { p: u32 };
            const Plain = struct { p: u32 };
            fn kind(comptime T: type) u8 {
                return switch (@typeInfo(T).@"struct".layout) {
                    .auto => 1,
                    .@"extern" => 2,
                    .@"packed" => 3,
                };
            }
            pub fn main() u8 {
                const a = Flags{ .lo = 1, .hi = 2 };
                const b = Flags{ .lo = 1, .hi = 2 };
                return kind(Plain) * 100 + kind(Ext) * 10 + kind(Flags) + @intFromBool(a == b);
            }
            """);
        // Each instance returns its folded prong (task #70); zig's packed `==` compares the backing integer.
        cs.ShouldContain("public static bool operator ==(Flags a, Flags b) => a.__bits == b.__bits;");
        cs.ShouldNotContain("operator ==(Ext a");
        cs.ShouldContain("(a == b)");
    }

    [Fact]
    public void A_while_true_with_a_continue_expression_has_no_condition()
    {
        var cs = EmitZig("""
            fn lastZero(s: []const u8) ?usize {
                var i: usize = s.len;
                while (true) : (i -= 1) {
                    if (i == 0) return null;
                    if (s[i - 1] == 0) return i - 1;
                }
            }
            pub fn main() u8 {
                return @intCast(lastZero(&[_]u8{ 1, 0, 2 }) orelse 9);
            }
            """);
        // An empty condition lets C# see the loop never falls out (Cond.B(true) is CS0161 here).
        cs.ShouldContain("for (; ; i -= (ulong)(1))");
    }

    [Fact]
    public void A_const_computed_by_a_labeled_block_is_evaluated_at_compile_time()
    {
        var cs = EmitZig("""
            const table = blk: {
                var t: [4]u32 = undefined;
                for (&t, 0..) |*e, i| {
                    e.* = @as(u32, @intCast(i)) * 5;
                }
                break :blk t;
            };
            const S = struct {
                const inner = blk: {
                    var t: [4]u32 = undefined;
                    for (&t, 0..) |*e, i| {
                        e.* = @as(u32, @intCast(i)) + 1;
                    }
                    break :blk t;
                };
                fn get(i: usize) u32 {
                    return inner[i];
                }
            };
            pub fn main() u8 {
                var i: usize = 3;
                _ = &i;
                return @truncate(table[i] + S.get(i));
            }
            """);
        // zig runs the block at compile time (task #79): the static holds the values, and no loop is emitted for it.
        cs.ShouldContain("uint* table = Libc.GlobalArrayFrom<uint>(new uint[]{ 0u, 5u, 10u, 15u });");
        cs.ShouldContain("uint* S__inner__static = Libc.GlobalArrayFrom<uint>(new uint[]{ 1u, 2u, 3u, 4u });");
    }

    [Fact]
    public void A_type_returning_generic_takes_a_comptime_struct_value()
    {
        var cs = EmitZig("""
            fn Algo(comptime W: type) type {
                return struct { poly: W, initial: W, refl: bool };
            }
            fn Crc(comptime W: type, comptime a: Algo(W)) type {
                return struct {
                    const Self = @This();
                    const table = blk: {
                        var t: [4]W = undefined;
                        for (&t, 0..) |*e, i| {
                            e.* = @as(W, @intCast(i)) * a.poly;
                        }
                        break :blk t;
                    };
                    crc: W,
                    pub fn init() Self {
                        const v = if (a.refl) a.initial + 1 else a.initial;
                        return Self{ .crc = v };
                    }
                    pub fn hash(b: []const u8) W {
                        var c = init();
                        for (b) |x| c.crc = table[x & 3] ^ (c.crc >> 1);
                        return c.crc;
                    }
                };
            }
            const C = Crc(u32, .{ .poly = 5, .initial = 7, .refl = true });
            pub fn main() u8 {
                return @truncate(C.hash("hello"));
            }
            """);
        // The struct argument keys the instance by its contents (task #71), and the members read its fields.
        cs.ShouldContain("__table__static = Libc.GlobalArrayFrom<uint>(new uint[]{ 0u, 5u, 10u, 15u });");
        cs.ShouldContain("return (byte)Crc__u32_c");
        cs.ShouldContain("_hash(new ConstSlice<byte>(");
    }

    [Fact]
    public void Bit_reverse_reverses_the_declared_width()
    {
        var cs = EmitZig("""
            pub fn main() u8 {
                var x: u8 = 0b0000_0110;
                var y: u3 = 0b011;
                _ = .{ &x, &y };
                return @bitReverse(x) + @as(u8, @bitReverse(y));
            }
            """);
        // A `u3` in its byte carrier reverses three bits, not eight.
        cs.ShouldContain("ZigMath.BitReverse(x, 8)");
        cs.ShouldContain("ZigMath.BitReverse(y, 3)");
    }

    [Fact]
    public void A_comptime_length_slice_dereference_passes_to_an_array_parameter()
    {
        var cs = EmitZig("""
            fn two(b: [2]u8) u16 {
                return @as(u16, b[0]) * 256 + b[1];
            }
            fn pair(s: []const u8) u16 {
                return two(s[0..2].*) + two(s[1..3].*);
            }
            pub fn main() u8 {
                return @truncate(pair("\x01\x02\x03"));
            }
            """);
        // std.unicode.utf8Decode's `utf8Decode2(bytes[0..2].*)` (task #72): the array parameter is its element pointer.
        cs.ShouldContain("two(s.Ptr + 0)");
    }

    [Fact]
    public void A_returned_if_or_switch_with_an_error_arm_is_the_error_union_itself()
    {
        var cs = EmitZig("""
            fn pick(x: u8) !u8 {
                return if (x < 10) x * 2 else error.TooBig;
            }
            fn kind(x: u8) !u8 {
                return switch (x) {
                    0 => 7,
                    1...5 => x + 1,
                    else => error.Bad,
                };
            }
            pub fn main() u8 {
                const a = pick(30) catch 100;
                const b = kind(9) catch 50;
                return a + b;
            }
            """);
        // Each arm is Ok or Err (task #72); wrapping the whole expression in Ok had returned the error code as a payload.
        cs.ShouldContain("? ErrUnion<byte>.Ok((byte)(x * 2)) : ErrUnion<byte>.Err(");
        cs.ShouldContain("_ => ErrUnion<byte>.Err(");
        cs.ShouldNotContain("ErrUnion<byte>.Ok((byte)((Cond.B(");
    }

    [Fact]
    public void Debug_print_braces_of_a_bool_prints_true_or_false()
    {
        var cs = EmitZig("""
            const std = @import("std");
            pub fn main() void {
                var x: u8 = 3;
                _ = &x;
                const t = x > 2;
                std.debug.print("{} {any}\n", .{ t, x < 1 });
            }
            """);
        // A local bound to a comparison is a zig `bool` (task #81), and `{}` prints it as a word.
        cs.ShouldContain("CBool t = ");
        cs.ShouldContain(""".Arg((Cond.B(t) ? Libc.L("true\0"u8) : Libc.L("false\0"u8)))""");
    }

    [Fact]
    public void A_signedness_tag_bound_to_a_const_builds_an_int_type()
    {
        var cs = EmitZig("""
            fn widen(comptime T: type, v: T) u16 {
                const signedness = @typeInfo(T).int.signedness;
                const W = @Int(signedness, 16);
                const w: W = v;
                return @bitCast(w);
            }
            pub fn main() u8 {
                return @truncate(widen(i8, -3) +% widen(u8, 200));
            }
            """);
        // std.mem.readVarInt's `const signedness = @typeInfo(ReturnType).int.signedness;` (task #76): a comptime tag.
        cs.ShouldContain("short w = v;");
        cs.ShouldContain("ushort w = v;");
    }

    [Fact]
    public void A_type_chosen_by_a_comptime_if_compares_equal_to_its_arm()
    {
        var cs = EmitZig("""
            const small = [_]u8{ 1, 2, 3 };
            const big = [_]u8{ 7, 8, 9, 10 };
            fn pick(comptime T: type) u8 {
                const DT = if (@bitSizeOf(T) <= 64) u64 else u128;
                const k: u8 = switch (DT) {
                    u64 => 1,
                    u128 => 2,
                    else => 3,
                };
                const tables = switch (DT) {
                    u64 => &small,
                    u128 => &big,
                    else => unreachable,
                };
                return @sizeOf(DT) + k + tables[1] + @as(u8, @intCast(tables.len));
            }
            pub fn main() u8 {
                return pick(f64) + pick(u128);
            }
            """);
        // std.fmt.float.render's `DT` (task #77): `DT == u64` holds (it had silently taken `else`), `&small` of an array
        // global is its storage pointer, and `.len` reads through a pointer to an array.
        cs.ShouldContain("byte k = 1;");
        cs.ShouldContain("byte* tables = small;");
        cs.ShouldContain("(byte)(byte)3UL");
    }

    [Fact]
    public void Array_list_index_and_capacity_members_map_onto_the_runtime_list()
    {
        var cs = EmitZig("""
            const std = @import("std");
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                var l: std.ArrayList(u16) = .empty;
                defer l.deinit(a);
                try l.appendSlice(a, &.{ 10, 20, 30 });
                try l.insert(a, 0, 5);
                const o = l.orderedRemove(1);
                const s = l.swapRemove(0);
                try l.ensureUnusedCapacity(a, 1);
                l.appendAssumeCapacity(60);
                l.shrinkRetainingCapacity(2);
                const last = l.getLast() orelse 0;
                return @intCast(o + s + last);
            }
            """);
        // Task #74: each member is one runtime ZigList call; getLast is `?T` in zig 0.17-dev.
        cs.ShouldContain(".Insert(ZigAlloc.CHeap(), 0, 5, ");
        cs.ShouldContain(".OrderedRemove(1)");
        cs.ShouldContain(".SwapRemove(0)");
        cs.ShouldContain(".EnsureUnusedCapacity(ZigAlloc.CHeap(), 1, ");
        cs.ShouldContain(".AppendAssumeCapacity(60)");
        cs.ShouldContain(".ShrinkRetainingCapacity(2)");
        cs.ShouldContain(".GetLast() ?? 0");
    }

    [Fact]
    public void A_global_struct_with_an_array_field_is_filled_in_static_storage()
    {
        var cs = EmitZig("""
            const alphabet = "ABCD".*;
            const Codec = struct { chars: [4]u8, table: [8]u8, pad: u8 };
            const codec = Codec{ .chars = alphabet, .table = @splat(0xff), .pad = '=' };
            pub fn main() u8 {
                return codec.chars[@truncate(codec.pad & 3)] +% codec.table[7];
            }
            """);
        // Task #78: the array fields are filled where the global lives (a C# object initializer cannot set them), and since
        // GH #374 that is the static data the C front end emits too; task #75: `"ABCD".*` is the array itself, `@splat` fills a `[N]T`, and an index takes a cast builtin's type.
        cs.ShouldContain("public static Codec codec;");
        cs.ShouldContain("CopyBlockUnaligned(__o->chars, alphabet, 4 * (uint)sizeof(byte));");
        cs.ShouldContain("CopyBlockUnaligned(__o->table, L(new byte[] { 255, 255, 255, 255, 255, 255, 255, 255 }), 8 * (uint)sizeof(byte));");
    }

    [Fact]
    public void A_catch_capture_may_return_a_switch_over_the_error()
    {
        var cs = EmitZig("""
            const E = error{ Truncated, BadStart, Other };
            fn step(x: u8) E!u8 {
                return switch (x) {
                    0 => error.Truncated,
                    1 => error.BadStart,
                    2 => error.Other,
                    else => x * 2,
                };
            }
            fn code(x: u8) u32 {
                const v = step(x) catch |e| return switch (e) {
                    error.Truncated => 900,
                    error.BadStart => 901,
                    else => 902,
                };
                return v;
            }
            pub fn main() u8 {
                return @truncate(code(0) + code(1) + code(2) + code(7));
            }
            """);
        // Task #80 (grammar): `catch |e| return switch (e) { … }`.
        cs.ShouldContain("return (e switch { 1 => 900, 2 => 901, _ => 902 });");
    }

    [Fact]
    public void A_comptime_labeled_block_is_a_static_table()
    {
        var cs = EmitZig("""
            fn classify(c: u8) u8 {
                const xx = 0xF1;
                const as = 0xF0;
                const first = comptime first: {
                    const a: [4]u8 = @splat(as);
                    const b: [4]u8 = @splat(xx);
                    break :first a ++ b;
                };
                return first[c & 7] +% (@as(u8, 1) << @intCast(c & 3));
            }
            pub fn main() u8 {
                return classify(1) +% classify(6);
            }
            """);
        // Task #82: `comptime first: { … }` runs in the comptime interpreter (arrays `++`-joined element by element) into
        // a static, and a shift amount takes a cast builtin's type.
        cs.ShouldContain("__ctblk0 = Libc.GlobalArrayFrom<byte>(new byte[]{ 240, 240, 240, 240, 241, 241, 241, 241 });");
    }

    [Fact]
    public void A_switch_over_a_comptime_bool_selects_its_prong()
    {
        var cs = EmitZig("""
            fn id(comptime T: type, x: T) T {
                return x;
            }
            fn widen(comptime wide: bool, v: u8) u32 {
                const W = switch (wide) {
                    true => u32,
                    false => u8,
                };
                const k: u32 = switch (wide) {
                    true => 1000,
                    false => 1,
                };
                return @as(u32, id(W, v)) + @as(u32, @sizeOf(W)) * k;
            }
            pub fn main() u8 {
                return @truncate(widen(true, 7) + widen(false, 9));
            }
            """);
        // Task #84: each instance folds the switch, as a type alias and as a value.
        cs.ShouldContain("uint k = 1000;");
        cs.ShouldContain("return (uint)id__u32(v)");
        cs.ShouldContain("uint k = 1;");
        cs.ShouldContain("return (uint)id__u8(v)");
    }

    [Fact]
    public void Inline_prongs_type_switch_captures_and_string_literal_anytype_lengths()
    {
        var cs = EmitZig("""
            fn tail(n: usize, bytes: []const u8) u32 {
                var acc: u32 = 7;
                switch (n) {
                    inline 0, 1, 2 => |count| {
                        inline for (0..count) |i| acc = acc *% 31 +% bytes[i];
                        return acc;
                    },
                    inline 3...5 => |count| {
                        acc +%= @as(u32, count) * 1000;
                        inline for (0..count) |i| acc +%= bytes[i];
                        return acc;
                    },
                    else => return 0,
                }
            }
            fn length(x: anytype) usize {
                return x.len;
            }
            fn Widened(comptime T: type) type {
                return switch (T) {
                    comptime_int => u64,
                    else => |U| U,
                };
            }
            pub fn main() u8 {
                const w: Widened(u16) = 40000;
                return @truncate(tail(4, "abcdef") +% @as(u32, @intCast(length("hello"))) +% w);
            }
            """);
        // Task #87: one section per inline case value, its capture a comptime constant; a string literal passed as an
        // `anytype` is a `*const [5:0]u8`, whose length is 5 (it had been 6). Task #86: `else => |U| U` over a type.
        cs.ShouldContain("case 5UL:");
        cs.ShouldContain("length__pc_unsigned_char_5__s0(Libc.L(\"hello\\0\"u8))");
        cs.ShouldContain("ushort w = 40000;");
    }

    [Fact]
    public void Extern_struct_value_loops_and_a_struct_const_with_a_computed_array_field()
    {
        var cs = EmitZig("""
            const Kind = union(enum) { null, undefined, int: u8 };
            fn isPow2(v: u16) bool {
                return v != 0 and (v & (v - 1)) == 0;
            }
            fn Words(comptime T: type) type {
                const info = @typeInfo(T);
                if (info != .int) @compileError("an integer");
                if (!isPow2(@bitSizeOf(T))) @compileError("a power of two");
                return extern struct {
                    const Self = @This();
                    const last = ~@as(u64, 0) >> 42;
                    w: [2]T,
                    const full: Self = full: {
                        var w: [2]T = @splat(~@as(T, 0));
                        w[1] = last;
                        break :full .{ .w = w };
                    };
                    fn first(self: Self) ?usize {
                        const word = for (self.w) |word| {
                            if (word != 0) break word;
                        } else return null;
                        return @ctz(word);
                    }
                    fn same(self: Self, other: Self) bool {
                        var i: usize = 0;
                        return while (i < 2) : (i += 1) {
                            if (self.w[i] != other.w[i]) break false;
                        } else true;
                    }
                };
            }
            pub fn main() u8 {
                const k = Kind{ .int = 3 };
                const W = Words(u64);
                const f = W.full;
                return @truncate(k.int + (f.first() orelse 9) + @intFromBool(f.same(f)) + @popCount(f.w[1]));
            }
            """);
        // Task #88 (std.bit_set.Array's shapes). `return extern struct` keeps the C layout; `null`/`undefined` are
        // variant names (the tag member escaped for C#); a `for … else return null` value loop returns from the function
        // on normal completion.
        cs.ShouldContain("LayoutKind.Sequential)]\nstruct Words__u64");
        cs.ShouldContain("@null = 0,");
        cs.ShouldContain("goto __lv0_end;");
        // Two silent miscompiles: `~@as(u64, 0) >> 42` had sign-extended to all ones, and the labeled block's struct had
        // lost its array field (the copy-in ran before the block's locals, and the interpreter skipped it). The const is
        // now static data holding the evaluated array.
        cs.ShouldContain("public static Words__u64 Words__u64__full__static;");
        cs.ShouldContain("CopyBlockUnaligned(__o->w, L(new ulong[] { 18446744073709551615UL, 4194303UL }), 2 * (uint)sizeof(ulong));");
    }

    [Fact]
    public void Asm_in_a_dead_prong_comptime_array_params_and_implicit_comptime_int_params()
    {
        var cs = EmitZig("""
            const builtin = @import("builtin");

            const Seed = [4]u32;
            const seed_a = Seed{ 3, 5, 7, 11 };

            const Param = struct { a: usize, k: u32 };

            fn Mixer(comptime seed: Seed, rounds: comptime_int) type {
                return struct {
                    const Self = @This();
                    s: [4]u32 align(16),
                    count: u32 align(8) = 0,

                    fn init() Self {
                        return .{ .s = seed };
                    }

                    fn step(self: *Self) void {
                        const params = comptime [_]Param{ .{ .a = 0, .k = 1 }, .{ .a = 2, .k = 3 } };
                        inline for (params) |p| {
                            self.s[p.a] = self.s[p.a] *% 31 +% p.k;
                        }
                        switch (builtin.cpu.arch) {
                            .x86_64, .aarch64 => if (builtin.zig_backend == .stage2_c) {
                                asm volatile ("nop");
                                return;
                            },
                            else => {},
                        }
                        self.count += rounds;
                    }
                };
            }

            pub fn main() u8 {
                var m = Mixer(seed_a, 5).init();
                m.step();
                m.step();
                return @truncate(m.s[0] +% m.s[2] +% m.count);
            }
            """);
        // Task #90 (std.crypto.sha2's shapes). `seed: Seed` (a `[4]u32` alias) is a comptime ARRAY argument read from a
        // const global; `rounds: comptime_int` is comptime without the keyword; `align(16)` fields parse; `inline for`
        // over a comptime array value binds each element as a literal; the `asm` sits in a prong whose condition folds false.
        cs.ShouldContain("public unsafe fixed uint s[4];");
        cs.ShouldContain("stackalloc uint[]{ 3u, 5u, 7u, 11u };");
        cs.ShouldContain("Param p = new Param { a = 0UL, k = 1u };");
        cs.ShouldContain("_5_step(&m);");
    }

    [Theory]
    [InlineData("const m = ~@as(u64, 0) >> 88; return @truncate(m);", "type 'u6' cannot represent integer value '88'")]
    [InlineData("var b = true; _ = &b; return @intFromBool(b) * 10;", "type 'u1' cannot represent integer value '10'")]
    [InlineData("var x: u8 = 3; _ = &x; return x + 300;", "type 'u8' cannot represent integer value '300'")]
    [InlineData("var x: i8 = -3; _ = &x; return @bitCast(x - 128);", "type 'i8' cannot represent integer value '128'")]
    // Task #102: a `@clz` / `@ctz` / `@popCount` count is a `Log2IntCeil(T)` (a `u3`'s a `u2`, a `u64`'s a `u7`).
    [InlineData("var s: u3 = 1; _ = &s; return @clz(s) * 100;", "type 'u2' cannot represent integer value '100'")]
    [InlineData("var w: u64 = 1; _ = &w; return @popCount(w) + 200;", "type 'u7' cannot represent integer value '200'")]
    public void A_comptime_operand_its_type_cannot_hold_is_rejected_as_zig_does(string body, string message)
    {
        // Task #91: a shift amount outside `Log2Int` of the shifted operand, and an integer literal outside its typed peer's
        // range, are zig compile errors (the messages are zig's own); dotcc had lowered both silently.
        Should.Throw<CompileException>(() => EmitZig("pub fn main() u8 {\n    " + body + "\n}\n")).Message.ShouldContain(message);
    }

    [Theory]
    [InlineData("var x: u64 = 3; _ = &x; return @truncate(x >> 63);")]
    [InlineData("const k = 1 << 40; return @truncate(k >> 33);")]
    [InlineData("var b = true; _ = &b; return @as(u8, @intFromBool(b)) * 10;")]
    // Task #102: the count is UNSIGNED, so a `u2` holds 1 (an `i2` would not); widened, it holds anything.
    [InlineData("var s: u3 = 1; _ = &s; return @clz(s) + 1;")]
    [InlineData("var s: u3 = 1; _ = &s; return @as(u8, @clz(s)) * 100;")]
    public void A_comptime_operand_that_fits_or_is_comptime_int_is_accepted(string body)
    {
        Should.NotThrow(() => EmitZig("pub fn main() u8 {\n    " + body + "\n}\n"));
    }

    [Fact]
    public void A_comptime_block_returning_a_local_slice_is_a_static_of_its_evaluated_elements()
    {
        var cs = EmitZig("""
            const Color = enum(u8) { red = 4, green = 9, blue = 2 };

            inline fn table(comptime fv: []const comptime_int) []const u8 {
                comptime {
                    var result: [fv.len]u8 = undefined;
                    for (&result, fv) |*r, f| {
                        r.* = @intCast(f * 2);
                    }
                    const final = result;
                    return &final;
                }
            }

            inline fn colors(comptime fv: []const comptime_int) []const Color {
                comptime {
                    var result: [fv.len]Color = undefined;
                    for (&result, fv) |*r, f| {
                        r.* = @enumFromInt(f);
                    }
                    const final = result;
                    return &final;
                }
            }

            pub fn main() u8 {
                const t = table(&.{ 5, 6, 7 });
                const c = colors(&.{ 2, 9 });
                return t[0] + t[1] + t[2] + @intFromEnum(c[0]) * 10 + @intFromEnum(c[1]);
            }
            """);
        // Task #89 (std.enums.valuesFromFields' shape): the `comptime { …; return &final; }` block runs in the interpreter and
        // its slice becomes a pinned static. Two silent miscompiles: lowered as runtime code it returned a slice over the
        // frame's `stackalloc` (dangling), and the interpreter had skipped the `const final = result;` array copy (all zeros).
        cs.ShouldMatch(@"return new ConstSlice<byte>\(comptime__anon\d+, 3UL\);");
        cs.ShouldContain("Libc.GlobalArrayFrom<byte>(new byte[]{ 10, 12, 14 });");
        cs.ShouldContain("new Color[]{ (Color)(byte)2, (Color)(byte)9 }");
        cs.ShouldNotContain("stackalloc Color");
    }

    [Fact]
    public void A_non_exhaustive_enum_has_no_underscore_member_and_reports_its_mode()
    {
        var cs = EmitZig("""
            const E = enum(u8) { a, b, _ };

            pub fn main() u8 {
                const info = @typeInfo(E).@"enum";
                const open: u8 = if (info.mode == .nonexhaustive) 10 else 0;
                const e: E = @enumFromInt(7);
                return open + @as(u8, info.field_names.len) + @intFromEnum(e);
            }
            """);
        // Task #89: `_` marks the enum non-exhaustive; it had been lowered as a member `_ = 2`, so `field_names.len` said 3.
        cs.ShouldNotContain("_ = 2,");
        cs.ShouldContain("byte open = 10;");
        cs.ShouldContain("return (byte)(open + (byte)2 + (byte)e);");
    }

    [Fact]
    public void Wide_comptime_int_arithmetic_folds_and_comptime_case_labels_fold_to_the_subject()
    {
        var cs = EmitZig("""
            fn classify(x: usize) u8 {
                const limit = 4 * 3;
                return switch (x) {
                    limit => 2,
                    else => 3,
                };
            }

            fn pick() u8 {
                if (@inComptime()) return 1;
                return 2;
            }

            pub fn main() u8 {
                const big = 0xFFFF_FFFF_FFFF_FFFF + 1;
                const top: u64 = @intCast(big >> 60);
                return @intCast(top + classify(12) + pick());
            }
            """);
        // Task #83: `maxInt(u64) + 1` is a comptime_int; it had wrapped at the 64-bit carrier to 0.
        cs.ShouldContain("System.Int128 big = System.Int128.Parse(\"18446744073709551616\");");
        // A comptime-const case label folds to a literal at the subject's type.
        cs.ShouldContain("(x switch { 12UL => 2, _ => 3 })");
        // `@inComptime()` is false in a function lowered for runtime, which has nothing of the arm for a comptime call.
        cs.ShouldContain("byte pick()\n    {\n        return 2;\n    }");
    }

    [Fact]
    public void Struct_builtin_reifies_one_struct_per_instance_with_its_default_values()
    {
        var cs = EmitZig("""
            fn FieldStruct(comptime Data: type, comptime def: ?Data) type {
                const default_ptr: ?*const anyopaque = if (def) |d| @ptrCast(&d) else null;
                return @Struct(.auto, null, &.{ "a", "b", "c" }, &@splat(Data), &@splat(.{ .default_value_ptr = default_ptr }));
            }

            fn Pair(comptime A: type, comptime B: type) type {
                return @Struct(.auto, null, &.{ "x", "y" }, &.{ A, B }, &.{ .{}, .{} });
            }

            fn sum(s: FieldStruct(u8, 7)) u8 {
                return s.a + s.b * 10 + s.c;
            }

            pub fn main() u8 {
                const t: FieldStruct(bool, null) = .{ .a = true, .b = false, .c = true };
                const p: Pair(u8, u16) = .{ .x = 2, .y = 300 };
                const n: u8 = if (t.a and !t.b and t.c) 100 else 0;
                return sum(.{ .b = 3 }) + n + p.x + @as(u8, @intCast(p.y - 290));
            }
            """);
        // Task #93: `@Struct` as a type-returning function's result is a struct named after the instance; a literal
        // omitting a field is filled from the `.default_value_ptr` default (7), and a null default leaves none.
        cs.ShouldContain("new FieldStruct__u8_opt7 { b = 3, a = 7, c = 7 }");
        cs.ShouldContain("new FieldStruct__bool_optnull { a = true, b = false, c = true }");
        cs.ShouldContain("struct Pair__u8_u16");
        cs.ShouldContain("public ushort y;");
    }

    [Theory]
    [InlineData("&.{ \"a\", \"a\" }", "&@splat(u8)", "&@splat(.{})", "duplicate struct field name 'a'")]
    [InlineData("&.{ \"a\", \"b\" }", "&.{ u8 }", "&@splat(.{})", "field_types has 1 element(s) but there are 2 field name(s)")]
    [InlineData("&.{ \"a\", \"b\" }", "&@splat(u8)", "&@splat(.{ .@\"comptime\" = true })", "a `comptime` field is not modeled")]
    public void Struct_builtin_rejects_a_malformed_field_list(string names, string types, string attrs, string message)
    {
        // Task #93: zig rejects a duplicate name and a list whose length is not the name count; a comptime field is a cut.
        var ex = Should.Throw<Exception>(() => EmitZig(
            "fn S() type {\n    return @Struct(.auto, null, " + names + ", " + types + ", " + attrs + ");\n}\n"
            + "pub fn main() u8 {\n    const s: S() = undefined;\n    _ = s;\n    return 0;\n}\n"));
        ex.Message.ShouldContain(message);
    }

    [Fact]
    public void Tag_name_of_a_comptime_enum_value_is_its_member_name()
    {
        var cs = EmitZig("""
            const E = enum { a, bb, ccc };
            fn keyFor(i: usize) E {
                return @enumFromInt(i);
            }
            pub fn main() u8 {
                var total: u8 = 0;
                inline for (0..3) |i| {
                    const key = comptime keyFor(i);
                    const tag = @tagName(key);
                    total += @intCast(tag.len * 10 + i);
                }
                return total + @as(u8, @intCast(@tagName(E.bb).len));
            }
            """);
        // Task #93: `@tagName` of a comptime key (`comptime keyFor(i)`) is the member's name as a string literal; the
        // enum-typed fold is cast to the enum (it had been spliced as `E key = 0UL;`, which C# rejects).
        cs.ShouldContain("E key = (E)(byte)0;");
        cs.ShouldContain("Libc.L(\"bb\\0\"u8)");
        cs.ShouldContain("Libc.L(\"ccc\\0\"u8)");
    }

    [Fact]
    public void Tag_name_of_a_runtime_enum_value_is_a_loud_cut()
    {
        Should.Throw<Exception>(() => EmitZig("""
            const E = enum { a, b };
            pub fn main() u8 {
                var e: E = .a;
                e = .b;
                return @intCast(@tagName(e).len);
            }
            """)).Message.ShouldContain("`@tagName` is modeled for a comptime-known enum value");
    }

    [Fact]
    public void A_literal_of_another_modules_struct_fills_its_field_defaults()
    {
        // A struct literal in the root of a struct another module declares had dropped every omitted default (dotcc 3,
        // zig 62): the defaults are the declaring module's, and are lowered there.
        var dir = Path.Combine(Path.GetTempPath(), $"dotcc-zigdef-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "m.zig"),
                "pub const S = struct {\n    a: u8 = 5,\n    b: u8,\n};\n"
                + "pub fn Gen(comptime n: u8) type {\n    return struct { k: u8 = n, z: u8 = 1 };\n}\n");
            var main = Path.Combine(dir, "main.zig");
            File.WriteAllText(main,
                "const m = @import(\"m.zig\");\npub fn main() u8 {\n    const s: m.S = .{ .b = 1 };\n"
                + "    const g: m.Gen(9) = .{ .z = 2 };\n    return s.a * 10 + s.b + g.k + g.z;\n}\n");
            var cs = Compiler.EmitCSharp(new[] { main });
            cs.ShouldContain("new m__S { b = 1, a = 5 }");
            cs.ShouldContain("new m__Gen__9 { z = 2, k = 9 }");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_by_ref_if_capture_points_at_the_payload_in_place()
    {
        var cs = EmitZig("""
            const Holder = struct {
                a: ?u8 = 5,
                b: ?u16 = null,
            };

            fn maybe(n: u8) ?u8 {
                return if (n > 2) n else null;
            }

            pub fn main() u8 {
                var x: ?u8 = 10;
                if (x) |*v| {
                    v.* += 3;
                }
                var h: Holder = .{};
                if (h.a) |*p| {
                    p.* *= 2;
                } else {
                    h.a = 99;
                }
                if (h.b) |*q| {
                    q.* = 1;
                } else {
                    h.b = 7;
                }
                var n: u8 = 4;
                var ptr: ?*u8 = &n;
                if (ptr) |*pp| {
                    pp.*.* += 1;
                    const same: *u8 = pp.*;
                    same.* += 10;
                }
                var seen: u8 = 0;
                if (maybe(9)) |*m| {
                    seen = m.*;
                }
                const got: u8 = if (ptr == null) 1 else 0;
                return x.? + h.a.? + @as(u8, @intCast(h.b.?)) + n + seen + got;
            }
            """);
        // Task #94: `if (opt) |*v|` points `v` INTO the optional (no copy, no write-back), an optional pointer's capture
        // is the address of the pointer variable, and an rvalue condition is a temporary the capture points into.
        cs.ShouldContain("byte* v = ZigMem.Unwrap(&x);");
        cs.ShouldContain("byte* p = ZigMem.Unwrap(&h.a);");
        cs.ShouldContain("byte** pp = &ptr;");
        cs.ShouldContain("byte* m = ZigMem.Unwrap(&__cap);");
    }

    [Fact]
    public void A_by_ref_capture_of_an_error_union_is_a_loud_cut()
    {
        Should.Throw<Exception>(() => EmitZig("""
            fn get(ok: bool) !u8 {
                return if (ok) 3 else error.Nope;
            }
            pub fn main() u8 {
                var total: u8 = 0;
                if (get(true)) |*v| {
                    total = v.*;
                }
                return total;
            }
            """)).Message.ShouldContain("a by-ref capture of an error union's payload is not modeled");
    }

    [Theory]
    [InlineData("const y: u8 = 1;\n    y = 2;\n    return y;")]
    [InlineData("const y: u8 = 1;\n    y += 2;\n    return y;")]
    [InlineData("const y: u8 = 1;\n    const p = &y;\n    p.* = 2;\n    return y;")]
    [InlineData("const s: S = .{ .a = 1 };\n    s.a = 2;\n    return s.a;")]
    [InlineData("const arr = [_]u8{ 1, 2 };\n    arr[0] = 5;\n    return arr[0];")]
    [InlineData("const x: ?u8 = 1;\n    if (x) |*v| {\n        v.* = 2;\n    }\n    return x.?;")]
    [InlineData("return f(1);")]
    [InlineData("var y: u8 = 1;\n    g(&y);\n    return y;")]
    public void A_store_to_a_const_is_rejected_as_in_zig(string body)
    {
        // Task #95: zig's "cannot assign to constant" for a `const` local, a parameter, a field or element of one, and a
        // store through a pointer to const (`&y` of a const `y` is a `*const T`; so is a by-ref capture of a const).
        Should.Throw<CompileException>(() => EmitZig(
            "const S = struct { a: u8 };\n"
            + "fn f(x: u8) u8 {\n    x = 2;\n    return x;\n}\n"
            + "fn g(p: *const u8) void {\n    p.* = 2;\n}\n"
            + "pub fn main() u8 {\n    " + body + "\n}\n")).Message.ShouldContain("cannot assign to constant");
    }

    [Fact]
    public void A_store_through_a_pointer_to_mutable_storage_still_lowers()
    {
        // Task #95: a `const` binding that HOLDS a pointer (`const p: *[2]u32 = &b;`), a pointer parameter, a `var`, and a
        // by-ref capture of a `var` optional all write their pointee, as in zig (this program returns 10 there).
        var cs = EmitZig("""
            fn fill(buf: *[2]u32, v: u32) void {
                buf[1] = v;
            }
            pub fn main() u8 {
                var b = [2]u32{ 0, 0 };
                const p: *[2]u32 = &b;
                p[1] = 3;
                const q = &b;
                q[0] = 4;
                p.*[0] += 1;
                fill(&b, 3);
                var o: ?u8 = 1;
                if (o) |*v| {
                    v.* += 1;
                }
                return @intCast(b[0] + b[1] + o.?);
            }
            """);
        cs.ShouldContain("buf[1] = v;");
        cs.ShouldContain("ZigMem.Unwrap(&o)");
    }

    [Fact]
    public void A_pointer_to_a_container_type_is_a_comptime_namespace_argument()
    {
        var cs = EmitZig("""
            const Small = struct {
                const T = u64;
                const bound = 21;
                fn scale(i: u32) u32 {
                    return i * 2;
                }
            };
            const Full = struct {
                const T = u64;
                const bound = 40;
                fn scale(i: u32) u32 {
                    return i * 3;
                }
            };

            fn use(comptime T: type, x: u32, comptime tables: anytype) u32 {
                if (T != tables.T) @compileError("table type mismatch");
                return tables.scale(x) + tables.bound;
            }

            fn check(ok: bool) void {
                if (!ok) unreachable;
            }

            fn Checked(comptime n: u8) type {
                comptime check(n > 1);
                return struct {
                    v: u8 = n,
                };
            }

            pub fn main() u8 {
                const small = true;
                const tables = if (!small) &Small else &Full;
                const t: u32 = use(u64, 3, tables) + use(u64, 1, &Small);
                var a: u8 = 3;
                _ = &a;
                const b: u8 = if (a != if (a > 2) @as(u8, 3) else 0) 7 else 9;
                const c: Checked(4) = .{};
                return @intCast(t + b + c.v);
            }
            """);
        // Task #85: `comptime tables: anytype` fed `&Full` (or a const bound to a folded `if` of type pointers) is a comptime
        // TYPE seed, one instance per container and no runtime slot; `x != if (c) a else b` is a comparison operand; a type
        // body's `comptime check(…);` evaluates to void.
        cs.ShouldContain("uint t = use__u64_tpFull(3) + use__u64_tpSmall(1);");
        cs.ShouldContain("internal static uint use__u64_tpFull(uint x)");
        cs.ShouldContain("? (byte)3 : (byte)(0)");
        cs.ShouldContain("Checked__4 c = new Checked__4 { v = 4 };");
    }

    [Fact]
    public void An_if_arm_assignment_a_flat_nested_table_and_a_literal_catch_fallback()
    {
        var cs = EmitZig("""
            const TABLE: [3][2]u64 = .{
                .{ 1, 2 },
                .{ 3, 4 },
                .{ 5, 6 },
            };

            fn row(i: u32) [2]u64 {
                return TABLE[i];
            }

            fn pick(ok: bool, buf: []u8) error{Nope}![]u8 {
                if (!ok) return error.Nope;
                return buf[0..2];
            }

            pub fn main() u8 {
                var i: u32 = 10;
                var j: u32 = 1;
                for (0..4) |k| {
                    if (k % 2 == 0) i += 3 else i -= 1;
                    if (k == 3) j = 7 else j *= 2;
                    if (k > 5) j <<= 1 else j |= 1;
                }
                var buf = [_]u8{ 'a', 'b', 'c' };
                const good = pick(true, &buf) catch "ERR";
                const bad = pick(false, &buf) catch "ERR";
                const r = row(2);
                return @intCast(i + j + good.len * 10 + bad.len + r[0] * r[1] + TABLE[1][0]);
            }
            """);
        // Task #96: `if (c) i += 3 else i -= 1;` (an assignment then-arm ended by the `else`) lowers as the statements it
        // spells; a nested `[3][2]u64` const is ONE flat pinned block (its rows had been `stackalloc` pointers inside the
        // static initializer); the payload and a `catch "ERR"` fallback meet at a slice (it had stayed a `byte*`), const as
        // the literal is.
        cs.ShouldContain("i += (uint)(3);");
        cs.ShouldContain("j = 7;");
        cs.ShouldContain("j <<= 1;");
        cs.ShouldContain("public static unsafe ulong* TABLE = Libc.GlobalArrayFrom<ulong>(new ulong[]{ 1, 2, 3, 4, 5, 6 });");
        cs.ShouldContain("((ConstSlice<byte>?)ErrUnion.OrNull(pick(");
        cs.ShouldContain("?? new ConstSlice<byte>(Libc.L(\"ERR\\0\"u8), 3UL)");
    }

    [Theory]
    [InlineData("return seven();")]
    [InlineData("return viaRuntime();")]
    [InlineData("const s = S{ .v = 1 };\n    return s.v + S.get();")]
    public void A_runtime_call_of_a_comptime_returning_function_is_rejected(string body)
    {
        // Task #92: zig's "function called at runtime cannot return value at comptime", for a plain (non-inline) function
        // whose `comptime { return … }` block is reached by a runtime call: directly from `main`, through another
        // function, or as a container method.
        Should.Throw<CompileException>(() => EmitZig(
            "fn seven() u8 {\n    comptime {\n        return 7;\n    }\n}\n"
            + "fn viaRuntime() u8 {\n    return seven() + 1;\n}\n"
            + "const S = struct {\n    v: u8,\n    fn get() u8 {\n        comptime {\n            return 2;\n        }\n    }\n};\n"
            + "pub fn main() u8 {\n    " + body + "\n}\n")).Message.ShouldContain("function called at runtime cannot return value at comptime");
    }

    [Fact]
    public void A_comptime_returning_function_is_legal_at_compile_time_inline_or_unreferenced()
    {
        // Task #92: the same block is legal in an `inline fn`, under `comptime f()`, from a function only a comptime call
        // reaches, in a top-level initializer, and in a function nothing calls (zig never analyzes it). zig returns 27.
        var cs = EmitZig("""
            fn seven() u8 {
                comptime {
                    return 7;
                }
            }

            inline fn five() u8 {
                comptime {
                    return 5;
                }
            }

            fn viaHelper() u8 {
                return seven() + 1;
            }

            fn neverCalled() u8 {
                return seven();
            }

            const top = seven();

            pub fn main() u8 {
                const a = comptime seven();
                const b = comptime viaHelper();
                return a + b + top + five();
            }
            """);
        cs.ShouldContain("seven()");
    }

    [Fact]
    public void A_narrow_complement_and_wrapping_op_stay_at_the_declared_width()
    {
        var cs = EmitZig("""
            fn rotl8(x: u8, r: u3) u8 {
                return x << r | x >> 1 +% ~r;
            }

            pub fn main() u8 {
                var x: u8 = 1;
                x += 0;
                var h: u16 = 0x00f0;
                h += 0;
                var small: u5 = 3;
                small += 0;
                var total: u32 = 0;
                if (~x == 254) total += 1;
                if (~h == 0xff0f) total += 2;
                const ns: u5 = ~small;
                total += ns;
                const w: u5 = small -% 5;
                total += w;
                const m: u3 = @as(u3, 5) *% 3;
                total += m;
                total += rotl8(0b1000_0001, 1);
                total += rotl8(0b0100_0000, 3);
                return @intCast(total);
            }
            """);
        // Task #97 (silent miscompiles): `~x` of a u8 / u16 had been C#'s promoted `int` (`~1` == -2, so `~x == 254` was
        // false), and a `u3` / `u5` complement or wrapping op had wrapped at its byte carrier: std.math.rotl(u8, 0x81, 1)'s
        // `x >> 1 +% ~ar` became `x >> -1` (masked by C# to 31), giving 2 where zig gives 3. zig returns 73 here.
        cs.ShouldContain("return (byte)((byte)(x << (int)(r)) | x >> (int)((byte)(1 + (byte)(~r & 7) & 7)));");
        cs.ShouldContain("(byte)~x == 254");
        cs.ShouldContain("(ushort)~h == 65295");
        cs.ShouldContain("byte ns = (byte)(~small & 31);");
    }

    [Theory]
    [InlineData("var a: i32 = 7;\n    a += 0;\n    return @intCast(a / 2);", "signed integers must use @divTrunc, @divFloor, or @divExact")]
    [InlineData("var a: i32 = 7;\n    a += 0;\n    return @intCast(a % 3);", "signed integers and floats must use @rem or @mod")]
    [InlineData("var a: i32 = 7;\n    a += 0;\n    a /= 2;\n    return @intCast(a);", "signed integers must use @divTrunc, @divFloor, or @divExact")]
    [InlineData("var f: f32 = 7;\n    f += 0;\n    return @intFromFloat(f % 2);", "signed integers and floats must use @rem or @mod")]
    // Task #103: the ZIG peer type decides, not C#'s promotion: `(i * 3) % 5` over an `i16` is still signed.
    [InlineData("var i: i16 = 7;\n    i += 0;\n    return @intCast((i * 3) % 5);", "signed integers and floats must use @rem or @mod")]
    public void Division_of_a_runtime_signed_integer_needs_an_explicit_rounding(string body, string message)
    {
        // Task #98: zig rejects `/` and `%` on a signed integer (and `%` on a float) unless both operands are comptime-known.
        Should.Throw<CompileException>(() => EmitZig("pub fn main() u8 {\n    " + body + "\n}\n")).Message.ShouldContain(message);
    }

    [Fact]
    public void The_explicit_division_builtins_and_unsigned_or_comptime_division_lower()
    {
        // Task #98: @divTrunc / @divFloor / @mod / @rem, unsigned `/` and `%`, float `/`, a float `@mod` (a new ZigMath overload:
        // it had been sent to the integer-only generic, CS0315) and comptime-known signed `/` all compile. zig returns 19.
        var cs = EmitZig("""
            pub fn main() u8 {
                var a: i32 = -7;
                a += 0;
                var u: u32 = 17;
                u += 0;
                var f: f32 = 9.0;
                f += 0;
                const k: i32 = -9;
                var total: i32 = 0;
                total += @divTrunc(a, 2);
                total += @divFloor(a, 2);
                total += @mod(a, 3);
                total += @rem(a, 3);
                total += @intCast(u / 4 + u % 5);
                total += @intFromFloat(f / 2.0);
                total += @intFromFloat(@mod(f, 4.0));
                total += k / 3;
                total += -12 / 4;
                return @intCast(total + 20);
            }
            """);
        cs.ShouldContain("total += (int)ZigMath.Mod(f, 4.0F);");
        cs.ShouldContain("total += ZigMath.DivFloor(a, 2);");
    }

    [Fact]
    public void A_type_returning_generic_takes_a_comptime_function_argument()
    {
        var cs = EmitZig("""
            fn sameLen(a: []const u8, b: []const u8) bool {
                return a.len == b.len;
            }

            fn exact(a: []const u8, b: []const u8) bool {
                if (a.len != b.len) return false;
                for (a, b) |x, y| {
                    if (x != y) return false;
                }
                return true;
            }

            fn Matcher(comptime V: type, comptime eql: fn (a: []const u8, b: []const u8) bool) type {
                return struct {
                    key: []const u8,
                    val: V,

                    fn get(self: @This(), k: []const u8) ?V {
                        return if (eql(self.key, k)) self.val else null;
                    }
                };
            }

            fn count(comptime t: anytype) usize {
                return t.len;
            }

            pub fn main() u8 {
                const loose: Matcher(u8, sameLen) = .{ .key = "abc", .val = 7 };
                const strict: Matcher(u8, exact) = .{ .key = "abc", .val = 9 };
                var total: usize = 0;
                total += loose.get("xyz") orelse 0;
                total += strict.get("xyz") orelse 100;
                total += strict.get("abc") orelse 0;
                total += count(.{ 1, 2, 3 }) * 10;
                return @intCast(total);
            }
            """);
        // Task #99: `comptime eql: fn (…) bool` on a type-returning generic (std.StaticStringMapWithEql) keys one struct per
        // function, and each reified method calls the function it was given; a tuple's `.len` is its element count.
        // zig returns 146.
        cs.ShouldContain("Matcher__u8_fnsameLen loose = new Matcher__u8_fnsameLen");
        cs.ShouldContain("Matcher__u8_fnexact strict = new Matcher__u8_fnexact");
        cs.ShouldContain("exact(self.key, k)");
        cs.ShouldContain("sameLen(self.key, k)");
    }

    [Fact]
    public void Clz_and_ctz_of_an_arbitrary_width_integer_count_within_its_declared_width()
    {
        var cs = EmitZig("""
            pub fn main() u8 {
                var z: u5 = 5;
                z += 0;
                var q: u12 = 0x0f0;
                q += 0;
                var s: u3 = 1;
                s += 0;
                var zero: u5 = 0;
                zero += 0;
                var total: u32 = 0;
                total += @clz(z);
                total += @as(u32, @clz(q)) * 10;
                total += @as(u32, @clz(s)) * 100;
                total += @ctz(zero);
                total += @clz(zero);
                total += @clz(@as(u5, 3));
                return @intCast(total % 256);
            }
            """);
        // Task #101 (silent miscompile): `@clz` of a `u5` / `u12` / `u3` counted the byte / ushort carrier's leading zeros
        // (`@clz(@as(u3, 1))` was 7, zig 2); `@ctz` of a zero `u5` said 8. zig returns 255 here.
        cs.ShouldContain("total += (byte)(ZigMath.Clz(z) - 3);");
        cs.ShouldContain("total += (byte)System.Math.Min(ZigMath.Ctz(zero), 5);");
    }

    [Fact]
    public void A_comptime_function_argument_reaches_a_nested_container_of_the_instance()
    {
        var cs = EmitZig("""
            const E = error{ Full, Empty };

            fn less(_: void, a: u16, b: u16) bool {
                return a < b;
            }

            fn Heap(comptime T: type, comptime Context: type, comptime lessFn: fn (context: Context, a: T, b: T) bool) type {
                return struct {
                    items: [8]T = undefined,
                    len: usize = 0,
                    context: Context = undefined,
                    const Self = @This();
                    pub const Cursor = struct {
                        heap: *Heap(T, Context, lessFn),
                        at: usize,
                        pub fn next(c: *Cursor) ?T {
                            if (c.at >= c.heap.len) return null;
                            c.at += 1;
                            return c.heap.items[c.at - 1];
                        }
                    };
                    fn put(self: *Self, v: T) E!void {
                        if (self.len == self.items.len) return error.Full;
                        var i = self.len;
                        self.items[i] = v;
                        self.len += 1;
                        while (i > 0 and lessFn(self.context, self.items[i], self.items[i - 1])) : (i -= 1) {
                            const t = self.items[i];
                            self.items[i] = self.items[i - 1];
                            self.items[i - 1] = t;
                        }
                    }
                    fn cursor(self: *Self) Cursor {
                        return .{ .heap = self, .at = 0 };
                    }
                };
            }

            fn fill(h: *Heap(u16, void, less), n: u16) u16 {
                var i: u16 = 0;
                while (i < n) : (i += 1) {
                    h.put((i * 37) % 101) catch |e| switch (e) {
                        error.Full => {
                            return i;
                        },
                        error.Empty => unreachable,
                    };
                }
                return n;
            }

            pub fn main() u8 {
                var h: Heap(u16, void, less) = .{};
                const stored = fill(&h, 20);
                var c = h.cursor();
                var sum: u32 = 0;
                var prev: u16 = 0;
                var sorted = true;
                while (c.next()) |v| {
                    if (v < prev) sorted = false;
                    prev = v;
                    sum += v;
                }
                if (!sorted) return 1;
                return @intCast(stored * 10 + sum % 97);
            }
            """);
        // Task #103 (std.PriorityQueue): the nested `Cursor`'s field `*Heap(T, Context, lessFn)` passes the instance's comptime
        // function along, so the alias stays live for the whole reification, not just the body walk; a value switch takes a
        // block prong that always returns (`error.Full => { return i; }`); and `(i * 37) % 101` over a `u16` is unsigned
        // `%`, whatever C#'s promotion makes of it. zig returns 118.
        cs.ShouldContain("public unsafe Heap__u16_void_fnless* heap;");
        cs.ShouldContain("Heap__u16_void_fnless_put(h, (ushort)(i * 37 % 101))");
        cs.ShouldContain("return i;");
    }

    [Fact]
    public void A_value_switch_block_prong_that_can_complete_is_still_rejected()
    {
        // Task #103: only a block that never completes may stand where a switch expression needs a value.
        Should.Throw<CompileException>(() => EmitZig("""
            pub fn main() u8 {
                var v: u8 = 1;
                _ = &v;
                const x: u8 = switch (v) {
                    0 => {
                        v += 1;
                    },
                    else => 1,
                };
                return x;
            }
            """)).Message.ShouldContain("a void block prong");
    }

    [Fact]
    public void A_while_capture_continue_expression_reads_the_capture()
    {
        var cs = EmitZig("""
            const Node = struct {
                v: u32,
                next: ?*Node = null,
            };

            fn step(x: u8) ?u8 {
                return if (x >= 40) null else x + 7;
            }

            pub fn main() u8 {
                var c = Node{ .v = 9 };
                var b = Node{ .v = 5, .next = &c };
                var a = Node{ .v = 3, .next = &b };
                var sum: u32 = 0;
                var it: ?*Node = &a;
                while (it) |n| : (it = n.next) {
                    sum = sum * 10 + n.v;
                }
                var hops: u32 = 0;
                var cur: ?u8 = 1;
                outer: while (cur) |x| : (cur = step(x)) {
                    hops += 1;
                    if (x % 2 == 0) continue :outer;
                    hops += 100;
                }
                var skipped: u32 = 0;
                var it2: ?*Node = &a;
                while (it2) |n| : (it2 = n.next) {
                    if (n.v == 5) continue;
                    skipped += n.v;
                }
                return @intCast((sum + hops + skipped) % 256);
            }
            """);
        // Task #105: `while (it) |n| : (it = n.next)` (the std.SinglyLinkedList walk) reads the capture in the continue
        // expression, so the capture is declared in the `for` init, whose scope spans the post and the body, and assigned
        // each turn; a labeled `continue` still lands on the post. zig returns 10.
        cs.ShouldContain("for (Node* n = default(Node*); ; it = n->next)");
        cs.ShouldContain("n = __cap;");
        cs.ShouldContain("for (byte x = default(byte); ; cur = step(x))");
        cs.ShouldContain("goto __loop1_cont;");
    }

    [Fact]
    public void A_comptime_bool_argument_asked_as_a_question_keys_the_instance()
    {
        var cs = EmitZig("""
            fn cheap(comptime K: type) bool {
                return switch (@typeInfo(K)) {
                    .int, .bool => true,
                    else => false,
                };
            }
            fn Box(comptime K: type, comptime store: bool) type {
                return struct {
                    k: K,
                    extra: Extra,
                    pub const Extra = if (store) u32 else u8;
                };
            }
            fn Auto(comptime K: type) type {
                return Box(K, !cheap(K));
            }
            pub fn main() u8 {
                const b: Auto(u16) = .{ .k = 3, .extra = 4 };
                const c: Box(u16, cheap(u16)) = .{ .k = 5, .extra = 6 };
                return @intCast(b.k + b.extra + @sizeOf(@TypeOf(b.extra)) * 10 + c.k + c.extra + @sizeOf(@TypeOf(c.extra)) * 20);
            }
            """);
        // Task #106 (std.array_hash_map.Auto's `!autoEqlIsCheap(K)`): a `comptime store: bool` argument that is a comptime
        // QUESTION (a call switching over `@typeInfo(K)`, negated or not) folds, keys the instance, and never lowers as a
        // runtime call. zig returns 108.
        cs.ShouldContain("Box__u16_0 b = new Box__u16_0");
        cs.ShouldContain("Box__u16_1 c = new Box__u16_1");
        cs.ShouldContain("public uint extra;");
        cs.ShouldNotContain("cheap__");
    }

    [Fact]
    public void Allocator_dupeSentinel_and_allocSentinel_store_the_sentinel_past_the_end()
    {
        var cs = EmitZig("""
            const std = @import("std");
            pub fn main() !u8 {
                var buf: [1024]u8 = undefined;
                var fba = std.heap.FixedBufferAllocator.init(&buf);
                const alloc = fba.allocator();
                const z = try alloc.dupeSentinel(u8, "abcd", 0);
                const w = try alloc.allocSentinel(u16, 3, 0xffff);
                w[0] = 1;
                const h = try std.heap.page_allocator.dupeSentinel(u8, "xy", '!');
                return @intCast(z.len + z[4] + w.len + w[0] + h[2]);
            }
            """);
        // Task #107: `[:s]T` from an allocator is one element more with the sentinel past the end; the result is the
        // `len`-long slice before it (reading `z[4]` still sees it). The real-std probe with
        // these calls returns 188 on both zig and dotcc.
        cs.ShouldContain("ZigAlloc.DupeSentinel<byte>(ZigAlloc.FbaAllocator(&fba), new ConstSlice<byte>(Libc.L(\"abcd\\0\"u8), 4UL), (byte)0, 1)");
        cs.ShouldContain("ZigAlloc.AllocSentinel<ushort>(ZigAlloc.FbaAllocator(&fba), 3, (ushort)65535, 1)");
        cs.ShouldContain("ZigAlloc.DupeSentinel<byte>(ZigAlloc.CHeap(), new ConstSlice<byte>(Libc.L(\"xy\\0\"u8), 2UL), (byte)33, 1)");
    }

    [Fact]
    public void An_allocator_is_given_back_a_slices_sentinel_too()
    {
        // GH #138: zig's `free` and `resize` take `mem.absorbSentinel(slice)`, the sentinel included, so a `[:s]T` is one
        // element longer to the allocator. What counts is the static type: a `[]T` holding the same slice is `len` long.
        var cs = EmitZig("""
            const std = @import("std");
            const Named = struct { name: [:0]const u8, raw: []const u8 };
            fn drop(a: std.mem.Allocator, z: [:0]const u8) void { a.free(z); }
            fn dropAny(a: std.mem.Allocator, any: anytype) void { a.free(any); }
            fn run(a: std.mem.Allocator, n: Named, flag: bool) !void {
                const own = try a.allocSentinel(u8, 5, 0);
                const plain: []u8 = own;
                _ = a.resize(own, 9);
                a.free(own);
                a.free(plain);
                a.free(n.name);
                a.free(n.raw);
                const same = if (flag) own else own;
                a.free(same);
                const peer = if (flag) own else plain;
                a.free(peer);
                const cut = plain[0..n.raw.len :0];
                a.free(cut);
                const part = own[0..n.raw.len];
                a.free(part);
                dropAny(a, own);
                dropAny(a, plain);
            }
            pub fn main() !void {
                try run(std.heap.page_allocator, .{ .name = "n", .raw = "r" }, true);
                drop(std.heap.page_allocator, "x");
            }
            """);
        cs.ShouldContain("a.Free<byte>(ZigAlloc.AbsorbSentinel(z))");
        cs.ShouldContain("a.Resize<byte>(own, 9, 1);");   // the length decides (GH #380), the terminator is counted beside it
        cs.ShouldContain("a.Free<byte>(ZigAlloc.AbsorbSentinel(own))");
        cs.ShouldContain("a.Free<byte>(ZigAlloc.AbsorbSentinel(n.name))");
        cs.ShouldContain("a.Free<byte>(ZigAlloc.AbsorbSentinel(same))");
        cs.ShouldContain("a.Free<byte>(ZigAlloc.AbsorbSentinel(cut))");
        cs.ShouldContain("a.Free<byte>(plain)");
        cs.ShouldContain("a.Free<byte>(n.raw)");
        cs.ShouldContain("a.Free<byte>(peer)");
        cs.ShouldContain("a.Free<byte>(part)");
        // `dropAny` is one instance per slice type, so each gives back its own length.
        cs.ShouldContain("a.Free<byte>(ZigAlloc.AbsorbSentinel(any))");
        cs.ShouldContain("a.Free<byte>(any)");
    }

    [Fact]
    public void Inline_union_types_lower_as_parameter_field_and_annotation_types()
    {
        var cs = EmitZig("""
            fn weigh(x: union(enum) { small: u8, big: u16, none }) u16 {
                return switch (x) {
                    .small => |s| s,
                    .big => |b| b * 2,
                    .none => 1,
                };
            }

            const Slot = struct {
                tag: union(enum) { n: u8, pair: struct { a: u8, b: u8 } },
                raw: union { word: u16, bytes: [2]u8 },
            };

            pub fn main() u8 {
                var total: u16 = weigh(.{ .small = 7 }) + weigh(.{ .big = 20 }) + weigh(.none);
                const s = Slot{ .tag = .{ .pair = .{ .a = 3, .b = 4 } }, .raw = .{ .word = 0x0102 } };
                const extra: u16 = switch (s.tag) {
                    .n => |v| v,
                    .pair => |p| p.a * p.b,
                };
                total += extra;
                var local: union(enum) { on: u8, off } = .off;
                switch (local) {
                    .off => {
                        total += 5;
                    },
                    .on => {},
                }
                local = .{ .on = 9 };
                switch (local) {
                    .on => |v| {
                        total += v;
                    },
                    .off => {},
                }
                total += s.raw.word & 0xff;
                return @intCast(total);
            }
            """);
        // Task #104: `union(enum) { … }` / `union { … }` inline as a parameter, field or local annotation type is reified per
        // occurrence under an anonymous name, exactly like a named union, so a switch over it and its capture prongs
        // resolve the same way. zig returns 76.
        cs.ShouldContain("internal static ushort weigh(__AnonUnion3 x)");
        cs.ShouldContain("tag = new __AnonUnion0 { __tag = __AnonUnion0_Tag.pair");
        cs.ShouldContain("raw = new __AnonUnion2 { word = 258 }");
        cs.ShouldContain("__AnonUnion4 local = new __AnonUnion4 { __tag = __AnonUnion4_Tag.off };");
    }

    [Fact]
    public void Tagged_union_switches_take_assignment_prongs_and_tag_comparisons()
    {
        var cs = EmitZig("""
            const Cmd = union(enum) {
                add: u16,
                mul: u16,
                reset,
            };

            fn apply(acc: *u16, c: Cmd) void {
                switch (c) {
                    .add => |n| acc.* += n,
                    .mul => |n| acc.* *= n,
                    .reset => acc.* = 1,
                }
            }

            pub fn main() u8 {
                var acc: u16 = 1;
                const cmds = [_]Cmd{ .{ .add = 4 }, .{ .mul = 3 }, .reset, .{ .add = 9 }, .{ .mul = 2 } };
                var resets: u8 = 0;
                for (cmds) |c| {
                    apply(&acc, c);
                    if (c == .reset) resets += 1;
                    if (.add == c) acc += 0;
                }
                var bonus: u16 = 0;
                for (cmds) |c| {
                    bonus += switch (c) {
                        .add => |n| n,
                        .mul => |n| n * 10,
                        .reset => 100,
                    };
                }
                var st: union(enum) { idle, busy: u8 } = .{ .busy = 7 };
                var seen: u16 = 0;
                switch (st) {
                    .idle => seen = 1,
                    .busy => |b| seen += b,
                }
                st = .idle;
                if (st != .busy) seen += 2;
                return @intCast((acc + bonus + seen + resets) % 256);
            }
            """);
        // Task #109: a union switch takes an assignment prong (`.reset => acc.* = 1`) and its capture twin
        // (`.add => |n| acc.* += n`); `c == .reset` / `.add == c` / `st != .busy` compare the union's TAG; and a capture
        // switch after `+=` fills a temp, as after `=`. zig returns 193.
        cs.ShouldContain("*acc += n;");
        cs.ShouldContain("*acc *= n__1;");
        cs.ShouldContain("(byte)c.__tag == (byte)Cmd_Tag.reset");
        cs.ShouldContain("(byte)st.__tag != (byte)__AnonUnion0_Tag.busy");
        cs.ShouldContain("bonus += __vcf0;");
        cs.ShouldContain("seen += b;");
    }

    [Fact]
    public void Inline_container_types_are_call_arguments_too()
    {
        var cs = EmitZig("""
            fn area(s: anytype) u32 {
                return @as(u32, s.w) * s.h;
            }

            pub fn main() u8 {
                const v = @as(struct { a: u8, b: u8 = 2 }, .{ .a = 4 });
                const e = @as(enum { x, y, z }, .z);
                const u = @as(union(enum) { small: u8, big: u16 }, .{ .big = 30 });
                const T = @TypeOf(@as(union { p: u8, q: u16 }, .{ .p = 1 }));
                const t: T = .{ .p = 9 };
                const big: u16 = switch (u) {
                    .small => |s| s,
                    .big => |b| b,
                };
                const r = area(@as(struct { w: u8, h: u32 }, .{ .w = 3, .h = 5 }));
                return @intCast(v.a + v.b + @intFromEnum(e) + big + t.p + r);
            }
            """);
        // Task #110: `struct { … }` / `enum { … }` / `union(enum) { … }` / `union { … }` as a call ARGUMENT (`@as`, `@TypeOf`'s
        // operand, an `anytype` parameter), reified per occurrence as in an annotation (#104). zig returns 62.
        cs.ShouldContain("__AnonStruct0 v = (__AnonStruct0)new __AnonStruct0 { a = 4, b = 2 };");
        cs.ShouldContain("__AnonEnum1 e = (__AnonEnum1)__AnonEnum1.z;");
        cs.ShouldContain("__AnonUnion2 u = (__AnonUnion2)new __AnonUnion2 { __tag = __AnonUnion2_Tag.big");
        cs.ShouldContain("__AnonUnion3 t = new __AnonUnion3 { p = 9 };");
        cs.ShouldContain("uint r = area____AnonStruct4((__AnonStruct4)new __AnonStruct4 { w = 3, h = 5 });");
    }

    [Fact]
    public void In_function_enum_and_union_declarations_register_under_the_function()
    {
        var cs = EmitZig("""
            fn score() u16 {
                const Suit = enum(u8) { clubs = 1, hearts = 3, spades = 7 };
                const Card = union(enum) { pip: u8, face: Suit, joker };
                const Raw = union { word: u16, half: u8 };
                const hand = [_]Card{ .{ .pip = 9 }, .{ .face = .hearts }, .joker, .{ .face = .spades } };
                var total: u16 = 0;
                for (hand) |c| {
                    total += switch (c) {
                        .pip => |p| p,
                        .face => |s| @as(u16, @intFromEnum(s)) * 10,
                        .joker => 50,
                    };
                }
                const r = Raw{ .word = 5 };
                return total + r.word;
            }

            fn other() u8 {
                const Suit = enum { a, b, c };
                return @intFromEnum(Suit.c);
            }

            pub fn main() u8 {
                return @intCast((score() + other()) % 256);
            }
            """);
        // Task #111: an in-function `const E = enum(u8) { … };` / `union(enum)` / `union` registers under `<fn>__<Name>`,
        // like a local struct (W2), so two functions' `Suit`s never collide. `(score() + other()) % 256` over a `u16` and a
        // `u8` call is unsigned `%` (a plain function's declared return type is the zig peer type). zig returns 166.
        cs.ShouldContain("new score__Card { __tag = score__Card_Tag.face, __payload = new score__Card_Payload { face = score__Suit.hearts } }");
        cs.ShouldContain("score__Raw r = new score__Raw { word = 5 };");
        cs.ShouldContain("return (byte)other__Suit.c;");
        cs.ShouldContain("return (byte)((score() + other()) % 256);");
    }

    [Fact]
    public void A_signed_call_result_still_needs_an_explicit_remainder()
    {
        // Task #111: the call's declared return type is the peer, so an `i16` result is still signed `%`, as zig says.
        Should.Throw<CompileException>(() => EmitZig("""
            fn neg() i16 {
                return -7;
            }
            pub fn main() u8 {
                return @intCast(@mod(neg(), 5) + (neg() % 5));
            }
            """)).Message.ShouldContain("signed integers and floats must use @rem or @mod");
    }

    [Fact]
    public void A_container_type_is_a_switch_prong_value()
    {
        var cs = EmitZig("""
            fn Pick(comptime T: type) type {
                return switch (@typeInfo(T)) {
                    .int => struct { lo: T, hi: T },
                    .@"union" => |u| struct {
                        pub const layout = u.layout;
                        tag: u8,
                    },
                    .@"enum" => enum { first, second },
                    else => T,
                };
            }

            pub fn main() u8 {
                const p: Pick(u16) = .{ .lo = 3, .hi = 40 };
                const q: Pick(bool) = true;
                const e: Pick(enum { a }) = .second;
                return @intCast(p.lo + p.hi + @intFromBool(q) + @intFromEnum(e));
            }
            """);
        // Task #108 (std.MultiArrayList's `Elem = switch (@typeInfo(T)) { .@"struct" => T, .@"union" => |u| struct { … } }`):
        // a `struct { … }` / `enum { … }` as a prong's value, plain or with a capture. The selected prong is reified; the
        // others only parse. zig returns 45.
        cs.ShouldContain("__AnonStruct0 p = new __AnonStruct0 { lo = 3, hi = 40 };");
        cs.ShouldContain("__AnonEnum2 e = __AnonEnum2.second;");
    }

    [Fact]
    public void A_multi_object_for_takes_any_objects_and_captures()
    {
        var cs = EmitZig("""
            pub fn main() u8 {
                const src = [_]u8{ 1, 2, 3, 4 };
                var dst: [4]u8 = undefined;
                const scale = [_]u8{ 10, 20, 30, 40 };
                for (src, &dst, scale) |s, *d, k| {
                    d.* = s + k;
                }
                var weighted: u32 = 0;
                for (dst, scale, 0..) |d, k, i| {
                    weighted += @as(u32, d) * @as(u32, @intCast(i)) + k;
                }
                var a: [3]u8 = .{ 0, 0, 0 };
                var b: [3]u8 = .{ 0, 0, 0 };
                var c: [3]u8 = .{ 0, 0, 0 };
                const order = [_]u8{ 2, 0, 1 };
                for (order, &a, &b, &c) |o, *x, *y, *z| {
                    x.* = o;
                    y.* = o * 2;
                    z.* = o * 3;
                }
                var ranged: u32 = 0;
                for (5..8, order) |r, o| {
                    ranged += @as(u32, @intCast(r)) * o;
                }
                var trailing: u32 = 0;
                for (
                    src,
                    scale,
                ) |s, k| {
                    trailing += s * k;
                }
                const sum = weighted + a[0] + b[1] + c[2] + ranged + trailing;
                return @intCast(sum % 256);
            }
            """);
        // Task #108 (std.MultiArrayList): one production for the multi-object `for` in place of nine fixed shapes. A `*`
        // capture at any position (`|s, *d, k|`), a `0..` object anywhere (`(dst, scale, 0..)`), four objects with three
        // pointer captures, a bounded range object (`5..8`), and zig fmt's trailing comma. zig returns 130.
        cs.ShouldContain("byte* d = &__s__1.Ptr[__i];");
        cs.ShouldContain("ulong i = __i__1;");
        cs.ShouldContain("byte* x = &__s__6.Ptr[__i__2];");
        cs.ShouldContain("ulong r = (ulong)(5) + __i__3;");
    }

    [Theory]
    [InlineData("var a = [_]u8{ 1, 2 };\n    var t: u8 = 0;\n    for (a, 0..) |x| t += x;\n    return t;", "needs 2 captures; it has 1")]
    [InlineData("var a = [_]u8{ 1, 2 };\n    var t: u8 = 0;\n    for (a, 0..) |x, *i| t += x + @as(u8, @intCast(i.*));\n    return t;", "cannot be taken by reference")]
    public void A_multi_object_for_rejects_mismatched_or_by_reference_index_captures(string body, string message)
    {
        // Task #108: the objects and captures pair up one to one, and a range's index is a value, not storage.
        Should.Throw<CompileException>(() => EmitZig("pub fn main() u8 {\n    " + body + "\n}\n")).Message.ShouldContain(message);
    }

    [Fact]
    public void A_nested_container_of_a_generic_instance_sees_the_instance_value_consts()
    {
        var cs = EmitZig("""
            fn Columns(comptime T: type) type {
                return struct {
                    rows: u8 = 0,
                    const Self = @This();
                    const width = @sizeOf(T);
                    const names = [_][]const u8{ "lo", "mid", "hi" };
                    pub const Slice = struct {
                        ptrs: [names.len]u16,
                        bytes: [width]u8,
                        pub fn total(s: Slice) u32 {
                            var t: u32 = 0;
                            for (s.ptrs) |p| t += p;
                            return t + @as(u32, @intCast(s.bytes.len));
                        }
                    };
                    fn slice(self: Self) Slice {
                        var s: Slice = undefined;
                        for (&s.ptrs, 0..) |*p, i| p.* = @intCast(i * 10 + self.rows);
                        for (&s.bytes) |*b| b.* = 0;
                        return s;
                    }
                };
            }

            pub fn main() u8 {
                const c: Columns(u32) = .{ .rows = 4 };
                const s = c.slice();
                return @intCast(s.total());
            }
            """);
        // Task #108 (std.MultiArrayList's `Slice` has `ptrs: [field_names.len][*]u8` over the instance's
        // `const field_names = …`): the instance's value consts register before its nested containers' bodies, so a nested
        // field's array extent can name one. zig returns 46.
        cs.ShouldContain("public unsafe fixed ushort ptrs[3];");
        cs.ShouldContain("public unsafe fixed byte bytes[4];");
    }

    [Fact]
    public void A_for_else_statement_runs_the_else_only_when_the_loop_ends_without_a_break()
    {
        var cs = EmitZig("""
            fn find(xs: []const u8, want: u8) u8 {
                for (xs, 0..) |x, i| {
                    if (x == want) break;
                    _ = i;
                } else {
                    return 100;
                }
                return 1;
            }

            fn firstGap(xs: []const u8) u8 {
                for (xs, 0..) |x, i| {
                    if (x != i) return @intCast(i);
                } else {
                    return 50;
                }
            }

            pub fn main() u8 {
                const xs = [_]u8{ 0, 1, 2, 7 };
                var total: u32 = 0;
                total += find(&xs, 2);
                total += find(&xs, 9);
                total += firstGap(&xs);
                total += firstGap(xs[0..3]);
                var outer: u32 = 0;
                while (outer < 5) : (outer += 1) {
                    for (xs) |x| {
                        if (x == 99) break;
                    } else {
                        if (outer == 2) break;
                    }
                }
                total += outer;
                var hits: u32 = 0;
                for (xs) |x| {
                    if (x > 5) continue;
                    hits += 1;
                } else hits += 10;
                return @intCast(total + hits);
            }
            """);
        // Task #108 (std.meta.FieldEnum's `for (values, 0..) |v, i| { … break; } else { return EnumTag; }`): the loop's own
        // exit sets a flag that guards the else after the loop, so a `break` skips it and a `break` inside the else still
        // reaches the OUTER loop; with no break in the body the else follows unguarded (C# then sees it return). zig
        // returns 169.
        cs.ShouldMatch(@"CBool __natural\d+ = false;");
        cs.ShouldMatch(@"__natural\d+ = true;");
        cs.ShouldMatch(@"if \(Cond\.B\(__natural\d+\)\)");
    }

    [Fact]
    public void A_capture_prong_with_a_capture_if_body_parses_while_another_prong_is_selected()
    {
        // Task #108 (std.meta.FieldEnum's `.@"union" => |u| if (u.tag_type) |E| { … }`): a struct subject selects `else`,
        // so the union prong only has to parse.
        var cs = EmitZig("""
            fn Width(comptime T: type) u8 {
                switch (@typeInfo(T)) {
                    .@"union" => |u| if (u.tag_type) |E| {
                        return @sizeOf(E);
                    },
                    else => {},
                }
                return @sizeOf(T);
            }
            const P = struct { a: u32, b: u16 };
            pub fn main() u8 {
                return Width(P);
            }
            """);
        cs.ShouldContain("Width");
    }

    [Fact]
    public void Enum_reifies_an_enum_as_a_type_returning_function_result()
    {
        var cs = EmitZig("""
            fn Flags(comptime width: u8) type {
                return @Enum(u8, .exhaustive, &.{ "read", "write", "exec" }, &.{ 1, 2, width });
            }

            fn Level(comptime n: usize) type {
                return @Enum(u4, .nonexhaustive, &.{ "low", "high" }, &.{ 0, n -| 1 });
            }

            fn describe(f: Flags(4)) u8 {
                return switch (f) {
                    .read => 10,
                    .write => 20,
                    .exec => 40,
                };
            }

            pub fn main() u8 {
                const F = Flags(4);
                const x: F = .exec;
                const L = Level(9);
                const h: L = .high;
                const sat: u8 = @as(u8, 3) -| 5;
                const big: u8 = @as(u8, 250) +| 10;
                return @intFromEnum(x) + describe(.write) + @as(u8, @intFromEnum(h)) + sat + (big - 250);
            }
            """);
        // Task #108 (std.meta.FieldEnum's `return @Enum(IntTag, .exhaustive, field_names, &values)`): a type-returning body
        // that returns `@Enum(TagInt, mode, names, &values)` registers the enum under the instance's name, members and tag
        // type as spelled. A saturating op over comptime operands folds (FieldEnum's `field_names.len -| 1`), clamped to the
        // peer type. zig returns 37.
        cs.ShouldContain("enum Flags__4 : byte");
        cs.ShouldContain("exec = 4,");
        cs.ShouldContain("high = 8,");
        cs.ShouldContain("byte sat = 0;");
        cs.ShouldContain("byte big = 255;");
    }

    [Theory]
    [InlineData("&.{ \"a\", \"a\" }, &.{ 0, 1 }", "duplicate enum field name 'a'")]
    [InlineData("&.{ \"a\", \"b\" }, &.{ 1, 1 }", "enum tag value 1 already taken")]
    [InlineData("&.{ \"a\", \"b\" }, &.{ 1 }", "1 field value(s) for 2 field name(s)")]
    public void Enum_rejects_duplicate_or_mismatched_members(string lists, string message)
    {
        // Task #108: the names and values of an `@Enum` pair up one to one and are each unique, as zig checks.
        Should.Throw<CompileException>(() => EmitZig(
            "fn E() type {\n    return @Enum(u8, .exhaustive, " + lists + ");\n}\npub fn main() u8 {\n    const x: E() = .a;\n    return @intFromEnum(x);\n}\n"))
            .Message.ShouldContain(message);
    }

    [Theory]
    [InlineData("const s: u8 = -2; return s;", "type 'u8' cannot represent integer value '-2'")]
    [InlineData("const s: u8 = 3 -| 5; return s;", "type 'u8' cannot represent integer value '-2'")]
    [InlineData("const s: u8 = 300; return s;", "type 'u8' cannot represent integer value '300'")]
    [InlineData("var s: u3 = 8; _ = &s; return s;", "type 'u3' cannot represent integer value '8'")]
    [InlineData("const s: i16 = -40000 + 1; return @truncate(@as(u16, @bitCast(s)));", "type 'i16' cannot represent integer value '-39999'")]
    public void A_typed_declaration_rejects_a_comptime_value_its_type_cannot_hold(string body, string message)
    {
        // Task #112: an untyped comptime integer initializer is checked against the declared width, before any narrowing,
        // with zig's own message (`3 -| 5` is comptime_int arithmetic, so -2). dotcc had narrowed or wrapped it silently.
        Should.Throw<CompileException>(() => EmitZig("pub fn main() u8 {\n    " + body + "\n}\n")).Message.ShouldContain(message);
    }

    [Theory]
    [InlineData("const s: i8 = -128; return @bitCast(s);")]
    [InlineData("const s: u8 = 255; return s;")]
    [InlineData("const s: u64 = 0xFFFF_FFFF_FFFF_FFFF; return @truncate(s);")]
    [InlineData("const s: u8 = @as(u8, 3) -| 5; return s;")]
    public void A_typed_declaration_accepts_a_comptime_value_at_the_edge_of_its_type(string body)
    {
        // Task #112: the extremes of a type fit, and a typed saturating op clamps before the check.
        Should.NotThrow(() => EmitZig("pub fn main() u8 {\n    " + body + "\n}\n"));
    }

    [Fact]
    public void A_struct_built_by_a_comptime_block_holds_pinned_pointers_not_stack_ones()
    {
        var cs = EmitZig("""
            const Meta = struct {
                count: u32,
                first: [*]const u32,
            };

            const Table = struct {
                vals: [*]const u32,
                len: u32,
                peak: u32 = 0,
                meta: *const Meta = &empty_meta,

                const empty_vals = [0]u32{};
                const empty_meta = Meta{ .count = 0, .first = &empty_vals };

                inline fn build(comptime n: u32) Table {
                    comptime {
                        var self = Table{ .vals = &empty_vals, .len = n };
                        if (n == 0) return self;
                        var arr: [n]u32 = undefined;
                        for (&arr, 0..) |*e, i| {
                            e.* = @intCast(i * i);
                            self.peak = @max(self.peak, e.*);
                        }
                        const fin = arr;
                        self.vals = &fin;
                        self.meta = &.{ .count = n * 10, .first = &fin };
                        return self;
                    }
                }

                fn at(t: Table, i: u32) u32 {
                    return t.vals[i];
                }
            };

            fn churn(depth: u32) u32 {
                var buf: [64]u32 = undefined;
                for (&buf, 0..) |*b, i| b.* = @intCast(i + depth);
                return if (depth == 0) buf[63] else churn(depth - 1) + buf[0];
            }

            pub fn main() u8 {
                const t = Table.build(5);
                const e = Table.build(0);
                // Deep calls overwrite the stack a dangling pointer into build's frame would still read.
                const noise = churn(8);
                return @intCast((t.at(3) + t.len + t.peak + e.len + t.meta.count + t.meta.first[4] + e.meta.count + noise) % 256);
            }
            """);
        // Task #100, step 1 (SILENT MISCOMPILE): `inline fn build(comptime n) Table { comptime { …; self.vals = &fin;
        // return self; } }` had lowered as runtime code, so the returned struct pointed into build's dead stack frame. A
        // struct-returning comptime block is now evaluated by the interpreter (an early `return` is its result) and spliced
        // with every pointer field's target pinned for the program's life, `&.{ … }` included. zig returns 195.
        cs.ShouldMatch(@"uint\* comptime__anon\d+ = Libc\.GlobalArrayFrom<uint>\(new uint\[\]\{ 0u, 1u, 4u, 9u, 16u \}\);");
        // Both pointers are to `fin`, so both name the one static (GH #151).
        cs.ShouldMatch(@"new Table \{ vals = (comptime__anon\d+), .*meta = .*ref (comptime__anon\d+)\)[\s\S]*static Meta \2;[\s\S]*->first = \1;");
        cs.ShouldNotContain("stackalloc uint[5]");
    }

    [Fact]
    public void A_comptime_block_runs_statement_by_statement_so_later_ones_fold_earlier_results()
    {
        var cs = EmitZig("""
            const Hist = struct {
                counts: [*]const u8,
                len: u32,
                peak: u32 = 0,
                label_len: u32 = 0,

                inline fn build(comptime n: u32) Hist {
                    comptime {
                        var self = Hist{ .counts = undefined, .len = 0 };
                        for (0..n) |i| self.peak = @max(self.peak, @as(u32, @intCast(i * 3 % 7)));
                        // Sized by what the block computed so far.
                        var bins: [self.peak + 1]u8 = undefined;
                        for (&bins, 0..) |*b, i| b.* = @intCast(i + 1);
                        const fin = bins;
                        self.counts = &fin;
                        self.len = self.peak + 1;
                        const labels = .{ .{ "ab", 1 }, .{ "cde", 2 }, .{ "f", 4 } };
                        for (labels, 0..) |l, i| self.label_len += @as(u32, l.@"0".len) * l.@"1" + @as(u32, @intCast(i));
                        return self;
                    }
                }
            };

            pub fn main() u8 {
                const h = Hist.build(6);
                const pair = .{ "xyz", 7 };
                return @intCast(h.counts[h.len - 1] + h.len + h.peak + h.label_len + pair.@"0".len + pair.@"1");
            }
            """);
        // Task #100, step 2: std.StaticStringMap.initComptime sizes an array by what its comptime block computed so far
        // (`[self.max_len + 1]u32`) and iterates a tuple of key/value pairs. The block is now lowered and interpreted one
        // statement at a time, each statement's locals published as comptime values for the next one's lowering, and a
        // tuple is iterated by unrolling with `kv.@"0"` read by position. zig returns 45.
        cs.ShouldMatch(@"counts = comptime__anon\d+, len = 7u, peak = 6u, label_len = 15u");
        cs.ShouldContain("Libc.GlobalArrayFrom<byte>(new byte[]{ 1, 2, 3, 4, 5, 6, 7 });");
    }

    [Fact]
    public void A_runtime_for_over_a_tuple_is_rejected_like_zig()
    {
        // Task #100: a tuple's elements differ in type, so zig iterates one only at comptime (or with `inline for`).
        Should.Throw<Exception>(() => EmitZig("""
            pub fn main() u8 {
                const pairs = .{ .{ "ab", 1 }, .{ "cde", 2 } };
                var t: u32 = 0;
                for (pairs, 0..) |p, i| t += p.@"0".len * p.@"1" + @as(u32, @intCast(i));
                return @intCast(t);
            }
            """)).Message.ShouldContain("tuple field index must be comptime-known");
    }

    [Fact]
    public void A_comptime_anytype_tuple_argument_keys_its_instance_and_is_iterated_at_comptime()
    {
        var cs = EmitZig("""
            const Entry = struct {
                key: []const u8,
                value: u8,
            };

            const Table = struct {
                keys: [*]const []const u8,
                values: [*]const u8,
                len: u32,
                longest: u32 = 0,

                inline fn init(comptime pairs: anytype) Table {
                    comptime {
                        var keys: [pairs.len][]const u8 = undefined;
                        var values: [pairs.len]u8 = undefined;
                        var self = Table{ .keys = undefined, .values = undefined, .len = pairs.len };
                        fill(&self, pairs, &keys, &values);
                        const fin_keys = keys;
                        const fin_values = values;
                        self.keys = &fin_keys;
                        self.values = &fin_values;
                        return self;
                    }
                }

                fn fill(self: *Table, pairs: anytype, keys: [][]const u8, values: []u8) void {
                    for (pairs, 0..) |kv, i| {
                        keys[i] = kv.@"0";
                        values[i] = kv.@"1";
                        self.longest = @max(self.longest, @as(u32, @intCast(kv.@"0".len)));
                    }
                }

                fn find(t: Table, key: []const u8) ?Entry {
                    var i: u32 = 0;
                    while (i < t.len) : (i += 1) {
                        const k = t.keys[i];
                        if (k.len != key.len) continue;
                        var j: usize = 0;
                        while (j < k.len and k[j] == key[j]) : (j += 1) {}
                        if (j == k.len) return .{ .key = k, .value = t.values[i] };
                    }
                    return null;
                }
            };

            const small = Table.init(.{ .{ "one", 1 }, .{ "three", 3 }, .{ "ten", 10 } });
            const other = Table.init(.{ .{ "seven", 7 }, .{ "forty", 40 } });

            pub fn main() u8 {
                var total: u32 = small.longest * 100 + other.len;
                if (small.find("three")) |e| total += e.value + @as(u32, @intCast(e.key.len));
                if (other.find("forty")) |e| total += e.value;
                if (small.find("four") == null) total += 20;
                return @intCast(total % 256);
            }
            """);
        // Task #100, step 3: std.StaticStringMap.initComptime's `comptime kvs_list: anytype` fed a tuple of pairs. The tuple's
        // comptime value keys the instance by digest (two tables, two instances) and the body reads it as a comptime aggregate;
        // the helper iterating it is called only from the comptime block, so zig accepts it. `return .{ … }` at a `?Entry`
        // result is the optional's payload. zig returns 58.
        cs.ShouldMatch(@"values = comptime__anon\d+, len = 3u, longest = 5u");
        cs.ShouldContain("Libc.GlobalArrayFrom<byte>(new byte[]{ 1, 3, 10 });");
        cs.ShouldContain("public static Table small = Table_init__ct");
        cs.ShouldContain("public static Table other = Table_init__ct");
        cs.ShouldContain("return new Entry { key = k, value = t.values[i] };");
    }

    [Fact]
    public void A_function_iterating_a_tuple_called_at_runtime_is_rejected_like_zig()
    {
        // Task #100: accepted while only the comptime block calls it; a runtime call reaching it is zig's error.
        Should.Throw<Exception>(() => EmitZig("""
            const Entry = struct {
                key: []const u8,
                value: u8,
            };

            const Table = struct {
                keys: [*]const []const u8,
                values: [*]const u8,
                len: u32,
                longest: u32 = 0,

                inline fn init(comptime pairs: anytype) Table {
                    comptime {
                        var keys: [pairs.len][]const u8 = undefined;
                        var values: [pairs.len]u8 = undefined;
                        var self = Table{ .keys = undefined, .values = undefined, .len = pairs.len };
                        fill(&self, pairs, &keys, &values);
                        const fin_keys = keys;
                        const fin_values = values;
                        self.keys = &fin_keys;
                        self.values = &fin_values;
                        return self;
                    }
                }

                fn fill(self: *Table, pairs: anytype, keys: [][]const u8, values: []u8) void {
                    for (pairs, 0..) |kv, i| {
                        keys[i] = kv.@"0";
                        values[i] = kv.@"1";
                        self.longest = @max(self.longest, @as(u32, @intCast(kv.@"0".len)));
                    }
                }

                fn find(t: Table, key: []const u8) ?Entry {
                    var i: u32 = 0;
                    while (i < t.len) : (i += 1) {
                        const k = t.keys[i];
                        if (k.len != key.len) continue;
                        var j: usize = 0;
                        while (j < k.len and k[j] == key[j]) : (j += 1) {}
                        if (j == k.len) return .{ .key = k, .value = t.values[i] };
                    }
                    return null;
                }
            };

            const small = Table.init(.{ .{ "one", 1 }, .{ "three", 3 }, .{ "ten", 10 } });
            const other = Table.init(.{ .{ "seven", 7 }, .{ "forty", 40 } });

            pub fn main() u8 {
                var total: u32 = small.longest * 100 + other.len;
                if (small.find("three")) |e| total += e.value + @as(u32, @intCast(e.key.len));
                if (other.find("forty")) |e| total += e.value;
                if (small.find("four") == null) total += 20;
                var t = small;
                var ks: [1][]const u8 = undefined;
                var vs: [1]u8 = undefined;
                Table.fill(&t, .{.{ "z", 9 }}, &ks, &vs);
                return @intCast((total + t.longest) % 256);
            }
            """)).Message.ShouldContain("tuple field index must be comptime-known");
    }

    [Fact]
    public void A_global_array_literal_whose_address_is_taken_is_pinned()
    {
        var cs = EmitZig("""
            const P = struct { vals: []const u8 };
            const nums = P{ .vals = &[_]u8{ 7, 9 } };
            const direct: []const u8 = &[_]u8{ 1, 2, 3 };
            pub fn main() u8 {
                return nums.vals[1] + direct[2];
            }
            """);
        // Task #115: a static field's initializer cannot hold a `stackalloc` (CS1503), and the array outlives every frame:
        // each literal is a static of its own (GH #163).
        cs.ShouldContain("vals = new ConstSlice<byte>(root__anon0, 2UL)");
        cs.ShouldContain("direct = new ConstSlice<byte>(root__anon1, 3UL)");
    }

    [Fact]
    public void Void_as_data_is_the_runtime_unit()
    {
        var cs = EmitZig("""
            fn Map(comptime V: type) type {
                return struct {
                    keys: []const u8,
                    vals: []const V,

                    const Self = @This();

                    fn get(self: Self, k: u8) ?V {
                        for (self.keys, 0..) |key, i| {
                            if (key == k) return self.vals[i];
                        }
                        return null;
                    }

                    fn has(self: Self, k: u8) bool {
                        return self.get(k) != null;
                    }
                };
            }

            const unit_vals = [3]void{ {}, {}, {} };
            const set = Map(void){ .keys = "abc", .vals = &unit_vals };
            const nums = Map(u8){ .keys = "xy", .vals = &[_]u8{ 7, 9 } };

            pub fn main() u8 {
                var slots: [4]void = undefined;
                slots[2] = {};
                const view: []const void = &slots;
                var many: [*]const void = &unit_vals;
                many += 1;
                _ = many[0];
                var total: u32 = @intCast(view.len + unit_vals.len);
                if (set.has('b')) total += 10;
                if (!set.has('z')) total += 20;
                if (set.get('c')) |_| total += 40;
                if (nums.get('y')) |n| total += n;
                return @intCast(total);
            }
            """);
        // Task #114: std.StaticStringMap(void) stores `[*]const V` values, returns `?V`, swaps `*V`. C# has no void element,
        // generic argument or storage, so zig's void as DATA (the element of a slice, many-pointer, array, optional or tuple,
        // and a `*T` with T = void) is the runtime's empty `Unit`, and the void value `{}` stored there is `default(Unit)`.
        // `{}` parses as a list element too. zig returns 86. A store of the zero-size element emits nothing (task #135: zig
        // stores nothing, and a pointer it leaves `undefined` for one must not be written through; since task #198 the
        // erasure covers void-as-data storage, so `slots[2] = {};` is gone rather than a `_ = default(Unit);` discard).
        cs.ShouldContain("Unit* slots = stackalloc Unit[4];");
        cs.ShouldNotContain("slots[2]");
        cs.ShouldContain("ConstSlice<Unit> view = new ConstSlice<Unit>(slots, 4UL);");
        cs.ShouldContain("ZeroOptional<Unit> Map__void_get(Map__void self, byte k)");
        cs.ShouldContain("unit_vals = Libc.GlobalArrayFrom<Unit>(new Unit[]{ default(Unit), default(Unit), default(Unit) });");
    }

    [Fact]
    public void A_pointer_to_anyopaque_stays_an_opaque_void_pointer()
    {
        var cs = EmitZig("""
            fn touch(ctx: *anyopaque) u8 {
                const p: *u8 = @ptrCast(ctx);
                return p.*;
            }
            pub fn main() u8 {
                var x: u8 = 5;
                return touch(&x);
            }
            """);
        // Task #114: only `void` as data becomes `Unit`; `*anyopaque` is still C's `void*`.
        cs.ShouldContain("touch(void* ctx)");
    }

    [Fact]
    public void An_enum_literal_without_a_result_type_coerces_where_it_meets_an_enum()
    {
        var cs = EmitZig("""
            const Color = enum(u8) { red = 1, green = 2, blue = 4 };
            const Shape = union(enum) { none, circle: u8 };

            const Table = struct {
                keys: [*]const u8,
                colors: [*]const Color,
                len: u32,

                inline fn init(comptime pairs: anytype) Table {
                    comptime {
                        var keys: [pairs.len]u8 = undefined;
                        var colors: [pairs.len]Color = undefined;
                        fill(pairs, &keys, &colors);
                        const fin_keys = keys;
                        const fin_colors = colors;
                        return .{ .keys = &fin_keys, .colors = &fin_colors, .len = pairs.len };
                    }
                }

                fn fill(pairs: anytype, keys: []u8, colors: []Color) void {
                    for (pairs, 0..) |kv, i| {
                        keys[i] = kv.@"0";
                        colors[i] = kv.@"1";
                    }
                }

                fn find(t: Table, key: u8) ?Color {
                    var i: u32 = 0;
                    while (i < t.len) : (i += 1) {
                        if (t.keys[i] == key) return t.colors[i];
                    }
                    return null;
                }
            };

            const warm = Table.init(.{ .{ 'r', .red }, .{ 'g', .green } });
            const cool = Table.init(.{ .{ 'r', .blue }, .{ 'g', .green } });

            pub fn main() u8 {
                const lit = .blue;
                const c: Color = lit;
                const maybe: ?Color = lit;
                const none = .none;
                const s: Shape = none;
                var total: u8 = @intFromEnum(c) + @intFromEnum(maybe.?);
                if (s == .none) total += 10;
                if (warm.find('r')) |w| total += @intFromEnum(w) * 16;
                if (cool.find('r')) |w| total += @intFromEnum(w) * 32;
                if (warm.find('x') == null) total += 1;
                return total;
            }
            """);
        // Task #113: std.StaticStringMap(Kw).initComptime(.{ .{ "if", .kw_if }, … }). zig types a bare `.member` as the
        // comptime-only `@EnumLiteral()`; dotcc makes each literal a singleton type carrying its name, so it coerces
        // statically wherever it meets an enum, an optional enum or a tagged union. A `const` of one emits nothing, the
        // tuples key distinct instances, and the helper whose parameter carries the literal type runs only at comptime,
        // so its runtime copy is dropped. zig returns 163.
        cs.ShouldContain("Color c = Color.blue;");
        cs.ShouldContain("Color? maybe = Color.blue;");
        cs.ShouldContain("Shape s = new Shape { __tag = Shape_Tag.none };");
        cs.ShouldMatch(@"colors = comptime__anon\d+, len = 2u");
        cs.ShouldContain("Libc.GlobalArrayFrom<Color>(new Color[]{ (Color)(byte)1, (Color)(byte)2 });");
        cs.ShouldNotContain("Table_fill");
    }

    [Fact]
    public void A_var_of_an_enum_literal_is_rejected_like_zig()
    {
        Should.Throw<Exception>(() => EmitZig("""
            const Color = enum { red, blue };
            pub fn main() u8 {
                var lit = .blue;
                _ = &lit;
                const c: Color = lit;
                return @intFromEnum(c);
            }
            """)).Message.ShouldContain("variable of type '@EnumLiteral()' must be const or comptime");
    }

    [Fact]
    public void A_comptime_call_caught_with_unreachable_folds_to_its_payload()
    {
        var cs = EmitZig("""
            fn divCeil(comptime T: type, a: T, b: T) !T {
                if (b == 0) return error.DivisionByZero;
                return (a + b - 1) / b;
            }

            fn widen(comptime T: type, x: T) u64 {
                const bits = @typeInfo(T).int.bits;
                const ceil_bytes = comptime divCeil(u16, bits, 8) catch unreachable;
                const Wide = @Int(.unsigned, ceil_bytes * 8);
                const w: Wide = x;
                return @as(u64, w) + ceil_bytes;
            }

            pub fn main() u8 {
                return @intCast(widen(u12, 100) + widen(u3, 5));
            }
            """);
        // Task #117: std.Random.int's `const ceil_bytes = comptime std.math.divCeil(u16, bits, 8) catch unreachable;` sizes
        // `@Int(.unsigned, ceil_bytes * 8)`. zig's `comptime` takes the whole expression; dotcc's binds tighter, but its fold
        // already evaluated the call, so the `catch` of a success is the payload (at the payload's type), and a comptime
        // position inlines such a const through arithmetic. zig returns 108.
        cs.ShouldContain("ushort ceil_bytes = 2;");
        cs.ShouldContain("ushort w = x;");
    }

    [Fact]
    public void Slice_fields_read_through_a_single_pointer_to_a_slice()
    {
        var cs = EmitZig("""
            const Entry = struct { key_ptr: *const []const u8, weight: u8 };

            fn score(e: Entry) usize {
                return e.key_ptr.len * e.weight + e.key_ptr.ptr[0];
            }

            pub fn main() u8 {
                const word: []const u8 = "hey";
                var other: []const u8 = "ab";
                const p = &other;
                p.len = 1;
                return @intCast(score(.{ .key_ptr = &word, .weight = 3 }) + other.len + p.ptr[0]);
            }
            """);
        // Task #118: zig auto-dereferences a single pointer for field access, so `e.key_ptr.len` with `key_ptr: *[]const u8`
        // (std.StringHashMap's iterator entries) is the slice's length, and `p.len = 1` writes it. zig returns 211.
        cs.ShouldContain("return e.key_ptr->Len * e.weight + e.key_ptr->Ptr[0];");
        cs.ShouldContain("p->Len = 1;");
    }

    [Fact]
    public void A_comptime_block_loops_over_field_names_and_hands_on_a_slice_of_tuples()
    {
        var cs = EmitZig("""
            const Op = enum(u8) { add = 3, sub = 5, mul = 7 };

            fn Lookup(comptime T: type) type {
                return struct {
                    names: [*]const []const u8,
                    values: [*]const T,
                    len: usize,

                    const Self = @This();

                    inline fn init(comptime pairs: anytype) Self {
                        comptime {
                            var names: [pairs.len][]const u8 = undefined;
                            var values: [pairs.len]T = undefined;
                            fill(pairs, &names, &values);
                            const fin_names = names;
                            const fin_values = values;
                            return .{ .names = &fin_names, .values = &fin_values, .len = pairs.len };
                        }
                    }

                    fn fill(pairs: anytype, names: [][]const u8, values: []T) void {
                        for (pairs, 0..) |kv, i| {
                            names[i] = kv.@"0";
                            values[i] = kv.@"1";
                        }
                    }

                    fn get(self: Self, str: []const u8) ?T {
                        var i: usize = 0;
                        while (i < self.len) : (i += 1) {
                            const n = self.names[i];
                            if (n.len != str.len) continue;
                            var j: usize = 0;
                            while (j < n.len and n[j] == str[j]) : (j += 1) {}
                            if (j == n.len) return self.values[i];
                        }
                        return null;
                    }
                };
            }

            fn toEnum(comptime T: type, str: []const u8) ?T {
                const kvs = comptime build_kvs: {
                    const KV = struct { []const u8, T };
                    var kvs_array: [@typeInfo(T).@"enum".field_names.len]KV = undefined;
                    for (@typeInfo(T).@"enum".field_names, 0..) |name, i| {
                        kvs_array[i] = .{ name, @field(T, name) };
                    }
                    break :build_kvs kvs_array[0..];
                };
                const map = Lookup(T).init(kvs);
                return map.get(str);
            }

            pub fn main() u8 {
                const a = toEnum(Op, "sub") orelse return 99;
                const b = toEnum(Op, "mul") orelse return 98;
                const c = toEnum(Op, "div");
                return @intFromEnum(a) * 10 + @intFromEnum(b) + @as(u8, if (c == null) 100 else 0);
            }
            """);
        // Task #116, std.meta.stringToEnum's shape: in a `comptime build_kvs: { … }` block a plain `for` over
        // `@typeInfo(T).@"enum".field_names` runs at compile time, so it unrolls with comptime captures; `@field(T, name)` of
        // an enum TYPE is the member; the block's `[n]struct { []const u8, T }` zeroes and splices each element at its own
        // type; and the const bound to the block is a comptime slice a `comptime pairs: anytype` parameter is keyed by.
        // zig returns 157.
        cs.ShouldMatch(@"values = comptime__anon\d+, len = 3UL \};");
        cs.ShouldContain("Libc.GlobalArrayFrom<Op>(new Op[]{ (Op)(byte)3, (Op)(byte)5, (Op)(byte)7 });");
        cs.ShouldContain("3UL), (Op)(byte)3), new System.ValueTuple<ConstSlice<byte>, Op>(");
    }

    [Fact]
    public void Format_guards_over_a_comptime_string_settle_at_compile_time()
    {
        var cs = EmitZig("""
            const ANY = "any";

            fn eql(a: []const u8, b: []const u8) bool {
                if (a.len != b.len) return false;
                for (a, b) |x, y| if (x != y) return false;
                return true;
            }

            fn check(comptime fmt: []const u8) u8 {
                switch (fmt.len) {
                    3 => if (fmt[0] == 'b' and fmt[1] == '6' and fmt[2] == '4') switch (fmt[0]) {
                        'b' => return 1,
                        else => @compileError("not b64: " ++ fmt),
                    },
                    else => {},
                }
                const is_any = comptime eql(fmt, ANY);
                if (!is_any and fmt.len > 1) @compileError("bad format " ++ fmt);
                return @as(u8, @intFromBool(is_any)) * 5 + 2;
            }

            fn bitsOf(v: anytype) u16 {
                return @typeInfo(@TypeOf(v)).int.bits;
            }

            const Rec = struct { wide: u21, narrow: u8 };
            const Pair = struct { u8, u16 };

            pub fn main() u8 {
                const r = Rec{ .wide = 3, .narrow = 4 };
                const tuple_flags: u8 = (if (@typeInfo(Rec).@"struct".is_tuple) 100 else 0) + (if (@typeInfo(Pair).@"struct".is_tuple) 10 else 0);
                const bits: u16 = bitsOf(@field(r, "wide")) + bitsOf(r.narrow);
                return check("any") + check("b64") * 20 + check("x") + tuple_flags + @as(u8, @intCast(bits));
            }
            """);
        // Task #121, std.Io.Writer.printValue's `{any}` guards: `fmt[0] == 'b' and ...` over a comptime string, a local
        // `const is_any = comptime eql(fmt, ANY)` (a top-level string const, curated std.mem.eql in the interpreter) and
        // `!is_any and ...` all settle, so the guarded `@compileError` arms are never analysed; `@intFromBool` of the settled
        // bool is its 0 or 1; `is_tuple` folds; a struct field read carries its declared width (`u21`). zig returns 68.
        cs.ShouldContain("return (byte)((byte)1 * 5 + 2);");
        cs.ShouldContain("bitsOf__u21(r.wide)");
    }

    [Fact]
    public void A_pointer_size_class_rides_the_pointer_spelling()
    {
        var cs = EmitZig("""
            const S = struct { a: u8 };

            fn classify(p: anytype) u8 {
                const P = @TypeOf(p);
                return switch (@typeInfo(P).pointer.size) {
                    .one => 1,
                    .many => 2,
                    .c => 3,
                    .slice => 4,
                };
            }

            fn isOne(p: anytype) u8 {
                return if (@typeInfo(@TypeOf(p)).pointer.size == .one) 10 else 20;
            }

            fn viaMany(q: [*]const u8) u8 {
                return classify(q) + isOne(q);
            }

            fn viaC(q: [*c]const u8) u8 {
                return classify(q);
            }

            pub fn main() u8 {
                var s = S{ .a = 5 };
                const buf = [_]u8{ 7, 8, 9 };
                const sl: []const u8 = &buf;
                const one: *S = &s;
                var total: u8 = 0;
                total += classify(&s);
                total += classify(one) * 3;
                total += classify(sl.ptr) * 5;
                total += viaMany(&buf);
                total += viaC(&buf) * 7;
                total += classify(sl) * 11;
                total += isOne(&s);
                total += s.a;
                return total;
            }
            """);
        // Task #119, std.Random.init's `assert(@typeInfo(Ptr).pointer.size == .one)`: `*T`, `[*]T` and `[*c]T` lower to one C
        // pointer, so the class is read from the spelling (`&x`, a typed local, a parameter, a slice's `.ptr`) and each class
        // keys its own instance of a generic that reads it. zig returns 116.
        cs.ShouldContain("classify__p_S(S* p)");
        cs.ShouldContain("classify__pc_u8pm(byte* p)");
        cs.ShouldContain("classify__pc_u8pc(byte* p)");
        cs.ShouldContain("isOne__p_S(S* p)");
        cs.ShouldContain("isOne__pc_u8pm(byte* p)");
    }

    [Fact]
    public void A_pointer_whose_size_class_no_spelling_gives_is_still_rejected()
    {
        Should.Throw<Exception>(() => EmitZig("""
            var store = [_]u8{ 1, 2 };
            fn get() [*]u8 {
                return &store;
            }
            fn classify(p: anytype) u8 {
                return if (@typeInfo(@TypeOf(p)).pointer.size == .one) 1 else 2;
            }
            pub fn main() u8 {
                return classify(get());
            }
            """)).Message.ShouldContain("pointer SIZE class is not recoverable");
    }

    [Fact]
    public void An_in_function_struct_method_sees_its_own_instance_alias()
    {
        var cs = EmitZig("""
            const A = struct {
                v: u8,
                fn get(self: *A) u8 {
                    return self.v + 1;
                }
            };

            const B = struct {
                v: u8,
                fn get(self: *B) u8 {
                    return self.v * 3;
                }
            };

            fn call(p: anytype) u8 {
                const P = @TypeOf(p);
                const gen = struct {
                    fn run(q: *anyopaque) u8 {
                        const self: P = @ptrCast(@alignCast(q));
                        return self.get();
                    }
                };
                return gen.run(p);
            }

            pub fn main() u8 {
                var a = A{ .v = 10 };
                var b = B{ .v = 10 };
                return call(&a) + call(&b) * 2;
            }
            """);
        // Task #124, std.Random.init's local `gen.fill`: the method body lowers after BOTH instances, so the enclosing body's
        // `const P = @TypeOf(p);` is one of its seeds. Before, both casts named the last instance's `B` (zig 71, dotcc 90).
        cs.ShouldContain("A* self = (A*)q;");
        cs.ShouldContain("B* self = (B*)q;");
        cs.ShouldContain("return A_get(self);");
    }

    [Fact]
    public void An_enum_member_can_be_valued_by_the_root_units_own_function()
    {
        var cs = EmitZig("""
            const Color = enum(u16) {
                red = base() + 1,
                green = maxOf(u8) - 5,
                blue,
                fn weight(self: Color) u16 {
                    return @intFromEnum(self) % 17;
                }
            };

            fn base() u16 {
                return 40;
            }

            fn maxOf(comptime T: type) T {
                return ~@as(T, 0);
            }

            const Box = struct {
                size: u16,
                const default_size = base() * 2;
            };

            pub fn main() u8 {
                const b = Box{ .size = Box.default_size };
                var total: u16 = base();
                total += @intFromEnum(Color.red) + @intFromEnum(Color.blue);
                total += Color.green.weight();
                total += b.size;
                return @truncate(total);
            }
            """);
        // Task #123: the root unit registers containers before pass 1 declares its functions, so `green = maxOf(u8) - 5`
        // declares `maxOf` early; the member's value is comptime and runs in the interpreter. Pass 1 reuses the early
        // declaration, so `base` (also called at runtime) is emitted once. zig returns 168.
        cs.ShouldContain("red = 41,");
        cs.ShouldContain("green = 250,");
        cs.ShouldContain("blue = 251,");
        (cs.Split("ushort @base()").Length - 1).ShouldBe(1);
    }

    [Fact]
    public void Std_mem_bytes_as_value_reads_and_writes_through_the_bytes()
    {
        var cs = EmitZig("""
            const std = @import("std");

            const P = extern struct { a: u16, b: u16 };

            pub fn main() u8 {
                var buf = [_]u8{ 1, 0, 2, 0 };
                const p = std.mem.bytesAsValue(P, &buf);
                p.b = 7;
                const lit = std.mem.bytesToValue(u32, "\x05\x00\x00\x01");
                const sl: []const u8 = buf[0..];
                const q = std.mem.bytesToValue(P, sl[0..4]);
                return @intCast(buf[2] * 10 + q.a + (lit >> 24) + (lit & 0xff));
            }
            """);
        // Task #126: std.mem.bytesAsValue / bytesToValue, curated like asBytes (their return type is reified through
        // `@Pointer`): a pointer cast of the bytes' data pointer, from a pointer to an array, a slice or a string literal;
        // bytesToValue reads through it. zig returns 77.
        cs.ShouldContain("P* p = (P*)buf;");
        cs.ShouldContain("uint lit = *(uint*)");
        cs.ShouldContain("P q = *(P*)");
    }

    [Fact]
    public void Std_mem_bytes_to_value_of_an_array_value_is_rejected()
    {
        // zig: `bytes: anytype` must be a pointer (`@typeInfo(B).pointer`); an array VALUE is a compile error there too.
        Should.Throw<Exception>(() => EmitZig("""
            const std = @import("std");
            pub fn main() u8 {
                const arr = [_]u8{ 1, 0, 2, 0 };
                return @truncate(std.mem.bytesToValue(u32, arr));
            }
            """)).Message.ShouldContain("expects a pointer to bytes or a byte slice");
    }

    [Fact]
    public void A_vector_shape_dotnet_cannot_hold_is_an_array_at_compile_time()
    {
        var cs = EmitZig("""
            inline fn iota(comptime n: usize) @Vector(n, u8) {
                comptime {
                    var out: [n]u8 = undefined;
                    for (&out, 0..) |*e, i| e.* = @intCast(i * 3);
                    return out;
                }
            }

            fn Box(comptime T: type) type {
                return struct {
                    v: T,
                    const Self = @This();
                    fn widen(self: *Self, lanes: @Vector(3, u8)) void {
                        _ = self;
                        _ = lanes;
                    }
                    fn get(self: Self) T {
                        return self.v;
                    }
                };
            }

            const P = struct { a: u8, b: u32 };

            pub fn main() u8 {
                const v = comptime iota(3);
                const arr: [3]u8 = v;
                const b = Box(u8){ .v = 40 };
                var wide: @FieldType(P, "b") = 70000;
                wide += 1;
                return arr[2] + arr[1] + b.get() + @as(u8, @intCast(wide % 7));
            }
            """);
        // Task #108 (std.meta.FieldEnum's `&std.simd.iota(u8, 3)`): a `@Vector(3, u8)` evaluated at compile time is held as a
        // `[3]u8`; the uncalled method taking one by value is not declared at all (its failure waits for a call, as zig
        // analyses it only when referenced); `@FieldType(P, "b")` is the field's type. zig returns 50.
        cs.ShouldContain("uint wide = 70000;");
        cs.ShouldNotContain("_widen(");
    }

    [Fact]
    public void A_vector_shape_dotnet_cannot_hold_is_still_rejected_at_runtime()
    {
        // The runtime array fallback is GitHub issue #127: at runtime the shape stays the loud cut.
        Should.Throw<Exception>(() => EmitZig("""
            inline fn iota(comptime n: usize) @Vector(n, u8) {
                comptime {
                    var out: [n]u8 = undefined;
                    for (&out, 0..) |*e, i| e.* = @intCast(i * 3);
                    return out;
                }
            }
            pub fn main() u8 {
                const v = iota(3);
                const arr: [3]u8 = v;
                return arr[2];
            }
            """)).Message.ShouldContain("dotcc lowers a vector to .NET's Vector64/128/256/512");
        // The same instance made at compile time first, then called at runtime: the call-graph check refuses it.
        Should.Throw<Exception>(() => EmitZig("""
            inline fn iota(comptime n: usize) @Vector(n, u8) {
                comptime {
                    var out: [n]u8 = undefined;
                    for (&out, 0..) |*e, i| e.* = @intCast(i * 3);
                    return out;
                }
            }
            pub fn main() u8 {
                const c = comptime iota(3);
                const v = iota(3);
                const a: [3]u8 = c;
                const b: [3]u8 = v;
                return a[1] + b[2];
            }
            """)).Message.ShouldContain("is called at runtime with a vector shape .NET vectors cannot hold");
    }

    [Fact]
    public void A_reified_method_whose_signature_does_not_lower_fails_when_called()
    {
        Should.Throw<Exception>(() => EmitZig("""
            fn Box(comptime T: type) type {
                return struct {
                    v: T,
                    const Self = @This();
                    fn widen(self: *Self, lanes: @Vector(3, u8)) void {
                        _ = self;
                        _ = lanes;
                    }
                };
            }
            pub fn main() u8 {
                var b = Box(u8){ .v = 40 };
                b.widen(.{ 1, 2, 3 });
                return b.v;
            }
            """)).Message.ShouldContain("dotcc lowers a vector to .NET's Vector64/128/256/512");
    }

    [Fact]
    public void A_nested_container_method_reads_its_enclosing_instance_lists_and_types()
    {
        var cs = EmitZig("""
            fn L(comptime E: type) type {
                return struct {
                    const names = @typeInfo(E).@"struct".field_names;
                    pub const Tag = enum { a, b };
                    pub const In = struct {
                        pub fn count() usize {
                            var n: usize = 0;
                            inline for (names) |_| n += 1;
                            return n;
                        }
                        pub fn pick() Tag {
                            return @field(Tag, "b");
                        }
                    };
                };
            }

            const S = struct { x: u8, y: u8, z: u8 };

            pub fn main() u8 {
                return @intCast(L(S).In.count() * 10 + @intFromEnum(L(S).In.pick()));
            }
            """);
        // Task #108 (std.MultiArrayList.Slice.set / swap): `inline for (names)` over the enclosing instance's
        // `const names = @typeInfo(E).@"struct".field_names;`, and `@field(Tag, "b")` with `Tag` its type const. zig returns 31.
        cs.ShouldContain("L__S__In_count()");
        cs.ShouldContain("L__S__In_pick()");
    }

    [Fact]
    public void A_range_capture_and_an_arithmetic_result_carry_their_declared_width()
    {
        var cs = EmitZig("""
            pub fn main() u8 {
                var total: u8 = 0;
                for (0..2) |i| total += @intCast(@typeInfo(@TypeOf(i * i)).int.bits);
                const x: u32 = 7;
                total += @typeInfo(@TypeOf(x + 1)).int.bits;
                const y: u8 = 3;
                total += @typeInfo(@TypeOf(y << 2)).int.bits;
                total += @typeInfo(@TypeOf(y *% y)).int.bits;
                return total;
            }
            """);
        // Task #132 (real std's `{d}` of `i`, `i * i`, `x + 1`: printIntAny asks `@typeInfo(T).int.bits`): a `for (0..n)` capture
        // is a usize; an arithmetic result takes its operands' width (equal widths, or one an integer literal); a shift keeps
        // its left operand's. zig returns 176 (64 + 64 + 32 + 8 + 8).
        cs.ShouldContain("total += (byte)64;");
        cs.ShouldContain("total += (byte)(32);");
        cs.ShouldContain("total += (byte)(8);");
    }

    [Fact]
    public void Arithmetic_over_operands_of_different_widths_has_the_wider_ones()
    {
        // zig's peer type of `u32 + u8` is u32, and of `u8 + i16` i16, which holds both.
        var cs = EmitZig("""
            pub fn main() u8 {
                const x: u32 = 7;
                const y: u8 = 3;
                const z: i16 = -3;
                const same: u8 = @typeInfo(@TypeOf(x + y)).int.bits;
                const signed: u8 = @typeInfo(@TypeOf(y + z)).int.bits;
                return same + signed;
            }
            """);
        cs.ShouldContain("byte same = 32;");
        cs.ShouldContain("byte signed = 16;");
    }

    [Fact]
    public void A_zig_hex_escape_takes_exactly_two_digits()
    {
        var cs = EmitZig("""
            pub fn main() u8 {
                const a = "ab\x00cd";
                const b = "\x41BC\u{e9}a";
                const c = "x\x41";
                var n: u32 = a.len * 10 + a[4] % 10;
                n += b.len * 3 + b[1] + b[3] + b[5] + c.len;
                return @truncate(n);
            }
            """);
        // Task #134, a silent miscompile: the shared (C) decoder's `\x` takes every following hex digit, so zig's
        // `"ab\x00cd"` decoded as `a b 0xCD` (len 3, zig 5). Each zig `\xNN` and `\u{…}` byte now reaches it as an octal
        // escape. zig returns 172.
        cs.ShouldContain("\"ab\\x00\\x63\\x64\\0\"u8");
        Should.Throw<Exception>(() => EmitZig("""
            pub fn main() u8 {
                const s = "\x4";
                return s[0];
            }
            """)).Message.ShouldContain("takes exactly two hex digits");
    }

    [Fact]
    public void Std_mem_slice_to_stops_at_the_end_value()
    {
        var cs = EmitZig("""
            const std = @import("std");
            pub fn main() u8 {
                var buf = [_]u8{ 7, 8, 0, 9 };
                const head = std.mem.sliceTo(&buf, 0);
                head[0] = 1;
                const sl: []const u8 = &[_]u8{ 3, 4, 5 };
                const tail = std.mem.sliceTo(sl, 5);
                const z: [*:0]const u8 = "hey";
                const m = std.mem.sliceTo(z, 0);
                return @intCast(head.len * 100 + buf[0] * 10 + tail.len + m.len * 3);
            }
            """);
        // Task #127: std.mem.sliceTo, curated like asBytes (its return type is reified through `@Pointer`): an array pointer
        // keeps its mutability, a slice is scanned within its length, a many-item pointer up to the `end` it is terminated
        // by. zig returns 221.
        cs.ShouldContain("Slice<byte> head = ZigMem.SliceTo<byte>(");
        cs.ShouldContain("ConstSlice<byte> tail = ZigMem.SliceTo<byte>(sl, 5);");
        cs.ShouldContain("ConstSlice<byte> m = ZigMem.SliceToSentinel<byte>(z, 0);");
    }

    [Fact]
    public void A_value_position_inline_for_unrolls_and_breaks_with_its_value()
    {
        var cs = EmitZig("""
            const E = enum(u8) { alpha, be, gamma };
            fn nameOf(e: E) ?[:0]const u8 {
                const names = @typeInfo(E).@"enum".field_names;
                const values = @typeInfo(E).@"enum".field_values;
                return inline for (names, values) |n, v| {
                    if (@intFromEnum(e) == v) break n;
                } else null;
            }
            pub fn main() u8 {
                return @intCast(nameOf(.alpha).?.len * 10 + nameOf(.gamma).?.len);
            }
            """);
        // Task #131 (std.enums.tagName: `return inline for (field_names, field_values) |f_name, f_value| { … break f_name; }
        // else null;`): the comptime-unrolled value loop; each copy's `break` fills the result and jumps past the `else`,
        // and a name captured from `field_names` meets the `?[:0]const u8` result as a slice. zig returns 55.
        cs.ShouldContain("__lv0_end:");
        cs.ShouldContain("\"alpha\\0\"u8");
        cs.ShouldContain("\"gamma\\0\"u8");
    }

    [Fact]
    public void Align_cast_passes_its_result_type_to_field_parent_ptr()
    {
        var cs = EmitZig("""
            const P = struct { a: u32, b: u8 };

            fn parentOf(b: *u8) *P {
                const p: *P = @alignCast(@fieldParentPtr("b", b));
                return p;
            }

            pub fn main() u8 {
                var x = P{ .a = 5, .b = 7 };
                const q = parentOf(&x.b);
                q.a += 1;
                return @intCast(x.a * 10 + q.b);
            }
            """);
        // Task #129 (std.fmt.count through std.Io.Writer.Discarding: `const d: *Discarding = @alignCast(@fieldParentPtr("writer",
        // w));`): `@alignCast` is the identity in dotcc, so the result type it is given is its operand's, which
        // `@fieldParentPtr` needs to name the parent. zig returns 67.
        cs.ShouldContain("P* p = (P*)((ulong)b - ");
    }

    [Fact]
    public void A_labeled_block_statement_is_left_by_break_to_its_end()
    {
        var cs = EmitZig("""
            fn grow(len: u32, want: u32) u32 {
                var out: u32 = len;
                if (len != want) realloc: {
                    if (want < len) {
                        out = want;
                        break :realloc;
                    }
                    out = want * 2;
                }
                return out;
            }

            fn scan(xs: []const u8) u32 {
                var hits: u32 = 0;
                for (xs) |x| {
                    blk: {
                        if (x == 0) break :blk;
                        if (x > 9) continue;
                        hits += x;
                    }
                    hits += 1;
                }
                return hits;
            }

            pub fn main() u8 {
                const a = grow(4, 4);
                const b = grow(8, 3);
                const c = grow(2, 5);
                const d = scan(&[_]u8{ 1, 0, 20, 3 });
                return @intCast(a + b + c + d);
            }
            """);
        // Task #130 (std.bit_set.DynamicBitSetUnmanaged.resize: `if (…) realloc: { … break :realloc; … }`): a labeled block
        // as a STATEMENT, its `break :lbl;` a goto past the body; an unlabeled `continue` inside still reaches the loop. zig
        // returns 24.
        cs.ShouldContain("goto __blk0_brk;");
        cs.ShouldContain("__blk0_brk:");
    }

    [Fact]
    public void A_while_else_statement_runs_its_else_only_when_the_condition_ends_the_loop()
    {
        var cs = EmitZig("""
            fn firstSet(masks: []const u8) ?usize {
                var offset: usize = 0;
                while (offset < masks.len) {
                    if (masks[offset] != 0) break;
                    offset += 1;
                } else return null;
                return offset;
            }

            fn sumPairs(n: u32) u32 {
                var total: u32 = 0;
                var i: u32 = 0;
                while (i < n) {
                    var j: u32 = 0;
                    while (j < i) {
                        j += 1;
                        if (j == 3) continue;
                        if (j == 5) break;
                        total += j;
                    } else total += 10;
                    i += 1;
                } else total += 100;
                return total;
            }

            pub fn main() u8 {
                const a = firstSet(&[_]u8{ 0, 0, 7, 1 }) orelse 99;
                const b = firstSet(&[_]u8{ 0, 0 }) orelse 9;
                return @intCast(a + b + sumPairs(4));
            }
            """);
        // Task #130 (std.bit_set.DynamicBitSetUnmanaged.findFirstSet: `while (…) { if (…) break; … } else return null;`):
        // the condition exits through a numbered flag, so a `break` skips the else and nested while-else loops do not
        // shadow each other. zig returns 158.
        cs.ShouldContain("__natural");
        cs.ShouldContain("if (Cond.B(__natural");
    }

    [Fact]
    public void A_decl_literal_behind_try_resolves_on_the_result_type()
    {
        var cs = EmitZig("""
            const Inner = struct {
                n: u32,
                pub fn init(n: u32) error{Bad}!Inner {
                    if (n > 100) return error.Bad;
                    return .{ .n = n * 2 };
                }
                pub fn plain(n: u32) Inner {
                    return .{ .n = n + 1 };
                }
            };

            const Outer = struct {
                inner: Inner,
                tag: u8,
                fn make(n: u32) !Outer {
                    return Outer{ .inner = try .init(n), .tag = 3 };
                }
            };

            pub fn main() !u8 {
                const o = try Outer.make(10);
                const p: Outer = .{ .inner = .plain(4), .tag = 1 };
                var q: Inner = try .init(1);
                q = try .init(2);
                const bad: u8 = if (Outer.make(500)) |_| 0 else |_| 7;
                return @intCast(o.inner.n + o.tag + p.inner.n + p.tag + q.n + bad);
            }
            """);
        // Task #130 (std.DynamicBitSet.initEmpty: `.unmanaged = try .initEmpty(allocator, bit_length)`): zig looks the
        // decl literal up through the error union its `try` unwraps. zig returns 40.
        cs.ShouldContain("inner = ErrUnion.Try(Inner_init(n))");
        cs.ShouldContain("Inner q = ErrUnion.Try(Inner_init(1));");
    }

    [Fact]
    public void An_array_container_var_is_a_pinned_global_and_a_comptime_slice_of_it_a_many_pointer()
    {
        var cs = EmitZig("""
            const Set = struct {
                len: usize = 0,
                masks: [*]u32 = empty_masks_ptr,

                var empty_masks_data = [_]u32{ 0, undefined };
                const empty_masks_ptr = empty_masks_data[1..2];

                fn header(self: Set) u32 {
                    return (self.masks - 1)[0];
                }
            };

            var counter: u32 = 5;

            pub fn main() u8 {
                const s: Set = .{};
                counter += 1;
                return @intCast(s.header() + s.len + counter);
            }
            """);
        // Task #130 (std.bit_set: `var empty_masks_data = [_]MaskInt{ 0, undefined };` and `const empty_masks_ptr =
        // empty_masks_data[1..2];` read by a `[*]MaskInt` field default): the var takes the pinned store a top-level
        // array global does, and comptime bounds make zig's `*[1]T`, whose pointer the field takes. zig returns 6.
        cs.ShouldContain("Set_empty_masks_data = Libc.GlobalArrayFrom<uint>");
        cs.ShouldContain("masks = new Slice<uint>(Set_empty_masks_data + 1");
    }

    [Fact]
    public void Catch_unreachable_over_a_void_error_union_is_a_statement()
    {
        var cs = EmitZig("""
            var hits: u8 = 0;

            fn bump(n: u8) error{Big}!void {
                if (n > 9) return error.Big;
                hits += n;
            }

            const S = struct {
                n: u8,
                fn reset(self: *S) void {
                    bump(self.n) catch unreachable;
                    self.n = 0;
                }
            };

            pub fn main() u8 {
                var s: S = .{ .n = 4 };
                s.reset();
                bump(3) catch unreachable;
                bump(20) catch {};
                return hits + s.n;
            }
            """);
        // Task #130 (std.bit_set.DynamicBitSetUnmanaged.deinit: `self.resize(allocator, 0, false) catch unreachable;`):
        // a void payload has no temp to bind (it had emitted `void __anf0 = …`, CS1547). zig returns 7.
        cs.ShouldNotContain("void __anf");
        cs.ShouldContain("throw new System.Diagnostics.UnreachableException");
    }

    [Theory]
    [InlineData("var n: u8 = 1;\n    while (n < 5) : (n += 1) {\n        blk: {\n            if (n == 2) continue :blk;\n        }\n    }\n    return n;", "`continue :blk` names a labeled block, not a loop")]
    [InlineData("var n: u8 = 1;\n    blk: {\n        if (n == 1) break :blk 5;\n        n += 1;\n    }\n    return n;", "':blk' is a block statement, whose value is void")]
    public void A_labeled_block_statement_refuses_what_zig_refuses(string body, string message)
    {
        // Task #130: zig rejects both ("continue outside of loop or labeled switch expression"; "incompatible types:
        // 'comptime_int' and 'void'"): a block is not a loop, and a block statement's value is void.
        Should.Throw<CompileException>(() => EmitZig("pub fn main() u8 {\n    " + body + "\n}\n")).Message.ShouldContain(message);
    }

    [Fact]
    public void Comptime_print_is_formatted_by_zigs_rules_while_lowering()
    {
        var cs = EmitZig("""
            const std = @import("std");
            const digest_len = 384;

            pub fn main() u8 {
                const a = std.fmt.comptimePrint("[{d:5}|{d:5}|{x:0>4}|{d:*^7}]", .{ @as(i32, 5), 5, @as(u8, 10), -12 });
                const b = std.fmt.comptimePrint("SHA-512/{d}{s:^5}{}", .{ digest_len, "ab", true });
                const c = std.fmt.comptimePrint("{[n]d:.2}{{}}", .{ .n = 7 });
                return @intCast(a.len + b.len + c.len);
            }
            """);
        // Task #128 (std.fmt.comptimePrint: its `*const [count(fmt, args):0]u8` return type needs the formatter run at compile
        // time before the call can bind): formatted while lowering, into the literal a spelled string lowers to. A signed
        // typed int shows `+` under a width, a comptime_int does not; alignment defaults right; a precision is ignored.
        cs.ShouldContain("Libc.L(\"[   +5|    5|000a|**-12**]\\0\"u8)");
        cs.ShouldContain("Libc.L(\"SHA-512/384 ab  true\\0\"u8)");
        cs.ShouldContain("Libc.L(\"7{}\\0\"u8)");
    }

    [Theory]
    [InlineData("var x: u8 = 3;\n    _ = &x;\n    const s = std.fmt.comptimePrint(\"{d}\", .{x});", "argument 0 is not a comptime-known")]
    [InlineData("const s = std.fmt.comptimePrint(\"{d} {d}\", .{5});", "too few arguments")]
    [InlineData("const s = std.fmt.comptimePrint(\"{d}\", .{ 5, 6 });", "unused argument 1 in '{d}'")]
    [InlineData("const s = std.fmt.comptimePrint(\"{}\", .{\"ab\"});", "cannot format a string with `{}`")]
    [InlineData("const s = std.fmt.comptimePrint(\"{d:\\xc3\\xa9>4}\", .{1});", "found a non-ASCII fill")]
    public void Comptime_print_refuses_what_zig_refuses(string decl, string message)
    {
        // Task #128: zig's own errors are "unable to resolve comptime value", "too few arguments", "unused argument in
        // '{d}'", "cannot format slice without a specifier" and "expected . or }, found 'é'".
        Should.Throw<CompileException>(() => EmitZig("const std = @import(\"std\");\npub fn main() u8 {\n    " + decl
            + "\n    return @intCast(s.len);\n}\n")).Message.ShouldContain(message);
    }

    [Fact]
    public void Field_attrs_fold_to_each_fields_spelled_alignment()
    {
        var cs = EmitZig("""
            const S = struct { a: u8, b: u32 align(8), c: u16 = 7 };

            pub fn main() u8 {
                var total: usize = 0;
                inline for (@typeInfo(S).@"struct".field_types, @typeInfo(S).@"struct".field_attrs) |T, attr| {
                    total += attr.@"align" orelse @alignOf(T);
                }
                const spelled = @typeInfo(S).@"struct".field_attrs[1].@"align".?;
                return @intCast(total * 10 + spelled);
            }
            """);
        // Task #108 (std.MultiArrayList's `field_attrs` walk, `f_attrs.@"align" orelse @alignOf(f_type)`): each entry's
        // `.@"align"` is the spelled `align(N)` or null, folded while lowering. zig returns 118.
        cs.ShouldContain("total += (default(ulong?) ?? 1UL);");
        cs.ShouldContain("total += ((ulong?)8UL ?? 4UL);");
    }

    [Fact]
    public void An_untyped_named_literal_has_an_anonymous_struct_type()
    {
        var cs = EmitZig("""
            const S = struct {
                const sizes = blk: {
                    var a: [2]usize = .{ 1, 2 };
                    a[0] = 5;
                    break :blk .{ .bytes = a, .n = 3 };
                };
            };

            pub fn main() u8 {
                var total: usize = S.sizes.n;
                for (S.sizes.bytes) |b| total += b;
                return @intCast(total + S.sizes.bytes[0]);
            }
            """);
        // Task #108 (std.MultiArrayList's unannotated `const sizes = blk: { … break :blk .{ .bytes = …, … }; }`): zig
        // gives the literal an anonymous struct type of its fields; a runtime walk of its array field goes through
        // Unsafe.AsPointer, since a static's fixed buffer does not decay outside `fixed` (CS1666). zig returns 15.
        cs.ShouldContain("struct Anon__0");
        cs.ShouldContain("public unsafe fixed ulong bytes[2];");
        cs.ShouldContain("Unsafe.AsPointer(ref S__sizes__static.bytes[0])");
    }

    [Fact]
    public void A_comptime_int_block_const_meets_a_typed_peer_at_its_width()
    {
        var cs = EmitZig("""
            const S = struct {
                const init_capacity: comptime_int = init: {
                    var max: comptime_int = 1;
                    for ([_]u8{ 2, 8, 4 }) |x| max = @max(max, x);
                    break :init @max(1, 64 / max);
                };
                fn grow(minimum: usize) usize {
                    return minimum +| (minimum / 2 + init_capacity);
                }
            };

            pub fn main() u8 {
                return @intCast(S.grow(10));
            }
            """);
        // Task #108 (std.MultiArrayList's `const init_capacity: comptime_int = init: { … }` in `minimum +| (minimum / 2
        // + init_capacity)`): the evaluated block is the literal, not a 128-bit static. zig returns 23.
        cs.ShouldContain("ZigMath.SatAdd(minimum, minimum / (ulong)(2) + (ulong)(8))");
    }

    [Fact]
    public void An_inline_for_walks_arrays_in_lockstep_with_a_comptime_list()
    {
        var cs = EmitZig("""
            const E = enum(u8) { a, b, c };

            fn weight(comptime e: E) u32 {
                return switch (e) {
                    .a => 1,
                    .b => 10,
                    .c => 100,
                };
            }

            const D = struct { x: u64, y: u64 };

            pub fn main() u8 {
                const in = [_]u32{ 1, 2, 3 };
                var out: [3]u32 = undefined;
                inline for (in, &out, [_]type{ u8, u16, u32 }) |x, *o, t| {
                    o.* = x * @sizeOf(t);
                }
                var total: u32 = out[0] + out[1] + out[2];
                inline for (0..3) |i| {
                    const e = @as(E, @enumFromInt(i));
                    total += weight(e);
                }
                return @intCast(total + @bitSizeOf(D) / 8);
            }
            """);
        // Task #108 (std.MultiArrayList.Slice.subslice's `inline for (s.ptrs, &ptrs, field_types) |in, *out, field_type|`):
        // each copy binds an array element by value or `*` pointer beside the comptime type; an enum const folded from
        // the index is a comptime argument; a struct of uniform scalars has an exact `@bitSizeOf`. zig returns 144.
        cs.ShouldContain("uint* o = &@out[0];");
        cs.ShouldContain("total += weight__2();");
        cs.ShouldContain("(128 / 8)");
    }

    [Theory]
    [InlineData("const N = struct { a: u8, b: u32 };\npub fn main() u8 {\n    return @intCast(@bitSizeOf(N));\n}\n", "only a scalar")]
    [InlineData("const S = struct { a: u8 = 1 };\npub fn main() u8 {\n    const p = @typeInfo(S).@\"struct\".field_attrs[0].default_value_ptr;\n    return if (p == null) 0 else 1;\n}\n", "default_value_ptr")]
    public void Field_attrs_and_bit_size_stay_loud_where_dotcc_cannot_be_exact(string source, string message)
    {
        // Task #108: a struct of mixed field sizes may be laid out differently by zig (reordered) and dotcc, so its
        // `@bitSizeOf` stays the S7 cut; a defaulted field's pointer to its comptime default is not modeled.
        Should.Throw<Exception>(() => EmitZig(source)).Message.ShouldContain(message);
    }

    [Fact]
    public void A_type_const_reads_a_nested_structs_fields_before_its_body_registers()
    {
        var cs = EmitZig("""
            fn Mal(comptime T: type) type {
                const names = @typeInfo(T).@"struct".field_names;
                return struct {
                    len: usize = names.len,
                };
            }

            fn Custom(comptime K: type, comptime V: type, comptime store_hash: bool) type {
                return struct {
                    entries: DataList = .{},
                    pub const Data = struct {
                        hash: Hash,
                        key: K,
                        value: V,
                    };
                    pub const DataList = Mal(Data);
                    pub const Hash = if (store_hash) u32 else void;
                };
            }

            pub fn main() u8 {
                const a: Custom(u32, u16, false) = .{};
                const b: Custom(u32, u16, true) = .{};
                return @intCast(a.entries.len * 10 + b.entries.len);
            }
            """);
        // Task #135 (std.array_hash_map's `DataList = std.MultiArrayList(Data)` over `Data { hash: Hash, … }`, with `Hash`
        // declared after both): the nested body registers on first demand, and the type const it names resolves on
        // demand too. zig returns 33.
        cs.ShouldContain("new Mal__Custom__u32_u16_0__Data { len = ");
        cs.ShouldContain("struct Mal__Custom__u32_u16_1__Data");
    }

    [Fact]
    public void Void_fields_static_alloc_calls_and_exhaustive_returning_switches()
    {
        var cs = EmitZig("""
            const Header = struct {
                n: u8,
                fn alloc(n: u8) Header {
                    return .{ .n = n };
                }
            };

            const Kind = enum { a, b, c };

            fn size(k: Kind) usize {
                switch (k) {
                    .a => return 1,
                    .b => return 2,
                    .c => return 4,
                }
            }

            fn Box(comptime T: type, comptime keep: bool) type {
                return struct {
                    tag: Tag,
                    val: T,
                    const Tag = if (keep) u32 else void;
                    fn same(self: @This(), t: Tag) bool {
                        return self.tag == t;
                    }
                    fn pick(self: @This(), other: T) T {
                        return if (keep) self.val else other;
                    }
                };
            }

            pub fn main() u8 {
                const h = Header.alloc(5);
                var b: Box(u8, false) = .{ .tag = {}, .val = 7 };
                b.tag = {};
                const c: Box(u8, true) = .{ .tag = 9, .val = 1 };
                var total: usize = h.n + size(.c) + @sizeOf(void) + @bitSizeOf(void);
                if (b.same({})) total += 10;
                if (c.same(9)) total += 100;
                total += b.pick(20) + c.pick(20);
                return @intCast(total + b.val + c.val);
            }
            """);
        // Task #135 (std.array_hash_map shapes): `Header.alloc(n)` is a static call, not an allocator method; an enum
        // switch whose prongs all return gets an unreachable default for C#; `@sizeOf(void)` / `@bitSizeOf(void)` are 0;
        // `void == void` is true; a store to a `void` field keeps only its effects; a comptime bool seed picks an arm.
        // zig returns 148.
        cs.ShouldContain("Header h = Header_alloc(5);");
        cs.ShouldContain("ulong total = h.n + size(Kind.c) + 0UL + (ulong)(0);");
        cs.ShouldContain("internal static CBool Box__u8_0_same(Box__u8_0 self)\n    {\n        return true;");
    }

    [Fact]
    public void Unsigned_element_field_and_deref_reads_divide_with_slash_and_percent()
    {
        var cs = EmitZig("""
            const Box = struct { n: u16 };

            pub fn main() u8 {
                var out = [_]u16{ 0, 0x1e9, 3 };
                _ = &out;
                const e: []const u8 = "a7";
                var b = Box{ .n = 47 };
                _ = &b;
                const p = &b;
                return @intCast((out[1] & 0xff) % 10 + (e[1] - '0') % 10 + p.n % 10 + b.n / 7 + p.*.n % 3);
            }
            """);
        // Task #136 (std.base64 and std.unicode shapes): an index, field or deref read keeps its declared
        // unsigned zig type, so `%` and `/` over it are not refused as signed. zig returns 25.
        cs.ShouldContain("return (byte)((@out[1] & 255) % 10 + (55 - 48) % 10 + p->n % 10 + b.n / 7 + (*p).n % 3);");
    }

    [Fact]
    public void A_signed_element_read_is_still_refused_under_percent()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            pub fn main() u8 {
                var a = [_]i32{ -7, 2 };
                _ = &a;
                return @intCast(@abs(a[0] % 3));
            }
            """));
        // Task #136: zig rejects `%` on a runtime `i32` element; the declared type now reaches the check.
        ex.Message.ShouldContain("signed integers and floats must use @rem or @mod");
    }

    [Fact]
    public void Bytes_as_slice_reads_an_array_pointer_or_a_slice_as_wider_elements()
    {
        var cs = EmitZig("""
            const std = @import("std");
            pub fn main() u8 {
                var raw = [_]u8{ 1, 0, 2, 0, 3, 0, 4, 0 };
                const words = std.mem.bytesAsSlice(u16, &raw);
                words[1] = 7;
                const view = std.mem.bytesAsSlice(u32, raw[0..]);
                const b = [_]u8{ 1, 0, 2, 0, 3, 0 };
                const s = std.mem.bytesAsSlice(u16, &b);
                return @intCast(s.len * 10 + s[2] + raw[2] + view.len + (view[0] >> 16));
            }
            """);
        // Task #137: std.mem.bytesAsSlice(T, bytes) is curated (its return type is reified through `@Pointer`); the
        // length is `bytes.len / @sizeOf(T)`, and a slice built in place gives its own parts. zig returns 49.
        cs.ShouldContain("Slice<ushort> words = new Slice<ushort>((ushort*)raw, 8UL / ((ulong)(sizeof(ushort))));");
        cs.ShouldContain("Slice<uint> view = new Slice<uint>((uint*)(raw + 0), (8UL - (ulong)0) / ((ulong)(sizeof(uint))));");
        cs.ShouldContain("ConstSlice<ushort> s = new ConstSlice<ushort>((ushort*)root__anon0, 6UL / ((ulong)(sizeof(ushort))));");
    }

    [Fact]
    public void Byte_view_calls_evaluate_a_side_effecting_slice_once()
    {
        var cs = EmitZig("""
            const std = @import("std");
            var calls: u8 = 0;
            var store = [_]u8{ 5, 0, 6, 0 };
            var halves = [_]u16{ 0x0102, 0x0304 };
            fn bytes() []u8 {
                calls += 1;
                return store[0..];
            }
            fn words() []u16 {
                calls += 1;
                return halves[0..];
            }
            pub fn main() u8 {
                const w = std.mem.bytesAsSlice(u16, bytes());
                const b = std.mem.sliceAsBytes(words());
                return @intCast(w.len * 10 + w[1] + b.len + b[3] + calls * 20);
            }
            """);
        // Task #137: a call as the slice operand of bytesAsSlice / sliceAsBytes is hoisted to a temp, so it runs once
        // (sliceAsBytes read `.Ptr` and `.Len` off the call separately before). zig returns 73.
        cs.ShouldContain("Slice<byte> __anf0 = bytes();\n        Slice<ushort> w = new Slice<ushort>((ushort*)__anf0.Ptr, __anf0.Len / ((ulong)(sizeof(ushort))));");
        cs.ShouldContain("Slice<ushort> __anf1 = words();\n        Slice<byte> b = new Slice<byte>((byte*)__anf1.Ptr, __anf1.Len * ((ulong)(sizeof(ushort))));");
    }

    [Fact]
    public void A_u64_comptime_argument_past_i64_keys_and_seeds_a_type_returning_generic()
    {
        var cs = EmitZig("""
            fn Hash(comptime T: type, comptime prime: T, comptime offset: T) type {
                return struct {
                    value: T = offset,
                    const top: T = offset >> 60;
                    fn high() bool {
                        return offset > 0x8000000000000000;
                    }
                    fn mix(self: *@This(), b: u8) void {
                        self.value ^= b;
                        self.value *%= prime;
                    }
                };
            }
            const A = Hash(u64, 0x100000001b3, 0xcbf29ce484222325);
            const B = Hash(u64, 3, 0xffffffffffffffff);
            pub fn main() u8 {
                var a: A = .{};
                a.mix('a');
                var b: B = .{};
                b.mix(1);
                const t: u8 = @intCast(A.top);
                return @as(u8, @truncate(a.value)) +% t +% @as(u8, @intFromBool(A.high())) +% @as(u8, @truncate(b.value >> 56));
            }
            """);
        // Task #139 (std.hash.Fnv1a_64 = Fnv1a(u64, 0x100000001b3, 0xcbf29ce484222325)): a `u64` comptime argument past
        // i64 is read by the interpreter, keys the instance by its unsigned value and is spelled back unsigned
        // wherever the body reads it, in comparisons and shifts too (the shift is a constant, so it is its value). zig returns 152.
        cs.ShouldContain("Hash__u64_1099511628211_14695981039346656037 a = new Hash__u64_1099511628211_14695981039346656037 { value = 14695981039346656037UL };");
        cs.ShouldContain("Hash__u64_3_18446744073709551615 b = new Hash__u64_3_18446744073709551615 { value = 18446744073709551615UL };");
        cs.ShouldContain("byte t = (byte)12UL;");
        cs.ShouldContain("return ((CBool)(14695981039346656037UL > 9223372036854775808UL));");
    }

    [Fact]
    public void Curated_array_list_insert_slice_takes_an_index_and_a_slice()
    {
        var cs = EmitZig("""
            const std = @import("std");
            pub fn main() !u8 {
                var buf: [256]u8 = undefined;
                var fba = std.heap.FixedBufferAllocator.init(&buf);
                const gpa = fba.allocator();
                var l: std.ArrayList(u16) = .empty;
                defer l.deinit(gpa);
                try l.appendSlice(gpa, &.{ 1, 5 });
                try l.insertSlice(gpa, 1, &.{ 2, 3, 4 });
                try l.insertSlice(gpa, 0, &.{0});
                try l.insertSlice(gpa, l.items.len, &.{ 6, 7 });
                const more = [_]u16{ 8, 9 };
                try l.insertSlice(gpa, 8, &more);
                var acc: u16 = 0;
                for (l.items) |v| acc = acc * 3 +% v;
                return @truncate(acc +% @as(u16, @intCast(l.items.len)));
            }
            """);
        // Task #138: `list.insertSlice(gpa, i, items)` maps onto the runtime ZigList, its slice argument coerced as
        // appendSlice's is (an anonymous list literal's address, `&arr`). zig returns 175.
        cs.ShouldContain("_ = ErrUnion.Try(l.InsertSlice(ZigAlloc.FbaAllocator(&fba), 1, new ConstSlice<ushort>(root__anon1, 3UL), 1));");
        cs.ShouldContain("_ = ErrUnion.Try(l.InsertSlice(ZigAlloc.FbaAllocator(&fba), l.Items.Len, new ConstSlice<ushort>(root__anon3, 2UL), 1));");
    }

    [Fact]
    public void An_else_less_if_prong_over_an_expression_folds_or_lowers_to_an_if()
    {
        var cs = EmitZig("""
            const Kind = enum { one, many, slice };
            fn check(comptime k: Kind, comptime n: u8) u8 {
                switch (k) {
                    .slice => {},
                    .one => if (n > 3) @compileError("n too big"),
                    .many => if (n == 0) @compileError("n is zero"),
                }
                return n;
            }
            fn inc(p: *u8) void {
                p.* += 2;
            }
            fn count(v: u8, hits: *u8) void {
                switch (v) {
                    0 => {},
                    1 => if (hits.* < 10) inc(hits),
                    else => if (v > 5) inc(hits),
                }
            }
            pub fn main() u8 {
                var hits: u8 = 0;
                for ([_]u8{ 0, 1, 7, 3, 9, 1 }) |v| count(v, &hits);
                return check(.one, 2) + check(.many, 5) + hits;
            }
            """);
        // Task #141 (std.mem.ReverseIterator's `.one => if (…) @compileError("…"),`): a comptime subject keeps the
        // prong's expression or nothing, so the untaken @compileError never fires; a runtime subject gets an else-less
        // `if`. zig returns 15.
        cs.ShouldContain("case 1:\n                if (*hits < 10)\n                    inc(hits);\n                break;");
        cs.ShouldContain("default:\n                if (v > 5)\n                    inc(hits);\n                break;");
        cs.ShouldContain("internal static byte check__0_2()\n    {\n        return 2;");
    }

    [Fact]
    public void An_else_less_if_prong_fires_its_compile_error_when_the_condition_holds()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            const Kind = enum { one, many, slice };
            fn check(comptime k: Kind, comptime n: u8) u8 {
                switch (k) {
                    .slice => {},
                    .one => if (n > 3) @compileError("n too big"),
                    .many => if (n == 0) @compileError("n is zero"),
                }
                return n;
            }
            fn inc(p: *u8) void {
                p.* += 2;
            }
            fn count(v: u8, hits: *u8) void {
                switch (v) {
                    0 => {},
                    1 => if (hits.* < 10) inc(hits),
                    else => if (v > 5) inc(hits),
                }
            }
            pub fn main() u8 {
                var hits: u8 = 0;
                for ([_]u8{ 0, 1, 7, 3, 9, 1 }) |v| count(v, &hits);
                return check(.one, 5) + hits;
            }
            """));
        // Task #141: `check(.one, 5)` selects `.one => if (n > 3) @compileError("n too big")`, as zig reports.
        ex.Message.ShouldContain("n too big");
    }

    [Fact]
    public void A_catch_capture_arm_returns_a_value_if()
    {
        var cs = EmitZig("""
            const E = error{ Big, Odd };
            fn f(x: u8) E!u8 {
                if (x > 30) return error.Big;
                if (x % 2 == 1) return error.Odd;
                return x;
            }
            fn g(x: u8) u8 {
                const v = f(x) catch |e| return if (e == error.Big) 7 else 8;
                return v + 1;
            }
            pub fn main() u8 {
                return g(40) + g(3) * 2 + g(10) * 3;
            }
            """);
        // Task #146: `catch |e| return if (c) a else b` is the condition, then one of two returns. The arms are BoolOr,
        // so a following `catch` never lands inside them (an RhsExpr arm broke every `x catch …`). zig returns 56.
        cs.ShouldContain("ushort e = __cf.Code;\n            if (e == 1)\n                return 7;\n            else\n                return 8;");
    }

    [Fact]
    public void Blake3_shapes_late_consts_cast_bounds_many_pointer_slices_and_array_copies()
    {
        var cs = EmitZig("""
            const Chunk = struct {
                buf: [Hasher.block_length]u8,
                len: u8,
            };
            const Hasher = struct {
                pub const block_length = 4;
                chunk: Chunk,
            };
            fn sum2(p: [*]const u8) u32 {
                const q = p[2..];
                const w = q[0..2];
                return @as(u32, w[0]) + w[1];
            }
            fn rotate(v: *[3]u8) void {
                const t: [3]u8 = v.*;
                v[0] = t[2];
                v[1] = t[0];
                v[2] = t[1];
            }
            pub fn main() u8 {
                const h = Hasher{ .chunk = .{ .buf = .{ 1, 2, 3, 4 }, .len = 4 } };
                const bytes = [_]u8{ 1, 2, 3, 4, 5 };
                const p: [*]const u8 = &bytes;
                var n: u64 = 1;
                _ = &n;
                const head = bytes[0..@intCast(n)];
                const tail = bytes[@intCast(n)..];
                var a = [_]u8{ 1, 2, 3 };
                rotate(&a);
                const total = h.chunk.buf.len + h.chunk.buf[3] + sum2(p) + sum2(p + 1) + head.len + tail.len * 2 + a[0] * 3;
                return @intCast(total);
            }
            """);
        // Task #140 (std.crypto.blake3): a field extent reads a const of a struct declared LATER (`Chunk { buf:
        // [Hasher.block_length]u8 }`); `@intCast` slice bounds lower at their `usize` result location; `p[lo..]` over a
        // many-item pointer is the pointer advanced by `lo`; `const t: [3]u8 = v.*;` copies through the pointer.
        // zig returns 42.
        cs.ShouldContain("public unsafe fixed byte buf[4];");
        cs.ShouldContain("byte* q = p + 2;");
        cs.ShouldContain("ConstSlice<byte> tail = new ConstSlice<byte>(root__anon0 + (ulong)n, 5UL - (ulong)(ulong)n);");
        cs.ShouldContain("byte* t = stackalloc byte[3];");
    }

    [Fact]
    public void An_open_slice_of_a_single_item_pointer_is_refused()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            fn f(p: *u8) u8 {
                const q = p[1..];
                return q[0];
            }
            pub fn main() u8 {
                var x: u8 = 3;
                return f(&x);
            }
            """));
        // Task #140: only a many-item pointer slices open-ended; zig says "slice of single-item pointer must be bounded".
        ex.Message.ShouldContain("slice of single-item pointer must be bounded");
    }

    [Fact]
    public void A_lazy_module_value_const_aliased_by_name_resolves()
    {
        // Task #140 (std.crypto.blake3's `const max_simd_degree = simd_degree;`): a bare-name const recorded as a
        // declaration alias is followed on a value read, into an array extent and an expression. zig returns 16.
        var dir = Path.Combine(Path.GetTempPath(), $"dotcc-zigalias-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "m.zig"), "fn pick(comptime T: type) ?comptime_int {\n    return if (@sizeOf(T) == 4) 8 else null;\n}\nconst deg = pick(u32) orelse 1;\nconst max_deg = deg;\nconst max_or_2 = if (max_deg > 2) max_deg else 2;\npub fn f() usize {\n    var a: [max_or_2]u8 = undefined;\n    _ = &a;\n    return a.len + max_deg;\n}\n");
            var main = Path.Combine(dir, "main.zig");
            File.WriteAllText(main, "const m = @import(\"m.zig\");\npub fn main() u8 {\n    return @intCast(m.f());\n}\n");
            var cs = Compiler.EmitCSharp(new[] { main });
            cs.ShouldContain("byte* a = stackalloc byte[8];");
            cs.ShouldContain("return 8UL + 8UL;");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_capture_switch_in_a_sub_expression_folds_over_a_comptime_abs()
    {
        var cs = EmitZig("""
            fn log2(comptime x: comptime_int) comptime_int {
                var n: comptime_int = 0;
                var v = x;
                while (v > 1) : (v >>= 1) n += 1;
                return n;
            }
            fn bitsFor(comptime from: comptime_int, comptime to: comptime_int) u16 {
                return @as(u16, @intFromBool(from < 0)) + switch (if (from < 0) @max(@abs(from) - 1, to) else to) {
                    0 => 0,
                    else => |pos_max| 1 + log2(pos_max),
                };
            }
            pub fn main() u8 {
                return @intCast(bitsFor(-1, 1) * 10 + bitsFor(0, 9) + bitsFor(0, 0) * 100);
            }
            """);
        // Task #143 (std.math.IntFittingRange, behind std.math.sign): `@abs` of a comptime_int folds to its magnitude, so
        // the switch over `if (from < 0) @max(@abs(from) - 1, to) else to` folds and binds its `|pos_max|` capture.
        // zig returns 24.
        cs.ShouldContain("return unchecked((ushort)(unchecked((ushort)unchecked((int)((CBool)((System.Int128)0UL < 0)))) + (1 + (System.Int128)3UL)));");
    }

    [Fact]
    public void Int_from_float_of_an_integer_is_refused()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            pub fn main() u8 {
                var x: i32 = 5;
                _ = &x;
                const y: i32 = @intFromFloat(x);
                return @intCast(y);
            }
            """));
        // Task #143: zig says "expected float type, found 'i32'" where a C# cast would have converted silently.
        ex.Message.ShouldContain("expected float type");
    }

    [Fact]
    public void Vectors_store_through_an_array_view_and_widen_their_lanes()
    {
        var cs = EmitZig("""
            fn total(v: @Vector(8, u16)) u16 {
                return @reduce(.Add, v);
            }
            pub fn main() u8 {
                var buf = [_]u16{ 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                const small: @Vector(8, u8) = .{ 1, 2, 3, 4, 5, 6, 7, 250 };
                const v: @Vector(8, u16) = .{ 10, 20, 30, 40, 1, 1, 1, 1 };
                buf[2..][0..8].* = v;
                buf[10..][0..2].* = .{ 7, 9 };
                const w = total(small);
                var sum: u16 = 0;
                for (buf) |x| sum += x;
                return @intCast((sum + w) % 256);
            }
            """);
        // Task #144 (std.unicode.utf8ToUtf16LeImpl): `dest[i..][0..N].* = v;` stores the vector's lanes, `.{ a, b }` into
        // such a view lowers at the viewed array type, and a `@Vector(8, u8)` widens to the `@Vector(8, u16)` parameter.
        // zig returns 142.
        cs.ShouldContain("ZigVec.Store(v, new Slice<ushort>(new Slice<ushort>(buf + 2, 12UL - (ulong)2).Ptr + 0, (ulong)(8 - 0)).Ptr);");
        cs.ShouldContain("ushort w = total(ZigVec.Widen128(small, (ushort)0));");
    }

    [Fact]
    public void A_unions_tag_type_is_its_tag_enum_and_the_union_coerces_to_it()
    {
        var cs = EmitZig("""
            const U = union(enum) { a: u8, b: u16, c };
            fn Tag(comptime T: type) type {
                return switch (@typeInfo(T)) {
                    .@"enum" => |info| info.tag_type,
                    .@"union" => |info| info.tag_type orelse @compileError("no tag"),
                    else => @compileError("bad"),
                };
            }
            fn activeTag(u: anytype) Tag(@TypeOf(u)) {
                return @as(Tag(@TypeOf(u)), u);
            }
            const Kind = enum(u8) { small = 3, big = 7 };
            const W = union(Kind) { small: u8, big: u32 };
            pub fn main() u8 {
                const x: U = .{ .b = 5 };
                const y: U = .c;
                const t = activeTag(x);
                const k = activeTag(W{ .big = 9 });
                return @intFromEnum(k) * 20 + @as(u8, @intFromEnum(t)) * 10 + @intFromEnum(activeTag(y)) + @as(u8, @intFromBool(t == .b));
            }
            """);
        // Task #142 (std.meta.Tag / activeTag): `@typeInfo(U).@"union".tag_type orelse @compileError(…)` in a type position
        // is the tag enum (the synthesized `U_Tag`, or `Kind` for `union(Kind)`), and `@as(Tag(U), u)` reads the active
        // tag. zig returns 153.
        cs.ShouldContain("internal static U_Tag activeTag__U(U u)\n    {\n        return (U_Tag)u.__tag;");
        cs.ShouldContain("Kind k = activeTag__W(new W { __tag = Kind.big, __payload = new W_Payload { big = 9 } });");
    }

    [Fact]
    public void An_untagged_unions_tag_type_takes_the_orelse_fallback()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            const V = union { a: u8, b: u16 };
            fn Tag(comptime T: type) type {
                return switch (@typeInfo(T)) {
                    .@"union" => |info| info.tag_type orelse @compileError("no tag"),
                    else => @compileError("bad"),
                };
            }
            pub fn main() u8 {
                const t: Tag(V) = undefined;
                _ = t;
                return 0;
            }
            """));
        // Task #142: an untagged union is a union to @typeInfo, with a null tag_type, so the fallback's @compileError fires
        // (zig: "error: no tag").
        ex.Message.ShouldContain("no tag");
    }

    [Fact]
    public void A_switched_type_info_payload_binds_and_reifies_a_many_pointer()
    {
        var cs = EmitZig("""
            fn Rev(comptime T: type) type {
                const ptr = switch (@typeInfo(T)) {
                    .pointer => |p| p,
                    else => @compileError("expected a pointer"),
                };
                switch (ptr.size) {
                    .slice => {},
                    .one => if (@typeInfo(ptr.child) != .array) @compileError("expected an array"),
                    .many, .c => @compileError("bad size"),
                }
                const Element = ptr.child;
                const Pointer = @Pointer(.many, ptr.attrs, Element, null);
                return struct {
                    ptr: Pointer,
                    index: usize,
                    pub fn next(self: *@This()) ?Element {
                        if (self.index == 0) return null;
                        self.index -= 1;
                        return self.ptr[self.index];
                    }
                };
            }
            fn rev(slice: anytype) Rev(@TypeOf(slice)) {
                return .{ .ptr = slice.ptr, .index = slice.len };
            }
            pub fn main() u8 {
                const s: []const u8 = "abc";
                var it = rev(s);
                var n: u8 = 0;
                while (it.next()) |c| n = n * 3 + (c - 'a');
                return n;
            }
            """);
        // Task #147 (std.mem.ReverseIterator): `const ptr = switch (@typeInfo(T)) { .pointer => |p| p, … };` binds the
        // payload, `switch (ptr.size)` folds with its else-less `if … @compileError` prong, and
        // `@Pointer(.many, ptr.attrs, Element, null)` reifies the field type. zig returns 21.
        cs.ShouldContain("return new Rev____const_unsigned_char { ptr = slice.Ptr, index = slice.Len };");
        cs.ShouldContain("public unsafe byte* ptr;");
    }

    [Fact]
    public void Ptr_and_len_read_through_a_pointer_to_an_array()
    {
        var cs = EmitZig("""
            fn first(p: anytype) u8 {
                const q = p.ptr;
                return q[0] + q[2] + @as(u8, @intCast(p.len));
            }
            pub fn main() u8 {
                var a = [_]u8{ 5, 6, 7 };
                const b = [_]u8{ 10, 20, 30, 40 };
                return first(&a) + first(&b);
            }
            """);
        // Task #147: `p.ptr` of a `*[N]T` is the many-item pointer to its first element, `p.len` its count. zig returns 59.
        cs.ShouldContain("byte* q = (byte*)p;");
    }

    [Fact]
    public void A_vector_shifts_by_a_splatted_count_inside_a_type_returning_generic()
    {
        var cs = EmitZig("""
            fn Rot(comptime T: type) type {
                return struct {
                    fn rotr(x: T, ar: u5) T {
                        const C = @typeInfo(T).vector.child;
                        if (@typeInfo(C).int.bits != 32) @compileError("expected u32 lanes");
                        return (x >> @splat(ar)) | (x << @splat(1 +% ~ar));
                    }
                };
            }
            pub fn main() u8 {
                const V = @Vector(8, u32);
                const v: V = .{ 1, 0x80000000, 3, 0xF0, 5, 6, 7, 8 };
                const r = Rot(V).rotr(v, 4);
                const w = v + @as(V, @splat(1));
                return @truncate(r[0] >> 24 ^ r[3] ^ w[1] >> 24 ^ r[7]);
            }
            """);
        // Task #148 (std.math.rotr over a vector): `@typeInfo(T).vector.child` reads the lane type, whose `.int.bits` is 32;
        // a `@splat(n)` shift amount is the one scalar count every lane shifts by, and `@as(V, @splat(1))` fills the lanes.
        // zig returns 159.
        cs.ShouldContain("return x >> (int)ar | x << (int)(byte)(1 + (byte)(~ar & 31) & 31);");
        cs.ShouldContain("System.Runtime.Intrinsics.Vector256<uint> r = Rot__v8_u32_rotr(v, 4);");
        cs.ShouldContain("System.Runtime.Intrinsics.Vector256<uint> w = v + (System.Runtime.Intrinsics.Vector256<uint>)System.Runtime.Intrinsics.Vector256.Create((uint)1);");
    }

    [Theory]
    [InlineData("const w = v + @splat(1);", "an operand of a binary operator has none")]
    [InlineData("const w = @splat(1) + v;", "an operand of a binary operator has none")]
    [InlineData("const w: V = v | @splat(8);", "an operand of a binary operator has none")]
    [InlineData("const n: u5 = 2; const w: V = @splat(v[0]) << @splat(n);", "the shifted operand has none")]
    public void A_splat_operand_without_a_result_type_is_rejected(string line, string why)
    {
        var ex = Should.Throw<CompileException>(() => EmitZig(
            "pub fn main() u8 {\n" +
            "    const V = @Vector(4, u32);\n" +
            "    const v: V = .{ 1, 2, 3, 4 };\n" +
            "    " + line + "\n" +
            "    return @truncate(w[1]);\n" +
            "}\n"));
        // Task #148: zig gives `@splat` a result type only at a typed location or as a shift AMOUNT; beside a vector in any
        // other operator it has none (zig: "@splat must have a known result type").
        ex.Message.ShouldContain("@splat must have a known result type");
        ex.Message.ShouldContain(why);
    }

    [Fact]
    public void A_splat_shift_amount_of_a_scalar_is_rejected()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            pub fn main() u8 {
                const x: u32 = 5;
                const n: u5 = 1;
                return @truncate(x << @splat(n));
            }
            """));
        // Task #148: a scalar's shift amount is a `Log2Int(T)` integer, not a vector, so a `@splat` has no vector to fill
        // (zig: "expected array or vector type, found 'u5'").
        ex.Message.ShouldContain("a `@splat` shift amount needs a vector to shift");
    }

    [Fact]
    public void A_comptime_optional_int_function_folds_and_its_null_takes_the_orelse_jump()
    {
        var cs = EmitZig("""
            fn pick(comptime T: type) ?comptime_int {
                return if (@sizeOf(T) == 2) 8 else null;
            }
            fn lanes(comptime T: type) usize {
                blk: {
                    const n = pick(T) orelse break :blk;
                    const V = @Vector(n, u8);
                    const v: V = @splat(3);
                    return n + @reduce(.Add, v);
                }
                return 1;
            }
            pub fn main() u8 {
                return @intCast(lanes(u16) + lanes(u32) * 100);
            }
            """);
        // Task #149: a call returning `?comptime_int` is evaluated at compile time. `pick(u16)` is 8, so `n` is comptime-known
        // and sizes `@Vector(n, u8)`; `pick(u32)` is null, so `orelse break :blk` jumps NOW and the block's rest, whose
        // `@Vector(n, u8)` has no `n`, is never lowered. zig returns 132.
        cs.ShouldContain("System.Runtime.Intrinsics.Vector64<byte> v = System.Runtime.Intrinsics.Vector64.Create((byte)3);\n            return (byte)(8 + ZigVec.ReduceAdd(v));");
        cs.ShouldContain("internal static ulong lanes__u32()\n    {\n        {\n            goto __blk1_brk;\n        }\n        __blk1_brk:");
    }

    [Fact]
    public void A_comptime_optional_int_function_takes_a_value_fallback_when_null()
    {
        var cs = EmitZig("""
            fn pick(comptime T: type) ?comptime_int {
                return if (@sizeOf(T) == 2) 8 else null;
            }
            pub fn main() u8 {
                const a = pick(u16) orelse 0;
                const b = pick(u32) orelse 5;
                return a * 10 + b;
            }
            """);
        // Task #149: `pick(u16) orelse 0` is the payload 8 and `pick(u32) orelse 5` the fallback, both at compile time, with no
        // runtime optional. zig returns 85.
        cs.ShouldContain("long a = 8L;");
        cs.ShouldContain("int b = 5;");
        cs.ShouldNotContain("pick__");
    }

    [Fact]
    public void Vector_comparisons_select_and_reductions_cover_64_and_512_bit_vectors()
    {
        var cs = EmitZig("""
            pub fn main() u8 {
                const a: @Vector(8, u8) = .{ 9, 2, 7, 4, 5, 6, 1, 8 };
                const b: @Vector(8, u8) = @splat(5);
                const lt = a < b;
                const pick = @select(u8, lt, a, b);
                const mn = @reduce(.Min, a);
                const mx = @reduce(.Max, pick);
                const c: @Vector(16, u32) = .{ 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
                const d: @Vector(16, u32) = @splat(8);
                const ge = c >= d;
                const sel = @select(u32, ge, c, d);
                const s = @reduce(.Add, sel);
                const top = @reduce(.Max, c) - @reduce(.Min, c);
                return mn + mx * 3 + @as(u8, @intCast(s % 50)) + @as(u8, @intCast(top)) + a[3] + @as(u8, @intCast(c[15]));
            }
            """);
        // Task #149: a `@Vector(8, u8)` is a Vector64 and a `@Vector(16, u32)` a Vector512; the runtime's comparisons,
        // `@select`, `@reduce` and lane reads have an overload for every width. zig returns 65.
        cs.ShouldContain("System.Runtime.Intrinsics.Vector64<byte> pick = ZigVec.Select(lt, a, b);");
        cs.ShouldContain("System.Runtime.Intrinsics.Vector512<uint> sel = ZigVec.Select(ge, c, d);");
        cs.ShouldContain("uint top = ZigVec.ReduceMax(c) - ZigVec.ReduceMin(c);");
    }

    [Fact]
    public void A_pointer_type_arguments_size_class_reaches_generic_bodies_and_keys_instances()
    {
        var cs = EmitZig("""
            fn Kind(comptime T: type) type {
                return struct {
                    const size: u8 = switch (@typeInfo(T).pointer.size) {
                        .one => 1,
                        .many => 2,
                        .slice => 3,
                        .c => 4,
                    };
                };
            }
            fn kind(comptime T: type) u8 {
                return switch (@typeInfo(T).pointer.size) {
                    .one => 10,
                    .many => 20,
                    .slice => 30,
                    .c => 40,
                };
            }
            pub fn main() u8 {
                return Kind(*const u8).size + Kind([*]const u8).size * 3 + Kind([]const u8).size * 7 + kind(*u16) + kind([*]u16) * 2;
            }
            """);
        // Task #150: a `comptime T: type` pointer argument carries its spelled size class into the generic, so
        // `@typeInfo(T).pointer.size` folds in a function body and in a reified struct's const; `*T` and `[*]T` lower to
        // one C pointer yet key distinct instances. zig returns 78.
        cs.ShouldContain("return (byte)(1 + 2 * 3 + 3 * 7 + kind__p_u16() + kind__p_u16_many() * 2);");
        cs.ShouldContain("struct Kind__pc_u8_many");
    }

    [Fact]
    public void A_pointer_size_class_binds_as_a_comptime_const()
    {
        var cs = EmitZig("""
            fn kind(comptime T: type) u8 {
                const s = @typeInfo(T).pointer.size;
                if (s == .many) return 20;
                return 10;
            }
            pub fn main() u8 {
                return kind(*u16) + kind([*]u16) * 2;
            }
            """);
        // Task #150: `const s = @typeInfo(T).pointer.size;` binds the comptime tag (as `.signedness` does), so `s == .many`
        // folds per instance. zig returns 50.
        cs.ShouldContain("internal static byte kind__p_u16_many()\n    {\n        return 20;");
    }

    [Fact]
    public void A_many_pointer_argument_takes_the_generics_own_compile_error()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            fn Rev(comptime T: type) type {
                const ptr = switch (@typeInfo(T)) {
                    .pointer => |p| p,
                    else => @compileError("expected a pointer"),
                };
                switch (ptr.size) {
                    .slice => {},
                    .one => if (@typeInfo(ptr.child) != .array) @compileError("expected an array"),
                    .many, .c => @compileError("bad size"),
                }
                const Element = ptr.child;
                const Pointer = @Pointer(.many, ptr.attrs, Element, null);
                return struct {
                    ptr: Pointer,
                    index: usize,
                    pub fn next(self: *@This()) ?Element {
                        if (self.index == 0) return null;
                        self.index -= 1;
                        return self.ptr[self.index];
                    }
                };
            }
            pub fn main() u8 {
                var r: Rev([*]const u8) = undefined;
                _ = &r;
                return 0;
            }
            """));
        // Task #150: `Rev([*]const u8)` sees `.many` and reaches std.mem.ReverseIterator's own `@compileError`, as zig
        // does (zig: "error: bad size").
        ex.Message.ShouldContain("bad size");
    }

    [Fact]
    public void An_optional_array_is_a_value_type_with_a_nullable_surface()
    {
        var cs = EmitZig("""
            const Options = struct { key: ?[4]u8 = null, n: u8 = 1 };
            fn sum(o: Options) u8 {
                var s: u8 = o.n;
                if (o.key) |k| {
                    for (k) |b| s +%= b;
                }
                return s;
            }
            pub fn main() u8 {
                var local: ?[3]u16 = null;
                var t: u16 = 0;
                if (local == null) t += 100;
                local = .{ 1, 2, 3 };
                if (local) |arr| t += arr[2];
                const a = sum(.{});
                const b = sum(.{ .key = .{ 1, 2, 3, 4 }, .n = 5 });
                return a + b + @as(u8, @intCast(t));
            }
            """);
        // Task #151 (std.crypto.blake3's `Options.key: ?[key_length]u8 = null`): an array lowers to a pointer and `T*?` is
        // no C# type, so `?[N]T` is a generated value type: the elements in a fixed buffer beside a has-value flag, with
        // `HasValue`, `Value` (the element pointer), a copying conversion from `T*` (null is none) and `== null`. zig
        // returns 119.
        cs.ShouldContain("public ZigOptArray_byte_4 key;");
        cs.ShouldContain("ZigOptArray_ushort_3 local = null;");
        cs.ShouldContain("ushort* arr = local.Value;");
        cs.ShouldContain("struct ZigOptArray_ushort_3\n{\n    public unsafe fixed ushort Buf[3];\n    public bool HasValue;");
    }

    [Fact]
    public void An_optional_array_returns_unwraps_and_takes_an_orelse_fallback()
    {
        var cs = EmitZig("""
            fn maybe(n: u8) ?[2]u32 {
                if (n == 0) return null;
                return .{ n, n * 2 };
            }
            fn first(o: ?[2]u32) u32 {
                return if (o) |a| a[0] + a[1] else 7;
            }
            pub fn main() u8 {
                const x = maybe(3);
                const y = maybe(0);
                var copy = x;
                copy = .{ 100, 100 };
                const z = x.?;
                const flag: u32 = if (y != null) 1000 else 0;
                const fallback = [2]u32{ 4, 5 };
                const got = y orelse fallback;
                return @intCast(first(x) + first(y) + z[1] + flag + (copy.?)[0] / 10 + got[0] * got[1]);
            }
            """);
        // Task #151: `return null` / `return .{ … }` from a `?[2]u32` function, `x.?`, `y != null`, a value-form capture `if`,
        // and `y orelse fallback` (C#'s `??` does not apply to the value type: a HasValue conditional, copied into `got`'s
        // own storage as an array value is). zig returns 52.
        cs.ShouldContain("ZigMem.CopyForwards<uint>(new Slice<uint>(got, 2UL), new ConstSlice<uint>((Cond.B(y.HasValue) ? y.Value : fallback), 2UL));");
        cs.ShouldContain("ZigMem.CopyForwards<uint>(new Slice<uint>(z, 2UL), new ConstSlice<uint>(x.Value, 2UL));");
    }

    [Fact]
    public void An_optional_array_of_structs_is_not_supported_yet()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            const S = struct { a: u8 };
            pub fn main() u8 {
                var o: ?[2]S = null;
                o = .{ .{ .a = 1 }, .{ .a = 2 } };
                return o.?[1].a;
            }
            """));
        // Task #151: the elements live in a C# `fixed` buffer, which only primitives may fill. zig returns 2.
        ex.Message.ShouldContain("zig optional array `?[2]S`: only an array of integers or floats is supported yet");
    }

    [Fact]
    public void An_optional_array_orelse_over_a_call_binds_the_call_first()
    {
        var cs = EmitZig("""
            fn maybe(n: u8) ?[2]u32 {
                if (n == 0) return null;
                return .{ n, n * 2 };
            }
            pub fn main() u8 {
                const got = maybe(0) orelse [2]u32{ 4, 5 };
                const got2 = maybe(3) orelse [2]u32{ 4, 5 };
                return @intCast(got[0] + got[1] + got2[0] * 10 + got2[1]);
            }
            """);
        // Task #151 had rejected this: the conditional reads the optional twice. Since task #193 a left operand that is no
        // pure reread is bound to a temp first, where the statement can hoist it. zig returns 45.
        cs.ShouldContain("ZigOptArray_uint_2 __anf0 = maybe(0);");
        cs.ShouldContain("(Cond.B(__anf0.HasValue) ? __anf0.Value : __cl1)");
    }

    [Fact]
    public void A_multi_dimensional_literal_is_one_flat_run()
    {
        var cs = EmitZig("""
            pub fn main() u8 {
                var g: [2][3]u8 = .{ .{ 1, 2, 3 }, .{ 4, 5, 6 } };
                g[1][0] += 10;
                const h = [2][2]u8{ .{ 7, 8 }, .{ 9, 1 } };
                return g[1][0] + g[0][2] + h[1][0];
            }
            """);
        // Task #152: `.{ .{ 1, 2, 3 }, .{ 4, 5, 6 } }` at a `[2][3]u8` is laid out as the array is indexed (`g[1][0]` is
        // `(g + 1 * 3)[0]`), one flat run; it lowered to an array of row pointers before, which did not build. zig returns 26.
        cs.ShouldContain("byte* g = stackalloc byte[]{ 1, 2, 3, 4, 5, 6 };");
    }

    [Fact]
    public void A_slice_of_arrays_views_rows_of_a_flat_run()
    {
        var cs = EmitZig("""
            fn sumRows(rows: []const [3]u8) u32 {
                var s: u32 = 0;
                for (rows) |r| s += r[0] + r[1] * 2 + r[2] * 3;
                return s;
            }
            fn bump(rows: [][3]u8) void {
                for (rows) |*r| r[1] += 1;
                rows[0][2] = 9;
            }
            pub fn main() u8 {
                var grid: [4][3]u8 = .{ .{ 1, 2, 3 }, .{ 4, 5, 6 }, .{ 7, 8, 9 }, .{ 0, 0, 1 } };
                const mid = grid[1..3];
                bump(mid);
                const row: [3]u8 = mid[1];
                const n = mid.len;
                return @intCast(sumRows(&grid) % 200 + row[1] + n + grid[1][2]);
            }
            """);
        // Task #152 (std.crypto.blake3's `cvs: [][8]u32`): a `[][3]u8` is a slice of the flat element whose `.len` counts
        // rows; slicing `grid[1..3]` advances whole rows, and a `|*r|` capture is the row pointer. zig returns 132.
        cs.ShouldContain("internal static unsafe uint sumRows(ConstSlice<byte> rows)");
        cs.ShouldContain("Slice<byte> mid = new Slice<byte>(grid + 1 * 3, (ulong)(3 - 1));");
        cs.ShouldContain("byte* r = rows.Ptr + __i * 3;\n            r[1] += (byte)(1);");
    }

    [Fact]
    public void A_three_dimensional_array_splices_named_rows_and_copies_a_plane()
    {
        var cs = EmitZig("""
            const S = struct { r: [2]u8 };
            pub fn main() u8 {
                const s = S{ .r = .{ 7, 8 } };
                var cube: [2][2][2]u8 = .{ .{ .{ 1, 2 }, .{ 3, 4 } }, .{ s.r, .{ 5, 6 } } };
                cube[1][0][1] += 1;
                const plane = cube[1];
                return cube[1][0][1] * 10 + cube[0][1][0] + plane[1][1] + s.r[1];
            }
            """);
        // Task #152: a row naming an array (`s.r`) is spliced in as reads of its elements, and `const plane = cube[1];`
        // copies the plane's whole flat run (4 bytes, not 2 row pointers). zig returns 107.
        cs.ShouldContain("byte* cube = stackalloc byte[]{ 1, 2, 3, 4, s.r[0], s.r[1], 5, 6 };");
        cs.ShouldContain("byte* plane = stackalloc byte[4];");
    }

    [Fact]
    public void A_multi_dimensional_literal_row_from_a_call_is_made_once()
    {
        var cs = EmitZig("""
            fn mk() [3]u8 {
                return .{ 1, 2, 3 };
            }
            pub fn main() u8 {
                const g = [2][3]u8{ mk(), .{ 4, 5, 6 } };
                return g[0][1] + g[1][2];
            }
            """);
        // Its elements are read out of one call's array (GH #620). zig returns 8.
        cs.ShouldMatch(@"byte\* (\w+) = mk\(\);\s+byte\* \w+ = stackalloc byte\[\]\{ \1\[0\], \1\[1\], \1\[2\], 4, 5, 6 \};");
    }

    [Fact]
    public void A_slice_of_pointers_is_a_pointer_slice_over_the_pointees()
    {
        var cs = EmitZig("""
            fn total(inputs: []const [*]const u8, n: usize) u32 {
                var s: u32 = 0;
                for (inputs) |p| {
                    var i: usize = 0;
                    while (i < n) : (i += 1) s += p[i];
                }
                return s;
            }
            fn swapFirst(ptrs: []*u8) void {
                const t = ptrs[0].*;
                ptrs[0].* = ptrs[1].*;
                ptrs[1].* = t;
            }
            pub fn main() u8 {
                const a = [_]u8{ 1, 2, 3 };
                const b = [_]u8{ 10, 20, 30 };
                var ptrs = [_][*]const u8{ &a, &b };
                const sl: []const [*]const u8 = &ptrs;
                ptrs[1] = &a;
                var x: u8 = 5;
                var y: u8 = 7;
                var refs = [_]*u8{ &x, &y };
                swapFirst(&refs);
                return @intCast(total(sl, 3) + total(sl[0..1], 2) + x * 10 + y + sl.len);
            }
            """);
        // Task #153 (std.crypto.blake3's hashMany `inputs: [][*]const u8`): C# forbids `Slice<byte*>`, so a slice of
        // pointers is the runtime's PtrSlice over the pointees, whose `.Ptr` is a `T**` (every access spells as before).
        // zig returns 92.
        cs.ShouldContain("internal static unsafe uint total(ConstPtrSlice<byte> inputs, ulong n)");
        cs.ShouldContain("internal static unsafe void swapFirst(PtrSlice<byte> ptrs)");
        cs.ShouldContain("ConstPtrSlice<byte> sl = new ConstPtrSlice<byte>(ptrs, 2UL);");
    }

    [Fact]
    public void An_undefined_multi_dimensional_local_and_a_row_assignment_use_the_flat_run()
    {
        var cs = EmitZig("""
            const Stack = struct {
                rows: [4][3]u8 = undefined,
                len: usize = 0,
                fn push(self: *Stack, r: [3]u8) void {
                    self.rows[self.len] = r;
                    self.len += 1;
                }
            };
            pub fn main() u8 {
                var t: [2][3]u8 = undefined;
                for (0..2) |i| {
                    for (0..3) |j| t[i][j] = @intCast(i * 10 + j);
                }
                var s = Stack{};
                s.push(.{ 1, 2, 3 });
                s.push(t[1]);
                t[0] = s.rows[0];
                t[0][0] = 99;
                return s.rows[1][2] + t[0][1] + s.rows[0][0] + t[0][0] / 3;
            }
            """);
        // Task #154 (std.crypto.blake3's `var temp: [n][16]u32 = undefined;` and `self.cv_stack[len] = new_cv;`): an
        // `undefined` `[2][3]u8` is 6 zeroed bytes (it was 2 row pointers), and assigning a whole row copies its elements
        // (it assigned to the row's address). zig returns 48.
        cs.ShouldContain("byte* t = stackalloc byte[6];");
        cs.ShouldContain("ZigMem.CopyForwards<byte>(new Slice<byte>(self->rows + self->len * 3, 3UL), new ConstSlice<byte>(r, 3UL));");
        cs.ShouldContain("ZigMem.CopyForwards<byte>(new Slice<byte>(t + 0 * 3, 3UL), new ConstSlice<byte>(s.rows + 0 * 3, 3UL));");
    }

    [Fact]
    public void A_vector_lane_store_replaces_the_lane()
    {
        var cs = EmitZig("""
            fn transpose(comptime n: comptime_int, vecs: *[n]@Vector(n, u32)) void {
                const temp: [n]@Vector(n, u32) = vecs.*;
                inline for (0..n) |i| {
                    inline for (0..n) |j| {
                        vecs[i][j] = temp[j][i];
                    }
                }
            }
            fn lanes(comptime n: usize, base: u32) @Vector(n, u32) {
                var result: @Vector(n, u32) = undefined;
                inline for (0..n) |i| {
                    result[i] = base + @as(u32, i) * 3;
                }
                result[1] +%= 100;
                return result;
            }
            pub fn main() u8 {
                var m = [4]@Vector(4, u32){ .{ 1, 2, 3, 4 }, .{ 5, 6, 7, 8 }, .{ 9, 10, 11, 12 }, .{ 13, 14, 15, 16 } };
                transpose(4, &m);
                const v = lanes(4, 1);
                return @truncate(m[0][1] + m[1][0] * 10 + m[3][2] + v[0] + v[1] + v[3]);
            }
            """);
        // Task #155 (std.crypto.blake3's `result[i] = counterLow(counter + i);` and transposeNxN's `vecs[i][j] = temp[j][i];`,
        // both in an `inline for`): a .NET vector is immutable, so a store to one lane assigns back the vector with that lane
        // replaced, and a compound store combines with the lane first. zig returns 152.
        cs.ShouldContain("vecs[i] = ZigVec.With(vecs[i], j, ZigVec.Get(temp[j], i));");
        cs.ShouldContain("result = ZigVec.With(result, 1, (uint)(ZigVec.Get(result, 1) + (uint)(100)));");
    }

    [Fact]
    public void A_vector_lane_store_at_a_runtime_index_is_rejected()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            pub fn main() u8 {
                var v: @Vector(4, u32) = @splat(0);
                var i: usize = 0;
                while (i < 4) : (i += 1) v[i] = @intCast(i * 3);
                v[2] +%= 100;
                return @truncate(v[1] + v[2] + v[3]);
            }
            """));
        // Task #155: zig requires a vector store's index comptime-known (a read may take a runtime one).
        ex.Message.ShouldContain("vector index not comptime known");
    }

    [Fact]
    public void A_packed_structs_bool_fields_are_one_bit_each()
    {
        var cs = EmitZig("""
            const Flags = packed struct(u8) {
                a: bool = false,
                b: bool = false,
                c: bool = false,
                d: bool = false,
                e: bool = false,
                f: bool = false,
                g: bool = false,
                h: bool = false,
                fn toInt(self: Flags) u8 {
                    return @bitCast(self);
                }
                fn with(self: Flags, other: Flags) Flags {
                    return @bitCast(self.toInt() | other.toInt());
                }
            };
            const Mixed = packed struct(u16) {
                lo: u3,
                on: bool,
                mid: u4,
                off: bool,
                hi: u7,
            };
            pub fn main() u8 {
                var f = Flags{ .b = true };
                f = f.with(.{ .d = true, .h = true });
                f.a = true;
                var m = Mixed{ .lo = 5, .on = true, .mid = 9, .off = false, .hi = 3 };
                m.off = true;
                const raw: u16 = @bitCast(m);
                return f.toInt() +% @as(u8, @truncate(raw)) +% @as(u8, @intFromBool(f.d)) +% @as(u8, @truncate(raw >> 8)) +% @sizeOf(Flags) * 10 +% @sizeOf(Mixed) * 100;
            }
            """);
        // Task #156 (std.crypto.blake3's `Flags = packed struct(u8) { chunk_start: bool, … }`): a packed `bool` is a 1-bit
        // field, so the struct is one byte (`@sizeOf` 1, and 2 for the u16 one) and `@bitCast` to u8 no longer throws; the
        // `u8 | u8` operand C# widens to int is narrowed back to the destination's size. zig returns 2.
        cs.ShouldContain("private byte __bits;\n    public CBool a { get => (CBool)(((((ulong)__bits) >> 0) & 1UL) != 0 ? 1 : 0);");
        cs.ShouldContain("System.Runtime.CompilerServices.Unsafe.BitCast<byte, Flags>((byte)(Flags_toInt(self) | Flags_toInt(other)))");
    }

    [Theory]
    [InlineData("a: i16, b: usize", "a + b", "'i16' and 'u64'")]
    [InlineData("a: i16, b: u16", "a - b", "'i16' and 'u16'")]
    [InlineData("a: u32, b: i32", "a * b", "'u32' and 'i32'")]
    [InlineData("a: i16, b: usize", "a & b", "'i16' and 'u64'")]
    public void Peer_arithmetic_of_signed_and_unsigned_runtime_integers_is_rejected(string parameters, string expression, string types)
    {
        var ex = Should.Throw<CompileException>(() => EmitZig(
            $"fn f({parameters}) i64 {{\n    return @intCast({expression});\n}}\n" +
            "pub fn main() u8 {\n    return @intCast(f(1, 2) & 0x7f);\n}\n"));
        // Task #158: zig peer-resolves an arithmetic or bitwise operator's operands, and a signed and an unsigned runtime
        // integer combine only when the signed type holds every unsigned value (zig: "incompatible types").
        ex.Message.ShouldContain("zig: incompatible types: " + types);
    }

    [Fact]
    public void Peer_arithmetic_of_a_wider_signed_integer_and_comparisons_of_mixed_signedness_are_allowed()
    {
        // Task #158: `i32 + u8` is an i32, `u8 + u16` a u16, and a comparison of mixed signedness is exact in zig. zig
        // returns 247.
        var cs = EmitZig(
            "fn mix(a: i32, b: u8, c: u16, d: i16, e: usize) i64 {\n" +
            "    const widened: i32 = a + b;\n" +
            "    const unsigned_peer: u16 = b + c;\n" +
            "    const lt: i64 = @intFromBool(d < c);\n" +
            "    const eq: i64 = @intFromBool(a == e);\n" +
            "    return widened + unsigned_peer + lt * 100 + eq * 1000 + (d - 3);\n" +
            "}\n" +
            "pub fn main() u8 {\n" +
            "    return @intCast(mix(-5, 200, 7, 4, 99) & 0xff);\n" +
            "}\n");
        cs.ShouldContain("int widened = a + b;");
    }

    [Fact]
    public void A_method_named_create_on_a_type_returning_call_is_the_types_function()
    {
        var cs = EmitZig("""
            fn Hasher64(comptime c: usize, comptime d: usize) type {
                return Hasher(u64, c, d);
            }
            fn Hasher(comptime T: type, comptime c: usize, comptime d: usize) type {
                return struct {
                    pub fn create(out: *T, x: T) void {
                        out.* = x * c + d;
                    }
                };
            }
            pub fn main() u8 {
                var out: u64 = 0;
                Hasher64(2, 4).create(&out, 10);
                const H = Hasher64(1, 1);
                var o2: u64 = 0;
                H.create(&o2, 5);
                return @intCast(out + o2);
            }
            """);
        // Task #159 (std.crypto.auth.siphash's `SipHash64(2, 4).create(&out, msg, &key)`): a method named like an
        // allocator's (`create`, `alloc`, `free`, …) on a TYPE a type-returning call builds is that type's function, not
        // an allocator call on a value. zig returns 30.
        cs.ShouldContain("Hasher__u64_2_4_create(&@out, 10);");
    }

    [Fact]
    public void A_deref_of_a_comptime_length_slice_binds_an_array_copy()
    {
        var cs = EmitZig("""
            fn sum(b: [4]u8) u32 {
                return b[0] + @as(u32, b[3]) * 10;
            }
            pub fn main() u8 {
                var data = [_]u8{ 1, 2, 3, 4, 5, 6, 7, 8 };
                const s: []u8 = &data;
                var off: usize = 0;
                var t: u32 = 0;
                while (off < s.len) : (off += 4) {
                    var blob = s[off..][0..4].*;
                    blob[0] +%= 100;
                    t += sum(blob);
                }
                return @intCast(t % 256 + data[0]);
            }
            """);
        // Task #159 (std.crypto.siphash's `const blob = b[off..][0..8].*;` passed to `round(self, b: [8]u8)`): the deref is
        // an ARRAY value, so the local gets its own storage and a copy (a `var` bound to the slice wrote through to the
        // source). zig returns 71.
        cs.ShouldContain("byte* __arr0 = stackalloc byte[4];");
        cs.ShouldContain("byte* blob = __arr0;");
    }

    [Fact]
    public void A_catch_over_a_comptime_int_error_union_is_folded_at_compile_time()
    {
        var cs = EmitZig("""
            const E = error{DivisionByZero};
            fn divCeil(comptime T: type, a: T, b: T) E!T {
                if (b == 0) return error.DivisionByZero;
                return @divFloor(a + b - 1, b);
            }
            fn H(comptime seed: u8, digest_bits: comptime_int) type {
                return struct {
                    pub const digest_length = divCeil(comptime_int, digest_bits, 8) catch unreachable;
                    pub fn hash(out: *[digest_length]u8) void {
                        for (out, 0..) |*b, i| b.* = @intCast(i + seed);
                    }
                };
            }
            pub fn main() u8 {
                var out: [H(3, 40).digest_length]u8 = undefined;
                H(3, 40).hash(&out);
                return out[4] + @as(u8, H(3, 40).digest_length);
            }
            """);
        // Task #160 (std.crypto.sha2's `pub const digest_length = std.math.divCeil(comptime_int, digest_bits, 8) catch
        // unreachable;`): a `comptime_int` has no runtime form, so the union is evaluated while lowering and the const is
        // the literal 5, which sizes the parameter's and the local's arrays. zig returns 12.
        cs.ShouldContain("byte* @out = stackalloc byte[5];");
        cs.ShouldNotContain("Catch(");
    }

    [Fact]
    public void A_type_body_declares_its_own_enum_and_a_mode_selected_struct_with_methods()
    {
        var cs = EmitZig("""
            const mode = @import("builtin").mode;
            fn assert(ok: bool) void {
                if (!ok) unreachable;
            }
            fn State(comptime f: u11) type {
                comptime assert(f >= 200);
                const Op = enum { uninitialized, initialized, absorb };
                const Tracker = if (mode == .Debug) struct {
                    op: Op = .uninitialized,
                    fn to(t: *@This(), next: Op) void {
                        t.op = next;
                    }
                } else struct {
                    inline fn to(t: *@This(), next: Op) void {
                        _ = t;
                        _ = next;
                    }
                };
                return struct {
                    const Self = @This();
                    n: u32,
                    transition: Tracker = .{},
                    pub fn init(n: u32) Self {
                        var s = Self{ .n = n };
                        s.transition.to(.initialized);
                        return s;
                    }
                    pub fn absorb(self: *Self, x: u32) void {
                        self.transition.to(.absorb);
                        self.n +%= x * f;
                    }
                };
            }
            pub fn main() u8 {
                var s = State(400).init(3);
                s.absorb(2);
                return @truncate(s.n);
            }
            """);
        // Task #161 (std.crypto.keccak_p's State): the body's `const Op = enum {…};` and its `const Tracker = if (mode ==
        // .Debug) struct {…} else struct {…};` are the instance's own types, registered per instance, and the struct's
        // method is declared with the instance's seeds. dotcc reports ReleaseFast, so the no-op tracker is chosen. zig
        // returns 35.
        cs.ShouldContain("internal static unsafe void State__400__Tracker_to(State__400__Tracker* t, State__400__Op next)");
        // The tracker is an empty struct, so `transition` takes no room (GH #483): its address is the layout's offset.
        cs.ShouldContain("State__400__Tracker_to((State__400__Tracker*)((byte*)self + 4), State__400__Op.absorb);");
    }

    [Fact]
    public void A_bare_enum_literal_top_level_const_emits_no_global()
    {
        var cs = EmitZig("""
            const mode = @import("builtin").mode;
            pub fn main() u8 {
                return 0;
            }
            """);
        // Task #161: `const mode = @import("builtin").mode;` is comptime-only (an untyped enum literal); a read folds
        // through the declaration, so no runtime global is emitted (it had failed as an enum literal with no result type).
        cs.ShouldNotContain(" mode = ");
    }

    [Fact]
    public void A_nested_container_field_default_reads_the_instance_seed()
    {
        var cs = EmitZig("""
            fn K(comptime d: u8) type {
                return struct {
                    pub const Options = struct { delim: u8 = d };
                    pub fn get(o: Options) u8 {
                        return o.delim;
                    }
                };
            }
            pub fn main() u8 {
                return K(7).get(.{}) * 10 + K(9).get(.{});
            }
            """);
        // Task #161 (std.crypto.sha3's `pub const Options = struct { delim: u8 = default_delim };`): a container nested in
        // an instance sees the instance's comptime seeds, so each instance's default is its own. zig returns 79.
        cs.ShouldContain("new K__7__Options { delim = 7 }");
        cs.ShouldContain("new K__9__Options { delim = 9 }");
    }

    [Fact]
    public void A_volatile_pointee_lowers_like_the_plain_pointer()
    {
        var cs = EmitZig("""
            fn wipe(s: []volatile u8) void {
                @memset(s, 0);
            }
            fn bump(p: *volatile u32) void {
                p.* +%= 5;
            }
            pub fn main() u8 {
                var buf = [_]u8{ 9, 8, 7, 6 };
                wipe(buf[1..3]);
                var n: u32 = 40;
                bump(&n);
                return buf[0] + buf[1] + buf[2] + buf[3] + @as(u8, @intCast(n));
            }
            """);
        // Task #161 (std.crypto.secureZero's `s: []volatile T`): `volatile` on a pointee parses under every pointer and
        // slice form and lowers like the plain one, since every store dotcc emits is performed. zig returns 60.
        cs.ShouldContain("static unsafe void wipe(Slice<byte> s)");
        cs.ShouldContain("static unsafe void bump(uint* p)");
    }

    [Fact]
    public void A_volatile_type_that_is_not_a_pointee_is_rejected()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig(
            "pub fn main() u8 {\n    var x: volatile u8 = 1;\n    x += 1;\n    return x;\n}\n"));
        // Task #161: zig reads `volatile` only as a pointer's pointee qualifier.
        ex.Message.ShouldContain("zig: `volatile` qualifies a pointer's pointee");
    }

    [Fact]
    public void A_comptime_value_seed_keeps_its_declared_type_as_an_anytype_argument()
    {
        var cs = EmitZig("""
            fn bitsOf(x: anytype) u16 {
                return @typeInfo(@TypeOf(x)).int.bits;
            }
            fn signOf(x: anytype) u8 {
                return if (@typeInfo(@TypeOf(x)).int.signedness == .unsigned) 1 else 2;
            }
            fn K(comptime f: u11) type {
                return struct {
                    pub const b = bitsOf(f / 25);
                    pub const r = f / 25;
                    pub const s = signOf(f / 25);
                };
            }
            fn twice(comptime n: u5) u16 {
                return bitsOf(n) * 2 + signOf(n);
            }
            pub fn main() u8 {
                return @intCast(K(1600).b * 10 + K(1600).r % 10 + twice(3) + K(1600).s);
            }
            """);
        // Task #163 (std.crypto.keccak_p's `12 + 2 * math.log2(f / 25)` over `comptime f: u11`): a value seed carries its
        // declared width, and an anytype argument is zig's type, not C's promoted `int`: `f / 25` is a `u11` (unsigned,
        // 11 bits) and a bare `comptime n: u5` a `u5`. zig returns 126.
        cs.ShouldContain("internal static ushort bitsOf__u11(ushort x)");
        cs.ShouldContain("internal static byte signOf__u5(byte x)");
    }

    [Fact]
    public void A_type_argument_chosen_by_a_comptime_tag_switch_keeps_its_width()
    {
        var cs = EmitZig("""
            fn Log2Int(comptime T: type) type {
                const bits: u16 = @typeInfo(T).int.bits;
                const log2_bits = 16 - @clz(bits - 1);
                return @Int(.unsigned, log2_bits);
            }
            fn log2Int(comptime T: type, x: T) Log2Int(T) {
                return @intCast(@typeInfo(T).int.bits - 1 - @clz(x));
            }
            fn log2(x: anytype) @TypeOf(x) {
                const T = @TypeOf(x);
                return switch (@typeInfo(T)) {
                    .int => |int_info| log2Int(switch (int_info.signedness) {
                        .signed => @Int(.unsigned, int_info.bits -| 1),
                        .unsigned => T,
                    }, @intCast(x)),
                    else => @compileError("log2 of a non-integer"),
                };
            }
            fn K(comptime f: u11) type {
                return struct {
                    pub const max_rounds = 12 + 2 * log2(f / 25);
                };
            }
            pub fn main() u8 {
                return K(1600).max_rounds;
            }
            """);
        // Task #163 (std.math.log2's `log2_int(switch (int_info.signedness) { .signed => @Int(…), .unsigned => T }, …)`): the
        // switch over a comptime tag selects its prong, whose width (`T`'s 11 bits) the type argument carries into
        // `Log2Int(T)`. zig returns 24.
        cs.ShouldContain("internal static ushort log2__u11(ushort x)");
        cs.ShouldContain("internal static byte log2Int__u11(ushort x)");
    }

    [Fact]
    public void A_reification_triggered_by_another_containers_const_resolves_its_own_members()
    {
        var cs = EmitZig("""
            fn F(comptime f: u11) type {
                return struct {
                    const Self = @This();
                    pub const block_bytes = f / 8;
                    st: [block_bytes]u8 = @splat(0),
                    pub fn init(bytes: [block_bytes]u8) Self {
                        var self: Self = undefined;
                        self.st = bytes;
                        return self;
                    }
                };
            }
            fn State(comptime f: u11, comptime capacity: u11) type {
                return struct {
                    const Self = @This();
                    pub const rate = F(f).block_bytes - capacity / 8;
                    buf: [rate]u8 = undefined,
                    st: F(f) = .{},
                    pub fn init(bytes: [f / 8]u8) Self {
                        return Self{ .st = F(f).init(bytes) };
                    }
                };
            }
            pub fn main() u8 {
                var bytes: [5]u8 = @splat(0);
                bytes[0] = 7;
                const s = State(40, 16).init(bytes);
                return @as(u8, @intCast(State(40, 16).rate)) + s.st.st[0];
            }
            """);
        // Task #164 (std.crypto.keccak_p's State lays out `buf: [rate]u8` with `rate = KeccakF(f).block_bytes - …`, which
        // reifies KeccakF): the instance's `init(bytes: [block_bytes]u8)` resolves `block_bytes` in KeccakF, not in the const
        // container that triggered it. zig returns 10.
        cs.ShouldContain("internal static unsafe F__40 F__40_init(byte* bytes)");
    }

    [Fact]
    public void A_field_attrs_default_value_folds_to_the_default_or_null()
    {
        var cs = EmitZig("""
            const P = struct { a: u8, b: u32 = 5, c: [3]u8 };
            fn f(comptime T: type) u32 {
                var n: u32 = 0;
                const info = @typeInfo(T).@"struct";
                inline for (info.field_names, info.field_types, info.field_attrs, 0..) |name, ft, attr, i| {
                    _ = name;
                    if (attr.@"comptime") continue;
                    if (attr.defaultValue(ft)) |v| {
                        n += v * 10;
                    } else {
                        n += i;
                    }
                }
                return n;
            }
            pub fn main() u8 {
                return @intCast(f(P));
            }
            """);
        // Task #162 (std.mem.zeroInit's `else if (f_attr.defaultValue(f_type)) |val|`): over a comptime `field_attrs` entry
        // the optional folds, to the field's declared default (`b: u32 = 5`) or to null, so only the taken arm lowers.
        // zig returns 52.
        cs.ShouldContain("n += 5u * (uint)(10);");
        cs.ShouldContain("n += (uint)(2);");
    }

    [Fact]
    public void A_discard_of_a_comptime_capture_emits_nothing()
    {
        var cs = EmitZig("""
            const P = struct { a: u8, b: u32 = 5, c: [3]u8 };
            fn f(comptime T: type) u32 {
                var n: u32 = 0;
                const info = @typeInfo(T).@"struct";
                inline for (info.field_names, info.field_types, info.field_attrs, 0..) |name, ft, attr, i| {
                    _ = name;
                    _ = attr;
                    _ = ft;
                    n += i;
                }
                return n;
            }
            pub fn main() u8 {
                return @intCast(f(P));
            }
            """);
        // Task #162: `_ = attr;` over a `field_attrs` capture (and `_ = T;` over a type capture) has no runtime value to
        // evaluate; it had been an unresolved identifier. zig returns 3.
        cs.ShouldContain("n += (uint)(2);");
    }

    [Fact]
    public void Std_mem_zeroes_of_an_array_is_a_zeroed_array()
    {
        var cs = EmitZig("""
            const std = @import("std");
            pub fn main() u8 {
                var a = std.mem.zeroes([2][3]u8);
                a[1][2] = 4;
                return a[0][0] + a[1][2];
            }
            """);
        // Task #162 (std.mem.zeroInit zeroes a `[3]u8` field with `std.mem.zeroes(@TypeOf(@field(value, f_name)))`): an array
        // type is its elements zeroed, one flat run for a nested array, not a `default` null pointer. zig returns 4.
        cs.ShouldContain("stackalloc byte[]{ default(byte), default(byte), default(byte), default(byte), default(byte), default(byte) }");
    }

    [Fact]
    public void A_runtime_splat_into_an_array_repeats_its_element_evaluated_once()
    {
        var cs = EmitZig("""
            var calls: u8 = 0;
            fn next() u8 {
                calls += 1;
                return calls * 3;
            }
            fn sum(v: [4]u8) u32 {
                var t: u32 = 0;
                for (v) |x| t += x;
                return t;
            }
            fn fill(b: u8) [5]u8 {
                return @splat(b);
            }
            pub fn main() u8 {
                const a = fill(7);
                var local: [3]u16 = @splat(@as(u16, a[2]) + 1);
                local[0] = 1;
                const s = sum(@splat(next()));
                return @intCast(a[0] + a[4] + local[0] + local[2] + s + calls);
            }
            """);
        // Task #166 (`St.init(@splat(b))`): a runtime element fills the array. A re-readable one (a parameter) repeats as
        // is; a call is evaluated once into a temp, so `next()` runs once, as in zig. zig returns 36.
        cs.ShouldContain("byte* __cl0 = stackalloc byte[]{ b, b, b, b, b };");
        cs.ShouldContain("byte __anf1 = next();");
        cs.ShouldContain("stackalloc byte[]{ __anf1, __anf1, __anf1, __anf1 }");
    }

    [Theory]
    [InlineData("fn f(x: u16) u8 {\n    return x;\n}\n", "'u8', found 'u16'")]
    [InlineData("fn f(x: u8, y: u16) u8 {\n    return x + y;\n}\n", "'u8', found 'u16'")]
    [InlineData("fn f(x: u16) u8 {\n    const a: u8 = x;\n    return a;\n}\n", "'u8', found 'u16'")]
    [InlineData("fn f(x: u16) !u8 {\n    return x;\n}\n", "'anyerror!u8', found 'u16'")]
    [InlineData("fn f(x: i8) u8 {\n    return x;\n}\n", "'u8', found 'i8'")]
    [InlineData("fn f(x: u8) i8 {\n    return x;\n}\n", "'i8', found 'u8'")]
    public void A_runtime_integer_narrowed_at_a_return_or_typed_declaration_is_rejected(string function, string types)
    {
        var ex = Should.Throw<CompileException>(() => EmitZig(function + "pub fn main() void {\n    _ = &f;\n}\n"));
        // Task #165: zig coerces an integer only into a type whose range holds the source's (dotcc had truncated
        // silently): the same signedness at least as wide, or unsigned into a strictly wider signed type.
        ex.Message.ShouldContain("zig: expected type " + types);
    }

    [Fact]
    public void A_runtime_integer_widened_at_a_return_or_typed_declaration_is_allowed()
    {
        var cs = EmitZig(
            "fn widen(x: u8) u16 {\n" +
            "    return x;\n" +
            "}\n" +
            "fn toSigned(x: u8) i16 {\n" +
            "    return x;\n" +
            "}\n" +
            "fn sext(x: i8) i32 {\n" +
            "    return x;\n" +
            "}\n" +
            "fn bump(x: u8) u8 {\n" +
            "    return x +% 1;\n" +
            "}\n" +
            "fn mix(a: u8, b: u16) u32 {\n" +
            "    const w: u32 = a + b;\n" +
            "    return w;\n" +
            "}\n" +
            "pub fn main() u8 {\n" +
            "    const s = sext(-3);\n" +
            "    return @intCast(widen(200) - 100 + @as(u16, @intCast(toSigned(7))) + @as(u16, @intCast(s + 10)) + bump(255) + mix(1, 2));\n" +
            "}\n");
        // Task #165: u8 -> u16, u8 -> i16, i8 -> i32, a u8 wrap back into u8, and `u8 + u16` (a u16) into a u32 all fit.
        // zig returns 117.
        cs.ShouldContain("internal static short toSigned(byte x)");
    }

    [Theory]
    [InlineData("fn g(v: u8) u8 {\n    return v;\n}\nfn f(x: u16) u8 {\n    return g(x);\n}\n", "expected type 'u8', found 'u16'")]
    [InlineData("fn f(x: u16) u8 {\n    var a: u8 = 0;\n    a = x;\n    return a;\n}\n", "expected type 'u8', found 'u16'")]
    [InlineData("const S = struct { b: u8 };\nfn f(x: u16) u8 {\n    var s = S{ .b = 0 };\n    s.b = x;\n    return s.b;\n}\n", "expected type 'u8', found 'u16'")]
    [InlineData("fn f(x: u16) u8 {\n    var a = [_]u8{ 0, 0 };\n    a[1] = x;\n    return a[1];\n}\n", "expected type 'u8', found 'u16'")]
    [InlineData("fn count() usize {\n    return 5;\n}\nfn f(x: i16) i64 {\n    return x + count();\n}\n", "incompatible types: 'i16' and 'u64'")]
    public void A_runtime_integer_narrowed_into_an_argument_or_store_is_rejected(string functions, string message)
    {
        var ex = Should.Throw<CompileException>(() => EmitZig(functions + "pub fn main() void {\n    _ = &f;\n}\n"));
        // Task #167: a call argument, an annotated local, a struct field and an array element are integer sinks too, and a
        // call whose return type spells its width (`usize`) is a certain peer, so `i16 + count()` is zig's incompatible pair.
        ex.Message.ShouldContain("zig: " + message);
    }

    [Fact]
    public void A_runtime_integer_widened_into_an_argument_or_store_is_allowed()
    {
        var cs = EmitZig(
            "const S = struct { w: u32, b: [2]u16 };\n" +
            "fn take(x: u32) u32 {\n" +
            "    return x;\n" +
            "}\n" +
            "fn count() usize {\n" +
            "    return 5;\n" +
            "}\n" +
            "fn f(a: u8) u8 {\n" +
            "    var s = S{ .w = 0, .b = .{ 0, 0 } };\n" +
            "    s.w = a;\n" +
            "    s.b[1] = a;\n" +
            "    var l: u16 = 0;\n" +
            "    l = a;\n" +
            "    const n = count() + a;\n" +
            "    return @intCast(take(a) + s.w + s.b[1] + l + n);\n" +
            "}\n" +
            "pub fn main() u8 {\n" +
            "    return f(7);\n" +
            "}\n");
        // Task #167: a u8 into a u32 parameter, a u32 field, a u16 element and a u16 local, and `usize + u8`, all fit. zig
        // returns 40.
        cs.ShouldContain("internal static uint take(uint x)");
    }

    [Fact]
    public void A_method_named_create_on_a_containers_type_const_is_the_types_function()
    {
        var cs = EmitZig("""
            const ns = struct {
                pub const HB = H(u8);
            };
            fn H(comptime T: type) type {
                return struct {
                    pub fn create(out: *T, x: T) void {
                        out.* = x + 1;
                    }
                };
            }
            pub fn main() u8 {
                var o: u8 = 0;
                ns.HB.create(&o, 4);
                return o;
            }
            """);
        // Task #168 (std.crypto.auth.hmac's `sha2.HmacSha256.create(&out, msg, key)` with `pub const HmacSha256 = Hmac(…);`
        // in a namespace struct): a dotted base naming a TYPE (a container's type const, a nested container, a module's
        // type) is not an allocator, so `create` is that type's function. zig returns 5.
        cs.ShouldContain("H__u8_create(&o, 4);");
    }

    [Fact]
    public void A_comptime_int_slice_bound_is_a_usize()
    {
        var cs = EmitZig("""
            fn H(comptime bits: comptime_int) type {
                return struct {
                    pub const len = bits / 8;
                };
            }
            pub fn main() u8 {
                var scratch: [8]u8 = .{ 1, 2, 3, 4, 5, 6, 7, 8 };
                const tail = scratch[H(32).len..];
                @memset(scratch[0..H(32).len], 0);
                return tail[0] + @as(u8, @intCast(tail.len)) + scratch[0];
            }
            """);
        // Task #168 (std.crypto.hmac's `scratch[Hash.digest_length..]`): a `comptime_int` bound rides the 128-bit carrier,
        // which C# cannot add to a pointer (CS0019, a bad emit); it is a usize, as zig coerces it. zig returns 9.
        cs.ShouldContain("new Slice<byte>(scratch + (ulong)(System.Int128)4UL");
    }

    [Fact]
    public void A_concatenation_with_an_if_operand_distributes_into_the_arms()
    {
        var cs = EmitZig("""
            fn pick(upper: bool) u8 {
                const charset = "0123456789" ++ if (upper) "ABCDEF" else "abcdef";
                return charset[12];
            }
            pub fn main() u8 {
                const fixed = "ab" ++ if (true) "cd" else "ef";
                return pick(false) - pick(true) + fixed[3];
            }
            """);
        // Task #170 (std.fmt.bytesToHex's `"0123456789" ++ if (case == .upper) "ABCDEF" else "abcdef"`): as a whole right-hand
        // side, `a ++ if (c) x else y` concatenates into each arm at compile time and a runtime condition picks one; a
        // comptime one keeps only its arm. zig returns 132.
        cs.ShouldContain("(Cond.B(upper) ? Libc.L(\"0123456789ABCDEF\\0\"u8) : Libc.L(\"0123456789abcdef\\0\"u8))");
        cs.ShouldContain("byte* @fixed = Libc.L(\"abcd\\0\"u8);");
    }

    [Fact]
    public void A_concatenation_with_if_arms_of_two_lengths_is_rejected()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            fn pick(upper: bool) u8 {
                const s = "a" ++ if (upper) "b" else "de";
                return s[1];
            }
            pub fn main() u8 {
                return pick(false);
            }
            """));
        // Task #170: arms of two lengths make the `if` a slice, which `++` cannot take at run time.
        ex.Message.ShouldContain("zig: unable to resolve comptime value");
    }

    [Fact]
    public void Curated_array_list_append_n_times_and_replace_range()
    {
        var cs = EmitZig("""
            const std = @import("std");
            pub fn main() !u8 {
                var buf: [256]u8 = undefined;
                var fba = std.heap.FixedBufferAllocator.init(&buf);
                const gpa = fba.allocator();
                var l: std.ArrayList(u8) = .empty;
                defer l.deinit(gpa);
                try l.appendNTimes(gpa, 7, 3);
                try l.insertSlice(gpa, 1, &.{ 1, 2 });
                l.replaceRangeAssumeCapacity(0, 1, &.{9});
                try l.replaceRange(gpa, 2, 2, &.{ 4, 5, 6 });
                try l.ensureUnusedCapacity(gpa, 2);
                l.appendNTimesAssumeCapacity(3, 2);
                try l.replaceRange(gpa, 1, 3, &.{});
                return l.items[0] + l.items[1] * 10 + l.items[4] * 3 + @as(u8, @intCast(l.items.len));
            }
            """);
        // Task #172: `appendNTimes` / `replaceRange` (and their AssumeCapacity forms) map onto the runtime ZigList, the
        // replacement slice coerced as insertSlice's is (`&.{}` an empty one). zig returns 83.
        cs.ShouldContain("_ = ErrUnion.Try(l.AppendNTimes(ZigAlloc.FbaAllocator(&fba), 7, 3, 1));");
        cs.ShouldContain("l.ReplaceRangeAssumeCapacity(0, 1, new ConstSlice<byte>(root__anon1, 1UL));");
        cs.ShouldContain("_ = ErrUnion.Try(l.ReplaceRange(ZigAlloc.FbaAllocator(&fba), 2, 2, new ConstSlice<byte>(root__anon2, 3UL), 1));");
        cs.ShouldContain("l.AppendNTimesAssumeCapacity(3, 2);");
    }

    [Fact]
    public void An_anytype_parameter_sizes_the_return_type()
    {
        var cs = EmitZig("""
            fn doubled(input: anytype) [input.len * 2]u8 {
                if (input.len == 0) return [_]u8{};
                var out: [input.len * 2]u8 = undefined;
                for (input, 0..) |b, i| {
                    out[i * 2] = b;
                    out[i * 2 + 1] = b +% 1;
                }
                return out;
            }
            pub fn main() u8 {
                const two = doubled([_]u8{ 3, 7 });
                const three = doubled([_]u8{ 1, 2, 4 });
                const none = doubled([_]u8{});
                return two[3] * 10 + three[5] + @as(u8, @intCast(three.len + none.len));
            }
            """);
        // Task #173 (std.fmt.bytesToHex's `fn bytesToHex(input: anytype, case: Case) [input.len * 2]u8`): the return type
        // reads the `anytype` parameter, bound to its inferred type while each instance's signature lowers, so an array's
        // `.len` folds per instance, as does the body's `if (input.len == 0) return [_]u8{};`. zig returns 91.
        cs.ShouldContain("internal static unsafe byte* doubled__unsigned_char_3_(byte* input)");
        cs.ShouldContain("byte* @out = stackalloc byte[6];");
        cs.ShouldContain("return ZigAlloc.CopyArrayResult<byte>(@out, 6);");
        cs.ShouldContain("return ZigAlloc.CopyArrayResult<byte>(__cl3, 0);");
    }

    [Fact]
    public void A_comptime_float_comparison_short_circuits_an_and()
    {
        var cs = EmitZig("""
            fn big(comptime y: comptime_int) comptime_int {
                if (y > 30) @compileError("analysed an arm zig never reaches");
                return y * 2;
            }
            fn digits(x: anytype) u8 {
                const bits = @typeInfo(@TypeOf(x)).int.bits;
                var n: u8 = 0;
                inline for (0..3) |i| {
                    if (bits > (1 << (3 - i)) * 5 * @log2(10.0) and x >= big((1 << (3 - i)) * 5)) n += 1 << i;
                }
                return n;
            }
            pub fn main() u8 {
                var a: u32 = 70;
                var b: u64 = 70;
                var c: u64 = 7;
                _ = .{ &a, &b, &c };
                return digits(a) * 10 + digits(b) + digits(c) * 3;
            }
            """);
        // Task #171 (std.math.log10_int's `bit_size > (1 << (11 - i)) * 5 * @log2(10.0) and val >= pow10(…)`): a comparison of
        // comptime numbers, a float one included, settles at compile time, so a false left side leaves the right one
        // unanalysed (`big(40)` would be a `@compileError`) and the dead iterations drop. zig returns 4.
        cs.ShouldContain("x >= (System.Int128)20UL");
        cs.ShouldNotContain("big__");
    }

    [Fact]
    public void A_comptime_only_recursion_takes_an_evaluated_argument()
    {
        var cs = EmitZig("""
            fn pow10(comptime y: comptime_int) comptime_int {
                if (y == 0) return 1;

                var squaring = 0;
                var s = 1;

                while (s <= y) : (s <<= 1) {
                    squaring += 1;
                }

                squaring -= 1;

                var result = 10;

                for (0..squaring) |_| {
                    result *= result;
                }

                const rest_exp = y - (1 << squaring);

                return result * pow10(rest_exp);
            }
            pub fn main() u8 {
                return @as(u8, pow10(2)) + @as(u8, pow10(0)) + @as(u8, pow10(1));
            }
            """);
        // Task #171 (std.math.log10's `pow10`): `return result * pow10(rest_exp);` reads comptime vars a loop mutates, so the
        // recursive instance takes `y` as an ordinary parameter the interpreter binds per call. zig returns 111.
        cs.ShouldContain("return (byte)((byte)(System.Int128)100UL + (byte)(System.Int128)1UL + (byte)(System.Int128)10UL);");
    }

    [Fact]
    public void A_runaway_comptime_recursion_is_rejected()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            fn f(comptime y: comptime_int) comptime_int {
                if (y == 0) return 1;
                var s = 1;
                s += 1;
                const r = y - s;
                return 2 * f(r);
            }
            pub fn main() u8 {
                return @as(u8, f(5));
            }
            """));
        // Task #171: a recursion that never reaches its base case is zig's "evaluation exceeded 1000 backwards branches"; the
        // interpreter's own stack had overflowed, which ends the process.
        ex.Message.ShouldContain("evaluation exceeded 1000 nested calls");
    }

    [Fact]
    public void An_empty_asm_barrier_lowers_to_nothing()
    {
        var cs = EmitZig("""
            inline fn barrier(x: anytype) void {
                if (!@inComptime()) asm volatile (""
                    :
                    : [x] "r" (x),
                );
            }
            pub fn main() u8 {
                var x: u64 = 42;
                _ = &x;
                barrier(x);
                return @intCast(x);
            }
            """);
        // Task #174 (std.hash.XxHash3's disableAutoVectorization): an empty `asm volatile ("" : : [x] "r" (x))` emits no
        // instruction and writes nothing, only an optimizer barrier, so it lowers to nothing. zig returns 42.
        cs.ShouldContain("internal static void barrier__u64(ulong x)");
        cs.ShouldContain("barrier__u64(x);");
    }

    [Fact]
    public void A_non_empty_asm_is_still_out_of_scope()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            pub fn main() u8 {
                var x: u64 = 42;
                _ = &x;
                asm volatile ("nop"
                    :
                    : [x] "r" (x),
                );
                return @intCast(x);
            }
            """));
        // Task #174: only the empty barrier is a no-op; an instruction has no C# form.
        ex.Message.ShouldContain("zig inline assembly (`asm`) is out of scope");
    }

    [Fact]
    public void A_byte_slice_ptr_cast_to_vectors_and_a_lane_read_through_a_vector_pointer()
    {
        var cs = EmitZig("""
            const Block = @Vector(8, u64);
            fn sum(blocks: []align(1) const Block) u64 {
                var acc: u64 = 0;
                for (blocks) |b| acc +%= @reduce(.Add, b);
                return acc;
            }
            pub fn main() u8 {
                var buf: [128]u8 = undefined;
                for (&buf, 0..) |*p, i| p.* = @intCast(i);
                const blocks: []align(1) const Block = @ptrCast(buf[0..64]);
                const one: *align(1) const Block = @ptrCast(buf[64..128]);
                return @truncate(sum(blocks) +% one[0]);
            }
            """);
        // Task #175 (std.hash.XxHash3's `[]align(1) const Block` / `*align(1) const Block`, `Block = @Vector(8, u64)`): a
        // slice cast to a slice of vectors keeps its memory and counts `len * @sizeOf(src) / @sizeOf(dst)` elements; a
        // comptime-bounds slice cast to a single pointer is its pointer; `p[i]` through that pointer reads a lane. zig returns 32.
        cs.ShouldContain("/ ((ulong)(sizeof(System.Runtime.Intrinsics.Vector512<ulong>))));");
        cs.ShouldContain("System.Runtime.Intrinsics.Vector512<ulong>* one = (System.Runtime.Intrinsics.Vector512<ulong>*)(buf + 64);");
        cs.ShouldContain("ZigVec.Get(*one, 0)");
    }

    [Fact]
    public void An_array_local_bit_cast_from_a_two_dimensional_literal_or_a_wide_integer()
    {
        var cs = EmitZig("""
            fn mix(input: []const u8, secret: []const u8) u64 {
                const blk: [4]u64 = @bitCast([_][16]u8{ input[0..16].*, secret[0..16].* });
                return blk[0] +% blk[1] *% 3 +% blk[2] *% 5 +% blk[3];
            }
            pub fn main() u8 {
                var buf: [32]u8 = undefined;
                for (&buf, 0..) |*p, i| p.* = @intCast(i * 7 + 1);
                return @truncate(mix(buf[0..16], buf[16..32]));
            }
            """);
        var wide = EmitZig("""
            fn fold(a: u64, b: u64) u64 {
                const wide: [2]u64 = @bitCast(@as(u128, a) *% b);
                return wide[0] ^ wide[1];
            }
            pub fn main() u8 {
                var a: u64 = 0x1234_5678_9abc_def1;
                _ = &a;
                return @truncate(fold(a, 0xfedc_ba98_7654_3211));
            }
            """);
        // Task #176 (std.hash.XxHash3's mix16 and fold): a 2-D literal row copied out of a slice (`input[0..16].*`) reads
        // its elements off the slice's pointer, and an array local initialized by `@bitCast` gets its own storage with the
        // operand's bytes copied in, a scalar through an addressable temp. zig returns 138 and 34.
        cs.ShouldContain("(secret.Ptr + 0)[15] };");
        cs.ShouldContain("memcpy(blk, __cl0, 32);");
        wide.ShouldContain("memcpy(wide, &__bits0, 16);");
    }

    [Fact]
    public void An_array_local_bit_cast_of_another_size_is_rejected()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            pub fn main() u8 {
                var v: u32 = 1;
                _ = &v;
                const x: [3]u8 = @bitCast(v);
                return x[0];
            }
            """));
        // Task #176: zig refuses a `@bitCast` between sizes (`[3]u8` from a `u32`).
        ex.Message.ShouldContain("zig: @bitCast size mismatch");
    }

    [Fact]
    public void A_noinline_fn_parses_and_lowers_as_a_plain_fn()
    {
        var cs = EmitZig("""
            const S = struct {
                v: u8,
                noinline fn get(self: S) u8 {
                    return self.v;
                }
                pub noinline fn twice(self: S) u8 {
                    return self.v * 2;
                }
            };
            const E = enum(u8) {
                a,
                b,
                noinline fn code(e: E) u8 {
                    return @intFromEnum(e) + 1;
                }
            };
            noinline fn add(a: u8, b: u8) u8 {
                @branchHint(.unlikely);
                return a + b;
            }
            pub noinline fn sub(a: u8, b: u8) u8 {
                return a - b;
            }
            pub fn main() u8 {
                const s = S{ .v = 5 };
                const noinline_count: u8 = 1;
                return add(s.get(), s.twice()) + E.b.code() + sub(9, 4) + noinline_count;
            }
            """);
        // Task #177 (std.hash.XxHash3's `noinline fn hashLong`, which had failed xxhash.zig's parse at line 678): `noinline`
        // on a top-level fn and on struct and enum methods, `pub` or not, is an optimizer hint, so each lowers as a plain fn;
        // `noinline_count` stays an identifier. zig returns 23.
        cs.ShouldContain("internal static byte add(byte a, byte b)");
        cs.ShouldContain("internal static byte sub(byte a, byte b)");
        cs.ShouldContain("byte noinline_count = 1;");
    }

    [Fact]
    public void A_labeled_block_as_a_call_argument_is_hoisted()
    {
        var cs = EmitZig("""
            const Acc = struct {
                total: u32,
                fn digest(self: *const Acc, len: u32, last: *const [4]u8) u32 {
                    return self.total + len * 10 + last[0] + last[3];
                }
            };
            fn pick(buf: []const u8, copy: *[4]u8, n: usize) *const [4]u8 {
                _ = copy;
                return buf[n..][0..4];
            }
            pub fn main() u8 {
                var buf: [8]u8 = undefined;
                for (&buf, 0..) |*p, i| p.* = @intCast(i + 1);
                var copy: [4]u8 = undefined;
                const acc = Acc{ .total = 3 };
                var buffered: usize = 6;
                _ = &buffered;
                const r = acc.digest(2, last: {
                    if (buffered >= 4) {
                        break :last pick(&buf, &copy, buffered - 4);
                    } else {
                        @memcpy(copy[0..4], buf[0..4]);
                        break :last &copy;
                    }
                });
                return @intCast(r);
            }
            """);
        // Task #178 (std.hash.XxHash3.final's `acc.digest(len, last_block: { … break :last_block p; })`): a labeled value-block
        // in a sub-expression runs in the statement's hoist and fills a result temp the argument reads. zig returns 32.
        cs.ShouldContain("byte* __blk0 = default(byte*);");
        cs.ShouldContain("goto __blk0_end;");
    }

    [Fact]
    public void The_address_of_a_container_array_const_is_static_storage()
    {
        var cs = EmitZig("""
            const Tab = struct {
                const table: [4]u8 = .{ 3, 5, 7, 11 };
                fn get() *const [4]u8 {
                    return &table;
                }
                fn sum(t: *const [4]u8) u8 {
                    return t[0] + t[1] + t[2] + t[3];
                }
                fn run() u8 {
                    const p = &table;
                    return sum(p) + get()[3];
                }
            };
            pub fn main() u8 {
                return Tab.run() + Tab.get()[1];
            }
            """);
        // Task #178 (XxHash3's `const secret = &default_secret;` over a `[192]u8`): an array const of literal elements gets
        // static storage, so `&` of it outlives the frame (it is returned here); it had been a temp's address. zig returns 42.
        cs.ShouldContain("public static unsafe byte* Tab__table__static = Libc.GlobalArrayFrom<byte>(new byte[]{ 3, 5, 7, 11 });");
        cs.ShouldContain("return Tab__table__static;");
    }

    [Fact]
    public void Shuffle_builds_lanes_from_a_comptime_mask()
    {
        var cs = EmitZig("""
            const V = @Vector(4, u32);
            pub fn main() u8 {
                var a = V{ 1, 2, 3, 4 };
                var b = V{ 10, 20, 30, 40 };
                _ = .{ &a, &b };
                const s = @shuffle(u32, a, b, [_]i32{ 3, -1, 0, -4 });
                const t = @shuffle(u32, a, undefined, [_]i32{ 1, 0, 3, 2 });
                var buf: [8]u8 = .{ 1, 2, 3, 4, 5, 6, 7, 8 };
                @prefetch(@as([*]const u8, &buf) + 2, .{});
                return @truncate(s[0] * 1000 + s[1] * 100 + s[2] * 10 + s[3] + t[0] + t[3]);
            }
            """);
        // Task #179 (XxHash3's round and accumulate): lane i of `@shuffle(E, a, b, mask)` is a[m] or b[~m]; `@prefetch` is a
        // hint with no observable effect. zig returns 191.
        cs.ShouldContain("Create((uint)ZigVec.Get(a, 3), (uint)ZigVec.Get(b, 0), (uint)ZigVec.Get(a, 0), (uint)ZigVec.Get(b, 3));");
        cs.ShouldContain("return (byte)(ZigVec.Get(s, 0) * (uint)(1000)");
    }

    [Fact]
    public void A_shuffle_mask_out_of_range_is_rejected()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            const V = @Vector(4, u32);
            pub fn main() u8 {
                var a = V{ 1, 2, 3, 4 };
                _ = &a;
                const s = @shuffle(u32, a, undefined, [_]i32{ 4, 0, 1, 2 });
                return @truncate(s[0]);
            }
            """));
        // Task #179: zig's "mask element at index '0' selects out-of-bounds index".
        ex.Message.ShouldContain("is out of range of its operand");
    }

    [Fact]
    public void A_typed_vector_literal_names_the_vector_through_its_alias()
    {
        var cs = EmitZig("""
            const V = @Vector(4, u32);
            fn flip(secret: *const [16]u8) u32 {
                const f: [2]u32 = @bitCast(secret[4..12].*);
                return f[0] ^ f[1];
            }
            pub fn main() u8 {
                const v = V{ 1, 2, 3, 4 };
                const w = v * V{ 5, 6, 7, 8 };
                var s: [16]u8 = undefined;
                for (&s, 0..) |*p, i| p.* = @intCast(i * 3);
                return @truncate(@reduce(.Add, w) +% flip(&s));
            }
            """);
        // Task #178 (XxHash3's `Block{ … }` with `const Block = @Vector(8, u64);`): one lane per positional element; and
        // `@bitCast(secret[4..12].*)` into an array local copies the comptime-bounds slice's bytes. zig returns 90.
        cs.ShouldContain("System.Runtime.Intrinsics.Vector128<uint> v = System.Runtime.Intrinsics.Vector128.Create((uint)1, (uint)2, (uint)3, (uint)4);");
    }

    [Fact]
    public void A_ptr_cast_of_a_local_holding_an_array_pointer_casts_its_pointer()
    {
        var cs = EmitZig("""
            const V = @Vector(4, u32);
            fn last(input: []const u8) u32 {
                const block = input[input.len - @sizeOf(V) ..][0..@sizeOf(V)];
                const p: *align(1) const V = @ptrCast(block);
                return p.*[1] >> 24;
            }
            pub fn main() u8 {
                var buf: [40]u8 = undefined;
                for (&buf, 0..) |*b, i| b.* = @truncate(i * 3);
                return @truncate(last(buf[0..]) + last(buf[0..30]));
            }
            """);
        // Task #180 (XxHash3's `const last_block = input[…][0..@sizeOf(Block)];` then `@ptrCast(last_block)`): dotcc holds
        // the `*const [16]u8` as a slice, and the cast is of its pointer (it had been of the slice, CS0030). zig returns 156.
        cs.ShouldContain("System.Runtime.Intrinsics.Vector128<uint>* p = (System.Runtime.Intrinsics.Vector128<uint>*)block.Ptr;");
    }

    [Fact]
    public void An_array_stored_through_a_pointer_copies_its_elements()
    {
        var cs = EmitZig("""
            fn fill(out: *[4]u8, src: *const [4]u8) void {
                out.* = src.*;
            }
            fn fill2(out: *[4]u8, words: *const [1]u32) void {
                out.* = @as(*const [4]u8, @ptrCast(words)).*;
            }
            fn fill3(out: *[4]u8) void {
                out.* = .{ 9, 8, 7, 6 };
            }
            fn fill4(out: *[4]u8, v: [4]u8) void {
                out.* = v;
            }
            pub fn main() u8 {
                var a: [4]u8 = .{ 0, 0, 0, 0 };
                const b = [4]u8{ 1, 2, 3, 4 };
                fill(&a, &b);
                var c: [4]u8 = undefined;
                const w = [1]u32{0x04030201};
                fill2(&c, &w);
                var d: [4]u8 = undefined;
                fill3(&d);
                var e: [4]u8 = undefined;
                fill4(&e, b);
                return a[0] + a[3] * 10 + c[1] * 50 + d[2] + e[3];
            }
            """);
        // Task #184 (std.crypto.blake2's final): `out.* = v` with `out: *[4]u8` copies into the array `out` names. It had been
        // `@out = src;`, rebinding the pointer parameter, so the caller's array was never written. zig returns 152.
        cs.ShouldContain("ZigMem.CopyForwards<byte>(new Slice<byte>(@out, 4UL), new ConstSlice<byte>(src, 4UL));");
        cs.ShouldNotContain("@out = ");
    }

    [Fact]
    public void A_comptime_block_reaching_unreachable_is_zigs_compile_error()
    {
        // Task #189: `comptime { if (n > 10) unreachable; }` whose condition folds true is zig's "reached unreachable code";
        // it had been reported as an unsupported `StmtExpr`. Skipping the check where a comptime_int value is evaluated
        // early does not skip it: the instance body still runs it.
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            inline fn chk(comptime n: comptime_int) comptime_int {
                comptime {
                    if (n > 10) unreachable;
                }
                return n * 2;
            }
            inline fn g(comptime T: type, comptime m: comptime_int) T {
                return m;
            }
            inline fn f(comptime T: type) T {
                const x = chk(20) + 1;
                return g(T, x);
            }
            pub fn main() u8 {
                return f(u8);
            }
            """));
        ex.Message.ShouldContain("reached unreachable code");
    }

    [Fact]
    public void An_empty_literal_at_a_nonzero_extent_is_still_rejected()
    {
        Should.Throw<Exception>(() => EmitZig("""
            pub fn main() u8 {
                const a: [3]u8 = [3]u8{};
                return a[0];
            }
            """)).Message.ShouldContain("expected 3 array elements; found 0");
    }

    [Fact]
    public void A_destructure_takes_an_orelse_return_fallback()
    {
        var cs = EmitZig("""
            fn cut(s: []const u8, c: u8) ?struct { []const u8, []const u8 } {
                for (s, 0..) |ch, i| {
                    if (ch == c) return .{ s[0..i], s[i + 1 ..] };
                }
                return null;
            }
            fn parse(s: []const u8) !usize {
                const a, const b = cut(s, ':') orelse return error.Bad;
                return a.len * 10 + b.len;
            }
            pub fn main() u8 {
                const x = parse("ab:cde") catch 0;
                const y = parse("nocolon") catch 7;
                return @intCast(x + y);
            }
            """);
        // Task #192 (std.Uri.parse's `const scheme, const rest = std.mem.cutScalar(u8, text, ':') orelse return
        // error.InvalidFormat;`): the destructure's RHS is a statement point, so the control-flow fallback hoists ahead of
        // the tuple temp. zig returns 30.
        cs.ShouldContain("return ErrUnion<ulong>.Err(1);");
        cs.ShouldContain("ConstSlice<byte> a = __tup0.Item1;");
    }

    [Fact]
    public void A_pointer_orelse_rereads_an_element_and_an_array_of_pointers_copies()
    {
        var cs = EmitZig("""
            const Node = struct {
                key: u8,
                children: [2]?*Node,
            };
            fn firstChild(n: *Node) ?*Node {
                return n.children[0] orelse n.children[1];
            }
            fn pick(n: *Node, right: bool) *Node {
                return n.children[@intFromBool(right)] orelse unreachable;
            }
            pub fn main() u8 {
                var leaf = Node{ .key = 40, .children = .{ null, null } };
                var a = Node{ .key = 1, .children = .{ null, &leaf } };
                var b: Node = undefined;
                b.key = 1;
                b.children = a.children;
                const c = pick(&b, true);
                const d = firstChild(&a) orelse return 99;
                a.children = [_]?*Node{ null, null };
                var gone: u8 = 0;
                while (a.children[0] orelse a.children[1]) |_| {
                    gone += 50;
                    break;
                }
                return c.key + d.key / 20 + gone + b.key - 1;
            }
            """);
        // Task #193 (std.Treap's `node.children[0] orelse node.children[1]` and `new.children = old.children`): an element
        // read is a pure reread, so the conditional names it twice; a `[2]?*Node` copy is the runtime's PtrSlice overload,
        // whose type argument is the pointee (C# takes no pointer type argument, CS0306). zig returns 42.
        cs.ShouldContain("? ((Node**)&n->children)[0] : ((Node**)&n->children)[1]");
        cs.ShouldContain("ZigMem.CopyForwards<Node>(new PtrSlice<Node>((Node**)&b.children, 2UL), new ConstPtrSlice<Node>((Node**)&a.children, 2UL));");
    }

    [Fact]
    public void A_pointer_orelse_binds_a_call_operand_to_a_temp()
    {
        var cs = EmitZig("""
            const Node = struct { key: u8, next: ?*Node };
            var g = Node{ .key = 40, .next = null };
            fn get(n: u8) ?*Node {
                return if (n == 0) null else &g;
            }
            var calls: u8 = 0;
            fn bump() u8 {
                calls += 1;
                return calls;
            }
            pub fn main() u8 {
                var fallback = Node{ .key = 7, .next = null };
                const p = get(1) orelse &fallback;
                const q = get(0) orelse &fallback;
                const r = get(bump()) orelse &fallback;
                return p.key + q.key / 7 + r.key / 40 + calls - 2;
            }
            """);
        // Task #193: a call is no pure reread, so where the statement can hoist it the left operand is bound once, first.
        // zig returns 41.
        cs.ShouldContain("Node* __anf0 = get(1);");
        cs.ShouldContain("Node* p = (__anf0 != null ? __anf0 : &fallback);");
        cs.ShouldContain("Node* __anf2 = get(bump());");
    }

    [Fact]
    public void A_pointer_orelse_over_a_call_in_a_loop_condition_is_evaluated_every_turn()
        // Task #193. zig returns 3.
        => string.Join(' ', EmitZig("""
            const Node = struct { key: u8 };
            var g = Node{ .key = 3 };
            fn get(n: u8) ?*Node {
                return if (n == 0) null else &g;
            }
            pub fn main() u8 {
                var fb = Node{ .key = 5 };
                var i: u8 = 0;
                while (i < (get(i) orelse &fb).key) : (i += 1) {}
                return i;
            }
            """).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ShouldMatch(@"for \(; ; i \+= \(byte\)\(1\)\) \{ byte (\w+) = i; Node\* (\w+) = get\(i\); if \(!\(\1 < \(\2 != null \? \2 : &fb\)->key\)\) break;");

    [Fact]
    public void A_comptime_anytype_function_argument_keys_a_type_returning_generic()
    {
        var cs = EmitZig("""
            fn Sorted(comptime T: type, comptime lessFn: anytype) type {
                return struct {
                    pub fn pick(a: T, b: T) T {
                        return if (lessFn(a, b)) a else b;
                    }
                };
            }
            fn less(a: u8, b: u8) bool {
                return a < b;
            }
            pub fn main() u8 {
                const S = Sorted(u8, less);
                return S.pick(42, 50);
            }
            """);
        // Task #193 (std.Treap's `comptime compareFn: anytype`): the argument binds as a `comptime f: fn (…)` does, and the
        // function joins the instance key. zig returns 42.
        cs.ShouldContain("return Sorted__u8_fnless_pick(42, 50);");
        cs.ShouldContain("return (Cond.B(less(a, b)) ? a : b);");
    }

    [Fact]
    public void A_comptime_anytype_value_argument_to_a_type_returning_generic_is_not_supported_yet()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            fn Sorted(comptime T: type, comptime lessFn: anytype) type {
                return struct {
                    pub fn pick(a: T, b: T) T {
                        return if (lessFn(a, b)) a else b;
                    }
                };
            }
            pub fn main() u8 {
                const S = Sorted(u8, 5);
                return S.pick(42, 50);
            }
            """));
        // Task #193: only a function is modeled there; zig itself rejects this program (it calls a comptime_int).
        ex.Message.ShouldContain("the `comptime lessFn: anytype` argument must name a function at compile time");
    }

    [Fact]
    public void A_later_struct_field_that_hoists_goes_after_the_earlier_impure_fields()
    {
        var cs = EmitZig("""
            const It = struct {
                parts: []const u8,
                i: usize = 0,
                fn next(it: *It) ?u8 {
                    if (it.i >= it.parts.len) return null;
                    defer it.i += 1;
                    return it.parts[it.i];
                }
            };
            const V = struct { a: u8, b: u8, c: u8 };
            fn num(x: u8) !u8 {
                if (x > 9) return error.Big;
                return x;
            }
            fn parse(parts: []const u8) !V {
                var it = It{ .parts = parts };
                const v = V{
                    .a = try num(it.next() orelse 0),
                    .b = try num(it.next() orelse return error.Short),
                    .c = try num(it.next() orelse return error.Short),
                };
                return v;
            }
            pub fn main() u8 {
                const v = parse(&.{ 4, 2, 7 }) catch return 1;
                const short = if (parse(&.{ 1, 2 })) |_| @as(u8, 0) else |_| @as(u8, 50);
                return v.a * 10 + v.b * 3 + v.c + short;
            }
            """);
        // Task #195 (std.SemanticVersion.parse's `.minor = try parseNum(it.next() orelse return error.InvalidVersion)` after
        // `.major = try parseNum(it.first())`): zig evaluates the fields in order, so the earlier field's call is bound to a
        // temp ahead of the later field's hoisted `orelse return`, rather than refused. zig returns 103.
        cs.ShouldMatch(@"(?s)byte (\w+) = ErrUnion\.Try\(num\(\(It_next\(&it\) \?\? 0\)\)\);\s+byte\? \w+ = It_next\(&it\);.*?byte (\w+) = ErrUnion\.Try\(num\(\w+\)\);.*?V v = new V \{ a = \1, b = \2, c = ErrUnion\.Try\(num\(\w+\)\) \};");
    }

    [Fact]
    public void The_fields_of_a_struct_literal_stay_behind_the_operand_to_its_left()
    {
        var cs = EmitZig("""
            const S = struct { a: u8, b: u8 };
            var n: u8 = 0;
            fn side() u8 {
                n += 1;
                return n;
            }
            fn opt(x: u8) ?u8 {
                return if (x > 0) x else null;
            }
            pub fn main() u8 {
                return side() + (S{ .a = side(), .b = opt(side()) orelse return 0 }).b;
            }
            """);
        // `side()` runs before the literal, so it is held ahead of the literal's fields (GH #628). zig returns 4.
        cs.ShouldMatch(@"(?s)byte (\w+) = side\(\);\s+byte (\w+) = side\(\);\s+byte\? (\w+) = opt\(side\(\)\);.*?return \(byte\)\(\1 \+ new S \{ a = \2, b = \w+ \}\.b\);");
    }

    [Fact]
    public void A_catch_switch_value_takes_an_optional_result_type()
    {
        var cs = EmitZig("""
            const E = error{ Bad, Big };
            fn parse(x: u8) E!u8 {
                if (x == 0) return error.Bad;
                if (x > 200) return error.Big;
                return x;
            }
            pub fn main() u8 {
                var total: u8 = 0;
                for ([_]u8{ 5, 0, 7 }) |x| {
                    const v: ?u8 = parse(x) catch |err| switch (err) {
                        error.Bad => null,
                        error.Big => unreachable,
                    };
                    total += if (v) |n| n else 30;
                }
                return total;
            }
            """);
        // Task #195 (std.SemanticVersion.order's `const lnum: ?usize = parseUnsigned(…) catch |err| switch (err) {
        // error.InvalidCharacter => null, … };`): the result is the declared `?u8`, so a prong may be `null` (it had been
        // the `u8` payload, CS0037). zig returns 42.
        cs.ShouldContain("byte? __cfv0 = default;");
        cs.ShouldContain("__vcf0 = null;");
    }

    [Fact]
    public void A_memcpy_operand_may_be_a_many_pointer_when_the_other_has_a_length()
    {
        var cs = EmitZig("""
            pub fn main() u8 {
                var dst: [4]u8 = .{ 0, 0, 0, 0 };
                const src = [_]u8{ 1, 2, 3, 4, 5 };
                const p: [*]const u8 = &src;
                @memcpy(dst[0..3], p);
                var raw: [4]u8 = .{ 0, 0, 0, 0 };
                const q: [*]u8 = &raw;
                @memcpy(q, src[1..3]);
                @memmove(dst[1..], p);
                return dst[0] + dst[3] * 10 + raw[0] * 3 + raw[1];
            }
            """);
        // Task #194 (std.Deque's `@memcpy(deque.buffer[deque.head..], items.ptr)`): a many-item pointer takes the other
        // operand's length, through the runtime's pointer overloads. zig returns 40.
        cs.ShouldContain("ZigMem.CopyForwards<byte>(new Slice<byte>(dst + 0, (ulong)(3 - 0)), p);");
        cs.ShouldContain("ZigMem.CopyForwards<byte>(q, new ConstSlice<byte>(root__anon0 + 1, (ulong)(3 - 1)));");
        cs.ShouldContain("ZigMem.Move<byte>(new Slice<byte>(dst + 1, 4UL - (ulong)1), p);");
    }

    [Fact]
    public void A_memcpy_between_two_many_pointers_is_rejected()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            pub fn main() u8 {
                var raw: [4]u8 = .{ 0, 0, 0, 0 };
                const src = [_]u8{ 1, 2, 3, 4 };
                const p: [*]const u8 = &src;
                const q: [*]u8 = &raw;
                @memcpy(q, p);
                return raw[0];
            }
            """));
        // Task #194: neither operand has a length (zig: "unknown copy length").
        ex.Message.ShouldContain("at least one of dest and source must have a length");
    }

    [Fact]
    public void A_zero_length_array_field_has_no_storage()
    {
        var cs = EmitZig("""
            const Header = struct {
                kind: u8,
                len: u8,
                data: [0]u8,
            };
            pub fn main() u8 {
                var h = Header{ .kind = 40, .len = 2, .data = .{} };
                h.len += @sizeOf(Header);
                return h.kind + h.len - @sizeOf(Header);
            }
            """);
        // Task #197: zig's `data: [0]u8` (the flexible-array idiom) had emitted `fixed byte data[0]`, which C# rejects
        // (CS1665). It has no storage, so it is left out and its literal init stores nothing. zig returns 42.
        cs.ShouldContain("struct Header" + "\n{\n    public byte kind;\n    public byte len;\n}");
    }

    [Fact]
    public void A_zero_length_array_field_is_its_address_in_the_object()
    {
        var cs = EmitZig("""
            const Header = struct {
                kind: u8,
                data: [0]u8,
            };
            pub fn main() u8 {
                var h = Header{ .kind = 42, .data = .{} };
                const p: [*]u8 = &h.data;
                _ = p;
                return h.kind + @as(u8, @intCast(h.data.len));
            }
            """);
        // Task #197 / GH #246: no storage of its own, its address is the byte after the fields before it (the layout
        // model's offset), and the struct keeps the model's size. zig returns 42.
        cs.ShouldContain("byte* p = (byte*)((byte*)&h + 1);");
        cs.ShouldContain("LayoutKind.Sequential, Size = 1)]\nstruct Header");
    }

    [Fact]
    public void Storing_a_void_value_into_void_as_data_storage_emits_nothing()
    {
        var cs = EmitZig("""
            fn Set(comptime V: type) type {
                return struct {
                    vals: [4]V = undefined,
                    n: usize = 0,
                    fn put(self: *@This(), value: V) void {
                        self.vals[self.n] = value;
                        self.n += 1;
                    }
                    fn putMany(self: *@This(), p: [*]V, value: V) void {
                        p[0] = value;
                        self.n += 1;
                    }
                };
            }
            pub fn main() u8 {
                var s: Set(void) = .{};
                s.put({});
                s.put({});
                s.putMany(&s.vals, {});
                var t: Set(u8) = .{};
                t.put(39);
                return @as(u8, @intCast(s.n)) + t.vals[0];
            }
            """);
        // Task #198 (std.BufSet, hash_map's `self.values()[idx] = value;` with `V = void`): the slot is void as data (the
        // runtime Unit) and the value an erased `void` parameter, so the store moves nothing; it had emitted `_ = value;`
        // over the erased parameter (CS0103). zig returns 42.
        cs.ShouldNotContain("_ = value;");
        cs.ShouldContain("internal static unsafe void Set__void_put(Set__void* self)\n    {\n        self->n += (ulong)(1);\n    }");
    }

    [Fact]
    public void ConstCast_drops_const_from_a_slice_and_from_a_pointer()
    {
        var cs = EmitZig("""
            fn fill(buf: []const u8) u8 {
                const m: []u8 = @constCast(buf);
                m[0] = 40;
                return m[0];
            }
            var cell: u8 = 9;
            pub fn main() u8 {
                const p: *const u8 = &cell;
                const q: *u8 = @constCast(p);
                q.* = 2;
                var storage = [_]u8{ 1, 2 };
                return fill(&storage) + cell;
            }
            """);
        // Task #199 (std.Io.Reader.fixed's `.buffer = @constCast(buffer)`): the same pointer and length as a `[]u8`, and
        // the same address as a `*u8`.
        cs.ShouldContain("Slice<byte> m = ZigMem.ConstCast<byte>(buf);");
        cs.ShouldContain("byte* q = (byte*)p;");
    }

    [Fact]
    public void ConstCast_of_a_non_pointer_is_rejected()
    {
        var ex = Should.Throw<CompileException>(() => EmitZig("""
            pub fn main() u8 {
                const x: u8 = 3;
                return @constCast(x);
            }
            """));
        // Task #199: zig rejects it too ("expected pointer type").
        ex.Message.ShouldContain("zig `@constCast` expects a pointer or a slice");
    }

    [Fact]
    public void A_decl_literal_call_resolves_against_an_enum_result_type()
    {
        var cs = EmitZig("""
            const Limit = enum(usize) {
                nothing = 0,
                _,
                pub fn limited(n: usize) Limit {
                    return @enumFromInt(n);
                }
            };
            fn take(l: Limit) usize {
                return @intFromEnum(l);
            }
            pub fn main() u8 {
                const a: Limit = .limited(30);
                return @intCast(take(.limited(12)) + @intFromEnum(a));
            }
            """);
        // Task #201 (std.Io.Limit): `.limited(n)` is the enum's own function, at a const and at a parameter.
        cs.ShouldContain("Limit a = Limit_limited(30);");
        cs.ShouldContain("take(Limit_limited(12))");
    }

    [Fact]
    public void An_error_switch_prong_captures_the_error()
    {
        var cs = EmitZig("""
            const E = error{ A, B, C };
            fn f(x: u8) E!u8 {
                return switch (x) {
                    0 => error.A,
                    1 => error.B,
                    2 => error.C,
                    else => x,
                };
            }
            fn h(x: u8) E!u8 {
                while (f(x)) |n| {
                    return n;
                } else |err| switch (err) {
                    error.A => return 1,
                    error.B, error.C => |e| return e,
                }
            }
            pub fn main() u8 {
                return h(0) catch 5;
            }
            """);
        // Task #202 (std.Io.Reader): the capture is the switched error; the last prong is the unreachable default.
        cs.ShouldContain("ushort e = err;");
        cs.ShouldContain("return ErrUnion<byte>.Err(e);");
        cs.ShouldContain("throw new System.Diagnostics.UnreachableException(");
    }

    [Fact]
    public void A_value_if_can_end_in_else_return()
    {
        var cs = EmitZig("""
            const E = error{Oom};
            fn pick(opt: ?u8, growable: bool) E!u8 {
                const v: u8 = if (opt) |x| x else if (growable) 40 else return error.Oom;
                return v + 2;
            }
            pub fn main() u8 {
                return pick(null, true) catch 0;
            }
            """);
        // Task #200 (std.heap.MemoryPool.create): the early return is hoisted into the capture-if's else branch, where it
        // runs only when that branch is taken (task #203), not ahead of the whole statement.
        cs.ShouldContain("""
                        else
                        {
                            if (!Cond.B(growable))
                                return ErrUnion<byte>.Err(1);
                            __ifcap0 = 40;
                        }
            """.Replace("\r\n", "\n"));
    }

    [Fact]
    public void The_right_operand_of_and_keeps_its_hoist_inside_the_short_circuit()
    {
        var cs = EmitZig("""
            fn andRhs(a: bool, opt: ?u8) u8 {
                const ok = a and (opt orelse return 20) > 3;
                return if (ok) 1 else 2;
            }
            pub fn main() u8 {
                return andRhs(false, null) + andRhs(true, null);
            }
            """);
        // Task #203: the `orelse return` had been hoisted ahead of the statement, so `andRhs(false, null)` returned 20.
        cs.ShouldContain("""
                    if (Cond.B(a))
                    {
                        if (!Cond.B(opt.HasValue))
                        {
                            return 20;
                        }
            """.Replace("\r\n", "\n"));
        cs.ShouldContain("__anf1 = false;");
    }

    [Fact]
    public void A_switch_expression_arm_that_hoists_becomes_a_statement_switch()
    {
        var cs = EmitZig("""
            fn pick(k: u8, opt: ?u8) u8 {
                const v: u8 = switch (k) {
                    0 => 40,
                    else => opt orelse return 7,
                };
                return v + 2;
            }
            pub fn main() u8 {
                return pick(0, null) + pick(1, null);
            }
            """);
        // Task #203: the arm's early return stays in its section.
        cs.ShouldContain("""
                        default:
                            {
                                if (!Cond.B(opt.HasValue))
                                {
                                    return 7;
                                }
            """.Replace("\r\n", "\n"));
        cs.ShouldContain("byte v = __anf1;");
    }

    [Fact]
    public void A_catch_fallback_that_hoists_runs_only_on_error()
    {
        var cs = EmitZig("""
            fn f(x: u8) !u8 {
                if (x == 0) return error.Bad;
                return x;
            }
            fn g(x: u8, opt: ?u8) u8 {
                const v: u8 = f(x) catch (opt orelse return 8);
                return v;
            }
            pub fn main() u8 {
                return g(3, null) + g(0, 30) + g(0, null);
            }
            """);
        // Task #203: before, the fallback's hoist was refused (it would have run ahead of the call to `f`).
        cs.ShouldContain("""
                    if (Cond.B(__cE.IsErr))
                    {
                        if (!Cond.B(opt.HasValue))
                        {
                            return 8;
                        }
            """.Replace("\r\n", "\n"));
        cs.ShouldContain("__anf1 = __cE.Value;");
    }

    [Fact]
    public void A_hoisted_value_if_result_temp_takes_the_peer_or_sink_type()
    {
        var cs = EmitZig("""
            fn wide(c: bool, opt: ?u64) u64 {
                return (if (c) 5 else opt orelse return 9) * 2;
            }
            fn narrow(c: bool, a: u8, b: u8, opt: ?u8) u8 {
                const v: u8 = if (c) a + b else opt orelse return 11;
                return v;
            }
            fn flag(c: bool, opt: ?bool) bool {
                const v = if (c) true else opt orelse return false;
                return v;
            }
            pub fn main() u8 {
                return @truncate(wide(true, null) + narrow(false, 1, 2, 3) + @intFromBool(flag(false, true)));
            }
            """);
        // Task #203: the ternary it replaces was peer-typed by C#; an `int` temp would not hold the `u64` arm (CS0266).
        cs.ShouldContain("ulong __anf1 = default;");
        cs.ShouldContain("byte __anf3 = default;");
        cs.ShouldContain("CBool __anf5 = default;");
    }

    [Fact]
    public void True_false_and_null_name_enum_and_union_members()
    {
        var cs = EmitZig("""
            const Tok = union(enum) { begin, true, false, null, num: u8 };
            const Kind = enum { true, false, null };
            fn classify(t: Tok) u8 {
                return switch (t) {
                    .true => 1,
                    .null => 3,
                    else => 9,
                };
            }
            pub fn main() u8 {
                const k: Kind = .false;
                const t: Tok = .null;
                return classify(t) + @as(u8, @intFromEnum(k));
            }
            """);
        // Task #207 (std.json's `Token` / `TokenType`): zig's primitive values are plain names after `.` and in a field
        // list, escaped as C# identifiers.
        // A value switch compares the tag (GH #492), so its labels are the tag constants.
        cs.ShouldContain("((byte)t.__tag) switch { (byte)Tok_Tag.@true => 1");
        cs.ShouldContain("Kind k = Kind.@false;");
        cs.ShouldContain("__tag = Tok_Tag.@null");
    }

    [Fact]
    public void Primitive_value_names_take_a_value_and_a_qualified_reference()
    {
        var cs = EmitZig("""
            const Constant = enum(u8) { false, true, _ };
            const Value = enum(u8) {
                null = 0,
                false = 10 + @intFromEnum(Constant.false),
                true = 10 + @intFromEnum(Constant.true),
                undefined = 7,
                _,
            };
            pub fn main() u8 {
                return @intFromEnum(Value.true) + @intFromEnum(Value.undefined);
            }
            """);
        // GH #285 (std.Io.Dispatch's `null = 0`, std.zig.llvm Builder's `false = first_constant + @intFromEnum(Constant.false)`).
        cs.ShouldContain("@null = 0,");
        cs.ShouldContain("@false = 10,");
        cs.ShouldContain("@true = 11,");
        cs.ShouldContain("undefined = 7,");
        cs.ShouldContain("(byte)Value.@true + (byte)Value.undefined");
    }

    [Fact]
    public void An_enum_field_without_a_comma_must_be_the_last()
    {
        var ex = Should.Throw<Exception>(() => EmitZig("""
            const E = enum { a, b c };
            pub fn main() u8 {
                return @intFromEnum(E.c);
            }
            """));
        // Task #207: only the last field may omit its comma, as zig has it ("expected ',' after field"). Letting a comma-less
        // field be followed by another member had put every member-starting token into what may follow an expression.
        ex.Message.ShouldContain("parse error at line 1, column 23");
    }

    [Fact]
    public void An_inline_for_else_runs_the_else_only_when_no_copy_breaks()
    {
        var cs = EmitZig("""
            fn has(size: usize) u8 {
                inline for ([_]type{ u8, u16 }, 0..,) |T, i| {
                    _ = i;
                    if (@sizeOf(T) == size) break;
                } else {
                    return 90;
                }
                return 1;
            }
            pub fn main() u8 {
                return has(2) + has(8);
            }
            """);
        // Task #210 (std.json.static's innerParse): the unrolled copies, then the else body, then the label a `break` in
        // any copy jumps to, past the else.
        cs.ShouldContain("""
                    {
                        return 90;
                    }
                    __ifbrk0:
            """.Replace("\r\n", "\n"));
        cs.ShouldContain("goto __ifbrk0;");
    }

    [Fact]
    public void An_inline_union_prong_binds_each_variant_at_its_own_payload_type()
    {
        var cs = EmitZig("""
            const Tok = union(enum) { begin, number: []const u8, allocated_number: []u8 };
            fn text(t: Tok) []const u8 {
                const slice = switch (t) {
                    inline .number, .allocated_number => |s| s,
                    else => "?",
                };
                return slice;
            }
            pub fn main() u8 {
                const t: Tok = .{ .number = "12" };
                return @intCast(text(t).len);
            }
            """);
        // Task #212 (std.json.static's `inline .number, .allocated_number, .string, .allocated_string => |slice| slice`):
        // one section per listed variant, so the capture is a `[]const u8` in one and a `[]u8` in the other (a plain
        // multi-variant capture requires one shared payload type).
        cs.ShouldContain("ConstSlice<byte> s = t.__payload.number;");
        cs.ShouldContain("Slice<byte> s__1 = t.__payload.allocated_number;");
    }

    [Fact]
    public void An_inline_else_prong_over_a_tagged_union_is_a_loud_cut()
    {
        var ex = Should.Throw<Exception>(() => EmitZig("""
            const U = union(enum) { a: u8, b: u16 };
            fn f(u: U) usize {
                return switch (u) {
                    inline else => |v| @sizeOf(@TypeOf(v)),
                };
            }
            pub fn main() u8 {
                return @intCast(f(.{ .a = 1 }));
            }
            """));
        // Task #212: zig instantiates the prong once per variant; dotcc asks for the variants to be listed.
        ex.Message.ShouldContain("zig `inline else =>` in a switch over the tagged union 'U' is not supported yet (list the variants)");
    }

    [Fact]
    public void A_sentinel_type_argument_keys_its_own_instance_and_folds_its_sentinel()
    {
        var cs = EmitZig("""
            fn sentinelOf(comptime T: type) u8 {
                switch (@typeInfo(T)) {
                    .pointer => |p| {
                        if (p.sentinel()) |s| return s + 1;
                        return 100;
                    },
                    else => return 0,
                }
            }
            pub fn main() u8 {
                return sentinelOf([:0]u8) + sentinelOf([]u8);
            }
            """);
        // Task #213: `[:0]u8` and `[]u8` lower to one slice type but are different zig types, so each keys its own
        // instance, and each folds `sentinel()` from what it spelled.
        cs.ShouldContain("sentinelOf____unsigned_char_s0()");
        cs.ShouldContain("sentinelOf____unsigned_char()");
        cs.ShouldContain("return (byte)(0 + 1);");
        cs.ShouldContain("return 100;");
    }

    [Fact]
    public void The_sentinel_of_a_type_no_spelling_describes_is_a_loud_cut()
    {
        var ex = Should.Throw<Exception>(() => EmitZig("""
            fn sent(x: anytype) u8 {
                const info = @typeInfo(@TypeOf(x)).pointer;
                if (info.sentinel()) |s| return s;
                return 1;
            }
            pub fn main() u8 {
                const a: []const u8 = "hi";
                return sent(a);
            }
            """));
        // Task #213: dotcc erases a sentinel in the lowered type; with no spelling in reach it does not guess.
        ex.Message.ShouldContain("dotcc erases a sentinel in the lowered type, and nothing that spelled this one is in reach");
    }

    [Fact]
    public void Overflow_builtins_over_128_bit_operands_lower_to_the_exact_helpers()
    {
        var cs = EmitZig("""
            pub fn main() u8 {
                var big: u128 = 1;
                big <<= 127;
                var half: i128 = 1;
                half <<= 126;
                const m = @mulWithOverflow(big, @as(u128, 2));
                const a = @addWithOverflow(half, half);
                return @as(u8, m[1]) + @as(u8, a[1]);
            }
            """);
        // Task #214: a 128-bit operand was a loud cut (the helpers' 128-bit accumulator cannot hold its exact result); the
        // runtime's non-generic UInt128 / Int128 overloads now compute it in a BigInteger.
        cs.ShouldContain("ZigMath.MulWithOverflow(big, ");
        cs.ShouldContain("ZigMath.AddWithOverflow(half, half)");
    }

    [Fact]
    public void An_f128_literal_is_the_binary128_nearest_its_spelling()
    {
        var cs = EmitZig("""
            pub fn main() u8 {
                const tenth: f128 = 0.1;
                const half: f128 = 2.5;
                const third: f128 = 1.0 / 3.0;
                var q: f128 = 1;
                q /= 3;
                return @intFromBool(q == third and tenth < half);
            }
            """);
        // Task #214: zig rounds a comptime_float at 128 bits. `0.1` needs 113 significand bits, so it is spelled by its
        // binary128 bits (rounded at compile time); `2.5` widens exactly through `double`; `1.0 / 3.0` runs at 128 bits.
        cs.ShouldContain("Float128.FromBits(new System.UInt128(0x3FFB999999999999UL, 0x999999999999999AUL))");
        cs.ShouldContain("Float128.FromDouble(2.5)");
        cs.ShouldContain("Float128.FromDouble(1.0) / Float128.FromDouble(3.0)");
    }

    [Fact]
    public void F128_conversions_take_the_exact_runtime_helpers()
    {
        var cs = EmitZig("""
            pub fn main() u8 {
                var big: u64 = 1 << 60;
                _ = &big;
                const q: f128 = @floatFromInt(big);
                const w: i128 = @intFromFloat(q);
                const f: f32 = @floatCast(q);
                return @intFromBool(w > 0 and f > 0);
            }
            """);
        // Task #214: Float128's C# operators convert through `long` / `double`, so a u64 above 2^53 would lose bits, an
        // i128 has no route, and `(float)q` picks the truncating `long` operator.
        cs.ShouldContain("Float128.FromUInt64(big)");
        cs.ShouldContain("Float128.ToInt128(q)");
        cs.ShouldContain("(float)(double)q");
    }

    [Fact]
    public void An_untyped_float_const_read_at_an_f128_sink_is_its_literal()
    {
        var cs = EmitZig("""
            const tenth = 0.1;
            pub fn main() u8 {
                const q: f128 = tenth;
                const d: f64 = tenth;
                return @intFromBool(q > 0 and d > 0);
            }
            """);
        // Task #214: `tenth` is a comptime_float, which zig keeps at 128 bits; the lowered global holds a `double`, so at
        // an `f128` sink the read is its literal, rounded at 128 bits, while an `f64` sink still reads the global.
        cs.ShouldContain("Float128 q = Float128.FromBits(new System.UInt128(0x3FFB999999999999UL, 0x999999999999999AUL));");
        cs.ShouldContain("double d = tenth;");
    }
}
