#nullable enable

using System;
using System.IO;
using System.Linq;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Pins for the integer an enum is carried in (GH #484): with no spelled tag type it takes the fewest bits that hold its
/// tags, as zig infers it, and so does the generated tag of a <c>union(enum)</c>. The programs run end to end in
/// <c>ZigLayoutRunTests</c>.
/// </summary>
public sealed class ZigEnumTagTests
{
    private static string Emit(string source)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigtag-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, source);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    private static string Tags(int count) => "enum { " + string.Join(", ", Enumerable.Range(0, count).Select(i => "t" + i)) + " }";

    [Theory]
    [InlineData(2, "byte")]
    [InlineData(256, "byte")]
    [InlineData(257, "ushort")]
    public void An_inferred_tag_is_the_smallest_integer_that_holds_the_tags(int count, string carrier)
        => Emit($"const E = {Tags(count)};\npub fn main() void {{ var e: E = .t0; _ = &e; }}\n")
            .ShouldContain($"enum E : {carrier}");

    [Fact]
    public void The_tag_of_a_tagged_union_follows()
        => Emit("""
            const U = union(enum) { a: u8, b: void };
            pub fn main() void { var u: U = .b; _ = &u; }
            """).ShouldContain("enum U_Tag : byte");

    [Fact]
    public void A_spelled_tag_type_is_kept()
        => Emit("""
            const E = enum(c_int) { a, b };
            pub fn main() void { var e: E = .a; _ = &e; }
            """).ShouldContain("enum E : int");

    [Fact]
    public void Type_info_and_bit_size_answer_with_the_inferred_tag()
        => Should.NotThrow(() => Emit("""
            const E = enum { a, b, c, d };
            pub fn main() void {
                if (@typeInfo(E).@"enum".tag_type != u2) @compileError("tag type");
                if (@bitSizeOf(E) != 2) @compileError("bit size");
            }
            """));

    [Theory]
    [InlineData("enum { a = 5, b }", "explicitly valued enum missing integer tag type")]
    [InlineData("enum { a, _ }", "non-exhaustive enum missing integer tag type")]
    public void An_enum_zig_refuses_without_a_tag_type_is_refused(string declaration, string message)
    {
        var refused = Should.Throw<CompileException>(() => Emit($"const E = {declaration};\npub fn main() void {{}}\n"));
        refused.Message.ShouldContain(message);
        refused.Message.ShouldContain("'E'");
    }
}
