#nullable enable

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DotCC.Libc;

/// <summary>
/// C99 <c>&lt;stdlib.h&gt;</c> surface beyond the four primitives already in
/// <see cref="Libc"/> proper (<c>malloc</c> / <c>free</c> + <c>strtod</c> /
/// <c>atof</c>): integer string-conversion, integer arithmetic helpers,
/// allocation extras, pseudo-random numbers, environment access, program
/// control, and generic <c>qsort</c> / <c>bsearch</c>.
/// </summary>
/// <remarks>
/// The <c>div_t</c> / <c>ldiv_t</c> / <c>lldiv_t</c> result structs are
/// runtime-owned: <c>&lt;stdlib.h&gt;</c> declares the same bodies for the IR
/// (<c>RuntimeTypeNames.IsRuntimeOwnedAggregate</c>), the backend emits no C#
/// type for them, and the typedef names resolve here through
/// <c>using static Libc;</c>. <c>RuntimeOwnedAggregateTests</c> keeps the two in
/// sync. <c>qsort</c> /
/// <c>bsearch</c> take a C# function pointer (<c>delegate*</c>) for the
/// comparator — AOT-clean, no delegate allocation — which dotcc produces by
/// decaying a bare comparator name to <c>&amp;cmp</c> at the call site.
/// </remarks>
public static unsafe partial class Libc
{
    // div/ldiv/lldiv result structs. dotcc maps C `long` and `long long` both
    // to C# `long` (LP64), so ldiv_t and lldiv_t share a shape but stay
    // distinct named types so user code's spelling resolves.

    /// <summary><c>div_t</c> — quotient/remainder pair for <see cref="div"/>.</summary>
    public struct div_t { public int quot; public int rem; }

    /// <summary><c>ldiv_t</c> — quotient/remainder pair for <see cref="ldiv"/>.</summary>
    public struct ldiv_t { public long quot; public long rem; }

    /// <summary><c>lldiv_t</c> — quotient/remainder pair for <see cref="lldiv"/>.</summary>
    public struct lldiv_t { public long quot; public long rem; }

    // ---------------------------------------------------------------------
    // String → integer conversions
    // ---------------------------------------------------------------------

    private static int DigitVal(byte b)
    {
        if (b >= (byte)'0' && b <= (byte)'9') { return b - '0'; }
        if (b >= (byte)'a' && b <= (byte)'z') { return b - 'a' + 10; }
        if (b >= (byte)'A' && b <= (byte)'Z') { return b - 'A' + 10; }
        return -1;
    }

    /// <summary>Resolve the effective base at <paramref name="p"/>, the first byte after the
    /// whitespace and the sign that the caller has taken: <paramref name="base"/> 0 auto-detects
    /// (<c>0x</c> is 16, a leading <c>0</c> is 8, else 10), and base 16 tolerates an optional
    /// <c>0x</c> prefix. A prefix counts only when a hex digit follows it, so <c>"0xg"</c> is the
    /// number 0 and ends at the <c>x</c>. Advances <paramref name="p"/> past a consumed prefix.</summary>
    private static int NormalizeBase(ref byte* p, int @base)
    {
        bool prefix = p[0] == (byte)'0' && (p[1] == (byte)'x' || p[1] == (byte)'X')
            && DigitVal(p[2]) is >= 0 and < 16;
        if ((@base == 0 || @base == 16) && prefix) { p += 2; return 16; }
        if (@base != 0) { return @base; }
        return *p == (byte)'0' ? 8 : 10;   // the leading '0' is consumed later as an octal digit
    }

    /// <summary>Signed 64-bit core shared by strtol/strtoll (dotcc's
    /// <c>long</c> == <c>long long</c> == 64-bit). Clamps to LONG_MIN/MAX and
    /// sets <see cref="errno"/> to ERANGE on overflow.</summary>
    private static long StrtollCore(byte* nptr, byte** endptr, int @base)
    {
        byte* p = nptr;
        while (*p == (byte)' ' || (*p >= 9 && *p <= 13)) { p++; }
        bool neg = false;
        if (*p == (byte)'+' || *p == (byte)'-') { neg = *p == (byte)'-'; p++; }

        @base = NormalizeBase(ref p, @base);

        ulong cutoff = neg ? (ulong)long.MaxValue + 1UL : (ulong)long.MaxValue;
        ulong cutlim = cutoff % (ulong)@base;
        cutoff /= (ulong)@base;

        bool any = false, overflow = false;
        ulong acc = 0;
        for (; ; p++)
        {
            int d = DigitVal(*p);
            if (d < 0 || d >= @base) { break; }
            any = true;
            if (overflow) { continue; }
            if (acc > cutoff || (acc == cutoff && (ulong)d > cutlim)) { overflow = true; continue; }
            acc = acc * (ulong)@base + (ulong)d;
        }

        if (endptr != null) { *endptr = any ? p : nptr; }
        if (overflow) { errno = ERANGE; return neg ? long.MinValue : long.MaxValue; }
        return unchecked((long)(neg ? 0UL - acc : acc));
    }

