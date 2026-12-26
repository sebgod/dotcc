#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of GH #492, a <c>switch</c> over a tagged union used as a value without a capture, each with
/// the exit code zig gives it: run by <see cref="ZigOptionalRunTests"/> and compared with zig by the
/// <c>union_variant_*</c> rows of <see cref="ZigOracleTests"/>.</summary>
public static class ZigUnionVariantPrograms
{
    /// <summary>The programs as (name, source, exit code).</summary>
    public static readonly (string Name, string Source, int Exit)[] Programs =
    [
        ("union_variant_statement_twice", """
            const U = union(enum) { a: u32, b };
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                var r: u8 = 0;
                r = switch (u) { .a => 3, .b => 2 };
                r += switch (u) { .a => 3, .b => 2 };
                return r;
            }
            """, 6),
        ("union_variant_at_comptime", """
            const U = union(enum) { a: u32, b };
            fn isA(u: U) u8 {
                return switch (u) { .a => 1, .b => 2 };
            }
            pub fn main() u8 {
                const x = comptime isA(.{ .a = 1 });
                const y = comptime isA(.b);
                return x * 10 + y;
            }
            """, 12),
        ("union_variant_if_condition", """
            const U = union(enum) { a: u32, b };
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                if (switch (u) { .a => true, .b => false }) return 1;
                return 2;
            }
            """, 1),
        ("union_variant_array_element", """
            const U = union(enum) { a: u32, b };
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                const l = [_]u8{ switch (u) { .a => 1, .b => 2 }, 7 };
                return l[0] * 10 + l[1];
            }
            """, 17),
        ("union_variant_enum_result", """
            const U = union(enum) { a: u32, b };
            const K = enum { num, none };
            fn kind(u: U) K {
                return switch (u) { .a => .num, .b => .none };
            }
            pub fn main() u8 {
                return if (kind(.b) == .none and kind(.{ .a = 1 }) == .num) 1 else 2;
            }
            """, 1),
        ("union_variant_explicit_tag", """
            const Tag = enum(u8) { a = 5, b = 9 };
            const U = union(Tag) { a: u32, b };
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                var v: U = .b;
                _ = &v;
                return switch (u) { Tag.a => @as(u8, 1), Tag.b => 2 } * 10 + switch (v) { .a => @as(u8, 1), .b => 2 };
            }
            """, 12),
        ("union_variant_error_arm", """
            const U = union(enum) { a: u32, b };
            fn f(u: U) !u8 {
                return switch (u) { .a => 1, .b => error.B };
            }
            pub fn main() u8 {
                return (f(.{ .a = 1 }) catch 7) * 10 + (f(.b) catch 7);
            }
            """, 17),
        ("union_variant_field_value", """
            const U = union(enum) { a: u32, b };
            const S = struct { n: u8, m: u8 = 5 };
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                const s = S{ .n = switch (u) { .a => 1, .b => 2 } };
                return s.n * 10 + s.m;
            }
            """, 15),
        ("union_variant_const_declaration", """
            const U = union(enum) { a: u32, b };
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                const r = switch (u) { .a => @as(u8, 1), .b => @as(u8, 2) };
                return r;
            }
            """, 1),
        ("union_variant_capture_arm", """
            const U = union(enum) { a: u32, b, c: u8 };
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                return switch (u) { .a => |v| @intCast(v), .b, .c => 2 };
            }
            """, 4),
        ("union_variant_nested", """
            const U = union(enum) { a: u32, b };
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                var v: U = .b;
                _ = &v;
                return switch (u) {
                    .a => switch (v) { .a => 1, .b => 2 },
                    .b => 3,
                };
            }
            """, 2),
        ("union_variant_operand", """
            const U = union(enum) { a: u32, b };
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                return 10 + switch (u) { .a => @as(u8, 1), .b => 2 };
            }
            """, 11),
        ("union_variant_return_arm", """
            const U = union(enum) { a: u32, b };
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                const r: u8 = switch (u) { .a => return 8, .b => 2 };
                return r;
            }
            """, 8),
        ("union_variant_field_index_and_call_subjects", """
            const U = union(enum) { a: u32, b };
            const S = struct { u: U };
            fn make(k: bool) U { return if (k) .{ .a = 1 } else .b; }
            fn n(p: *const S) u8 { return switch (p.u) { .a => 1, .b => 2 }; }
            pub fn main() u8 {
                const s = S{ .u = .b };
                var l = [_]U{ .{ .a = 1 }, .b };
                var i: usize = 1;
                _ = .{ &l, &i };
                return n(&s) * 100 + switch (l[i]) { .a => @as(u8, 1), .b => 2 } * 10 + switch (make(true)) { .a => @as(u8, 1), .b => 2 };
            }
            """, 221),
        ("union_variant_slice_result", """
            const U = union(enum) { a: u32, b };
            fn name(u: U) []const u8 {
                return switch (u) { .a => "a", .b => "bcd" };
            }
            pub fn main() u8 {
                return @intCast(name(.{ .a = 1 }).len * 10 + name(.b).len);
            }
            """, 13),
        ("union_variant_union_result", """
            const U = union(enum) { a: u32, b };
            fn next(u: U) U {
                return switch (u) { .a => .b, .b => .{ .a = 3 } };
            }
            pub fn main() u8 {
                const u = next(next(.{ .a = 1 }));
                switch (u) {
                    .a => |v| return @intCast(v),
                    .b => return 9,
                }
            }
            """, 3),
        ("union_variant_unreachable_arm", """
            const U = union(enum) { a: u32, b };
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                return switch (u) { .a => 1, .b => unreachable };
            }
            """, 1),
        ("union_variant_while_condition", """
            const U = union(enum) { a: u32, b };
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                var n: u8 = 0;
                while (switch (u) { .a => true, .b => false }) {
                    n += 1;
                    if (n == 3) u = .b;
                }
                return n;
            }
            """, 3),
        ("union_variant_argument_pointer_else_and_one_call", """
            const U = union(enum) { a: u32, b, c: u8 };
            var calls: u8 = 0;
            fn make() U { calls += 1; return .{ .c = 2 }; }
            fn some(x: u8) ?u8 { return x; }
            fn twice(x: u8) u8 { return x * 2; }
            fn through(p: *const U) u8 { return switch (p.*) { .a => 1, .b, .c => 2 }; }
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                const d: u8 = switch (u) { .a => 3, else => 4 };
                const e = twice(switch (u) { .b, .c => 1, .a => 5 });
                const f: u8 = switch (make()) { .a => 1, .b, .c => 2 };
                const g = twice(switch (make()) { .a => 1, .b, .c => some(7) orelse return 9 });
                return d + e + through(&u) + f + g + calls * 10;
            }
            """, 50),
        ("union_variant_only_bare_variants", """
            const W = union(enum) { x, y, z };
            fn n(w: W) u8 { return switch (w) { .x => 1, .y => 2, .z => 3 }; }
            pub fn main() u8 {
                var w: W = .z;
                _ = &w;
                const p = &w;
                const a: u8 = switch (p.*) { .x, .y => 1, .z => 4 };
                return a * 10 + n(w) + n(.x) + n(.y);
            }
            """, 46),
    ];

    /// <summary><see cref="Programs"/> as theory rows.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source, p.Exit });
}
