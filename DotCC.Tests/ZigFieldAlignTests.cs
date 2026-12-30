#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// <c>align(N)</c> of a struct's field (GH #630): it takes the place of the alignment that the field's type has, a smaller one
/// as well as a larger one, for where the field lies and for the alignment of the struct. The program
/// <c>layout_field_align</c> compares the addresses with zig's.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigFieldAlignTests
{
    /// <summary>The C# of a program that declares <c>S</c> as <paramref name="type"/> and gives its size and alignment, with every run
    /// of whitespace as one space.</summary>
    private static string EmitZig(string type)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigalign-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, $$"""
            const S = {{type}};
            fn measure() usize {
                return @sizeOf(S) * 100 + @alignOf(S);
            }
            pub fn main() u8 {
                var s: S = undefined;
                s.x = 1;
                return @intCast(measure() % 7);
            }

            """);
        try { return string.Join(' ', Compiler.EmitCSharp(new[] { path }).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); }
        finally { File.Delete(path); }
    }

    /// <summary>The fields of the struct <c>S</c> in <paramref name="cs"/>, each with its <c>FieldOffset</c>.</summary>
    private static string FieldsOf(string cs) => string.Join(' ', Regex.Matches(
        Regex.Match(cs, @"\bstruct S \{(.*?)\}").Groups[1].Value, @"FieldOffset\((\d+)\)\] public \w+ (\w+);").Select(f => f.Groups[2].Value + f.Groups[1].Value));

    /// <summary>A field lies at the next multiple of its alignment, and the struct ends at one of its own.</summary>
    [Theory]
    [InlineData("struct { x: u8, y: u32 align(8), z: u8 }", "x0 y8 z12", 16, 8)]
    [InlineData("struct { x: u8, y: u64 align(1) }", "x0 y1", 9, 1)]
    [InlineData("extern struct { x: u8, y: u32 align(1), z: u16 }", "x0 y1 z6", 8, 2)]
    [InlineData("extern struct { x: u8, y: u64 align(2) }", "x0 y2", 10, 2)]
    [InlineData("struct { x: u8, y: u8 align(1 << 4) }", "x0 y16", 32, 16)]
    public void A_field_lies_where_its_alignment_puts_it(string type, string fields, int size, int align)
    {
        var cs = EmitZig(type);
        FieldsOf(cs).ShouldBe(fields);
        cs.ShouldMatch($@"LayoutKind\.Explicit(?:, Pack = \d+)?, Size = {size}\)\] struct S \{{");
        cs.ShouldContain($"return ((ulong)(sizeof(S))) * (ulong)(100) + {align}UL;");
    }

    /// <summary>The alignment that the type has anyway changes nothing.</summary>
    [Fact]
    public void The_alignment_of_the_type_changes_nothing()
        => EmitZig("struct { x: u32 align(4), y: u8 align(@alignOf(u8)) }").Replace("align", "").ShouldBe(EmitZig("struct { x: u32, y: u8 }").Replace("align", ""));

    /// <summary>What zig refuses, in its words.</summary>
    [Theory]
    [InlineData("struct { x: u32 align(0) }", "alignment must be >= 1")]
    [InlineData("struct { x: u32 align(3) }", "alignment value '3' is not a power of two")]
    [InlineData("struct { x: u32 align(-1) }", "type 'u29' cannot represent integer value '-1'")]
    [InlineData("struct { x: u32 align(1 << 29) }", "type 'u29' cannot represent integer value '536870912'")]
    [InlineData("packed struct { x: u32 align(4) }", "unable to override alignment of packed struct fields")]
    public void An_alignment_that_zig_refuses_is_refused(string type, string message)
        => Should.Throw<CompileException>(() => EmitZig(type)).Message.ShouldContain(message);
}