    /// <summary>Unsigned 64-bit core shared by strtoul/strtoull. Clamps to
    /// ULONG_MAX and sets <see cref="errno"/> to ERANGE on overflow. A leading
    /// minus negates the result modulo 2^64 (per C).</summary>
    private static ulong StrtoullCore(byte* nptr, byte** endptr, int @base)
    {
        byte* p = nptr;
        while (*p == (byte)' ' || (*p >= 9 && *p <= 13)) { p++; }
        bool neg = false;
        if (*p == (byte)'+' || *p == (byte)'-') { neg = *p == (byte)'-'; p++; }

        @base = NormalizeBase(ref p, @base);

        ulong cutoff = ulong.MaxValue / (ulong)@base;
        ulong cutlim = ulong.MaxValue % (ulong)@base;

        bool any = false, overflow = false;
        ulong acc = 0;
        for (; ; p++)
        {
            int d = DigitVal(*p);
            if (d < 0 || d >= @base) { break; }
            any = true;
            if (overflow) { continue; }
            if (acc > cutoff || (acc == cutoff && (ulong)d > cutlim)) { overflow = true; continue; }
            acc = acc * (ulong)@base + (ulong)d;
        }

        if (endptr != null) { *endptr = any ? p : nptr; }
        if (overflow) { errno = ERANGE; return ulong.MaxValue; }
        return neg ? 0UL - acc : acc;
    }

    /// <summary><c>strtol(nptr, endptr, base)</c> — parse a signed long.</summary>
    public static long strtol(byte* nptr, byte** endptr, int @base) => StrtollCore(nptr, endptr, @base);

    /// <summary><c>strtoll(nptr, endptr, base)</c> (C99) — parse a signed long long
    /// (== <c>strtol</c> on dotcc's LP64 model).</summary>
    public static long strtoll(byte* nptr, byte** endptr, int @base) => StrtollCore(nptr, endptr, @base);

    /// <summary><c>strtoul(nptr, endptr, base)</c> — parse an unsigned long.</summary>
    public static ulong strtoul(byte* nptr, byte** endptr, int @base) => StrtoullCore(nptr, endptr, @base);

    /// <summary><c>strtoull(nptr, endptr, base)</c> (C99) — parse an unsigned long long.</summary>
    public static ulong strtoull(byte* nptr, byte** endptr, int @base) => StrtoullCore(nptr, endptr, @base);

    /// <summary><c>atoi(nptr)</c> ≡ <c>(int)strtol(nptr, NULL, 10)</c>.</summary>
    public static int atoi(byte* nptr) => unchecked((int)StrtollCore(nptr, null, 10));

    /// <summary><c>atol(nptr)</c> ≡ <c>strtol(nptr, NULL, 10)</c>.</summary>
    public static long atol(byte* nptr) => StrtollCore(nptr, null, 10);

    /// <summary><c>atoll(nptr)</c> (C99) ≡ <c>strtoll(nptr, NULL, 10)</c>.</summary>
    public static long atoll(byte* nptr) => StrtollCore(nptr, null, 10);

    // ---------------------------------------------------------------------
    // Integer arithmetic
    // ---------------------------------------------------------------------

    /// <summary><c>abs(n)</c> — absolute value. UB at INT_MIN (wraps, per C —
    /// no exception, unlike <see cref="Math.Abs(int)"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int abs(int n) => n < 0 ? unchecked(-n) : n;

    /// <summary><c>labs(n)</c> — absolute value of a long.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long labs(long n) => n < 0 ? unchecked(-n) : n;

    /// <summary><c>llabs(n)</c> (C99) — absolute value of a long long.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long llabs(long n) => n < 0 ? unchecked(-n) : n;

