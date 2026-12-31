#nullable enable

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace DotCC.Libc;

/// <summary>
/// C99 <c>&lt;setjmp.h&gt;</c> surface, implemented via .NET exceptions.
/// </summary>
/// <remarks>
/// <para>
/// Real C's <c>setjmp</c> "returns twice" — once normally (0) and a
/// second time after <c>longjmp</c> (the longjmp value). That's
/// not expressible in structured C# control flow. The dotcc lowering
/// recognises specific syntactic patterns and rewrites them into a
/// <c>try / catch when</c> block. <c>longjmp</c> throws a
/// <see cref="LongJmpException"/> carrying the token + value; the
/// <c>catch when</c> filter matches the right setjmp.
/// </para>
/// <para>
/// Supported syntactic shapes (the emitter recognises these and
/// rewrites; other shapes throw <c>CompileException</c>):
/// <list type="bullet">
///   <item><c>if (setjmp(env)) { recovery } else { normal }</c></item>
///   <item><c>if (setjmp(env) == 0) { normal } else { recovery }</c></item>
///   <item><c>switch (setjmp(env)) { case 0: …; case N: …; }</c> — VALUE
///     capture: the switch dispatches on the actual longjmp value.</item>
///   <item><c>int r = setjmp(env); switch (r) { … }</c> / <c>if (r == N) …</c>,
///     and <c>r = setjmp(env);</c> into a pre-declared simple variable.</item>
/// </list>
/// The value-capture shapes lower via a goto-restart: the enclosing region
/// re-runs from a synthetic label with <c>r</c> holding the jump value each
/// time a matching <c>longjmp</c> is caught — faithful "returns twice".
/// One bonus over real C: finally blocks DO run during the longjmp
/// unwind (.NET exception semantics). That's strictly better than
/// real <c>longjmp</c>, which silently skips through cleanup code —
/// a famous footgun.
/// </para>
/// </remarks>
public static unsafe partial class Libc
{
    /// <summary>
    /// Exception carrying a non-local jump's target + value. Thrown
    /// by <see cref="longjmp(long*, int)"/>; caught by the
    /// emitter-generated <c>catch when (__jmp.Token == …)</c>.
    /// </summary>
    public sealed class LongJmpException : Exception
    {
        /// <summary>The number that <see cref="__setjmp_arm"/> gave the buffer.</summary>
        public long Token { get; }
        public int Value { get; }
        public LongJmpException(long token, int value)
            : base($"longjmp(value={value})")
        {
            Token = token;
            Value = value;
        }
    }

    /// <summary>The last number that <see cref="__setjmp_arm"/> gave out.</summary>
    private static long _setjmpTokens;

    /// <summary>
    /// What an emitted <c>setjmp(env)</c> does: give <paramref name="env"/> a number that no
    /// other has, and return it, for the handler to know its own <c>longjmp</c> by. A number,
    /// since a <c>jmp_buf</c> is C's to keep: in a struct that <c>malloc</c> made, the garbage
    /// collector sees no reference to an object.
    /// </summary>
    public static long __setjmp_arm(long* env) => env[0] = Interlocked.Increment(ref _setjmpTokens);

    /// <summary>
    /// <c>setjmp(env)</c>. The function ALWAYS returns 0 on its
    /// direct call (it's the post-longjmp re-entry that returns the
    /// value, and that's handled by the emitter's try/catch
    /// rewrite). User code that pattern-matches the result against
    /// 0 vs non-zero gets the right behaviour after the rewrite.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int setjmp(long* env) => 0;

    /// <summary>
    /// <c>longjmp(env, value)</c>. Throws a
    /// <see cref="LongJmpException"/> with the number of <paramref name="env"/>.
    /// The emitter-generated <c>catch when (__jmp.Token == …)</c>
    /// at the matching <c>setjmp</c> site catches it, exposes the
    /// value, and resumes execution in the recovery branch.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void longjmp(long* env, int value)
        => throw new LongJmpException(env[0], value == 0 ? 1 : value);
}
