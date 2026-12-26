#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of GH #492, a <c>switch</c> over a tagged union used as a value without a capture, and of
/// GH #497, a variant whose type is <c>void</c> (the <c>union_void_*</c> ones), each with the exit code zig gives it: run by <see cref="ZigOptionalRunTests"/> and compared with zig by the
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
        ("union_void_alias", """
            const Nothing = void;
            const U = union(enum) { a: u32, b: Nothing };
            pub fn main() u8 {
                var u: U = .b;
                _ = &u;
                switch (u) {
                    .a => return 1,
                    .b => return 9,
                }
            }
            """, 9),
        ("union_void_argument", """
            const U = union(enum) { a: u32, b: void };
            fn n(u: U) u8 {
                switch (u) {
                    .a => |v| return @intCast(v),
                    .b => return 9,
                }
            }
            pub fn main() u8 {
                return n(.b);
            }
            """, 9),
        ("union_void_as", """
            const U = union(enum) { a: u32, b: void };
            fn n(u: U) u8 {
                switch (u) {
                    .a => |v| return @intCast(v),
                    .b => return 9,
                }
            }
            pub fn main() u8 {
                return n(@as(U, .b));
            }
            """, 9),
        ("union_void_assigned", """
            const U = union(enum) { a: u32, b: void };
            fn n(u: U) u8 {
                switch (u) {
                    .a => |v| return @intCast(v),
                    .b => return 9,
                }
            }
            pub fn main() u8 {
                var u: U = .{ .a = 1 };
                u = .b;
                return n(u);
            }
            """, 9),
        ("union_void_array_element", """
            const U = union(enum) { a: u32, b: void };
            fn n(u: U) u8 {
                switch (u) {
                    .a => |v| return @intCast(v),
                    .b => return 9,
                }
            }
            pub fn main() u8 {
                const l = [_]U{ .b, .{ .a = 1 } };
                return n(l[0]) * 10 + n(l[1]);
            }
            """, 91),
        ("union_void_compared", """
            const U = union(enum) { a: u32, b: void };
            fn n(u: U) u8 {
                switch (u) {
                    .a => |v| return @intCast(v),
                    .b => return 9,
                }
            }
            pub fn main() u8 {
                var u: U = .b;
                _ = &u;
                return if (u == .b) 1 else 2;
            }
            """, 1),
        ("union_void_error_union", """
            const U = union(enum) { a: u32, b: void };
            fn n(u: U) u8 {
                switch (u) {
                    .a => |v| return @intCast(v),
                    .b => return 9,
                }
            }
            fn make(k: bool) !U {
                if (k) return error.X;
                return .b;
            }
            pub fn main() u8 {
                return n(make(false) catch return 1);
            }
            """, 9),
        ("union_void_field_default", """
            const U = union(enum) { a: u32, b: void };
            fn n(u: U) u8 {
                switch (u) {
                    .a => |v| return @intCast(v),
                    .b => return 9,
                }
            }
            const S = struct { u: U = .b, k: u8 = 1 };
            pub fn main() u8 {
                const s: S = .{};
                const t = S{ .u = .b };
                return n(s.u) * 10 + n(t.u);
            }
            """, 99),
        ("union_void_type_argument", """
            fn R(comptime T: type) type {
                return union(enum) { ok: T, err: u8 };
            }
            pub fn main() u8 {
                const r: R(void) = .ok;
                switch (r) {
                    .ok => return 3,
                    .err => |e| return e,
                }
            }
            """, 3),
        ("union_void_if_arm", """
            const U = union(enum) { a: u32, b: void };
            fn n(u: U) u8 {
                switch (u) {
                    .a => |v| return @intCast(v),
                    .b => return 9,
                }
            }
            pub fn main() u8 {
                var k = true;
                _ = &k;
                const u: U = if (k) .b else .{ .a = 1 };
                return n(u);
            }
            """, 9),
        ("union_void_optional", """
            const U = union(enum) { a: u32, b: void };
            fn n(u: U) u8 {
                switch (u) {
                    .a => |v| return @intCast(v),
                    .b => return 9,
                }
            }
            pub fn main() u8 {
                var u: ?U = .b;
                _ = &u;
                return if (u) |v| n(v) else 1;
            }
            """, 9),
        ("union_void_returned", """
            const U = union(enum) { a: u32, b: void };
            fn n(u: U) u8 {
                switch (u) {
                    .a => |v| return @intCast(v),
                    .b => return 9,
                }
            }
            fn make() U {
                return .b;
            }
            pub fn main() u8 {
                return n(make());
            }
            """, 9),
        ("union_void_read", """
            const U = union(enum) { a: u8, b: void };
            fn g(x: void) u8 { _ = x; return 9; }
            pub fn main() u8 {
                var u: U = .{ .b = {} };
                _ = &u;
                return g(u.b);
            }
            """, 9),
        ("union_void_read_of_a_bare_variant", """
            const U = union(enum) { a: u8, b };
            fn g(x: void) u8 { _ = x; return 9; }
            pub fn main() u8 {
                var u: U = .b;
                _ = &u;
                return g(u.b);
            }
            """, 9),
        ("union_void_field_type", """
            const U = union(enum) { a: u8, b: void };
            pub fn main() u8 {
                return if (@FieldType(U, "b") == void and @FieldType(U, "a") == u8) 9 else 1;
            }
            """, 9),
        ("union_void_field_type_of_a_bare_variant", """
            const U = union(enum) { a: u8, b };
            pub fn main() u8 {
                return if (@FieldType(U, "b") == void) 9 else 1;
            }
            """, 9),
        ("union_void_every_variant", """
            const U = union(enum) { a: void, b: void };
            pub fn main() u8 {
                var u: U = .{ .b = {} };
                _ = &u;
                switch (u) {
                    .a => return 1,
                    .b => return 9,
                }
            }
            """, 9),
        ("union_void_literal_compared", """
            const U = union(enum) { a: u8, b: void };
            pub fn main() u8 {
                var u: U = .{ .b = {} };
                _ = &u;
                return if (u == .b) 9 else 1;
            }
            """, 9),
        ("union_void_at_comptime", """
            const U = union(enum) { a: u8, b: void };
            fn isB(u: U) bool { return u == .b; }
            pub fn main() u8 {
                const x = comptime isB(.{ .b = {} });
                return if (x) 9 else 1;
            }
            """, 9),
        ("union_void_untagged", """
            const U = union { a: u8, b: void };
            fn g(x: void) u8 { _ = x; return 9; }
            pub fn main() u8 {
                var u: U = .{ .b = {} };
                _ = &u;
                return g(u.b);
            }
            """, 9),
        ("union_void_untagged_generic", """
            fn R(comptime T: type) type {
                return union { ok: T, err: u8 };
            }
            pub fn main() u8 {
                var r: R(void) = .{ .ok = {} };
                _ = &r;
                r = .{ .err = 9 };
                return r.err;
            }
            """, 9),
        ("union_void_value_with_an_effect", """
            const U = union(enum) { a: u8, b: void };
            var total: u8 = 0;
            fn f() void { total += 9; }
            pub fn main() u8 {
                const u: U = .{ .b = f() };
                return if (u == .b) total else 1;
            }
            """, 9),
        ("union_void_value_with_an_effect_returned_and_passed", """
            const U = union(enum) { a: u8, b: void };
            var total: u8 = 0;
            fn f() void { total += 3; }
            fn make() U { return .{ .b = f() }; }
            fn n(u: U) u8 { return if (u == .b) 0 else 1; }
            pub fn main() u8 {
                const a = n(make());
                const b = n(.{ .b = f() });
                var u: U = .{ .a = 1 };
                u = .{ .b = f() };
                return total + a + b + n(u);
            }
            """, 9),
        ("union_void_value_in_the_arm_not_taken", """
            const U = union(enum) { a: u8, b: void };
            var total: u8 = 9;
            fn f() void { total += 1; }
            pub fn main() u8 {
                var k = false;
                _ = &k;
                const u: U = if (k) .{ .b = f() } else .{ .a = 1 };
                return if (u == .a) total else 1;
            }
            """, 9),
        ("union_void_generic_value", """
            fn R(comptime T: type) type {
                return union(enum) { ok: T, err: u8 };
            }
            fn wrap(comptime T: type, v: T) R(T) { return .{ .ok = v }; }
            pub fn main() u8 {
                switch (wrap(void, {})) {
                    .ok => return 9,
                    .err => |e| return e,
                }
            }
            """, 9),
        ("union_void_read_through_a_call", """
            const U = union(enum) { a: u8, b: void };
            var total: u8 = 0;
            fn mk() U { total += 1; return .b; }
            fn g(x: void) u8 { _ = x; return 1; }
            fn drop() void { return mk().b; }
            fn at(p: *usize) usize { p.* += 1; return 0; }
            pub fn main() u8 {
                _ = mk().b;
                drop();
                const u: U = .{ .b = mk().b };
                const x = mk().b;
                _ = x;
                const n = g(mk().b);
                var l = [_]U{ .b, .b };
                var i: usize = 0;
                _ = .{ &l, &i };
                _ = l[at(&i)].b;
                return if (u == .b) total + @as(u8, @intCast(i)) * 3 + n else 1;
            }
            """, 9),
        ("union_void_read_through_a_call_of_a_bare_variant", """
            const U = union(enum) { a: u8, b };
            var total: u8 = 0;
            fn mk() U { total += 9; return .b; }
            fn drop() void { return mk().b; }
            pub fn main() u8 {
                _ = mk().b;
                const a = total;
                total = 0;
                drop();
                const b = total;
                total = 0;
                const u: U = .{ .b = mk().b };
                const c = total;
                total = 0;
                const x = mk().b;
                _ = x;
                return if (u == .b and a == 9 and b == 9 and c == 9 and total == 9) 9 else 1;
            }
            """, 9),
        ("union_void_capture", """
            const U = union(enum) { a: u8, b: void };
            fn g(x: void) u8 { _ = x; return 9; }
            pub fn main() u8 {
                var u: U = .b;
                _ = &u;
                switch (u) {
                    .a => return 1,
                    .b => |x| return g(x),
                }
            }
            """, 9),
        ("union_void_capture_of_a_bare_and_a_declared_variant", """
            const U = union(enum) { a: u8, b, c: void };
            fn g(x: void) u8 { _ = x; return 9; }
            pub fn main() u8 {
                var u: U = .c;
                _ = &u;
                switch (u) {
                    .a => return 1,
                    .b, .c => |x| return g(x),
                }
            }
            """, 9),
        ("union_void_capture_of_a_type_argument", """
            fn R(comptime T: type) type {
                return union(enum) { ok: T, err: u8 };
            }
            fn g(x: void) u8 { _ = x; return 9; }
            pub fn main() u8 {
                const r: R(void) = .ok;
                switch (r) {
                    .ok => |v| return g(v),
                    .err => |e| return e,
                }
            }
            """, 9),
        ("union_void_capture_in_a_value_switch", """
            const U = union(enum) { a: u8, b: void };
            fn g(x: void) u8 { _ = x; return 9; }
            pub fn main() u8 {
                var u: U = .b;
                _ = &u;
                const r = switch (u) { .a => |v| v, .b => |x| g(x) };
                return r;
            }
            """, 9),
        ("union_void_capture_at_comptime", """
            const U = union(enum) { a: u8, b: void };
            fn g(x: void) u8 { _ = x; return 9; }
            fn n(u: U) u8 {
                return switch (u) { .a => |v| v, .b => |x| g(x) };
            }
            pub fn main() u8 {
                return comptime n(.b);
            }
            """, 9),
        ("value_switch_else_first", """
            const U = union(enum) { a: u8, b, c: void };
            fn n(x: u8) u8 {
                return switch (x) { else => 1, 2 => 4 };
            }
            pub fn main() u8 {
                var x: u8 = 2;
                var u: U = .c;
                _ = .{ &x, &u };
                const v: u8 = switch (x) { else => 1, 2 => 2 };
                const w: u8 = switch (u) { else => 1, .c => 3 };
                return v + w + n(x);
            }
            """, 9),
        ("value_switch_else_in_the_middle_with_statements", """
            fn pick(x: u8, o: ?u8) u8 {
                const r: u8 = switch (x) { 1 => 7, else => o orelse return 1, 2...4 => 3 };
                return r;
            }
            pub fn main() u8 {
                return pick(3, null) + pick(9, 5) + pick(9, null);
            }
            """, 9),
        ("value_switch_of_void_calls", """
            const U = union(enum) { a: u8, b: void };
            var total: u8 = 0;
            fn bump() void { total += 1; }
            fn bump3() void { total += 3; }
            fn run(u: U) void { return switch (u) { .a => bump(), .b => bump3() }; }
            fn runOrFail(u: U) !void { return switch (u) { .a => bump(), .b => bump3() }; }
            fn g(x: void) u8 { _ = x; return 0; }
            pub fn main() u8 {
                var u: U = .b;
                var k: u8 = 7;
                _ = .{ &u, &k };
                _ = switch (u) { .a => bump3(), .b => bump() };
                run(u);
                runOrFail(u) catch return 1;
                const x = switch (k) { else => bump(), 1, 2 => bump3() };
                _ = x;
                const v: U = .{ .b = switch (u) { .a => bump3(), .b => bump() } };
                return if (v == .b) total + g(switch (u) { .a => bump3(), .b => {} }) else 1;
            }
            """, 9),
        ("value_switch_of_void_blocks", """
            const U = union(enum) { a: u8, b: void };
            var total: u8 = 0;
            fn bump() void { total += 1; }
            pub fn main() u8 {
                var u: U = .b;
                var k: u8 = 2;
                _ = .{ &u, &k };
                _ = switch (u) { .a => {}, .b => { total += 2; } };
                _ = switch (k) { else => {}, 2 => bump() };
                const x = switch (k) { 1 => {}, 2 => { total += 3; }, else => bump() };
                _ = x;
                const v: U = .{ .b = switch (u) { .a => bump(), .b => { total += 3; } } };
                return if (v == .b) total else 1;
            }
            """, 9),
        ("value_switch_break_in_a_prong_leaves_the_loop", """
            var total: u8 = 0;
            fn id(x: u8) u8 { return x; }
            pub fn main() u8 {
                var o: ?u8 = null;
                _ = &o;
                var i: u8 = 0;
                while (i < 9) : (i += 1) {
                    _ = switch (i) { 4 => { if (o == null) break; }, else => {} };
                    total += 1;
                }
                var j: u8 = 0;
                while (j < 9) : (j += 1) {
                    total += id(switch (j) { 5 => o orelse break, else => 1 });
                }
                return total;
            }
            """, 9),
        ("value_switch_of_void_calls_with_a_capture", """
            const U = union(enum) { a: u8, b: void };
            var total: u8 = 0;
            fn add(n: u8) void { total += n; }
            pub fn main() u8 {
                var u: U = .{ .a = 4 };
                _ = &u;
                const x = switch (u) { .a => |v| add(v), .b => add(1) }; _ = x;
                u = .b;
                const y = switch (u) { .a => |v| add(v), .b => add(5) }; _ = y;
                return total;
            }
            """, 9),
        ("union_void_value_from_a_labeled_block", """
            const U = union(enum) { a: u8, b: void };
            var total: u8 = 0;
            fn bump() void { total += 1; }
            fn g(x: void) u8 { _ = x; return 0; }
            fn drop() void { return blk: { total += 1; break :blk {}; }; }
            pub fn main() u8 {
                const u: U = .{ .b = blk: { total += 2; break :blk {}; } };
                const x = blk: { if (total == 2) break :blk bump(); total += 50; break :blk {}; };
                _ = x;
                _ = blk: { total += 1; break :blk {}; };
                const y: void = blk: { total += 1; if (total > 4) break :blk; total += 50; break :blk; };
                const n = g(blk: { total += 1; break :blk y; });
                drop();
                var s: struct { v: void, n: u8 } = .{ .v = {}, .n = 2 };
                s.v = blk: { total += 0; break :blk {}; };
                return if (u == .b) total + n + s.n else 1;
            }
            """, 9),
        ("void_value_from_a_loop_and_an_if", """
            var total: u8 = 0;
            fn bump() void { total += 3; }
            fn add(n: u8) void { total += n; }
            pub fn main() u8 {
                var i: u8 = 0;
                const x = while (i < 5) : (i += 1) { if (i == 2) break bump(); } else {};
                _ = x;
                var o: ?u8 = 4;
                _ = &o;
                const y = if (o) |v| add(v) else bump();
                _ = y;
                const z = if (i == 2) blk: { total += 2; break :blk {}; } else {};
                _ = z;
                return total;
            }
            """, 9),
        ("union_void_read_through_an_index_and_a_pointer", """
            const U = union(enum) { a: u8, b: void };
            fn one() u8 { return 1; }
            fn g(x: u8, v: void) u8 { _ = v; return x; }
            fn h(x: u8, u: U) u8 { return if (u == .b) x else 100; }
            pub fn main() u8 {
                var l = [_]U{ .b, .b };
                var i: usize = 1;
                _ = .{ &l, &i };
                const p = &l[0];
                return g(one(), l[i].b) + g(one(), p.*.b) + g(one(), p.b) + h(one(), .{ .b = l[i].b }) + h(one(), .{ .b = p.*.b }) + 4;
            }
            """, 9),
    ];

    /// <summary><see cref="Programs"/> as theory rows.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source, p.Exit });
}
