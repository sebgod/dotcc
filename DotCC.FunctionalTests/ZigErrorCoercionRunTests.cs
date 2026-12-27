#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// End-to-end runs of the zig programs of GH #433 (<see cref="ZigErrorCoercionPrograms"/>): an error value or a plain value
/// coerced to an error union at every typed place. The emitted program is compiled and run in-process
/// (<see cref="FixtureRunner"/>), so no zig is needed.
/// </summary>
public class ZigErrorCoercionRunTests
{
    /// <summary>Every program as (name, source, exit).</summary>
    public static TheoryData<string, string, int> All
    {
        get
        {
            var data = new TheoryData<string, string, int>();
            foreach (var (name, source, exit) in ZigErrorCoercionPrograms.Programs)
            {
                data.Add(name, source, exit);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(All))]
    public void A_value_at_an_error_union_place_is_coerced_as_zig_does(string name, string source, int exit)
    {
        name.ShouldNotBeNullOrEmpty();
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigerr-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, source);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path }, emit: EmitMode.File);
            FixtureRunner.CompileAndRunCapturingExit(cs, Array.Empty<string>()).exit.ShouldBe(exit);
        }
        finally { File.Delete(path); }
    }
}
