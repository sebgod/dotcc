#nullable enable

using System;
using System.Collections.Generic;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

/// <summary>C11's atomic types, and the operands of the functions that compute on one.</summary>
internal sealed partial class IrBuilder
{
    /// <summary><paramref name="type"/> with the qualifier <c>_Atomic</c>, which an array and a function cannot have (C11 6.7.3p3). The
    /// <paramref name="specifier"/> <c>_Atomic(type)</c> takes no qualified type either (6.7.2.4p3).</summary>
    private CType AtomicType(CType type, Item at, bool specifier = false)
    {
        Gate(2011, "_Atomic", at);
        if (type is CType.Array) { ReportError("'_Atomic'-qualified array type", at); return type; }
        if (type is CType.Func { IsFunctionType: true }) { ReportError("'_Atomic'-qualified function type", at); return type; }
        if (specifier && type.Quals != TypeQual.None) { ReportError("'_Atomic' applied to a qualified type", at); }
        return type.WithQuals(TypeQual.Atomic);
    }

    /// <summary>Check the operands of <paramref name="name"/>, if it is one of the functions that compute on an atomic object: C11's
    /// <c>atomic_fetch_*</c> and gcc's <c>__atomic_fetch_*</c> and <c>__atomic_*_fetch</c>. The object is an integer but no
    /// <c>_Bool</c>, or a pointer (7.17.7.5p1). The functions of the IR count the bytes of a pointer, as gcc's do, so the elements that
    /// C11's count (their operand is a <c>ptrdiff_t</c>, 7.17.1p5) become bytes here.</summary>
    private void BindAtomicFetch(string name, List<CExpr> args, SrcPos pos)
    {
        var standard = name.StartsWith("atomic_fetch_", StringComparison.Ordinal);
        if (!standard && !(name.StartsWith("__atomic_", StringComparison.Ordinal) && name.Contains("fetch", StringComparison.Ordinal)) || args.Count < 2) { return; }
        var type = PointeeOf(args[0].Type)?.Unqualified;
        if (type is not (CType.Pointer or CType.Func or CType.Enum or CType.Prim { Integer: true, Name: not "_Bool" }))
        {
            ReportError($"operand type '{SpelledType(args[0].Type)}' is incompatible with argument 1 of '{name}'", pos);
        }
        else if (standard && type is CType.Pointer { Pointee: var element } && element.Unqualified is not CType.VoidType
            && (name.Contains("_add", StringComparison.Ordinal) || name.Contains("_sub", StringComparison.Ordinal)))
        {
            CheckDefined(element, pos);
            static CExpr Signed(CExpr e) => new Cast(CType.Long, e) { Type = CType.Long, Pos = e.Pos };
            var size = Signed(new SizeOfExpr(element) { Type = CType.SizeT });
            args[1] = new Binary(BinOp.Mul, Signed(args[1]), size) { Type = CType.Long, UsualConversions = true, Pos = args[1].Pos };
        }
    }

    /// <summary>The value that C11's <paramref name="name"/> stores, if it is one of the generic functions that do, converts to the type of
    /// the atomic object (7.17.7.1, 7.17.7.3, 7.17.7.4). gcc's macros initialize an object of that type with it, and say so.</summary>
    private void ConvertAtomicValue(string name, List<CExpr> args)
    {
        var stored = (name.EndsWith("_explicit", StringComparison.Ordinal) ? name[..^"_explicit".Length] : name) switch
        {
            "atomic_init" or "atomic_store" or "atomic_exchange" => 1,
            "atomic_compare_exchange_strong" or "atomic_compare_exchange_weak" => 2,
            _ => int.MaxValue,
        };
        if (stored < args.Count && PointeeOf(args[0].Type) is { } type) { args[stored] = Converted(args[stored], type, args[stored].Pos, new(Storing.Initialization)); }
    }
}
