#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// End-to-end runs of the zig programs of GH #488, #487 and #517 (<see cref="ZigFnPointerPrograms"/>): stores into and
/// calls through function pointers. The emitted program is compiled and run in-process
/// (<see cref="FixtureRunner"/>), so no zig is needed; an emit pin alone does not prove that the C# compiles.
/// </summary>
public class ZigFnPointerRunTests
{
    /// <summary>Every program as (name, source, exit).</summary>
    public static TheoryData<string, string, int> All
    {
        get
        {
            var data = new TheoryData<string, string, int>();
            foreach (var (name, source, exit) in ZigFnPointerPrograms.Programs)
            {
                data.Add(name, source, exit);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(All))]
    public void A_program_using_function_pointers_returns_what_zig_returns(string name, string source, int exit)
    {
        name.ShouldNotBeNullOrEmpty();
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigfnptr-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, source);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path }, emit: EmitMode.File);
            FixtureRunner.CompileAndRunCapturingExit(cs, Array.Empty<string>()).exit.ShouldBe(exit);
        }
        finally { File.Delete(path); }
    }
}
