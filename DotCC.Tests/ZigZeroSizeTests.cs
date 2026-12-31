#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Pins for a type of size zero (GH #483): it takes no room in the emitted program, and the layout model's answer is the
/// one the program computes. The programs run end to end in <c>ZigZeroSizeRunTests</c>.
/// </summary>
public sealed class ZigZeroSizeTests
{
    private static string Emit(string source, string extension = ".zig")
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigzero-{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, source);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    /// <summary>The program's own part of an emit: the runtime after it has names and text of its own.</summary>
    private static string UserCode(string emitted)
    {
        var start = emitted.IndexOf("static class DotCcProgram", StringComparison.Ordinal);
        start.ShouldBeGreaterThan(-1);
        var end = emitted.IndexOf("\n// ----", start, StringComparison.Ordinal);
        return end < 0 ? emitted[start..] : emitted[start..end];
    }

    [Theory]
    [InlineData("Z", 0)]
    [InlineData("S", 1)]
    [InlineData("[3]Z", 0)]
    [InlineData("struct { a: [0]u8 }", 0)]
    [InlineData("union { z: Z }", 0)]
    [InlineData("struct { a: Z, b: [0]u8, c: void }", 0)]
    [InlineData("[4]void", 0)]
    // u0, and an enum with an inferred tag and at most one tag, with the tag of a union of one variant.
    [InlineData("u0", 0)]
    [InlineData("@Int(.unsigned, 0)", 0)]
    [InlineData("[4]u0", 0)]
    [InlineData("struct { a: u0, b: u8 }", 1)]
    [InlineData("F", 0)]
    [InlineData("G", 0)]
    [InlineData("H", 1)]
    [InlineData("U", 0)]
    [InlineData("V", 1)]
    [InlineData("P", 1)]
    // A tuple stores only its elements that have a size.
    [InlineData("struct { Z, Z }", 0)]
    [InlineData("struct { struct { Z, Z }, u8 }", 1)]
    [InlineData("struct { [0]u8, u8 }", 1)]
    public void The_layout_model_gives_zigs_size(string type, int size)
        => Emit($$"""
            const Z = struct {};
            const S = struct { e: Z, a: u8 };
            const F = enum { only };
            const G = enum {};
            const H = enum(u8) { only };
            const U = union(enum) { z: Z };
            const V = union(enum) { a: u8 };
            const P = packed struct(u8) { a: u3, z: u0, b: u5 };
            pub fn main() u8 {
                const room: [@sizeOf({{type}}) + 1]u8 = undefined;
                return room.len;
            }
            """).ShouldContain($"stackalloc byte[{size + 1}]");

    [Theory]
    [InlineData("u0")]
    [InlineData("Z")]
    [InlineData("void")]
    [InlineData("[3]Z")]
    [InlineData("F")]
    public void A_type_of_size_zero_has_no_bits(string type)
        => Emit($$"""
            const Z = struct {};
            const F = enum { only };
            pub fn main() u8 {
                const room: [@bitSizeOf({{type}}) + 1]u8 = undefined;
                return room.len;
            }
            """).ShouldContain("stackalloc byte[1]");

    [Theory]
    [InlineData("pub fn main() void { const a: i0 = 0; _ = a; }")]
    [InlineData("const A = @Int(.signed, 0);\npub fn main() void { const a: A = 0; _ = a; }")]
    public void A_signed_integer_of_no_bits_is_refused_in_zigs_words(string source)
        => Should.Throw<Exception>(() => Emit(source)).Message.ShouldContain("signed integer cannot have bit width 0");

    [Fact]
    public void A_u0_and_a_one_tag_enum_field_are_left_out_and_an_allocator_takes_Unit()
    {
        var emitted = Emit("""
            const std = @import("std");
            const F = enum { only };
            const S = struct { a: u0, f: F, b: u8 };
            pub fn main() !u8 {
                var s = S{ .a = 0, .f = .only, .b = 7 };
                _ = &s;
                const m = try std.heap.page_allocator.alloc(u0, 3);
                std.heap.page_allocator.free(m);
                return s.b;
            }
            """);
        emitted.ShouldContain("struct S\n{\n    public F f { set { } }\n    public byte b;\n}");
        emitted.ShouldContain("enum F : byte");
        emitted.ShouldContain("ZigAlloc.AllocCHeap<Unit>(");
    }

