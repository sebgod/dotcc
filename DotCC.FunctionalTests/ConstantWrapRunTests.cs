#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// End-to-end runs of C programs whose unsigned constant arithmetic wraps (GH #391): C wraps it (C11 6.2.5p9), where
/// C# refuses a constant that overflows (CS0220), so the back end has to know each constant's value at its C type. The
/// expected output is gcc's.
/// </summary>
public class ConstantWrapRunTests
{
    /// <summary>A program that prints one <c>unsigned long</c> per expression.</summary>
    private static string Printing(params string[] expressions)
    {
        var body = "";
        foreach (var e in expressions)
        {
            body += $"    {{ unsigned long v = {e}; printf(\"%lu\\n\", v); }}\n";
        }
        return "#include <stdio.h>\nint main(void) {\n" + body + "    return 0;\n}\n";
    }

    /// <summary>Every program as (name, source, stdout).</summary>
    public static TheoryData<string, string, string> All => new()
    {
        { "32-bit", Printing("~0u / 2 * 3", "-1u / 2 * 3", "0u - (~0u / 2 * 3)"), "2147483645\n2147483645\n2147483651\n" },
        {
            "64-bit",
            Printing(
                "~0ul / 2 * 3",
                "18446744073709551615ul / 2 * 3",
                "18446744073709551615ul * 18446744073709551615ul",
                "9223372036854775808ul + 9223372036854775808ul"),
            "9223372036854775805\n9223372036854775805\n1\n0\n"
        },
        {
            "conditional, not and float cast",
            Printing(
                "(1 ? ~0u : 0u) + 2u",
                "!0 + ~0u",
                "4000000000u + (0 ? 1u : 4000000000u)",
                "(unsigned)3000000000.0 + 2000000000u"),
            "1\n0\n3705032704\n705032704\n"
        },
        {
            "operand, condition and case label",
            """
            #include <stdio.h>
            int main(void) {
                unsigned int x = 0;
                x += ~0u / 2 * 3;
                printf("%u\n", x);
                unsigned int one = 1;
                printf("%u\n", one * (~0u / 2 * 3));
                if (~0u / 2 * 3 > 5u) { printf("above\n"); }
                switch (x) {
                    case ~0u / 2 * 3: printf("case\n"); break;
                    default: printf("default\n"); break;
                }
                return 0;
            }
            """,
            "2147483645\n2147483645\nabove\ncase\n"
        },
        {
            "case labels with a pointer cast",
            """
            #include <stdio.h>
            static void pick(unsigned long x) {
                switch (x) {
                    case (unsigned long)(char *)(~0ul / 2 * 3): printf("product\n"); break;
                    case (unsigned long)(char *)(unsigned long)(~0u >> 4): printf("shifted\n"); break;
                    case (unsigned long)(char *)-1: printf("all ones\n"); break;
                    default: printf("default\n"); break;
                }
            }
            int main(void) {
                pick(9223372036854775805ul);
                pick(268435455ul);
                pick(18446744073709551615ul);
                pick(0ul);
                return 0;
            }
            """,
            "product\nshifted\nall ones\ndefault\n"
        },
        {
            "compound division by a wrapped constant",
            """
            #include <stdio.h>
            int main(void) {
                unsigned char c = 200;
                c /= ~0u / 2 * 3 + 5u;
                printf("%u\n", c);
                return 0;
            }
            """,
            "0\n"
        },
        {
            "overflow in the arm not taken",
            """
            #include <stdio.h>
            int main(void) {
                unsigned char c = (unsigned char)(1 ? 5 : 2147483647 + 1);
                printf("%u\n", c);
                return 0;
            }
            """,
            "5\n"
        },
    };

    [Theory]
    [MemberData(nameof(All))]
    public void A_wrapping_constant_has_gccs_value(string name, string source, string stdout)
    {
        name.ShouldNotBeNullOrEmpty();
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-constwrap-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, source);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path }, emit: EmitMode.File);
            FixtureRunner.CompileAndRun(cs, Array.Empty<string>()).ReplaceLineEndings("\n").ShouldBe(stdout);
        }
        finally { File.Delete(path); }
    }
}
