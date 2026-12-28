#nullable enable

using System;
using System.IO;
using System.Linq;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// End-to-end runs of the zig programs of GH #483 (<see cref="ZigZeroSizePrograms"/>): a type of size zero takes no
/// room. The emitted program is compiled and run in-process (<see cref="FixtureRunner"/>), so no zig is needed.
/// </summary>
public class ZigZeroSizeRunTests
{
    /// <summary>Every program as (name, source, exit, stderr).</summary>
    public static TheoryData<string, string, int, string> All
    {
        get
        {
            var data = new TheoryData<string, string, int, string>();
            foreach (var (name, source, exit, output) in ZigZeroSizePrograms.Programs.Concat(ZigZeroSizePrograms.MasterPrograms))
            {
                data.Add(name, source, exit, output);
            }
            return data;
        }
    }

    /// <summary>Types whose size an optional or an error union over a payload of size zero decides, as (type, size).</summary>
    public static TheoryData<string, int> Sizes => new()
    {
        { "?Z", 1 },
        { "?void", 1 },
        { "?[0]u8", 1 },
        { "E!void", 2 },
        { "E!Z", 2 },
        { "E!?void", 4 },
        { "S", 4 },
        { "[2]E!void", 4 },
        { "struct { a: ?void, b: u8, c: E!Z }", 4 },
        { "struct { a: ?Z, b: ?Z, c: u8 }", 3 },
        { "?u8", 2 },
        { "E!u8", 4 },
        { "struct { Z, u8 }", 1 },
        { "struct { u8, void, u8 }", 2 },
        { "struct { struct { Z, Z }, u8 }", 1 },
        { "struct { Z, Z }", 0 },
        { "struct { [0]u8, u8 }", 1 },
        { "struct { [2]Z, u16, [0]u8 }", 2 },
        { "struct { t: struct { Z, void }, b: u8 }", 1 },
        { "?struct { Z, Z }", 1 },
        { "E!struct { Z, Z }", 2 },
    };

    /// <summary>The layout model's size (an array length), the emitted program's <c>@sizeOf</c> and the distance between two
    /// elements of an array are one number, so model and C# cannot drift apart.</summary>
    [Theory]
    [MemberData(nameof(Sizes))]
    public void The_size_at_compile_time_at_run_time_and_between_elements_agree(string type, int size)
        => Run($$"""
            const std = @import("std");
            const Z = struct {};
            const E = error{A};
            const S = struct { r: E!void, o: ?Z, b: u8 };
            const T = {{type}};
            pub fn main() void {
                var at_compile_time: [@sizeOf(T)]u8 = undefined;
                var a: [2]T = undefined;
                _ = &at_compile_time;
                _ = &a;
                std.debug.print("{} {} {}\n", .{ at_compile_time.len, @sizeOf(T), @intFromPtr(&a[1]) - @intFromPtr(&a[0]) });
            }
            """, 0, $"{size} {size} {size}");

    [Fact]
    public void Test_blocks_over_payloads_of_size_zero_report_as_zig_does()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigzero-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, """
            const std = @import("std");
            const Z = struct {};
            const E = error{A};
            fn f(x: bool) E!void { if (x) return error.A; }
            fn g(x: bool) ?Z { if (x) return .{}; return null; }
            test "void unions" { try f(false); try std.testing.expectError(error.A, f(true)); }
            test "optionals" { try std.testing.expect(g(false) == null); try std.testing.expect(g(true) != null); }
            test "fails" { try f(true); }
            """);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path }, emit: EmitMode.File, testMode: true);
            var (stdout, exit) = FixtureRunner.CompileAndRunCapturingExit(cs, Array.Empty<string>());
            stdout.ShouldContain("test \"void unions\" ... OK");
            stdout.ShouldContain("test \"optionals\" ... OK");
            stdout.ShouldContain("test \"fails\" ... FAIL");
            exit.ShouldNotBe(0);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [MemberData(nameof(All))]
    public void A_program_with_a_type_of_size_zero_does_what_zig_does(string name, string source, int exit, string output)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(source, exit, output);
    }

    /// <summary>Emit <paramref name="source"/>, compile and run it in-process, and compare what it does.</summary>
    private static void Run(string source, int exit, string output)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigzero-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, source);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path }, emit: EmitMode.File);
            var run = FixtureRunner.CompileAndRunCapturingStreams(cs, Array.Empty<string>());
            run.exit.ShouldBe(exit);
            if (exit == 0) { run.stderr.ReplaceLineEndings("\n").TrimEnd('\n').ShouldBe(output); }
        }
        finally { File.Delete(path); }
    }
}
