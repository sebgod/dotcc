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
[Collection("Console")]
public sealed class SizeTPrototypeTests
{
    /// <summary>Emits the C# for one C source, and returns what the compiler wrote to stderr.</summary>
    private static (string Code, string Diagnostics) EmitWithDiagnostics(string body)
    {
        var old = System.Console.Error;
        var errors = new StringWriter();
        System.Console.SetError(errors);
        try { return (Emit(body), errors.ToString()); }
        finally { System.Console.SetError(old); }
    }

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

    [Fact]
    public void Const_operands_are_not_discarded()
    {
        var (_, diagnostics) = EmitWithDiagnostics("""
            #include <stdio.h>
            #include <stdlib.h>
            #include <time.h>
            #include <wchar.h>
            static int cmp(const void *a, const void *b) { return 0; }
            void use(const wchar_t *w, const char *s, const time_t *t, const struct tm *tm,
                     const void *key, const void *base, FILE *f)
            {
                wchar_t out[8]; wchar_t *end; char buf[64]; struct tm res; int n;
                (void)bsearch(key, base, 0, 1, cmp);
                strftime(buf, sizeof buf, s, tm);
                gmtime(t); localtime(t); asctime(tm); ctime(t);
                gmtime_r(t, &res); localtime_r(t, &res); asctime_r(tm, buf); ctime_r(t, buf);
                wcslen(w); wcscmp(w, w); wcsncmp(w, w, 1); wcscoll(w, w); wcscpy(out, w); wcsncpy(out, w, 1);
                wcscat(out, w); wcsncat(out, w, 1); wcschr(w, 0); wcsrchr(w, 0); wcsstr(w, w);
                wcsspn(w, w); wcscspn(w, w); wcspbrk(w, w); wcstok(out, w, &end);
                wmemcpy(out, w, 1); wmemmove(out, w, 1); wmemcmp(w, w, 1); wmemchr(w, 0, 1);
                wcstol(w, &end, 10); wcstoll(w, &end, 10); wcstoul(w, &end, 10); wcstoull(w, &end, 10);
                wcstod(w, &end); wcstof(w, &end); wcstold(w, &end);
                fputws(w, f); wprintf(w); fwprintf(f, w); swprintf(out, 8, w);
                wscanf(w, &n); fwscanf(f, w, &n); swscanf(w, w, &n);
                scanf(s, &n); fscanf(f, s, &n); sscanf(s, s, &n);
            }
            int main(void) { return 0; }
            """);
        diagnostics.ShouldNotContain("discard");
    }

    [Fact]
    public void A_function_pointer_to_qsort_takes_ulong_counts()
    {
        var code = Emit("""
            #include <stdlib.h>
            int main(void)
            {
                void (*f)(void *, size_t, size_t, int (*)(const void *, const void *)) = qsort;
                f(0, 0, 1, 0);
                return 0;
            }
            """);
        code.ShouldContain("delegate*<void*, ulong, ulong, delegate*<void*, void*, int>, void>");
    }
}
