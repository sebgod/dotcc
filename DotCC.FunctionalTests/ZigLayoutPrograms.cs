#nullable enable

using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>
/// Zig programs whose answers depend on the size zig gives a type (GH #484): an enum with no spelled tag type takes the
/// fewest bits that hold its tags, and the generated tag of a <c>union(enum)</c> the same. A <c>packed struct</c> is laid
/// out as its backing integer. A field with an <c>align(N)</c> lies where N says (GH #630). Run by
/// <see cref="ZigLayoutRunTests"/> (no zig needed) and by the zig oracle (<see cref="ZigOracleTests"/>).
/// </summary>
public static class ZigLayoutPrograms
{
    /// <summary>The declaration of an enum of <paramref name="count"/> tags <c>t0</c>, <c>t1</c>, and so on.</summary>
    private static string Tags(int count) => "enum { " + string.Join(", ", Enumerable.Range(0, count).Select(i => "t" + i)) + " }";

    /// <summary>The packed structs the programs share.</summary>
    private const string PackedTypes = """
        const std = @import("std");
        const E2 = enum(u2) { a, b, c };
        const P = packed struct { a: u3, b: u7 };
        const P1 = packed struct { a: u1, b: u7 };
        const PE = packed struct { e: E2, x: u6 };
        const F = packed struct { a: u4, f: f32, b: u4 };
        const N = packed struct { x: u2, y: u2 };
        const PN = packed struct { a: u4, n: N, e: E2, b: bool, z: u7 };

        """;

    /// <summary>One field for each kind of type, by name.</summary>
    private static readonly (string Name, string Type)[] FieldKinds =
    [
        ("byte_opt", "?u8"), ("word_opt", "?u64"), ("ptr_opt", "?*u8"), ("struct_opt", "?Inner"), ("slice_opt", "?[]const u8"), ("fn_opt", "?Fn"),
        ("big_opt", "?u128"), ("bool_opt", "?bool"), ("enum_opt", "?Color"), ("union_opt", "?U"), ("byte_err", "E!u8"), ("word_err", "E!u64"),
        ("void_err", "E!void"), ("struct_err", "E!Inner"), ("opt_err", "E!?u32"), ("err", "E"), ("slice", "[]const u8"), ("slice_z", "[:0]const u8"),
        ("slice_ptr", "[]*u8"), ("color", "Color"), ("bits", "P"), ("tagged", "U"), ("raw", "Raw"), ("fn_ptr", "Fn"), ("array", "[3]u16"),
        ("rows", "[2][3]u64"), ("ptrs", "[2]*u8"), ("opts", "[2]?u64"), ("slices", "[2][]const u8"), ("flag", "bool"), ("single", "f32"), ("double", "f64"),
        ("quad", "f128"), ("big", "i128"), ("seven", "u7"), ("three_bytes", "u24"), ("nine_bytes", "u65"), ("nothing", "void"), ("allocator", "std.mem.Allocator"),
        ("size", "usize"), ("inner", "Inner"), ("many", "[*]u8"), ("many_z", "[*:0]const u8"), ("tuple", "struct { u8, u64, u8 }"), ("vector", "@Vector(4, f32)"),
        ("list", "std.ArrayList(u32)"), ("lists", "[2]std.ArrayList(Inner)"), ("holder", "struct { a: std.mem.Allocator, b: u8 }"),
    ];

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

