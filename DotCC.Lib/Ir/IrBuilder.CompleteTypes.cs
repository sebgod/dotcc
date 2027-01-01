#nullable enable

using System.Collections.Generic;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

/// <summary>
/// A struct or union that has been declared and not defined is an incomplete type (C11 6.2.5p22), and so is an array of unknown
/// size. A program can point to it and pass the pointer on. What needs its size or its members is an error, reported here in gcc's
/// words.
/// </summary>
internal sealed partial class IrBuilder
{
    /// <summary>The struct or union that an object of type <paramref name="t"/> is or an array of, if this unit has not defined it so
    /// far, or null.</summary>
    private CType? IncompleteIn(CType t) => t.Unqualified switch
    {
        CType.Array a => IncompleteIn(a.Element),
        CType.Named n when Module.DeclaredTags.Contains(n.Name) && !_definedHere.Contains(n.Name)
            && !Module.RuntimeTags.Contains(n.Name) && !Module.OpaqueObjects.ContainsKey(n.Name) => n,
        _ => null,
    };

    /// <summary>An object needs a complete type (C11 6.7p7); gcc's error. (Of an array the declarator has said so,
    /// <see cref="CheckElementType"/>.)</summary>
    private void CheckObjectType(string name, CType type, SrcPos pos)
    {
        if (type.Unqualified is not CType.Array && IncompleteIn(type) is not null) { ReportError($"storage size of '{name}' isn't known", pos); }
    }

    /// <summary>The elements of an array need a complete type wherever it is written (C11 6.7.6.2p1); gcc's error.</summary>
    private void CheckElementType(CType element, Item at)
    {
        if (IncompleteIn(element) is { } incomplete) { ReportError($"array type has incomplete element type '{SpelledType(incomplete)}'", at); }
    }

    /// <summary>The objects that a function which is defined takes and returns need complete types too (C11 6.7.6.3p4, 6.9.1p3);
    /// gcc's errors.</summary>
    private void CheckSignatureTypes(FnSig sig, SrcPos pos)
    {
        if (IncompleteIn(sig.Return) is not null) { ReportError("return type is an incomplete type", pos); }
        for (var i = 0; i < sig.Params.Count; i++)
        {
            if (IncompleteIn(sig.Params[i].Type) is not null) { ReportError($"parameter {i + 1} ('{sig.Params[i].Name}') has incomplete type", pos); }
        }
    }

    /// <summary>An operator that needs to know what is in a struct, or how large it is, has one that is not defined; gcc's
    /// error.</summary>
    private void CheckDefined(CType? type, SrcPos pos)
    {
        if (type is not null && IncompleteIn(type) is { } incomplete) { ReportError($"invalid use of undefined type '{SpelledType(incomplete)}'", pos); }
    }

    /// <summary>The expression whose value nothing reads: the operand of <c>&amp;</c>, <c>sizeof</c> or <c>typeof</c>.</summary>
    private object? _unread;

    /// <summary>Bind the operand of an operator that does not read its value. So <c>&amp;*p</c> is <c>p</c>, whatever it points to
    /// (C11 6.5.3.2p3).</summary>
    private CExpr BuildUnread(Item operand)
    {
        _unread = Bare(operand).Content;
        return BuildExpr(operand);
    }

    /// <summary><c>*p</c>.</summary>
    private CExpr BuildDeref(C.Deref deref)
    {
        var unread = ReferenceEquals(_unread, deref);
        var place = Un(UnOp.Deref, deref.Arg1);
        if (unread) { return place; }
        CheckDefined(place.Type, SrcPos.From(deref.Arg1));
        return place is Unary { Type.Unqualified: CType.VoidType } u ? ReadVoid(u.Operand) : place;
    }

    /// <summary>What <paramref name="pointer"/> leads to, where that is <c>void</c>. GNU C takes <c>*p</c> and <c>p[n]</c> then, as an
    /// expression without a value: there is nothing to read, and only the pointer is evaluated.</summary>
    private static CExpr ReadVoid(CExpr pointer) => new Cast(CType.Void, pointer) { Type = CType.Void, Pos = pointer.Pos };

    /// <summary>The arrays that this unit defines at file scope with <c>int a[];</c>, which says no size, and where. Each keeps its
    /// place among the globals.</summary>
    private readonly List<(GlobalVar Place, Declarator Declared, SrcPos Pos)> _openArrays = [];

    /// <summary>An array without a size at file scope. A later declaration in the file may say it, by itself or with its
    /// initializer (C11 6.9.2p2). ISO C has none with internal linkage (6.9.2p3), which gcc takes all the same.</summary>
    private GlobalVar OpenArray(Symbol sym, Declarator d)
    {
        if (sym.IsTuLocal) { _gate?.Report($"array size missing in '{d.Name}'", d.At.Position.Line); }
        var place = new GlobalVar(sym, null);
        _openArrays.Add((place, d, SrcPos.From(d.At)));
        return place;
    }

    /// <summary>Give the unit's open arrays their storage. One that no declaration has said the size of has one element (C11
    /// 6.9.2p5); gcc's warning.</summary>
    private void CompleteArrays()
    {
        foreach (var (place, d, pos) in _openArrays)
        {
            var at = Globals.FindIndex(g => ReferenceEquals(g, place));
            if (at < 0 || place.Sym.Type is not CType.Array array) { continue; }   // defined with an initializer after all
            if (array.Count is null)
            {
                Diagnostics.Add(new Diagnostic(Severity.Warning, $"array '{d.Name}' assumed to have one element", pos, _file));
                array = array with { Count = 1 };
            }
            Globals[at] = StaticArray(place.Sym, d, array, inFunction: false);
        }
        _openArrays.Clear();
    }

    /// <summary>An object at file scope may get its complete type after its declaration, but in the same file (C11 6.9.2p3,
    /// 6.9.2p5).</summary>
    private void CheckFileScopeObjects()
    {
        CompleteArrays();
        foreach (var (name, definition) in _unitObjects)
        {
            if (definition.File == _file) { CheckObjectType(name, definition.Global.Sym.Type, definition.Pos); }
        }
    }

    /// <summary><c>sizeof(T)</c>.</summary>
    private CExpr BuildSizeofType(CType type, Item at)
    {
        CheckSizeofType(type, at);
        return SizeOf(type);
    }

    /// <summary>The size of <paramref name="type"/>. <c>void</c> and a function type have none in ISO C and the size 1 in GNU C, where
    /// a pointer to one steps by it.</summary>
    private static CExpr SizeOf(CType type) => type.Unqualified is CType.VoidType or CType.Func { IsFunctionType: true }
        ? SizeConstant(1)
        : new SizeOfExpr(type) { Type = CType.SizeT };

    /// <summary>Whether <paramref name="operand"/>, built from <paramref name="source"/>, is a function and no pointer to one: the name
    /// of one, or <c>*fp</c>, which comes to <c>fp</c> in the IR.</summary>
    private static bool IsFunction(CExpr operand, Item source) =>
        Unparen(operand) is VarRef { Sym.Kind: SymKind.Func } || IsFuncPtr(operand.Type) && Bare(source).Content is C.Deref;

    /// <summary>What <c>sizeof</c> measures must be complete (C11 6.5.3.4p1), and so must be what <c>_Alignof</c> does; gcc's
    /// error.</summary>
    private void CheckSizeofType(CType type, Item at, string measure = "sizeof")
    {
        if (type.Unqualified is not CType.Array { Count: null } && IncompleteIn(type) is null) { return; }
        ReportError($"invalid application of '{measure}' to incomplete type '{SpelledType(type)}'", at);
    }
}