    /// <summary><c>div(num, den)</c> — quotient + remainder. Both truncate
    /// toward zero (C99), matching C#'s <c>/</c> and <c>%</c>.</summary>
    public static div_t div(int num, int den) => new div_t { quot = num / den, rem = num % den };

    /// <summary><c>ldiv(num, den)</c> — long quotient + remainder.</summary>
    public static ldiv_t ldiv(long num, long den) => new ldiv_t { quot = num / den, rem = num % den };

    /// <summary><c>lldiv(num, den)</c> (C99) — long long quotient + remainder.</summary>
    public static lldiv_t lldiv(long num, long den) => new lldiv_t { quot = num / den, rem = num % den };

    // ---------------------------------------------------------------------
    // Allocation extras (malloc / free live in Libc.cs)
    // ---------------------------------------------------------------------

    /// <summary><c>calloc(n, size)</c> — allocate <c>n * size</c> zero-filled
    /// bytes. Routes to <see cref="NativeMemory.AllocZeroed(nuint, nuint)"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void* calloc(int n, int size) =>
        _dbgHeap ? DbgAlloc((nuint)n * (nuint)size, true) : NativeMemory.AllocZeroed((nuint)n, (nuint)size);

    /// <summary><c>calloc</c> at C's own <c>size_t</c> parameters, as <c>&lt;stdlib.h&gt;</c>
    /// declares it.</summary>
    public static void* calloc(ulong n, ulong size) =>
        _dbgHeap ? DbgAlloc((nuint)n * (nuint)size, true) : NativeMemory.AllocZeroed((nuint)n, (nuint)size);

    /// <summary><c>realloc(p, size)</c> — resize a prior allocation, preserving
    /// contents up to the smaller of old/new size. Routes to
    /// <see cref="NativeMemory.Realloc(void*, nuint)"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void* realloc(void* p, int size) =>
        _dbgHeap ? DbgRealloc(p, (nuint)size) : NativeMemory.Realloc(p, (nuint)size);

    /// <summary><c>realloc</c> at C's own <c>size_t</c> parameter, as <c>&lt;stdlib.h&gt;</c>
    /// declares it.</summary>
    public static void* realloc(void* p, ulong size) =>
        _dbgHeap ? DbgRealloc(p, (nuint)size) : NativeMemory.Realloc(p, (nuint)size);

    // ---------------------------------------------------------------------
    // Pseudo-random numbers
    // ---------------------------------------------------------------------

    /// <summary><c>RAND_MAX</c> — the largest value <see cref="rand"/> returns.
    /// 32767, the C-mandated minimum (and MSVC's value) for portability.</summary>
    public const int RAND_MAX = 32767;

    [ThreadStatic]
    private static Random? _rand;

    /// <summary><c>rand()</c> — pseudo-random int in <c>[0, RAND_MAX]</c>. Uses a
    /// thread-local generator (reentrant; real C's <c>rand</c> shares one global
    /// state). Seeded as if <c>srand(1)</c> until <see cref="srand"/> is called,
    /// per C. Note: the .NET PRNG differs from any C library's, so sequences are
    /// not byte-compatible with gcc/MSVC — only the contract (range, determinism
    /// per seed) holds.</summary>
    public static int rand()
    {
        _rand ??= new Random(1);
        return _rand.Next(0, RAND_MAX + 1);
    }

    /// <summary><c>srand(seed)</c> — reseed <see cref="rand"/>. Takes a wide
    /// integer so any C integer argument (incl. <c>(unsigned)time(NULL)</c>)
    /// widens in without a cast; truncated to unsigned-int per C.</summary>
    public static void srand(long seed) => _rand = new Random(unchecked((int)(uint)seed));

    // ---------------------------------------------------------------------
    // Environment + program control
    // ---------------------------------------------------------------------

    [ThreadStatic] private static byte* _envBuf;
    [ThreadStatic] private static int _envCap;

    /// <summary>Copy a managed string into a thread-local native buffer as
    /// NUL-terminated UTF-8 and return a pointer to it. The buffer is reused
    /// across calls (matching C's "may be overwritten by a later call"
    /// contract for <c>getenv</c>).</summary>
    private static byte* StashCString(string? s)
    {
        if (s is null) { return null; }
        int need = Encoding.UTF8.GetByteCount(s) + 1;
        if (_envBuf == null || _envCap < need)
        {
            if (_envBuf != null) { NativeMemory.Free(_envBuf); }
            _envCap = need;
            _envBuf = (byte*)NativeMemory.Alloc((nuint)need);
        }
        int n = Encoding.UTF8.GetBytes(s, new Span<byte>(_envBuf, _envCap));
        _envBuf[n] = 0;
        return _envBuf;
    }