        // The address of a field through a pointer is the pointer plus an offset that dotcc puts in (GH #682): it has to be where the
        // field of the struct is, whatever stands before it.
        ("layout_field_addresses", """
            const std = @import("std");
            const E = error{ Bad, Worse };
            const Color = enum(u8) { red, green };
            const P = packed struct { a: u3, b: u5, c: u8 };
            const U = union(enum) { a: u8, b: u64, c: void };
            const Raw = extern union { a: u8, b: u32 };
            const Inner = struct { x: u8, y: u32 };
            const Fn = *const fn (u32) u32;
            const K = struct {

            """ + string.Concat(FieldKinds.Select(f => $"    before_{f.Name}: u8,\n    {f.Name}: {f.Type},\n")) + """
                last: u8,
            };
            pub fn main() void {
                var k: K = undefined;
                const p = &k;
                var same: u32 = 0;

            """ + string.Concat(FieldKinds.Select(f => $"    if (@intFromPtr(&k.{f.Name}) == @intFromPtr(&p.{f.Name}) and @intFromPtr(&k.before_{f.Name}) == @intFromPtr(&p.before_{f.Name})) same += 1;\n")) + """
                if (@intFromPtr(&k.last) == @intFromPtr(&p.last) and @intFromPtr(&k.holder.b) == @intFromPtr(&p.holder.b)) same += 1;
                std.debug.print("{}\n", .{same});
            }
            """, 0, (FieldKinds.Length + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)),

        // An array with the size of a struct that holds an allocator had room for only a part of one.
        ("layout_sized_by_an_allocator", """
            const std = @import("std");
            const S = struct { a: std.mem.Allocator, n: u32, m: u32 };
            pub fn main() void {
                var bytes: [@sizeOf(S) + 8]u8 align(@alignOf(S)) = undefined;
                for (&bytes) |*b| b.* = 7;
                const p: *S = @ptrCast(@alignCast(&bytes));
                p.* = .{ .a = std.heap.page_allocator, .n = 1, .m = 2 };
                std.debug.print("{} {} {} {}\n", .{ p.n, p.m, bytes[@sizeOf(S)], bytes[bytes.len - 1] });
            }
            """, 0, "1 2 7 7"),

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

        ("layout_packed_issue_484", """
            const std = @import("std");
            const E = enum { a, b };
            const U = union(enum) { a: u8, b: void };
            const P = packed struct { a: u3, b: u7 };
            pub fn main() void {
                std.debug.print("{} {} {} {}\n", .{ @sizeOf(E), @sizeOf(U), @sizeOf([10]E), @alignOf(P) });
            }
            """, 0, "1 2 10 2"),

        ("layout_packed_sizes", PackedTypes + """
            const Wide = packed struct { a: u24, b: u24 };
            const Backed = packed struct(u32) { a: u8, b: u24 };
            const Short = packed struct { a: u8, b: u16 };
            const Flagged = packed struct { a: bool, b: u32 };
            const Long = packed struct { a: u64, b: u8 };
            const Nested = packed struct { p: P1, y: u8 };
            const Three = packed struct { a: u64, b: u64, c: u64 };
            const Tail = packed struct { a: u64, b: u64, c: u8 };
            const Plain = struct { x: u8, p: P };

            fn row(comptime T: type) void {
                var at_compile_time: [@sizeOf(T)]u8 = undefined;
                var a: [2]T = undefined;
                _ = &at_compile_time;
                _ = &a;
                const stride = @intFromPtr(&a[1]) - @intFromPtr(&a[0]);
                std.debug.print("{} {} {} {} {}\n", .{ at_compile_time.len, @sizeOf(T), stride, @alignOf(T), @bitSizeOf(T) });
            }

            pub fn main() void {
                row(P);
                row(P1);
                row(Wide);
                row(Backed);
                row(Short);
                row(Flagged);
                row(Long);
                row(Nested);
                row(PE);
                row(F);
                row(Three);
                row(Tail);
                row(N);
                row(PN);
                std.debug.print("{} {} {}\n", .{ @sizeOf(Plain), @alignOf(Plain), @offsetOf(PN, "z") });
            }
            """, 0, "2 2 2 2 10\n1 1 1 1 8\n8 8 8 8 48\n4 4 4 4 32\n4 4 4 4 24\n8 8 8 8 33\n16 16 16 16 72\n2 2 2 2 16\n"
                + "1 1 1 1 8\n8 8 8 8 40\n32 32 32 16 192\n32 32 32 16 136\n1 1 1 1 4\n4 4 4 4 18\n4 2 1"),

