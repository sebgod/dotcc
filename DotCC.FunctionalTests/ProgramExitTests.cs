#nullable enable

using System;
using System.IO;
using System.Linq;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// What the end of a C program leaves on disk (GH #397): the output its open streams still buffer is written when
/// <c>main</c> returns (C11 5.1.2.2.3, 7.22.4.4p4), after the <c>atexit</c> functions, which may write some more, and the
/// files <c>tmpfile</c> made are gone. Not a fixture, since a fixture only sees the program's stdout. <c>exit</c> does the
/// same through the same <c>Libc.RunAtExit</c>, but would end the test host.
/// </summary>
public sealed class ProgramExitTests
{
    /// <summary>Run the C program <paramref name="source"/> with a fresh folder as its <c>argv[1]</c>, hand that folder to
    /// <paramref name="check"/> once the program has ended, and return the program's stdout.</summary>
    private static string RunInFolder(string source, Action<string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dotcc-exit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "main.c");
            File.WriteAllText(path, source);
            var emitted = Compiler.EmitCSharp(new[] { path }, emit: EmitMode.Csproj);
            var (stdout, exit) = FixtureRunner.CompileAndRunCapturingExit(emitted, new[] { dir.Replace('\\', '/') });
            exit.ShouldBe(0);
            check(dir);
            return stdout;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>Read a file the ended program may still hold open: its process is this one.</summary>
    private static string ReadShared(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    [Fact]
    public void Returning_from_main_writes_out_the_open_files()
    {
        RunInFolder("""
            #include <stdio.h>
            #include <stdlib.h>
            static char dir[512], path[600];
            static FILE *log_file;
            static FILE *in_dir(const char *name) { snprintf(path, sizeof path, "%s/%s", dir, name); return fopen(path, "w"); }
            static void last_words(void) { fputs("bye\n", log_file); fputs("late\n", in_dir("late.txt")); }
            int main(int argc, char **argv)
            {
                snprintf(dir, sizeof dir, "%s", argv[1]);
                fputs("tail\n", in_dir("plain.txt"));
                log_file = in_dir("log.txt");
                fprintf(log_file, "%d\n", 42);
                atexit(last_words);
                return 0;
            }
            """, dir =>
        {
            ReadShared(Path.Combine(dir, "plain.txt")).ShouldBe("tail\n");
            ReadShared(Path.Combine(dir, "log.txt")).ShouldBe("42\nbye\n");
            ReadShared(Path.Combine(dir, "late.txt")).ShouldBe("late\n");
        });
    }

    [Fact]
    public void The_end_of_the_program_removes_its_tmpfiles()
    {
        // The file has no name to ask for, so it is known by its size, a random one.
        var size = Random.Shared.Next(100_000, 10_000_000);
        long[] TempFilesOfThatSize() => Directory.EnumerateFiles(Path.GetTempPath(), "tmp*.tmp")
            .Select(file => new FileInfo(file)).Where(file => file.Exists && file.Length == size).Select(file => file.Length).ToArray();
        TempFilesOfThatSize().ShouldBeEmpty();
        var stdout = RunInFolder($$"""
            #include <stdio.h>
            int main(void)
            {
                FILE *t = tmpfile();
                if (t == NULL) { return 1; }
                for (int i = 0; i < {{size}}; i++) { fputc('x', t); }
                fflush(t);
                printf("%ld\n", ftell(t));
                return 0;
            }
            """, _ => { });
        stdout.Trim().ShouldBe(size.ToString());
        TempFilesOfThatSize().ShouldBeEmpty();
    }

    [Fact]
    public void Fflush_of_null_writes_out_every_open_file()
    {
        var stdout = RunInFolder("""
            #include <stdio.h>
            int main(int argc, char **argv)
            {
                char path[600];
                snprintf(path, sizeof path, "%s/f.txt", argv[1]);
                FILE *out = fopen(path, "w");
                fputs("abc", out);
                int before = fgetc(fopen(path, "r"));
                int rc = fflush(NULL);
                int after = fgetc(fopen(path, "r"));
                printf("%d %d %c\n", before == EOF, rc, after);
                return 0;
            }
            """, _ => { });
        stdout.Trim().ShouldBe("1 0 a");
    }
}
