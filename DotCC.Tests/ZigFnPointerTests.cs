#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The <c>const</c> of <c>*const fn</c> belongs to what the pointer points at, not to the place holding the pointer, and
/// a pointer to such a place is a pointer of its own (GH #488). A store into storage that really is const stays refused,
/// and so is a call of what is no function pointer (GH #487, #517).
/// The end-to-end side is <c>ZigFnPointerRunTests</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigFnPointerTests
{
    private const string Head = """
        const F = *const fn () u8;
        fn three() u8 { return 3; }
        fn four() u8 { return 4; }

        """;

    private static string EmitZig(string source)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigfnptr-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, Head + source);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("var a = [2]F{ &three, &three }; const s: []const F = &a; s[1] = &four;")]
    [InlineData("const a = [2]F{ &three, &three }; a[1] = &four;")]
    [InlineData("const a = [2]F{ &three, &three }; for (&a) |*p| p.* = &four;")]
    [InlineData("var a = [2]F{ &three, &three }; const s: []const F = &a; for (s) |*p| p.* = &four;")]
    [InlineData("const a = [2]F{ &three, &three }; const p = &a[1]; p.* = &four;")]
    [InlineData("const g: F = &three; const p = &g; p.* = &four;")]
    [InlineData("var g: F = &three; const p: *const F = &g; p.* = &four;")]
    public void A_store_into_const_storage_is_refused(string body)
        => Should.Throw<CompileException>(() => EmitZig($"pub fn main() void {{ {body} }}\n"))
            .Message.ShouldContain("cannot assign to constant");

    /// <summary>A slice that writes cannot be taken of a const array.</summary>
    [Fact]
    public void A_writable_slice_of_a_const_array_is_refused()
        => Should.Throw<CompileException>(() => EmitZig(
            "pub fn main() void { const a = [2]F{ &three, &three }; const s: []F = &a; s[1] = &four; }\n"));

    /// <summary>A pointer to a variable holding a function pointer is one level above the function pointer.</summary>
    [Theory]
    [InlineData("var g: F = &three; const p = &g; p.* = &four;")]
    [InlineData("var g: F = &three; const p: *F = &g; p.* = &four;")]
    [InlineData("var a = [2]F{ &three, &three }; const p = &a[1]; p.* = &four;")]
    [InlineData("var a = [2]F{ &three, &three }; const s: []F = &a; const p = &s[1]; p.* = &four;")]
    public void A_pointer_to_a_function_pointer_has_two_levels(string body)
        => EmitZig($"pub fn main() void {{ {body} }}\n").ShouldContain("delegate*<byte>* p");

    /// <summary>A pointer to a function itself is the function pointer, with one level.</summary>
    [Theory]
    [InlineData("const p: F = &three;")]
    [InlineData("const p: *const fn () u8 = &(three);")]
    [InlineData("const p: *const @TypeOf(three) = &three;")]
    public void A_pointer_to_a_function_has_one_level(string body)
    {
        var cs = EmitZig($"pub fn main() u8 {{ {body} return p(); }}\n");
        cs.ShouldContain("delegate*<byte> p");
        cs.ShouldNotContain("delegate*<byte>* p");
    }

    /// <summary>A call of an expression or a name that is no function pointer is refused as zig refuses it.</summary>
    [Theory]
    [InlineData("var x = [2]u8{ 1, 2 }; _ = &x; _ = x[0]();", "type 'u8' not a function")]
    [InlineData("var n: u8 = 1; _ = &n; _ = n();", "type 'u8' not a function")]
    [InlineData("const s = S{ .n = 1 }; _ = s.n();", "type 'u8' not a function")]
    [InlineData("var g: F = &three; _ = &g; _ = (&g)();", "not a function")]
    public void A_call_of_no_function_is_refused(string body, string message)
        => Should.Throw<CompileException>(() => EmitZig($"const S = struct {{ n: u8 }};\npub fn main() void {{ {body} }}\n"))
            .Message.ShouldContain(message);

    /// <summary>A call through a function pointer takes as many arguments as the pointer's type has parameters.</summary>
    [Fact]
    public void One_argument_too_many_through_an_element_is_refused()
        => Should.Throw<CompileException>(() => EmitZig(
            "pub fn main() void { const a = [1]F{&three}; _ = a[0](1); }\n"))
            .Message.ShouldContain("expected 0 argument(s), got 1");

    /// <summary>What a call through a function pointer gives has the type the pointer spells, as a named call's has.</summary>
    [Fact]
    public void A_wide_result_of_a_call_through_a_pointer_does_not_go_into_a_narrow_place()
        => Should.Throw<CompileException>(() => EmitZig(
            "fn wide() i32 { return 1; }\npub fn main() u8 { const a = [1]*const fn () i32{&wide}; const x: u8 = a[0](); return x; }\n"))
            .Message.ShouldContain("expected type 'u8', found 'i32'");

    /// <summary>A function is no place, and <c>&amp;</c> of a const holding one is the function pointer, so a store
    /// through it is a store to the function.</summary>
    [Theory]
    [InlineData("three = four;")]
    [InlineData("const al = three; const p = &al; p.* = &four;")]
    [InlineData("const al = three; const p = &al; p.* = four;")]
    [InlineData("S.f = four;")]
    [InlineData("var g: F = &three; _ = &g; g.* = four;")]
    public void A_store_into_a_function_is_refused(string body)
        => Should.Throw<CompileException>(() => EmitZig($"const S = struct {{ const f = three; }};\npub fn main() void {{ {body} }}\n"))
            .Message.ShouldContain("cannot assign to constant");

    /// <summary>What a call gives is used or discarded by name (<c>_ =</c>).</summary>
    [Theory]
    [InlineData("const a = [1]F{&three}; a[0]();")]
    [InlineData("three();")]
    [InlineData("var g: F = &three; _ = &g; g();")]
    [InlineData("const s = S{ .f = &three }; s.f();")]
    public void An_ignored_result_of_a_call_is_refused(string body)
        => Should.Throw<CompileException>(() => EmitZig($"const S = struct {{ f: F }};\npub fn main() void {{ {body} }}\n"))
            .Message.ShouldContain("value of type 'u8' ignored");

    /// <summary>A function itself is no pointer.</summary>
    [Fact]
    public void A_dereference_of_a_function_is_refused()
        => Should.Throw<CompileException>(() => EmitZig("pub fn main() void { const h = three; _ = h.*; }\n"))
            .Message.ShouldContain("cannot dereference non-pointer type");

    /// <summary>The address of a <c>callconv(.c)</c> function is a thunk native code may call, but an <c>extern fn</c>
    /// gets the function: what it binds to takes a managed one.</summary>
    [Fact]
    public void A_function_of_the_c_convention_has_a_thunk_that_an_extern_call_does_not_take()
    {
        var cs = EmitZig("""
            const CF = *const fn () callconv(.c) u8;
            extern fn take(f: CF) void;
            fn c3() callconv(.c) u8 { return 3; }
            fn c4() callconv(.c) u8 { return 4; }
            pub fn main() void { const p: CF = &c3; _ = p; take(&c4); }

            """);
        cs.ShouldContain("UnmanagedCallersOnly");
        cs.ShouldContain("&c3__cdecl");
        cs.ShouldContain("take(&c4)");
    }
}