        ("layout_packed_bits", PackedTypes + """
            pub fn main() void {
                var p = P{ .a = 5, .b = 100 };
                var pe = PE{ .e = .c, .x = 9 };
                var f = F{ .a = 3, .f = 1.5, .b = 7 };
                _ = &p;
                _ = &pe;
                _ = &f;
                std.debug.print("{} {} {}\n", .{ @as(u10, @bitCast(p)), @as(u8, @bitCast(pe)), @as(u40, @bitCast(f)) });
                var v = PN{ .a = 9, .n = .{ .x = 1, .y = 2 }, .e = .c, .b = true, .z = 77 };
                std.debug.print("{}\n", .{@as(u18, @bitCast(v))});
                v.n.y = 3;
                std.debug.print("{} {} {}\n", .{ @as(u18, @bitCast(v)), v.n.x, v.n.y });
                v.n = .{ .x = 0, .y = 1 };
                v.e = .b;
                std.debug.print("{}\n", .{@as(u18, @bitCast(v))});
                var raw: u18 = 154321;
                _ = &raw;
                const w = @as(PN, @bitCast(raw));
                std.debug.print("{} {} {} {} {} {}\n", .{ w.a, w.n.x, w.n.y, @intFromEnum(w.e), @intFromBool(w.b), w.z });
                var same = w;
                _ = &same;
                std.debug.print("{} {} {}\n", .{ w == same, v == w, f.f == 1.5 });
            }
            """, 0, "805 38 498149097475\n159385\n159449 1 3\n159049\n1 1 3 2 0 75\ntrue false true"),

        ("layout_packed_signed_and_places", """
            const std = @import("std");
            const S = packed struct { a: i3, b: i7, c: i24, d: i16, e: i8 };
            const P = packed struct { a: u3, b: u7 };

            fn bump(p: *P) void {
                p.a = 6;
                p.b += 1;
            }

            pub fn main() void {
                var s = S{ .a = -4, .b = -1, .c = -70000, .d = -2, .e = -128 };
                _ = &s;
                std.debug.print("{} {} {} {} {}\n", .{ s.a, s.b, s.c, s.d, s.e });
                s.a = 3;
                s.b = -64;
                s.d += 1;
                std.debug.print("{} {} {} {} {}\n", .{ s.a, s.b, s.c, s.d, s.e });
                var many = [_]P{ .{ .a = 1, .b = 2 }, .{ .a = 3, .b = 4 } };
                bump(&many[1]);
                const one: *P = &many[0];
                one.b = 100;
                var maybe: ?P = null;
                std.debug.print("{}\n", .{maybe == null});
                maybe = many[1];
                std.debug.print("{} {} {} {}\n", .{ many[0].b, many[1].a, many[1].b, maybe.?.b });
                var i: usize = 0;
                while (i < 4) : (many[0].a += 1) i += 1;
                std.debug.print("{} {}\n", .{ many[0].a, many[1].a });
            }
            """, 0, "-4 -1 -70000 -2 -128\n3 -64 -70000 -1 -128\ntrue\n100 6 5 5\n5 6"),

        // GH #565: arithmetic on a field wider than it fills is that of its type, not C's promotion to int.
        ("layout_packed_wide_field_arithmetic", """
            const std = @import("std");
            const P = packed struct { a: u24, b: u24 };
            pub fn main() void {
                var k: u8 = 1;
                _ = &k;
                var v = P{ .a = 1, .b = 2 };
                v.a += 1;
                v.b = v.a + v.b;
                std.debug.print("{}\n", .{@as(u8, @intCast(v.b)) + k});
            }
            """, 0, "5"),

