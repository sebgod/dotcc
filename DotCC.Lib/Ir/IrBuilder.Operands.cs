#nullable enable

using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

/// <summary>
/// The types of operands: what each operator takes, and what a statement that tests a value does (C11 6.5.2.1 to 6.5.16.2, 6.8.4, 6.8.5;
/// GH #672). GNU C's extensions stay allowed, like arithmetic on a <c>void *</c>. A program with any other operand would not compile as
/// C#, or would run and do what no C compiler has it do, so it is refused here, in gcc's words.
/// </summary>
internal sealed partial class IrBuilder
{
    // ---- an operand that is an error itself ------------------------------

    /// <summary>What stands for an expression whose error has been reported.</summary>
    private static readonly CExpr Erroneous = new ErrorExpr { Type = CType.Int, IsLValue = true };

    /// <summary>Whether the value of <paramref name="e"/> is such an expression, of which nothing more is to be said.</summary>
    private static bool IsErroneous(CExpr e) => Unparen(e) is ErrorExpr or CommaOp { Items: [.., ErrorExpr] };

    // ---- kinds of types --------------------------------------------------

    /// <summary>An arithmetic type (C11 6.2.5p18): an integer, a floating or a complex one.</summary>
    private static bool IsNumber(CType t) => t.IsArithmetic || IsComplexType(t);

    /// <summary>A type whose values compare with 0 (C11 6.2.5p21), <paramref name="t"/> being the type of an operand
    /// (<see cref="Decayed"/>).</summary>
    private static bool IsScalar(CType t) => IsNumber(t) || IsPointerOperand(t);

    /// <summary>Whether two types are compatible. An enum is so with the integer type that carries it, which C leaves to the compiler (C11
    /// 6.7.2.2p4): with any of its size here.</summary>
    private static bool AreCompatible(CType a, CType b) => a.IsCompatibleWith(b)
        || (a is CType.Enum || b is CType.Enum) && a.IsInteger && b.IsInteger && a.SizeOf == b.SizeOf;

    /// <summary>Whether two pointers lead to compatible types, whatever qualifiers these have.</summary>
    private static bool LeadToOneType(CType a, CType b)
    {
        return a is CType.Pointer { Pointee: var to } && b is CType.Pointer { Pointee: var other } ? AreCompatible(Bare(to), Bare(other)) : a.IsCompatibleWith(b);

        // The qualifiers of an array are its elements'.
        static CType Bare(CType t) => t is CType.Array a ? a with { Element = Bare(a.Element) } : t.Unqualified;
    }

    /// <summary><c>struct</c> or <c>union</c>, as the messages name what is neither a number nor a pointer.</summary>
    private string KindOf(CType t) => IsUnionType(t) ? "union" : "struct";

    // ---- binary operators ------------------------------------------------

    private const string UnusableVoid = "void value not ignored as it ought to be", VoidExpression = "invalid use of void expression";

    /// <summary>Whether <paramref name="op"/> takes these operands (C11 6.5.5 to 6.5.14), its first one being a value already if it is
    /// <c>&amp;&amp;</c> or <c>||</c> (<see cref="BuildTested"/>). <paramref name="ofVoid"/>: what is said of one without a value.</summary>
    private bool CheckOperands(BinOp op, CExpr left, CExpr right, SrcPos pos, string ofVoid = UnusableVoid)
    {
        if (IsErroneous(left) || IsErroneous(right)) { return false; }
        var (l, r) = (op is BinOp.LogAnd or BinOp.LogOr ? CType.Int : Decayed(left.Type), Decayed(right.Type));
        if (l is CType.VoidType || r is CType.VoidType) { ReportError(ofVoid, pos); return false; }
        var (numbers, pointers) = (IsNumber(l) && IsNumber(r), IsPointerOperand(l) && IsPointerOperand(r));
        var mixed = IsPointerOperand(l) && r.IsInteger || l.IsInteger && IsPointerOperand(r);
        var taken = op switch
        {
            BinOp.Add => numbers || mixed,
            BinOp.Sub => numbers || mixed && r.IsInteger || pointers && LeadToOneType(l, r),
            BinOp.Mul or BinOp.Div => numbers,
            BinOp.Eq or BinOp.Ne => numbers || pointers || mixed,
            BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge => l.IsArithmetic && r.IsArithmetic || pointers || mixed,
            BinOp.LogAnd or BinOp.LogOr => IsScalar(r),
            _ => l.IsInteger && r.IsInteger,
        };
        if (!taken) { ReportError($"invalid operands to binary {Spelled(op)} (have '{SpelledType(Promoted(l))}' and '{SpelledType(Promoted(r))}')", pos); }
        return taken;

        static CType Promoted(CType t) => t.IsInteger ? CType.IntegerPromote(t) : t;
    }

