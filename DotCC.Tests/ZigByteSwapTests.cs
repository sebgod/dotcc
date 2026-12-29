#nullable enable

using System;
using System.IO;
using System.Runtime.Intrinsics;
using DotCC.Libc;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// <c>@byteSwap</c> goes by the bytes of the type that the program names, not by those of what holds a value of it: a
/// <c>u24</c> is three bytes in the four of a C# <c>uint</c> (GH #618). When it runs, when it is evaluated, and lane by lane in
/// a vector. The program <c>comptime_byte_swap</c> compares every width with zig.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigByteSwapTests
{
    /// <summary>The emitted C# of a <c>main</c> with <paramref name="body"/>, with every run of whitespace as one space.</summary>
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigbsw-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, "const E = enum(u16) { a, b };\npub fn main() void {\n" + body + "\n}\n");
        try { return string.Join(' ', Compiler.EmitCSharp(new[] { path }).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Only_the_bytes_of_the_type_change_places()
    {
        ZigMath.ByteSwap(0x123456u, 24).ShouldBe(0x563412u);
        ZigMath.ByteSwap(0x123456789abcUL, 48).ShouldBe(0xbc9a78563412UL);
        // The top bit of a signed one is its sign.
        ZigMath.ByteSwap(0x1234f6, 24).ShouldBe(unchecked((int)0xfff63412));
        ZigMath.ByteSwap(0x12345678u).ShouldBe(0x78563412u);
        ZigMath.ByteSwap(Vector64.Create(0x010203u, 0xa0b0c0u), 24).ShouldBe(Vector64.Create(0x030201u, 0xc0b0a0u));
        ZigMath.ByteSwap(Vector128.Create((short)0x0102)).ShouldBe(Vector128.Create((short)0x0201));
    }

    [Theory]
    [InlineData("u24", "ZigMath.ByteSwap(k, 24)")]
    [InlineData("i40", "ZigMath.ByteSwap(k, 40)")]
    [InlineData("u32", "ZigMath.ByteSwap(k)")]
    [InlineData("@Vector(4, u24)", "ZigMath.ByteSwap(k, 24)")]
    [InlineData("@Vector(4, u32)", "ZigMath.ByteSwap(k)")]
    public void A_width_that_is_not_the_carriers_is_told(string type, string call)
        => EmitZig($"var k: {type} = undefined; _ = &k; const s = @byteSwap(k); _ = s;").ShouldContain(call);

    [Theory]
    [InlineData("u24", "0x123456", "5649426")]
    [InlineData("i24", "0x1234f6", "-642030")]
    [InlineData("u56", "0x123456789abcde", "(long)(62694816459666450UL)")]
    [InlineData("i48", "-3", "-2199023255553")]
    [InlineData("u16", "0x1234", "(ushort)13330")]
    public void It_is_evaluated_to_what_it_gives(string type, string value, string swapped)
        => EmitZig($"var s: i64 = 0; s = comptime @byteSwap(@as({type}, {value})); _ = &s;").ShouldContain("s = " + swapped);

    [Theory]
    [InlineData("var k: u5 = 3; _ = &k; _ = @byteSwap(k);", "@byteSwap requires the number of bits to be evenly divisible by 8, but u5 has 5 bits")]
    [InlineData("_ = @byteSwap(0x12);", "expected integer or vector, found 'comptime_int'")]
    [InlineData("var k: f32 = 3; _ = &k; _ = @byteSwap(k);", "expected integer or vector, found 'f32'")]
    [InlineData("var k = true; _ = &k; _ = @byteSwap(k);", "expected integer or vector, found 'bool'")]
    [InlineData("var k: E = .a; _ = &k; _ = @byteSwap(k);", "expected integer or vector, found 'E'")]
    public void What_has_no_whole_bytes_is_refused(string body, string message)
        => Should.Throw<CompileException>(() => EmitZig(body)).Message.ShouldContain(message);
}
