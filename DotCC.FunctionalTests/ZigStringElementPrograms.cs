#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of GH #434, an element of a string that is known at compile time (<c>"abc"[2]</c>,
/// <c>("ab" ++ "c")[2]</c>): run by <see cref="ZigOptionalRunTests"/> and compared with zig by the
/// <c>element_*</c> rows of <see cref="ZigOracleTests"/>. An element is a <c>u8</c> wherever a <c>u8</c> goes.</summary>
public static class ZigStringElementPrograms
{
    /// <summary>The programs as (name, source, exit code, what it prints).</summary>
    public static readonly (string Name, string Source, int Exit, string Output)[] Programs =
    [
        ("element_length_printed", """
            const std = @import("std");
            pub fn main() void { std.debug.print("{d}\n", .{("ab" ++ "c").len}); }
            """, 0, "3"),
        ("element_of_a_concatenation", """
            pub fn main() u8 { const e = ("ab" ++ "c")[2]; return e; }
            """, 99, ""),
        ("element_after_a_slice", """
            pub fn main() u8 { const s = ("ab" ++ "cd")[1..]; return @intCast(s.len * 10 + (s[0] - 'a')); }
            """, 31, ""),
        ("element_length_as_an_array_size", """
            const n = ("ab" ++ "c").len;
            pub fn main() u8 { const a: [n]u8 = @splat(2); return @intCast(a.len * 10 + a[0]); }
            """, 32, ""),
        ("element_size_of_the_array", """
            pub fn main() u8 { return @intCast(@sizeOf(@TypeOf(("ab" ++ "c").*)) * 10 + ("x" ++ "").len); }
            """, 41, ""),
        ("element_in_a_for", """
            pub fn main() u8 { var n: u8 = 0; for ("ab" ++ "c") |c| { n += c - 'a' + 1; } return n; }
            """, 6, ""),
        ("element_of_an_array_concatenation", """
            pub fn main() u8 { return @intCast(([_]u8{ 1, 2 } ++ [_]u8{3}).len * 10 + ([_]u8{ 1, 2 } ++ [_]u8{3})[2]); }
            """, 33, ""),
        ("element_at_the_terminator", """
            pub fn main() u8 { return ("ab" ++ "c")[3]; }
            """, 0, ""),
        ("element_of_a_literal_and_of_names", """
            const file_level = "xyz";
            pub fn main() u8 {
                const q = "abc";
                const a = "abc"[2];
                const b = q[2];
                const c = file_level[1];
                var i: usize = 1;
                _ = &i;
                const d = "abc"[i];
                const e = q[i];
                const f = file_level[i];
                var v = "abc";
                v = "xyz";
                const g = v[0];
                if (a != 'c' or b != 'c' or c != 'y') return 1;
                if (d != 'b' or e != 'b' or f != 'y' or g != 'x') return 2;
                return 200;
            }
            """, 200, ""),
        ("element_wherever_a_u8_goes", """
            const std = @import("std");
            const S = struct { a: u8, b: u8 };
            fn opt(x: u8) ?u8 { return x; }
            fn any(x: anytype) u8 { return x; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                const t: u8 = 7;
                const picked = if (k == 1) ("ab" ++ "c")[0] else t;
                const other = if (k == 2) t else ("ab" ++ "c")[1];
                var n: i32 = 1;
                n += ("ab" ++ "c")[2];
                const m: i32 = n + "abc"[0];
                const o: ?u8 = ("ab" ++ "c")[0];
                const s = S{ .a = "abc"[1], .b = ("ab" ++ "c")[2] };
                const tup = .{ "abc"[0], ("ab" ++ "c")[1] };
                if (picked != 'a' or other != 'b') return 1;
                if (n != 100 or m != 197) return 2;
                if (o.? != 'a' or opt("abc"[2]).? != 'c') return 3;
                if (s.a != 'b' or s.b != 'c') return 4;
                if (tup[0] != 'a' or tup[1] != 'b') return 5;
                if (any(("ab" ++ "c")[2]) != 'c' or any("abc"[0]) != 'a') return 6;
                return 200;
            }
            """, 200, ""),
        ("element_types", """
            pub fn main() u8 {
                var i: usize = 1;
                _ = &i;
                const q = "abc";
                if (@TypeOf("abc"[i]) != u8) return 1;
                if (@TypeOf(q[i]) != u8) return 2;
                if (@TypeOf(("ab" ++ "c")[3]) != u8) return 3;
                if (@TypeOf(("ab" ++ "c")[0]) != u8) return 4;
                if (@TypeOf("abc"[2]) != u8) return 5;
                return 200;
            }
            """, 200, ""),
        ("element_printed", """
            const std = @import("std");
            pub fn main() void {
                var i: usize = 1;
                _ = &i;
                std.debug.print("{c} {d} {c} {d}\n", .{ ("ab" ++ "c")[2], ("ab" ++ "c")[2], "abc"[i], "abc"[0] });
            }
            """, 0, "c 99 b 97"),
        ("element_and_a_named_constant_as_case_labels", """
            const K: u8 = 4 * 3;
            const L: u8 = K + 3;
            const M: i8 = 0 - 5;
            fn a(x: u8) u8 { return switch (x) { K => 5, else => 6 }; }
            fn b(x: u8) u8 { return switch (x) { K...L => 1, "abc"[0] => 2, else => 3 }; }
            fn c(x: u8) u8 {
                switch (x) {
                    inline 11, 12 => |v| return v + 1,
                    inline K + 1...K + 2 => |v| return v + 2,
                    else => return 0,
                }
            }
            fn d(x: i8) u8 { return switch (x) { M => 1, M + 1...M + 2 => 2, else => 3 }; }
            pub fn main() u8 {
                if (a(12) != 5 or a(1) != 6) return 1;
                if (b(14) != 1 or b('a') != 2 or b(0) != 3) return 2;
                if (c(11) != 12 or c(12) != 13 or c(13) != 15 or c(14) != 16 or c(1) != 0) return 3;
                if (d(-5) != 1 or d(-3) != 2 or d(0) != 3) return 4;
                return 200;
            }
            """, 200, ""),
        ("element_address_returned", """
            const q = "abc";
            fn name() *const u8 { return &q[1]; }
            fn literal() *const u8 { return &"abc"[1]; }
            const S = struct { p: *const u8 };
            fn field() S { return .{ .p = &("ab" ++ "c")[1] }; }
            fn clobber(x: u8) u32 {
                var a: [64]u8 = @splat(x);
                var n: u32 = 0;
                for (&a) |*c| n += c.*;
                return n;
            }
            pub fn main() u8 {
                const a = name();
                const b = literal();
                const c = field().p;
                if (clobber(40) != 2560) return 1;
                if (a.* != 'b' or b.* != 'b' or c.* != 'b') return 2;
                return 200;
            }
            """, 200, ""),
        ("element_address_of_a_const_copy_returned", """
            const file_level = "xyz";
            const file_pointer: *const [3:0]u8 = "xyz";
            const file_slice: []const u8 = "abcdef";
            const S = struct { p: *const u8 };
            const T = struct { p: *const [3:0]u8 };
            fn inferred() *const u8 { const a = "abc".*; return &a[1]; }
            fn typed() *const u8 { const a: [3]u8 = "xyz".*; return &a[1]; }
            fn concatenated() *const u8 { const a = ("ab" ++ "c").*; return &a[1]; }
            fn field() S { const a = "abc".*; return .{ .p = &a[1] }; }
            fn named() *const u8 { const q = "abc"; const a = q.*; return &a[1]; }
            fn fileLevel() *const u8 { const a = file_level.*; return &a[1]; }
            fn copied() *const u8 { const a = "abc".*; const b = a; return &b[1]; }
            fn whole() *const [3:0]u8 { const a = "abc".*; return &a; }
            fn slice() []const u8 { const a = "abc".*; return a[0..]; }
            fn terminated() [:0]const u8 { const a = "abc".*; return a[1..]; }
            fn ofAPointer() *const u8 { const s: *const [3:0]u8 = "abc"; const a = s.*; return &a[1]; }
            fn ofAFilePointer() *const u8 { const a = file_pointer.*; return &a[1]; }
            fn ofASlice() *const u8 { const a = "abcdef"[1..4].*; return &a[1]; }
            fn ofANamedSlice() *const u8 { const s: []const u8 = "abcdef"; const a = s[1..4].*; return &a[1]; }
            fn ofAFileSlice() *const u8 { const a = file_slice[1..4].*; return &a[1]; }
            fn ofComptime() *const u8 { const a = comptime "abc".*; return &a[1]; }
            fn sliceOfComptime() []const u8 { const a = comptime "abc".*; return a[0..]; }
            fn sliceOfAWindow() []const u8 { const a = "abcdef"[1..4].*; return &a; }
            fn ofAComptimeBlock() *const u8 { const a = comptime blk: { break :blk "abc".*; }; return &a[1]; }
            fn ofABlock() *const u8 { const a = blk: { break :blk "abc".*; }; return &a[1]; }
            fn ofABlocksPointer() *const u8 { const q = blk: { break :blk "abc"; }; const a = q.*; return &a[1]; }
            fn ofAField() *const u8 { const x = T{ .p = "abc" }; const a = x.p.*; return &a[1]; }
            fn ofNumbers() *const u8 { const p: *const [3]u8 = &.{ 7, 8, 9 }; const a = p.*; return &a[1]; }
            fn clobber(x: u8) u32 {
                var a: [64]u8 = @splat(x);
                var n: u32 = 0;
                for (&a) |*c| n += c.*;
                return n;
            }
            pub fn main() u8 {
                const a = inferred();
                const b = typed();
                const c = concatenated();
                const d = field().p;
                const e = named();
                const f = fileLevel();
                const g = copied();
                const h = whole();
                const i = slice();
                const j = terminated();
                const l = sliceOfComptime();
                const m = sliceOfAWindow();
                const copies = [_]*const u8{
                    ofAPointer(), ofAFilePointer(), ofASlice(), ofANamedSlice(), ofAFileSlice(),
                    ofComptime(), ofAComptimeBlock(), ofABlock(), ofABlocksPointer(), ofAField(), ofNumbers(),
                };
                if (clobber(40) != 2560) return 1;
                if (a.* != 'b' or b.* != 'y' or c.* != 'b' or d.* != 'b') return 2;
                if (e.* != 'b' or f.* != 'y' or g.* != 'b') return 3;
                if (h[0] != 'a' or h[2] != 'c' or h[3] != 0) return 4;
                if (i.len != 3 or i[0] != 'a' or i[2] != 'c') return 5;
                if (j.len != 2 or j[0] != 'b' or j[2] != 0) return 6;
                if (l.len != 3 or l[2] != 'c' or m.len != 3 or m[2] != 'd') return 8;
                for (copies, "bycccbbbbb\x08", 10..) |copy, expected, k| {
                    if (copy.* != expected) return @intCast(k);
                }
                const local = "abc".*;
                var changed = local;
                changed[1] = 'q';
                const all = local[0..];
                if (&local[0] != &all[0] or local[1] != 'b' or changed[1] != 'q') return 7;
                return 200;
            }
            """, 200, ""),
        ("element_of_a_copy_of_what_can_change", """
            fn ofAParameter(p: *const [3:0]u8) u8 { const a = p.*; const e = &a[1]; return e.*; }
            fn ofAVariable() u8 {
                var v = "abc".*;
                const p = &v;
                const a = p.*;
                v[1] = 'q';
                const e = &a[1];
                return e.*;
            }
            fn ofAComptimeVariable() u8 {
                comptime var v = [_]u8{ 1, 2, 3 };
                const a = v;
                v[1] = 9;
                const e = &a[1];
                return e.*;
            }
            pub fn main() u8 {
                if (ofAParameter("abc") != 'b' or ofAParameter("xyz") != 'y') return 1;
                if (ofAVariable() != 'b') return 2;
                if (ofAComptimeVariable() != 2) return 3;
                return 200;
            }
            """, 200, ""),
        ("element_address_of_a_copy_of_numbers_bools_and_enums", """
            const E = enum(u8) { a, b, c };
            const wide = [_]u64{ 5, 18446744073709551615 };
            const signed = [_]i16{ 7, -300 };
            const flags = [_]bool{ false, true };
            const members = [_]E{ .a, .c };
            fn ofWide() *const u64 { const p: *const [2]u64 = &wide; const a = p.*; return &a[1]; }
            fn ofSigned() *const i16 { const p: *const [2]i16 = &signed; const a = p.*; return &a[1]; }
            fn ofFlags() *const bool { const p: *const [2]bool = &flags; const a = p.*; return &a[1]; }
            fn ofMembers() *const E { const p: *const [2]E = &members; const a = p.*; return &a[1]; }
            fn clobber(x: u8) u32 {
                var a: [64]u8 = @splat(x);
                var n: u32 = 0;
                for (&a) |*c| n += c.*;
                return n;
            }
            pub fn main() u8 {
                const a = ofWide();
                const b = ofSigned();
                const c = ofFlags();
                const d = ofMembers();
                if (clobber(40) != 2560) return 1;
                if (a.* != 18446744073709551615) return 2;
                if (b.* != -300) return 3;
                if (!c.*) return 4;
                if (d.* != .c) return 5;
                return 200;
            }
            """, 200, ""),
        ("element_of_a_copy_of_pointers", """
            const tbl = [_]u8{ 5, 6 };
            const ps = [_]*const u8{ &tbl[0], &tbl[1] };
            pub fn main() u8 {
                const p: *const [2]*const u8 = &ps;
                const a = p.*;
                var n: u8 = 0;
                for (a[0..]) |v| n +%= v.*;
                if (a[0..][1] != &tbl[1]) return 1;
                return n;
            }
            """, 11, ""),
        ("element_of_a_copy_of_error_unions", """
            const E = error{ Bad, Worse };
            pub fn main() u8 {
                const x = [_]E!u8{ 1, 2 };
                const a = x;
                var n: u8 = 0;
                for (a[0..]) |v| n += v catch 100;
                return n;
            }
            """, 3, ""),
        ("element_null_in_a_comptime_array", """
            const S = struct { a: ?u8, b: ?u8 };
            const file_level: [2]?u8 = blk: {
                var t: [2]?u8 = undefined;
                t[0] = null;
                t[1] = 6;
                break :blk t;
            };
            fn s() S { return .{ .a = null, .b = 7 }; }
            pub fn main() u8 {
                var i: usize = 1;
                _ = &i;
                const c = comptime s();
                if (file_level[i - 1] != null) return 1;
                if (c.a != null) return 2;
                return file_level[i].? * 10 + c.b.?;
            }
            """, 67, ""),
        ("element_address_as_a_many_item_pointer", """
            const std = @import("std");
            const msg = "hello";
            pub fn main() u8 {
                const p: [*]const u8 = @ptrCast(&"abc"[1]);
                const a = "abc".*;
                const r: [*]const u8 = @ptrCast(&a[0]);
                const z: [*:0]const u8 = @ptrCast(&msg[0]);
                if (p[0] != 'b' or p[1] != 'c') return 1;
                if (r[2] != 'c') return 2;
                if (std.mem.span(z).len != 5) return 3;
                return 200;
            }
            """, 200, ""),
    ];

    /// <summary><see cref="Programs"/> as theory rows of name, source, exit code and what it prints.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source, p.Exit, p.Output });
}
