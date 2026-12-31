#nullable enable

using System;

namespace DotCC.Libc;

/// <summary>
/// C99 <c>&lt;setjmp.h&gt;</c> surface, implemented via .NET exceptions.
/// </summary>
/// <remarks>
/// <para>
/// Real C's <c>setjmp</c> "returns twice": once normally (0) and
/// again after each <c>longjmp</c> to its buffer (with that value),
/// for as long as the function that called it runs. C# has nothing
/// like it, so dotcc puts what can run after a <c>setjmp</c> into a
/// <c>try</c>. <c>longjmp</c> throws a <see cref="LongJmpException"/>
/// that says which call of which function it is for, and at which of
/// its <c>setjmp</c>s; the handler there starts the <c>try</c> over
/// (<c>SetjmpRegions</c> in DotCC.Lib has the details).
/// </para>
/// <para>
/// One bonus over real C: finally blocks DO run during the longjmp
/// unwind (.NET exception semantics). That's strictly better than
/// real <c>longjmp</c>, which silently skips through cleanup code —
/// a famous footgun.
/// </para>
/// </remarks>
public static unsafe partial class Libc
{
    /// <summary>A non-local jump on its way, thrown by <see cref="longjmp(long*, int)"/>.</summary>
    public sealed class LongJmpException : Exception
    {
        /// <summary>The call of the function it goes to (<see cref="__setjmp_frame"/>).</summary>
        public long Frame { get; }

        /// <summary>The number of the <c>setjmp</c> there.</summary>
        public int Point { get; }

        /// <summary>What that <c>setjmp</c> returns.</summary>
        public int Value { get; }

        public LongJmpException(long frame, int point, int value)
            : base($"longjmp(value={value})")
        {
            Frame = frame;
            Point = point;
            Value = value;
        }
    }

    /// <summary>The last number that <see cref="__setjmp_frame"/> gave out in this thread. A
    /// <c>longjmp</c> stays in its thread, so the others may have the same ones.</summary>
    [ThreadStatic] private static long _setjmpFrames;

    /// <summary>
    /// A number for one call of a function that calls <c>setjmp</c>. It is never 0, which is
    /// what a buffer that no <c>setjmp</c> has filled may hold.
    /// </summary>
    public static long __setjmp_frame() => ++_setjmpFrames;

    /// <summary>
    /// <c>setjmp(env)</c> as it returns the first time: <paramref name="env"/> gets what a
    /// <c>longjmp</c> needs to come back. Those are numbers, since a <c>jmp_buf</c> is C's to
    /// keep: in memory from <c>malloc</c> the garbage collector would not see an object.
    /// </summary>
    public static int setjmp(long* env, long frame, int point)
    {
        env[0] = frame;
        env[1] = point;
        return 0;
    }

    /// <summary>
    /// <c>longjmp(env, value)</c>: throw a <see cref="LongJmpException"/> to the
    /// <c>setjmp</c> that filled <paramref name="env"/>, which never returns 0 for it (C99
    /// 7.13.2.1).
    /// </summary>
    public static void longjmp(long* env, int value)
        => throw new LongJmpException(env[0], (int)env[1], value == 0 ? 1 : value);
}
