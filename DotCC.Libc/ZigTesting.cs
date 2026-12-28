#nullable enable

namespace DotCC.Libc;

/// <summary>
/// Runtime backing for the curated <c>std.testing</c> assertions used by
/// <c>dotcc zig test</c>. Each returns an <see cref="ErrUnion{T}"/> over <see cref="Unit"/>
/// (Zig's <c>!void</c>): success (<c>Ok</c>) when the assertion holds, else an error (<c>Err</c>)
/// carrying a fixed sentinel code the test runner reports on FAIL. The codes are deliberately NOT
/// part of the program's <c>@errorName</c> registry (the runner never resolves them to a name) —
/// they only have to be non-zero and distinct. Auto-spliced into every emitted program (the
/// <c>DotCC.Libc/*.cs</c> <c>&lt;EmbeddedResource&gt;</c> glob) and compiled into
/// <c>DotCC.Libc.dll</c> for the unit tests, exactly like <see cref="ErrUnion{T}"/> / <see cref="CBool"/>.
/// </summary>
/// <remarks>
/// The curated subset mirrors the campaign's "grow on purpose" stance: only the two most common
/// assertions are modeled today (<c>expect</c>, <c>expectEqual</c>); any other <c>std.testing</c>
/// member is a clear, specific cut at the lowering site. <c>expectEqual</c> requires the two operands
/// to be the same <c>unmanaged</c> + <see cref="System.IEquatable{T}"/> type (C# infers <c>T</c> from
/// the call), which covers the integer / float / bool / enum scalars a leaf test compares.
/// </remarks>
public static class ZigTesting
{
    /// <summary><c>error.TestUnexpectedResult</c> — a failed <c>expect</c>.</summary>
    public const ushort TestUnexpectedResult = 0xFF01;

    /// <summary><c>error.TestExpectedEqual</c> — a failed <c>expectEqual</c>.</summary>
    public const ushort TestExpectedEqual = 0xFF02;

    /// <summary><c>error.TestUnexpectedError</c> — a failed <c>expectError</c> (the result was not
    /// the expected error, or was not an error at all).</summary>
    public const ushort TestUnexpectedError = 0xFF03;

    /// <summary><c>error.TestExpectedEqualSlices</c> — a failed <c>expectEqualSlices</c> /
    /// <c>expectEqualStrings</c>.</summary>
    public const ushort TestExpectedEqualSlices = 0xFF04;

    /// <summary><c>std.testing.expect(ok)</c> — <c>Ok</c> when <paramref name="ok"/> is true,
    /// else an error union carrying <see cref="TestUnexpectedResult"/>. Takes <see cref="CBool"/>
    /// (not <c>bool</c>) because dotcc's boolean type (<c>CType.Bool</c>) lowers to <see cref="CBool"/>,
    /// which converts to <c>int</c> but not directly to <c>bool</c>.</summary>
    public static ZeroErrUnion<Unit> expect(CBool ok) =>
        (int)ok != 0 ? ZeroErrUnion<Unit>.Ok(default) : ZeroErrUnion<Unit>.Err(TestUnexpectedResult);

    /// <summary><c>std.testing.expectEqual(expected, actual)</c> — <c>Ok</c> when the two are
    /// equal, else an error union carrying <see cref="TestExpectedEqual"/>.</summary>
    public static ZeroErrUnion<Unit> expectEqual<T>(T expected, T actual) where T : unmanaged, System.IEquatable<T> =>
        expected.Equals(actual) ? ZeroErrUnion<Unit>.Ok(default) : ZeroErrUnion<Unit>.Err(TestExpectedEqual);

    /// <summary><c>std.testing.expectEqual</c> of two optionals (<c>expectEqual(@as(?u8, null), it.next())</c>): equal when
    /// both are null, or both present and equal. An overload, since a C# <c>T?</c> meets neither constraint of the one
    /// above.</summary>
    public static ZeroErrUnion<Unit> expectEqual<T>(System.Nullable<T> expected, System.Nullable<T> actual)
        where T : unmanaged, System.IEquatable<T> =>
        System.Nullable.Equals(expected, actual) ? ZeroErrUnion<Unit>.Ok(default) : ZeroErrUnion<Unit>.Err(TestExpectedEqual);

    /// <summary><c>std.testing.expectError(expected, actual)</c> — <c>Ok</c> when <paramref name="actual"/>
    /// is an error whose code equals <paramref name="expected"/> (an <c>error.X</c> code); else an error
    /// union carrying <see cref="TestUnexpectedError"/>. As in real Zig, a non-error result also fails.</summary>
    public static ZeroErrUnion<Unit> expectError<T>(ushort expected, ErrUnion<T> actual) =>
        actual.IsErr && actual.Code == expected ? ZeroErrUnion<Unit>.Ok(default) : ZeroErrUnion<Unit>.Err(TestUnexpectedError);

    /// <summary><c>std.testing.expectError</c> of an error union over a payload of size zero.</summary>
    public static ZeroErrUnion<Unit> expectError<T>(ushort expected, ZeroErrUnion<T> actual) where T : struct =>
        actual.IsErr && actual.Code == expected ? ZeroErrUnion<Unit>.Ok(default) : ZeroErrUnion<Unit>.Err(TestUnexpectedError);

    /// <summary><c>std.testing.expectEqualStrings(expected, actual)</c> — byte-slice (<c>[]const u8</c>)
    /// equality, <c>Ok</c> when equal else <see cref="TestExpectedEqualSlices"/>.</summary>
    public static ZeroErrUnion<Unit> expectEqualStrings(ConstSlice<byte> expected, ConstSlice<byte> actual) =>
        expected.AsSpan().SequenceEqual(actual.AsSpan()) ? ZeroErrUnion<Unit>.Ok(default) : ZeroErrUnion<Unit>.Err(TestExpectedEqualSlices);

    /// <summary><c>std.testing.expectEqualSlices(T, expected, actual)</c> — element-wise slice equality
    /// (the element type <c>T</c> is inferred by C# from the operands), <c>Ok</c> when equal else
    /// <see cref="TestExpectedEqualSlices"/>.</summary>
    public static ZeroErrUnion<Unit> expectEqualSlices<T>(ConstSlice<T> expected, ConstSlice<T> actual)
        where T : unmanaged, System.IEquatable<T> =>
        expected.AsSpan().SequenceEqual(actual.AsSpan()) ? ZeroErrUnion<Unit>.Ok(default) : ZeroErrUnion<Unit>.Err(TestExpectedEqualSlices);

    /// <summary><c>std.testing.expectEqualSlices</c> over optional elements, compared as <c>std.mem.eql</c> does.</summary>
    public static ZeroErrUnion<Unit> expectEqualSlices<T>(ConstSlice<T?> expected, ConstSlice<T?> actual) where T : unmanaged =>
        ZigMem.Eql<T?>(expected, actual) ? ZeroErrUnion<Unit>.Ok(default) : ZeroErrUnion<Unit>.Err(TestExpectedEqualSlices);
}
