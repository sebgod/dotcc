#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// End-to-end runs of the zig programs of GH #484 (<see cref="ZigLayoutPrograms"/>): an enum with an inferred tag, and the
/// tag of a tagged union, take the room zig gives them. The emitted program is compiled and run in-process
/// (<see cref="FixtureRunner"/>), so no zig is needed.
/// </summary>
public class ZigLayoutRunTests
{
    /// <summary>Every program as (name, source, exit, stderr).</summary>
    public static TheoryData<string, string, int, string> All
    {
        get
        {
            var data = new TheoryData<string, string, int, string>();
            foreach (var (name, source, exit, output) in ZigLayoutPrograms.Programs)
            {
                data.Add(name, source, exit, output);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(All))]
    public void A_program_that_depends_on_a_types_size_does_what_zig_does(string name, string source, int exit, string output)
    {
        name.ShouldNotBeNullOrEmpty();
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-ziglayout-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, source);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path }, emit: EmitMode.File);
            var run = FixtureRunner.CompileAndRunCapturingStreams(cs, Array.Empty<string>());
            run.exit.ShouldBe(exit);
            run.stderr.ReplaceLineEndings("\n").TrimEnd('\n').ShouldBe(output);
        }
        finally { File.Delete(path); }
    }
}
