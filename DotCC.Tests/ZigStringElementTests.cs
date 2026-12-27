#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Emit pins for an element of a string that is known at compile time (GH #434): it is a <c>u8</c> literal that C# takes
/// wherever a byte goes, its type is <c>u8</c> at a runtime index and at the terminator, and no <c>u8</c> case label is
/// written <c>12u</c>. That the emitted C# runs and agrees with zig is the job of <c>ZigStringElementPrograms</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigStringElementTests
{
    private static T Compile<T>(string source, Func<string[], T> emit)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigelem-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, source);
        try { return emit([path]); }
        finally { File.Delete(path); }
    }

    /// <summary>The C# of <paramref name="source"/>, the runtime block left out.</summary>
    private static string EmitZig(string source) => Compile(source, paths =>
    {
        var cs = Compiler.EmitCSharp(paths);
        return cs[..cs.IndexOf("class Libc", StringComparison.Ordinal)];
    });

    [Theory]
    [InlineData("(\"ab\" ++ \"c\")[2]")]
    [InlineData("\"abc\"[2]")]
    public void An_element_at_a_comptime_index_is_a_byte_literal(string element)
    {
        var cs = EmitZig($"pub fn main() u8 {{ const e = {element}; return e; }}\n");
        cs.ShouldContain("byte e = 99;");
        cs.ShouldNotContain("99u");
    }

    [Fact]
    public void A_named_constant_is_a_case_label_of_a_byte()
    {
        var cs = EmitZig("""
            const K: u8 = 4 * 3;
            fn f(x: u8) u8 { return switch (x) { K => 5, else => 6 }; }
            fn g(x: u8) u8 {
                switch (x) {
                    inline K => return 1,
                    else => return 0,
                }
            }
            pub fn main() u8 { return f(12) + g(12); }
            """);
        cs.ShouldContain("(byte)12 => ");
        cs.ShouldContain("case (byte)12:");
        cs.ShouldNotContain("12u");
    }

    [Fact]
    public void An_element_at_a_runtime_index_and_at_the_terminator_has_the_type_u8()
    {
        var cs = EmitZig("""
            pub fn main() u8 {
                var i: usize = 1;
                _ = &i;
                if (@TypeOf("abc"[i]) != u8) return 1;
                if (@TypeOf(("ab" ++ "c")[3]) != u8) return 2;
                return 42;
            }
            """);
        cs.ShouldNotContain("return 1;");
        cs.ShouldNotContain("return 2;");
    }

    [Fact]
    public void The_address_of_an_element_is_not_the_address_of_a_copy()
    {
        var cs = EmitZig("pub fn main() u8 { const p = &\"abc\"[1]; return p.*; }\n");
        cs.ShouldNotContain("(byte)98");
    }

    [Theory]
    [InlineData("const a = \"abc\".*;")]
    [InlineData("const a: [3]u8 = \"abc\".*;")]
    [InlineData("const a = (\"ab\" ++ \"c\").*;")]
    [InlineData("const s: *const [3:0]u8 = \"abc\"; const a = s.*;")]
    [InlineData("const a = msg.*;")]
    [InlineData("const a = \"abcdef\"[1..4].*;")]
    [InlineData("const a = comptime \"abc\".*;")]
    [InlineData("const a = comptime blk: { break :blk \"abc\".*; };")]
    [InlineData("const a = blk: { break :blk \"abc\".*; };")]
    [InlineData("const q = blk: { break :blk \"abc\"; }; const a = q.*;")]
    [InlineData("const x = T{ .p = \"abc\" }; const a = x.p.*;")]
    public void The_address_of_an_element_of_a_const_copy_is_in_a_static(string declaration)
    {
        var cs = EmitZig($$"""
            const msg: *const [3:0]u8 = "xyz";
            const T = struct { p: *const [3:0]u8 };
            fn f() *const u8 { {{declaration}} return &a[1]; }
            pub fn main() u8 { return f().*; }
            """);
        cs.ShouldNotContain("return &a[1];");
        cs.ShouldContain("return &root__anon0[1];");
    }

    [Fact]
    public void A_null_in_a_comptime_array_has_the_type_of_its_element()
    {
        var cs = EmitZig("""
            const a: [2]?u8 = blk: { var t: [2]?u8 = undefined; t[0] = null; t[1] = 6; break :blk t; };
            pub fn main() u8 {
                var i: usize = 1;
                _ = &i;
                return a[i].?;
            }
            """);
        cs.ShouldContain("new byte?[]{ default(byte?), (byte)6 }");
        cs.ShouldNotContain("default(void*)");
    }

    // The interpreter does not give these back as they were: a pointer would point at a copy of `tbl`, and the success
    // of an error union would be its bare payload.
    [Theory]
    [InlineData("*const u8", "&tbl[0], &tbl[1]")]
    [InlineData("[]const u8", "tbl[0..], tbl[1..]")]
    [InlineData("error{Bad}!u8", "1, 2")]
    public void A_const_copy_of_pointers_slices_or_error_unions_is_not_spelled_out_again(string element, string elements)
    {
        var cs = EmitZig($$"""
            const tbl = [_]u8{ 5, 6 };
            const all = [_]{{element}}{ {{elements}} };
            pub fn main() u8 {
                const p: *const [2]{{element}} = &all;
                const a = p.*;
                const e = &a[1];
                _ = e;
                return 0;
            }
            """);
        cs.ShouldContain("&a[1]");
        cs.ShouldNotContain("root__anon");
    }

    [Theory]
    [InlineData("fn f(p: *const [3:0]u8) *const u8 { const a = p.*; return &a[1]; }")]
    [InlineData("fn f(p: *const [3:0]u8) *const u8 { const a = blk: { break :blk p.*; }; return &a[1]; }")]
    [InlineData("fn f(p: *const [3:0]u8) *const u8 { var a = p.*; a[0] = 1; return &a[1]; }")]
    public void The_address_of_an_element_of_a_runtime_copy_is_in_the_copy(string function)
    {
        var cs = EmitZig($"{function}\npub fn main() u8 {{ return f(\"abc\").*; }}\n");
        cs.ShouldContain("return &a[1];");
        cs.ShouldNotContain("root__anon");
    }

    [Fact]
    public void The_wat_target_still_takes_an_index_into_a_concatenation()
        => Compile("pub fn main() u8 { return (\"ab\" ++ \"c\")[2]; }\n", paths => Compiler.EmitWat(paths))
            .ShouldContain("i32.const 99");
}
