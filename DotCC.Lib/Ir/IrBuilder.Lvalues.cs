#nullable enable

using System.Linq;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

/// <summary>
/// Lvalues: the expressions that name an object, and not only a value (C11 6.3.2.1). An assignment, <c>++</c> and <c>--</c> need
/// one that can be stored to, and <c>&amp;</c> needs one, or a function. A program that has something else there would not compile
/// as C#, or would do something else than it says (an array is a pointer variable in C#), so it is refused here, in gcc's words.
/// </summary>
internal sealed partial class IrBuilder
{
    // The operators that store to an operand, as the messages name them.
    private const string Assignment = "assignment", Increment = "increment", Decrement = "decrement";

    /// <summary>Whether <paramref name="e"/> is an lvalue. A literal of a string or a compound one is an object too (C11 6.5.1p4,
    /// 6.5.2.5p4), though its node is a value to the back ends.</summary>
    private static bool IsObject(CExpr e) => e switch
    {
        Paren p => IsObject(p.Inner),
        StructInit or StackArray or DefaultLit or Cast { FromLiteral: true } or LitStr or LitU16Str or LitU32Str => true,
        Member { Arrow: false } m => IsObject(m.Base),
        _ => e.IsLValue,
    };

    /// <summary>Whether <paramref name="e"/> is an array, which cannot be stored to as a whole. (The symbol of a variable-length one
    /// is typed as a pointer.)</summary>
    private static bool IsWholeArray(CExpr e) => e.Type.Unqualified is CType.Array || Unparen(e) is VarRef { Sym.IsVla: true };

    /// <summary>Bind the operand that <paramref name="store"/> stores to. It must be a modifiable lvalue (C11 6.5.16p2, 6.5.2.4p1,
    /// 6.5.3.1p1). What is none has its error here, and no second one for the value.</summary>
    private CExpr BuildStored(Item operand, string store)
    {
        var place = BuildExpr(operand);
        var pos = SrcPos.From(operand);
        var array = IsWholeArray(place);
        var refusal = array && store == Assignment ? "assignment to expression with array type"
            : place.Type.Unqualified is CType.VoidType ? VoidExpression
            : array || !IsObject(place) ? $"lvalue required as {(store == Assignment ? "left operand of assignment" : store + " operand")}"
            : null;
        if (refusal is not null)
        {
            ReportError(refusal, pos);
            return Erroneous;
        }
        CheckNotReadOnly(place, pos, store);
        return ByAddress(place);
    }

    /// <summary>A place to store to, with the compound literal that it is, or is a part of, reached by its address: the back ends
    /// have the literal itself as a value.</summary>
    private static CExpr ByAddress(CExpr place) => place switch
    {
        Paren p => p with { Inner = ByAddress(p.Inner) },
        Member { Arrow: false } m => m with { Base = ByAddress(m.Base) },
        StructInit or DefaultLit or Cast { FromLiteral: true } => new Unary(UnOp.Deref,
            new Unary(UnOp.AddrOf, place) { Type = new CType.Pointer(place.Type), Pos = place.Pos }) { Type = place.Type, IsLValue = true, Pos = place.Pos },
        _ => place,
    };

    /// <summary>Diagnose a store to a <c>const</c> object, or to a struct or union with a <c>const</c> member (C11 6.3.2.1p1). It is an
    /// error in gcc and clang too, and what lets a const array be read from the program's image. The type of the lvalue says it, so
    /// this sees a const variable, what a pointer to const points at, and a const array's element. A store in a system header is
    /// not the user's.</summary>
    private void CheckNotReadOnly(CExpr place, SrcPos pos, string store)
    {
        if (!place.Type.IsConst && !HasConstMember(place.Type) || pos.IsSystemHeader) { return; }
        var what = Unparen(place) switch
        {
            VarRef { Sym: { Kind: SymKind.Param } sym } => $"read-only parameter '{sym.Name}'",
            VarRef { Sym: var sym } => $"read-only variable '{sym.Name}'",
            Member m when (m.Arrow ? PointeeOf(m.Base.Type) : m.Base.Type) is { IsConst: true } => $"member '{m.Field}' in read-only object",
            Member m => $"read-only member '{m.Field}'",
            _ => "read-only location",
        };
        ReportError($"{store} of {what}", pos);
    }