    /// <summary><c>getenv(name)</c> — look up an environment variable; returns a
    /// pointer to its value (in a reused thread-local buffer) or <c>null</c> if
    /// unset. Routes to <see cref="Environment.GetEnvironmentVariable(string)"/>.</summary>
    public static byte* getenv(byte* name)
    {
        var key = Encoding.UTF8.GetString(name, (int)strlen(name));
        return StashCString(ViewEnvironmentValue(key, Environment.GetEnvironmentVariable(key)));
    }

    /// <summary>POSIX <c>setenv(name, value, overwrite)</c> — add or change an
    /// environment variable; returns 0 on success, -1 (EINVAL) if <paramref
    /// name="name"/> is null/empty or contains <c>'='</c>. When <paramref
    /// name="overwrite"/> is 0 and the name already exists the value is left
    /// untouched. Routes to <see cref="Environment.SetEnvironmentVariable(string,string)"/>
    /// (chibi's <c>(chibi ast)</c> env-cell support uses it).</summary>
    public static int setenv(byte* name, byte* value, int overwrite)
    {
        if (name == null || *name == 0) { errno = EINVAL; return -1; }
        var key = Encoding.UTF8.GetString(name, (int)strlen(name));
        if (key.IndexOf('=') >= 0) { errno = EINVAL; return -1; }
        if (overwrite == 0 && Environment.GetEnvironmentVariable(key) != null) { return 0; }
        Environment.SetEnvironmentVariable(key, value == null ? string.Empty : Encoding.UTF8.GetString(value, (int)strlen(value)));
        return 0;
    }

    /// <summary>POSIX <c>unsetenv(name)</c> — remove an environment variable;
    /// returns 0 on success, -1 (EINVAL) if <paramref name="name"/> is null/empty
    /// or contains <c>'='</c>. Removing an unset name is not an error. Routes to
    /// <see cref="Environment.SetEnvironmentVariable(string,string)"/> with a null
    /// value.</summary>
    public static int unsetenv(byte* name)
    {
        if (name == null || *name == 0) { errno = EINVAL; return -1; }
        var key = Encoding.UTF8.GetString(name, (int)strlen(name));
        if (key.IndexOf('=') >= 0) { errno = EINVAL; return -1; }
        Environment.SetEnvironmentVariable(key, null);
        return 0;
    }

    private static byte** _environ;
    private static readonly System.Threading.Lock _environLock = new();   // qualified: a user type may be named `Lock`

    /// <summary>POSIX <c>char **environ</c> — the whole process environment as a
    /// NULL-terminated array of NUL-terminated <c>"NAME=value"</c> UTF-8 strings.
    /// Built lazily from <see cref="Environment.GetEnvironmentVariables"/> and
    /// cached (a one-shot snapshot — dotcc doesn't reflect later <c>setenv</c>
    /// mutations through it, which is enough for the read-only iterators that use
    /// it). SRFI-98's <c>get-environment-variables</c> walks it; surfaced by bare
    /// name through <c>using static Libc</c> so a program's <c>extern char
    /// **environ;</c> resolves here. Double-checked lock: concurrent first-callers
    /// build one shared array, not two (parallel tests / a threaded program).</summary>
    public static byte** environ
    {
        get
        {
            var existing = _environ;
            if (existing != null) { return existing; }
            lock (_environLock)
            {
                // `??=` isn't valid on a pointer type — explicit check.
                if (_environ == null) { _environ = BuildEnviron(); }
                return _environ;
            }
        }
    }

    private static byte** BuildEnviron()
    {
        var vars = Environment.GetEnvironmentVariables();
        var entries = new System.Collections.Generic.List<string>(vars.Count + 1);
        foreach (System.Collections.DictionaryEntry e in vars)
        {
            var key = (string)e.Key;
            entries.Add($"{key}={ViewEnvironmentValue(key, e.Value as string)}");
        }
        // The POSIX path view supplies HOME from USERPROFILE when it is unset (see getenv).
        if (!vars.Contains("HOME") && ViewEnvironmentValue("HOME", null) is { } home) { entries.Add("HOME=" + home); }
        var arr = (byte**)NativeMemory.Alloc((nuint)(entries.Count + 1), (nuint)sizeof(byte*));
        var i = 0;
        foreach (var entry in entries)
        {
            var need = Encoding.UTF8.GetByteCount(entry) + 1;
            var p = (byte*)NativeMemory.Alloc((nuint)need);
            var n = Encoding.UTF8.GetBytes(entry, new Span<byte>(p, need));
            p[n] = 0;
            arr[i++] = p;
        }
        arr[i] = null;
        return arr;
    }

