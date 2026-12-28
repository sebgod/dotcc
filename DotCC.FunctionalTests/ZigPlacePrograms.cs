#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of which type a value has, and as what a place takes one of another type: a number beside an
/// <c>f32</c>, which is an <c>f32</c>; what an operator makes of bools, which is a <c>bool</c>. Run by
/// <see cref="ZigOptionalRunTests"/> and compared with zig by the <c>place_*</c> rows of <see cref="ZigOracleTests"/>. Each
/// checks many values, in the order they are written, and returns 200 when all are right, else the number of the first wrong
/// one.</summary>
public static class ZigPlacePrograms
{
    /// <summary>What every program checks a value with.</summary>
    private const string That = """
        var seen: u8 = 0;
        var wrong: u8 = 0;
        fn that(ok: bool) void {
            seen += 1;
            if (!ok and wrong == 0) wrong = seen;
        }
        fn verdict() u8 {
            return if (wrong == 0) 200 else wrong;
        }

        """;

    /// <summary>The programs as (name, source).</summary>
    public static readonly (string Name, string Source)[] Programs =
    [
        ("place_float_beside_a_number", That + """
            const gain = 0.7;
            const tau = 2.0 * 3.14159265358979323846;
            const wide: f64 = 0.7;
            const Limit = struct {
                const wide: f64 = 0.7;
                const plain = 0.7;
                const narrow: f32 = 0.7;
            };
            const V = struct {
                x: f32,
                o: ?f32 = null,
                fn scaled(v: V, by: f32) V {
                    return .{ .x = v.x * by * 0.1, .o = v.x / 0.3 };
                }
            };
            fn bits(x: f32) u32 {
                return @bitCast(x);
            }
            fn third(x: f32) f32 {
                return x * 0.1 + x / 0.3;
            }
            fn pick(x: f32) f32 {
                return if (x < 0.1) 0.1 else x * 0.9;
            }
            fn mix(comptime T: type, a: T, b: T) T {
                return a + (b - a) * 0.1 + 0.3;
            }
            fn times(x: f32, by: anytype) f32 {
                return x * by;
            }
            fn wide_times(x: f32, by: anytype) f64 {
                return x * by;
            }
            fn holds(x: f32) bool {
                return x == 0.1 and x * 3.3 - 0.7 == x * @as(f32, 3.3) - @as(f32, 0.7);
            }
            fn steps(n: u8) f32 {
                var s: f32 = 0;
                var i: u8 = 0;
                while (i < n) : (i += 1) s += 0.1;
                return s;
            }
            const Mode = enum { slow, fast };
            const mode: Mode = .fast;
            const config = .{ .scale = 0.7, .steps = 3 };
            pub fn main() u8 {
                var k: u8 = 1;
                var x: f32 = 3.3;
                var d: f64 = 9007199254740992;
                var q: f128 = 0.1;
                _ = .{ &k, &x, &d, &q };
                const tenth: f32 = 0.1;
                // The constant is the `f32` nearest to it, and so is the product.
                const a: f32 = x * 0.1;
                that(bits(a) == 1051260355 and a == x * tenth and @TypeOf(x * 0.1) == f32);
                that(bits(x * -0.1) == 3198744003);
                that(bits(third(x)) == 1094010797);
                that(pick(x) == x * @as(f32, 0.9) and pick(0.05) == tenth);
                that(mix(f32, 1.1, 2.2) == @as(f32, 1.1) + (@as(f32, 2.2) - @as(f32, 1.1)) * tenth + @as(f32, 0.3));
                that(mix(f64, 1.1, 2.2) == @as(f64, 1.1) + (@as(f64, 2.2) - @as(f64, 1.1)) * @as(f64, 0.1) + @as(f64, 0.3));
                const v = (V{ .x = x }).scaled(1.1);
                that(v.x == x * @as(f32, 1.1) * tenth and v.o.? == x / @as(f32, 0.3));
                const e = [2]f32{ x * 0.1, 0.1 * x };
                that(e[0] == a and e[1] == a);
                var s: f32 = 0;
                for (e) |n| s += n * 0.7;
                that(s == a * @as(f32, 0.7) + a * @as(f32, 0.7));
                s = if (k == 1) x * 0.1 else 0.7;
                that(s == a);
                s = switch (k) {
                    2 => x,
                    else => x * tau,
                };
                that(s == x * @as(f32, tau));
                const o: ?f32 = if (k == 2) x else null;
                that((o orelse x * 0.1) == a);
                const n = if (k == 2) x else -0.7;
                that(@TypeOf(n) == f32 and n == @as(f32, -0.7));
                // So is one that is compared, by itself or under its name.
                x = 12.34;
                that(x == 12.34 and 12.34 == x and !(x != 12.34) and !(x < 12.34) and x <= 12.34);
                x = 0.7;
                that(x == gain and x == Limit.plain and x == Limit.narrow and x >= 0.7 and !(x > 0.7));
                // Or one that hides in a part of a constant, was settled by the compiler, or is given to an `anytype`.
                const local = .{ 0.7, 3 };
                const computed = comptime 0.1 * 7.0;
                const settled = switch (mode) {
                    .slow => 0.1,
                    .fast => 0.7,
                };
                x = 3.3;
                const want = x * @as(f32, 0.7);
                that(x * config.scale == want and x * local[0] == want and x * computed == want and x * settled == want);
                that(times(x, 0.7) == want and times(x, gain) == want and times(x, -0.1) == x * -tenth and wide_times(x, 0.7) == want);
                that(wide_times(x, wide) == @as(f64, x) * 0.7);
                x = 0.7;
                // The compiler computes the same.
                that(holds(tenth) and comptime holds(0.1));
                const known = comptime steps(10);
                that(known == steps(k * 10) and bits(known) == 1065353217);
                // What has a type of its own keeps it.
                that(x != wide and x != Limit.wide and x != @as(f64, 0.7) and @TypeOf(x * wide) == f64);
                that(x * Limit.wide == @as(f64, x) * 0.7);
                that(@min(x, 0.9) == x and @max(x, gain) == x and @max(-0.1, x * 0.1) == x * tenth);
                that(@min(d, 0.5) == 0.5 and @max(d, 1) == d);
                that(@divTrunc(x, 0.2) == 3 and @divFloor(-x, 0.2) == -4 and @divTrunc(-d, 2) == -4503599627370496);
                // An integer beside a float is one too, however large.
                that(d == 1 << 53 and d + 1 == 1 << 53 and x < 1 << 40 and d < 1 << 60);
                that(q == 0.1 and q != @as(f64, 0.1) and q * 3 > (0.1 + 0.1));
                return verdict();
            }
            """),
        ("place_bool_of_an_operator", That + """
            fn is(x: anytype) bool {
                return @TypeOf(x) == bool and x;
            }
            fn same(x: anytype) @TypeOf(x) {
                return x;
            }
            fn all(k: u8) bool {
                return (k == 1) & (k < 3) | (k == 5);
            }
            fn first(t: anytype) u8 {
                return if (@TypeOf(t[0]) == bool and t[0]) t[1] else 0;
            }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                const a = k == 1;
                that(is(a) and is(k == 1) and is(!(k == 2)) and is(k == 1 and k < 3) and is((k < 5)) and same(k == 1));
                that(is(a & (k < 3)) and is(a | (k == 9)) and is(a ^ (k == 2)) and is(~(k == 2)));
                const b: bool = a & (k < 3);
                const c: bool = a ^ (k == 1);
                const d: ?bool = a | c;
                that(b and !c and d.? and all(k) and !all(4));
                var e = k == 1;
                e &= k < 3;
                e ^= k == 9;
                e |= k == 7;
                that(e and @TypeOf(e) == bool and @TypeOf(!e) == bool and @TypeOf(~e) == bool);
                const t = .{ k == 1, k + 4 };
                that(@TypeOf(t[0]) == bool and t[0] and first(t) == 5 and first(.{ k < 3, k }) == 1);
                that(is(if (k == 1) k == 1 else k == 2) and is(switch (k) {
                    1 => k < 3,
                    else => false,
                }));
                that(@intFromBool((k == 1) & (k < 3)) == 1 and @intFromBool(a) + @as(u8, @intFromBool(k == 2)) == 1);
                if ((k == 1) & (k < 3)) that(true) else that(false);
                return verdict();
            }
            """),
    ];

    /// <summary><see cref="Programs"/> as theory rows of name and source.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source });
}
