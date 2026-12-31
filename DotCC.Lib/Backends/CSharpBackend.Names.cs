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
        return OwnName(s);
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
}
