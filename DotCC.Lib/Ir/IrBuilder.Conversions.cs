#nullable enable

namespace DotCC.Ir;

/// <summary>
/// Conversion as if by assignment (C11 6.5.16.1): of what is assigned, initializes an object, a member or an element (6.7.9p11), is passed
/// for a parameter (6.5.2.2p2) or returned (6.8.6.4p3). C has one rule for all of them, and so has this (GH #680); gcc has words of
/// its own for each, which are used here.
/// </summary>
internal sealed partial class IrBuilder
{
    private enum Storing { Assignment, Initialization, Argument, Return }

    /// <summary>What a value is converted for. <paramref name="Number"/>: which argument it is, from 1, of the function that
    /// <paramref name="Function"/> names if anything does.</summary>
    private readonly record struct Purpose(Storing As, int Number = 0, string? Function = null)
    {
        private string Passing => $"passing argument {Number}{(Function is null ? "" : $" of '{Function}'")}";

        /// <summary>The start of the message about a pointer and an integer.</summary>
        public string Between(string to, string from) => As switch
        {
            Storing.Assignment => $"assignment to '{to}' from '{from}'",
            Storing.Initialization => $"initialization of '{to}' from '{from}'",
            Storing.Argument => Passing,
            _ => $"returning '{from}' from a function with return type '{to}'",
        };

        /// <summary>The message about a pointer to something else.</summary>
        public string OtherPointer(string to, string from) => As switch
        {
            Storing.Assignment => $"assignment to '{to}' from incompatible pointer type '{from}'",
            Storing.Initialization => $"initialization of '{to}' from incompatible pointer type '{from}'",
            Storing.Argument => $"{Passing} from incompatible pointer type",
            _ => $"returning '{from}' from a function with incompatible return type '{to}'",
        };

        /// <summary>The message about any other two types.</summary>
        public string OtherType(string to, string from) => As switch
        {
            Storing.Assignment => $"incompatible types when assigning to type '{to}' from type '{from}'",
            Storing.Initialization => $"incompatible types when initializing type '{to}' using type '{from}'",
            Storing.Argument => $"incompatible type for argument {Number}{(Function is null ? "" : $" of '{Function}'")}",
            _ => $"incompatible types when returning type '{from}' but '{to}' was expected",
        };

        /// <summary>The start of the message about a qualifier that is lost.</summary>
        public string Discards => As switch
        {
            Storing.Assignment => "assignment discards",
            Storing.Initialization => "initialization discards",
            Storing.Argument => $"{Passing} discards",
            _ => "return discards",
        };
    }

    /// <summary><paramref name="value"/> for a place of type <paramref name="target"/>, after the check that C converts it. What it has
    /// no conversion for is an error. A pointer from an integer, the reverse, and a pointer to something else get the cast that is
    /// missing where they are taken (<see cref="ReportMissingCast"/>).</summary>
    private CExpr Converted(CExpr value, CType target, SrcPos pos, Purpose purpose)
    {
        if (IsErroneous(value)) { return value; }
        var (to, from) = (target.Unqualified, Decayed(TypeToHere(value)));
        var wholeObject = purpose.As == Storing.Initialization && IsAggregateType(to);
        if (from is CType.VoidType && !wholeObject)
        {
            ReportError(purpose.As is Storing.Assignment or Storing.Argument ? VoidExpression : UnusableVoid, pos);
            return value;
        }
        if (IsNumber(to) && IsNumber(from) || to == CType.Bool && IsPointerOperand(from)) { return value; }
        if (IsPointerOperand(to) && IsPointerOperand(from))
        {
            if (!TakesPointer(to, from)) { return WithCast(purpose.OtherPointer(SpelledType(to), SpelledType(from))); }
            WarnDiscardedQualifiers(to, from, pos, purpose);
            return value;
        }
        if (IsPointerOperand(to) && from.IsInteger)
        {
            return IsNullPointerConstant(value) ? value : WithCast($"{purpose.Between(SpelledType(to), SpelledType(from))} makes pointer from integer without a cast");
        }
        if (to is CType.Prim { Integer: true } && IsPointerOperand(from))
        {
            return WithCast($"{purpose.Between(SpelledType(to), SpelledType(from))} makes integer from pointer without a cast");
        }
        if (!to.Equals(from)) { ReportError(wholeObject ? "invalid initializer" : purpose.OtherType(SpelledType(to), SpelledType(from)), pos); }
        return value;

        CExpr WithCast(string message)
        {
            ReportMissingCast(message, pos);
            return new Cast(to, value) { Type = to, Pos = value.Pos };
        }
    }

