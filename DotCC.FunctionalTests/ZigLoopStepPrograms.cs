#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of what a <c>while</c> does on every turn: its continue expression, which is a statement of any
/// kind (GH #414), and a condition that takes statements to evaluate (GH #159). Run by <see cref="ZigOptionalRunTests"/> and compared
/// with zig by the <c>loop_*</c> rows of <see cref="ZigOracleTests"/>. Each returns 200 when all of its checks hold, else the
/// number of the first that does not. What zig refuses in a continue expression is in <c>ZigLoopStepTests</c>.</summary>
public static class ZigLoopStepPrograms
{
    private const string Lead = ZigPlacePrograms.That + """
        fn next(n: u8) ?u8 {
            return if (n < 4) n + 1 else null;
        }
        fn read(n: u8) error{No}!u8 {
            return if (n < 4) n + 1 else error.No;
        }

        """;

    /// <summary>The programs as (name, source).</summary>
    public static readonly (string Name, string Source)[] Programs =
    [
        // Ahead of every turn but the first, where a `continue` leads to, and before the condition is tested again.
        ("loop_step_of_statements", Lead + """
            fn sum_of_next(to: u8) u8 {
                var n: u8 = 0;
                var s: u8 = 0;
                while (n < to) : (s += if (next(n)) |v| v else 9) {
                    n += 1;
                    if (n == 2) continue;
                    s += 10;
                }
                return s;
            }
            fn leaves(to: u8) u8 {
                var n: u8 = 0;
                while (n < 9) : ({
                    if (n == to) break;
                }) {
                    n += 1;
                } else n = 50;
                return n;
            }
            fn returns(to: u8) u8 {
                var n: u8 = 0;
                while (n < 9) : ({
                    if (n == to) return 77;
                }) n += 1;
                return n;
            }
            fn or_returns() u8 {
                var n: u8 = 0;
                var s: u8 = 0;
                while (n < 9) : (s += next(n) orelse return s + 40) n += 1;
                return s;
            }
            fn declares() u8 {
                var n: u8 = 0;
                var s: u8 = 0;
                while (n < 4) : ({
                    const d = n * 2;
                    defer s += 1;
                    s += d;
                }) {
                    const d: u8 = 1;
                    n += d;
                }
                return s;
            }
            fn loops() u8 {
                var n: u8 = 0;
                var s: u8 = 0;
                while (n < 4) : ({
                    for (0..3) |i| {
                        if (i == 1) continue;
                        s += @intCast(i);
                    }
                    var m: u8 = 0;
                    while (m < 2) : (m += 1) s += 1;
                }) n += 1;
                return s;
            }
            fn chooses() u8 {
                var n: u8 = 0;
                var s: u8 = 0;
                while (n < 6) : (switch (n) {
                    1, 2 => s += 1,
                    3 => s += 10,
                    else => s += 100,
                }) n += 2;
                return s;
            }
            fn walks() u8 {
                var n: u8 = 0;
                var s: u8 = 0;
                while (next(n)) |v| : (s += if (next(v)) |w| w else 9) n = v;
                return s;
            }
            fn walks_or_fails() u8 {
                var n: u8 = 0;
                var s: u8 = 0;
                while (read(n)) |v| : (s += if (next(v)) |w| w else 9) {
                    n = v;
                } else |_| s += 100;
                return s;
            }
            fn from_within() u8 {
                var n: u8 = 0;
                var s: u8 = 0;
                outer: while (n < 5) : (s += if (next(n)) |w| w else 9) {
                    n += 1;
                    for (0..2) |i| if (i == 1) continue :outer;
                    s = 100;
                }
                return s;
            }
            fn nested() u8 {
                var n: u8 = 0;
                var s: u8 = 0;
                while (n < 3) : (s += if (next(n)) |w| w else 9) {
                    n += 1;
                    var m: u8 = 0;
                    while (m < 2) : (s += if (next(m)) |w| w else 3) m += 1;
                }
                return s;
            }
            fn endless() u8 {
                var n: u8 = 0;
                while (true) : (n += if (next(n)) |w| w else 1) {
                    if (n > 20) return n;
                }
            }
            pub fn main() u8 {
                that(sum_of_next(1) == 12 and sum_of_next(4) == 48);
                that(leaves(3) == 3 and leaves(20) == 50);
                that(returns(3) == 77 and returns(20) == 9);
                that(or_returns() == 49);
                that(declares() == 24);
                that(loops() == 16);
                that(chooses() == 201);
                that(walks() == 18);
                that(walks_or_fails() == 118);
                that(from_within() == 27);
                that(nested() == 24);
                that(endless() == 21);
                return verdict();
            }
            """),
        // Each turn of a loop that is a value, too. It ran once, before the loop.
        ("loop_step_of_a_value", Lead + """
            fn step(to: u8) u8 {
                var n: u8 = 0;
                var x: u8 = 0;
                return while (n < to) : (x = if (next(n)) |v| v else 9) {
                    n += 1;
                    if (n == 7) break 70;
                } else x + 1;
            }
            fn broken_off() u8 {
                var n: u8 = 0;
                const r: u8 = while (n < 9) : ({
                    if (n == 3) break 33;
                }) {
                    n += 1;
                } else 0;
                return r;
            }
            fn picked() u8 {
                var n: u8 = 0;
                const r: u8 = while (if (next(n)) |v| v < 4 else false) {
                    n += 1;
                } else n + 20;
                return r;
            }
            fn stepped() u8 {
                var n: u8 = 0;
                const r: u8 = while (if (next(n)) |v| v < 4 else false) : (n += 1) {} else n + 20;
                return r;
            }
            fn in_a_sum() u8 {
                var n: u8 = 0;
                const r: u8 = 5 + while (if (next(n)) |v| v < 4 else false) {
                    n += 1;
                    if (n == 9) break @as(u8, 1);
                } else n + 20;
                return r;
            }
            fn or_returns() u8 {
                var n: u8 = 0;
                const r: u8 = while ((next(n) orelse return 66) < 9) {
                    n += 1;
                } else n + 20;
                return r;
            }
            fn of_a_block() u8 {
                var n: u8 = 0;
                const r: u8 = while (blk: {
                    n += 1;
                    break :blk n < 4;
                }) {
                    if (n == 9) break 1;
                } else n + 20;
                return r;
            }
            fn captured() u8 {
                var n: u8 = 0;
                const r: u8 = while (if (next(n)) |v| next(v) else null) |w| {
                    n = w;
                } else n + 20;
                return r;
            }
            pub fn main() u8 {
                that(step(2) == 4 and step(5) == 10 and step(8) == 70);
                that(broken_off() == 33);
                that(picked() == 23);
                that(stepped() == 23);
                that(in_a_sum() == 28);
                that(or_returns() == 66);
                that(of_a_block() == 24);
                that(captured() == 24);
                return verdict();
            }
            """),
        // A condition that takes statements to evaluate, which dotcc refused in a loop that is a statement. A pointer that a call
        // returns is one, since `orelse` reads it twice (GH #159).
        ("loop_condition_of_statements", Lead + """
            const Node = struct { key: u8 };
            var third = Node{ .key = 3 };
            fn get(n: u8) ?*Node {
                return if (n == 0) null else &third;
            }
            fn pair(n: u8) ?[2]u8 {
                return if (n == 0) null else .{ n, 4 };
            }
            fn by_pointer() u8 {
                var other = Node{ .key = 5 };
                var i: u8 = 0;
                while (i < (get(i) orelse &other).key) : (i += 1) {}
                return i;
            }
            fn by_array() u8 {
                var i: u8 = 0;
                while (i < (pair(i) orelse [2]u8{ 9, 9 })[1]) i += 1;
                return i;
            }
            fn picked() u8 {
                var n: u8 = 0;
                while (if (next(n)) |v| v < 4 else false) n += 1;
                return n;
            }
            fn picked_or_else() u8 {
                var n: u8 = 0;
                while (if (next(n)) |v| v < 4 else false) : (n += 1) {
                    if (n == 9) break;
                } else n += 30;
                return n;
            }
            fn or_returns() u8 {
                var n: u8 = 0;
                while ((next(n) orelse return 66) < 9) n += 1;
                return n;
            }
            fn captured() u8 {
                var n: u8 = 0;
                var s: u8 = 0;
                while (if (next(n)) |v| next(v) else null) |w| : (s += w) n = w;
                return s;
            }
            fn of_a_block() u8 {
                var n: u8 = 0;
                var s: u8 = 0;
                while (blk: {
                    n += 1;
                    break :blk n < 5;
                }) : (s += n) {
                    if (n == 2) continue;
                    s += 10;
                }
                return s;
            }
            pub fn main() u8 {
                that(picked() == 3);
                that(picked_or_else() == 33);
                that(or_returns() == 66);
                that(captured() == 6);
                that(of_a_block() == 40);
                that(by_pointer() == 3 and by_array() == 4);
                return verdict();
            }
            """),
    ];

    /// <summary><see cref="Programs"/> as theory rows of name and source.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source });
}