    [Fact]
    public void The_wat_target_loads_a_u0_as_zero_and_stores_no_byte()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigzero-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, """
            fn set(p: *u0) void { p.* = 0; }
            pub fn main() u8 { var x: u0 = 0; set(&x); const p = &x; return p.*; }
            """);
        try
        {
            var emitted = Compiler.EmitWat(new[] { path });
            emitted.ShouldContain("drop drop");
            emitted.ShouldContain("drop i32.const 0");
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("?Z", 1)]
    [InlineData("?void", 1)]
    [InlineData("E!void", 2)]
    [InlineData("E!Z", 2)]
    [InlineData("E!?void", 4)]
    [InlineData("struct { r: E!void, o: ?Z, b: u8 }", 4)]
    [InlineData("[2]E!void", 4)]
    public void The_layout_model_counts_only_the_flag_over_a_payload_of_size_zero(string type, int size)
        => Emit($$"""
            const Z = struct {};
            const E = error{A};
            pub fn main() u8 {
                const room: [@sizeOf({{type}}) + 1]u8 = undefined;
                return room.len;
            }
            """).ShouldContain($"stackalloc byte[{size + 1}]");

    [Fact]
    public void Optionals_and_error_unions_over_a_payload_of_size_zero_name_the_runtime_types_without_one()
    {
        var emitted = Emit("""
            const Z = struct {};
            fn a() ?Z { return null; }
            fn b() anyerror!void {}
            fn c() anyerror!Z { return .{}; }
            pub fn main() void { _ = a(); b() catch {}; _ = c() catch null; }
            """);
        emitted.ShouldContain("ZeroOptional<Z> a(");
        emitted.ShouldContain("ZeroErrUnion<Unit> b(");
        emitted.ShouldContain("ZeroErrUnion<Z> c(");
    }

    /// <summary>The value of an optional over a payload of size zero is nothing to load, but <c>.?</c> of a null one still
    /// panics, so the read stays.</summary>
    [Fact]
    public void Unwrapping_an_optional_of_size_zero_still_reads_it()
    {
        Emit("""
            fn none() ?void { return null; }
            pub fn main() void { none().?; }
            """).ShouldContain("none().Value");
        Should.Throw<InvalidOperationException>(() => default(DotCC.Libc.ZeroOptional<DotCC.Libc.Unit>).Value);
    }

    [Fact]
    public void A_field_of_size_zero_is_left_out_of_its_struct()
    {
        var emitted = Emit("""
            const Z = struct {};
            const S = struct { e: Z, a: u8, b: [0]u8, c: void };
            pub fn main() u8 { var s = S{ .e = .{}, .a = 7, .b = .{}, .c = {} }; _ = &s; return s.a; }
            """);
        emitted.ShouldContain("struct S\n{\n    public byte a;\n}");
        emitted.ShouldContain("new S { a = 7 }");
    }

    [Fact]
    public void Sizeof_of_a_type_of_size_zero_is_not_csharps_one_byte()
    {
        var emitted = Emit("""
            const Z = struct {};
            pub fn main() u8 { return @sizeOf(Z) + @sizeOf([3]Z); }
            """);
        emitted.ShouldNotContain("sizeof(Z)");
    }

    [Fact]
    public void A_read_is_the_default_and_a_store_keeps_the_values_effects()
    {
        var emitted = Emit("""
            const Z = struct {};
            const S = struct { e: Z, a: u8 };
            fn make() Z { return .{}; }
            pub fn main() u8 {
                var s = S{ .e = make(), .a = 7 };
                s.e = make();
                const got = s.e;
                _ = got;
                return s.a;
            }
            """);
        emitted.ShouldContain("public Z e { set { } }");
        emitted.ShouldContain("new S { e = make(), a = 7 }");
        emitted.ShouldContain("_ = make()");
        emitted.ShouldContain("default(Z)");
    }

    [Fact]
    public void A_void_call_that_takes_a_locals_address_captures_no_local()
    {
        var emitted = Emit("""
            const S = struct { e: void, a: u8 };
            fn bump(p: *u8) void { p.* += 1; }
            pub fn main() u8 {
                var c: u8 = 0;
                const s = S{ .e = bump(&c), .a = 7 };
                return s.a + c;
            }
            """);
        emitted.ShouldContain("(static (__a0) =>");
        emitted.ShouldNotContain("(() =>");
    }

    /// <summary>A <c>void</c> value over calls that take a local's address is taken apart (the review of GH #483): each call
    /// is a static lambda of its own, since one lambda around the whole value would capture the local (CS1686).</summary>
    [Theory]
    [InlineData("try rise(&c)", "ErrUnion.Try(rise(&c))")]
    [InlineData("if (yes) bump(&c) else {}", "? ((System.Func<nint, Unit>)(static (__a0) =>")]
    [InlineData("if (yes) (try rise(&c)) else {}", "? ErrUnion.Try(rise(&c)) : default(Unit))")]
    [InlineData("none orelse bump(&c)", "(none.HasValue ? default(Unit) : ((System.Func<nint, Unit>)(static (__a0) =>")]
    [InlineData("@memset(&buf, c)", "((System.Func<Slice<byte>, byte, Unit>)(static (__a0, __a1) => { ZigMem.Set<byte>(__a0, __a1);")]
    [InlineData("std.debug.print(\"{}\", .{c})", "((System.Func<byte, Unit>)(static (__a0) => { Libc.fprintf(Libc.stderr,")]
    public void A_void_value_over_calls_that_take_a_locals_address_captures_no_local(string value, string expected)
    {
        var emitted = Emit($$"""
            const std = @import("std");
            const S = struct { e: void, a: u8 };
            fn bump(p: *u8) void { p.* += 1; }
            fn rise(p: *u8) error{A}!void { p.* += 1; if (p.* > 100) return error.A; }
            pub fn main() !void {
                var c: u8 = 0;
                bump(&c);
                var buf = [_]u8{ 1, 2 };
                var yes = true;
                _ = &yes;
                var none: ?void = null;
                _ = &none;
                const s = S{ .e = {{value}}, .a = buf[0] };
                if (s.a == 9 or none != null or yes) return;
            }
            """);
        emitted.ShouldContain(expected);
        emitted.ShouldNotContain("(() =>");
    }

    /// <summary>A runtime helper's operand is passed at the type that the helper takes it at, since C# converts a constant
    /// to that type and a parameter of the lambda is none.</summary>
    [Theory]
    [InlineData("@memset(&i8s, -1)", "System.Func<Slice<sbyte>, sbyte, Unit>")]
    [InlineData("@memset(&i8s, fill)", "System.Func<Slice<sbyte>, sbyte, Unit>")]
    [InlineData("list.appendAssumeCapacity(-1)", "System.Func<nint, sbyte, Unit>")]
    [InlineData("list.appendNTimesAssumeCapacity(-1, 1 + 1)", "System.Func<nint, sbyte, ulong, Unit>")]
    [InlineData("list.shrinkRetainingCapacity(2 - 1)", "System.Func<nint, ulong, Unit>")]
    [InlineData("units.appendAssumeCapacity(note())", "System.Func<nint, Unit, Unit>")]
    public void A_stored_void_call_of_the_runtime_takes_each_operand_at_the_helpers_type(string value, string expected)
        => Emit($$"""
            const std = @import("std");
            const S = struct { e: void, a: i8 };
            var log: u8 = 0;
            fn note() void { log += 1; }
            pub fn main() u8 {
                var i8s: [2]i8 = undefined;
                _ = &i8s;
                const fill = 5;
                _ = fill;
                var list: std.ArrayList(i8) = .empty;
                _ = &list;
                var units: std.ArrayList(void) = .empty;
                _ = &units;
                const s = S{ .e = {{value}}, .a = 1 };
                return @intCast(s.a);
            }
            """).ShouldContain(expected);

    /// <summary>A <c>void</c> local has no C# declaration, however its value comes about: only what that does is left.</summary>
    [Theory]
    [InlineData("const y: void = f() catch {};")]
    [InlineData("var y: void = f() catch {}; _ = &y;")]
    [InlineData("const y: void = f() catch note();")]
    [InlineData("const y: void = f() catch |e| { if (e == error.A) note(); };")]
    [InlineData("const y: void = f() catch return;")]
    [InlineData("const y: void = o orelse {};")]
    [InlineData("const y: void = o orelse note();")]
    [InlineData("const y: void = if (o == null) note() else {};")]
    [InlineData("const y: void = note();")]
    [InlineData("const y = note();")]
    public void A_void_local_is_not_declared(string declaration)
    {
        var emitted = Emit($$"""
            const E = error{A};
            var log: u8 = 0;
            fn note() void { log += 1; }
            fn f() E!void { note(); if (log > 3) return error.A; }
            fn take(v: void) void { _ = v; note(); }
            pub fn main() void {
                var o: ?void = null;
                _ = &o;
                {{declaration}}
                take(y);
            }
            """);
        emitted.ShouldNotContain("void y");
        emitted.ShouldContain("take();");
    }

    /// <summary>A store to a <c>void</c> variable, which has no C# declaration, only runs the value.</summary>
    [Theory]
    [InlineData("y = note();")]
    [InlineData("y = f() catch {};")]
    [InlineData("y = f() catch note();")]
    [InlineData("y = o orelse note();")]
    [InlineData("y, _ = .{ note(), 1 };")]
    [InlineData("global = note();")]
    [InlineData("return f() catch {};")]
    [InlineData("return f() catch note();")]
    public void A_store_to_a_void_variable_only_runs_the_value(string statement)
    {
        var emitted = UserCode(Emit($$"""
            const E = error{A};
            var log: u8 = 0;
            var global: void = {};
            fn note() void { log += 1; }
            fn f() E!void { note(); if (log > 3) return error.A; }
            fn run() void {
                var o: ?void = null;
                _ = &o;
                var y: void = {};
                _ = &y;
                {{statement}}
            }
            pub fn main() void { run(); }
            """));
        emitted.ShouldContain("void run()");
        emitted.ShouldNotContain(" y = ");
        emitted.ShouldNotContain("global = ");
    }

    /// <summary>A global of type <c>void</c> gets no field, and the address of a <c>void</c> variable, which has no
    /// declaration either, is the one that <c>create(void)</c> gives.</summary>
    [Fact]
    public void A_void_global_has_no_field_and_a_void_variable_has_an_address()
    {
        var emitted = Emit("""
            var global: void = {};
            const S = struct { var nested: void = {}; };
            var log: u8 = 0;
            fn note(p: *void) void { p.* = {}; log += 1; }
            pub fn main() void {
                var local: void = {};
                note(&local);
                note(&global);
                note(&S.nested);
            }
            """);
        emitted.ShouldNotContain("static void global");
        emitted.ShouldNotContain("nested =");
        emitted.Split("note((Unit*)((void*)ulong.MaxValue));").Length.ShouldBe(4);
    }

    /// <summary>A <c>void</c> call as an item of a list of <c>void</c> runs, and the list takes a <c>Unit</c>.</summary>
    [Fact]
    public void A_void_call_is_an_item_of_a_list_of_void()
    {
        var emitted = Emit("""
            const std = @import("std");
            var log: u8 = 0;
            fn note() void { log += 1; }
            pub fn main() !void {
                const al = std.heap.page_allocator;
                var list: std.ArrayList(void) = .empty;
                try list.append(al, note());
                list.appendAssumeCapacity(note());
                list.appendAssumeCapacity({});
            }
            """);
        emitted.ShouldNotContain("AssumeCapacity(note())");
        emitted.ShouldNotContain("CHeap(), note()");
        emitted.ShouldContain("list.AppendAssumeCapacity(((System.Func<Unit>)(static () => { note(); return default; }))());");
        emitted.ShouldContain("list.AppendAssumeCapacity(default(Unit));");
    }

    /// <summary>The fallback of an optional over a type of size zero: C#'s <c>??</c> does not take one.</summary>
    [Theory]
    [InlineData("const y = p.* orelse Z{};", "((*p).HasValue ? default(Z) : ")]
    [InlineData("const y = o orelse null;", "y = o;")]
    [InlineData("const y: ?Z = f() catch null;", "y = ErrUnion.OrNull(f());")]
    [InlineData("const y: u8 = n orelse 5;", "(n.HasValue ? default(byte) : (byte)(")]
    [InlineData("const y: ?u8 = n orelse null;", "(n.HasValue ? (byte?)default(byte) : null)")]
    [InlineData("const y: ?u8 = g() catch null;", "(ErrUnion.OrNull(g()).HasValue ? (byte?)default(byte) : null)")]
    public void The_fallback_of_an_optional_of_size_zero_asks_for_its_flag(string declaration, string expected)
        => Emit($$"""
            const Z = struct {};
            fn f() error{A}!Z { return .{}; }
            fn g() error{A}!u0 { return 0; }
            pub fn main() void {
                var o: ?Z = null;
                const p = &o;
                _ = p;
                var n: ?u0 = null;
                _ = &n;
                {{declaration}}
                _ = y;
            }
            """).ShouldContain(expected);

    /// <summary>A <c>System.Func</c> has 16 parameters at most, so a call of more operands is refused where its value is
    /// stored, and runs as a statement of its own.</summary>
    [Fact]
    public void A_void_call_of_more_operands_than_a_lambda_takes_is_refused_as_a_value()
    {
        static string Program(string use) => $$"""
            const S = struct { e: void, a: u8 };
            fn many(p: *u8, a: u8, b: u8, c: u8, d: u8, e: u8, f: u8, g: u8, h: u8, i: u8, j: u8, k: u8, l: u8, m: u8, n: u8, o: u8, q: u8) void {
                p.* = a +% b +% c +% d +% e +% f +% g +% h +% i +% j +% k +% l +% m +% n +% o +% q;
            }
            pub fn main() u8 {
                var v: u8 = 0;
                {{use}}
                return s.a + v;
            }
            """;
        const string call = "many(&v, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16)";
        Should.Throw<Exception>(() => Emit(Program($"const s = S{{ .e = {call}, .a = 1 }};"))).Message.ShouldContain("make the call a statement of its own");
        Emit(Program($"{call}; const s = S{{ .e = {{}}, .a = 1 }};")).ShouldContain("many(&v,");
    }

    [Fact]
    public void An_address_is_the_offset_the_layout_gives_and_a_step_moves_no_bytes()
    {
        var emitted = Emit("""
            const Z = struct {};
            const S = struct { e: Z, a: u8, r: [3]Z };
            pub fn main() u8 {
                var s = S{ .e = .{}, .a = 7, .r = @splat(.{}) };
                const p = &s.e;
                const q = &s.r[2];
                _ = p;
                _ = q;
                return s.a;
            }
            """);
        emitted.ShouldContain("(byte*)&s + 0");
        emitted.ShouldContain("* 0)");
    }

    [Fact]
    public void A_left_out_field_that_aligns_the_next_one_is_padded_as_the_layout_has_it()
        => Emit("""
            struct A { char b; long z[0]; char c; };
            _Static_assert(sizeof(struct A) == 16, "size");
            int main(void) { struct A a; a.c = 1; return a.c; }
            """, ".c").ShouldContain("fixed byte __pad0[7];");

    [Fact]
    public void An_allocator_and_a_list_take_Unit_for_an_element_of_size_zero()
    {
        var emitted = Emit("""
            const std = @import("std");
            const Z = struct {};
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                const s = try a.alloc(Z, 3);
                const v = try a.alloc(void, 2);
                const p = try a.create(void);
                a.destroy(p);
                a.free(v);
                a.free(s);
                var list: std.ArrayList(void) = .empty;
                defer list.deinit(a);
                try list.append(a, {});
                return 0;
            }
            """);
        emitted.ShouldContain("ZigAlloc.AllocCHeap<Unit>(");
        emitted.ShouldContain("ZigAlloc.CreateCHeap<Unit>(");
        emitted.ShouldContain("ZigAlloc.DestroyCHeap<Unit>(");
        emitted.ShouldContain("ZigList<Unit>");
        emitted.ShouldNotContain("Slice<void>");
        emitted.ShouldNotContain("ZigList<void>");
        emitted.ShouldNotContain("CHeap<void>");
    }

    [Fact]
    public void An_element_of_size_zero_keeps_its_alignment()
    {
        var emitted = Emit("""
            const std = @import("std");
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                const p = try a.create([0]u64);
                a.destroy(p);
                return 0;
            }
            """);
        emitted.ShouldContain("ZigAlloc.CreateCHeap<ZigArr_ulong_0>(");
        emitted.ShouldContain("struct ZigArr_ulong_0 : IZigArrayValue, IZigZeroSize");
    }

    [Theory]
    [InlineData("void")]
    [InlineData("struct {}")]
    public void Realloc_of_a_slice_of_size_zero_is_refused(string element)
        => Should.Throw<Exception>(() => Emit($$"""
            const std = @import("std");
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                const s = try a.alloc({{element}}, 3);
                _ = try a.realloc(s, 5);
                return 0;
            }
            """)).Message.ShouldContain("cannot infer length of slice of zero-bit");

    /// <summary>A field of size zero is still read through the optional's <c>.Value</c>, so a null one panics. A pin, not a
    /// run: the emitted program runs <c>main</c> on a thread of its own, where a panic would end the test host.</summary>
    [Fact]
    public void Unwrapping_an_optional_for_a_field_of_size_zero_still_checks_for_null()
        => Emit("""
            const Z = struct {};
            const S = struct { e: Z, n: u8 };
            fn take(e: Z) void { _ = e; }
            pub fn main() void {
                var o: ?S = null;
                _ = &o;
                take(o.?.e);
            }
            """).ShouldContain("o.Value");
}
