#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Emit pins for zig's <c>*[N]T</c> → <c>[*]T</c> coercion (hash_map's FieldIterator builds
/// <c>.{ .metadata = &amp;self.metadata, … }</c>): the address of an array at a many-pointer sink is its first
/// element's, which is what the array itself renders as in C# (C's decay). It used to render <c>&amp;arr</c>,
/// a pointer to that pointer (CS0266). End-to-end in the <c>array_address_to_many_pointer</c> zig-oracle program.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigArrayDecayTests
{
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigad-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void The_address_of_a_local_or_field_array_at_a_many_pointer_sink_is_its_element_pointer()
    {
        var cs = EmitZig("""
            const Mark = struct { used: bool };
            const Holder = struct {
                vals: [3]u8,
                marks: [2]Mark,
                pub fn first(self: *const Holder) u8 {
                    const p: [*]const u8 = &self.vals;
                    const m: [*]const Mark = &self.marks;
                    return if (m[1].used) p[0] else 0;
                }
            };
            pub fn main() u8 {
                var h: Holder = undefined;
                h.vals[0] = 41;
                h.marks[1] = .{ .used = true };
                const arr = [3]u8{ 1, 2, 3 };
                const q: [*]const u8 = &arr;
                return h.first() + q[0];
            }
            """);
        cs.ShouldContain("byte* q = root__anon0;");   // a const array's address is its static (GH #163)
        cs.ShouldContain("byte* p = (byte*)self;");
        cs.ShouldNotContain("= &arr;");
        cs.ShouldContain("Mark* m = (Mark*)((byte*)self + 3);");
    }

    [Fact]
    public void An_element_that_points_to_an_array_is_read_not_indexed_as_a_row()
    {
        // GH #375: `all[i]` had been emitted as `all + i * 3`, a row of a two-dimensional array.
        var cs = EmitZig("""
            const H = struct { p: *const [3]u8, a: [3]u8 };
            fn f(all: [2]*const [3]u8, h: *H, i: usize) u8 {
                const s: []const u8 = all[i];
                const t: []const u8 = h.p;
                const u: []const u8 = &h.a;
                return all[i][2] + s[0] + t[0] + u[0];
            }
            pub fn main() u8 {
                const a = [3]u8{ 1, 2, 3 };
                var h = H{ .p = &a, .a = a };
                return f(.{ &a, &a }, &h, 1);
            }
            """);
        cs.ShouldContain("ConstSlice<byte>(all[i], 3UL)");
        cs.ShouldContain("ConstSlice<byte>(h->p, 3UL)");
        cs.ShouldContain("ConstSlice<byte>((byte*)h + 8, 3UL)");
        cs.ShouldContain("(all[i])[2]");
    }
}
