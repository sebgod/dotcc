#nullable enable

using System;
using System.IO;

namespace DotCC.Libc;

/// <summary>
/// The <c>v…printf</c> family (C11 7.21.6.8 to 7.21.6.14): the printf family with its arguments in a
/// <c>va_list</c>. The fluent builders take each argument at its static type from the call site; here the
/// types come from the format instead, as C's own implementation reads them: each conversion takes the next
/// argument at the type its length modifier and specifier name. CPython's <c>PyOS_snprintf</c> and
/// <c>PyErr_Format</c> reach every formatted message through these.
/// </summary>
public static unsafe partial class Libc
{
    /// <summary><c>vfprintf(stream, fmt, ap)</c>: <c>fprintf</c> with its arguments taken from <paramref name="ap"/>.
    /// Returns the bytes written.</summary>
    public static int vfprintf(FILE* stream, byte* fmt, VaList ap) => VFormat(WriterFor(stream), fmt, ap);

    /// <summary><c>vprintf(fmt, ap)</c> is <c>vfprintf(stdout, fmt, ap)</c>.</summary>
    public static int vprintf(byte* fmt, VaList ap) => vfprintf(stdout, fmt, ap);

    /// <summary><c>vsnprintf(dst, n, fmt, ap)</c>: <c>snprintf</c> with its arguments taken from
    /// <paramref name="ap"/>. At most <paramref name="n"/> - 1 bytes are stored, NUL-terminated (nothing when
    /// <paramref name="n"/> is 0); returns the length the whole output would have had.</summary>
    public static int vsnprintf(byte* dst, ulong n, byte* fmt, VaList ap)
    {
        var bytes = VFormatBytes(fmt, ap);
        if (n > 0)
        {
            var keep = (int)Math.Min((ulong)bytes.Length, n - 1);
            for (var i = 0; i < keep; i++) { dst[i] = bytes[i]; }
            dst[keep] = 0;
        }
        return bytes.Length;
    }

    /// <summary><c>vsprintf(dst, fmt, ap)</c>: <c>sprintf</c> with its arguments taken from <paramref name="ap"/>.</summary>
    public static int vsprintf(byte* dst, byte* fmt, VaList ap)
    {
        var bytes = VFormatBytes(fmt, ap);
        for (var i = 0; i < bytes.Length; i++) { dst[i] = bytes[i]; }
        dst[bytes.Length] = 0;
        return bytes.Length;
    }

    /// <summary>The bytes <paramref name="fmt"/> formats to, as <see cref="SprintfBuilder.Done"/> stores them: one
    /// byte per char (ISO-8859-1), the byte values <c>%c</c> produced.</summary>
    private static byte[] VFormatBytes(byte* fmt, VaList ap)
    {
        var buf = new StringWriter();
        VFormat(buf, fmt, ap);
        return System.Text.Encoding.Latin1.GetBytes(buf.ToString());
    }

    /// <summary>Write <paramref name="fmt"/> to <paramref name="writer"/>, its conversions filled from the
    /// arguments left in <paramref name="ap"/>: they are recorded as they are on a <see cref="PrintfBuilder"/>,
    /// whose conversions read each at the type it names.</summary>
    private static int VFormat(TextWriter writer, byte* fmt, VaList ap)
    {
        var builder = new PrintfBuilder(writer, fmt);
        while (ap.TryNext(out var arg)) { builder = builder.ArgVa(arg); }
        return builder.Done();
    }
}
