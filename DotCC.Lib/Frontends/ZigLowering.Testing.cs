#nullable enable

using System.Collections.Generic;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Curated <c>std.testing</c> assertions for <c>dotcc zig test</c>. Like <c>std.mem</c> /
/// <c>std.debug.print</c>, this is a curated-paths resolver, not a general <c>std</c> model — only the
/// two most common assertions are lowered; anything else is a loud, specific cut.
///
/// <para>Each assertion lowers to a call of the runtime <see cref="DotCC.Libc.ZigTesting"/> helper,
/// typed as an error union over <c>void</c> (<c>ErrUnion&lt;Unit&gt;</c>). A test body reaches them
/// through <c>try std.testing.expect(…)</c>: on failure the returned <c>Err</c> makes <c>try</c>
/// propagate a <c>ZigErrorReturn</c> to the test function's boundary, which the generated test runner
/// observes as a failing test. The last arguments are the errors that zig's own assertion returns
/// (<see cref="Assertion"/>), of the program's registry like any <c>error.X</c> it spells.</para></summary>
internal sealed partial class ZigLowering
{
    /// <summary>The error union over <c>void</c> every assertion returns.</summary>
    private static CType TestingResult => new CType.ErrorUnion(CType.Void);

    /// <summary>The assertion <paramref name="name"/> of the runtime over <paramref name="operands"/>, which are of the types
    /// <paramref name="types"/>, with the codes of the <paramref name="errors"/> it fails with.</summary>
    private Call Assertion(string name, List<CExpr> operands, List<CType> types, params string[] errors)
    {
        foreach (var error in errors)
        {
            operands.Add(LowerErrorLit(error));
            types.Add(CType.ErrorSet);
        }
        return new Call("ZigTesting." + name, operands, types) { Type = TestingResult };
    }

    /// <summary>Lower <c>std.testing.expect(ok: bool)</c> (a registry row).</summary>
    internal CExpr LowerTestingExpect(IReadOnlyList<Item> argItems)
        => Assertion("expect", [LowerExprSink(argItems[0], CType.Bool)], [CType.Bool], "TestUnexpectedResult");

    /// <summary>Lower <c>std.testing.expectEqual(expected, actual)</c> (a registry row): the two are compared at the type
    /// that they meet at (<see cref="SameValues"/>).</summary>
    internal CExpr LowerTestingExpectEqual(IReadOnlyList<Item> argItems)
        => Assertion("expectEqual", [SameValues(argItems[0], argItems[1])], [CType.Bool], "TestExpectedEqual");

    /// <summary>Lower <c>std.testing.expectError(expected_error, actual)</c> (a registry row). <c>error.X</c> lowers to
    /// its flat code (<c>CType.ErrorSet</c> to <c>ushort</c>); the actual result must be an error union (the
    /// un-<c>try</c>'d result of a fallible call), whose code is compared.</summary>
    internal CExpr LowerTestingExpectError(IReadOnlyList<Item> argItems)
    {
        var expectedErr = LowerExpr(argItems[0]);
        var actualResult = LowerExpr(argItems[1]);
        if (actualResult.Type.Unqualified is not CType.ErrorUnion)
        {
            throw new IrUnsupportedException(
                "zig `std.testing.expectError` expects an error-union second argument (a fallible "
                + $"call's result, not `try`'d), got {actualResult.Type.Describe()}");
        }
        return Assertion("expectError", [expectedErr, actualResult], [CType.ErrorSet, actualResult.Type], "TestExpectedError", "TestUnexpectedError");
    }

    /// <summary>Lower <c>std.testing.expectEqualStrings(expected, actual)</c> (a registry row), both as
    /// <c>[]const u8</c>.</summary>
    internal CExpr LowerTestingExpectEqualStrings(IReadOnlyList<Item> argItems)
    {
        var strSink = new CType.Slice(CType.UChar.WithQuals(TypeQual.Const));   // []const u8
        var strA = LowerExprSink(argItems[0], strSink);
        var strB = LowerExprSink(argItems[1], strSink);
        return Assertion("expectEqualStrings", [strA, strB], [strSink, strSink], "TestExpectedEqual");
    }

    /// <summary>Lower <c>std.testing.expectEqualSlices(T, expected, actual)</c> (a registry row): both as <c>[]const T</c>,
    /// element by element (<see cref="SameElements"/>).</summary>
    internal CExpr LowerTestingExpectEqualSlices(IReadOnlyList<Item> argItems)
    {
        var element = LowerType(argItems[0]).Unqualified;
        var same = SameElements(ConstSliceArg(argItems[1], element), ConstSliceArg(argItems[2], element), element);
        return Assertion("expectEqualSlices", [same], [CType.Bool], "TestExpectedEqual");
    }
}
