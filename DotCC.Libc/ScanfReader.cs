#nullable enable

using System;

namespace DotCC.Libc;

/// <summary>
/// Fluent <c>scanf</c> / <c>fscanf</c> / <c>sscanf</c> reader (and their wide forms). Each
/// <c>Read</c> only records its target pointer, in order, with the size and class of what it
/// points to. <see cref="Done"/> then walks the format once, as C11 7.21.6.2 describes it, so
/// every argument expression is evaluated before any input is consumed or any target stored
/// (C11 6.5.2.2p10, dotcc #249).
/// </summary>
/// <remarks>
/// A directive is whitespace (skips any input whitespace), one unit to match, or a conversion:
/// <c>%</c>, an optional <c>*</c>, a width, a length modifier and the letter. The conversions are
/// C's: <c>d i o u x X a A e E f F g G c s [ p n %</c>. The first failure ends the call and later
/// targets stay untouched. <c>EOF</c> comes back when the input ran out before anything was
/// assigned, else the number of assignments.
/// <para>
/// Input is read in the units C counts, so field widths and <c>%n</c> are right: the bytes of
/// <c>sscanf</c>'s source, the UTF-16 units of <c>swscanf</c>'s. The stream forms read their
/// <c>FILE</c> as <c>fgetc</c> (bytes) and <c>fwscanf</c> as <c>fgetwc</c> does, and give back what
/// they read past the last item.
/// </para>
/// <para>
/// The format decides what is stored (<c>hh</c> 1 byte, <c>h</c> 2, none 4, <c>l ll j z t</c> 8).
/// A target of another size or class, a conversion with no target left, and a letter C does not
/// have (<c>%m</c>, a positional <c>%1$d</c>) <b>throw</b> <see cref="FormatException"/>: dotcc
/// fails loudly, never silently wrong.
/// </para>
/// </remarks>
public unsafe ref struct ScanfReader
{
    /// <summary>What a recorded target points to, as far as a conversion cares.</summary>
    private enum TargetClass : byte { Integer, Floating, WChar, Void, Pointer, Unknown }

    /// <summary>One recorded target.</summary>
    private struct Target
    {
        public nint Ptr;
        public TargetClass Class;
        public byte Size;
    }

    private enum Length : byte { None, Hh, H, L, Ll, J, Z, T, BigL }

    private readonly Libc.FILE* _file;   // the stream, looked up at Done
    private readonly bool _stream;   // whether the source is that stream, not a string
    private readonly byte* _src;   // sscanf's source, read at Done (null otherwise)
    private readonly char* _wsrc;   // swscanf's source, read at Done (null otherwise)
    private readonly byte* _fmt;   // the narrow format, walked in Done (null for a wide one)
    private readonly char* _wfmt;   // the w*scanf format, walked in Done as it stands (null otherwise)
    private Target[]? _targets;   // recorded by Read, in order; the thread's cached array or a new one
    private int _n;

    /// <summary>The target array a finished reader hands back, so the next scan on this thread records without
    /// allocating. A reader takes it on its first <c>Read</c> and leaves null behind, so a scan nested in an argument
    /// expression allocates its own.</summary>
    [ThreadStatic] private static Target[]? s_targets;

    /// <summary>A reader over the stream <paramref name="file"/> with the narrow format
    /// <paramref name="fmt"/> (<c>fscanf</c>), which is read in <see cref="Done"/>.</summary>
    internal ScanfReader(Libc.FILE* file, byte* fmt) : this()
    {
        _file = file;
        _stream = true;
        _fmt = fmt;
    }

    /// <summary>A reader over the stream <paramref name="file"/> with the wide format <paramref name="wfmt"/>
    /// (<c>fwscanf</c>), which is read in <see cref="Done"/>.</summary>
    internal ScanfReader(Libc.FILE* file, char* wfmt) : this()
    {
        _file = file;
        _stream = true;
        _wfmt = wfmt;
    }

    /// <summary>A reader over the NUL-terminated byte string <paramref name="src"/>, which is only
    /// read at <see cref="Done"/>, after every argument has been evaluated.</summary>
    internal ScanfReader(byte* src, byte* fmt) : this()
    {
        _src = src;
        _fmt = fmt;
    }

    /// <summary>A reader over the NUL-terminated wide string <paramref name="src"/> with the wide format
    /// <paramref name="wfmt"/> (<c>swscanf</c>), both read at <see cref="Done"/>.</summary>
    internal ScanfReader(char* src, char* wfmt) : this()
    {
        _wsrc = src;
        _wfmt = wfmt;
    }

    /// <summary>Record the next target, in the thread's cached array (else a new one).</summary>
    private void Record(TargetClass kind, int size, nint ptr)
    {
        var t = _targets;
        if (t == null)
        {
            t = s_targets ?? new Target[8];
            s_targets = null;
            _targets = t;
        }
        else if (_n == t.Length) { Array.Resize(ref t, _n * 2); _targets = t; }
        t[_n++] = new Target { Ptr = ptr, Class = kind, Size = (byte)Math.Min(size, 255) };
    }

    /// <summary>Records a target for the next assigning conversion; nothing is read or stored until
    /// <see cref="Done"/>.</summary>
    public ScanfReader Read<T>(T* dst) where T : unmanaged
    {
        Record(ClassOf<T>(), sizeof(T), (nint)dst);
        return this;
    }

    /// <summary>Records a <c>void*</c> target: its type says nothing, so the format is trusted.</summary>
    public ScanfReader Read(void* dst) { Record(TargetClass.Void, 0, (nint)dst); return this; }

    /// <summary>Records a <c>void**</c> target, which only <c>%p</c> stores into.</summary>
    public ScanfReader Read(void** dst) { Record(TargetClass.Pointer, sizeof(void*), (nint)dst); return this; }

    /// <summary>Records a pointer to a pointer, which only <c>%p</c> stores into. It must not pass as a
    /// <c>void*</c>: an array argument that arrives as the address of a pointer variable (dotcc #468) would
    /// have input written over the pointer.</summary>
    public ScanfReader Read<T>(T** dst) where T : unmanaged
    {
        Record(TargetClass.Pointer, sizeof(void*), (nint)dst);
        return this;
    }

    private static TargetClass ClassOf<T>() where T : unmanaged
    {
        var t = typeof(T);
        if (t == typeof(float) || t == typeof(double)) { return TargetClass.Floating; }
        if (t == typeof(char)) { return TargetClass.WChar; }
        return t.IsEnum || t == typeof(byte) || t == typeof(sbyte) || t == typeof(short) || t == typeof(ushort)
            || t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong)
            || t == typeof(nint) || t == typeof(nuint)
            ? TargetClass.Integer
            : TargetClass.Unknown;
    }

    /// <summary>The input: a byte string, a wide string or a stream, one unit at a time.</summary>
    private struct Input
    {
        private byte* _bytes;
        private char* _chars;
        private readonly bool _stream;
        private readonly Libc.FileSlot? _slot;   // the stream's, null when it is not open
        private fixed int _ahead[4];   // units read from the stream and not yet used, -1 for its end
        private int _held;
        private fixed byte _raw[4];   // the bytes a wide unit came from, see Libc.ScanReadWide
        private int _rawLength;

        /// <summary>The units read so far (<c>%n</c>).</summary>
        public int Count;

        /// <summary>Whether a unit is a UTF-16 one, not a byte.</summary>
        public readonly bool Wide;

        public Input(byte* bytes, char* chars, bool wide) : this()
        {
            _bytes = bytes;
            _chars = chars;
            Wide = wide;
        }

        /// <summary>The stream <paramref name="slot"/>, read as UTF-16 units when <paramref name="wide"/>.</summary>
        public Input(Libc.FileSlot? slot, bool wide) : this()
        {
            _stream = true;
            _slot = slot;
            Wide = wide;
        }

        /// <summary>The next unit, or -1 at the end of the input.</summary>
        public int Peek()
        {
            if (_stream) { return PeekStream(0); }
            if (Wide) { return *_chars == 0 ? -1 : *_chars; }
            return *_bytes == 0 ? -1 : *_bytes;
        }

        /// <summary>The unit <paramref name="ahead"/> places after the next one. A wide stream can look no
        /// further than the next, so it answers -1 there.</summary>
        public int PeekAt(int ahead)
        {
            if (ahead == 0) { return Peek(); }
            if (_stream) { return Wide ? -1 : PeekStream(ahead); }
            for (int i = 0; i <= ahead; i++)
            {
                int u = Wide ? _chars[i] : _bytes[i];
                if (u == 0) { return -1; }
                if (i == ahead) { return u; }
            }
            return -1;
        }

        /// <summary>Read the stream up to the unit <paramref name="ahead"/> places on. Reading, not
        /// <c>TextReader.Peek</c>: the console's may answer -1 when it has nothing buffered.</summary>
        private int PeekStream(int ahead)
        {
            while (_held <= ahead)
            {
                if (_held > 0 && _ahead[_held - 1] < 0) { return -1; }
                int u = _slot is not { } s ? -1
                    : Wide ? ReadWide(s)
                    : Libc.ScanReadByte(s);
                _ahead[_held++] = u;
            }
            return _ahead[ahead];
        }

        /// <summary>The next unit of a wide stream, keeping the bytes it came from.</summary>
        private int ReadWide(Libc.FileSlot s)
        {
            fixed (byte* raw = _raw) { return Libc.ScanReadWide(s, new Span<byte>(raw, 4), out _rawLength); }
        }

        /// <summary>Use up the unit <see cref="Peek"/> returned.</summary>
        public void Next()
        {
            if (_stream)
            {
                for (int i = 1; i < _held; i++) { _ahead[i - 1] = _ahead[i]; }
                _held--;
            }
            else if (Wide) { _chars++; }
            else { _bytes++; }
            Count++;
        }

        /// <summary>Give the stream back what was read and not used: the unit that ended the last item.</summary>
        public void Release()
        {
            if (_slot is not { } s) { return; }
            if (Wide)
            {
                if (_held > 0 && _ahead[0] >= 0)
                {
                    fixed (byte* raw = _raw) { Libc.ScanUnreadWide(s, _ahead[0], new ReadOnlySpan<byte>(raw, _rawLength)); }
                }
            }
            else
            {
                Span<byte> back = stackalloc byte[4];
                int n = 0;
                while (n < _held && _ahead[n] >= 0) { back[n] = (byte)_ahead[n]; n++; }
                Libc.UnreadBytes(s, back[..n]);
            }
            _held = 0;
        }
    }

    /// <summary>The run of input a numeric conversion collects, to hand whole to the <c>strto*</c> cores.</summary>
    private ref struct Run
    {
        public Span<byte> Buffer;
        public int Length;
        private readonly int _width;

        public Run(Span<byte> buffer, int width)
        {
            Buffer = buffer;
            Length = 0;
            _width = width;
        }

        /// <summary>The next unit of <paramref name="input"/> while the field width has room, else -1.</summary>
        public readonly int Peek(ref Input input) => Length < _width ? input.Peek() : -1;

        /// <summary>Move the next unit of <paramref name="input"/> into the run.</summary>
        public void Take(ref Input input)
        {
            if (Length == Buffer.Length - 1)   // keep room for the NUL
            {
                var bigger = new byte[Buffer.Length * 2];
                Buffer.CopyTo(bigger);
                Buffer = bigger;
            }
            Buffer[Length++] = (byte)input.Peek();
            input.Next();
        }

        /// <summary>Take the next unit if it is the ASCII letter <paramref name="lower"/> in either case.</summary>
        public bool TakeLetter(ref Input input, char lower)
        {
            int c = Peek(ref input);
            if (c < 0 || c > 127 || (c | 0x20) != lower) { return false; }
            Take(ref input);
            return true;
        }

        public bool TakeSign(ref Input input)
        {
            int c = Peek(ref input);
            if (c != '+' && c != '-') { return false; }
            Take(ref input);
            return true;
        }

        public int TakeDigits(ref Input input, int @base)
        {
            int n = 0;
            while (DigitValue(Peek(ref input), @base) >= 0) { Take(ref input); n++; }
            return n;
        }
    }

    private enum Outcome : byte { Ok, Matching, Input }

    /// <summary>Walk the format over the input, store every conversion into its recorded target, and return
    /// the number of assignments, or <c>EOF</c>. An unsupported or mismatched conversion throws
    /// <see cref="FormatException"/> here.</summary>
    public int Done()
    {
        // The format's units are the input's: fwscanf and swscanf read wide ones, fscanf and sscanf bytes.
        bool wide = _wfmt != null;
        var input = _stream ? new Input(Libc.ScanSlot(_file), wide) : new Input(_src, _wsrc, wide);
        int i = 0, next = 0, assigned = 0;
        var outcome = Outcome.Ok;
        while (outcome == Outcome.Ok && Fmt(i) != 0)
        {
            int f = Fmt(i);
            if (IsCSpace(f))
            {
                while (IsCSpace(Fmt(i))) { i++; }
                SkipInputSpace(ref input);
                continue;
            }
            if (f != '%') { outcome = Match(ref input, ref i); continue; }
            i++;
            outcome = Convert(ref input, ref i, ref next, ref assigned);
        }
        input.Release();
        if (_targets is { } targets)
        {
            Array.Clear(targets, 0, _n);
            s_targets = targets;
            _targets = null;
            _n = 0;
        }
        return outcome == Outcome.Input && assigned == 0 ? -1 : assigned;
    }

    private readonly int Fmt(int i) => _wfmt != null ? _wfmt[i] : _fmt[i];

    /// <summary>One ordinary unit of the format against the input, whose units are of the same width.</summary>
    private readonly Outcome Match(ref Input input, ref int i)
    {
        int u = input.Peek();
        if (u < 0) { return Outcome.Input; }
        if (u != Fmt(i)) { return Outcome.Matching; }
        input.Next();
        i++;
        return Outcome.Ok;
    }

    /// <summary>The character at <paramref name="i"/> of the format, decoded from UTF-8 or UTF-16.</summary>
    private readonly int FormatScalar(ref int i)
    {
        if (_wfmt != null)
        {
            char c = _wfmt[i++];
            if (char.IsHighSurrogate(c) && char.IsLowSurrogate(_wfmt[i])) { return char.ConvertToUtf32(c, _wfmt[i++]); }
            return char.IsSurrogate(c) ? System.Text.Rune.ReplacementChar.Value : c;
        }
        Span<byte> b = stackalloc byte[4];
        int n = 0;
        b[n++] = _fmt[i];
        while (n < Utf8Length(_fmt[i]) && (_fmt[i + n] & 0xC0) == 0x80) { b[n] = _fmt[i + n]; n++; }
        var status = System.Text.Rune.DecodeFromUtf8(b[..n], out var rune, out int used);
        i += Math.Max(used, 1);
        return status == System.Buffers.OperationStatus.Done ? rune.Value : System.Text.Rune.ReplacementChar.Value;
    }

    private static int Utf8Length(int lead) =>
        (lead & 0xE0) == 0xC0 ? 2 : (lead & 0xF0) == 0xE0 ? 3 : (lead & 0xF8) == 0xF0 ? 4 : 1;

    /// <summary>The conversion that starts at <paramref name="i"/>, just past the <c>%</c>.</summary>
    private Outcome Convert(ref Input input, ref int i, ref int next, ref int assigned)
    {
        bool suppressed = Fmt(i) == '*';
        if (suppressed) { i++; }
        int width = -1;
        while (Fmt(i) is >= '0' and <= '9')
        {
            if (width < 0) { width = 0; }
            if (width < 100_000_000) { width = width * 10 + (Fmt(i) - '0'); }
            i++;
        }
        var length = ParseLength(ref i);
        int spec = Fmt(i);
        if (spec != 0) { i++; }
        switch (spec)
        {
            case '%':
                SkipInputSpace(ref input);
                int u = input.Peek();
                if (u < 0) { return Outcome.Input; }
                if (u != '%') { return Outcome.Matching; }
                input.Next();
                return Outcome.Ok;
            case 'n':
                if (!suppressed)
                {
                    var count = NextTarget(ref next, spec);
                    CheckInteger(count, length, spec);
                    StoreInteger(count, length, input.Count);
                }
                return Outcome.Ok;
            case 'd' or 'i' or 'o' or 'u' or 'x' or 'X' or 'p':
            case 'a' or 'A' or 'e' or 'E' or 'f' or 'F' or 'g' or 'G':
            case 'c' or 's' or '[':
                break;
            default:
                throw new FormatException(
                    $"dotcc scanf: conversion '{(spec == 0 ? "%<end of format>" : "%" + (char)spec)}' is not supported. " +
                    "Supported: %d %i %o %u %x %X %a %e %f %g %c %s %[ %p %n %%.");
        }

        // A scanset is parsed before any input is read, so the format position is right whatever happens.
        int setFirst = 0, setEnd = 0;
        bool negated = false;
        if (spec == '[')
        {
            negated = Fmt(i) == '^';
            if (negated) { i++; }
            setFirst = i;
            if (Fmt(i) == ']') { i++; }
            while (Fmt(i) != ']' && Fmt(i) != 0) { i++; }
            if (Fmt(i) == 0) { throw new FormatException("dotcc scanf: a %[ scanset has no closing ']'."); }
            setEnd = i++;
        }

        Target target = default;
        if (!suppressed) { target = NextTarget(ref next, spec); }
        var done = spec switch
        {
            'c' or 's' or '[' => ScanText(ref input, spec, length, width, suppressed, target, setFirst, setEnd, negated),
            'd' or 'i' or 'o' or 'u' or 'x' or 'X' or 'p' => ScanInteger(ref input, spec, length, width, suppressed, target),
            _ => ScanFloat(ref input, spec, length, width, suppressed, target),
        };
        if (done == Outcome.Ok && !suppressed) { assigned++; }
        return done;
    }

    private Length ParseLength(ref int i)
    {
        switch (Fmt(i))
        {
            case 'h':
                i++;
                if (Fmt(i) != 'h') { return Length.H; }
                i++;
                return Length.Hh;
            case 'l':
                i++;
                if (Fmt(i) != 'l') { return Length.L; }
                i++;
                return Length.Ll;
            case 'j': i++; return Length.J;
            case 'z': i++; return Length.Z;
            case 't': i++; return Length.T;
            case 'L': i++; return Length.BigL;
            default: return Length.None;
        }
    }

    private Target NextTarget(ref int next, int spec)
    {
        if (next >= _n || _targets is not { } targets)
        {
            throw new FormatException($"dotcc scanf: conversion '%{(char)spec}' has no argument to store into.");
        }
        return targets[next++];
    }

    private static FormatException Mismatch(Target target, int spec, string expected) =>
        new($"dotcc scanf: '%{(char)spec}' stores {expected}, but its argument points to " +
            (target.Class switch
            {
                TargetClass.Pointer => "a pointer",
                TargetClass.Unknown => $"a {target.Size}-byte type of no scanf conversion",
                TargetClass.Floating => $"a {target.Size}-byte floating type",
                _ => $"a {target.Size}-byte integer type",
            }) + ".");

    private static int IntegerSize(Length length) => length switch
    {
        Length.Hh => 1,
        Length.H => 2,
        Length.None => 4,
        _ => 8,
    };

    /// <summary>Throw unless <paramref name="target"/> can take the integer the conversion stores.</summary>
    private static void CheckInteger(Target target, Length length, int spec)
    {
        int size = IntegerSize(length);
        if (target.Class != TargetClass.Void
            && (target.Class is not (TargetClass.Integer or TargetClass.WChar) || target.Size != size))
        {
            throw Mismatch(target, spec, $"a {size}-byte integer");
        }
    }

    /// <summary>Store into a target <see cref="CheckInteger"/> has passed.</summary>
    private static void StoreInteger(Target target, Length length, long value)
    {
        switch (IntegerSize(length))
        {
            case 1: *(byte*)target.Ptr = unchecked((byte)value); break;
            case 2: *(ushort*)target.Ptr = unchecked((ushort)value); break;
            case 4: *(int*)target.Ptr = unchecked((int)value); break;
            default: *(long*)target.Ptr = value; break;
        }
    }

    private static Outcome ScanInteger(ref Input input, int spec, Length length, int width, bool suppressed, Target target)
    {
        // Checked before input is read, as a mismatch is the program's error whatever the input says.
        if (!suppressed)
        {
            if (spec != 'p') { CheckInteger(target, length, spec); }
            else if (target.Class is not (TargetClass.Pointer or TargetClass.Void)) { throw Mismatch(target, spec, "a pointer"); }
        }
        SkipInputSpace(ref input);
        if (input.Peek() < 0) { return Outcome.Input; }
        // printf writes a null pointer as "(nil)", as glibc does, so %p reads it back.
        if (spec == 'p' && input.Peek() == '(')
        {
            int room = width > 0 ? width : int.MaxValue;
            foreach (char c in "(nil)")
            {
                if (room-- == 0 || input.Peek() != c) { return Outcome.Matching; }
                input.Next();
            }
            if (!suppressed) { *(nint*)target.Ptr = 0; }
            return Outcome.Ok;
        }
        int @base = spec switch { 'd' or 'u' => 10, 'o' => 8, 'x' or 'X' or 'p' => 16, _ => 0 };
        Span<byte> initial = stackalloc byte[64];
        var run = new Run(initial, width > 0 ? width : int.MaxValue);
        run.TakeSign(ref input);
        int digitBase = @base;
        if (@base is 0 or 16 && run.Peek(ref input) == '0')
        {
            run.Take(ref input);
            if (run.TakeLetter(ref input, 'x')) { digitBase = 16; }
            else if (@base == 0) { digitBase = 8; }
        }
        else if (@base == 0) { digitBase = 10; }
        run.TakeDigits(ref input, digitBase);

        run.Buffer[run.Length] = 0;
        long value;
        fixed (byte* p = run.Buffer)
        {
            byte* end;
            value = spec is 'd' or 'i' ? Libc.strtol(p, &end, @base) : unchecked((long)Libc.strtoul(p, &end, @base));
            if (run.Length == 0 || end != p + run.Length) { return Outcome.Matching; }
        }
        if (suppressed) { return Outcome.Ok; }
        if (spec == 'p') { *(nint*)target.Ptr = unchecked((nint)value); }
        else { StoreInteger(target, length, value); }
        return Outcome.Ok;
    }

    private static Outcome ScanFloat(ref Input input, int spec, Length length, int width, bool suppressed, Target target)
    {
        int size = length switch
        {
            Length.None => 4,
            Length.L or Length.BigL => 8,
            _ => throw new FormatException($"dotcc scanf: '%{(char)spec}' takes no length modifier but l or L."),
        };
        // Checked before input is read, as a mismatch is the program's error whatever the input says.
        if (!suppressed && target.Class != TargetClass.Void
            && (target.Class != TargetClass.Floating || target.Size != size))
        {
            throw Mismatch(target, spec, size == 4 ? "a float" : "a double");
        }
        SkipInputSpace(ref input);
        if (input.Peek() < 0) { return Outcome.Input; }
        Span<byte> initial = stackalloc byte[64];
        var run = new Run(initial, width > 0 ? width : int.MaxValue);
        run.TakeSign(ref input);
        if (run.TakeLetter(ref input, 'i'))
        {
            // "inf" or "infinity"; strtod stops short of anything between, which fails the run.
            foreach (char c in "nfinity") { if (!run.TakeLetter(ref input, c)) { break; } }
        }
        else if (run.TakeLetter(ref input, 'n'))
        {
            if (run.TakeLetter(ref input, 'a') && run.TakeLetter(ref input, 'n') && run.Peek(ref input) == '(')
            {
                run.Take(ref input);
                int c;
                while ((c = run.Peek(ref input)) == '_' || DigitValue(c, 36) >= 0) { run.Take(ref input); }
                if (c != ')') { return Outcome.Matching; }
                run.Take(ref input);
            }
        }
        else
        {
            int digitBase = 10;
            int digits = 0;
            if (run.Peek(ref input) == '0')
            {
                run.Take(ref input);
                if (run.TakeLetter(ref input, 'x')) { digitBase = 16; }
                else { digits = 1; }
            }
            digits += run.TakeDigits(ref input, digitBase);
            if (run.Peek(ref input) == '.')
            {
                run.Take(ref input);
                digits += run.TakeDigits(ref input, digitBase);
            }
            if (digits > 0 && run.TakeLetter(ref input, digitBase == 16 ? 'p' : 'e'))
            {
                run.TakeSign(ref input);
                run.TakeDigits(ref input, 10);
            }
        }

        run.Buffer[run.Length] = 0;
        fixed (byte* p = run.Buffer)
        {
            byte* end;
            if (size == 4)
            {
                float single = Libc.strtof(p, &end);
                if (run.Length == 0 || end != p + run.Length) { return Outcome.Matching; }
                if (!suppressed) { *(float*)target.Ptr = single; }
            }
            else
            {
                double value = Libc.strtod(p, &end);
                if (run.Length == 0 || end != p + run.Length) { return Outcome.Matching; }
                if (!suppressed) { *(double*)target.Ptr = value; }
            }
        }
        return Outcome.Ok;
    }

    /// <summary><c>%s</c>, <c>%c</c> and <c>%[</c>. The target holds bytes, or UTF-16 units with <c>l</c>;
    /// input of the other kind is converted a character at a time.</summary>
    private Outcome ScanText(ref Input input, int spec, Length length, int width, bool suppressed, Target target,
        int setFirst, int setEnd, bool negated)
    {
        bool wideTarget = length == Length.L;
        if (!suppressed)
        {
            // MSVC reads %s, %c and %[ of a wide format into a wchar_t* as wide.
            if (_wfmt != null && length == Length.None && target.Class == TargetClass.WChar) { wideTarget = true; }
            bool fits = target.Class == TargetClass.Void || (wideTarget
                ? target.Class is TargetClass.WChar or TargetClass.Integer && target.Size == 2
                : target.Class == TargetClass.Integer && target.Size == 1);
            if (!fits) { throw Mismatch(target, spec, wideTarget ? "wide characters" : "bytes"); }
        }
        if (length is not (Length.None or Length.L))
        {
            throw new FormatException($"dotcc scanf: '%{(char)spec}' takes no length modifier but l.");
        }
        // Whether input units go to the target as they are.
        bool raw = suppressed ? (length == Length.L) == input.Wide || _wfmt != null : wideTarget == input.Wide;

        if (spec == 's') { SkipInputSpace(ref input); }
        if (input.Peek() < 0) { return Outcome.Input; }
        int max = width > 0 ? width : spec == 'c' ? 1 : int.MaxValue;
        byte* bytes = suppressed ? null : (byte*)target.Ptr;
        char* chars = suppressed ? null : (char*)target.Ptr;
        int count = 0;   // what the field width counts
        int stored = 0;
        Span<byte> utf8 = stackalloc byte[4];
        Span<char> utf16 = stackalloc char[2];
        while (count < max && input.Peek() >= 0)
        {
            int units = 1;
            int c = raw ? input.Peek() : PeekScalar(ref input, out units);
            if (spec == 's' && IsCSpace(c)) { break; }
            if (spec == '[' && InSet(setFirst, setEnd, c, scalars: !raw) == negated) { break; }
            if (raw)
            {
                input.Next();
                if (!suppressed)
                {
                    if (wideTarget) { chars[stored++] = (char)c; }
                    else { bytes[stored++] = unchecked((byte)c); }
                }
                count++;
                continue;
            }
            int read = input.Count;
            c = TakeScalar(ref input, c, units);
            // A wide target counts characters from bytes; a byte target counts the wide units it takes.
            count += wideTarget ? 1 : input.Count - read;
            if (suppressed) { continue; }
            var rune = System.Text.Rune.IsValid(c) ? new System.Text.Rune(c) : System.Text.Rune.ReplacementChar;
            if (wideTarget)
            {
                int n = rune.EncodeToUtf16(utf16);
                for (int k = 0; k < n; k++) { chars[stored++] = utf16[k]; }
            }
            else
            {
                int n = rune.EncodeToUtf8(utf8);
                for (int k = 0; k < n; k++) { bytes[stored++] = utf8[k]; }
            }
        }
        if (spec == 'c') { return count < max ? Outcome.Matching : Outcome.Ok; }
        if (stored == 0 && count == 0) { return Outcome.Matching; }
        if (!suppressed)
        {
            if (wideTarget) { chars[stored] = '\0'; }
            else { bytes[stored] = 0; }
        }
        return Outcome.Ok;
    }

    /// <summary>The character the input holds next, and how many units make it up, without reading it.</summary>
    private static int PeekScalar(ref Input input, out int units)
    {
        int u = input.Peek();
        units = 1;
        if (input.Wide)
        {
            if (char.IsHighSurrogate((char)u) && input.PeekAt(1) is var low and >= 0 && char.IsLowSurrogate((char)low))
            {
                units = 2;
                return char.ConvertToUtf32((char)u, (char)low);
            }
            return u;
        }
        Span<byte> b = stackalloc byte[4];
        int n = 0;
        b[n++] = (byte)u;
        while (n < Utf8Length(u) && input.PeekAt(n) is var next and >= 0 && (next & 0xC0) == 0x80) { b[n++] = (byte)next; }
        var status = System.Text.Rune.DecodeFromUtf8(b[..n], out var rune, out int used);
        units = Math.Max(used, 1);
        return status == System.Buffers.OperationStatus.Done ? rune.Value : System.Text.Rune.ReplacementChar.Value;
    }

    /// <summary>Read the character <see cref="PeekScalar"/> saw. A wide stream shows only the first half of a
    /// surrogate pair, so the second is joined to it here, to keep the pair whole.</summary>
    private static int TakeScalar(ref Input input, int c, int units)
    {
        for (int k = 0; k < units; k++) { input.Next(); }
        if (input.Wide && units == 1 && c is >= 0xD800 and <= 0xDBFF
            && input.Peek() is var low and >= 0xDC00 and <= 0xDFFF)
        {
            input.Next();
            return char.ConvertToUtf32((char)c, (char)low);
        }
        return c;
    }

    /// <summary>Whether <paramref name="c"/> is a member of the scanset written from
    /// <paramref name="first"/> to <paramref name="end"/>: single members and <c>a-z</c> ranges, each read
    /// as a whole character when <paramref name="scalars"/>, else as one unit of the format.</summary>
    private readonly bool InSet(int first, int end, int c, bool scalars)
    {
        int i = first;
        while (i < end)
        {
            int low = scalars ? FormatScalar(ref i) : Fmt(i++);
            int high = low;
            if (i + 1 < end && Fmt(i) == '-')
            {
                int j = i + 1;
                int to = scalars ? FormatScalar(ref j) : Fmt(j++);
                // A backwards range is its three characters.
                if (to >= low) { high = to; i = j; }
            }
            if (c >= low && c <= high) { return true; }
        }
        return false;
    }

    private static void SkipInputSpace(ref Input input)
    {
        while (IsCSpace(input.Peek())) { input.Next(); }
    }

    /// <summary>C's <c>isspace</c> in the "C" locale.</summary>
    private static bool IsCSpace(int c) => c == ' ' || c is >= '\t' and <= '\r';

    /// <summary>The value of ASCII digit <paramref name="c"/> in <paramref name="base"/>,
    /// or -1 if it is not a digit of that base.</summary>
    private static int DigitValue(int c, int @base)
    {
        int v = c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'a' and <= 'z' => c - 'a' + 10,
            >= 'A' and <= 'Z' => c - 'A' + 10,
            _ => -1,
        };
        return v >= 0 && v < @base ? v : -1;
    }
}