    /// <summary><paramref name="op"/> as C writes it.</summary>
    private static string Spelled(BinOp op) => op switch
    {
        BinOp.Add => "+", BinOp.Sub => "-", BinOp.Mul => "*", BinOp.Div => "/", BinOp.Mod => "%",
        BinOp.Shl => "<<", BinOp.Shr => ">>", BinOp.BitAnd => "&", BinOp.BitOr => "|", BinOp.BitXor => "^",
        BinOp.Lt => "<", BinOp.Gt => ">", BinOp.Le => "<=", BinOp.Ge => ">=", BinOp.Eq => "==", BinOp.Ne => "!=",
        BinOp.LogAnd => "&&", BinOp.LogOr => "||",
        _ => throw new IrUnsupportedException("internal: a C operator " + op),
    };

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

    /// <summary>Whether what <c>x op= y</c> computes, a <paramref name="value"/>, can be stored back (C11 6.5.16.2p1): a pointer plus an
    /// integer into a pointer, and else a number into a number.</summary>
    private void CheckStep(CType value, CType target, SrcPos pos)
    {
        if (IsPointerOperand(value) == IsPointerOperand(target) || target.Unqualified == CType.Bool) { return; }
        var (to, from) = (SpelledType(target.Unqualified), SpelledType(value));
        ReportError(IsPointerOperand(target) ? $"assignment to '{to}' from '{from}' makes pointer from integer without a cast"
            : target.Unqualified is CType.Enum ? $"incompatible types when assigning to type '{to}' from type '{from}'"
            : $"assignment to '{to}' from '{from}' makes integer from pointer without a cast", pos);
    }

    // ---- unary operators -------------------------------------------------

    /// <summary>Whether <paramref name="op"/> takes this operand (C11 6.5.2.4, 6.5.3.1 to 6.5.3.3). In GNU C <c>~</c> takes a complex
    /// number, and so do <c>++</c> and <c>--</c>.</summary>
    private bool CheckOperand(UnOp op, CExpr operand, SrcPos pos)
    {
        if (IsErroneous(operand)) { return false; }
        var type = Decayed(operand.Type);
        if (type is CType.VoidType)
        {
            // Of a place that is stored to, BuildStored has said so.
            if (op is UnOp.Plus or UnOp.Neg or UnOp.BitNot or UnOp.LogNot or UnOp.Deref) { ReportError(op == UnOp.Deref ? UnusableVoid : VoidExpression, pos); }
            return false;
        }
        var taken = op switch
        {
            UnOp.Plus or UnOp.Neg => IsNumber(type),
            UnOp.BitNot => type.IsInteger || IsComplexType(type),
            UnOp.Deref => IsPointerOperand(type),
            _ => IsScalar(type),
        };
        if (taken) { return true; }
        ReportError(op switch
        {
            UnOp.Plus => "wrong type argument to unary plus",
            UnOp.Neg => "wrong type argument to unary minus",
            UnOp.BitNot => "wrong type argument to bit-complement",
            UnOp.LogNot => "wrong type argument to unary exclamation mark",
            UnOp.Deref => $"invalid type argument of unary '*' (have '{SpelledType(type)}')",
            UnOp.PreInc or UnOp.PostInc => "wrong type argument to increment",
            _ => "wrong type argument to decrement",
        }, pos);
        return false;
    }

