#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using DotCC.Ir;

namespace DotCC.Backends;

/// <summary>
/// A zig <c>packed struct</c> (GH #484): the C# struct is explicit, with the backing integer at offset 0, which gives it
/// zig's size, alignment and bits. A field that starts on a byte and fills its C# type is a field there, so it has an
/// address. Any other one is a property that shifts and masks the backing integer.
/// </summary>
internal sealed partial class CSharpBackend
{
    /// <summary>The private field that holds a packed struct's bits.</summary>
    private const string PackedBits = "__bits";

    /// <summary>Render the zig packed struct <paramref name="t"/>.</summary>
    private string PackedStructText(StructTypeDef t)
    {
        var module = _module ?? throw new IrUnsupportedException($"the packed struct '{t.Name}' has no layout model");
        var tn = CSharpTarget.TypeName(t.Name);
        var places = module.FieldPlaces(t.Name) ?? [];
        var size = (int)(module.SizeOfConst(new CType.Named(t.Name)) ?? 0);
        var total = module.PackedBitSize(t.Name) ?? 0;
        // No integer holds more than 128 bits: such a struct keeps the fields it can, and a UInt128 gives it its alignment.
        var wide = total > 128;
        var backing = total > 0 && !wide ? Cs(CType.IntegerOf(size * 8, signed: false)) : null;
        var sb = new StringBuilder();
        sb.Append("[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit")
          .Append(wide ? $", Size = {size}" : "").Append(")]\nstruct ").Append(tn).Append("\n{\n");
        const string AtStart = "    [System.Runtime.InteropServices.FieldOffset(0)]\n";
        if (backing is not null) { sb.Append(AtStart).Append("    private ").Append(backing).Append(' ').Append(PackedBits).Append(";\n"); }
        if (wide) { sb.Append(AtStart).Append("    public System.UInt128 __align;\n"); }
        for (var i = 0; i < places.Count; i++)
        {
            var place = places[i];
            var f = place.Field;
            if (IsZeroSize(f.Type))
            {
                AppendZeroSizeField(sb, t.Name, f);
                continue;
            }
            if (wide) { CheckWideField(t.Name, places, i, size); }
            var type = Cs(f.Type);
            var id = DotCC.EmitHelpers.Id(f.Name);
            if (!f.IsBitField)
            {
                sb.Append("    [System.Runtime.InteropServices.FieldOffset(").Append(place.Offset).Append(")]\n    public ")
                  .Append(UnsafeFor(f.Type)).Append(type).Append(' ').Append(id).Append(";\n");
                continue;
            }
            sb.Append(PackedProperty(f, type, id, place.Offset * 8 + place.BitOffset, backing ?? "", total));
        }
        // zig compares a packed struct as its backing integer (std.meta.eql's `.@"packed" => a == b`). One too wide for an
        // integer compares the bytes of its storage.
        var bytes = $"System.Runtime.InteropServices.MemoryMarshal.AsBytes(new System.ReadOnlySpan<{tn}>(in {{0}}))";
        var equal = backing is not null ? $"a.{PackedBits} == b.{PackedBits}"
            : total == 0 ? "true"
            : "System.MemoryExtensions.SequenceEqual(" + string.Format(CultureInfo.InvariantCulture, bytes, "a") + ", "
                + string.Format(CultureInfo.InvariantCulture, bytes, "b") + ")";
        sb.Append("    public static bool operator ==(").Append(tn).Append(" a, ").Append(tn).Append(" b) => ").Append(equal).Append(";\n");
        sb.Append("    public static bool operator !=(").Append(tn).Append(" a, ").Append(tn).Append(" b) => !(a == b);\n");
        sb.Append("    public override bool Equals(object o) => o is ").Append(tn).Append(" other && this == other;\n");
        sb.Append("    public override int GetHashCode() => 0;\n");
        sb.Append("}\n\n");
        return sb.ToString();
    }

