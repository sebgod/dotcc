#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Pins for the SCOPE of what the zig front end knows about a name at compile time (GH #404): the value of a
/// <c>const</c>, a type alias, an import, an error set, an allocator. Such a fact ends with the block its name is
/// declared in, so a parameter or local of the same name in another function is that parameter, and it comes back when
/// the lowering of one function interrupts another's. End-to-end in the <c>scoped_compile_time_names</c> zig-oracle program.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigNameScopeTests
{
    private static string EmitZig(string mainSource, params (string name, string source)[] siblings)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dotcc-zigscope-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var mainPath = Path.Combine(dir, "main.zig");
        File.WriteAllText(mainPath, mainSource);
        foreach (var (name, source) in siblings) { File.WriteAllText(Path.Combine(dir, name), source); }
        try { return Compiler.EmitCSharp(new[] { mainPath }); }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void An_allocator_constant_does_not_name_another_functions_parameter()
    {
        var cs = EmitZig("""
            const std = @import("std");
            fn f() u8 { const a = std.heap.page_allocator; const m = a.alloc(u8, 1) catch return 9; defer a.free(m); return 1; }
            fn g(a: std.mem.Allocator) usize { const m = a.alloc(u8, 4) catch return 99; return m.len; }
            var buf: [2]u8 = undefined;
            pub fn main() u8 {
                var fba = std.heap.FixedBufferAllocator.init(&buf);
                return f() + @as(u8, @intCast(g(fba.allocator())));
            }
            """);
        // `g` asks the allocator it was given (a two-byte buffer, so it must fail), not the C heap `f` named `a`.
        cs.ShouldMatch(@"g\(Allocator a\)\s*\{\s*ErrUnion<Slice<byte>> __cf = a\.Alloc<byte>\(4");
    }

    [Fact]
    public void A_local_import_belongs_to_its_function()
    {
        var cs = EmitZig("""
            fn f() u8 { const util = @import("one.zig"); return util.v(); }
            fn g() u8 { const util = @import("two.zig"); return util.v(); }
            pub fn main() u8 { return f() * 10 + g(); }
            """, ("one.zig", "pub fn v() u8 { return 1; }\n"), ("two.zig", "pub fn v() u8 { return 2; }\n"));
        cs.ShouldContain("return one__v();");
        cs.ShouldContain("return two__v();");
    }

    [Fact]
    public void A_sibling_block_sees_neither_the_value_nor_the_type_of_the_other()
    {
        var cs = EmitZig("""
            fn f(x: bool) u32 {
                if (x) { const T = u8; const k = 3; const v: T = 250; return v + k; }
                const T: u32 = 7;
                const k: u32 = 9;
                return T + k;
            }
            pub fn main() u8 { return @intCast(f(false)); }
            """);
        cs.ShouldMatch(@"uint T = 7;\s*uint k__1 = 9;\s*return T \+ k__1;");
    }

    [Fact]
    public void A_struct_in_a_function_sees_the_functions_constants_and_another_functions_do_not_leak_in()
    {
        var cs = EmitZig("""
            fn g(comptime C: type) usize { const n = 40; return C.twice(1) + n; }
            fn f() usize { const n = 3; const S = struct { fn twice(k: usize) usize { return k * n; } }; return g(S); }
            pub fn main() u8 { return @intCast(f()); }
            """);
        cs.ShouldMatch(@"return k \* (\(ulong\))?\(?3");   // the `n` where the struct is written, not the caller's 40
    }
}
