#nullable enable

using System;
using System.Collections.Generic;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

/// <summary>
/// GNU <c>__attribute__((packed))</c> and <c>aligned(N)</c>, and C11 <c>_Alignas</c> on a member.
/// Where they change a layout (a struct, union or enum definition, a member) the layout model
/// gets them (<see cref="GnuLayout"/>, <see cref="StructField"/>). Where gcc ignores them, or
/// dotcc does not do what was asked, a warning says so. <c>aligned</c> on an object, a function
/// or a parameter is checked and then ignored, as <c>_Alignas</c> is.
/// </summary>
internal sealed partial class IrBuilder
{
    /// <summary>What <c>aligned</c> without an argument asks for: the target's largest
    /// alignment (<c>__BIGGEST_ALIGNMENT__</c>), 16 on x86-64.</summary>
    private const int BiggestAlignment = 16;

    /// <summary>Each attribute run's <c>packed</c> / <c>aligned</c>, read once, so its
    /// argument is diagnosed once however often the declaration is resolved.</summary>
    private readonly Dictionary<Item, GnuLayout> _layoutRuns = new(ReferenceEqualityComparer.Instance);

    /// <summary>The alignment each <c>_Alignas</c> Type item gave (recorded as its type resolves).</summary>
    private readonly Dictionary<Item, int> _alignasValues = new(ReferenceEqualityComparer.Instance);

    /// <summary>The warnings already given, by the syntax they are about (by reference: two Items
    /// of one grammar symbol compare equal).</summary>
    private readonly Dictionary<Item, HashSet<string>> _layoutWarned = new(ReferenceEqualityComparer.Instance);

    /// <summary>The names of the enums <c>packed</c> made small, whose enumerators are still
    /// <c>int</c> to <c>sizeof</c>, as in gcc.</summary>
    private readonly HashSet<string> _packedEnums = new(StringComparer.Ordinal);

    private static GnuLayout Merge(GnuLayout a, GnuLayout b) => new(a.Packed || b.Packed, Math.Max(a.Align, b.Align));

    /// <summary>What the <c>[[gnu::aligned]]</c> specifiers around the declaration being built ask
    /// for. A tag-only declaration and a typedef report it; on an object or a function it does
    /// nothing, as <c>__attribute__((aligned))</c> does there.</summary>
    private GnuLayout _pendingLayout;

    /// <summary>The layout a <c>[[...]]</c> specifier before a declaration or a statement leaves
    /// pending. Its <c>gnu::packed</c> does nothing there, as gcc says.</summary>
    private GnuLayout SpecifierListLayout(Item list, Item at)
    {
        var layout = LayoutOfRun(list, gnuSyntax: false);
        WarnPackedIgnored(layout, at);
        return layout with { Packed = false };
    }

    /// <summary>The <c>packed</c> and <c>aligned</c> of one run of attribute specifiers, or of a
    /// <c>[[...]]</c> list (<paramref name="gnuSyntax"/> false: only its <c>gnu::</c> ones). An
    /// <c>aligned</c> argument that is no integer constant, or no positive power of 2, is an
    /// error in gcc's words.</summary>
    private GnuLayout LayoutOfRun(Item run, bool gnuSyntax = true)
    {
        if (_layoutRuns.TryGetValue(run, out var known)) { return known; }
        var packed = false;
        var align = 0;
        ForEachAttr(run, gnuSyntax, (name, gnu, a, _) =>
        {
            if (!gnu || a is null) { return; }
            switch (name)
            {
                case "packed": packed = true; break;
                case "aligned": align = Math.Max(align, AlignedArgument(a)); break;
            }
        });
        return _layoutRuns[run] = new GnuLayout(packed, align);
    }

    /// <summary>The alignment one <c>aligned</c> asks for; 0 after an error.</summary>
    private int AlignedArgument(C.Attr a)
    {
        if (AttrArgOf(a) is not { } arg) { return BiggestAlignment; }
        string problem;
        if (ConstEval(BuildExpr(arg)) is not { } n) { problem = "requested alignment is not an integer constant"; }
        else if (n <= 0 || (n & (n - 1)) != 0) { problem = "requested alignment is not a positive power of 2"; }
        else if (n > 1 << 28) { problem = "requested alignment is too large"; }
        else { return (int)n; }
        Diagnostics.Add(new Diagnostic(Severity.Error, problem, SrcPos.From(arg), _file));
        return 0;
    }

