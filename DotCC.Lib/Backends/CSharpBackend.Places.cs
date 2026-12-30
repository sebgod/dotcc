#nullable enable

using System.Collections.Generic;
using DotCC.Ir;

namespace DotCC.Backends;

/// <summary>
/// Places that C# does not have. zig stores into what an optional holds and takes its address (<c>o.? = 5</c>,
/// <c>&amp;o.?</c>, GH #560), and so into any part of it. In C# that is <c>Nullable.Value</c>, a property that can only be
/// read: it gives a copy.
/// </summary>
internal sealed partial class CSharpBackend
{
    /// <summary><paramref name="place"/> as a store, an <c>&amp;</c> or a method that changes its receiver reaches it: the
    /// payload of an optional on the way there is what a pointer into the optional points at (<c>ZigMem.Unwrap</c>, which
    /// panics on a null one as reading it does). A place without one is returned as it is, as is a payload that is no
    /// place, since what holds it is only a value.</summary>
    private static CExpr Placed(CExpr place)
    {
        switch (place)
        {
            case Paren p when Placed(p.Inner) is var inner && !ReferenceEquals(inner, p.Inner):
                return inner;
            // An optional array gives the pointer to its elements, which are in the optional.
            case Member { Arrow: false, Type.Unqualified: not CType.Array } payload when IsOptionalValue(payload) && ExprOperands.NamesObject(payload.Base):
            {
                var optional = new Unary(UnOp.AddrOf, payload.Base) { Type = new CType.Pointer(payload.Base.Type), Pos = payload.Pos };
                var pointer = new CType.Pointer(payload.Type);
                var held = new Call("ZigMem.Unwrap", new List<CExpr> { optional }, new List<CType> { optional.Type }) { Type = pointer, Pos = payload.Pos };
                return new Unary(UnOp.Deref, held) { Type = payload.Type, IsLValue = true, Pos = payload.Pos };
            }
            case Member { Arrow: false } m when Placed(m.Base) is var owner && !ReferenceEquals(owner, m.Base):
                return m with { Base = owner };
            case TupleIndex t when Placed(t.Tuple) is var tuple && !ReferenceEquals(tuple, t.Tuple):
                return t with { Tuple = tuple };
            case DotCC.Ir.Index { Base.Type.Unqualified: CType.Array } ix when Placed(ix.Base) is var array && !ReferenceEquals(array, ix.Base):
                return ix with { Base = array };
            default:
                return place;
        }
    }
}
