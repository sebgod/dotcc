#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Pins for a size the compiler needs as a constant (an array bound, an enumerator, a <c>_Static_assert</c>): it comes from
/// the layout model for every type, so an array of structs is not 0 (GH #384). End-to-end in the
/// <c>sizeof-struct-array/</c> fixture (gcc-oracle-validated) and the <c>constant_sizes</c> zig-oracle program.
/// </summary>
[Collection("SizeofTypeArith")]
public sealed class ConstantSizeTests
{
    private static string Emit(string source, string extension = ".c")
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-size-{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, source);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("struct S[4]", 32)]
    [InlineData("struct S[2][3]", 48)]
    [InlineData("union U[2]", 32)]
    [InlineData("struct S *[3]", 24)]
    [InlineData("struct H", 44)]
    [InlineData("double _Complex[3]", 48)]
    [InlineData("int[5]", 20)]
    // Only a zero-length array: no size, as in gcc (C's grammar here has no empty struct; GH #483).
    [InlineData("struct Z", 0)]
    [InlineData("struct Z[3]", 0)]
    // A C enum is an int however few enumerators it has, unlike zig's (GH #483).
    [InlineData("enum One", 4)]
    public void A_constant_sizeof_is_exact(string type, int size)
        => Emit($$"""
            struct S { int a; char b; };
            union U { double d; char c[12]; };
            struct H { struct S arr[5]; char tail; };
            struct Z { long z[0]; };
            enum One { only };
            _Static_assert(sizeof({{type}}) == {{size}}, "size");
            int main(void) { char room[sizeof({{type}})]; return room[0]; }
            """).ShouldContain($"stackalloc byte[{size}]");

    [Fact]
    public void The_count_idiom_gives_an_array_its_bound()
        => Emit("""
            struct S { int a; char b; };
            struct S table[3];
            int counts[sizeof table / sizeof table[0]];
            int main(void) { return counts[0]; }
            """).ShouldContain("GlobalArrayZeroed<int>(3)");

    [Fact]
    public void A_size_only_the_runtime_knows_is_left_to_it()
        => Emit("""
            #include <setjmp.h>
            int main(void) { char room[sizeof(jmp_buf)]; return room[0]; }
            """).ShouldContain("byte* room = stackalloc byte[unchecked((int)(((ulong)(sizeof(LongJmpToken)))))];");

    [Fact]
    public void A_zig_struct_with_a_slice_or_an_optional_has_its_size()
    {
        var emitted = Emit("""
            const L = struct { s: []const u8, n: u32 };
            const P = struct { o: ?u32, x: u32 };
            pub fn main() u8 {
                const a: [@sizeOf(L)]u8 = undefined;
                const b: [@sizeOf([3]P)]u8 = undefined;
                return @intCast(a.len + b.len);
            }
            """, ".zig");
        emitted.ShouldContain("stackalloc byte[24]");
        emitted.ShouldContain("stackalloc byte[36]");
    }
}