    private GnuLayout LayoutOfRuns(IEnumerable<Item?>? runs)
    {
        var acc = default(GnuLayout);
        if (runs is null) { return acc; }
        foreach (var run in runs)
        {
            if (run is not null) { acc = Merge(acc, LayoutOfRun(run)); }
        }
        return acc;
    }

    /// <summary>Record the <c>_Alignas</c> values of a Type whose type is not resolved as a whole:
    /// the specifiers of an anonymous struct or union member.</summary>
    private void ResolveAlignas(Item typeItem)
    {
        var it = typeItem;
        while (true)
        {
            switch (it.Content)
            {
                case C.TypeDeclSpec t: it = t.Arg1; break;
                case C.TypeDeclSpecPost t: it = t.Arg0; break;
                case C.TypeConstPre t: it = t.Arg1; break;
                case C.TypeConstPost t: it = t.Arg0; break;
                case C.TypeVolatile t: it = t.Arg1; break;
                case C.TypeVolatilePost t: it = t.Arg0; break;
                case C.TypeAlignasType t:
                    Gate(2011, "_Alignas", it);
                    _alignasValues[it] = AlignOfConst(TypeNameType(t.Arg2, TypeNameSite.SpecifierQualifierList));
                    it = t.Arg4;
                    break;
                case C.TypeAlignasExpr t:
                    Gate(2011, "_Alignas", it);
                    var value = ConstEval(BuildExpr(t.Arg2));
                    if (value is long n and > 0 && (n & (n - 1)) == 0) { _alignasValues[it] = (int)Math.Min(n, 1 << 28); }
                    else if (value != 0) // `_Alignas(0)` has no effect (C11 6.7.5p6)
                    {
                        Diagnostics.Add(new Diagnostic(Severity.Error,
                            "requested alignment is not a positive power of 2", SrcPos.From(it), _file));
                    }
                    it = t.Arg4;
                    break;
                default: return;
            }
        }
    }

    /// <summary>The <c>packed</c> / <c>aligned</c> / <c>_Alignas</c> among a Type's declaration
    /// specifiers, the ones outside any tag definition's braces. Without <paramref name="gnu"/>,
    /// the <c>_Alignas</c> ones alone.</summary>
    private GnuLayout SpecifierLayout(Item typeItem, bool gnu = true)
    {
        var acc = default(GnuLayout);
        var it = typeItem;
        while (true)
        {
            switch (it.Content)
            {
                case C.TypeDeclSpec t:
                    if (gnu && t.Arg0.Content is C.SpecGnuAttr pre) { acc = Merge(acc, LayoutOfRun(pre.Arg0)); }
                    it = t.Arg1;
                    break;
                case C.TypeDeclSpecPost t:
                    if (gnu && t.Arg1.Content is C.SpecGnuAttr post) { acc = Merge(acc, LayoutOfRun(post.Arg0)); }
                    it = t.Arg0;
                    break;
                case C.TypeConstPost t: it = t.Arg0; break;
                case C.TypeVolatilePost t: it = t.Arg0; break;
                case C.TypeConstPre t: it = t.Arg1; break;
                case C.TypeVolatile t: it = t.Arg1; break;
                case C.TypeAtomic t: it = t.Arg1; break;
                case C.TypeAlignasType t:
                    acc = Merge(acc, new GnuLayout(false, _alignasValues.GetValueOrDefault(it)));
                    it = t.Arg4;
                    break;
                case C.TypeAlignasExpr t:
                    acc = Merge(acc, new GnuLayout(false, _alignasValues.GetValueOrDefault(it)));
                    it = t.Arg4;
                    break;
                default: return acc;
            }
        }
    }

    /// <summary>The <c>packed</c> / <c>aligned</c> among the qualifiers after a declarator's
    /// <c>*</c>s.</summary>
    private GnuLayout PointerLayout(Item? declarator)
    {
        var acc = default(GnuLayout);
        void Quals(Item? quals)
        {
            switch (quals?.Content)
            {
                case C.GnuAttr: acc = Merge(acc, LayoutOfRun(quals)); break;
                case C.TypeQualListCons q: Quals(q.Arg0); Quals(q.Arg1); break;
            }
        }
        void Stars(Item? pointer)
        {
            switch (pointer?.Content)
            {
                case C.Pointer p: Quals(p.Arg1); break;
                case C.PointerCons p: Stars(p.Arg0); Quals(p.Arg2); break;
            }
        }
        var it = declarator;
        while (it is not null)
        {
            switch (it.Content)
            {
                case C.Declarator d: Stars(d.Arg0); it = d.Arg1; break;
                case C.AbstractPointer a: Stars(a.Arg0); it = null; break;
                case C.AbstractDeclarator a: Stars(a.Arg0); it = a.Arg1; break;
                case C.DeclaratorParen p: it = p.Arg2; break;
                case C.DeclaratorArray a: it = a.Arg0; break;
                case C.DeclaratorFunction f: it = f.Arg0; break;
                default: it = null; break;
            }
        }
        return acc;
    }

