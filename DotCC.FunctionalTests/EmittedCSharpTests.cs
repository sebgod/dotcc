#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// That the functional tests compile the runtime once for all programs (<see cref="EmittedCSharp"/>, GH #641) makes no
/// difference to any of them.
/// </summary>
public sealed class EmittedCSharpTests
{
    private static string Emit(string source)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-emitted-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, source);
        try { return Compiler.EmitCSharp(new[] { path }, emit: EmitMode.Csproj); }
        finally { File.Delete(path); }
    }

    /// <summary>How many assemblies the program <paramref name="source"/> is: two when the runtime is one of its own.</summary>
    private static int Assemblies(string source)
    {
        var context = new AssemblyLoadContext($"dotcc-emitted-{Guid.NewGuid():N}", isCollectible: false);
        EmittedCSharp.LoadProgram(Emit(source), context, []);
        return context.Assemblies.Count();
    }

    [Theory]
    [InlineData("int main(void) { return 0; }")]
    [InlineData("#include <pthread.h>\nint main(void) { return pthread_equal(pthread_self(), pthread_self()) ? 0 : 1; }")]
    [InlineData("#include <Python.h>\nint main(void) { return Py_IsInitialized(); }")]
    public void A_program_is_compiled_without_the_runtime_that_it_ends_with(string source) =>
        Assemblies(source).ShouldBe(Environment.GetEnvironmentVariable(EmittedCSharp.WholeProgramsEnv) == "1" ? 1 : 2);

    [Fact]
    public void A_program_finds_the_runtime_as_it_is_at_the_start()
    {
        // The stream stays open, so a second program over the same runtime would get the next number.
        var program = Emit("#include <stdio.h>\nint main(void) { printf(\"%d\\n\", fileno(tmpfile())); return 0; }");
        var first = FixtureRunner.CompileAndRun(program, []);
        FixtureRunner.CompileAndRun(program, []).ShouldBe(first);
    }
}
