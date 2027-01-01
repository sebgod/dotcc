#nullable enable

namespace DotCC.Ir;

/// <summary>
/// The types of operands: what an operator makes of two that are of different kinds (C11 6.5.4 to 6.5.16.2), where C# does not do it
/// by itself.
/// </summary>
internal sealed partial class IrBuilder
{
    // ---- kinds of types --------------------------------------------------

    /// <summary>An arithmetic type (C11 6.2.5p18): an integer, a floating or a complex one.</summary>
    private static bool IsNumber(CType t) => t.IsArithmetic || IsComplexType(t);

    /// <summary>Whether two types are compatible. An enum is so with the integer type that carries it, which C leaves to the compiler (C11
    /// 6.7.2.2p4): with any of its size here.</summary>
    private static bool AreCompatible(CType a, CType b) => a.IsCompatibleWith(b)
        || (a is CType.Enum || b is CType.Enum) && a.IsInteger && b.IsInteger && a.SizeOf == b.SizeOf;

    // ---- binary operators ------------------------------------------------

    /// <summary>The operands of a comparison between a pointer and an integer. A null pointer constant is the pointer's null (C11
    /// 6.5.9p5). Any other integer becomes a pointer, which is no ISO C; gcc's warning.</summary>
    private (CExpr Left, CExpr Right) ComparedWithPointer(CExpr left, CExpr right, SrcPos pos)
    {
        if (IsPointerOperand(Decayed(left.Type)) && right.Type.IsInteger) { return (left, AsPointer(right, Decayed(left.Type))); }
        if (IsPointerOperand(Decayed(right.Type)) && left.Type.IsInteger) { return (AsPointer(left, Decayed(right.Type)), right); }
        return (left, right);

        CExpr AsPointer(CExpr number, CType pointer)
        {
            if (IsNullPointerConstant(number)) { return new NullPtr { Type = pointer }; }
            if (!pos.IsSystemHeader) { Diagnostics.Add(new Diagnostic(Severity.Warning, "comparison between pointer and integer", pos, _file)); }
            return new Cast(pointer, number) { Type = pointer, Pos = number.Pos };
        }
    }

    // ---- casts -----------------------------------------------------------

    /// <summary>The type of the value of <paramref name="e"/>. An enumerator's is <c>int</c> (C11 6.4.4.3p2).</summary>
    private static CType ValueType(CExpr e) => Unparen(e) is EnumConstRef { Sym.Type.Unqualified: CType.Enum { Underlying: var underlying } } && underlying.SizeOf <= 4
        ? CType.Int : Decayed(e.Type);

    /// <summary>The first member of the union <paramref name="name"/> that has the type <paramref name="type"/>, or null.</summary>
    private StructField? MemberOfType(string name, CType type)
    {
        if (!_structFields.TryGetValue(name, out var fields)) { return null; }
        foreach (var f in fields) { if (!f.IsBitField && AreCompatible(f.Type.Unqualified, type)) { return f; } }
        return null;
    }
}
