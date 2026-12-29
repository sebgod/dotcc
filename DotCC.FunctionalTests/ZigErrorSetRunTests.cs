#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// End-to-end runs of <see cref="ZigErrorSetPrograms"/> (GH #485, #139). The emitted program is compiled and run
/// in-process (<see cref="FixtureRunner"/>), so no zig is needed.
/// </summary>
public class ZigErrorSetRunTests
{
    /// <summary>Every program as (name, source, exit).</summary>
    public static TheoryData<string, string, int> All
    {
        get
        {
            var data = new TheoryData<string, string, int>();
            foreach (var (name, source, exit) in ZigErrorSetPrograms.Programs)
            {
                data.Add(name, source, exit);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(All))]
    public void A_program_over_error_sets_exits_as_under_zig(string name, string source, int exit)
    {
        name.ShouldNotBeNullOrEmpty();
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigset-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, source);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path }, emit: EmitMode.File);
            FixtureRunner.CompileAndRunCapturingExit(cs, Array.Empty<string>()).exit.ShouldBe(exit);
        }
        finally { File.Delete(path); }
    }
}