    // ---- what is tested --------------------------------------------------

    /// <summary>Bind a value that is compared with 0: the condition of an <c>if</c>, of a loop or of <c>?:</c>, and the first operand
    /// of <c>&amp;&amp;</c> and <c>||</c>. It must be a scalar (C11 6.8.4.1p1, 6.8.5p2, 6.5.13p2, 6.5.15p2).</summary>
    private CExpr BuildTested(Item it)
    {
        var tested = BuildExpr(it);
        var type = Decayed(tested.Type);
        if (type is CType.VoidType) { ReportError(UnusableVoid, it); }
        else if (!IsScalar(type)) { ReportError($"used {KindOf(type)} type value where scalar is required", it); }
        return tested;
    }

    /// <summary>The value that a <c>switch</c> chooses by must be an integer (C11 6.8.4.2p1).</summary>
    private void CheckSwitched(CExpr subject, Item at)
    {
        if (!subject.Type.IsInteger) { ReportError("switch quantity not an integer", at); }
    }

    // ---- ?: --------------------------------------------------------------

    /// <summary>Whether the second and the third operand of <c>?:</c> go together (C11 6.5.15p3): two numbers, two structs of one type,
    /// two pointers to compatible types, or a pointer beside a null pointer constant or a <c>void *</c>. In GNU C only one of them may be
    /// <c>void</c>.</summary>
    private bool CheckArms(CExpr then, CExpr els, SrcPos pos)
    {
        if (IsErroneous(then) || IsErroneous(els)) { return false; }
        var (a, b) = (Decayed(then.Type), Decayed(els.Type));
        if (a is CType.VoidType || b is CType.VoidType || IsNumber(a) && IsNumber(b) || a.Equals(b)) { return true; }
        static bool IsVoidPointer(CType t) => t is CType.Pointer { Pointee.Unqualified: CType.VoidType };
        string message;
        if (IsPointerOperand(a) && IsPointerOperand(b))
        {
            if (LeadToOneType(a, b) || IsVoidPointer(a) || IsVoidPointer(b)) { return true; }
            message = "pointer type mismatch in conditional expression";
        }
        else if (IsPointerOperand(a) && b.IsInteger || a.IsInteger && IsPointerOperand(b))
        {
            if (IsNullPointerConstant(a.IsInteger ? then : els)) { return true; }
            message = "pointer/integer type mismatch in conditional expression";
        }
        else { message = "type mismatch in conditional expression"; }
        ReportError(message, pos);
        return false;
    }

    // ---- [] . -> ---------------------------------------------------------

    /// <summary>Whether <paramref name="array"/>, built from <paramref name="source"/>, has elements that <paramref name="index"/> can
    /// choose (C11 6.5.2.1p1).</summary>
    private bool CheckSubscript(CExpr array, Item source, CExpr index, SrcPos pos)
    {
        if (IsErroneous(array) || IsErroneous(index)) { return false; }
        var message = !IsPointerOperand(Decayed(array.Type)) || IsFunction(array, source) ? "subscripted value is neither array nor pointer nor vector"
            : !index.Type.IsInteger ? "array subscript is not an integer"
            : IsFuncPtr(array.Type) ? "subscripted value is pointer to function"
            : null;
        if (message is not null) { ReportError(message, pos); }
        return message is null;
    }

