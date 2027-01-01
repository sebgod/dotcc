#nullable enable

using System;
using System.Linq;

namespace DotCC.Ir;

/// <summary>Compatible types and their composite type (C11 6.2.7).</summary>
public abstract partial record CType
{
    /// <summary>Whether C takes this type and <paramref name="other"/> for compatible ones: equal, but for the size of an array that
    /// only one of them says (C11 6.7.6.2p6), as <c>int (*)[4]</c> and the address of an <c>extern int a[];</c> are. An enum is
    /// compatible with the integer type that carries it as well, and which one that is C leaves to the compiler (6.7.2.2p4):
    /// <paramref name="carries"/> has the say, and without it none is.</summary>
    internal bool IsCompatibleWith(CType other, Func<Enum, CType, bool>? carries = null)
    {
        return Are(this, other);

        bool Are(CType x, CType y) => (x, y) switch
        {
            (Array a, Array b) => x.Quals == y.Quals && (a.Count == b.Count || a.Count is null || b.Count is null) && Are(a.Element, b.Element),
            (Pointer a, Pointer b) => x.Quals == y.Quals && Are(a.Pointee, b.Pointee),
            (Func a, Func b) => x.Quals == y.Quals && a.Variadic == b.Variadic && a.Params.Count == b.Params.Count
                && Are(a.Return, b.Return) && a.Params.Zip(b.Params).All(p => Are(p.First, p.Second)),
            (Enum e, Prim) => x.Quals == y.Quals && carries?.Invoke(e, y.Unqualified) == true,
            (Prim, Enum) => Are(y, x),
            _ => x.Equals(y),
        };
    }

    /// <summary>What this type and <paramref name="other"/> make together where C asks for the composite of two compatible types
    /// (C11 6.2.7p3): the size of an array is known if one of them says it. For types that are not compatible it is this one.</summary>
    internal CType CompositeWith(CType other) => Equals(other) || !IsCompatibleWith(other) ? this : (this, other) switch
    {
        (Array a, Array b) => a with { Count = a.Count ?? b.Count, Element = a.Element.CompositeWith(b.Element) },
        (Pointer a, Pointer b) => a with { Pointee = a.Pointee.CompositeWith(b.Pointee) },
        (Func a, Func b) => a with
        {
            Return = a.Return.CompositeWith(b.Return), Params = [.. a.Params.Zip(b.Params, (x, y) => x.CompositeWith(y))],
        },
        _ => this,
    };

    /// <summary>The type of a conditional whose arms are the pointers <paramref name="a"/> and <paramref name="b"/> (C11 6.5.15p6):
    /// a pointer to <c>void</c> if either is one (beside one to a function that is GNU C), and else to the composite of what they
    /// point to, with the qualifiers that either one has there.</summary>
    internal static CType OfPointerArms(CType a, CType b)
    {
        if (a is not Pointer { Pointee: var x } || b is not Pointer { Pointee: var y })
        {
            return b is Pointer { Pointee.Unqualified: VoidType } ? b : a.CompositeWith(b);
        }
        var pointee = x.Unqualified is VoidType ? x : y.Unqualified is VoidType ? y : x.Unqualified.CompositeWith(y.Unqualified);
        return new Pointer(pointee.WithQuals(x.Quals | y.Quals));
    }
}
