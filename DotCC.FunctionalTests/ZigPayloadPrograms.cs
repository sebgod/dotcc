#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of what an optional or a union holds: what is read out of one is a value, an array too. Run by <see cref="ZigOptionalRunTests"/> and compared with zig by the
/// <c>payload_*</c> rows of <see cref="ZigOracleTests"/>. Each checks many values, in the order they are written, and returns
/// 200 when all are right, else the number of the first wrong one.</summary>
public static class ZigPayloadPrograms
{
    /// <summary>The programs as (name, source).</summary>
    public static readonly (string Name, string Source)[] Programs =
    [
        ("payload_array_is_a_value", ZigPlacePrograms.That + """
            const U = union(enum) { l: [3]u8, n: u8 };
            const S = struct { o: ?[3]u8 = .{ 1, 2, 3 }, n: u8 = 4 };
            var held: ?[3]u8 = .{ 1, 2, 3 };
            var short: ?[2:0]u8 = [2:0]u8{ 5, 6 };
            const fixed: ?[2][2]u8 = .{ .{ 1, 2 }, .{ 3, 4 } };
            const D = struct {
                var o: ?[2]u16 = .{ 300, 2 };
            };
            fn change(o: *?[3]u8) void {
                o.* = .{ 40, 41, 42 };
            }
            fn captured() void {
                var o: ?[3]u8 = .{ 1, 2, 3 };
                if (o) |a| {
                    o.?[2] = 90;
                    that(a[2] == 3 and o.?[2] == 90);
                    var sum: u8 = 0;
                    for (a) |x| {
                        change(&o);
                        sum += x;
                    }
                    that(sum == 6 and o.?[0] == 40);
                    const s: []const u8 = &a;
                    o = null;
                    that(s[1] == 2 and a[1] == 2);
                } else that(false);
                o = .{ 1, 2, 3 };
                const first: u8 = if (o) |a| blk: {
                    o.?[0] = 50;
                    break :blk a[0];
                } else 0;
                that(first == 1 and o.?[0] == 50);
                while (o) |a| : (o = null) {
                    o.?[1] = 51;
                    that(a[0] == 50 and a[1] == 2);
                }
                var h: S = .{};
                if (h.o) |a| {
                    h.o = .{ 7, 8, 9 };
                    that(a[0] == 1 and h.o.?[0] == 7);
                }
            }
            fn unwrapped() void {
                var o: ?[3]u8 = .{ 1, 2, 3 };
                const a = o orelse return;
                o.?[0] = 60;
                that(a[0] == 1);
                const b = o.?;
                const c = o orelse [3]u8{ 7, 8, 9 };
                change(&o);
                that(b[0] == 60 and b[1] == 2 and c[0] == 60 and c[2] == 3);
                that(o.?[0] == 40);
            }
            fn unions() void {
                var u: U = .{ .l = .{ 1, 2, 3 } };
                switch (u) {
                    .l => |a| {
                        u.l[0] = 80;
                        that(a[0] == 1 and u.l[0] == 80);
                        u = .{ .n = 5 };
                        that(a[2] == 3 and u.n == 5);
                    },
                    .n => that(false),
                }
                u = .{ .l = .{ 4, 5, 6 } };
                const p = &u;
                const v: u8 = switch (p.*) {
                    .l => |a| blk: {
                        p.l[1] = 81;
                        break :blk a[1];
                    },
                    .n => 0,
                };
                that(v == 5 and u.l[1] == 81);
            }
            fn globals() void {
                if (held) |a| {
                    held = null;
                    that(a[2] == 3);
                } else that(false);
                that(held == null and @sizeOf(@TypeOf(held)) == 4);
                change(&held);
                const k = held;
                held.?[1] = 9;
                that(k.?[1] == 41 and held.?[1] == 9 and held.?[2] == 42);
                D.o.?[1] += 1;
                that(D.o.?[0] == 300 and D.o.?[1] == 3);
                that(short.?[1] == 6 and short.?.len == 2);
                if (fixed) |r| that(r[1][1] == 4 and r[0][0] == 1) else that(false);
                held = null;
                const a = held orelse [_]u8{ 1, 2, 3 };
                that(a[1] == 2);
            }
            pub fn main() u8 {
                captured();
                unwrapped();
                unions();
                globals();
                return verdict();
            }
            """),
    ];

    /// <summary><see cref="Programs"/> as theory rows of name and source.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source });
}