    /// <summary>The <c>packed</c> / <c>aligned</c> of a struct, union or enum definition: the
    /// runs after its keyword and after its <c>}</c>.</summary>
    private GnuLayout TagLayout(Item typeItem) => typeItem.Content switch
    {
        C.TypeStructDef t => LayoutOfRuns([t.Arg1, t.Arg6]),
        C.TypeUnionDef t => LayoutOfRuns([t.Arg1, t.Arg6]),
        C.EnumSpecifier t => LayoutOfRuns([t.Arg1, t.Arg7]),
        _ => default,
    };

    private void WarnLayout(Item at, string message)
    {
        if (!_layoutWarned.TryGetValue(at, out var given)) { _layoutWarned[at] = given = new(StringComparer.Ordinal); }
        if (given.Add(message))
        {
            Diagnostics.Add(new Diagnostic(Severity.Warning, message, SrcPos.From(at), _file));
        }
    }

    /// <summary>gcc's warning for a <c>packed</c> where it does nothing.</summary>
    private void WarnPackedIgnored(GnuLayout layout, Item at)
    {
        if (layout.Packed) { WarnLayout(at, "'packed' attribute ignored"); }
    }

    /// <summary>The attributes of a <c>struct S</c> / <c>union U</c> / <c>enum E</c> that names a
    /// tag without defining it: they change nothing.</summary>
    private void CheckTagReference(Item? run, Item at)
    {
        if (run is null) { return; }
        var layout = LayoutOfRun(run);
        WarnPackedIgnored(layout, at);
        if (layout.Align > 0) { WarnLayout(at, "'aligned' attribute ignored"); }
    }

    /// <summary>Record the <c>packed</c> / <c>aligned</c> of an aggregate being registered, for
    /// the layout model (<see cref="IrModule.StructGnu"/>).</summary>
    private void RecordGnuLayout(string name, GnuLayout layout)
    {
        if (!layout.IsDefault) { Module.StructGnu[name] = layout; }
    }

    /// <summary>Record the layout attributes of an aggregate being registered. One that holds a
    /// type the model cannot size (<see cref="IrModule.UnsizedTypeIn"/>) keeps its ordinary
    /// layout: its members' <c>packed</c> / <c>aligned</c> are dropped too, with a warning.</summary>
    private void ApplyGnuLayout(string name, List<StructField> fields, bool isUnion, GnuLayout layout, Item at)
    {
        if (Module.UnsizedTypeIn(fields) is not { } unsized)
        {
            RecordGnuLayout(name, layout);
            WarnPackedBitFields(name, isUnion, at);
            return;
        }
        if (layout.IsDefault && !fields.Exists(f => f.Packed || f.Align > 0 || Module.HoldsGnuLayout(f.Type))) { return; }
        for (var i = 0; i < fields.Count; i++) { fields[i] = fields[i] with { Packed = false, Align = 0 }; }
        WarnLayout(at,
            $"'packed' / 'aligned' ignored in {Describe(name, isUnion)}: dotcc does not know the size of '{SpelledType(new CType.Named(unsized))}', "
            + "so it cannot place the members after it");
    }

    /// <summary>The aggregate <paramref name="name"/> as a warning says it: its kind, and its tag if it has one.</summary>
    private string Describe(string name, bool isUnion) =>
        $"{(isUnion ? "union" : "struct")}{(IsUntagged(name) ? "" : $" '{_types.CName(name)}'")}";

    /// <summary>Warn of a registered aggregate whose packed bit-fields gcc places elsewhere.</summary>
    private void WarnPackedBitFields(string name, bool isUnion, Item at)
    {
        if (Module.GccSizeIfBitFieldsDiffer(name) is not { } gccSize) { return; }
        var size = Module.SizeOfConst(new CType.Named(name)) ?? 0;
        var what = $"{(isUnion ? "union" : "struct")}{(IsUntagged(name) ? "" : " " + _types.CName(name))}";
        WarnLayout(at,
            $"packed bit-fields in '{what}' are not laid out as gcc does: dotcc keeps each in a storage unit of its type, "
            + $"so the size is {size} where gcc's is {gccSize}");
    }
}
