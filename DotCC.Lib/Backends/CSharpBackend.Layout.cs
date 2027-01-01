#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using DotCC.Ir;

namespace DotCC.Backends;

/// <summary>
/// How the C# struct of an aggregate with GNU <c>packed</c> / <c>aligned</c> in it gets the
/// layout model's offsets and size: <c>Sequential</c> with a <c>Pack</c> and a <c>Size</c>
/// where that places every field right, else <c>Explicit</c> with each field's offset.
/// </summary>
internal sealed partial class CSharpBackend
{
    /// <summary>The emitted layout of one such aggregate.</summary>
    /// <param name="Explicit">Whether each field carries its offset.</param>
    /// <param name="Pack">The <c>Pack</c> to write (0: none).</param>
    /// <param name="Size">The <c>Size</c> to write, the model's.</param>
    /// <param name="ClrAlign">The alignment .NET gives the emitted struct, which decides where a
    /// sequential struct holding it places it.</param>
    private sealed record StructPlan(bool Explicit, int Pack, int Size, int ClrAlign);

    private readonly Dictionary<string, StructPlan?> _layoutPlans = new(StringComparer.Ordinal);
    private Dictionary<string, StructTypeDef>? _typesByName;

    /// <summary>The largest <c>Pack</c> .NET takes.</summary>
    private const int MaxPack = 128;

    /// <summary>The plan for <paramref name="name"/>, or null when nothing in it (or in an
    /// aggregate it holds by value) carries <c>packed</c> or <c>aligned</c>, and the ordinary
    /// rendering gives the right layout.</summary>
    private StructPlan? GnuPlan(string name)
    {
        if (_layoutPlans.TryGetValue(name, out var known)) { return known; }
        _layoutPlans[name] = null; // no aggregate holds itself by value; this only ends a broken one
        if (_module is not { } module) { return null; }
        _typesByName ??= module.Types.GroupBy(t => t.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        if (!_typesByName.TryGetValue(name, out var def)) { return null; }

        var gnu = module.StructGnu.GetValueOrDefault(name);
        var involved = !gnu.IsDefault || def.Fields.Any(f =>
            f.Packed || f.Align > 0 || Element(f.Type) is CType.Named held && GnuPlan(held.Name) is not null);
        var named = new CType.Named(name);
        // Offsets past a type only C# sizes (`va_list`) would overlap it.
        if (!involved || module.UnsizedTypeIn(def.Fields) is not null
            || module.FieldPlaces(name) is not { } places || module.SizeOfConst(named) is not long size) { return null; }

        var pack = def.Pack > 0 ? def.Pack : gnu.Packed ? 1 : 0;
        var sequential = !def.IsUnion;
        long off = 0;
        int clrAlign = 1, natural = 1;
        foreach (var (_, offset, bytes, fieldAlign) in EmittedFields(places))
        {
            natural = Math.Max(natural, fieldAlign);
            var align = pack > 0 ? Math.Min(fieldAlign, pack) : fieldAlign;
            clrAlign = Math.Max(clrAlign, align);
            off = (off + align - 1) / align * align;
            if (off != offset) { sequential = false; }
            off += bytes;
        }

        var plan = sequential && off <= size
            ? new StructPlan(false, pack, (int)size, clrAlign)
            : ExplicitPlan(module.AlignOfConst(named), (int)size, natural);
        return _layoutPlans[name] = plan;
    }

    private static StructPlan ExplicitPlan(int align, int size, int natural)
    {
        var pack = Math.Min(align, MaxPack);
        return new StructPlan(true, pack, size, Math.Min(pack, natural));
    }

    private static CType Element(CType t) => t.Unqualified is CType.Array a ? a.FlatElement.Unqualified : t.Unqualified;

    /// <summary>The fields the C# struct declares for <paramref name="places"/>, in order: one for
    /// each bit-field unit, none for a field without storage. Each has the model's offset, and the
    /// size and alignment .NET gives it.</summary>
    private IEnumerable<(StructField Field, int Offset, int Size, int Align)> EmittedFields(IReadOnlyList<IrModule.FieldPlace> places)
    {
        foreach (var p in places)
        {
            if (p.Field.IsBitField)
            {
                if (p.Field.BitWidth > 0 && p.BitOffset == 0) { yield return (p.Field, p.Offset, p.UnitBytes, p.UnitBytes); }
            }
            else if (!IsZeroSize(p.Field.Type))
            {
                var (size, align) = ClrLayout(p.Field.Type);
                yield return (p.Field, p.Offset, size, align);
            }
        }
    }

    /// <summary>The (size, alignment) .NET gives each aggregate without a plan.</summary>
    private readonly Dictionary<string, (int Size, int Align)> _clrLayouts = new(StringComparer.Ordinal);

    /// <summary>The (size, alignment) .NET gives a field of type <paramref name="type"/>. It has only
    /// the emitted fields to go by, so an aggregate that leaves out a zero-length or flexible array
    /// is aligned to less than the model says: <c>struct { int len; long data[]; }</c> is one
    /// <c>int</c>. A fixed buffer and an inline array are aligned as their element is.</summary>
    private (int Size, int Align) ClrLayout(CType type)
    {
        if (type.Unqualified is CType.Array array)
        {
            var element = ClrLayout(array.FlatElement);
            return (element.Size * FlatCount(array), element.Align);
        }
        (int Size, int Align) model = ((int)(_module?.SizeOfConst(type) ?? 0), _module?.AlignOfConst(type) ?? 1);
        if (type.Unqualified is not CType.Named { Name: var name }) { return model; }
        if (GnuPlan(name) is { } plan) { return (plan.Size, plan.ClrAlign); }
        if (_clrLayouts.TryGetValue(name, out var known)) { return known; }
        _clrLayouts[name] = model; // for a type with no definition here, which the model alone sizes
        // .NET gives a packed struct's explicit layout the size and alignment of its backing integer, the model's.
        if (_module?.IsPackedStruct(name) is true) { return _clrLayouts[name] = model; }
        if (_typesByName?.GetValueOrDefault(name) is not { } def || _module?.FieldPlaces(name) is not { } places) { return model; }

        var pack = def.Pack > 0 ? def.Pack : MaxPack;
        int end = 0, align = 1;
        foreach (var field in EmittedFields(places))
        {
            var fieldAlign = Math.Min(field.Align, pack);
            align = Math.Max(align, fieldAlign);
            end = def.IsUnion ? Math.Max(end, field.Size) : AlignUp(end, fieldAlign) + field.Size;
        }
        // StructText writes the model's size on these two; .NET sizes the others by their fields.
        var size = def.Pack > 0 || SizedPastItsFields(def) ? model.Size : AlignUp(end, align);
        return _clrLayouts[name] = (size, align);
    }

    /// <summary>The <c>[StructLayout]</c> line of a planned aggregate.</summary>
    private static string PlanAttribute(StructPlan plan) =>
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind."
        + (plan.Explicit ? "Explicit" : "Sequential")
        + (plan.Pack > 0 ? $", Pack = {plan.Pack}" : "")
        + (plan.Size > 0 ? $", Size = {plan.Size}" : "")
        + ")]\n";
}
