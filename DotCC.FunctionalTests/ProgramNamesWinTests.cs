using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using DotCC;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// A program that defines a function or object named like a runtime member gets its own, as a
/// C linker prefers the program's symbol over the C library's, also where the call crosses the
/// program's classes: past <c>Compiler.FunctionsPerClass</c> functions the program continues in
/// <c>DotCcProgram2</c>, and a call from <c>DotCcProgram</c> into it reached both the program's
/// function and <c>Libc</c>'s through <c>using static</c> (CS0121; CPython's pthread stubs hit
/// it). The program's classes now sit in the <c>DotCcUser</c> namespace with their own imports.
/// </summary>
public sealed class ProgramNamesWinTests
{
    [Fact]
    public void A_program_function_named_like_a_runtime_one_wins_across_classes()
    {
        var n = Compiler.FunctionsPerClass + 2;
        var src = new StringBuilder("#include <stdio.h>\n");
        // External, so each one is emitted; main calls the last two, which land in DotCcProgram2.
        for (var i = 0; i < n - 2; i++) { src.Append($"int f{i}(void) {{ return {i % 7}; }}\n"); }
        // Named like the runtime's <string.h> and <ctype.h> functions, defined by the program.
        src.Append("unsigned long strlen(const char *s) { (void)s; return 1000; }\n");
        src.Append("int toupper(int c) { return c + 1; }\n");
        // An object named like a runtime member too.
        src.Append("int M_PI = 3;\n");
        src.Append("int main(void) { printf(\"%lu %d %d %d\\n\", strlen(\"abc\"), toupper('a'), M_PI, f0() + f1()); return 0; }\n");
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-names-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, src.ToString());
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { path }, emit: EmitMode.Csproj);
            emitted.ShouldContain("static class DotCcProgram2");
            FixtureRunner.CompileAndRun(emitted, Array.Empty<string>()).TrimEnd().ShouldBe("1000 98 3 1");
        }
        finally { File.Delete(path); }
    }

    /// <summary>What types are called in the C# around a program and in the runtime, by .NET and by dotcc, and every name with a
    /// meaning there (<see cref="EmitHelpers.TakenNames"/>): some 2,000. <c>FILE</c> is a type of every C program.</summary>
    private static List<string> NamesAroundAProgram() =>
        CSharpSyntaxTree.ParseText(Emit(".c", "int main(void) { return 0; }") + Compiler.RuntimeBlock(RuntimePieces.All))
            .GetRoot(TestContext.Current.CancellationToken).DescendantTokens()
            .Where(t => t.IsKind(SyntaxKind.IdentifierToken)).Select(t => t.ValueText).Where(name => char.IsUpper(name[0]))
            .Concat(EmitHelpers.TakenNames).Except(["FILE"]).Distinct().Order(StringComparer.Ordinal).ToList();

    /// <summary>A program has each of those names for a type, a member and a function or an object. It is compiled as a user gets
    /// it, in one file with the runtime, where the runtime would look at the program's names if it found none of its own
    /// (GH #644).</summary>
    [Fact]
    public void A_c_program_may_use_every_name_that_occurs_around_it()
    {
        var names = NamesAroundAProgram();
        names.Count.ShouldBeGreaterThan(1500);
        var (declarations, checks) = (new StringBuilder(), new StringBuilder());
        for (var i = 0; i < names.Count; i++)
        {
            // A member with the name of its struct is another matter.
            var (name, member) = (names[i], names[(i + 1) % names.Count]);
            declarations.Append($"struct {name} {{ int {member}; }};\n");
            declarations.Append(i % 2 == 0 ? $"static int {name}(struct {name} x) {{ return x.{member}; }}\n" : $"int {name} = {i};\n");
            checks.Append($"{{ struct {name} v = {{ {i} }}; good += {(i % 2 == 0 ? $"{name}(v)" : name)} == v.{member}; }}\n");
        }
        Run(Emit(".c", $"{declarations}int main(void) {{ int good = 0;\n{checks}return good == {names.Count} ? 42 : 1; }}\n"));
    }

    /// <summary>As <see cref="A_c_program_may_use_every_name_that_occurs_around_it"/>. In zig a type, a function and a variable of
    /// a file cannot share a name.</summary>
    [Fact]
    public void A_zig_program_may_use_every_name_that_occurs_around_it()
    {
        // `_` is no name in zig.
        var names = NamesAroundAProgram().Except(["_"]).ToList();
        var (declarations, checks) = (new StringBuilder(), new StringBuilder());
        for (var i = 0; i < names.Count; i++)
        {
            var (name, member) = (names[i], names[(i + 1) % names.Count]);
            declarations.Append((i % 3) switch
            {
                0 => $"const {name} = struct {{ {member}: u32 }};\n",
                1 => $"fn {name}(x: u32) u32 {{ return x + 1; }}\n",
                _ => $"var {name}: u32 = {i};\n",
            });
            checks.Append((i % 3) switch
            {
                0 => $"    {{ const v: {name} = .{{ .{member} = {i} }}; good += @intFromBool(v.{member} == {i}); }}\n",
                1 => $"    good += @intFromBool({name}({i}) == {i + 1});\n",
                _ => $"    good += @intFromBool({name} == {i});\n",
            });
        }
        Run(Emit(".zig", $"{declarations}pub fn main() u8 {{\n    var good: u32 = 0;\n{checks}    return if (good == {names.Count}) 42 else 1;\n}}\n"));
    }

    /// <summary>What the compiler calls by name of the library's without a method behind it: C11's generic functions, the macros of
    /// <c>&lt;stdarg.h&gt;</c>, <c>setjmp</c>.</summary>
    private static readonly string[] Macros =
    [
        "atomic_load", "atomic_store", "atomic_init", "atomic_exchange", "atomic_fetch_add", "atomic_fetch_sub", "atomic_fetch_or",
        "atomic_fetch_and", "atomic_fetch_xor", "atomic_compare_exchange_strong", "atomic_compare_exchange_weak",
        "atomic_flag_test_and_set", "atomic_flag_clear", "atomic_thread_fence", "atomic_signal_fence", "atomic_is_lock_free",
        "atomic_load_explicit", "va_start", "va_end", "va_copy", "setjmp",
    ];

    /// <summary>A program without a header has its own function of every name that the library has one of, some 700, and each call
    /// is of that one (GH #656). External ones and <c>static</c> ones in turn.</summary>
    [Fact]
    public void A_c_program_may_define_every_function_of_the_library_itself()
    {
        var names = typeof(DotCC.Libc.Libc).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(m => m.Name)
            .Where(name => !name.Contains('<')).Concat(Macros).Distinct().Order(StringComparer.Ordinal).ToList();
        names.Count.ShouldBeGreaterThan(700);
        var (functions, calls) = (new StringBuilder(), new StringBuilder());
        for (var i = 0; i < names.Count; i++)
        {
            functions.Append($"{(i % 2 == 0 ? "static " : "")}int {names[i]}(int x) {{ return x + {i}; }}\n");
            calls.Append($"good += {names[i]}({i % 7}) == {i % 7 + i};\n");
        }
        FixtureRunner.CompileAndRunCapturingStreams(Emit(".c", $"{functions}int main(void) {{ int good = 0;\n{calls}return good == {names.Count} ? 42 : 1; }}\n"), [])
            .ShouldBe(("", "", 42));
    }

    private static void Run(string program) =>
        FixtureRunner.CompileAndRunCapturingStreams(program, [], whole: true).ShouldBe(("", "", 42));

    private static string Emit(string extension, string source)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-names-{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, source);
        try { return Compiler.EmitCSharp([path], emit: EmitMode.Csproj); }
        finally { File.Delete(path); }
    }
}
