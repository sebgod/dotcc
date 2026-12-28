#nullable enable

namespace DotCC.Libc;

/// <summary>zig's <c>?T</c> over a payload of size zero (GH #483): the has-value flag alone, one byte, where C#'s
/// <c>Nullable&lt;T&gt;</c> would store a <typeparamref name="T"/> too, and an empty C# struct is a byte. It has the
/// part of <c>Nullable</c>'s surface the lowering reads (<see cref="HasValue"/>, <see cref="Value"/>), converts from a
/// value and from <c>null</c>, and compares with <c>null</c>.</summary>
/// <typeparam name="T">The payload's stand-in: <c>Unit</c> for <c>void</c>, else the payload's own type.</typeparam>
public readonly struct ZeroOptional<T> : System.IEquatable<ZeroOptional<T>> where T : struct
{
    private readonly bool _has;

    private ZeroOptional(bool has) { _has = has; }

    /// <summary>True when the optional holds its (one) value.</summary>
    public bool HasValue => _has;

    /// <summary>The payload (<c>.?</c>), which is the one value of its type; a null optional panics as zig's does.</summary>
    public T Value => _has ? default : throw new System.InvalidOperationException("attempt to use null value");

    /// <summary>The optional that has a value.</summary>
    public static ZeroOptional<T> Some => new(true);

    /// <summary>A payload as an optional. The value is evaluated, and takes no room.</summary>
    public static implicit operator ZeroOptional<T>(T value) => Some;

    /// <summary>zig's <c>null</c>.</summary>
    public static unsafe implicit operator ZeroOptional<T>(void* none) => default;

    /// <summary>What a runtime helper gives as a <c>Nullable</c> (a list's <c>pop</c> and <c>getLast</c>).</summary>
    public static ZeroOptional<T> Of<TStand>(TStand? value) where TStand : struct => new(value is not null);

    /// <summary><c>opt == null</c>.</summary>
    public static unsafe bool operator ==(ZeroOptional<T> a, void* b) =>
        b == null ? !a._has : throw new System.InvalidOperationException("zig compares this optional only with null");

    /// <summary><c>opt != null</c>.</summary>
    public static unsafe bool operator !=(ZeroOptional<T> a, void* b) => !(a == b);

    /// <summary><c>null == opt</c>.</summary>
    public static unsafe bool operator ==(void* a, ZeroOptional<T> b) => b == a;

    /// <summary><c>null != opt</c>.</summary>
    public static unsafe bool operator !=(void* a, ZeroOptional<T> b) => !(b == a);

    /// <summary>Equal when both or neither have a value.</summary>
    public bool Equals(ZeroOptional<T> other) => _has == other._has;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is ZeroOptional<T> other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => _has ? 1 : 0;
}

/// <summary>zig's <c>E!T</c> over a payload of size zero (<c>!void</c> included, GH #483): the error code alone, two
/// bytes, with <see cref="ErrUnion{T}"/>'s surface. Its value is the one value of its type.</summary>
/// <typeparam name="T">The payload's stand-in: <c>Unit</c> for <c>void</c>, else the payload's own type.</typeparam>
public readonly struct ZeroErrUnion<T> where T : struct
{
    /// <summary>The error code, 0 for success.</summary>
    public readonly ushort Code;

    private ZeroErrUnion(ushort code) { Code = code; }

    /// <summary>True when this union holds an error.</summary>
    public bool IsErr => Code != 0;

    /// <summary>The success payload.</summary>
    public T Value => default;

    /// <summary>A success union (<c>return e;</c>). The value is evaluated, and takes no room.</summary>
    public static ZeroErrUnion<T> Ok(T value) => new(0);

    /// <summary>An error union carrying <paramref name="code"/>, which is not 0.</summary>
    public static ZeroErrUnion<T> Err(ushort code) => new(code);
}
