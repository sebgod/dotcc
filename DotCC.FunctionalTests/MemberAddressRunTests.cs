#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// The address of a member of a null pointer (GH #682). C leaves it undefined, so no fixture has it, but what every compiler makes of
/// it is the null pointer plus the offset, and programs rely on that. The address that C#'s <c>&amp;p-&gt;m</c> takes ends in a
/// <see cref="NullReferenceException"/> there.
/// </summary>
public sealed class MemberAddressRunTests
{
    [Fact]
    public void A_null_pointer_has_member_addresses()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-ma-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, """
            #include <stdio.h>
            struct base { int kind; };
            struct derived { struct base base; struct base second; int more; char name[8]; struct base *all[2]; };
            static struct base *upcast(struct derived *d) { return &d->base; }
            /* The array is made a pointer before the test, and not used. */
            static int letters(struct derived *d) { char *name = d->name; struct base **all = d->all; if (!d) { return -1; } return name[0] + all[0]->kind; }
            static int apart(struct derived *d, struct base *second) { return (int)((char *)second - (char *)d); }
            int main(void) {
                struct derived v = { { 1 }, { 2 }, 3, "A" };
                v.all[0] = &v.second;
                printf("%d %d\n", upcast(&v)->kind, upcast(0) == 0);
                printf("%d %d\n", letters(&v), letters(0));
                printf("%d %d\n", apart(&v, &v.second), apart(0, &((struct derived *)0)->second));
                return 0;
            }
            """);
        try
        {
            var (stdout, exit) = FixtureRunner.CompileAndRunCapturingExit(Compiler.EmitCSharp(new[] { path }, emit: EmitMode.Csproj), Array.Empty<string>());
            exit.ShouldBe(0);
            stdout.ReplaceLineEndings("\n").ShouldBe("1 1\n67 -1\n4 4\n");
        }
        finally { File.Delete(path); }
    }
}