    /// <summary>Refuse a field of a packed struct past 128 bits that no C# field can be: there is no backing integer for a
    /// property to read, so it has to start on a byte, and its C# type must not reach into the bits of the next.</summary>
    private void CheckWideField(string owner, IReadOnlyList<IrModule.FieldPlace> places, int index, int size)
    {
        var place = places[index];
        var start = place.Offset * 8 + place.BitOffset;
        var next = places.Skip(index + 1).FirstOrDefault(p => !IsZeroSize(p.Field.Type));
        var limit = next.Field.Type is null ? size * 8 : next.Offset * 8 + next.BitOffset;
        if (start % 8 != 0 || start + ClrLayout(place.Field.Type).Size * 8 > limit)
        {
            throw new IrUnsupportedException(
                $"zig: the field '{place.Field.Name}' of packed struct '{owner}', which is past 128 bits, is not supported: it "
                + "must start on a byte and fill its type, or be followed by enough bits that it does not overlap the next field");
        }
    }

    /// <summary>The property of a packed field that is no C# field: <paramref name="f"/>, whose
    /// <see cref="StructField.BitWidth"/> bits start at bit <paramref name="at"/> of the backing integer of type
    /// <paramref name="backing"/>. The bits are shifted and masked as a <c>ulong</c>, or as a <c>UInt128</c> where the
    /// backing integer is wider than 64 bits.</summary>
    private string PackedProperty(StructField f, string type, string id, int at, string backing, int total)
    {
        var inv = CultureInfo.InvariantCulture;
        var width = f.BitWidth ?? 0;
        var wide = total > 64;
        var word = wide ? "System.UInt128" : "ulong";
        var mask = wide
            ? $"(System.UInt128.MaxValue >> {128 - width})"
            : (width >= 64 ? ulong.MaxValue : (1UL << width) - 1).ToString(inv) + "UL";
        var low = $"(((({word}){PackedBits}) >> {at}) & {mask})";
        // The setter's last statement: the field's bits of the backing integer replaced by those of `bits`.
        string Store(string bits) =>
            $"{PackedBits} = ({backing})(((({word}){PackedBits}) & ~((({word}){mask}) << {at})) | (((({word})({bits})) & {mask}) << {at}));";
        var scalar = f.Type.Unqualified is CType.Enum e ? e.Underlying.Unqualified : f.Type.Unqualified;
        string get, set;
        var reinterpret = false;
        switch (scalar)
        {
            case CType.Prim { Name: "_Bool" }:
                // `_Bool` is CBool, which converts from and to int; a C# bool does neither.
                get = type == "bool" ? $"{low} != 0" : $"({type})({low} != 0 ? 1 : 0)";
                set = Store(type == "bool" ? "value ? 1 : 0" : "(int)value");
                break;
            case CType.Prim { Integer: true } integer:
            {
                var carrier = Cs(integer);
                // A signed field sign-extends from its top bit, which an arithmetic shift does.
                var extended = !integer.Signed ? low
                    : wide ? $"((System.Int128)({low} << {128 - width}) >> {128 - width})"
                    : $"((long)({low} << {64 - width}) >> {64 - width})";
                get = f.Type.Unqualified is CType.Enum ? $"({type})({carrier}){extended}" : $"({type}){extended}";
                set = Store(f.Type.Unqualified is CType.Enum ? $"({carrier})value" : "value");
                break;
            }
            case CType.Prim { Integer: false, Bits: 32 }:
                get = $"System.BitConverter.UInt32BitsToSingle((uint){low})";
                set = Store("System.BitConverter.SingleToUInt32Bits(value)");
                break;
            case CType.Prim { Integer: false }:
                get = $"System.BitConverter.UInt64BitsToDouble((ulong){low})";
                set = Store("System.BitConverter.DoubleToUInt64Bits(value)");
                break;
            case CType.Pointer or CType.Func:
                get = $"({type})(ulong){low}";
                set = Store("(ulong)value");
                break;
            default:
                // A nested packed struct or union: its bytes are the low ones of the word (the target is little-endian).
                reinterpret = true;
                get = $"{{ {word} __w = {low}; return *({type}*)&__w; }}";
                set = $"{word} __w = 0; var __v = value; *({type}*)&__w = __v; {Store("__w")}";
                break;
        }
        var unsafeness = reinterpret ? "unsafe " : UnsafeFor(f.Type);
        var getter = reinterpret ? $"get {get}" : $"get => {get};";
        return $"    public {unsafeness}{type} {id} {{ {getter} set {{ {set} }} }}\n";
    }

    // ---- a property has no address, and C# will not store into what it gives ----

