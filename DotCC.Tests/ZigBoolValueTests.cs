#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// What an operator makes of bools, and what compares, is a <c>bool</c> in zig, where C has an <c>int</c>: also for what takes the
/// type of its value, an <c>anytype</c> parameter, a tuple, <c>@TypeOf</c> and a name without a type. That the values are right
/// is the job of the programs <c>place_bool_of_an_operator</c> and <c>place_bool_beside_a_bool</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigBoolValueTests
{
    private static string EmitZig(string main)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigbool-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, $$"""
            fn is(x: anytype) void {
                if (@TypeOf(x) != bool) @compileError("no bool");
            }
            fn first(t: anytype) void {
                is(t[0]);
            }
            pub fn main() void {
                var k: u8 = 1;
                _ = &k;
                const a = k == 1;
                {{main}}
            }

            """);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("is(a); is(k < 3); is(!a); is((k == 2)); is(a and k < 3);")]
    [InlineData("is(~a); is(a & (k < 3)); is(a | a); is(a ^ (k == 2));")]
    [InlineData("const t = .{ k == 1, k }; is(t[0]); first(t); first(.{ a | (k == 2), k });")]
    [InlineData("const b = a & (k < 3); var c = ~a; c ^= b; is(b); is(c); if (@TypeOf(!c) != bool or @TypeOf(k == 1) != bool) @compileError(\"no bool\");")]
    public void What_an_operator_makes_of_bools_is_a_bool(string main) => Should.NotThrow(() => EmitZig(main));

    /// <summary>C# has a <c>bool</c> of its own, which is no number: a literal, and what the runtime answers (GH #535).</summary>
    [Theory]
    [InlineData("const b = a == true; _ = b;", "CBool b = ((CBool)((int)(a) == 1));")]
    [InlineData("const b = false != a; _ = b;", "CBool b = ((CBool)(0 != (int)(a)));")]
    [InlineData("var b = a; b ^= true; _ = b;", "b ^= (CBool)(1);")]
    [InlineData("const o: ?bool = a; const b = o == true; _ = b;", "CBool b = ((CBool)(o == 1));")]
    [InlineData("const o: ?u8 = k; const b = (o == null) == true; _ = b;", "CBool b = ((CBool)(((CBool)(o == null)) == 1));")]
    [InlineData("const n: u8 = @intFromBool(a); _ = n;", "byte n = (byte)(int)a;")]
    public void A_bool_beside_an_operator_is_the_number_that_C_counts_with(string main, string emitted) => EmitZig(main).ShouldContain(emitted);

    [Fact]
    public void The_complement_of_a_bool_is_its_negation()
        => EmitZig("const b: bool = ~a; _ = b;").ShouldContain("CBool b = (Cond.B(a) ? 0 : 1);");
}
