#nullable enable

using System;
using System.IO;
using System.Linq;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// End-to-end runs of the zig programs of GH #481 (<see cref="ZigElementTypePrograms"/>): a pointer, a function pointer
/// or an array as the element type of an allocator call and of <c>std.ArrayList</c>. The emitted program is compiled and
/// run in-process (<see cref="FixtureRunner"/>), so no zig is needed; an emit pin alone does not prove that the C#
/// compiles, since a pointer type argument is CS0306.
/// </summary>
public class ZigElementTypeRunTests
{
    /// <summary>Every program as (name, source, exit).</summary>
    public static TheoryData<string, string, int> All
    {
        get
        {
            var data = new TheoryData<string, string, int>();
            foreach (var (name, source, exit) in ZigElementTypePrograms.Programs.Concat(ZigElementTypePrograms.ZigMasterPrograms))
            {
                data.Add(name, source, exit);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(All))]
    public void A_program_with_a_pointer_or_array_element_type_returns_what_zig_returns(string name, string source, int exit)
    {
        name.ShouldNotBeNullOrEmpty();
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigelem-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, source);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path }, emit: EmitMode.File);
            FixtureRunner.CompileAndRunCapturingExit(cs, Array.Empty<string>()).exit.ShouldBe(exit);
        }
        finally { File.Delete(path); }
    }
}