    /// <summary>Whether <paramref name="m"/> names a field of a packed struct that is a property.</summary>
    private bool IsPackedProperty(Member m) => IrModule.MemberOwner(m) is { } owner && IsPackedProperty(owner, m.Field);

    /// <summary>Whether the field <paramref name="name"/> of <paramref name="owner"/> is a property of a packed struct.</summary>
    private bool IsPackedProperty(CType owner, string name) =>
        owner.Unqualified is CType.Named named && _module is { } module && module.IsPackedStruct(named.Name)
        && module.FieldPlaceOf(named.Name, name) is { Field.IsBitField: true };

    /// <summary>The outermost packed property that <paramref name="lvalue"/> is, or lies inside of by value, with the names
    /// of the fields that lead from it to the lvalue (none when the lvalue is the property). Null when no property is on the
    /// way: a chain ends where it goes through a pointer, whose object has an address.</summary>
    private (Member Property, List<string> Path)? PropertyIn(CExpr lvalue)
    {
        (Member, List<string>)? found = null;
        var path = new List<string>();
        for (var at = Unparen(lvalue); at is Member m; at = Unparen(m.Base))
        {
            if (IsPackedProperty(m)) { found = (m, new List<string>(path)); }
            if (m.Arrow) { break; }
            path.Insert(0, m.Field);
        }
        return found;
    }

    /// <summary><see cref="PropertyIn"/> for the target of a store, which the property's own setter takes: only a store to
    /// something inside the value it gives needs another way.</summary>
    private (Member Property, List<string> Path)? StoreThroughProperty(CExpr target) =>
        PropertyIn(target) is { Path.Count: > 0 } through ? through : null;

    /// <summary><c>v.n.y = e</c> with <c>n</c> a property: C# gives a copy of <c>n</c>, so a copy with <c>y</c> changed is
    /// stored back (<c>v.n = v.n with { y = e }</c>). A compound assignment is written out first.</summary>
    private (string, int) RenderThroughProperty(Assign a, (Member Property, List<string> Path) through)
    {
        // The value goes ahead of the statement below, so what leads to the struct goes ahead of it.
        var property = through.Property;
        var owner = property.Arrow ? property.Base : new Unary(UnOp.AddrOf, property.Base) { Type = new CType.Pointer(property.Base.Type) };
        if (_canHoist && !IsPure(a.Value) && !IsPure(owner))
        {
            var pointer = $"__pk{_lvCounter++}";
            _pending.Add($"var {pointer} = {Expr(owner)}");
            CExpr Held(CExpr place) => ReferenceEquals(place, property) ? property with { Arrow = true, Base = new NameRef(pointer) { Type = owner.Type } }
                : place is Paren p ? p with { Inner = Held(p.Inner) } : place is Member m ? m with { Base = Held(m.Base) } : place;
            return RenderNode(a with { Target = Held(a.Target) });
        }
        if (a.CompoundOp is { } op) { return RenderNode(WrittenOut(a, op)); }
        var value = Coerced(a.Value, a.Target.Type);
        // What the value's own effects store into the same struct must be in the copy.
        if (_canHoist && !IsPure(a.Value))
        {
            var held = $"__pk{_lvCounter++}";
            _pending.Add($"var {held} = {value}");
            value = held;
        }
        var (first, again) = EvaluatedOnce(through.Property);
        string With(string read, int i) =>
            $"{read} with {{ {DotCC.EmitHelpers.Id(through.Path[i])} = "
            + (i + 1 < through.Path.Count ? With($"{read}.{DotCC.EmitHelpers.Id(through.Path[i])}", i + 1) : value) + " }";
        return ($"{Sub(first, PUnary)} = {With(Sub(again, PPostfix), 0)}", PAssign);
    }

    /// <summary>The refusal of the address of <paramref name="operand"/>, which is <paramref name="property"/> or lies
    /// inside its value.</summary>
    private IrUnsupportedException NoAddress(CExpr operand, Member property)
    {
        var field = operand is Member m ? m.Field : property.Field;
        var owner = IrModule.MemberOwner(property)?.Name;
        return new IrUnsupportedException(
            $"zig: the address of field '{field}' is not supported: the field '{property.Field}' of packed struct '{owner}' "
            + "does not start on a byte and fill a type of its own, so it has no address here (also taken by a method with a "
            + "`*Self` parameter called on it). See GH #561.");
    }
}
