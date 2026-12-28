#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DotCC.Libc;

/// <summary>
/// C <c>&lt;stdio.h&gt;</c> file I/O: the <c>FILE*</c> stream surface
/// (<c>fopen</c> / <c>fclose</c> / <c>freopen</c> / <c>fread</c> / <c>fwrite</c> /
/// <c>fseek</c> / <c>ftell</c> / <c>rewind</c> / <c>feof</c> / <c>ferror</c> /
/// <c>clearerr</c> / <c>fflush</c> + <c>remove</c> / <c>rename</c> /
/// <c>tmpfile</c>), plus the three standard streams.
/// </summary>
/// <remarks>
/// <para>
/// <b>FILE model.</b> C code always uses <c>FILE *</c>, never <c>FILE</c> by
/// value, so dotcc keeps <c>FILE</c> a tiny opaque struct (one <c>int</c> slot)
/// and lets <c>FILE*</c> stay a genuine pointer — <c>NULL</c>, <c>==</c>, and
/// <c>if (fp)</c> all work through the normal pointer machinery, no emitter
/// special-casing. The slot indexes <see cref="_files"/>, a managed table that
/// holds the real backing (<see cref="FileSlot"/>).
/// </para>
/// <para>
/// <b>Two backings.</b> Slots 0/1/2 are <c>stdin</c>/<c>stdout</c>/<c>stderr</c>
/// and route text through <see cref="Console.In"/> / <see cref="Console.Out"/> /
/// <see cref="Console.Error"/>, <i>resolved per call</i> so <c>Console.SetIn</c> /
/// <c>SetOut</c> redirection (and the functional harness's stdout capture) is
/// honored — never the raw OS handle. <c>fopen</c>'d slots wrap a
/// <see cref="FileStream"/> (binary, seekable). <c>freopen</c> swaps a slot's
/// backing while keeping the same <c>FILE*</c> identity — the standard way to
/// point <c>stdin</c>/<c>stdout</c> at a file (C99 7.19.5.4).
/// </para>
/// <para>
/// <b>Seekability.</b> <c>fseek</c>/<c>ftell</c> on a console stream return the
/// error result and set <c>errno</c> — terminals/pipes aren't seekable, which
/// is conformant. Only file-backed handles seek.
/// </para>
/// </remarks>
public static unsafe partial class Libc
{
    /// <summary>
    /// Opaque stdio handle. Holds only a slot index into <see cref="_files"/>,
    /// so a <c>FILE*</c> is a plain pointer-to-struct. Seeded as a known type
    /// name in <c>Compiler.PredefinedTypeNames</c> so user C can spell
    /// <c>FILE *fp</c> with no typedef.
    /// </summary>
    public struct FILE { public int _slot; }

    /// <summary>Managed backing for one open <see cref="FILE"/>.</summary>
    internal sealed class FileSlot
    {
        public enum K { In, Out, Err, File, Socket }
        public K Kind;
        public Stream? Stream;          // null for the console + socket kinds
        public Socket? Socket;          // socket kind only (BSD sockets, SocketLib)
        public StreamFileWriter? Writer; // lazy, file kind only
        public bool IsTemporary;        // tmpfile(): the file goes when the stream does
        public bool Eof;
        public bool Err;
        public int PendingLowSurrogate = -1; // the low half of a surrogate pair whose high half the wide
                                        // reader has handed out, the next wide character; -1 = none.
        public System.Text.Decoder? ConsoleOut; // console output kinds: assembles the
                                        // UTF-8 bytes written, a sequence split
                                        // across writes included. See ConsoleWrite.
        public byte[]? ConsoleIn;       // console input: the UTF-8 bytes of the last
        public int ConsoleInPos, ConsoleInLen; // char read, handed out one at a time.
        public int ConsoleCarry = -1;   // a char read past a lone high surrogate (-1 = none)

        private byte[] _pushed = [];    // what was pushed back, a stack: the next byte to read is last.

        /// <summary>How many bytes are pushed back and still to be read. A file's stream stands this far
        /// past where the program does.</summary>
        public int PushedCount { get; private set; }

        /// <summary>Push <paramref name="bytes"/> back, to be read in their order before anything pushed
        /// earlier and before the backing. There is no limit, as with glibc; C promises one byte.</summary>
        public void PushBack(ReadOnlySpan<byte> bytes)
        {
            if (PushedCount + bytes.Length > _pushed.Length)
            {
                Array.Resize(ref _pushed, Math.Max(PushedCount + bytes.Length, Math.Max(8, _pushed.Length * 2)));
            }
            for (int i = bytes.Length - 1; i >= 0; i--) { _pushed[PushedCount++] = bytes[i]; }
        }

        /// <summary>Put a surrogate half onto the pushback in its own three-byte form, which the wide
        /// reader decodes back to the half.</summary>
        public void PushBackSurrogate(int half) => PushBack(
            [(byte)(0xE0 | (half >> 12)), (byte)(0x80 | ((half >> 6) & 0x3F)), (byte)(0x80 | (half & 0x3F))]);

        /// <summary>Move a waiting low half into the pushback. The program is about to push something on
        /// top of it, and what was pushed last is read first.</summary>
        public void SpillLowSurrogate()
        {
            if (PendingLowSurrogate < 0) { return; }
            PushBackSurrogate(PendingLowSurrogate);
            PendingLowSurrogate = -1;
        }

        /// <summary>Take the next pushed byte if it starts the three-byte form of a low surrogate, and
        /// that whole form with it.</summary>
        public bool TryTakePushedLowSurrogate(out char low)
        {
            low = default;
            if (PushedCount < 3) { return false; }
            int b0 = _pushed[PushedCount - 1], b1 = _pushed[PushedCount - 2], b2 = _pushed[PushedCount - 3];
            if (b0 != 0xED || (b1 & 0xF0) != 0xB0 || (b2 & 0xC0) != 0x80) { return false; }
            low = (char)(0xD000 | ((b1 & 0x3F) << 6) | (b2 & 0x3F));
            PushedCount -= 3;
            return true;
        }

        /// <summary>Take the next pushed byte. <see cref="PushedCount"/> must not be zero.</summary>
        public byte TakePushed() => _pushed[--PushedCount];