    /// <summary>Whether <paramref name="base_"/> has the member <paramref name="field"/>, or what it points to if
    /// <paramref name="arrow"/> (C11 6.5.2.3p1, p2).</summary>
    private bool CheckMember(CExpr base_, string field, bool arrow)
    {
        if (IsErroneous(base_)) { return false; }
        var type = arrow ? Decayed(base_.Type) : base_.Type.Unqualified;
        var owner = arrow ? PointeeOf(type) ?? type : base_.Type;
        string? message = null;
        if (arrow && type is CType.VoidType) { message = UnusableVoid; }
        else if (arrow && !IsPointerOperand(type)) { message = $"invalid type argument of '->' (have '{SpelledType(type)}')"; }
        else if (owner.Unqualified is not CType.Named aggregate)
        {
            // A pointer too many to a struct is what one forgets.
            var name = owner.Unqualified is CType.Pointer { Pointee.Unqualified: CType.Named } ? NameOfPlace(base_) : null;
            message = name is null ? $"request for member '{field}' in something not a structure or union"
                : arrow ? $"'{name}' is a pointer to pointer; did you mean to dereference it before applying '->' to it?"
                : $"'{name}' is a pointer; did you mean to use '->'?";
        }
        else if (!MayHaveMember(aggregate.Name, field))
        {
            message = $"'{SpelledType(owner)}' has no member named '{field}'";
        }
        if (message is not null) { ReportError(message, base_.Pos); }
        return message is null;
    }

    /// <summary>Whether the struct or union <paramref name="name"/> has the member <paramref name="field"/>, of its own or of an unnamed
    /// struct or union in it. One whose members are not known may.</summary>
    private bool MayHaveMember(string name, string field)
    {
        if (!_structFields.TryGetValue(name, out var fields)) { return true; }
        foreach (var f in fields) { if (f.Name == field) { return true; } }
        return _promoted.TryGetValue(name, out var promoted) && promoted.ContainsKey(field);
    }

    /// <summary>A variable, or a member of one, as the program names it. Null for any other expression.</summary>
    private static string? NameOfPlace(CExpr place) => Unparen(place) switch
    {
        VarRef v => v.Sym.Name,
        Member m => NameOfPlace(m.Base) is { } owner ? $"{owner}{(m.Arrow ? "->" : ".")}{m.Field}" : null,
        _ => null,
    };

    // ---- casts -----------------------------------------------------------

    /// <summary>Whether a cast makes a <paramref name="target"/> of this operand (C11 6.5.4p2 to p4): a scalar of a scalar, but no
    /// pointer of a floating number nor the reverse, and nothing of a struct. GNU C has a cast of a struct to its own type, and one to a
    /// union of a value that the union has a member for.</summary>
    private bool CheckCast(CType target, CExpr operand, SrcPos pos)
    {
        if (IsErroneous(operand)) { return true; }   // its type is the cast's whatever it was of
        var (to, from) = (target.Unqualified, ValueType(operand));
        const string Aggregate = "aggregate value used where ", Pointer = "pointer value used where ";
        var message = (to, from) switch
        {
            (CType.Array, _) => "cast specifies array type",
            (CType.Func { IsFunctionType: true }, _) => "cast specifies function type",
            (CType.VoidType, _) => null,
            (_, CType.VoidType) => VoidExpression,
            (CType.Named a, CType.Named b) when a.Name == b.Name => null,
            (CType.Named union, _) when IsUnionType(union) => MemberOfType(union.Name, from) is null ? "cast to union type from type not present in union" : null,
            (CType.Named, _) => "conversion to non-scalar type requested",
            (CType.Pointer or CType.Func, _) => from.IsInteger || IsPointerOperand(from) ? null : "cannot convert to a pointer type",
            (_, CType.Named) => to == CType.Bool ? $"used {KindOf(from)} type value where scalar is required"
                : Aggregate + (to.IsInteger ? "an integer was expected" : IsComplexType(to) ? "a complex was expected" : "a floating-point was expected"),
            (_, CType.Pointer or CType.Func) when !to.IsInteger => Pointer + (IsComplexType(to) ? "a complex was expected" : "a floating-point was expected"),
            _ => null,
        };
        if (message is not null) { ReportError(message, pos); }
        return message is null;
    }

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
