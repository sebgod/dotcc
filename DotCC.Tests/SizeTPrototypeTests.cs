#nullable enable

using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// <c>&lt;string.h&gt;</c> takes and returns <c>size_t</c> (dotcc's <c>ulong</c>), so an
/// <c>int</c> count is converted at the call and a function pointer to one of its
/// functions has the C signature. End-to-end in the <c>string-h-size-t/</c> fixture.
/// </summary>
public sealed class SizeTPrototypeTests
{
    /// <summary>Emits the C# for one C source.</summary>
    private static string Emit(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-szt-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void An_int_count_is_cast_to_ulong_at_the_call()
    {
        Emit("""
            #include <string.h>
            int main(void) { char a[8], b[8] = "abc"; int n = 4; memcpy(a, b, n); return a[0]; }
            """).ShouldContain("(ulong)(n)");
    }

    [Fact]
    public void A_function_pointer_to_strlen_returns_ulong()
    {
        Emit("""
            #include <string.h>
            int main(void) { size_t (*f)(const char *) = strlen; return (int)f("ab"); }
            """).ShouldContain("delegate*<byte*, ulong>");
    }
}
