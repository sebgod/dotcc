#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Pins for what std.bit_set needed (road-to-zig-std, task #61): <c>packed struct(u8) { … }</c> with a backing integer,
/// a type-returning function's <c>return packed struct(u16) { … }</c> (std.bit_set.Integer), a comparison against the
/// zero-width <c>u0</c> (<c>if (MaskInt == u0) return 0;</c>), the prefix wrapping negation
/// <c>-%x</c> (std.math.boolMask), an integer widened into a <c>?usize</c> return (<c>return @ctz(mask);</c>), and a
/// constant <c>~@as(u8, 0)</c> narrowed under <c>unchecked</c> (C# evaluates <c>~</c> promoted to <c>int</c>). End to end
/// in the <c>packed_struct_backed</c> zig-oracle program and the real-std bit_set differential.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigPackedStructTests
{
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigpacked-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    private const string Program = """
        const Flags = packed struct(u8) {
            read: u1,
            write: u1,
            mode: u6,
        };

        fn Mask(comptime n: u16) type {
            return packed struct(u16) {
                const Self = @This();
                pub const MaskInt = u16;
                bits: MaskInt,

                pub fn count(self: Self) usize {
                    if (MaskInt == u0) return 0;
                    _ = n;
                    return @popCount(self.bits);
                }

                pub fn first(self: Self) ?usize {
                    if (self.bits == 0) return null;
                    return @ctz(self.bits);
                }
            };
        }

        fn fill(comptime T: type, on: bool) T {
            return -%@as(T, @intFromBool(on));
        }

        pub fn main() u8 {
            const f = Flags{ .read = 1, .write = 0, .mode = 5 };
            const raw: u8 = @bitCast(f);
            const m = Mask(16){ .bits = 0b1011000 };
            const full = fill(u8, true);
            const none = fill(u8, false);
            const all: u8 = ~@as(u8, 0);
            return raw + @as(u8, @intCast(m.count())) + @as(u8, @intCast(m.first().?)) + (full - 250) + none + (all - 255);
        }
        """;

    [Fact]
    public void A_backed_packed_struct_and_a_returned_one_are_their_backing_integer()
    {
        var cs = EmitZig(Program);
        cs.ShouldMatch(@"LayoutKind\.Explicit\)\]\s*struct Flags\s*\{\s*\[[^\]]*FieldOffset\(0\)\]\s*private byte __bits;");
        cs.ShouldMatch(@"LayoutKind\.Explicit\)\]\s*struct Mask__16\s*\{\s*\[[^\]]*FieldOffset\(0\)\]\s*private ushort __bits;");
        // `bits: u16` fills its type, so it is a field with an address; `mode: u6` is a property over the bits.
        cs.ShouldMatch(@"FieldOffset\(0\)\]\s*public ushort bits;");
        cs.ShouldContain("public byte mode { get => ");
        cs.ShouldContain("public static bool operator ==(Flags a, Flags b) => a.__bits == b.__bits;");
    }

    private const string Nested = """
        const E = enum(u2) { a, b, c };
        const N = packed struct { x: u2, y: u2 };
        const P = packed struct { a: u4, n: N, e: E };
        """;

    [Fact]
    public void A_store_into_a_nested_packed_struct_goes_through_a_copy()
    {
        var cs = EmitZig(Nested + """

            pub fn main() void {
                var v = P{ .a = 1, .n = .{ .x = 1, .y = 2 }, .e = .b };
                v.n.y = 3;
            }
            """);
        cs.ShouldContain("v.n = v.n with { y = ");
    }

    /// <summary>The value of such a store goes ahead of the statement, so what leads to the struct goes ahead of the value, and is
    /// evaluated once.</summary>
    [Theory]
    [InlineData("at().n.y = low();", "var __pk0 = at(); var __pk1 = low(); __pk0->n = __pk0->n with { y = __pk1 };")]
    [InlineData("at().n.y += low();", "var __pk0 = at(); var __pk1 = (ushort)(__pk0->n.y + low() & 1023); __pk0->n = __pk0->n with { y = __pk1 };")]
    [InlineData("p.n.y = low();", "{ var __pk0 = low(); p.n = p.n with { y = __pk0 };")]
    public void A_store_into_a_nested_packed_struct_reaches_the_struct_first(string statement, string expected)
        => string.Join(' ', EmitZig($$"""
            const In = packed struct { x: u4, y: u10 };
            const P = packed struct { a: u6, n: In, b: u8 };
            var p: P = .{ .a = 1, .n = .{ .x = 2, .y = 3 }, .b = 4 };
            fn at() *P {
                return &p;
            }
            fn low() u10 {
                return p.a;
            }
            pub fn main() void {
                {{statement}}
            }

            """).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ShouldContain(expected);

    [Theory]
    [InlineData("const p = &v.e; p.* = .c;", "e")]
    [InlineData("const p = &v.n.y; p.* = 1;", "y")]
    [InlineData("v.n.set();", "n")]
    public void The_address_of_a_field_that_is_a_property_is_refused_by_name(string statement, string field)
    {
        var source = Nested.Replace("y: u2 };", "y: u2, fn set(self: *@This()) void { self.x = 1; } };") + $$"""

            pub fn main() void {
                var v = P{ .a = 1, .n = .{ .x = 1, .y = 2 }, .e = .b };
                {{statement}}
            }
            """;
        var refusal = Should.Throw<Exception>(() => EmitZig(source));
        refusal.Message.ShouldContain($"the address of field '{field}'");
    }

    [Fact]
    public void A_field_with_no_bit_layout_is_refused_by_name()
    {
        var refusal = Should.Throw<Exception>(() => EmitZig("""
            const Plain = struct { x: u8 };
            const P = packed struct { inner: Plain };
            pub fn main() void {
                const v = P{ .inner = .{ .x = 1 } };
                _ = v;
            }
            """));
        refusal.Message.ShouldContain("the field 'inner' of packed struct 'P'");
    }

    [Fact]
    public void A_comparison_against_u0_folds_away()
    {
        var cs = EmitZig(Program);
        cs.ShouldMatch(@"ulong Mask__16_count\(Mask__16 self\)\s*\{\s*;\s*return \(byte\)ZigMath\.PopCount\(self\.bits\);");
    }

    [Fact]
    public void Prefix_wrapping_negation_is_zero_minus_the_operand()
    {
        var cs = EmitZig(Program);
        cs.ShouldContain("return (byte)(0 - (byte)(int)on);");
    }

    [Fact]
    public void An_integer_is_widened_into_an_optional_return()
    {
        var cs = EmitZig(Program);
        cs.ShouldContain("return (ulong)ZigMath.Ctz(self.bits);");
    }

    [Fact]
    public void A_constant_complement_narrows_under_unchecked()
    {
        var cs = EmitZig(Program);
        cs.ShouldContain("unchecked(");
        cs.ShouldNotContain("byte all = (byte)(~(byte)0);");
    }
}
