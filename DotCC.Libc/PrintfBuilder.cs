#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace DotCC.Libc;

/// <summary>
/// Fluent printf-format consumer. Each <c>Arg</c> overload only records its
/// argument, in order; <see cref="Done"/> then reads the format, formats every
/// recorded value per C99 <c>printf</c> rules (flags, width, precision, length
/// modifier) and hands the whole output to the bound <see cref="TextWriter"/>.
/// Nothing is written, and nothing read through an argument pointer (the format
/// included), before <see cref="Done"/>, so the side effects of the argument
/// expressions land before the output (C11 6.5.2.2p10, dotcc #249).
/// </summary>
/// <remarks>
/// <para>
/// Why a ref struct rather than <c>params object[]</c>: pointer types
/// (<c>byte*</c>) can't be boxed, and printf's <c>%s</c> in our lowering
/// takes a <c>byte*</c>. The fluent shape sidesteps boxing entirely. The
/// struct holds a <see cref="TextWriter"/> reference (so it can be obtained
/// from <c>fprintf(stream, fmt)</c>) and the rest of the format as a
/// <see cref="ReadOnlySpan{T}"/>, so a literal format can be handed over as
/// <c>"…"u8</c> by safe code (<see cref="Libc.printf(ReadOnlySpan{byte})"/>): a span
/// keeps whatever it views alive and tracked, where a pointer held across the
/// <c>Arg</c> calls would need it pinned.
/// </para>
/// <para>
/// The format drives: <see cref="Done"/> walks it once and each conversion takes
/// its arguments from the recorded list. The grammar is
/// <c>%[-+ #0][width|*][.precision|.*][hh|h|l|ll|j|z|t|q|L]conv</c> with
/// <c>conv</c> one of <c>d i u o x X c s S p f F e E g G a A n %</c>. The
/// conversion decides the sign and the length modifier the width, as in C.
/// </para>
/// </remarks>
public unsafe ref struct PrintfBuilder
{
    private readonly TextWriter _w;
    private readonly byte* _fmtPtr;   // a C format, measured and read only in Done (null for a span format)
    private readonly char* _wfmtPtr;   // a wide format, transcoded only in Done (null otherwise)
    private ReadOnlySpan<byte> _fmt;  // the format not consumed yet, up to (not including) its NUL
    private StringBuilder? _sb;   // the buffer Done formats into
    private Rec[]? _args;   // the recorded arguments, allocated by the first Arg
    private int _n;   // how many are recorded
    private int _count;   // UTF-8 bytes written so far — printf's return value (C99 §7.21.6.3)

    /// <summary>A builder over the NUL-terminated format at <paramref name="fmt"/>. The format is a pointer argument like
    /// any other, so it is only measured and read in <see cref="Done"/>, after every argument has been evaluated.</summary>
    public PrintfBuilder(TextWriter writer, byte* fmt)
    {
        _w = writer;
        _fmtPtr = fmt;
        _count = 0;
    }

    /// <summary>A builder over the NUL-terminated wide (UTF-16) format at <paramref name="wfmt"/>, for the
    /// <c>w*printf</c> family: transcoded to UTF-8 in <see cref="Done"/>, so its spec grammar parses as the narrow one.</summary>
    internal PrintfBuilder(TextWriter writer, char* wfmt)
    {
        _w = writer;
        _wfmtPtr = wfmt;
        _count = 0;
    }

    /// <summary>A builder over the format in <paramref name="fmt"/>, which ends at its first NUL as a C string does
    /// (a literal's <c>"…\0"u8</c>), or at its end.</summary>
    public PrintfBuilder(TextWriter writer, ReadOnlySpan<byte> fmt)
    {
        _w = writer;
        var nul = fmt.IndexOf((byte)0);
        _fmt = nul >= 0 ? fmt[..nul] : fmt;
        _count = 0;
    }

    /// <summary>The format byte <paramref name="i"/> places ahead, or 0 past its end (C's NUL).</summary>
    private readonly byte At(int i) => i < _fmt.Length ? _fmt[i] : (byte)0;

    /// <summary>Step past <paramref name="n"/> format bytes.</summary>
    private void Skip(int n) => _fmt = _fmt[System.Math.Min(n, _fmt.Length)..];

    /// <summary>Write <paramref name="s"/> to the sink and accumulate its UTF-8
    /// byte length into the running output count that <see cref="Done"/> returns.
    /// Every emitting path routes through here (or bumps <c>_count</c> directly for
    /// a single literal byte) so the count matches the bytes actually transmitted.</summary>
    private void Emit(string s)
    {
        Out.Append(s);
        _count += System.Text.Encoding.UTF8.GetByteCount(s);
    }

    /// <summary>
    /// Parsed printf conversion spec. <see cref="Width"/> = -1 and
    /// <see cref="Precision"/> = -1 mean "unspecified".
    /// </summary>
    private struct Spec
    {
        public byte Conv;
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

    /// <summary>Format a double as a C99 <c>%a</c> hex float (e.g.
    /// <c>0x1.921fb54442d18p+1</c> for pi). The hex representation is
    /// round-trippable (exact in both directions), which is exactly what
    /// Lua's <c>quotefloat</c> needs for <c>%q</c>.</summary>
    private static string FormatHexFloat(double v, bool upper, CultureInfo ci, int precision = -1)
    {
        if (double.IsNaN(v))
        {
            // A negative NaN prints its sign, as glibc does (and as %f's does, FormatNonFinite).
            var nan = upper ? "NAN" : "nan";
            return double.IsNegative(v) ? "-" + nan : nan;
        }
        if (double.IsInfinity(v))
        {
            var hex = upper ? "INF" : "inf";
            return v < 0 ? "-" + hex : hex;
        }
        if (v == 0.0)
        {
            var sb0 = new System.Text.StringBuilder();
            if (double.IsNegative(v)) { sb0.Append('-'); }
            sb0.Append(upper ? "0X0" : "0x0");
            if (precision > 0 || (precision < 0 && precision != 0))
            {
                sb0.Append('.');
                int count = precision >= 0 ? precision : 1;
                sb0.Append('0', count);
            }
            sb0.Append(upper ? "P+0" : "p+0");
            return sb0.ToString();
        }
        bool neg = double.IsNegative(v);
        if (neg) { v = -v; }
        // Extract mantissa and exponent from the IEEE 754 representation
        ulong bits = BitConverter.DoubleToUInt64Bits(v);
        long biasedExp = (long)((bits >> 52) & 0x7FF);
        ulong mantissa = bits & 0x000F_FFFF_FFFF_FFFF;
        long exp;
        if (biasedExp == 0)
        {
            exp = 1 - 1023;
        }
        else
        {
            mantissa |= 1UL << 52;
            exp = biasedExp - 1023;
        }
        int firstNibble = (int)(mantissa >> 52);
        ulong fracPart  = mantissa & 0x000F_FFFF_FFFF_FFFF;
        // Build 13 hex fractional nibbles (52 bits / 4).
        int[] nibbles = new int[13];
        for (int i = 0; i < 13; i++)
            nibbles[i] = (int)(fracPart >> (48 - i * 4)) & 0xF;
        // If precision is specified, round to that many fractional hex digits.
        int fullLen = 13;
        while (fullLen > 0 && nibbles[fullLen - 1] == 0) { fullLen--; }
        int outLen = precision >= 0 ? precision : fullLen;
        if (outLen < 13)
        {
            // Round at position outLen.
            int roundPos = outLen;
            if (roundPos < 13 && nibbles[roundPos] >= 8)
            {
                // Round up: propagate carry.
                int carry = 1;
                for (int i = roundPos - 1; i >= 0 && carry > 0; i--)
                {
                    int vv = nibbles[i] + 1;
                    nibbles[i] = vv & 0xF;
                    carry = vv >> 4;
                }
                if (carry > 0)
                {
                    // Fraction overflowed into the integer part.
                    firstNibble++;
                    if (firstNibble >= 16) { firstNibble = 1; exp += 4; }
                }
            }
        }
        // Build the result string.
        char toHex(int n) => n < 10 ? (char)('0' + n)
            : upper ? (char)('A' + n - 10) : (char)('a' + n - 10);
        var sb = new System.Text.StringBuilder(30);
        if (neg) { sb.Append('-'); }
        sb.Append(upper ? "0X" : "0x");
        sb.Append(toHex(firstNibble));
        if (outLen > 0)
        {
            sb.Append('.');
            for (int i = 0; i < outLen; i++)
                sb.Append(toHex(nibbles[i]));
        }
        sb.Append(upper ? 'P' : 'p');
        sb.Append(exp >= 0 ? "+" : "");
        sb.Append(exp.ToString(ci));
        return sb.ToString();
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
            case (byte)'d': case (byte)'i': case (byte)'u': case (byte)'o': case (byte)'x': case (byte)'X':
                FormatInteger(r, spec);
                break;
            case (byte)'c':
                spec.Zero = false;
                Field(((char)IntegerBits(r)).ToString(), 0, spec);
                break;
            case (byte)'s': case (byte)'S':
                FormatString(r, spec);
                break;
            case (byte)'p':
                FormatPointer(r, spec);
                break;
            case (byte)'n':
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
        var signed = spec.Conv is (byte)'d' or (byte)'i';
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
            (byte)'x' => magnitude.ToString("x", ci),
            (byte)'X' => magnitude.ToString("X", ci),
            (byte)'o' => Octal(magnitude),
            _ => magnitude.ToString(ci),
        };
        if (spec.Precision > digits.Length) { digits = digits.PadLeft(spec.Precision, '0'); }
        // `#` gives octal one leading 0, and a hex value that is not zero its 0x.
        if (spec.Alt && spec.Conv == (byte)'o' && (digits.Length == 0 || digits[0] != '0')) { digits = "0" + digits; }
        var head = negative ? "-" : signed && spec.Plus ? "+" : signed && spec.Space ? " " : "";
        if (spec.Alt && magnitude != 0 && spec.Conv is (byte)'x' or (byte)'X') { head = spec.Conv == (byte)'x' ? "0x" : "0X"; }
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

    /// <summary>The floating conversions. The argument's type, not the <c>L</c> modifier, picks the precision: a
    /// <c>_Float128</c> formats at full quad precision through its own correctly rounded decimal conversion.</summary>
    private void FormatFloating(in Rec r, Spec spec)
    {
        var ci = CultureInfo.InvariantCulture;
        string s;
        bool finite;
        if (r.Kind == 'F')
        {
            var q = Quad(r);
            var prec = spec.Precision >= 0 ? spec.Precision : 6;
            var nonNeg = !Float128.IsNegative(q) && !Float128.IsNaN(q);
            s = spec.Conv switch
            {
                (byte)'e' => q.ToScientificString(prec, upper: false),
                (byte)'E' => q.ToScientificString(prec, upper: true),
                (byte)'g' => q.ToGeneralString(prec, upper: false),
                (byte)'G' => q.ToGeneralString(prec, upper: true),
                (byte)'F' => q.ToFixedString(prec).ToUpperInvariant(), // INF/NAN
                _ => q.ToFixedString(prec),                            // 'f' and fallback
            };
            if (spec.Plus && nonNeg) { s = "+" + s; }
            else if (spec.Space && nonNeg) { s = " " + s; }
            finite = true;
        }
        else
        {
            var v = r.Kind switch
            {
                'd' => BitConverter.Int64BitsToDouble(r.A),
                'v' => BitConverter.Int64BitsToDouble(r.B),
                'H' => (double)new System.Int128(unchecked((ulong)r.B), unchecked((ulong)r.A)),
                _ => (double)r.A,
            };
            finite = double.IsFinite(v);
            if (spec.Conv is (byte)'a' or (byte)'A')
            {
                s = FormatHexFloat(v, upper: spec.Conv == (byte)'A', ci, spec.Precision);
                if (spec.Plus && !double.IsNegative(v)) { s = "+" + s; }
                else if (spec.Space && !double.IsNegative(v)) { s = " " + s; }
            }
            else
            {
                s = FormatFloat(v, spec, ci);
            }
        }
        // Zeros go after the sign (and %a's 0x); an infinity or NaN is padded with spaces, the 0 flag
        // notwithstanding, as glibc does.
        var head = s.Length > 0 && s[0] is '-' or '+' or ' ' ? 1 : 0;
        if (finite && spec.Conv is (byte)'a' or (byte)'A') { head += 2; }
        if (!finite) { spec.Zero = false; }
        Field(s, head, spec);
    }

    /// <summary><c>%s</c> and <c>%ls</c>: a C string, a wide string or a zig byte slice. The precision is the most
    /// characters taken.</summary>
    private void FormatString(in Rec r, Spec spec)
    {
        var wide = r.Kind == 'w' || spec.Conv == (byte)'S' || spec.Size == 64;
        string s;
        switch (r.Kind)
        {
            case 'S':
                // Exactly Len bytes, with no NUL to look for, as zig's {s} prints.
                s = r.B == 0 ? "" : Encoding.UTF8.GetString((byte*)r.A, checked((int)r.B));
                break;
            case 'B':
                var copy = r.Obj as byte[] ?? Array.Empty<byte>();
                s = Encoding.UTF8.GetString(copy, 0, System.Math.Max(0, Array.IndexOf(copy, (byte)0)));
                break;
            case 's': case 'w': case 'v':
                if (r.A == 0) { s = "(null)"; }
                else if (wide) { s = new string((char*)r.A); }
                else { s = Encoding.UTF8.GetString(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)r.A)); }
                break;
            default:
                s = IntegerBits(r).ToString(CultureInfo.InvariantCulture);
                break;
        }
        var isNull = r.A == 0 && r.Kind is 's' or 'w' or 'v';
        if (!isNull && spec.Precision >= 0 && spec.Precision < s.Length) { s = s[..spec.Precision]; }
        spec.Zero = false;
        Field(s, 0, spec);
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
            case 8: *(sbyte*)p = unchecked((sbyte)_count); break;
            case 16: *(short*)p = unchecked((short)_count); break;
            case 64: *(long*)p = _count; break;
            default: *(int*)p = _count; break;
        }
    }

    /// <summary>Lay <paramref name="s"/> out in the spec's field and write it: spaces after it under <c>-</c>, else
    /// zeros after its first <paramref name="head"/> characters (the sign or <c>0x</c>) under <c>0</c>, else spaces
    /// before it. Every conversion ends here.</summary>
    private void Field(string s, int head, Spec spec)
    {
        var fill = spec.Width - s.Length;
        if (fill > 0)
        {
            if (spec.Left) { s = s.PadRight(spec.Width, ' '); }
            else if (spec.Zero) { s = s.Insert(head, new string('0', fill)); }
            else { s = s.PadLeft(spec.Width, ' '); }
        }
        Emit(s);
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

    /// <summary>The buffer Done formats into.</summary>
    private readonly StringBuilder Out => _sb ?? throw new InvalidOperationException("PrintfBuilder formats only inside Done");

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

    [ThreadStatic] private static StringBuilder? s_cache;

    /// <summary>
    /// Read the format, format every recorded argument, in order, into a private buffer, then hand the whole output to the
    /// sink and return the number of UTF-8 bytes it is: printf's C99 7.21.6.3 return value. Nothing was written, and
    /// nothing read through an argument pointer (the format's included), before this, so the sink gets the output only
    /// after every argument expression has been evaluated and its side effects have happened (C11 6.5.2.2p10). dotcc never
    /// signals the negative output-error case; the sinks are managed writers that throw.
    /// </summary>
    public int Done()
    {
        byte[]? wideFmt = null;
        if (_fmtPtr != null)
        {
            _fmt = System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpanFromNullTerminated(_fmtPtr);
        }
        else if (_wfmtPtr != null)
        {
            wideFmt = RentUtf8(_wfmtPtr, out var len);
            _fmt = wideFmt.AsSpan(0, len);
        }
        var sb = s_cache ?? new StringBuilder();
        s_cache = null;
        sb.Clear();
        _sb = sb;
        var args = _args;
        Format(args ?? Array.Empty<Rec>());
        if (sb.Length > 0) { _w.Write(sb); }
        _sb = null;
        s_cache = sb;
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
        if (wideFmt != null) { System.Buffers.ArrayPool<byte>.Shared.Return(wideFmt); }
        return _count;
    }

    /// <summary>The NUL-terminated wide string at <paramref name="w"/> as UTF-8 in an array rented from the shared pool,
    /// with a NUL after its <paramref name="len"/> bytes; the caller returns the array. The wide printf and scanf forms
    /// read their format through it at <c>Done</c>, as the narrow forms read theirs.</summary>
    internal static byte[] RentUtf8(char* w, out int len)
    {
        var units = new ReadOnlySpan<char>(w, (int)Libc.wcslen(w));
        var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(units.Length) + 1);
        len = Encoding.UTF8.GetBytes(units, buf);
        buf[len] = 0;
        return buf;
    }

    /// <summary>Walk the format once: literal text is written as it stands, and each conversion takes its arguments,
    /// in order, from <paramref name="args"/> (the first <c>_n</c> of them). A conversion with no argument left, or one
    /// C does not define, is written as it stands and takes nothing.</summary>
    private void Format(Rec[] args)
    {
        var next = 0;
        while (At(0) != 0)
        {
            if (At(0) != (byte)'%') { WriteUtf8Codepoint(); continue; }
            var from = _fmt;
            Skip(1);
            var spec = ParseSpec();
            if (spec.Conv == (byte)'%') { Out.Append('%'); _count++; continue; }
            var needed = 1 + (spec.StarWidth ? 1 : 0) + (spec.StarPrecision ? 1 : 0);
            if (!"diuoxXcsSpfFeEgGaAn"u8.Contains(spec.Conv) || needed > _n - next)
            {
                Emit(Encoding.UTF8.GetString(from[..(from.Length - _fmt.Length)]));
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
    /// Parse <c>[flags][width][.precision][length]conv</c> from the byte
    /// stream starting just past the leading <c>%</c>. Advances
    /// <c>_fmt</c> through the entire spec, including the conversion char.
    /// </summary>
    private Spec ParseSpec()
    {
        var s = new Spec { Width = -1, Precision = -1 };
        while (At(0) != 0)
        {
            switch (At(0))
            {
                case (byte)'-': s.Left = true; Skip(1); continue;
                case (byte)'+': s.Plus = true; Skip(1); continue;
                case (byte)' ': s.Space = true; Skip(1); continue;
                case (byte)'0': s.Zero = true; Skip(1); continue;
                case (byte)'#': s.Alt = true; Skip(1); continue;
            }
            break;
        }
        if (At(0) == (byte)'*') { s.StarWidth = true; Skip(1); }
        else if (At(0) >= (byte)'0' && At(0) <= (byte)'9') { s.Width = ParseNumber(); }
        if (At(0) == (byte)'.')
        {
            Skip(1);
            if (At(0) == (byte)'*') { s.StarPrecision = true; Skip(1); }
            else { s.Precision = ParseNumber(); }
        }
        switch (At(0))
        {
            case (byte)'h':
                Skip(1);
                s.Size = 16;
                if (At(0) == (byte)'h') { s.Size = 8; Skip(1); }
                break;
            case (byte)'l':
                Skip(1);
                s.Size = 64;
                if (At(0) == (byte)'l') { Skip(1); }
                break;
            case (byte)'j': case (byte)'z': case (byte)'t': case (byte)'q':
                Skip(1);
                s.Size = 64;
                break;
            case (byte)'L':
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
        while (At(0) >= (byte)'0' && At(0) <= (byte)'9')
        {
            n = n * 10 + (At(0) - (byte)'0');
            Skip(1);
        }
        return n;
    }

    private static string FormatFloat(double v, Spec spec, CultureInfo ci)
    {
        if (!double.IsFinite(v)) { return FormatNonFinite(v, spec); }
        var prec = spec.Precision >= 0 ? spec.Precision : 6;
        string s = spec.Conv switch
        {
            (byte)'e' => v.ToString("e" + prec.ToString(ci), ci),
            (byte)'E' => v.ToString("E" + prec.ToString(ci), ci),
            (byte)'g' => spec.Precision >= 0
                ? v.ToString("g" + prec.ToString(ci), ci)
                : v.ToString("g", ci),
            (byte)'G' => spec.Precision >= 0
                ? v.ToString("G" + prec.ToString(ci), ci)
                : v.ToString("G", ci),
            _ => v.ToString("F" + prec.ToString(ci), ci),
        };
        // '#' flag for floats: force a decimal point even when precision is 0
        // (e.g. %#.0f with value 100 → "100.")
        if (spec.Alt && !s.Contains('.')) { s += "."; }
        if (spec.Plus && v >= 0) { s = "+" + s; }
        else if (spec.Space && v >= 0) { s = " " + s; }
        return s;
    }

    /// <summary>An infinity or NaN as C prints it under <c>%f %e %g</c> and their uppercase forms
    /// (C11 7.21.6.1p8): <c>inf</c> / <c>nan</c>, <c>INF</c> / <c>NAN</c> for <c>F E G</c>, the
    /// precision ignored, a <c>-</c> when the sign bit is set (a negative NaN's too, as glibc
    /// prints it), else <c>+</c> or a space by the flags.</summary>
    private static string FormatNonFinite(double v, Spec spec)
    {
        var upper = spec.Conv is (byte)'F' or (byte)'E' or (byte)'G';
        var body = double.IsNaN(v) ? (upper ? "NAN" : "nan") : (upper ? "INF" : "inf");
        return double.IsNegative(v) ? "-" + body : spec.Plus ? "+" + body : spec.Space ? " " + body : body;
    }



    /// <summary>Write the format's next UTF-8 code point as text and step past it (a sequence the format cuts short
    /// is written as far as it goes).</summary>
    private void WriteUtf8Codepoint()
    {
        byte b = _fmt[0];
        if (b < 0x80) { Out.Append((char)b); _count++; Skip(1); return; }
        int len = 1;
        if ((b & 0xE0) == 0xC0) { len = 2; }
        else if ((b & 0xF0) == 0xE0) { len = 3; }
        else if ((b & 0xF8) == 0xF0) { len = 4; }
        len = System.Math.Min(len, _fmt.Length);
        Out.Append(System.Text.Encoding.UTF8.GetString(_fmt[..len]));
        _count += len;
        Skip(len);
    }
}
