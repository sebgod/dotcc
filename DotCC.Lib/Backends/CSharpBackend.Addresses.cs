#nullable enable

using System;
using System.Collections.Generic;
using DotCC.Ir;

namespace DotCC.Backends;

/// <summary>
/// The address of a member that is reached through a pointer. In C it is the pointer plus the member's offset and reads nothing
/// (C11 6.5.2.3, 6.5.3.2p3), so it is there for a pointer to no object too: the hand-written <c>offsetof</c>
/// (<c>&amp;((T *)0)-&gt;m</c>), the first member of a null pointer, what <c>container_of</c> gives at the end of a list. C#'s
/// <c>&amp;p-&gt;m</c> reads a byte at <c>p</c> first, which a null pointer does not survive (GH #682), so the addition is
/// written out.
/// </summary>
internal sealed partial class CSharpBackend
{
    /// <summary>The address of <paramref name="place"/> as a <paramref name="pointer"/>, where it is a member that is reached through a
    /// pointer. Null for any other place, for a member that has no address in C#, and for one whose offset only .NET knows.</summary>
    private (string Text, int Precedence)? MemberAddress(CExpr place, CType pointer)
    {
        if (Unparen(place) is not Member member || Reached(member) is not (var from, var bytes) || PropertyIn(member) is not null) { return null; }
        var (type, at) = (Cs(pointer), Sub(from, PUnary));
        if (bytes == 0) { return ($"({type}){at}", PUnary); }
        return type == "byte*" ? ($"(byte*){at} + {bytes}", PAdd) : ($"({type})((byte*){at} + {bytes})", PUnary);
    }

    /// <summary>The member whose address the pointer <paramref name="value"/> is: that of <c>&amp;p-&gt;m</c>, and an array by itself.</summary>
    private static CExpr? Addressed(CExpr value) => Unparen(value) switch
    {
        Unary { Op: UnOp.AddrOf } address => address.Operand,
        Member { Type.Unqualified: CType.Array } array => array,
        _ => null,
    };

    /// <summary>The pointer that <paramref name="member"/> is reached through and the bytes from what it points to.</summary>
    private (CExpr Pointer, int Bytes)? Reached(Member member)
    {
        if (FieldOffset(member) is not { } offset) { return null; }
        if (member.Arrow) { return (member.Base, offset); }
        return Unparen(member.Base) switch
        {
            Member outer => Reached(outer) is (var from, var bytes) ? (from, bytes + offset) : null,
            Unary { Op: UnOp.Deref } pointee => (pointee.Operand, offset),
            DotCC.Ir.Index element => (new Unary(UnOp.AddrOf, element) { Type = new CType.Pointer(element.Type) }, offset),
            _ => null,
        };
    }

    /// <summary>An array as the base of a subscript whose element is read or written. A fixed buffer is subscripted where it is
    /// (<c>p-&gt;name[i]</c>): an access to an element of no object is one in C as well.</summary>
    private string Subscripted(CExpr array) =>
        Unparen(array) is Member { Type.Unqualified: CType.Array held } member && IsFixedBufferType(Cs(held.FlatElement)) && Reached(member) is not null
            ? $"{MemberBaseText(member)}{(member.Arrow ? "->" : ".")}{FieldName(member)}"
            : Sub(array, PPostfix);

    /// <summary>The offset of the field that <paramref name="member"/> names in the C# struct (see <see cref="FieldOffsets"/>).</summary>
    private int? FieldOffset(Member member) =>
        IrModule.MemberOwner(member) is { } owner && FieldOffsets(owner.Name) is { } offsets && offsets.TryGetValue(member.Field, out var offset)
            ? offset : null;

    private readonly Dictionary<string, Dictionary<string, int>?> _fieldOffsets = new(StringComparer.Ordinal);

    /// <summary>The offset .NET gives each field with storage, but for bit-fields, of the struct or union emitted for
    /// <paramref name="name"/>. It is the layout model's, except past a struct whose flexible array .NET knows nothing of (see
    /// <see cref="ClrLayout"/>). Null for a type the runtime has and for a struct with a field that only .NET sizes.</summary>
    internal IReadOnlyDictionary<string, int>? FieldOffsets(string name)
    {
        if (_fieldOffsets.TryGetValue(name, out var known)) { return known; }
        return _fieldOffsets[name] = Computed();

        Dictionary<string, int>? Computed()
        {
            var plan = GnuPlan(name);
            if (_typesByName?.GetValueOrDefault(name) is not { IsRuntimeOwned: false } def || _module is not { } module
                || module.FieldPlaces(name) is not { } places || module.UnsizedTypeIn(def.Fields) is not null)
            {
                return null;
            }
            // An explicit layout has the model's offsets, a plan is made to have them, and the padding before a field is too.
            var modeled = plan is not null || module.IsPackedStruct(name) || PaddedPlaces(def) is not null;
            var pack = def.Pack > 0 ? def.Pack : MaxPack;
            var offsets = new Dictionary<string, int>(StringComparer.Ordinal);
            var end = 0;
            foreach (var (field, offset, size, align) in EmittedFields(places))
            {
                var at = def.IsUnion ? 0 : modeled ? offset : AlignUp(end, Math.Min(align, pack));
                end = at + size;
                if (!field.IsBitField) { offsets[field.Name] = at; }
            }
            return offsets;
        }
    }
}