        ("layout_packed_nested_stores", """
            const std = @import("std");
            const Inner = packed struct { x: u3, y: u5 };
            const Mid = packed struct { pad: u1, in: Inner, k: u2 };
            const Outer = packed struct { pad: u3, mid: Mid, w: u16, t: u2 };
            const U = packed union { b: u8, i: Inner };
            const H = packed struct { lead: u4, u: U, tail: u4 };

            pub fn main() void {
                var all: [2]Outer = @splat(.{ .pad = 1, .mid = .{ .pad = 0, .in = .{ .x = 1, .y = 2 }, .k = 1 }, .w = 500, .t = 2 });
                var i: usize = 1;
                _ = &i;
                all[i].mid.in.y = 17;
                all[i].mid.k += 1;
                all[i].w += 1;
                const p: *Outer = &all[i];
                p.mid.in.x = 7;
                std.debug.print("{} {} {} {} {}\n", .{ p.mid.in.x, p.mid.in.y, p.mid.k, p.w, p.t });
                std.debug.print("{} {} {}\n", .{ all[0].mid.in.x, all[0].mid.in.y, p.pad });
                var h = H{ .lead = 5, .u = .{ .b = 200 }, .tail = 9 };
                h.u.b += 1;
                _ = &h;
                std.debug.print("{} {} {}\n", .{ h.lead, h.u.b, h.tail });
            }
            """, 0, "7 17 2 501 2\n1 2 1\n5 201 9"),

