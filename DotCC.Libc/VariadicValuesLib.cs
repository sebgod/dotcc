#nullable enable

using System.Runtime.CompilerServices;

namespace DotCC.Libc;

/// <summary>
/// The library's variadic functions in C's own shape, the fixed parameters and then <c>params VaArg[]</c>, for a pointer
/// to one (GH #462): <c>int (*out)(const char *, ...) = printf;</c>. A pointer to a variadic function has the type
/// <c>delegate*&lt;…, VaArg[], int&gt;</c> in C#, and <c>&amp;printf</c> picks the overload of that type.
/// </summary>
/// <remarks>
/// A direct call does not come here. The compiler writes one of the <c>printf</c> or <c>scanf</c> family as a builder,
/// which has the same name and only the fixed parameters, and C# prefers that normal form to an expanded <c>params</c>.
/// <c>open</c> and <c>fcntl</c> have fixed overloads too, and the forms here have a lower overload priority, so a direct
/// call picks among those alone. A call through the pointer has no static argument types, so the format says what each
/// argument is, as it does for the <c>v…printf</c> family: a <c>%s</c> of a wide format takes a narrow string there, as
/// C has it (<c>%ls</c> takes the wide one).
/// </remarks>
public static unsafe partial class Libc
{
    /// <summary><c>printf</c> behind a pointer.</summary>
    public static int printf(byte* fmt, params VaArg[] va) => fprintf(stdout, fmt, va);

    /// <summary><c>fprintf</c> behind a pointer.</summary>
    public static int fprintf(FILE* stream, byte* fmt, params VaArg[] va) => vfprintf(stream, fmt, new VaList(va));

    /// <summary><c>sprintf</c> behind a pointer.</summary>
    public static int sprintf(byte* dst, byte* fmt, params VaArg[] va) => vsprintf(dst, fmt, new VaList(va));

    /// <summary><c>snprintf</c> behind a pointer.</summary>
    public static int snprintf(byte* dst, ulong n, byte* fmt, params VaArg[] va) => vsnprintf(dst, n, fmt, new VaList(va));

    /// <summary><c>wprintf</c> behind a pointer.</summary>
    public static int wprintf(char* fmt, params VaArg[] va) => fwprintf(stdout, fmt, va);

    /// <summary><c>fwprintf</c> behind a pointer.</summary>
    public static int fwprintf(FILE* stream, char* fmt, params VaArg[] va) =>
        VFormat(new PrintfBuilder(stream, fmt), new VaList(va));

    /// <summary><c>swprintf</c> behind a pointer.</summary>
    public static int swprintf(char* s, ulong n, char* fmt, params VaArg[] va) =>
        VFormat(new PrintfBuilder(s, (int)System.Math.Min(n, int.MaxValue), fmt), new VaList(va));

    /// <summary><c>scanf</c> behind a pointer.</summary>
    public static int scanf(byte* fmt, params VaArg[] va) => fscanf(stdin, fmt, va);

    /// <summary><c>fscanf</c> behind a pointer.</summary>
    public static int fscanf(FILE* stream, byte* fmt, params VaArg[] va) => VScan(new ScanfReader(stream, fmt), va);

    /// <summary><c>sscanf</c> behind a pointer.</summary>
    public static int sscanf(byte* src, byte* fmt, params VaArg[] va) => VScan(new ScanfReader(src, fmt), va);

    /// <summary><c>wscanf</c> behind a pointer.</summary>
    public static int wscanf(char* fmt, params VaArg[] va) => fwscanf(stdin, fmt, va);

    /// <summary><c>fwscanf</c> behind a pointer.</summary>
    public static int fwscanf(FILE* stream, char* fmt, params VaArg[] va) => VScan(new ScanfReader(stream, fmt), va);

    /// <summary><c>swscanf</c> behind a pointer.</summary>
    public static int swscanf(char* src, char* fmt, params VaArg[] va) => VScan(new ScanfReader(src, fmt), va);

    /// <summary>Finish <paramref name="reader"/> with the pointers in <paramref name="va"/> as its targets. Their types are
    /// not known here, so each is recorded as a <c>void*</c>, and its conversion alone says what is stored.</summary>
    private static int VScan(ScanfReader reader, VaArg[] va)
    {
        foreach (var target in va) { reader = reader.Read((void*)target); }
        return reader.Done();
    }

    /// <summary><c>open</c> behind a pointer, and for a direct call whose mode no fixed overload takes. The mode is the
    /// first variadic argument, 0 without one.</summary>
    [OverloadResolutionPriority(-1)]
    public static int open(byte* path, int flags, params VaArg[] va) => open(path, flags, va.Length > 0 ? (int)va[0] : 0);

    /// <summary><c>fcntl</c> behind a pointer: accepted and ignored, as the fixed overloads are.</summary>
    [OverloadResolutionPriority(-1)]
    public static int fcntl(int fd, int cmd, params VaArg[] va) => 0;
}
