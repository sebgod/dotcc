#nullable enable

using System;
using System.Globalization;
using System.Text;

namespace DotCC.Libc;

/// <summary>
/// Fluent printf-format consumer for the whole family. Each <c>Arg</c> overload only records its
/// argument, in order; <see cref="Done"/> then reads the format, formats every recorded value per
/// C99 <c>printf</c> rules (flags, width, precision, length modifier) and hands the output to the
/// destination the builder was made for. Nothing is written, and nothing read through an argument
/// pointer (the format included), before <see cref="Done"/>, so the side effects of the argument
/// expressions land before the output (C11 6.5.2.2p10, dotcc #249).
/// </summary>
/// <remarks>
/// <para>
/// The output is formatted into the units it transmits: UTF-8 bytes for the narrow functions
/// (<c>printf</c>, <c>fprintf</c>, <c>sprintf</c>, <c>snprintf</c> and their <c>v</c> forms) and
/// UTF-16 units for the wide ones (<c>wprintf</c>, <c>fwprintf</c>, <c>swprintf</c>). Widths,
/// precisions, <c>%n</c> and the count returned are in that unit. A narrow <c>%s</c> precision
/// counts bytes and may cut a character; <c>%ls</c> and <c>%lc</c> write whole characters only. A
/// wide function writes a wide stream as UTF-8 and counts wide characters.
/// </para>
/// <para>
/// Why a ref struct rather than <c>params object[]</c>: pointer types (<c>byte*</c>) can't be boxed,
/// and printf's <c>%s</c> in our lowering takes a <c>byte*</c>. The fluent shape sidesteps boxing
/// entirely. The rest of a format is a <see cref="ReadOnlySpan{T}"/>, so a literal format can be
/// handed over as <c>"…"u8</c> by safe code (<see cref="Libc.printf(ReadOnlySpan{byte})"/>): a span
/// keeps whatever it views alive and tracked, where a pointer held across the <c>Arg</c> calls would
/// need it pinned.
/// </para>
/// <para>
/// The format drives: <see cref="Done"/> walks it once and each conversion takes its arguments from
/// the recorded list. The grammar is
/// <c>%[-+ #0][width|*][.precision|.*][hh|h|l|ll|j|z|t|q|L]conv</c> with <c>conv</c> one of
/// <c>d i u o x X c s S p f F e E g G a A n %</c>. The conversion decides the sign and the length
/// modifier the width, as in C.
/// </para>
/// </remarks>
public unsafe ref struct PrintfBuilder
{
    /// <summary>The capacity of an <c>snprintf</c> whose size is 0: nothing is stored, not even
    /// the NUL, so the destination may be a null pointer (C11 7.21.6.5p2), the usual way to
    /// measure the output first.</summary>
    internal const int NoStore = -2;

    /// <summary>Where the output goes, and so which unit it is formatted in.</summary>
    private enum Sink : byte { Stream, WideStream, Bytes, Wide }

    private readonly Sink _sink;
    private Libc.FILE* _stream;       // Stream and WideStream
    private byte* _dst;               // Bytes
    private char* _wdst;              // Wide
    private int _capacity;            // Bytes: the most bytes before the NUL, -1 unbounded, NoStore. Wide: swprintf's n.
    private byte* _fmtPtr;            // a C format, measured and read only in Done (null for a span format)
    private char* _wfmtPtr;           // a wide format, measured and read only in Done (null otherwise)
    private ReadOnlySpan<byte> _fmt;  // the narrow format not consumed yet, up to (not including) its NUL
    private ReadOnlySpan<char> _wfmt; // the wide one
    private byte[] _bytes;            // the output of a narrow function
    private char[] _chars;            // the output of a wide one
    private int _len;                 // the units written so far: printf's return value (C99 7.21.6.3)
    private Rec[]? _args;             // the recorded arguments, allocated by the first Arg
    private int _n;                   // how many are recorded
    private char _high;               // the high surrogate of the last narrow %lc, waiting for its low one
    private int _highEnd;             // where that %lc's U+FFFD ends in the output, 0 when there is none

    private PrintfBuilder(Sink sink)
    {
        _sink = sink;
        _stream = null;
        _dst = null;
        _wdst = null;
        _capacity = 0;
        _fmtPtr = null;
        _wfmtPtr = null;
        _fmt = default;
        _wfmt = default;
        _bytes = Array.Empty<byte>();
        _chars = Array.Empty<char>();
        _len = 0;
        _args = null;
        _n = 0;
        _high = '\0';
        _highEnd = 0;
    }

    /// <summary>A builder for <c>fprintf</c> over the NUL-terminated format at <paramref name="fmt"/>. The format is a
    /// pointer argument like any other, so it is only measured and read in <see cref="Done"/>, after every argument has
    /// been evaluated.</summary>
    internal PrintfBuilder(Libc.FILE* stream, byte* fmt) : this(Sink.Stream)
    {
        _stream = stream;
        _fmtPtr = fmt;
    }

    /// <summary>A builder for <c>printf</c> over the format in <paramref name="fmt"/>, which ends at its first NUL as a
    /// C string does (a literal's <c>"…\0"u8</c>), or at its end.</summary>
    internal PrintfBuilder(Libc.FILE* stream, ReadOnlySpan<byte> fmt) : this(Sink.Stream)
    {
        _stream = stream;
        var nul = fmt.IndexOf((byte)0);
        _fmt = nul >= 0 ? fmt[..nul] : fmt;
    }

    /// <summary>A builder for <c>fwprintf</c> over the NUL-terminated wide format at <paramref name="wfmt"/>.</summary>
    internal PrintfBuilder(Libc.FILE* stream, char* wfmt) : this(Sink.WideStream)
    {
        _stream = stream;
        _wfmtPtr = wfmt;
    }

    /// <summary>A builder for <c>sprintf</c> and <c>snprintf</c>: <paramref name="capacity"/> is the most bytes stored
    /// before the NUL, -1 for no bound, or <see cref="NoStore"/>.</summary>
    internal PrintfBuilder(byte* dst, int capacity, byte* fmt) : this(Sink.Bytes)
    {
        _dst = dst;
        _capacity = capacity;
        _fmtPtr = fmt;
    }

    /// <summary>A builder for <c>swprintf</c>: <paramref name="capacity"/> is the size of <paramref name="dst"/> in wide
    /// characters, the NUL included.</summary>
    internal PrintfBuilder(char* dst, int capacity, char* wfmt) : this(Sink.Wide)
    {
        _wdst = dst;
        _capacity = capacity;
        _wfmtPtr = wfmt;
    }

    /// <summary>True for a wide function, whose output and format are UTF-16 units.</summary>
    private readonly bool IsWide => _sink is Sink.WideStream or Sink.Wide;

    /// <summary>The format unit <paramref name="i"/> places ahead, or 0 past its end (C's NUL).</summary>
    private readonly char At(int i) => IsWide
        ? (i < _wfmt.Length ? _wfmt[i] : '\0')
        : (i < _fmt.Length ? (char)_fmt[i] : '\0');

    /// <summary>The number of format units not consumed yet.</summary>
    private readonly int Remaining => IsWide ? _wfmt.Length : _fmt.Length;

    /// <summary>Step past <paramref name="n"/> format units.</summary>
    private void Skip(int n)
    {
        if (IsWide) { _wfmt = _wfmt[System.Math.Min(n, _wfmt.Length)..]; }
        else { _fmt = _fmt[System.Math.Min(n, _fmt.Length)..]; }
    }

    // ---- the output buffer ------------------------------------------------

    /// <summary>The next <paramref name="n"/> bytes of a narrow function's output.</summary>
    private Span<byte> ByteRoom(int n)
    {
        if (n > _bytes.Length - _len) { Array.Resize(ref _bytes, checked((int)System.Math.Max(_len + (long)n, System.Math.Min(2L * _bytes.Length, int.MaxValue / 2)))); }
        var room = _bytes.AsSpan(_len, n);
        _len += n;
        return room;
    }

    /// <summary>The next <paramref name="n"/> units of a wide function's output.</summary>
    private Span<char> CharRoom(int n)
    {
        if (n > _chars.Length - _len) { Array.Resize(ref _chars, checked((int)System.Math.Max(_len + (long)n, System.Math.Min(2L * _chars.Length, int.MaxValue / 2)))); }
        var room = _chars.AsSpan(_len, n);
        _len += n;
        return room;
    }

    /// <summary>Append <paramref name="n"/> copies of the ASCII character <paramref name="c"/>.</summary>
    private void Fill(char c, int n)
    {
        if (n <= 0) { return; }
        if (IsWide) { CharRoom(n).Fill(c); }
        else { ByteRoom(n).Fill((byte)c); }
    }

    /// <summary>Append ASCII text: a number, <c>(nil)</c>.</summary>
    private void PutAscii(ReadOnlySpan<char> s)
    {
        if (IsWide) { s.CopyTo(CharRoom(s.Length)); return; }
        var room = ByteRoom(s.Length);
        for (var i = 0; i < s.Length; i++) { room[i] = (byte)s[i]; }
    }

    /// <summary>Append UTF-8 text: a narrow function takes the bytes as they are, a wide one decodes them.</summary>
    private void PutUtf8(ReadOnlySpan<byte> s)
    {
        if (!IsWide) { s.CopyTo(ByteRoom(s.Length)); return; }
        Encoding.UTF8.GetChars(s, CharRoom(Encoding.UTF8.GetCharCount(s)));
    }

    /// <summary>Append wide text: a wide function takes the units as they are (a lone surrogate included), a narrow one
    /// encodes them.</summary>
    private void PutUtf16(scoped ReadOnlySpan<char> s)
    {
        if (IsWide) { s.CopyTo(CharRoom(s.Length)); return; }
        Encoding.UTF8.GetBytes(s, ByteRoom(Encoding.UTF8.GetByteCount(s)));
    }

    /// <summary>Lay UTF-8 text out in the spec's field. Text is padded with spaces only.</summary>
    private void TextField(ReadOnlySpan<byte> s, Spec spec)
    {
        var fill = spec.Width - (IsWide ? Encoding.UTF8.GetCharCount(s) : s.Length);
        if (!spec.Left) { Fill(' ', fill); }
        PutUtf8(s);
        if (spec.Left) { Fill(' ', fill); }
    }

    /// <summary>Lay wide text out in the spec's field, as <see cref="TextField(ReadOnlySpan{byte}, Spec)"/> does.</summary>
    private void TextField(scoped ReadOnlySpan<char> s, Spec spec)
    {
        var fill = spec.Width - (IsWide ? s.Length : Encoding.UTF8.GetByteCount(s));
        if (!spec.Left) { Fill(' ', fill); }
        PutUtf16(s);
        if (spec.Left) { Fill(' ', fill); }
    }

    /// <summary>Lay a number's text <paramref name="s"/> out in the spec's field: spaces after it under <c>-</c>, else
    /// zeros after its first <paramref name="head"/> characters (the sign or <c>0x</c>) under <c>0</c>, else spaces
    /// before it.</summary>
    private void Field(string s, int head, Spec spec)
    {
        var fill = spec.Width - s.Length;
        if (spec.Left) { PutAscii(s); Fill(' ', fill); }
        else if (spec.Zero && fill > 0) { PutAscii(s.AsSpan(0, head)); Fill('0', fill); PutAscii(s.AsSpan(head)); }
        else { Fill(' ', fill); PutAscii(s); }
    }

    /// <summary>
    /// Parsed printf conversion spec. <see cref="Width"/> = -1 and
    /// <see cref="Precision"/> = -1 mean "unspecified".
    /// </summary>
    private struct Spec
    {
        public char Conv;
        public int Width;
        public int Precision;
        public bool StarWidth;       // the width is the next argument (`*`)
        public bool StarPrecision;   // the precision is the next argument (`.*`)
        public int Size;             // the integer width the length modifier names: 8, 16 or 64; 0 is none (or `L`)
        public bool Left;
        public bool Zero;
        public bool Plus;
        public bool Space;
        public bool Alt;             // the `#` flag (e.g. %#o forces a leading 0)
    }

    /// <summary>The C99 <c>%a</c> digits of a finite <paramref name="v"/> that is not negative (e.g.
    /// <c>0x1.921fb54442d18p+1</c> for pi), in lowercase. Without a precision they are exact, which is what
    /// Lua's <c>quotefloat</c> needs for <c>%q</c>; a precision rounds ties to even, as glibc does.</summary>
    private static string HexDigits(double v, int precision)
    {
        const ulong fraction = 0x000F_FFFF_FFFF_FFFF;
        var bits = BitConverter.DoubleToUInt64Bits(v);
        var biased = (int)((bits >> 52) & 0x7FF);
        // The leading hex digit is the implicit bit: 0 for zero and for a subnormal, whose exponent is the least.
        var m = (bits & fraction) | (biased == 0 ? 0 : 1UL << 52);
        var exp = v == 0 ? 0 : biased == 0 ? -1022 : biased - 1023;
        if (precision is >= 0 and < 13)
        {
            var drop = 52 - 4 * precision;
            var kept = m >> drop;
            var rest = m & ((1UL << drop) - 1);
            var half = 1UL << (drop - 1);
            if (rest > half || (rest == half && (kept & 1) != 0)) { kept++; }
            m = kept << drop;
        }
        var ci = CultureInfo.InvariantCulture;
        var digits = (m & fraction).ToString("x13", ci);
        if (precision < 0) { digits = digits.TrimEnd('0'); }
        else if (precision < 13) { digits = digits[..precision]; }
        else { digits = digits.PadRight(precision, '0'); }
        var point = digits.Length > 0 ? "." : "";
        return "0x" + (m >> 52).ToString("x", ci) + point + digits + (exp >= 0 ? "p+" : "p") + exp.ToString(ci);
    }

    /// <summary>One recorded argument's value as a 64-bit integer: an integer's bits, a pointer's address, a floating
    /// value converted (as <c>%d</c> of a <c>double</c> has always printed it).</summary>
    private static long IntegerBits(in Rec r) => r.Kind switch
    {
        'd' => (int)BitConverter.Int64BitsToDouble(r.A),
        'F' => Float128.ToInt64(Quad(r)),
        _ => r.A,
    };

    /// <summary>The <c>_Float128</c> an <c>F</c> record holds.</summary>
    private static Float128 Quad(in Rec r)
    {
        var bits = new System.UInt128(unchecked((ulong)r.B), unchecked((ulong)r.A));
        return System.Runtime.CompilerServices.Unsafe.BitCast<System.UInt128, Float128>(bits);
    }

    /// <summary>Format one argument under a conversion spec whose <c>*</c>s are already filled in.</summary>
    private void Convert(in Rec r, Spec spec)
    {
        switch (spec.Conv)
        {
            case 'd': case 'i': case 'u': case 'o': case 'x': case 'X':
                FormatInteger(r, spec);
                break;
            case 'c':
                FormatChar(r, spec);
                break;
            case 's': case 'S':
                FormatString(r, spec);
                break;
            case 'p':
                FormatPointer(r, spec);
                break;
            case 'n':
                StoreCount(r, spec);
                break;
            default:
                FormatFloating(r, spec);
                break;
        }
    }

    /// <summary>The one integer formatter, for <c>d i u o x X</c> over every integer argument (C11 7.21.6.1). The
    /// conversion decides the sign and the length modifier the width: <c>hh</c> and <c>h</c> narrow the value first,
    /// and with no modifier a 64-bit argument keeps its 64 bits. The precision is the least number of digits.</summary>
    private void FormatInteger(in Rec r, Spec spec)
    {
        var signed = spec.Conv is 'd' or 'i';
        var size = spec.Size != 0 ? spec.Size : r.Kind is 'i' or 'v' or 'd' ? 32 : 64;
        System.UInt128 magnitude;
        var negative = false;
        if (r.Kind == 'H' && size >= 64)
        {
            // A zig comptime_int beyond the 64-bit range is the value it is.
            var wide = new System.Int128(unchecked((ulong)r.B), unchecked((ulong)r.A));
            negative = signed && wide < 0;
            magnitude = unchecked((System.UInt128)(negative ? -wide : wide));
        }
        else if (signed)
        {
            var bits = IntegerBits(r);
            long v = size switch { 8 => unchecked((sbyte)bits), 16 => unchecked((short)bits), 32 => unchecked((int)bits), _ => bits };
            negative = v < 0;
            magnitude = negative ? unchecked((ulong)-v) : (ulong)v;
        }
        else
        {
            var bits = unchecked((ulong)IntegerBits(r));
            magnitude = size switch { 8 => unchecked((byte)bits), 16 => unchecked((ushort)bits), 32 => unchecked((uint)bits), _ => bits };
        }

        var ci = CultureInfo.InvariantCulture;
        var digits = spec.Precision == 0 && magnitude == 0 ? "" : spec.Conv switch
        {
            'x' => magnitude.ToString("x", ci),
            'X' => magnitude.ToString("X", ci),
            'o' => Octal(magnitude),
            _ => magnitude.ToString(ci),
        };
        if (spec.Precision > digits.Length) { digits = digits.PadLeft(spec.Precision, '0'); }
        // `#` gives octal one leading 0, and a hex value that is not zero its 0x.
        if (spec.Alt && spec.Conv == 'o' && (digits.Length == 0 || digits[0] != '0')) { digits = "0" + digits; }
        var head = negative ? "-" : signed && spec.Plus ? "+" : signed && spec.Space ? " " : "";
        if (spec.Alt && magnitude != 0 && spec.Conv is 'x' or 'X') { head = spec.Conv == 'x' ? "0x" : "0X"; }
        if (spec.Precision >= 0) { spec.Zero = false; }
        Field(head + digits, head.Length, spec);
    }

    /// <summary>The octal digits of <paramref name="v"/>.</summary>
    private static string Octal(System.UInt128 v)
    {
        if (v == 0) { return "0"; }
        Span<char> buf = stackalloc char[43]; // 128-bit octal is at most 43 digits
        var i = buf.Length;
        while (v != 0) { buf[--i] = (char)('0' + (int)(v & 7)); v >>= 3; }
        return new string(buf[i..]);
    }

    /// <summary>The floating conversions, <c>f e g a</c> and their capital forms (C11 7.21.6.1). The argument's type,
    /// not the <c>L</c> modifier, picks the precision: a <c>_Float128</c> takes its digits from its own correctly
    /// rounded decimal conversion. The digits are those of the magnitude, and the sign (the value's sign bit), the
    /// flags and the field are laid out here, the same for every one of them.</summary>
    private void FormatFloating(in Rec r, Spec spec)
    {
        double v = 0;
        Float128 q = default;
        var quad = r.Kind == 'F';
        bool negative, finite, nan;
        if (quad)
        {
            q = Quad(r);
            negative = Float128.IsNegative(q);
            finite = Float128.IsFinite(q);
            nan = Float128.IsNaN(q);
            q = Float128.Abs(q);
        }
        else
        {
            v = r.Kind switch
            {
                'd' => BitConverter.Int64BitsToDouble(r.A),
                'v' => BitConverter.Int64BitsToDouble(r.B),
                'H' => (double)new System.Int128(unchecked((ulong)r.B), unchecked((ulong)r.A)),
                _ => (double)r.A,
            };
            negative = double.IsNegative(v);
            finite = double.IsFinite(v);
            nan = double.IsNaN(v);
            v = System.Math.Abs(v);
        }
        // A _Float128 has no hex form here: %La of one prints as %Lf does.
        var hex = !quad && spec.Conv is 'a' or 'A';
        var body = !finite ? (nan ? "nan" : "inf")
            : hex ? HexDigits(v, spec.Precision)
            : DecimalDigits(v, q, quad, spec);
        // `#` keeps the point, before the exponent.
        if (finite && spec.Alt && !body.Contains('.'))
        {
            var exponent = body.IndexOf(hex ? 'p' : 'e');
            body = body.Insert(exponent < 0 ? body.Length : exponent, ".");
        }
        if (spec.Conv is 'F' or 'E' or 'G' or 'A') { body = body.ToUpperInvariant(); }
        var sign = negative ? "-" : spec.Plus ? "+" : spec.Space ? " " : "";
        // Zeros go after the sign (and %a's 0x); an infinity or NaN is padded with spaces, the 0 flag
        // notwithstanding, as glibc does.
        if (!finite) { spec.Zero = false; }
        Field(sign + body, sign.Length + (finite && hex ? 2 : 0), spec);
    }

    /// <summary>The <c>%f %e %g</c> digits of a finite magnitude, <paramref name="q"/> under
    /// <paramref name="quad"/> and else <paramref name="v"/>, in lowercase.</summary>
    private static string DecimalDigits(double v, in Float128 q, bool quad, Spec spec)
    {
        var precision = spec.Precision >= 0 ? spec.Precision : 6;
        switch (spec.Conv)
        {
            case 'e': case 'E':
                return ExponentDigits(v, q, quad, precision);
            case 'g': case 'G':
                // C11 7.21.6.1p8: P significant digits, in the %f style when the exponent X that the %e style
                // would have, after rounding, is at least -4 and below P. Trailing zeros go unless `#`.
                var p = precision == 0 ? 1 : precision;
                var s = ExponentDigits(v, q, quad, p - 1);
                var x = int.Parse(s.AsSpan(s.IndexOf('e') + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                if (x >= -4 && x < p) { s = FixedDigits(v, q, quad, p - 1 - x); }
                return spec.Alt ? s : Float128.StripTrailingZeros(s, upper: false);
            default:
                return FixedDigits(v, q, quad, precision);
        }
    }

    /// <summary>A finite magnitude with <paramref name="precision"/> digits after the point (<c>%f</c>).</summary>
    private static string FixedDigits(double v, in Float128 q, bool quad, int precision)
        => quad ? q.ToFixedString(precision)
            : v.ToString("F" + precision.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>A finite magnitude in the exponent style with <paramref name="precision"/> digits after the point
    /// (<c>%e</c>): the exponent has at least two digits, where .NET writes three.</summary>
    private static string ExponentDigits(double v, in Float128 q, bool quad, int precision)
    {
        if (quad) { return q.ToScientificString(precision, upper: false); }
        var ci = CultureInfo.InvariantCulture;
        var s = v.ToString("e" + precision.ToString(ci), ci);
        var sign = s.IndexOf('e') + 1;
        var digits = sign + 1;
        while (s.Length - digits > 2 && s[digits] == '0') { digits++; }
        return string.Concat(s.AsSpan(0, sign + 1), s.AsSpan(digits));
    }

    /// <summary><c>%c</c> and <c>%lc</c>. A narrow <c>%c</c> writes one byte as it is and <c>%lc</c> the UTF-8 of the
    /// wide character; a wide function writes one wide character for either. A character past U+FFFF is two 16-bit
    /// <c>wchar_t</c>s, so it takes two <c>%lc</c>: a narrow function joins them when nothing was written between.</summary>
    private void FormatChar(in Rec r, Spec spec)
    {
        var value = IntegerBits(r);
        if (IsWide || spec.Size == 64)
        {
            char c = unchecked((char)value);
            if (!IsWide && _highEnd != 0 && _highEnd == _len && char.IsLowSurrogate(c))
            {
                // Take back the U+FFFD that stands for the high half and write the character whole.
                _len -= 3;
                _highEnd = 0;
                ReadOnlySpan<char> pair = [_high, c];
                TextField(pair, spec);
                return;
            }
            TextField(new ReadOnlySpan<char>(in c), spec);
            // Padding after the U+FFFD (the `-` flag) would leave nothing to join onto.
            if (!IsWide && char.IsHighSurrogate(c) && !(spec.Left && spec.Width > 3))
            {
                _high = c;
                _highEnd = _len;
            }
            return;
        }
        if (!spec.Left) { Fill(' ', spec.Width - 1); }
        ByteRoom(1)[0] = unchecked((byte)value);
        if (spec.Left) { Fill(' ', spec.Width - 1); }
    }

    /// <summary>The length of the NUL-terminated bytes at <paramref name="p"/>, reading no further than
    /// <paramref name="max"/>: with a precision C needs no NUL.</summary>
    private static int Bounded(byte* p, int max)
    {
        var n = 0;
        while (n < max && p[n] != 0) { n++; }
        return n;
    }

    /// <summary>The units of the wide string at <paramref name="p"/> that a precision lets through, reading no further
    /// than it needs to. A wide function's precision counts units; a narrow one's counts the UTF-8 bytes written, and
    /// only whole characters are written (C11 7.21.6.1p8).</summary>
    private readonly ReadOnlySpan<char> WideUnits(char* p, int precision)
    {
        var max = precision < 0 ? int.MaxValue : precision;
        var units = 0;
        if (IsWide)
        {
            while (units < max && p[units] != 0) { units++; }
        }
        else
        {
            var bytes = 0;
            while (bytes < max && p[units] != 0)
            {
                var c = p[units];
                var pair = char.IsHighSurrogate(c) && char.IsLowSurrogate(p[units + 1]);
                var size = pair ? 4 : c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
                if (size > max - bytes) { break; }
                bytes += size;
                units += pair ? 2 : 1;
            }
        }
        return new ReadOnlySpan<char>(p, units);
    }

    /// <summary>A byte string under <c>%s</c>: a narrow function writes its bytes, at most the precision of them; a wide
    /// one decodes them from UTF-8 and counts the precision in wide characters.</summary>
    private void ByteString(ReadOnlySpan<byte> s, Spec spec)
    {
        if (spec.Precision < 0) { TextField(s, spec); return; }
        if (!IsWide) { TextField(s[..System.Math.Min(s.Length, spec.Precision)], spec); return; }
        var text = Encoding.UTF8.GetString(s);
        TextField(text.AsSpan(0, System.Math.Min(text.Length, spec.Precision)), spec);
    }

    /// <summary><c>%s</c> and <c>%ls</c>: a C string, a wide string or a zig byte slice.</summary>
    private void FormatString(in Rec r, Spec spec)
    {
        var wide = r.Kind == 'w' || spec.Conv == 'S' || spec.Size == 64;
        switch (r.Kind)
        {
            case 'S':
                // Exactly Len bytes, with no NUL to look for, as zig's {s} prints.
                ByteString(r.B == 0 ? default : new ReadOnlySpan<byte>((byte*)r.A, checked((int)r.B)), spec);
                break;
            case 'B':
                var copy = r.Obj as byte[] ?? Array.Empty<byte>();
                ByteString(copy.AsSpan(0, System.Math.Max(0, Array.IndexOf(copy, (byte)0))), spec);
                break;
            case 's': case 'w': case 'v':
                if (r.A == 0) { TextField("(null)".AsSpan(), spec); }
                else if (wide) { TextField(WideUnits((char*)r.A, spec.Precision), spec); }
                else
                {
                    // A wide function reads at most the bytes that the precision's characters can take.
                    var max = spec.Precision < 0 ? int.MaxValue
                        : IsWide ? (int)System.Math.Min(4L * spec.Precision, int.MaxValue)
                        : spec.Precision;
                    ByteString(new ReadOnlySpan<byte>((byte*)r.A, Bounded((byte*)r.A, max)), spec);
                }
                break;
            default:
                var number = IntegerBits(r).ToString(CultureInfo.InvariantCulture);
                if (spec.Precision >= 0 && spec.Precision < number.Length) { number = number[..spec.Precision]; }
                TextField(number.AsSpan(), spec);
                break;
        }
    }

    /// <summary><c>%p</c>, glibc-shaped: <c>(nil)</c> for a null pointer, else <c>0x</c> and the address in lowercase hex
    /// with no leading zeros, as the wat target prints it.</summary>
    private void FormatPointer(in Rec r, Spec spec)
    {
        var address = unchecked((ulong)IntegerBits(r));
        if (r.Obj is byte[] copy)
        {
            fixed (byte* p = copy) { address = (ulong)p; }
        }
        spec.Zero = false;
        Field(address == 0 ? "(nil)" : "0x" + address.ToString("x", CultureInfo.InvariantCulture), 0, spec);
    }

    /// <summary><c>%n</c>: store the count so far through its pointer, at the size its modifier names.</summary>
    private readonly void StoreCount(in Rec r, Spec spec)
    {
        if (r.Kind is not ('s' or 'w' or 'v') || r.A == 0) { return; }
        var p = (void*)r.A;
        switch (spec.Size)
        {
            case 8: *(sbyte*)p = unchecked((sbyte)_len); break;
            case 16: *(short*)p = unchecked((short)_len); break;
            case 64: *(long*)p = _len; break;
            default: *(int*)p = _len; break;
        }
    }

    /// <summary>One recorded argument: what <c>Arg</c> was handed, tagged by how <see cref="Done"/> formats it. <c>i</c> int,
    /// <c>l</c> long and ulong, <c>d</c> double (bits in <c>A</c>), <c>F</c> Float128 (<c>A</c> low bits, <c>B</c> high), <c>H</c> Int128 beyond 64 bits
    /// (<c>A</c> low, <c>B</c> high), <c>s</c> byte* and <c>w</c> char* (the address in <c>A</c>, read only in Done),
    /// <c>S</c> a byte slice (<c>A</c> pointer, <c>B</c> length), <c>B</c> a copied NUL-terminated span (<c>Obj</c> a byte[] rented from the shared pool),
    /// <c>v</c> a <c>va_list</c> argument (<c>A</c> its bits as an integer, <c>B</c> as a double).</summary>
    private struct Rec
    {
        public char Kind;
        public long A;
        public long B;
        public object? Obj;
    }

    /// <summary>The record array a finished builder hands back, so the next call on this thread records without
    /// allocating. A builder takes it on its first <c>Arg</c> and leaves null behind, so a printf nested in an argument
    /// expression allocates its own.</summary>
    [ThreadStatic] private static Rec[]? s_recs;

    /// <summary>Record <paramref name="r"/> as the next argument, in the thread's cached array (else a new one).</summary>
    private void Push(Rec r)
    {
        var a = _args;
        if (a == null)
        {
            a = s_recs ?? new Rec[8];
            s_recs = null;
            _args = a;
        }
        else if (_n == a.Length) { Array.Resize(ref a, a.Length * 2); _args = a; }
        a[_n++] = r;
    }

    /// <summary>Record an <c>int</c>; nothing is read or written until <see cref="Done"/>.</summary>
    public PrintfBuilder Arg(int v) { Push(new Rec { Kind = 'i', A = v }); return this; }

    /// <summary>Record a <c>long</c>.</summary>
    public PrintfBuilder Arg(long v) { Push(new Rec { Kind = 'l', A = v }); return this; }

    /// <summary>Record an <c>unsigned long</c>.</summary>
    public PrintfBuilder Arg(ulong v) { Push(new Rec { Kind = 'l', A = unchecked((long)v) }); return this; }

    /// <summary>Record a <c>double</c>.</summary>
    public PrintfBuilder Arg(double v) { Push(new Rec { Kind = 'd', A = BitConverter.DoubleToInt64Bits(v) }); return this; }

    /// <summary>Record a <c>_Float128</c> by its bits (<c>A</c> low, <c>B</c> high), so nothing is boxed.</summary>
    public PrintfBuilder Arg(Float128 v)
    {
        var bits = System.Runtime.CompilerServices.Unsafe.BitCast<Float128, System.UInt128>(v);
        Push(new Rec { Kind = 'F', A = unchecked((long)(ulong)bits), B = unchecked((long)(ulong)(bits >> 64)) });
        return this;
    }

    /// <summary>A zig <c>comptime_int</c> value: recorded as a <c>long</c> when one holds it, else as its two halves, so
    /// a value above <c>long.MaxValue</c> prints as the value it is under <c>%d</c> too.</summary>
    public PrintfBuilder Arg(System.Int128 v)
    {
        if (v >= long.MinValue && v <= long.MaxValue) { return Arg((long)v); }
        Push(new Rec { Kind = 'H', A = unchecked((long)(ulong)(v & ulong.MaxValue)), B = unchecked((long)(ulong)(v >> 64)) });
        return this;
    }

    /// <summary>An argument of a <c>va_list</c>, recorded as it is: the conversion that takes it reads it at the type
    /// it names (the <c>v…printf</c> family).</summary>
    internal PrintfBuilder ArgVa(Libc.VaArg v)
    {
        Push(new Rec { Kind = 'v', A = (long)v, B = BitConverter.DoubleToInt64Bits((double)v) });
        return this;
    }

    /// <summary>A zig byte slice for <c>%s</c>: its pointer and length are kept, the bytes are read in <see cref="Done"/>.</summary>
    public PrintfBuilder Arg(ConstSlice<byte> v) { Push(new Rec { Kind = 'S', A = (long)v.Ptr, B = (long)v.Len }); return this; }

    /// <summary>A mutable zig byte slice for <c>%s</c>: as <see cref="Arg(ConstSlice{byte})"/>.</summary>
    public PrintfBuilder Arg(Slice<byte> v) => Arg((ConstSlice<byte>)v);

    /// <summary>A string argument as a span: the C# backend's form for a string literal passed to <c>printf</c>
    /// (a literal, which a program cannot change). A ref struct cannot keep a variable number of spans, so the bytes up
    /// to the first NUL are copied, NUL-terminated, into an array rented from the shared pool (returned in
    /// <see cref="Done"/>) and treated as <see cref="Arg(byte*)"/> treats a C string.</summary>
    public PrintfBuilder Arg(ReadOnlySpan<byte> v)
    {
        var nul = v.IndexOf((byte)0);
        var len = nul >= 0 ? nul : v.Length;
        var copy = System.Buffers.ArrayPool<byte>.Shared.Rent(len + 1);
        v[..len].CopyTo(copy);
        copy[len] = 0;
        Push(new Rec { Kind = 'B', Obj = copy });
        return this;
    }

    /// <summary>A C string or any pointer (<c>%s</c>, <c>%p</c>): the address is kept, what it points at is read in <see cref="Done"/>.</summary>
    public PrintfBuilder Arg(byte* v) { Push(new Rec { Kind = 's', A = (long)v }); return this; }

    /// <summary>A <c>void*</c> (or any typed <c>T*</c>), typically <c>%p</c>: as <see cref="Arg(byte*)"/>.</summary>
    public PrintfBuilder Arg(void* v) => Arg((byte*)v);

    /// <summary>A wide string (<c>wchar_t*</c>) for the wide <c>%s</c> / <c>%ls</c>: the address is kept, the string is read in <see cref="Done"/>.</summary>
    public PrintfBuilder Arg(char* v) { Push(new Rec { Kind = 'w', A = (long)v }); return this; }

    /// <summary>Float promotes to double, as a C vararg does.</summary>
    public PrintfBuilder Arg(float v) => Arg((double)v);

    /// <summary><c>bool</c> is 1 or 0 for <c>%d</c> and friends.</summary>
    public PrintfBuilder Arg(bool v) => Arg(v ? 1 : 0);

    /// <summary>An <c>unsigned int</c> is 32 bits, as an <c>int</c> is: <c>%d</c> reads it signed.</summary>
    public PrintfBuilder Arg(uint v) { Push(new Rec { Kind = 'i', A = v }); return this; }

    /// <summary>The output buffers a finished builder hands back, so a printf in a loop does not allocate. Only
    /// <see cref="Done"/> uses them, and no user code runs inside it.</summary>
    [ThreadStatic] private static byte[]? s_bytes;
    [ThreadStatic] private static char[]? s_chars;

    /// <summary>The largest output buffer a thread keeps between calls.</summary>
    private const int MaxCached = 1 << 16;

    /// <summary>
    /// Read the format, format every recorded argument, in order, into a buffer, then hand the whole output to the
    /// destination and return the number of units it is (bytes for a narrow function, wide characters for a wide one):
    /// printf's C99 7.21.6.3 return value. Nothing was written, and nothing read through an argument pointer (the
    /// format's included), before this, so the destination is touched only after every argument expression has been
    /// evaluated and its side effects have happened (C11 6.5.2.2p10). Negative when the stream cannot be written, or
    /// when the result does not fit <c>swprintf</c>'s buffer.
    /// </summary>
    public int Done()
    {
        if (_fmtPtr != null)
        {
            _fmt = System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpanFromNullTerminated(_fmtPtr);
        }
        else if (_wfmtPtr != null)
        {
            _wfmt = new ReadOnlySpan<char>(_wfmtPtr, checked((int)Libc.wcslen(_wfmtPtr)));
        }
        if (IsWide) { _chars = s_chars ?? new char[256]; }
        else { _bytes = s_bytes ?? new byte[256]; }
        var args = _args;
        Format(args ?? Array.Empty<Rec>());
        var result = Deliver();
        if (IsWide) { s_chars = _chars.Length <= MaxCached ? _chars : null; }
        else { s_bytes = _bytes.Length <= MaxCached ? _bytes : null; }
        if (args != null)
        {
            // The rented span copies go back to the pool, the record array, cleared, back to the thread.
            for (var i = 0; i < _n; i++)
            {
                if (args[i].Obj is byte[] rented) { System.Buffers.ArrayPool<byte>.Shared.Return(rented); }
            }
            Array.Clear(args, 0, _n);
            s_recs = args;
            _args = null;
            _n = 0;
        }
        return result;
    }

    /// <summary>Hand the formatted buffer to the destination, and the value the call returns.</summary>
    private readonly int Deliver()
    {
        switch (_sink)
        {
            case Sink.Stream:
                return Libc.WriteBytesTo(_stream, _bytes.AsSpan(0, _len)) ? _len : -1;
            case Sink.WideStream:
                // A wide stream is UTF-8, and the count stays in wide characters (C11 7.29.2.1).
                var utf8 = System.Buffers.ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(_len));
                var size = Encoding.UTF8.GetBytes(_chars.AsSpan(0, _len), utf8);
                var written = Libc.WriteBytesTo(_stream, utf8.AsSpan(0, size));
                System.Buffers.ArrayPool<byte>.Shared.Return(utf8);
                return written ? _len : -1;
            case Sink.Bytes:
                if (_capacity == NoStore) { return _len; }
                var keep = _capacity < 0 ? _len : System.Math.Min(_len, _capacity);
                _bytes.AsSpan(0, keep).CopyTo(new Span<byte>(_dst, keep));
                _dst[keep] = 0;
                // The count the whole output has, which snprintf's caller compares with its size.
                return _len;
            default:
                // swprintf stores what fits with the NUL and, unlike snprintf, reports a result that did not as
                // negative (C11 7.29.2.3).
                var fits = System.Math.Min(_len, System.Math.Max(_capacity - 1, 0));
                if (_capacity > 0)
                {
                    _chars.AsSpan(0, fits).CopyTo(new Span<char>(_wdst, fits));
                    _wdst[fits] = '\0';
                }
                return fits < _len ? -1 : _len;
        }
    }

    /// <summary>Walk the format once: literal text is written as it stands, and each conversion takes its arguments,
    /// in order, from <paramref name="args"/> (the first <c>_n</c> of them). A conversion with no argument left, or one
    /// C does not define, is written as it stands and takes nothing.</summary>
    private void Format(Rec[] args)
    {
        var next = 0;
        while (Remaining > 0)
        {
            if (At(0) != '%')
            {
                var run = IsWide ? _wfmt.IndexOf('%') : _fmt.IndexOf((byte)'%');
                if (run < 0) { run = Remaining; }
                if (IsWide) { PutUtf16(_wfmt[..run]); }
                else { PutUtf8(_fmt[..run]); }
                Skip(run);
                continue;
            }
            var narrowFrom = _fmt;
            var wideFrom = _wfmt;
            Skip(1);
            var spec = ParseSpec();
            if (spec.Conv == '%') { Fill('%', 1); continue; }
            var needed = 1 + (spec.StarWidth ? 1 : 0) + (spec.StarPrecision ? 1 : 0);
            if (!"diuoxXcsSpfFeEgGaAn".Contains(spec.Conv) || needed > _n - next)
            {
                if (IsWide) { PutUtf16(wideFrom[..(wideFrom.Length - _wfmt.Length)]); }
                else { PutUtf8(narrowFrom[..(narrowFrom.Length - _fmt.Length)]); }
                continue;
            }
            if (spec.StarWidth)
            {
                // A negative width is the `-` flag and the width it negates.
                var width = unchecked((int)IntegerBits(args[next++]));
                if (width < 0) { spec.Left = true; width = width == int.MinValue ? int.MaxValue : -width; }
                spec.Width = width;
            }
            if (spec.StarPrecision)
            {
                var precision = unchecked((int)IntegerBits(args[next++]));
                spec.Precision = precision < 0 ? -1 : precision;
            }
            Convert(args[next++], spec);
        }
    }

    /// <summary>
    /// Parse <c>[flags][width][.precision][length]conv</c> from the format starting just past the leading <c>%</c>,
    /// and step through the entire spec, including the conversion character.
    /// </summary>
    private Spec ParseSpec()
    {
        var s = new Spec { Width = -1, Precision = -1 };
        while (At(0) != 0)
        {
            switch (At(0))
            {
                case '-': s.Left = true; Skip(1); continue;
                case '+': s.Plus = true; Skip(1); continue;
                case ' ': s.Space = true; Skip(1); continue;
                case '0': s.Zero = true; Skip(1); continue;
                case '#': s.Alt = true; Skip(1); continue;
            }
            break;
        }
        if (At(0) == '*') { s.StarWidth = true; Skip(1); }
        else if (At(0) is >= '0' and <= '9') { s.Width = ParseNumber(); }
        if (At(0) == '.')
        {
            Skip(1);
            if (At(0) == '*') { s.StarPrecision = true; Skip(1); }
            else { s.Precision = ParseNumber(); }
        }
        switch (At(0))
        {
            case 'h':
                Skip(1);
                s.Size = 16;
                if (At(0) == 'h') { s.Size = 8; Skip(1); }
                break;
            case 'l':
                Skip(1);
                s.Size = 64;
                if (At(0) == 'l') { Skip(1); }
                break;
            case 'j': case 'z': case 't': case 'q':
                Skip(1);
                s.Size = 64;
                break;
            case 'L':
                Skip(1);
                break;
        }
        s.Conv = At(0);
        if (s.Conv != 0) { Skip(1); }
        return s;
    }

    /// <summary>The decimal number at the head of the format (0 when there are no digits).</summary>
    private int ParseNumber()
    {
        var n = 0;
        while (At(0) is >= '0' and <= '9')
        {
            n = n * 10 + (At(0) - '0');
            Skip(1);
        }
        return n;
    }
}