        // A static object's initializer is stored member by member, but not into a field that is a property.
        ("layout_packed_static_nested_values", """
            const std = @import("std");
            const N = packed struct { x: u8, y: u8 };
            const P = packed struct { a: u4, n: N, w: u4 };
            const M = packed struct { x: u2, y: u2 };
            const Q = packed struct { n: M, w: u4 };
            const I = packed struct { x: u3, y: u5 };
            const U = packed union { b: u8, i: I };
            const R = packed struct { lead: u4, u: U };
            const H = struct { p: P, q: Q, r: R, k: u8 };

            var gp: P = .{ .a = 1, .n = .{ .x = 1, .y = 2 }, .w = 3 };
            var gq = Q{ .n = .{ .x = 1, .y = 2 }, .w = 3 };
            var gr = R{ .lead = 5, .u = .{ .b = 200 } };
            var gh: H = .{ .p = .{ .a = 2, .n = .{ .x = 3, .y = 4 }, .w = 5 }, .q = .{ .n = .{ .x = 3, .y = 0 }, .w = 6 }, .r = .{ .lead = 1, .u = .{ .i = .{ .x = 2, .y = 1 } } }, .k = 7 };
            var many = [_]Q{ .{ .n = .{ .x = 1, .y = 1 }, .w = 8 }, .{ .n = .{ .x = 2, .y = 3 }, .w = 9 } };
            const cp: P = .{ .a = 4, .n = .{ .x = 5, .y = 6 }, .w = 7 };

            fn show(p: *const P) void {
                std.debug.print("{} {} {} {}\n", .{ p.a, p.n.x, p.n.y, p.w });
            }

            pub fn main() void {
                gp.a += 1;
                std.debug.print("{} {}\n", .{ gp.a, gp.n.y });
                show(&gp);
                show(&cp);
                show(&gh.p);
                std.debug.print("{} {} {}\n", .{ gq.n.x, gq.n.y, gq.w });
                std.debug.print("{} {}\n", .{ gr.lead, gr.u.b });
                std.debug.print("{} {} {} {} {} {}\n", .{ gh.q.n.x, gh.q.w, gh.r.lead, gh.r.u.i.x, gh.r.u.i.y, gh.k });
                std.debug.print("{} {} {} {}\n", .{ many[0].n.y, many[0].w, many[1].n.x, many[1].w });
            }
            """, 0, "2 2\n2 1 2 3\n4 5 6 7\n2 3 4 5\n1 2 3\n5 200\n3 6 1 2 1 7\n1 8 2 9"),
        ("layout_field_align", """
            const std = @import("std");
            /// `std.os.linux.epoll_event`, which the kernel fills in.
            const Event = extern struct { events: u32, data: u64 align(4) };
            const Less = extern struct { a: u8, b: u32 align(1), c: u16 };
            const More = extern struct { a: u8, b: u8 align(8), c: u8 };
            const word = 4;
            const Named = extern struct { a: u16, b: u16 align(word * 2), c: [3]u8 align(@alignOf(u32)) };
            const Holds = extern struct { a: u8, s: Less, m: More, e: Event };
            const Plain = struct { a: u8 align(16) = 1, b: u8 = 2 };

            fn Made(comptime n: usize) type {
                return extern struct { a: u8, b: u64 align(n) };
            }

            /// The size of `T`, its alignment, how far apart two of them lie in an array, and where its field `last` lies: by what
            /// the compiler says, and by the addresses.
            fn row(comptime T: type, comptime last: []const u8, offset: usize) void {
                var l: [2]T = undefined;
                const apart = @intFromPtr(&l[1]) - @intFromPtr(&l[0]);
                const lies = @intFromPtr(&@field(l[0], last)) - @intFromPtr(&l[0]);
                std.debug.print("{d} {d} {d}: {d} {d}\n", .{ @sizeOf(T), @alignOf(T), apart, offset, lies });
            }

            pub fn main() void {
                row(Event, "data", @offsetOf(Event, "data"));
                row(Less, "b", @offsetOf(Less, "b"));
                row(Less, "c", @offsetOf(Less, "c"));
                row(More, "b", @offsetOf(More, "b"));
                row(More, "c", @offsetOf(More, "c"));
                row(Named, "b", @offsetOf(Named, "b"));
                row(Named, "c", @offsetOf(Named, "c"));
                row(Holds, "s", @offsetOf(Holds, "s"));
                row(Holds, "m", @offsetOf(Holds, "m"));
                row(Holds, "e", @offsetOf(Holds, "e"));
                row(Made(1), "b", @offsetOf(Made(1), "b"));
                row(Made(2), "b", @offsetOf(Made(2), "b"));
                row(Made(16), "b", @offsetOf(Made(16), "b"));
                std.debug.print("{d}\n", .{@alignOf(Plain)});

                var bytes: [12]u8 = @splat(0);
                const e: *align(4) Event = @ptrCast(@alignCast(&words));
                e.* = .{ .events = 1, .data = 0x0102030405060708 };
                @memcpy(&bytes, @as(*const [12]u8, @ptrCast(&words)));
                std.debug.print("{d} {d} {d} {d}\n", .{ bytes[0], bytes[4], bytes[5], bytes[11] });

                var h: Holds = .{ .a = 1, .s = .{ .a = 2, .b = 70000, .c = 3 }, .m = .{ .a = 4, .b = 5, .c = 6 }, .e = e.* };
                h.s.b += 1;
                h.m.b *= 2;
                h.e.data += 1;
                const c = h;
                h.s.b = 0;
                std.debug.print("{d} {d} {d} {d} {d} {d}\n", .{ c.s.a, c.s.b, c.s.c, c.m.b, c.m.c, c.e.data });

                var p = [_]Plain{ .{}, .{ .a = 3 } };
                p[1].b = 4;
                std.debug.print("{d} {d} {d} {d}\n", .{ p[0].a, p[0].b, p[1].a, p[1].b });
            }
            var words: [3]u32 = @splat(0);
            """, 0, """
            12 4 12: 4 4
            8 2 8: 1 1
            8 2 8: 6 6
            16 8 16: 8 8
            16 8 16: 9 9
            16 8 16: 8 8
            16 8 16: 12 12
            48 8 48: 2 2
            48 8 48: 16 16
            48 8 48: 32 32
            9 1 9: 1 1
            10 2 10: 2 2
            32 16 32: 16 16
            16
            1 8 7 1
            2 70001 3 10 6 72623859790382857
            1 2 3 4
            """),
    ];
}