    /// <summary>Report what no standard allows and compilers took for long: gcc's error since C99, which is a warning for C90 and with
    /// <c>-fpermissive</c>. Nothing is said of a system header.</summary>
    private void ReportMissingCast(string message, SrcPos pos)
    {
        var diagnostic = new Diagnostic(SinceC99, message, pos, _file);
        if (!pos.IsSystemHeader && !Diagnostics.Contains(diagnostic)) { Diagnostics.Add(diagnostic); }   // once for what is bound twice
    }

    /// <summary>The severity of what C90 had and C99 took out.</summary>
    private Severity SinceC99 => Dialect.Version >= 1999 && (_warnings & WarningFlags.Permissive) == 0 ? Severity.Error : Severity.Warning;

    /// <summary>Whether a place that holds the pointer type <paramref name="to"/> takes a pointer of type <paramref name="from"/>, both
    /// without their own qualifiers. What they point to is <c>void</c> for one of them, or of compatible types (C11 6.5.16.1p1), or as
    /// gcc, clang and MSVC take it, an integer of the other signedness.</summary>
    private static bool TakesPointer(CType to, CType from) =>
        LeadsToVoid(to) || LeadsToVoid(from) || LeadToOneType(to, from)
        || to is CType.Pointer { Pointee: var a } && from is CType.Pointer { Pointee: var b }
            && ((a.Quals ^ b.Quals) & TypeQual.Atomic) == 0 && a.Unqualified.DiffersInSign(b.Unqualified);

    /// <summary>Whether <paramref name="t"/> is a pointer to <c>void</c>, qualified or not.</summary>
    private static bool LeadsToVoid(CType t) => t is CType.Pointer { Pointee.Unqualified: CType.VoidType };

    /// <summary>gcc's <c>-Wdiscarded-qualifiers</c>: the place's pointer does not have a <c>const</c> or <c>volatile</c> that the value's
    /// one has on what it points to.</summary>
    private void WarnDiscardedQualifiers(CType to, CType from, SrcPos pos, Purpose purpose)
    {
        if ((_warnings & WarningFlags.DiscardedQualifiers) == 0 || pos.IsSystemHeader || PointeeOf(to) is not { } place || PointeeOf(from) is not { } given) { return; }
        var lost = QualifiersOf(given) & ~QualifiersOf(place);
        var names = (lost & (TypeQual.Const | TypeQual.Volatile)) switch
        {
            TypeQual.Const => "const",
            TypeQual.Volatile => "volatile",
            TypeQual.Const | TypeQual.Volatile => "const volatile",
            _ => null,
        };
        if (names is not null) { Diagnostics.Add(new Diagnostic(Severity.Warning, $"{purpose.Discards} '{names}' qualifier from pointer target type", pos, _file)); }

        // Those of an array are its elements'.
        static TypeQual QualifiersOf(CType t) => t is CType.Array a ? a.Quals | QualifiersOf(a.Element) : t.Quals;
    }

    // ---- return ----------------------------------------------------------

    /// <summary>A <c>return</c> (C11 6.8.6.4): with a value that converts to the type of the function, and without one only where the
    /// function returns none. GNU C takes <c>return f();</c> there as well, if <c>f</c> returns none either.</summary>
    private CStmt BuildReturn(CExpr? value, SrcPos pos)
    {
        if (_currentRet is not { } type) { return new Return(value) { Pos = pos }; }
        if (type.Unqualified is not CType.VoidType)
        {
            if (value is not null) { return new Return(Converted(value, type, pos, new(Storing.Return))) { Pos = pos }; }
            // C90 has it, for a caller that does not use the value.
            if (Dialect.Version >= 1999) { ReportMissingCast("'return' with no value, in function returning non-void", pos); }
            return new Return(new DefaultLit { Type = type.Unqualified, Pos = pos }) { Pos = pos };
        }
        if (value is null) { return new Return(null) { Pos = pos }; }
        if (value.Type.Unqualified is not CType.VoidType && !IsErroneous(value)) { ReportMissingCast("'return' with a value, in function returning void", pos); }
        return new Block([new ExprStmt(value) { Pos = pos }, new Return(null) { Pos = pos }]) { Pos = pos };
    }
}