        /// <summary>Forget what was pushed back and the low half still to be handed out, as a seek
        /// does.</summary>
        public void DropPushback()
        {
            PushedCount = 0;
            PendingLowSurrogate = -1;
        }

        /// <summary>Forget everything read ahead of the program or pushed back by it, for a slot that
        /// takes a new backing: none of it belongs to the new one.</summary>
        public void DropInput()
        {
            DropPushback();
            ConsoleCarry = -1;
            ConsoleInPos = ConsoleInLen = 0;
        }
    }

    // Slots 0/1/2 are the std streams. fopen() appends (or reuses a freed slot).
    private static readonly List<FileSlot?> _files = new()
    {
        new FileSlot { Kind = FileSlot.K.In },
        new FileSlot { Kind = FileSlot.K.Out },
        new FileSlot { Kind = FileSlot.K.Err },
    };
    private static readonly System.Threading.Lock _filesLock = new();   // qualified: a user type may be named `Lock`

    // Stable native FILE structs for the std streams, so stdin/stdout/stderr
    // can hand out a fixed FILE* for the program's lifetime.
    private static FILE* _stdinP, _stdoutP, _stderrP;

    // Thread-safe lazy init for the std-stream FILE*s: build under _filesLock
    // and publish only the finished pointer, so concurrent first-callers (e.g.
    // parallel test collections, or a multithreaded emitted program) hand out
    // ONE stable FILE* per std stream rather than racing to allocate two.
    private static FILE* StdStream(ref FILE* slotField, int slot)
    {
        var existing = slotField;
        if (existing != null) { return existing; }
        lock (_filesLock)
        {
            if (slotField != null) { return slotField; }
            var p = (FILE*)NativeMemory.Alloc((nuint)sizeof(FILE));
            p->_slot = slot;
            slotField = p;       // publish only after _slot is set
            return p;
        }
    }

    /// <summary>Standard input stream (<c>FILE*</c>). Routes through <see cref="Console.In"/>.</summary>
    public static FILE* stdin => StdStream(ref _stdinP, 0);

    /// <summary>Standard output stream (<c>FILE*</c>). Routes through <see cref="Console.Out"/>.</summary>
    public static FILE* stdout => StdStream(ref _stdoutP, 1);

    /// <summary>Standard error stream (<c>FILE*</c>). Routes through <see cref="Console.Error"/>.</summary>
    public static FILE* stderr => StdStream(ref _stderrP, 2);

    private static FileSlot? Slot(FILE* f)
    {
        if (f == null) { return null; }
        int i = f->_slot;
        lock (_filesLock)
        {
            return (uint)i < (uint)_files.Count ? _files[i] : null;
        }
    }

    // ---- the text accessor the wide character output (fputwc / fputws) uses.
    //      The byte functions and printf go through WriteBytesTo. ----

    // Pattern-match the slot directly (not `s?.Kind`): the `Stream: { } st`
    // sub-pattern binds the non-null backing stream and `s` binds the matched
    // (non-null) slot, so neither needs a null-forgiving `!`.
    internal static TextWriter WriterFor(FILE* f) => Slot(f) switch
    {
        { Kind: FileSlot.K.Out } => Console.Out,
        { Kind: FileSlot.K.Err } => Console.Error,
        { Kind: FileSlot.K.File, Stream: { } st } s => s.Writer ??= new StreamFileWriter(st),
        _ => TextWriter.Null, // not an output stream — drop, don't throw
    };

    // ---- byte helpers used by fputc/fputs/fgetc/fgets and the printf family ----
    //
    // For files these hit the FileStream byte-exact (C's stdio is byte-oriented);
    // for the console the bytes are decoded as UTF-8 (see ConsoleWrite), which
    // matches dotcc's UTF-8-in-char* model.

    internal static bool WriteByteTo(FILE* f, byte b) => Slot(f) is { } s && WriteByteSlot(s, b);

    /// <summary>One byte, for <c>fputc</c>. A file takes it through <see cref="Stream.WriteByte"/>, which only fills
    /// its buffer; every other backing, and a stream that cannot be written, goes the way of
    /// <see cref="WriteSlot"/>.</summary>
    private static bool WriteByteSlot(FileSlot s, byte b)
    {
        if (s.Stream is not { CanWrite: true } st) { return WriteSlot(s, new ReadOnlySpan<byte>(in b)); }
        try
        {
            lock (s) { st.WriteByte(b); }
        }
        catch (IOException) { errno = EIO; s.Err = true; return false; }
        return true;
    }

    /// <summary>Write <paramref name="bytes"/> to <paramref name="f"/>: the one way <c>fputs</c>, <c>perror</c> and
    /// the printf family reach a stream. False, with errno EBADF, when there is no such stream or it cannot be
    /// written.</summary>
    internal static bool WriteBytesTo(FILE* f, ReadOnlySpan<byte> bytes)
    {
        if (Slot(f) is { } s) { return WriteSlot(s, bytes); }
        errno = EBADF;
        return false;
    }

