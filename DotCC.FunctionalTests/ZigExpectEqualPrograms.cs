#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of when two values are the same to <c>std.testing.expectEqual</c> and
/// <c>std.testing.expectEqualSlices</c> (GH #562): they meet at a type, and what has parts is compared by its parts. Run by
/// <see cref="ZigOptionalRunTests"/> and compared with zig by the <c>same_*</c> rows of <see cref="ZigOracleTests"/>. Each
/// returns 200 when all of its checks hold, else the number of the first that does not.</summary>
public static class ZigExpectEqualPrograms
{
    private const string Lead = "const std = @import(\"std\");\n" + ZigPlacePrograms.That + """
        fn same(result: anyerror!void) bool {
            result catch return false;
            return true;
        }

        """;

    /// <summary>The programs as (name, source).</summary>
    public static readonly (string Name, string Source)[] Programs =
    [
        // A literal, a `null`, a value of an optional and an error take the type of the other.
        ("same_at_the_type_they_meet_at", Lead + """
            const Kind = enum { small, big };
            const Choice = union(Kind) { small: u8, big: u16 };
            fn half(n: u8) error{Odd}!u8 {
                return if (n % 2 == 1) error.Odd else n / 2;
            }
            fn maybe(n: u8) ?u8 {
                return if (n > 5) null else n;
            }
            pub fn main() u8 {
                var k: u32 = 5;
                var n: u8 = 4;
                var kind: Kind = .big;
                var x: f32 = 0.1;
                _ = .{ &k, &n, &kind, &x };
                that(same(std.testing.expectEqual(5, k)) and !same(std.testing.expectEqual(6, k)) and same(std.testing.expectEqual(k, 5)));
                that(same(std.testing.expectEqual(true, k == 5)) and !same(std.testing.expectEqual(false, k == 5))
                    and same(std.testing.expectEqual(k == 5, n == 4)));
                that(same(std.testing.expectEqual(@as(u8, 5), k)) and same(std.testing.expectEqual(k, @as(u16, 5))));
                that(same(std.testing.expectEqual(.big, kind)) and !same(std.testing.expectEqual(.small, kind))
                    and same(std.testing.expectEqual(kind, Kind.big)));
                that(same(std.testing.expectEqual(null, maybe(9))) and !same(std.testing.expectEqual(null, maybe(4)))
                    and same(std.testing.expectEqual(4, maybe(4))));
                that(same(std.testing.expectEqual(maybe(n), n)) and !same(std.testing.expectEqual(maybe(7), n))
                    and same(std.testing.expectEqual(maybe(7), maybe(8))));
                that(same(std.testing.expectEqual(2, half(n))) and same(std.testing.expectEqual(error.Odd, half(3)))
                    and !same(std.testing.expectEqual(2, half(3))));
                that(same(std.testing.expectEqual(half(n), half(4))) and !same(std.testing.expectEqual(half(n), half(3))));
                that(same(std.testing.expectEqual(0.1, x)) and !same(std.testing.expectEqual(0.2, x)));
                const nan = x / 0 * 0;
                that(!same(std.testing.expectEqual(nan, nan)) and same(std.testing.expectEqual(-0.0, x * 0)));
                that(same(std.testing.expectEqual(Choice{ .big = 7 }, Choice{ .big = 7 }))
                    and !same(std.testing.expectEqual(Choice{ .big = 7 }, Choice{ .small = 7 })));
                that(same(std.testing.expectEqual(u32, @TypeOf(k))) and !same(std.testing.expectEqual(u8, @TypeOf(k))));
                that(same(std.testing.expectEqual({}, {})) and same(std.testing.expectEqual(null, null)));
                return verdict();
            }
            """),
        ("same_by_its_parts", Lead + """
            const Point = struct { x: i32, y: i32 = 2 };
            const Shape = union(enum) { dot: Point, line: [2]Point, none, name: []const u8 };
            const Item = struct {
                at: Point,
                codes: [3]u8,
                next: ?Point = null,
                on: bool = true,
                shape: Shape = .none,
                weight: f32 = 1.5,
                text: []const u8 = words,
            };
            const Flags = packed struct { a: bool, b: u3, c: u4 };
            const words = "words";
            fn item(k: u8) Item {
                return .{ .at = .{ .x = k }, .codes = .{ 1, k, 3 } };
            }
            fn codes(k: u8) [3]u8 {
                return .{ 1, k, 3 };
            }
            fn found(k: u8) ?Item {
                return if (k > 5) null else item(k);
            }
            fn tried(k: u8) error{Large}!Item {
                return if (k > 5) error.Large else item(k);
            }
            fn listed(k: u8) ?[3]u8 {
                return if (k > 5) null else codes(k);
            }
            fn changed(comptime field: []const u8, value: anytype) Item {
                var i = item(1);
                @field(i, field) = value;
                return i;
            }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                that(same(std.testing.expectEqual(Point{ .x = 1 }, Point{ .x = k, .y = 2 }))
                    and !same(std.testing.expectEqual(Point{ .x = 1, .y = 3 }, Point{ .x = k })));
                that(same(std.testing.expectEqual(codes(1), codes(k))) and !same(std.testing.expectEqual(codes(2), codes(k)))
                    and same(std.testing.expectEqual([3]u8{ 1, 1, 3 }, codes(k))));
                that(same(std.testing.expectEqual(item(1), item(k))) and !same(std.testing.expectEqual(item(2), item(k))));
                that(!same(std.testing.expectEqual(item(1), changed("codes", codes(9))))
                    and !same(std.testing.expectEqual(item(1), changed("next", @as(?Point, .{ .x = 1 })))));
                that(!same(std.testing.expectEqual(item(1), changed("on", false)))
                    and !same(std.testing.expectEqual(item(1), changed("weight", @as(f32, 2)))));
                that(!same(std.testing.expectEqual(item(1), changed("shape", Shape{ .dot = .{ .x = 1 } }))));
                that(same(std.testing.expectEqual(changed("shape", Shape{ .line = .{ .{ .x = 1 }, .{ .x = 2 } } }), changed("shape", Shape{ .line = .{ .{ .x = 1 }, .{ .x = 2 } } }))));
                that(!same(std.testing.expectEqual(changed("shape", Shape{ .line = .{ .{ .x = 1 }, .{ .x = 2 } } }), changed("shape", Shape{ .line = .{ .{ .x = 1 }, .{ .x = 3 } } }))));
                that(same(std.testing.expectEqual(Shape.none, Shape.none))
                    and !same(std.testing.expectEqual(Shape{ .name = words }, Shape{ .name = words[1..] })));
                that(same(std.testing.expectEqual(found(1), found(k))) and same(std.testing.expectEqual(found(8), found(9)))
                    and !same(std.testing.expectEqual(found(1), found(9))) and !same(std.testing.expectEqual(null, found(k))));
                that(same(std.testing.expectEqual(tried(1), tried(k))) and same(std.testing.expectEqual(tried(8), tried(9)))
                    and !same(std.testing.expectEqual(tried(1), tried(9))) and same(std.testing.expectEqual(error.Large, tried(9))));
                that(same(std.testing.expectEqual(listed(1), listed(k))) and !same(std.testing.expectEqual(listed(2), listed(k)))
                    and !same(std.testing.expectEqual(listed(9), listed(k))) and same(std.testing.expectEqual(listed(9), null)));
                that(same(std.testing.expectEqual(.{ 1, true }, .{ k, k == 1 })) and !same(std.testing.expectEqual(.{ 1, false }, .{ k, k == 1 })));
                that(same(std.testing.expectEqual(Flags{ .a = true, .b = 5, .c = 9 }, Flags{ .a = k == 1, .b = 5, .c = 9 }))
                    and !same(std.testing.expectEqual(Flags{ .a = true, .b = 5, .c = 9 }, Flags{ .a = k == 1, .b = 5, .c = 8 })));
                const grid = [2][2]u8{ .{ 1, 2 }, .{ 3, 4 } };
                var other = grid;
                that(same(std.testing.expectEqual(grid, other)));
                other[1][0] = 5;
                that(!same(std.testing.expectEqual(grid, other)));
                return verdict();
            }
            """),
        // A slice and a pointer by where they lead, and a slice by its length too. `expectEqualSlices` goes by the elements.
        ("same_place_or_same_elements", Lead + """
            const Pair = struct { a: u8, b: ?u8 };
            var store = [_]u8{ 1, 2, 1, 2 };
            fn seven() u8 {
                return 7;
            }
            fn eight() u8 {
                return 8;
            }
            pub fn main() u8 {
                var k: usize = 2;
                _ = &k;
                const all: []const u8 = &store;
                that(same(std.testing.expectEqual(all, all[0..])) and !same(std.testing.expectEqual(all[0..k], all[2..]))
                    and !same(std.testing.expectEqual(all, all[0..k])));
                that(same(std.testing.expectEqual(&store[1], &store[k - 1])) and !same(std.testing.expectEqual(&store[1], &store[k])));
                that(same(std.testing.expectEqual(&seven, &seven)) and !same(std.testing.expectEqual(&seven, &eight)));
                const texts = [_][]const u8{ all, all[2..] };
                that(same(std.testing.expectEqual(texts, texts)) and !same(std.testing.expectEqual(texts, [_][]const u8{ all, all[1..] })));
                that(same(std.testing.expectEqualSlices(u8, all[0..k], all[2..]))
                    and !same(std.testing.expectEqualSlices(u8, all[0..k], all))
                    and !same(std.testing.expectEqualSlices(u8, all[0..k], all[1..3])));
                that(same(std.testing.expectEqualSlices(bool, &.{ true, false }, &.{ k == 2, k == 3 }))
                    and !same(std.testing.expectEqualSlices(bool, &.{ true, true }, &.{ k == 2, k == 3 })));
                const nan: f32 = @as(f32, @floatFromInt(k)) / 0 * 0;
                that(!same(std.testing.expectEqualSlices(f32, &.{ 1, nan }, &.{ 1, nan }))
                    and same(std.testing.expectEqualSlices(f32, &.{ 0.0, 2 }, &.{ -0.0, 2 })));
                that(same(std.testing.expectEqualSlices(Pair, &.{ .{ .a = 1, .b = null }, .{ .a = 2, .b = 3 } }, &.{ .{ .a = 1, .b = null }, .{ .a = 2, .b = 3 } })));
                that(!same(std.testing.expectEqualSlices(Pair, &.{ .{ .a = 1, .b = null }, .{ .a = 2, .b = 3 } }, &.{ .{ .a = 1, .b = 0 }, .{ .a = 2, .b = 3 } })));
                that(same(std.testing.expectEqualSlices([]const u8, &texts, &.{ all, all[2..] }))
                    and same(std.testing.expectEqualSlices(u8, &.{}, all[0..0])));
                return verdict();
            }
            """),
    ];

    /// <summary><see cref="Programs"/> as theory rows of name and source.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source });
}
