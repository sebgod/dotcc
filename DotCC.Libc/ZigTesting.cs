#nullable enable

using System;

namespace DotCC.Libc;

/// <summary>
/// Runtime backing for the curated <c>std.testing</c> assertions used by
/// <c>dotcc zig test</c>. Each returns an <see cref="ErrUnion{T}"/> over <see cref="Unit"/>
/// (Zig's <c>!void</c>): success (<c>Ok</c>) when the assertion holds, else an error (<c>Err</c>).
/// Which error that is the program says: it passes the code that <c>error.TestUnexpectedResult</c> (…)
/// has among its own errors, so the program can tell it from another one, and name it (GH #616).
/// Auto-spliced into every emitted program (the
/// <c>DotCC.Libc/*.cs</c> <c>&lt;EmbeddedResource&gt;</c> glob) and compiled into
/// <c>DotCC.Libc.dll</c> for the unit tests, exactly like <see cref="ErrUnion{T}"/> / <see cref="CBool"/>.
/// </summary>
/// <remarks>
/// The curated subset mirrors the campaign's "grow on purpose" stance: any other <c>std.testing</c>
/// member is a clear, specific cut at the lowering site. Whether two values are the same is decided by
/// the emitted program, which knows their type; <c>expectEqual</c> and <c>expectEqualSlices</c> are only
/// told.
/// </remarks>
public static class ZigTesting
{
    /// <summary><c>std.testing.expect(ok)</c> — <c>Ok</c> when <paramref name="ok"/> is true,
    /// else <paramref name="error"/> (<c>error.TestUnexpectedResult</c>). Takes <see cref="CBool"/>
    /// (not <c>bool</c>) because dotcc's boolean type (<c>CType.Bool</c>) lowers to <see cref="CBool"/>,
    /// which converts to <c>int</c> but not directly to <c>bool</c>.</summary>
    public static ZeroErrUnion<Unit> expect(CBool ok, ushort error) =>
        (int)ok != 0 ? ZeroErrUnion<Unit>.Ok(default) : ZeroErrUnion<Unit>.Err(error);

    /// <summary><c>std.testing.expectEqual(expected, actual)</c>: <c>Ok</c> when the two are the
    /// <paramref name="same"/>, else <paramref name="error"/> (<c>error.TestExpectedEqual</c>).</summary>
    public static ZeroErrUnion<Unit> expectEqual(CBool same, ushort error) => expect(same, error);

    /// <summary><c>std.testing.expectError(expected, actual)</c> — <c>Ok</c> when <paramref name="actual"/>
    /// is an error whose code equals <paramref name="expected"/> (an <c>error.X</c> code). As in real Zig a value fails
    /// with one error, <paramref name="noError"/> (<c>error.TestExpectedError</c>), and an error that is not the
    /// expected one with another, <paramref name="otherError"/> (<c>error.TestUnexpectedError</c>).</summary>
    public static ZeroErrUnion<Unit> expectError<T>(ushort expected, ErrUnion<T> actual, ushort noError, ushort otherError) =>
        expect(actual.IsErr && actual.Code == expected, actual.IsErr ? otherError : noError);

    /// <summary><c>std.testing.expectError</c> of an error union over a payload of size zero.</summary>
    public static ZeroErrUnion<Unit> expectError<T>(ushort expected, ZeroErrUnion<T> actual, ushort noError, ushort otherError) where T : struct =>
        expect(actual.IsErr && actual.Code == expected, actual.IsErr ? otherError : noError);

    /// <summary><c>std.testing.expectEqualStrings(expected, actual)</c> — byte-slice (<c>[]const u8</c>)
    /// equality, <c>Ok</c> when equal else <paramref name="error"/> (<c>error.TestExpectedEqual</c>).</summary>
    public static ZeroErrUnion<Unit> expectEqualStrings(ConstSlice<byte> expected, ConstSlice<byte> actual, ushort error) =>
        expect(expected.AsSpan().SequenceEqual(actual.AsSpan()), error);

    /// <summary><c>std.testing.expectEqualSlices(T, expected, actual)</c>: <c>Ok</c> when the two have the
    /// <paramref name="same"/> elements, else <paramref name="error"/> (<c>error.TestExpectedEqual</c>).</summary>
    public static ZeroErrUnion<Unit> expectEqualSlices(CBool same, ushort error) => expect(same, error);
}
