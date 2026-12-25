#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// How included files are read (<see cref="MacroExpander"/>, <see cref="Compiler.IncludeResolver"/>): in place, token by
/// token, each against the macros in force there; once per compile, whatever the number of units that include them; and as
/// bytes. The expected token streams are gcc's, but for an invocation that reaches into an included file, which gcc refuses.
/// </summary>
[Collection("PreprocessorIncludeMacro")]
public sealed class IncludedFileTests
{
    /// <summary>Run <paramref name="use"/> over <paramref name="files"/> written to a fresh directory; the <c>.c</c> ones, in
    /// order, are its units.</summary>
    private static T With<T>(Func<string[], T> use, params (string Name, byte[] Text)[] files)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dotcc-included-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var (name, text) in files) { File.WriteAllBytes(Path.Combine(dir, name), text); }
            return use(files.Where(f => f.Name.EndsWith(".c")).Select(f => Path.Combine(dir, f.Name)).ToArray());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>What <c>-E</c> prints for the files, one line per unit.</summary>
    private static string[] Preprocess(params (string Name, byte[] Text)[] files) => With(units =>
    {
        using var output = new StringWriter { NewLine = "\n" };
        Compiler.Preprocess(units, output);
        return output.ToString().Split('\n').Where(line => line.Length > 0 && !line.StartsWith("# ")).Select(line => line.Trim()).ToArray();
    }, files);

    private static string[] Preprocess(params (string Name, string Text)[] files) =>
        Preprocess(files.Select(f => (f.Name, Encoding.UTF8.GetBytes(f.Text))).ToArray());

    [Fact]
    public void A_header_two_units_share_is_expanded_with_the_macros_of_each()
    {
        Preprocess(
            ("a.c", "#define NAME first\n#include \"shared.h\"\n"),
            ("b.c", "#define NAME second\n#define TWICE(x) x x\n#include \"shared.h\"\n"),
            ("shared.h", "int NAME(void);\n#ifdef TWICE\nTWICE(NAME)\n#endif\n#undef NAME\nNAME\n"))
            .ShouldBe(["int first ( void ) ; NAME", "int second ( void ) ; second second NAME"]);
    }

    /// <summary>The units share a header's tokens, and the parser writes its state on the tokens it is given: the same file
    /// twice within one expression must still be two sets of tokens.</summary>
    [Fact]
    public void A_shared_header_can_stand_twice_in_one_expression()
    {
        var cs = With(units => Compiler.EmitCSharp(units, emit: EmitMode.Translation),
            ("a.c", "int b(void);\nint main(void) { int n = 3; return (\n#include \"part.h\"\n* (\n#include \"part.h\"\n)) - b(); }\n"u8.ToArray()),
            ("b.c", "int b(void) { int n = 1; return\n#include \"part.h\"\n; }\n"u8.ToArray()),
            ("part.h", "(n - (1 - n))\n"u8.ToArray()));
        cs.ShouldContain("return (n - (1 - n)) * (n - (1 - n)) - b();");
        cs.ShouldContain("return n - (1 - n);");
    }

    /// <summary>A directive among a macro's arguments is undefined (C11 6.10.3p11); dotcc takes the file's tokens for part of
    /// them, each expanded in the file, with the macros in force there, and not again.</summary>
    [Fact]
    public void An_invocation_can_take_its_arguments_from_an_included_file()
    {
        Preprocess(
            ("main.c", """
                #define ADD(a, b) a + b
                int x = ADD(
                #include "arguments.h"
                );
                int y = ADD
                #include "parenthesized.h"
                ;
                int z = ADD
                #include "other.h"
                TWO
                """),
            ("arguments.h", "#define TWO 2\n1, TWO\n#undef TWO\n#define TWO two\n"),
            ("parenthesized.h", "(3, 4) + ADD(5, 6)\n"),
            ("other.h", "; ADD\n"))
            .ShouldBe(["int x = 1 + 2 ; int y = 3 + 4 + 5 + 6 ; int z = ADD ; ADD two"]);
    }

    [Fact]
    public void A_header_that_includes_itself_without_a_guard_is_an_error()
    {
        Should.Throw<CompileException>(() => Preprocess(("main.c", "#include \"loop.h\"\n"), ("loop.h", "int x;\n#include \"loop.h\"\n")))
            .Message.ShouldBe("loop.h:2: fatal error: #include of 'loop.h' is nested 200 files deep");
    }

    [Fact]
    public void File_and_line_are_the_included_files_inside_it_and_the_includers_after_it()
    {
        Preprocess(
            ("main.c", "#include \"inner.h\"\n__FILE__ __LINE__\n#line 40 \"other.c\"\n#include \"inner.h\"\n__FILE__ __LINE__\n"),
            ("inner.h", "\n__FILE__ __LINE__\n"))
            .ShouldBe(["\"inner.h\" 2 \"main.c\" 2 \"inner.h\" 2 \"other.c\" 41"]);
    }

    /// <summary>A unit with <c>-I</c> directories of its own searches them, and still reads nothing a second time.</summary>
    [Fact]
    public void The_resolvers_of_one_compile_share_the_files_and_not_the_search_order()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dotcc-included-{Guid.NewGuid():N}");
        try
        {
            foreach (var (dir, name) in new[] { ("one", "config.h"), ("two", "config.h"), ("two", "both.h") })
            {
                Directory.CreateDirectory(Path.Combine(root, dir));
                File.WriteAllText(Path.Combine(root, dir, name), dir);
            }
            var program = Compiler.BuildIncludeResolver([Path.Combine(root, "one"), Path.Combine(root, "two")], severalUnits: true);
            var unit = program.Over([Path.Combine(root, "two")]);
            string Read(Compiler.IncludeResolver resolver, string name)
            {
                var file = resolver.Resolve(name, isAngle: true, includerDir: null).ShouldNotBeNull();
                resolver.TryRead(file, name, out var text, out _).ShouldBeTrue();
                return Encoding.UTF8.GetString(text.Span);
            }

            Read(program, "config.h").ShouldBe("one");
            Read(unit, "config.h").ShouldBe("two");
            Read(program, "both.h").ShouldBe("two");
            unit.SharesTokens.ShouldBeTrue();
            File.Delete(Path.Combine(root, "two", "both.h"));
            Read(unit, "both.h").ShouldBe("two");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("utf-8", true)]
    [InlineData("utf-16", true)]
    [InlineData("utf-32", true)]
    [InlineData("latin1", false)]
    public void A_file_is_read_in_the_encoding_it_has(string encoding, bool mark)
    {
        var e = Encoding.GetEncoding(encoding);
        byte[] File(string text) => [.. mark ? e.GetPreamble() : [], .. e.GetBytes(text)];
        Preprocess(("main.c", File("#include \"café.h\"\n/* déjà vu */ int b;\n".Replace("café", "cafe"))), ("cafe.h", File("int a; // à la carte\n")))
            .ShouldBe(["int a ; int b ;"]);
    }

    [Fact]
    public void A_line_continuation_is_spliced_whatever_the_line_ending()
    {
        Preprocess(("main.c", "int a\\\nb = 1;\r\n#define N 1 + \\\r\n 2\r\nchar c = '\\\\';\r\n// one \\\n line\nN \\"))
            .ShouldBe(["int ab = 1 ; char c = '\\\\' ; 1 + 2 \\"]);
    }
}
