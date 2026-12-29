#nullable enable

using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>
/// Zig programs whose answers depend on the size zig gives a type (GH #484): an enum with no spelled tag type takes the
/// fewest bits that hold its tags, and the generated tag of a <c>union(enum)</c> the same. Run by
/// <see cref="ZigLayoutRunTests"/> (no zig needed) and by the zig oracle (<see cref="ZigOracleTests"/>).
/// </summary>
public static class ZigLayoutPrograms
{
    /// <summary>The declaration of an enum of <paramref name="count"/> tags <c>t0</c>, <c>t1</c>, and so on.</summary>
    private static string Tags(int count) => "enum { " + string.Join(", ", Enumerable.Range(0, count).Select(i => "t" + i)) + " }";

    /// <summary>Every program as (name, source, exit, stderr).</summary>
    public static readonly (string Name, string Source, int Exit, string Output)[] Programs =
    [
        ("layout_issue_484", """
            const std = @import("std");
            const E = enum { a, b };
            const U = union(enum) { a: u8, b: void };
            pub fn main() void {
                std.debug.print("{} {} {}\n", .{ @sizeOf(E), @sizeOf(U), @sizeOf([10]E) });
            }
            """, 0, "1 2 10"),

        ("layout_table", """
            const std = @import("std");
            const E = enum { a, b };
            const One = enum { one };
            const Full =
            """ + " " + Tags(256) + ";\nconst Over = " + Tags(257) + ";\n" + """
            const A = union(enum) { a: u8, b: void };
            const B = union(enum) { a: u32, b: void };
            const C = union(enum) { a: u64, b: u8, c: void };
            const D = union(E) { a: u16, b: u8 };
            const Single = union(enum) { a: u32 };
            const Voids = union(enum) { a: void, b: void };
            const S = struct { e: E, f: E, x: u16 };

            fn row(comptime T: type) void {
                var at_compile_time: [@sizeOf(T)]u8 = undefined;
                var a: [2]T = undefined;
                _ = &at_compile_time;
                _ = &a;
                std.debug.print("{} {} {} {}\n", .{ at_compile_time.len, @sizeOf(T), @intFromPtr(&a[1]) - @intFromPtr(&a[0]), @alignOf(T) });
            }

            pub fn main() void {
                row(E);
                std.debug.print("{} {}\n", .{ @sizeOf(One), @alignOf(One) });
                row(Full);
                row(Over);
                row(A);
                row(B);
                row(C);
                row(D);
                row(Single);
                row(Voids);
                row(S);
                row([10]E);
                row(?E);
                row(anyerror!E);
            }
            """, 0, "1 1 1 1\n0 1\n1 1 1 1\n2 2 2 2\n2 2 2 1\n8 8 8 4\n16 16 16 8\n4 4 4 2\n4 4 4 4\n1 1 1 1\n4 4 4 2\n10 10 10 1\n2 2 2 1\n4 4 4 2"),

        ("layout_switch_small_tags", """
            const std = @import("std");
            const E = enum { red, green, blue };
            const U = union(enum) { a: u8, b: void, c: u32 };

            fn value(e: E) u32 {
                return switch (e) {
                    .red => 1,
                    .green => 2,
                    .blue => 3,
                };
            }

            fn payload(u: U) u32 {
                return switch (u) {
                    .a => |x| x,
                    .b => 7,
                    .c => |x| x,
                };
            }

            pub fn main() void {
                const colours = [_]E{ .blue, .red, .green };
                var sum: u32 = 0;
                for (colours) |e| {
                    switch (e) {
                        .red => sum += 100,
                        .green => sum += 200,
                        .blue => sum += 400,
                    }
                    sum += value(e);
                }
                const unions = [_]U{ .{ .a = 5 }, .b, .{ .c = 70000 } };
                var total: u32 = 0;
                for (unions) |u| {
                    switch (u) {
                        .a => total += 1,
                        .b => total += 10,
                        .c => total += 100,
                    }
                    total += payload(u);
                }
                std.debug.print("{} {}\n", .{ sum, total });
            }
            """, 0, "706 70123"),

        ("layout_tag_255_and_256", """
            const std = @import("std");
            const Full =
            """ + " " + Tags(256) + ";\nconst Over = " + Tags(257) + ";\n" + """

            pub fn main() void {
                var f: Full = .t255;
                var o: Over = .t256;
                _ = &f;
                _ = &o;
                std.debug.print("{} {}\n", .{ @intFromEnum(f), @intFromEnum(o) });
                var n: u16 = 254;
                _ = &n;
                const g: Full = @enumFromInt(n + 1);
                const p: Over = @enumFromInt(n + 2);
                std.debug.print("{} {} {} {}\n", .{ g == f, p == o, @intFromEnum(g), @intFromEnum(p) });
                std.debug.print("{s} {s}\n", .{ @tagName(Full.t255), @tagName(Over.t256) });
                switch (p) {
                    .t0 => std.debug.print("first\n", .{}),
                    .t256 => std.debug.print("last\n", .{}),
                    else => std.debug.print("other\n", .{}),
                }
            }
            """, 0, "255 256\ntrue true 255 256\nt255 t256\nlast"),

        ("layout_enum_places_and_equality", """
            const std = @import("std");
            const E = enum { north, east, south, west };
            const Cell = struct { dir: E, seen: bool };

            fn name(dir: E) []const u8 {
                return switch (dir) {
                    .north => @tagName(E.north),
                    .east => @tagName(E.east),
                    .south => @tagName(E.south),
                    .west => @tagName(E.west),
                };
            }

            fn turn(dir: *E) void {
                dir.* = @enumFromInt((@intFromEnum(dir.*) + @as(u8, 1)) % 4);
            }

            fn hash(dirs: []const E) u32 {
                var h: u32 = 17;
                for (dirs) |d| h = h *% 31 +% @intFromEnum(d);
                return h;
            }

            pub fn main() void {
                var dirs = [_]E{ .north, .east, .south, .west };
                for (&dirs) |*d| turn(d);
                for (dirs) |d| std.debug.print("{s} ", .{name(d)});
                std.debug.print("\n", .{});
                var cells = [_]Cell{ .{ .dir = .west, .seen = false }, .{ .dir = .south, .seen = true } };
                turn(&cells[0].dir);
                std.debug.print("{s} {s} {}\n", .{ name(cells[0].dir), name(cells[1].dir), cells[1].seen });
                const same = [_]E{ .east, .south, .west, .north };
                std.debug.print("{} {} {}\n", .{ dirs[0] == same[0], dirs[1] != same[1], hash(&dirs) == hash(&same) });
            }
            """, 0, "east south west north \nnorth south true\ntrue false true"),
    ];
}
