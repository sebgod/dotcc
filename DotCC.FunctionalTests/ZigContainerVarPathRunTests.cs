#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// End-to-end runs of the zig programs of GH #453 (<see cref="ZigContainerVarPathPrograms"/>): a container's
/// <c>var</c> is found through any path that names its container. The emitted program is compiled and run in-process
/// (<see cref="FixtureRunner"/>), so no zig is needed.
/// </summary>
public class ZigContainerVarPathRunTests
{
    /// <summary>Every single-file program as (name, source, exit).</summary>
    public static TheoryData<string, string, int> All
    {
        get
        {
            var data = new TheoryData<string, string, int>();
            foreach (var (name, source, exit) in ZigContainerVarPathPrograms.Programs)
            {
                data.Add(name, source, exit);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(All))]
    public void A_container_var_named_through_a_path_does_what_zig_does(string name, string source, int exit)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(("main.zig", source), exit);
    }

    [Fact]
    public void A_container_var_of_another_module_is_found_through_its_path() =>
        Run(("main.zig", ZigContainerVarPathPrograms.TwoFileMain), ZigContainerVarPathPrograms.TwoFileExit,
            ("m.zig", ZigContainerVarPathPrograms.TwoFileModule));

    [Fact]
    public void A_container_var_behind_a_module_re_export_is_found_through_its_path() =>
        Run(("main.zig", ZigContainerVarPathPrograms.ReexportMain), ZigContainerVarPathPrograms.ReexportExit,
            ("m.zig", ZigContainerVarPathPrograms.ReexportModule), ("n.zig", ZigContainerVarPathPrograms.ReexportedModule));

    [Fact]
    public void A_var_in_the_body_of_another_modules_enum_is_found_through_its_path() =>
        Run(("main.zig", ZigContainerVarPathPrograms.EnumMain), ZigContainerVarPathPrograms.EnumExit,
            ("m.zig", ZigContainerVarPathPrograms.EnumModule), ("n.zig", ZigContainerVarPathPrograms.EnumReexportedModule));

    /// <summary>Write the root and its siblings into a folder of their own, emit from the root, compile and run it
    /// in-process, and compare the exit code.</summary>
    private static void Run((string Name, string Source) root, int exit, params (string Name, string Source)[] siblings)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dotcc-zigvarpath-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var other in siblings) { File.WriteAllText(Path.Combine(dir, other.Name), other.Source); }
            var rootPath = Path.Combine(dir, root.Name);
            File.WriteAllText(rootPath, root.Source);
            var cs = Compiler.EmitCSharp(new[] { rootPath }, emit: EmitMode.File);
            var run = FixtureRunner.CompileAndRunCapturingStreams(cs, Array.Empty<string>());
            run.exit.ShouldBe(exit);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