    /// <summary>Write <paramref name="bytes"/> to the slot's backing: a socket's connection, a file's stream, or the
    /// console. A stream that cannot be written (a file opened "r", <c>stdin</c>) sets errno and the error indicator,
    /// where C's output functions then return EOF, a short count or a negative value.</summary>
    private static bool WriteSlot(FileSlot s, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) { return true; }
        if (s.Kind == FileSlot.K.Socket) { return SocketWriteBytes(s, bytes); }
        // Only file-backed slots carry a Stream; the console kinds have none.
        if (s.Stream is { } st)
        {
            if (!st.CanWrite) { errno = EBADF; s.Err = true; return false; }
            try
            {
                lock (s) { st.Write(bytes); }
            }
            catch (IOException) { errno = EIO; s.Err = true; return false; }
            return true;
        }
        if (s.Kind is FileSlot.K.Out or FileSlot.K.Err) { ConsoleWrite(s, bytes); return true; }
        errno = EBADF;
        s.Err = true;
        return false;
    }

    /// <summary>
    /// Write bytes to a console stream (<c>stdout</c> / <c>stderr</c>) as the UTF-8
    /// text they encode. The console is a <see cref="TextWriter"/>, so bytes must
    /// become chars: a per-stream <see cref="System.Text.Decoder"/> assembles each
    /// multi-byte sequence, including one written a byte at a time (<c>putchar</c>,
    /// <c>fputc</c>) or split across two writes (CPython's buffered
    /// <c>write(1, …)</c>). A byte that is not valid UTF-8 becomes U+FFFD.
    /// </summary>
    private static void ConsoleWrite(FileSlot s, ReadOnlySpan<byte> bytes)
    {
        var decoder = s.ConsoleOut ?? System.Threading.Interlocked.CompareExchange(ref s.ConsoleOut, System.Text.Encoding.UTF8.GetDecoder(), null) ?? s.ConsoleOut;
        var chars = System.Buffers.ArrayPool<char>.Shared.Rent(bytes.Length + 4);
        try
        {
            // A decoder is not thread-safe, and one write is one piece of output, as C's stdio has it.
            lock (decoder)
            {
                int n = decoder.GetChars(bytes, chars, flush: false);
                if (n > 0) { (s.Kind == FileSlot.K.Err ? Console.Error : Console.Out).Write(chars, 0, n); }
            }
        }
        finally { System.Buffers.ArrayPool<char>.Shared.Return(chars); }
    }

    /// <summary>
    /// The next byte of console input (<c>stdin</c>). <see cref="Console.In"/> yields
    /// chars; each one (a surrogate pair as one character) is encoded back to UTF-8
    /// and handed out a byte at a time, so a C reader sees the bytes the terminal or
    /// the redirected file supplied rather than a char truncated to 8 bits.
    /// </summary>
    private static int ConsoleReadByte(FileSlot s)
    {
        if (s.ConsoleIn is { } pending && s.ConsoleInPos < s.ConsoleInLen) { return pending[s.ConsoleInPos++]; }
        int c = s.ConsoleCarry;
        if (c >= 0) { s.ConsoleCarry = -1; }
        else { c = Console.In.Read(); }
        if (c < 0x80) { return c; }   // EOF (-1) or ASCII
        Span<char> ch = stackalloc char[2];
        ch[0] = (char)c;
        int len = 1;
        if (char.IsHighSurrogate(ch[0]))
        {
            // Read, not Peek: Peek may answer -1 when nothing is buffered yet.
            int lo = Console.In.Read();
            if (lo >= 0 && char.IsLowSurrogate((char)lo)) { ch[1] = (char)lo; len = 2; }
            else { s.ConsoleCarry = lo; }
        }
        var buf = s.ConsoleIn ??= new byte[4];
        s.ConsoleInLen = System.Text.Encoding.UTF8.GetBytes(ch[..len], buf);
        s.ConsoleInPos = 1;
        return buf[0];
    }

    internal static int ReadByteFrom(FILE* f) => Slot(f) is { } s ? ReadByteSlot(s) : -1;

    private static int ReadByteSlot(FileSlot s)
    {
        // What ungetc, ungetwc or a scan pushed back comes first, whatever the backing is.
        if (s.PushedCount > 0) { return s.TakePushed(); }
        // Socket-backed fd: one byte off the connection (fgetc on an fdopen'd socket).
        if (s.Kind == FileSlot.K.Socket) { return SocketReadByte(s); }
        int r;
        if (s.Stream is { } st)
        {
            // A write-only stream (file opened "w"/"a") can't be read. C's fgetc
            // returns EOF there but sets the ERROR indicator (not the EOF one), so
            // file:read reports (nil, msg, errno) rather than a plain-EOF nil.
            if (!st.CanRead) { errno = EBADF; s.Err = true; return -1; }
            r = st.ReadByte();
        }
        else
        {
            r = ConsoleReadByte(s);
        }
        if (r < 0) { s.Eof = true; return -1; }
        return r & 0xFF;
    }

    /// <summary>Read one <c>wchar_t</c> (a UTF-16 code unit) from <paramref name="f"/>,
    /// decoding dotcc's narrow encoding (UTF-8) off the byte reader — the wide
    /// counterpart of <see cref="ReadByteFrom"/>, byte-stream-consistent (it shares
    /// the same underlying bytes and pushback). A code point above
    /// U+FFFF yields a UTF-16 surrogate pair: the high half is returned now and the
    /// low half stashed in the slot for the next call. A malformed sequence yields
    /// U+FFFD. Returns -1 (<c>WEOF</c>) at end of input.</summary>
    internal static int ReadWideFrom(FILE* f) => Slot(f) is { } s ? ReadWideSlot(s) : -1;

    private static int ReadWideSlot(FileSlot s) => ReadWideSlot(s, stackalloc byte[4], out _);

    /// <summary><see cref="ReadWideSlot(FileSlot)"/>, saying which bytes it read:
    /// <paramref name="raw"/> (4 bytes or more) gets the first <paramref name="length"/> of them, none for
    /// a low half that was waiting.</summary>
    private static int ReadWideSlot(FileSlot s, Span<byte> raw, out int length)
    {
        length = 0;
        if (s.PendingLowSurrogate >= 0) { int p = s.PendingLowSurrogate; s.PendingLowSurrogate = -1; return p; }
        int b0 = ReadByteSlot(s);
        if (b0 < 0) { return -1; }
        raw[length++] = (byte)b0;
        if (b0 < 0x80) { return b0; }
        int n, cp;
        if ((b0 & 0xE0) == 0xC0) { n = 1; cp = b0 & 0x1F; }
        else if ((b0 & 0xF0) == 0xE0) { n = 2; cp = b0 & 0x0F; }
        else if ((b0 & 0xF8) == 0xF0) { n = 3; cp = b0 & 0x07; }
        else { return 0xFFFD; }                       // stray continuation / invalid lead
        for (int i = 0; i < n; i++)
        {
            int b = ReadByteSlot(s);
            if (b < 0) { return 0xFFFD; }             // truncated
            raw[length++] = (byte)b;
            if ((b & 0xC0) != 0x80) { return 0xFFFD; }   // invalid
            cp = (cp << 6) | (b & 0x3F);
        }
        if (cp > 0xFFFF)
        {
            cp -= 0x10000;
            s.PendingLowSurrogate = 0xDC00 + (cp & 0x3FF);    // low surrogate returned next call
            return 0xD800 + (cp >> 10);                       // high surrogate now
        }
        return cp;
    }

    /// <summary>Push one <c>wchar_t</c> back so the next <see cref="ReadWideFrom"/>
    /// returns it (the wide <c>ungetc</c>): its UTF-8 bytes go onto the stream's pushback, so
    /// <c>fgetc</c> sees them too. A high half pushed where its low half is next (waiting, or pushed
    /// just before) puts the pair's four bytes back. A half on its own takes its own three-byte
    /// form. Pushing <c>WEOF</c> fails. Clears the slot's EOF flag.</summary>
    internal static int UngetWideTo(FILE* f, int c)
    {
        if (c < 0 || Slot(f) is not { } s) { return -1; }
        char unit = (char)c;
        s.Eof = false;
        if (char.IsHighSurrogate(unit))
        {
            char low;
            if (s.PendingLowSurrogate >= 0) { low = (char)s.PendingLowSurrogate; s.PendingLowSurrogate = -1; }
            else if (!s.TryTakePushedLowSurrogate(out low)) { s.PushBackSurrogate(unit); return unit; }
            Span<byte> pair = stackalloc byte[4];
            s.PushBack(pair[..new System.Text.Rune(unit, low).EncodeToUtf8(pair)]);
            return unit;
        }
        s.SpillLowSurrogate();
        if (System.Text.Rune.TryCreate(unit, out var rune))
        {
            Span<byte> utf8 = stackalloc byte[4];
            s.PushBack(utf8[..rune.EncodeToUtf8(utf8)]);
        }
        else
        {
            s.PushBackSurrogate(unit);
        }
        return unit;
    }

    // ---------------------------------------------------------------------
    // What scanf reads through (ScanfReader)
    // ---------------------------------------------------------------------

    /// <summary>The open slot a scan of <paramref name="f"/> reads, or null.</summary>
    internal static FileSlot? ScanSlot(FILE* f) => Slot(f);

    /// <summary>The next byte for a narrow scan, read as <c>fgetc</c> reads it, so the end-of-file and
    /// error indicators are set the same way. -1 at the end or on an error.</summary>
    internal static int ScanReadByte(FileSlot s) => ReadByteSlot(s);

    /// <summary>Give back the bytes a scan read and did not use, so the next reader gets them. The
    /// end-of-file indicator stays as the scan left it.</summary>
    internal static void UnreadBytes(FileSlot s, ReadOnlySpan<byte> bytes) => s.PushBack(bytes);

    /// <summary>The next <c>wchar_t</c> for a wide scan, read as <c>fgetwc</c> reads it.
    /// <paramref name="raw"/> (4 bytes) gets the <paramref name="length"/> bytes it came from, none for a
    /// low half that was waiting.</summary>
    internal static int ScanReadWide(FileSlot s, Span<byte> raw, out int length) => ReadWideSlot(s, raw, out length);

    /// <summary>Give back the unit the last <see cref="ScanReadWide"/> returned: exactly the bytes it read,
    /// which takes back the low half a high one left waiting. A unit that read none waits again.</summary>
    internal static void ScanUnreadWide(FileSlot s, int unit, ReadOnlySpan<byte> raw)
    {
        if (raw.IsEmpty) { s.PendingLowSurrogate = unit; return; }
        s.PendingLowSurrogate = -1;
        UnreadBytes(s, raw);
    }

    // ---------------------------------------------------------------------
    // fopen / freopen / fclose
    // ---------------------------------------------------------------------

    /// <summary>
    /// <c>fopen(path, mode)</c> — open <paramref name="path"/> per the C mode
    /// string (<c>r</c>/<c>w</c>/<c>a</c>, optional <c>+</c> for read-write,
    /// optional <c>b</c> ignored — .NET streams are binary). Returns a
    /// <c>FILE*</c> or <c>null</c> (with <c>errno</c> set) on failure.
    /// </summary>
    public static FILE* fopen(byte* path, byte* mode)
    {
        if (path == null || mode == null) { errno = EINVAL; return null; }
        var p = HostPath(path);
        if (!ParseMode(mode, out var fileMode, out var access)) { errno = EINVAL; return null; }
        Stream stream;
        // The well-known Unix device files, backed by synthetic streams so C code
        // that uses them works on every host (on Windows the paths don't exist;
        // even on Unix, /dev/full's "writes accepted, flush fails" needs the C
        // stdio buffering dotcc doesn't have). /dev/null discards writes and reads
        // EOF; /dev/full accepts writes but fails to flush (ENOSPC).
        if (p == "/dev/null") { stream = Stream.Null; }
        else if (p == "/dev/full") { stream = new FullDeviceStream(); }
        else
        {
            try
            {
                stream = new FileStream(p, fileMode, access,
                    FileShare.ReadWrite | FileShare.Delete);  // Unix-like: allow concurrent open + unlink/rename
            }
            catch (ArgumentException) { errno = EINVAL; return null; }
            catch (FileNotFoundException) { errno = ENOENT; return null; }
            catch (DirectoryNotFoundException) { errno = ENOENT; return null; }
            catch (UnauthorizedAccessException) { errno = EACCES; return null; }
            catch (IOException) { errno = EIO; return null; }
        }
        int slot = RegisterFileSlot(stream);
        var fp = (FILE*)NativeMemory.Alloc((nuint)sizeof(FILE));
        fp->_slot = slot;
        return fp;
    }

    /// <summary>
    /// <c>freopen(path, mode, stream)</c> — reassociate the existing
    /// <paramref name="stream"/> handle with <paramref name="path"/>, keeping
    /// the same <c>FILE*</c> (C99 7.19.5.4; the canonical way to redirect
    /// <c>stdin</c>/<c>stdout</c> to a file). Returns <paramref name="stream"/>
    /// on success, or <c>null</c> (closing the stream) on failure.
    /// </summary>
    public static FILE* freopen(byte* path, byte* mode, FILE* stream)
    {
        var slot = Slot(stream);
        if (slot == null || mode == null) { errno = EINVAL; return null; }
        // path == NULL: C says change mode of the existing stream — we have no
        // mode state to change, so just return the stream unchanged.
        if (path == null) { return stream; }
        if (!ParseMode(mode, out var fileMode, out var access)) { errno = EINVAL; return null; }
        var p = HostPath(path);
        Stream newStream;
        try
        {
            newStream = new FileStream(p, fileMode, access,
                FileShare.ReadWrite | FileShare.Delete);  // Unix-like: allow concurrent open + unlink/rename
        }
        catch (FileNotFoundException) { errno = ENOENT; CloseSlot(slot); return null; }
        catch (DirectoryNotFoundException) { errno = ENOENT; CloseSlot(slot); return null; }
        catch (UnauthorizedAccessException) { errno = EACCES; CloseSlot(slot); return null; }
        catch (IOException) { errno = EIO; CloseSlot(slot); return null; }
        // Drop the old backing, adopt the new file backing in place.
        slot.Writer?.Flush();
        slot.Stream?.Dispose();
        slot.DropInput();
        slot.Kind = FileSlot.K.File;
        slot.Stream = newStream;
        slot.Writer = null;
        slot.Eof = false;
        slot.Err = false;
        return stream;
    }

    /// <summary>
    /// <c>fclose(stream)</c> — flush and close a <c>fopen</c>'d stream. Returns
    /// 0 on success, <c>EOF</c> on error. Closing a std stream flushes it but
    /// leaves the slot usable.
    /// </summary>
    public static int fclose(FILE* stream)
    {
        var slot = Slot(stream);
        if (slot == null) { return -1; }
        // Invalidate the slot index BEFORE freeing, so a double-fclose on the
        // same FILE* won't read freed memory and corrupt a different file's slot.
        int savedSlot = stream->_slot;
        stream->_slot = -1;
        CloseSlot(slot);
        // Free the native FILE struct (but never the cached std-stream structs).
        if (stream != _stdinP && stream != _stdoutP && stream != _stderrP)
        {
            NativeMemory.Free(stream);
        }
        return 0;
    }

    /// <summary>
    /// POSIX <c>fileno(stream)</c> — the fd behind a stream. dotcc's slot
    /// indices ARE its fds (0/1/2 = std streams, fopen'd slots follow), so
    /// this is just the stored index. -1 for NULL / a closed stream.
    /// </summary>
    public static int fileno(FILE* stream) => stream == null ? -1 : stream->_slot;

    /// <summary>POSIX <c>fdopen(fd, mode)</c>: a stream over the open descriptor
    /// <paramref name="fd"/>. dotcc's FILE slots are the fds, so the stream is that slot, and
    /// closing it closes the fd. The mode must parse; the stream keeps the access the fd was
    /// opened with. Null, with errno EINVAL for a bad mode or EBADF for an fd not open.</summary>
    public static FILE* fdopen(int fd, byte* mode)
    {
        if (mode == null || !ParseMode(mode, out _, out _)) { errno = EINVAL; return null; }
        if (SlotByFd(fd) == null) { errno = EBADF; return null; }
        var fp = (FILE*)NativeMemory.Alloc((nuint)sizeof(FILE));
        fp->_slot = fd;
        return fp;
    }

    /// <summary>
    /// POSIX <c>close(fd)</c> — close by fd. The slot-level half of
    /// <see cref="fclose"/> (no <c>FILE*</c> to free — a caller holding one,
    /// chibi's fd-port finalizer, frees it via <c>fclose</c> separately).
    /// Closing 0/1/2 flushes and keeps the std stream usable, like fclose.
    /// </summary>
    public static int close(int fd)
    {
        var slot = SlotByFd(fd);
        if (slot == null) { errno = EBADF; return -1; }
        CloseSlot(slot);
        return 0;
    }

    /// <summary>POSIX <c>read(fd, buf, count)</c> — byte-level fd read over the
    /// slot's backing (file stream, or Console.In for fd 0). A socket fd is received from directly, past
    /// what <c>ungetc</c> pushed on a stream over it: POSIX keeps <c>read</c> apart from stdio.</summary>
    public static long read(int fd, void* buf, ulong count)
    {
        var s = SlotByFd(fd);
        if (s == null) { errno = EBADF; return -1; }
        // A socket fd must return whatever is available NOW (up to count), not block
        // for the full count like the file byte-loop below would — one Receive.
        if (s.Kind == FileSlot.K.Socket) { return SocketRecvInto(s, buf, count, 0); }
        var dst = (byte*)buf;
        long got = 0;
        for (; (ulong)got < count; got++)
        {
            int b = ReadByteSlot(s);
            if (b < 0) { break; }
            dst[got] = (byte)b;
        }
        return got;
    }

    /// <summary>POSIX <c>write(fd, buf, count)</c> — byte-level fd write over the
    /// slot's backing (file stream, or Console.Out/.Error for fds 1/2).</summary>
    public static long write(int fd, void* buf, ulong count)
    {
        var s = SlotByFd(fd);
        if (s == null) { errno = EBADF; return -1; }
        // Socket fd: send's own count, which may be short of the buffer.
        if (s.Kind == FileSlot.K.Socket) { return SocketSendFrom(s, buf, count, 0); }
        var written = WriteBlock(s, (byte*)buf, count);
        return (long)written;
    }

    /// <summary>Write <paramref name="count"/> bytes at <paramref name="src"/> to the slot, a chunk that a span can
    /// view at a time, and return how many went out before the first chunk that could not be written.</summary>
    private static ulong WriteBlock(FileSlot s, byte* src, ulong count)
    {
        ulong done = 0;
        while (done < count)
        {
            var chunk = (int)Math.Min(count - done, 1UL << 20);
            if (!WriteSlot(s, new ReadOnlySpan<byte>(src + done, chunk))) { break; }
            done += (ulong)chunk;
        }
        return done;
    }

    /// <summary>POSIX <c>lseek(fd, offset, whence)</c> — reposition an fd's
    /// backing file stream; returns the resulting absolute offset, or -1 (ESPIPE)
    /// on a non-seekable slot (a console stream). Unlike <c>fseek</c> it returns
    /// the new offset, not 0. Used by chibi's <c>(chibi io)</c> custom ports.</summary>
    public static long lseek(int fd, long offset, int whence)
    {
        var s = SlotByFd(fd);
        if (s == null || s.Kind != FileSlot.K.File || s.Stream is not { CanSeek: true } st)
        {
            errno = ESPIPE;
            return -1;
        }
        try { return SeekSlot(s, st, offset, whence); }
        catch (IOException) { errno = EIO; return -1; }
    }

    /// <summary>Move a file slot, for <c>fseek</c> and <c>lseek</c>, and return the new position.
    /// <c>SEEK_CUR</c> counts from where the program stands (what <c>ftell</c> says), which is before
    /// what was pushed back. A move that succeeds drops that and clears the end-of-file
    /// indicator.</summary>
    private static long SeekSlot(FileSlot s, Stream st, long offset, int whence)
    {
        long pos = whence switch
        {
            SEEK_CUR => st.Seek(offset - s.PushedCount, SeekOrigin.Current),
            SEEK_END => st.Seek(offset, SeekOrigin.End),
            _ => st.Seek(offset, SeekOrigin.Begin),
        };
        s.DropPushback();
        s.Eof = false;
        return pos;
    }

    /// <summary>The open slot behind a POSIX fd (dotcc fds ARE slot indices),
    /// or null. Shared by <c>close</c>/<c>read</c>/<c>write</c>/<c>fstat</c>.</summary>
    private static FileSlot? SlotByFd(int fd)
    {
        lock (_filesLock) { return (uint)fd < (uint)_files.Count ? _files[fd] : null; }
    }

    private static void CloseSlot(FileSlot slot)
    {
        if (slot.Kind == FileSlot.K.Socket)
        {
            // close(sockfd): Dispose closes the handle (sending FIN for a connected
            // TCP socket, like close(2)). Then the slot index is freed for reuse.
            slot.Socket?.Dispose();
            slot.Socket = null;
            lock (_filesLock)
            {
                int idx = _files.IndexOf(slot);
                if (idx >= 3) { _files[idx] = null; }
            }
            return;
        }
        if (slot.Kind == FileSlot.K.File)
        {
            slot.Writer?.Flush();
            slot.Stream?.Dispose();
            slot.Stream = null;
            slot.Writer = null;
            // Mark the table entry reusable by a later fopen.
            lock (_filesLock)
            {
                int idx = _files.IndexOf(slot);
                if (idx >= 3) { _files[idx] = null; }
            }
        }
        else
        {
            // Std stream: flush, keep usable.
            (slot.Kind == FileSlot.K.Err ? Console.Error : Console.Out).Flush();
        }
    }

    private static int RegisterFileSlot(Stream stream, bool isTemporary = false)
    {
        var slot = new FileSlot { Kind = FileSlot.K.File, Stream = stream, IsTemporary = isTemporary };
        lock (_filesLock)
        {
            for (int i = 3; i < _files.Count; i++)
            {
                if (_files[i] == null) { _files[i] = slot; return i; }
            }
            _files.Add(slot);
            return _files.Count - 1;
        }
    }

    private static bool ParseMode(byte* mode, out FileMode fileMode, out FileAccess access)
    {
        fileMode = FileMode.Open;
        access = FileAccess.Read;
        byte first = *mode;
        bool plus = false;
        for (byte* m = mode; *m != 0; m++) { if (*m == (byte)'+') { plus = true; } }
        switch (first)
        {
            case (byte)'r':
                fileMode = FileMode.Open;
                access = plus ? FileAccess.ReadWrite : FileAccess.Read;
                return true;
            case (byte)'w':
                fileMode = FileMode.Create;
                access = plus ? FileAccess.ReadWrite : FileAccess.Write;
                return true;
            case (byte)'a':
                fileMode = FileMode.Append;
                access = FileAccess.Write; // .NET forbids Append+Read; a+ degrades to write-at-end
                return true;
            default:
                return false;
        }
    }

    // ---------------------------------------------------------------------
    // Positioning + status
    // ---------------------------------------------------------------------

    /// <summary><c>SEEK_SET</c> / <c>SEEK_CUR</c> / <c>SEEK_END</c>.</summary>
    public const int SEEK_SET = 0, SEEK_CUR = 1, SEEK_END = 2;

    /// <summary>
    /// <c>fseek(stream, offset, whence)</c> — reposition a file stream.
    /// Returns 0 on success, nonzero on error (non-seekable console stream
    /// sets <c>errno</c> = ESPIPE). Clears EOF on success, per C.
    /// </summary>
    public static int fseek(FILE* stream, long offset, int whence)
    {
        var slot = Slot(stream);
        if (slot == null || slot.Kind != FileSlot.K.File || slot.Stream is not { CanSeek: true } st)
        {
            errno = ESPIPE;
            return -1;
        }
        try { SeekSlot(slot, st, offset, whence); }
        catch (IOException) { errno = EIO; return -1; }
        return 0;
    }

    /// <summary><c>ftell(stream)</c> — current file position, or -1
    /// (errno ESPIPE) on a non-seekable stream.</summary>
    public static long ftell(FILE* stream)
    {
        var slot = Slot(stream);
        if (slot == null || slot.Kind != FileSlot.K.File || slot.Stream is not { CanSeek: true } st)
        {
            errno = ESPIPE;
            return -1;
        }
        return FilePosition(slot, st);
    }

    /// <summary>Where a file stream stands for the program: before what was pushed back. Negative after an
    /// <c>ungetc</c> at the start of the file, where C leaves the position indeterminate.</summary>
    private static long FilePosition(FileSlot slot, Stream st) => st.Position - slot.PushedCount;

    /// <summary><c>rewind(stream)</c> ≡ <c>fseek(stream, 0, SEEK_SET)</c> and
    /// clears the error indicator.</summary>
    public static void rewind(FILE* stream)
    {
        fseek(stream, 0, SEEK_SET);
        var slot = Slot(stream);
        if (slot != null) { slot.Err = false; }
    }

    /// <summary><c>feof(stream)</c> — nonzero once a read hit end-of-file.</summary>
    public static int feof(FILE* stream) => Slot(stream)?.Eof == true ? 1 : 0;

    /// <summary><c>ferror(stream)</c> — nonzero if an error occurred on the stream.</summary>
    public static int ferror(FILE* stream) => Slot(stream)?.Err == true ? 1 : 0;

    /// <summary><c>clearerr(stream)</c> — clear the EOF and error indicators.</summary>
    public static void clearerr(FILE* stream)
    {
        var slot = Slot(stream);
        if (slot != null) { slot.Eof = false; slot.Err = false; }
    }

    /// <summary>
    /// <c>ungetc(c, stream)</c> — push one byte back so the next read on
    /// <paramref name="stream"/> returns it (Lua's number/look-ahead lexing in
    /// liolib leans on this). Any number of bytes may be pushed, read last one
    /// first, as with glibc (C promises one). Pushing <c>EOF</c> fails. Clears the
    /// EOF indicator on success. Returns the pushed byte, or <c>EOF</c> on failure.
    /// Every reader sees it; <c>fseek</c> drops it and <c>ftell</c> counts it.
    /// </summary>
    public static int ungetc(int c, FILE* stream)
    {
        var slot = Slot(stream);
        if (slot == null || c == -1) { return -1; }
        byte b = (byte)c;
        slot.SpillLowSurrogate();
        slot.PushBack(new ReadOnlySpan<byte>(in b));
        slot.Eof = false;
        return b;
    }

    /// <summary>
    /// <c>setvbuf(stream, buf, mode, size)</c> — request a buffering mode
    /// (<c>_IOFBF</c>=0 / <c>_IOLBF</c>=1 / <c>_IONBF</c>=2; see include/stdio.h).
    /// dotcc's streams are managed and the BCL owns buffering, so this is a
    /// validated no-op: returns 0 for a valid stream + recognized mode, nonzero
    /// otherwise. The caller's buffer is never adopted.
    /// </summary>
    public static int setvbuf(FILE* stream, byte* buf, int mode, ulong size)
    {
        if (Slot(stream) == null || mode < 0 || mode > 2) { return -1; }
        return 0;
    }

    // Shared buffer returned by tmpnam(NULL); kept in sync with L_tmpnam.
    private static byte* _tmpnamBuf;

    /// <summary>
    /// <c>tmpnam(s)</c> — produce a unique temp-file name (NOT created on disk,
    /// per C). Writes into <paramref name="s"/> (which must hold at least
    /// <c>L_tmpnam</c> bytes) when non-NULL, else into a shared internal buffer;
    /// returns that buffer, or <c>NULL</c> if no name fitting <c>L_tmpnam</c>
    /// could be produced. Uses the OS temp directory + a random component.
    /// </summary>
    public static byte* tmpnam(byte* s)
    {
        const int LTmpnam = 260;  // keep in sync with L_tmpnam in include/stdio.h
        var name = ViewPath(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        var bytes = Encoding.UTF8.GetBytes(name);
        if (bytes.Length + 1 > LTmpnam) { return null; }
        // tmpnam(NULL) is non-reentrant by spec (shared buffer, overwritten by a
        // later call), but the buffer's one-time ALLOCATION must still be
        // race-free or two first-callers leak/clobber it. Guard just the alloc.
        if (s == null && _tmpnamBuf == null)
        {
            lock (_filesLock)
            {
                // `??=` isn't valid on a pointer type — explicit check.
                if (_tmpnamBuf == null) { _tmpnamBuf = (byte*)NativeMemory.Alloc((nuint)LTmpnam); }
            }
        }
        byte* dst = s != null ? s : _tmpnamBuf;
        for (int i = 0; i < bytes.Length; i++) { dst[i] = bytes[i]; }
        dst[bytes.Length] = 0;
        return dst;
    }

    /// <summary><c>fflush(stream)</c> — flush buffered output; <c>fflush(NULL)</c>
    /// flushes every open stream (C11 7.21.5.2). Returns 0, or <c>EOF</c> when a
    /// stream could not take what was buffered for it.</summary>
    public static int fflush(FILE* stream)
    {
        if (stream == null) { return FlushOpenStreams() ? 0 : -1; }
        if (Slot(stream) is { } slot) { return FlushSlot(slot) ? 0 : -1; }
        Console.Out.Flush();
        return 0;
    }

    /// <summary>Flush one stream. False when the device couldn't accept the buffered data (a full
    /// disk, or the synthetic /dev/full): C's fflush then returns EOF and sets the error indicator,
    /// so file:flush reports (nil, msg, errno).</summary>
    private static bool FlushSlot(FileSlot slot)
    {
        try
        {
            switch (slot.Kind)
            {
                case FileSlot.K.File: slot.Writer?.Flush(); slot.Stream?.Flush(); break;
                case FileSlot.K.Err: Console.Error.Flush(); break;
                default: Console.Out.Flush(); break;
            }
            return true;
        }
        catch (IOException)
        {
            errno = ENOSPC;
            slot.Err = true;
            return false;
        }
    }

    /// <summary>The streams open now. A copy, so a flush can block without holding the table.</summary>
    private static List<FileSlot> OpenStreams()
    {
        var open = new List<FileSlot>();
        lock (_filesLock)
        {
            foreach (var slot in _files)
            {
                if (slot is not null) { open.Add(slot); }
            }
        }
        return open;
    }

    /// <summary>Flush every open stream that can be written: what <c>fflush(NULL)</c> does. False when one
    /// of them failed; the others are flushed all the same.</summary>
    private static bool FlushOpenStreams()
    {
        bool ok = true;
        foreach (var slot in OpenStreams())
        {
            // Input has nothing to flush, and flushing a FileStream being read moves its position.
            bool output = slot.Kind is FileSlot.K.Out or FileSlot.K.Err || slot is { Kind: FileSlot.K.File, Stream.CanWrite: true };
            if (output && !FlushSlot(slot)) { ok = false; }
        }
        return ok;
    }

    /// <summary>What the end of the program does to the streams still open (C11 7.22.4.4p4, GH #397): their
    /// buffered output is written, and the files <see cref="tmpfile"/> made are removed. .NET does neither
    /// by itself, as a <see cref="FileStream"/> never disposed loses its buffer. The other streams stay
    /// open, for the process's end to close: another thread may still be using one.</summary>
    private static void CloseStreamsAtExit()
    {
        FlushOpenStreams();
        foreach (var slot in OpenStreams())
        {
            if (slot.IsTemporary) { CloseSlot(slot); }
        }
    }

    // ---------------------------------------------------------------------
    // Binary I/O
    // ---------------------------------------------------------------------

    /// <summary>
    /// <c>fread(ptr, size, nmemb, stream)</c> — read up to
    /// <paramref name="nmemb"/> elements of <paramref name="size"/> bytes.
    /// Returns the number of complete elements read (&lt; nmemb at EOF). Sets
    /// the EOF indicator when input runs out.
    /// </summary>
    public static ulong fread(void* ptr, ulong size, ulong nmemb, FILE* stream)
    {
        if (size == 0 || nmemb == 0) { return 0; }
        var dst = (byte*)ptr;
        ulong total = size * nmemb;
        ulong got = 0;
        for (; got < total; got++)
        {
            int b = ReadByteFrom(stream);
            if (b < 0) { break; }
            dst[got] = (byte)b;
        }
        return got / size; // complete elements
    }

    /// <summary>
    /// <c>fwrite(ptr, size, nmemb, stream)</c> — write
    /// <paramref name="nmemb"/> elements of <paramref name="size"/> bytes.
    /// Returns the number of complete elements written.
    /// </summary>
    public static ulong fwrite(void* ptr, ulong size, ulong nmemb, FILE* stream)
    {
        if (size == 0 || nmemb == 0) { return 0; }
        if (Slot(stream) is not { } s)
        {
            errno = EBADF;
            return 0;
        }
        // C's fwrite returns the count of COMPLETE elements written. A stream that
        // cannot be written (e.g. a read-only one) sets errno and the error
        // indicator, so g_write's `numbytes < len` check reports the failure.
        return WriteBlock(s, (byte*)ptr, size * nmemb) / size;
    }

    // ---------------------------------------------------------------------
    // Filesystem helpers
    // ---------------------------------------------------------------------

    /// <summary><c>remove(path)</c> — delete a file. 0 on success, -1 (errno) on failure.</summary>
    public static int remove(byte* path)
    {
        var p = HostPath(path);
        try
        {
            // .NET's File.Delete is a silent no-op on a missing file, but C's
            // remove() fails with ENOENT — so check existence first (Lua relies on
            // a second remove of the same file returning an error). remove() also
            // unlinks an empty directory in C, so handle that too.
            if (File.Exists(p)) { File.Delete(p); return 0; }
            if (Directory.Exists(p)) { Directory.Delete(p); return 0; }
            errno = ENOENT; return -1;
        }
        catch (FileNotFoundException) { errno = ENOENT; return -1; }
        catch (DirectoryNotFoundException) { errno = ENOENT; return -1; }
        catch (IOException) { errno = EIO; return -1; }
        catch (UnauthorizedAccessException) { errno = EACCES; return -1; }
    }

    /// <summary><c>rename(old, new)</c> — rename/move a file. 0 on success, -1 (errno) on failure.</summary>
    public static int rename(byte* oldp, byte* newp)
    {
        try
        {
            File.Move(HostPath(oldp),
                      HostPath(newp), overwrite: true);
            return 0;
        }
        catch (FileNotFoundException) { errno = ENOENT; return -1; }
        catch (DirectoryNotFoundException) { errno = ENOENT; return -1; }
        catch (IOException) { errno = EIO; return -1; }
        catch (UnauthorizedAccessException) { errno = EACCES; return -1; }
    }

    /// <summary>
    /// <c>tmpfile()</c> — open an anonymous read/write temp file that is
    /// deleted on close. Returns a <c>FILE*</c> or <c>null</c> on failure.
    /// </summary>
    public static FILE* tmpfile()
    {
        Stream stream;
        try
        {
            var path = Path.GetTempFileName();
            stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite,
                FileShare.None, bufferSize: 4096, FileOptions.DeleteOnClose);
        }
        catch (IOException) { errno = EIO; return null; }
        int slot = RegisterFileSlot(stream, isTemporary: true);
        var fp = (FILE*)NativeMemory.Alloc((nuint)sizeof(FILE));
        fp->_slot = slot;
        return fp;
    }

    // ---------------------------------------------------------------------
    // File-backed writer adapter and the synthetic /dev/full
    // ---------------------------------------------------------------------

    /// <summary>
    /// Unbuffered <see cref="TextWriter"/> over a byte <see cref="Stream"/>:
    /// each write encodes UTF-8 straight to the stream, so wide character output
    /// (<c>fputws</c>) and byte output (<c>fprintf</c>/<c>fputc</c>/<c>fwrite</c>) on the
    /// same handle stay correctly ordered.
    /// </summary>
    internal sealed class StreamFileWriter : TextWriter
    {
        private readonly Stream _s;
        public StreamFileWriter(Stream s) { _s = s; }
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char c)
        {
            if (c < 0x80) { _s.WriteByte((byte)c); return; }
            Span<char> one = stackalloc char[1] { c };
            Span<byte> buf = stackalloc byte[4];
            int n = Encoding.UTF8.GetBytes(one, buf);
            _s.Write(buf[..n]);
        }

        public override void Write(string? value)
        {
            if (string.IsNullOrEmpty(value)) { return; }
            var bytes = Encoding.UTF8.GetBytes(value);
            _s.Write(bytes, 0, bytes.Length);
        }

        public override void Flush() => _s.Flush();
    }

    /// <summary>
    /// Synthetic backing for the Unix <c>/dev/full</c> device: writes are accepted
    /// (as if buffered into the kernel) but <c>Flush</c> always fails with a
    /// "no space" <see cref="IOException"/> — which <see cref="fflush"/> turns into
    /// an EOF result. Reads return EOF. <c>Dispose</c> never flushes (so
    /// <c>fclose</c> on it still succeeds), matching what testes/files.lua expects.
    /// </summary>
    private sealed class FullDeviceStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Write(byte[] buffer, int offset, int count) { }  // accepted
        public override void WriteByte(byte value) { }                        // accepted
        public override int Read(byte[] buffer, int offset, int count) => 0;  // EOF
        public override int ReadByte() => -1;                                 // EOF
        public override void Flush() => throw new IOException("No space left on device");
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        protected override void Dispose(bool disposing) { /* never flushes / throws */ }
    }
}
