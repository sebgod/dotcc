#nullable enable

using System;
using System.IO;
using System.Linq;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// How the work of a compile grows with the program. Each shape here once cost twice as much, or five times, with every
/// level: a chain of conditions whose operands need statements (GH #423).
/// A program twice as deep may cost twice as much, not the square.
/// The measure is what the compiling thread allocates, which does not depend on how busy the machine is.
/// </summary>
[Collection("ZigFrontend")]
public sealed class CompileCostTests
{
    /// <summary>Compile <paramref name="files"/> (name and text, the program first) to its own code only.</summary>
    private static string Emit(params (string Name, string Text)[] files)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dotcc-cost-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var (name, text) in files) { File.WriteAllText(Path.Combine(dir, name), text); }
            return Compiler.EmitCSharp(new[] { Path.Combine(dir, files[0].Name) }, emit: EmitMode.Translation);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>A program of <paramref name="depth"/> levels must cost less than three times what one of half as many does.</summary>
    private static void ShouldNotExplode(int depth, Func<int, (string, string)[]> program)
    {
        Emit(program(2)); // what a first compile allocates once
        var half = Cost(program(depth / 2));
        Cost(program(depth)).ShouldBeLessThan(3 * half);

        static long Cost((string, string)[] files)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            Emit(files);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    [Theory]
    [InlineData("&&")]
    [InlineData("||")]
    public void A_chain_of_conditions_that_need_statements_does_not_double_the_work(string op) =>
        ShouldNotExplode(18, n => [("main.c", $$"""
            void fail(void) {}
            int f(int i, int n) { if ({{string.Join($" {op} ", Enumerable.Range(0, n).Select(k => $"(i < n + {k} ? 1 : (fail(), 0))"))}}) return 1; return 0; }
            int main(void) { return f(1, 0); }
            """)]);
}
