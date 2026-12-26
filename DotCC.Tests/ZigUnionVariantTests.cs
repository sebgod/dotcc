#nullable enable

using System;
using System.IO;
using DotCC.Ir;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Emit pins for a zig <c>switch</c> over a tagged union used as a value without a capture (GH #492): it compares the
/// tag, as the statement form does. That the emitted C# compiles and runs is <c>ZigOptionalRunTests</c>' job.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigUnionVariantTests
{
    private const string Prelude = "const U = union(enum) { a: u32, b, c: u8 };\n";

    /// <summary>The user part of the program <paramref name="body"/> emits, the runtime block left out.</summary>
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigunion-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, Prelude + body);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path });
            return cs[..cs.IndexOf("class Libc", StringComparison.Ordinal)];
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("return switch (u) { .a => 1, .b => 2, .c => 3 };")]
    [InlineData("const r: u8 = switch (u) { .a => 1, .b => 2, .c => 3 }; return r;")]
    [InlineData("return dbl(switch (u) { .a => 1, .b => 2, .c => 3 });")]
    public void A_value_switch_compares_the_tag(string main)
    {
        var cs = EmitZig($"fn dbl(x: u8) u8 {{ return x * 2; }}\npub fn main() u8 {{ var u: U = .b; _ = &u; {main} }}\n");
        cs.ShouldContain("((int)u.__tag) switch {");
        cs.ShouldContain("(int)U_Tag.a => ");
        cs.ShouldContain("(int)U_Tag.b => ");
        cs.ShouldContain("_ => ");
    }

    [Fact]
    public void Several_labels_and_an_else_are_tag_patterns()
    {
        var cs = EmitZig("pub fn main() u8 { var u: U = .b; _ = &u; return switch (u) { .a, .b => 1, else => 2 }; }\n");
        cs.ShouldContain("(int)U_Tag.a or (int)U_Tag.b => ");
        cs.ShouldContain("_ => ");
    }

    [Fact]
    public void A_pointer_subject_reads_the_tag_through_it()
        => EmitZig("fn n(p: *const U) u8 { return switch (p.*) { .a => 1, .b => 2, .c => 3 }; }\n"
                + "pub fn main() u8 { var u: U = .b; _ = &u; return n(&u); }\n")
            .ShouldContain("((int)(*p).__tag) switch {");

    [Fact]
    public void A_range_label_is_refused_as_in_the_statement_form()
        => Should.Throw<IrUnsupportedException>(() => EmitZig(
                "pub fn main() u8 { var u: U = .b; _ = &u; return switch (u) { .a ... .b => 1, .c => 2 }; }\n"))
            .Message.ShouldContain("an inclusive range (`lo...hi`) isn't valid in a switch on the tagged union 'U'");

    [Fact]
    public void An_unknown_variant_in_a_label_is_refused()
        => Should.Throw<IrUnsupportedException>(() => EmitZig(
                "pub fn main() u8 { var u: U = .b; _ = &u; return switch (u) { .a => 1, .z => 2 }; }\n"))
            .Message.ShouldContain("has no member 'z'");
}
