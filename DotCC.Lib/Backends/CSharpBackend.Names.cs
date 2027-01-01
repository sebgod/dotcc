#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using DotCC.Ir;

namespace DotCC.Backends;

/// <summary>How the emitted C# names a program's objects, functions and types. C has several name spaces (C11 6.2.3) and C# one,
/// in which what is declared closest is found: a local, then a member of the program's classes, then a type.</summary>
internal sealed partial class CSharpBackend
{
    /// <summary>The spelling of a reference to an object.</summary>
    private string GlobalName(Symbol s)
    {
        if (s.IsGlobal && _module is { } unit && unit.ConstStatics.Contains(s)) { _namedConstStatics.Add(s); }
        return s.DefinedType is { } defined && !NintStorage(s) ? ObjectOfOtherFile(s, OwnName(s), defined) : OwnName(s);
    }

    /// <summary>The spelling of a function or an object by its own name. What dotcc itself uses of the C library
    /// (<see cref="Symbol.IsCompilersOwn"/>) is said to be the runtime's, since by the bare name C# finds the program's
    /// first.</summary>
    private static string OwnName(Symbol s) => s.IsCompilersOwn ? "Libc." + s.TargetName : s.TargetName;

    /// <summary>The constant statics (<see cref="IrModule.ConstStatics"/>) the emitted text names so far.</summary>
    private readonly HashSet<Symbol> _namedConstStatics = new(ReferenceEqualityComparer.Instance);

    /// <summary>The names of the program's functions, objects, parameters and locals, one name space in C; null in an object,
    /// which knows only its own.</summary>
    private HashSet<string>? _otherNames;

    /// <summary><see cref="_otherNames"/> of a module. C# takes <c>@record</c> and <c>record</c> for one name.</summary>
    private static HashSet<string>? OtherNames(IrModule unit) => unit.IsObject ? null
        : unit.Functions.Select(f => f.Sym.TargetName).Concat(unit.Globals.Select(g => g.Sym.TargetName)).Concat(unit.BlockNames)
            .Select(name => name.TrimStart('@')).ToHashSet(StringComparer.Ordinal);

    /// <summary>The spelling of one of the program's types where its name begins an expression, as in <c>color.GREEN</c> and
    /// <c>s.__dotcc_init(...)</c>. A variable or a function can have the name of a tag, and C# finds that one first, so where
    /// there is one the type is written as <c>global::color</c> (GH #653).</summary>
    private string TypeInExpression(CType type)
    {
        var name = Cs(type.Unqualified);
        return _otherNames?.Contains(name.TrimStart('@')) == false ? name : "global::" + name;
    }

    /// <summary>The spelling of the field <paramref name="field"/> of the struct or union <paramref name="tag"/>. C has
    /// <c>struct list { struct list *list; }</c>, while in C# no member can have the name of its type (CS0542), so that field
    /// gets another one (GH #652). The type keeps its name, and no other declaration has a say: every object that has the type
    /// spells its fields the same.</summary>
    private static string FieldName(string? tag, string field) =>
        field == tag ? DotCC.EmitHelpers.Renamed(field) : DotCC.EmitHelpers.Id(field);

    /// <summary>The spelling of the field <paramref name="field"/> of a <paramref name="owner"/>.</summary>
    private static string FieldName(CType owner, string field) => FieldName((owner.Unqualified as CType.Named)?.Name, field);

    /// <summary>The spelling of the field that <paramref name="m"/> is an access of. A plain bit-field of a volatile object
    /// goes by its volatile accessor.</summary>
    private string FieldName(Member m) =>
        m.Type.IsVolatile && _module?.FieldOf(m) is { IsBitField: true, Type.IsVolatile: false }
            ? VolatileAccessorName(m.Field)
            : FieldName(IrModule.MemberOwner(m)?.Name, m.Field);

    /// <summary>The spelling of a way into a <paramref name="owner"/>, as <c>a.b</c>: each of <paramref name="fields"/> is one of
    /// what the last one holds.</summary>
    private string FieldPath(CType owner, IEnumerable<string> fields)
    {
        var path = new List<string>();
        CType? at = owner;
        foreach (var field in fields)
        {
            path.Add(at is null ? DotCC.EmitHelpers.Id(field) : FieldName(at, field));
            at = at is null ? null : _module?.StructFieldType(at, field);
        }
        return string.Join(".", path);
    }
}