    /// <summary>The functions <see cref="atexit"/> registered, the last registered last.</summary>
    private static readonly List<nint> s_atExit = new();

    /// <summary><c>atexit(func)</c> (C11 7.22.4.2): register <paramref name="func"/> to be called
    /// when the program exits, by <see cref="exit"/> or by returning from <c>main</c>, the last
    /// registered first. Returns 0.</summary>
    public static int atexit(delegate*<void> func)
    {
        lock (s_atExit) { s_atExit.Add((nint)func); }
        return 0;
    }

    /// <summary>End the program normally (C11 7.22.4.4): call the functions <see cref="atexit"/>
    /// registered, the last registered first, each once (one that registers another while they run gets
    /// it called too), then write out what the open streams still buffer. It is what <see cref="exit"/>
    /// does first, and what the program's entry does when <c>main</c> returns (C11 5.1.2.2.3).</summary>
    public static void RunAtExit()
    {
        while (true)
        {
            nint func;
            lock (s_atExit)
            {
                if (s_atExit.Count == 0) { break; }
                func = s_atExit[^1];
                s_atExit.RemoveAt(s_atExit.Count - 1);
            }
            ((delegate*<void>)func)();
        }
        CloseStreamsAtExit();
    }

    /// <summary><c>exit(code)</c>: call the <see cref="atexit"/> functions and flush the streams, then
    /// terminate the program with <paramref name="code"/> (<see cref="Environment.Exit(int)"/>).</summary>
    public static void exit(int code)
    {
        RunAtExit();
        Environment.Exit(code);
    }

    /// <summary><c>_Exit(code)</c> (C99) — terminate immediately without flushing
    /// or running handlers.</summary>
    public static void _Exit(int code) => Environment.Exit(code);

    /// <summary><c>abort()</c> — abnormal termination. Routes to
    /// <see cref="Environment.FailFast(string)"/>.</summary>
    public static void abort() => Environment.FailFast("abort() called");