    /// <summary>Whether <paramref name="type"/> is a struct or union with a const member, its own or one of a struct, a union or an
    /// array in it.</summary>
    private bool HasConstMember(CType type) => type.Unqualified switch
    {
        CType.Array a => a.Element.IsConst || HasConstMember(a.Element),
        CType.Named n => _structFields.TryGetValue(n.Name, out var fields) && fields.Any(f => f.Type.IsConst || HasConstMember(f.Type)),
        _ => false,
    };

    /// <summary><c>&amp;E</c>. E must be a function, or an lvalue that is neither a bit-field nor declared <c>register</c> (C11
    /// 6.5.3.2p1).</summary>
    private CExpr BuildAddressOf(Item operand)
    {
        var place = BuildUnread(operand);
        var function = Unparen(place) is VarRef { Sym.Kind: SymKind.Func };
        // `&*fp` is `fp` (C11 6.5.3.2p3), which is all that `*fp` comes to.
        if (IsFuncPtr(place.Type) && Bare(operand).Content is C.Deref) { return place; }
        // So is `&*p` of a `void *`, and `&p[n]` is `p + n`: there is no object of type `void` to take the address of.
        if (place.Type.Unqualified is CType.VoidType)
        {
            if (Unparen(place) is Unary { Op: UnOp.Deref } u) { return u.Operand; }
            if (Unparen(place) is Index ix) { return ElementAddress(ix); }
        }
        if (!function && !IsObject(place)) { ReportError("lvalue required as unary '&' operand", operand); }
        else if (Unparen(place) is Member m && Module.FieldOf(m) is { IsBitField: true }) { ReportError($"cannot take address of bit-field '{m.Field}'", operand); }
        else if (VariableOf(place) is { Storage: Storage.Register } register) { ReportError($"address of register variable '{register.Name}' requested", operand); }
        // `&vla` is the address of the array, which the symbol (typed as a pointer to the elements) already holds: a
        // pointer to an array of unknown extent with that value, not the address of the variable that holds it (GH #468).
        if (Unparen(place) is VarRef { Sym: { IsVla: true, Type: CType.Pointer vlaPointer } } vla)
        {
            var whole = new CType.Pointer(new CType.Array(vlaPointer.Pointee, null));
            return new Cast(whole, vla) { Type = whole };
        }
        // Record the target-neutral C fact that an object's address is taken (&x), for
        // any var or param. Each backend decides what it implies: the C# backend stores
        // an address-taken pointer GLOBAL as `nint` (a pointer T can't be
        // Unsafe.AsPointer<T>, CS0306; see CSharpBackend.NintStorage), while the wat backend
        // gives any address-taken local/param a linear-memory frame slot. Set here, at
        // the one site every `&` node is built, so the fact is complete and no backend
        // has to re-derive it by walking the tree.
        if (Unparen(place) is VarRef { Sym: { Kind: SymKind.Var or SymKind.Param } sym }) { sym.AddressTaken = true; }
        // `&f` of a function designator is the pointer to the function, which in dotcc's IR IS the fn-ptr type (a bare
        // CType.Func), so Pointer(Func) only ever means a pointer TO a function pointer (`&fp`, a `(**name)` declarator).
        return new Unary(UnOp.AddrOf, place) { Type = function ? place.Type : new CType.Pointer(place.Type) };
    }

    /// <summary><c>E1 + E2</c> for <c>E1[E2]</c>, of which it is the address (C11 6.5.3.2p3).</summary>
    private Binary ElementAddress(Index element) => new(BinOp.Add, element.Base, Module.Promoted(element.Idx))
    {
        Type = Decayed(element.Base.Type), UsualConversions = true, Pos = element.Pos,
    };

    /// <summary>The variable that <paramref name="place"/> is or is a part of: a member, or an element of an array in it.</summary>
    private static Symbol? VariableOf(CExpr place) => Unparen(place) switch
    {
        VarRef v => v.Sym,
        Member { Arrow: false } m => VariableOf(m.Base),
        Index i when IsWholeArray(i.Base) => VariableOf(i.Base),
        Unary { Op: UnOp.Deref } u when IsWholeArray(u.Operand) => VariableOf(u.Operand),
        _ => null,
    };

    /// <summary><paramref name="expression"/> without the parentheses around it.</summary>
    private static Item Bare(Item expression)
    {
        while (expression.Content is C.Paren p) { expression = p.Arg1; }
        return expression;
    }
}