    /// <summary>
    /// <c>system(command)</c> — hand <paramref name="command"/> to the host
    /// command interpreter and return its exit status. With a null command,
    /// returns nonzero (a command processor is available). On a launch failure
    /// returns -1, matching the C library.
    /// </summary>
    /// <remarks>
    /// Backed by <see cref="System.Diagnostics.Process"/>, the only libc entry
    /// that spawns a child process. It costs nothing in programs that don't call
    /// it: <c>Process</c> ships in the shared framework (no extra dependency),
    /// and under NativeAOT the trimmer drops this method — and <c>Process</c>
    /// with it — when nothing reaches it. The interpreter matches the platform's
    /// CRT: <c>cmd.exe /c …</c> on Windows, <c>/bin/sh -c …</c> elsewhere. We set
    /// <c>UseShellExecute = false</c> with an explicit executable, which keeps
    /// the call AOT-analyzer-clean (no <c>[RequiresUnreferencedCode]</c> path).
    /// </remarks>
    public static int system(byte* command)
    {
        // C: system(NULL) probes for a command processor — we always have one.
        if (command == null) { return 1; }
        var cmd = Encoding.UTF8.GetString(command, (int)strlen(command));
        var psi = new System.Diagnostics.ProcessStartInfo { UseShellExecute = false };
        if (OperatingSystem.IsWindows())
        {
            // Mirror the MSVC CRT: ComSpec (cmd.exe) with /c, the whole string
            // handed to cmd verbatim so cmd does the parsing (system's contract).
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.Arguments = "/c " + cmd;
        }
        else
        {
            // POSIX: /bin/sh -c "<command>" — ArgumentList keeps the command a
            // single argv entry so the shell, not .NET, splits it.
            psi.FileName = "/bin/sh";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(cmd);
        }
        try
        {
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) { return -1; }
            proc.WaitForExit();
            return proc.ExitCode;
        }
        catch
        {
            return -1; // couldn't launch the interpreter
        }
    }

    // ---------------------------------------------------------------------
    // Generic sort / search (function-pointer comparator)
    // ---------------------------------------------------------------------

    /// <summary>
    /// <c>qsort(base, n, size, cmp)</c>: sort <paramref name="n"/> elements of
    /// <paramref name="size"/> bytes in place using the comparator
    /// <paramref name="cmp"/> (returns &lt;0 / 0 / &gt;0). A merge sort: O(n log n)
    /// comparisons whatever the input, about n of them when it is sorted already, and
    /// stable, which C does not ask for but callers come to rely on (glibc's was for decades).
    /// </summary>
    public static void qsort(void* @base, ulong n, ulong size, delegate*<void*, void*, int> cmp)
    {
        if (n < 2 || size == 0) { return; }
        // A merge moves the shorter, left run aside; inserting needs room for one element.
        byte* aside = (byte*)NativeMemory.Alloc((nuint)(n / 2 + n % 2), (nuint)size);
        try { MergeSort((byte*)@base, checked((long)n), checked((long)size), aside, cmp); }
        finally { NativeMemory.Free(aside); } // the comparator may leave by longjmp, an exception here
    }

    /// <summary>The longest run <see cref="MergeSort"/> sorts by insertion, which is faster than
    /// splitting it further.</summary>
    private const int InsertionRun = 8;

    /// <summary>Sort <paramref name="n"/> elements of <paramref name="size"/> bytes at
    /// <paramref name="a"/>, with room for half of them (at least one) at <paramref name="aside"/>.</summary>
    private static void MergeSort(byte* a, long n, long size, byte* aside, delegate*<void*, void*, int> cmp)
    {
        if (n <= InsertionRun)
        {
            for (long i = 1; i < n; i++)
            {
                byte* hole = a + i * size;
                if (cmp(hole - size, hole) <= 0) { continue; }
                CopyElement(aside, hole, size);
                do
                {
                    CopyElement(hole, hole - size, size);
                    hole -= size;
                }
                while (hole > a && cmp(hole - size, aside) > 0);
                CopyElement(hole, aside, size);
            }
            return;
        }
        long half = n / 2;
        long leftBytes = half * size;
        byte* right = a + leftBytes, end = a + n * size;
        MergeSort(a, half, size, aside, cmp);
        MergeSort(right, n - half, size, aside, cmp);
        if (cmp(right - size, right) <= 0) { return; } // the two runs are in order as they stand
        Buffer.MemoryCopy(a, aside, leftBytes, leftBytes);
        byte* left = aside, leftEnd = aside + leftBytes, to = a;
        while (left < leftEnd && right < end)
        {
            // Of two equal elements the left one goes first, which keeps the sort stable.
            if (cmp(left, right) <= 0) { CopyElement(to, left, size); left += size; }
            else { CopyElement(to, right, size); right += size; }
            to += size;
        }
        // Whatever remains of the right run is in its place already.
        Buffer.MemoryCopy(left, to, leftEnd - left, leftEnd - left);
    }

    /// <summary>Copy one element, by a single move for the sizes an <c>int</c> and a pointer have.</summary>
    private static void CopyElement(byte* to, byte* from, long size)
    {
        switch (size)
        {
            case 4: Unsafe.WriteUnaligned(to, Unsafe.ReadUnaligned<int>(from)); break;
            case 8: Unsafe.WriteUnaligned(to, Unsafe.ReadUnaligned<long>(from)); break;
            default: NativeMemory.Copy(from, to, (nuint)size); break;
        }
    }

    /// <summary>
    /// <c>bsearch(key, base, n, size, cmp)</c> — binary-search a sorted array.
    /// Returns a pointer to a matching element or <c>null</c>. The array must be
    /// sorted consistently with <paramref name="cmp"/>.
    /// </summary>
    public static void* bsearch(void* key, void* @base, ulong n, ulong size, delegate*<void*, void*, int> cmp)
    {
        byte* b = (byte*)@base;
        ulong lo = 0, hi = n; // half-open, so n = 0 needs no n - 1
        while (lo < hi)
        {
            ulong mid = lo + (hi - lo) / 2;
            byte* el = b + mid * size;
            int c = cmp(key, el);
            if (c < 0) { hi = mid; }
            else if (c > 0) { lo = mid + 1; }
            else { return el; }
        }
        return null;
    }
}
