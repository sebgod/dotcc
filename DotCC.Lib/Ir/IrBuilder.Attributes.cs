#nullable enable

using System;
using System.Collections.Generic;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

/// <summary>
/// The attributes dotcc acts on, from GNU's <c>__attribute__((...))</c> and C23's <c>[[...]]</c>
/// alike: one walk (<see cref="ForEachAttr"/>), one collector (<see cref="CollectAttrs"/>).
/// <c>packed</c> and <c>aligned</c> are the layout model's (IrBuilder.Layout.cs).
/// </summary>
internal sealed partial class IrBuilder
{
    /// <summary>What a set of attributes asks of what it is written on.</summary>
    /// <param name="NoReturn"><c>noreturn</c>.</param>
    /// <param name="Inline"><c>always_inline</c> (and the <c>inline</c> specifier).</param>
    /// <param name="Deprecated">The message of <c>deprecated</c>; empty with none, null without
    /// the attribute.</param>
    /// <param name="Nodiscard">The reason of <c>nodiscard</c> / <c>warn_unused_result</c>; empty
    /// with none, null without either.</param>
    /// <param name="WarnUnusedResult">Whether <paramref name="Nodiscard"/> was written as GNU's
    /// <c>warn_unused_result</c>, which gcc's warning names.</param>
    /// <param name="Constructor">The priority of <c>constructor</c>.</param>
    /// <param name="Unused"><c>unused</c> or <c>maybe_unused</c>.</param>
    /// <param name="Fallthrough"><c>fallthrough</c>.</param>
    private readonly record struct AttrFacts(
        bool NoReturn = false, bool Inline = false, string? Deprecated = null, string? Nodiscard = null,
        bool WarnUnusedResult = false, int? Constructor = null, bool Unused = false, bool Fallthrough = false)
    {
        /// <summary>Both sets; where each has a message or a priority, this one's stays.</summary>
        public AttrFacts Merge(AttrFacts other) => new(
            NoReturn || other.NoReturn, Inline || other.Inline, Deprecated ?? other.Deprecated,
            Nodiscard ?? other.Nodiscard, Nodiscard is null ? other.WarnUnusedResult : WarnUnusedResult,
            Constructor ?? other.Constructor, Unused || other.Unused, Fallthrough || other.Fallthrough);
    }

    /// <summary>The attributes that change what a program does and have no lowering here.</summary>
    private static readonly HashSet<string> _unloweredAttrs = new(StringComparer.Ordinal)
    {
        "alias", "cleanup", "destructor", "ifunc", "mode", "scalar_storage_order",
        "transparent_union", "vector_size", "weak", "weakref",
    };

    /// <summary>Visit each attribute in a list or a run of GNU specifiers, in source order, with
    /// its plain name and whether it is GNU's. Under GNU syntax (<paramref name="gnuSyntax"/>) a
    /// name may be wrapped in double underscores; in C23's <c>[[...]]</c> an unprefixed name is a
    /// standard one, <c>gnu::name</c> is GNU's, and another vendor's is skipped. Under
    /// <c>-std=c23</c> a bare <c>noreturn</c> arrives as the <c>_Noreturn</c> keyword.</summary>
    private static void ForEachAttr(Item? it, bool gnuSyntax, Action<string, bool, C.Attr?, Item> on)
    {
        switch (it?.Content)
        {
            case C.GnuAttrsCons c: ForEachAttr(c.Arg0, gnuSyntax, on); ForEachAttr(c.Arg1, gnuSyntax, on); break;
            case C.GnuAttr g: ForEachAttr(g.Arg3, true, on); break;
            case C.AttrListCons c: ForEachAttr(c.Arg0, gnuSyntax, on); ForEachAttr(c.Arg2, gnuSyntax, on); break;
            case C.AttrNoreturn: on("noreturn", gnuSyntax, null, it); break;
            case C.Attr a:
            {
                switch (a.Arg0.Content)
                {
                    case C.AttrStdName n:
                        on(gnuSyntax ? GnuAttrName(Tok(n.Arg0)) : Tok(n.Arg0), gnuSyntax, a, n.Arg0);
                        break;
                    case C.AttrNsName n when GnuAttrName(Tok(n.Arg0)) == "gnu":
                        // Under -std=c23 `gnu::noreturn` ends in the `_Noreturn` keyword.
                        var plain = GnuAttrName(Tok(n.Arg3));
                        on(plain == "_Noreturn" ? "noreturn" : plain, true, a, n.Arg3);
                        break;
                }
                break;
            }
        }
    }

    /// <summary>What the attributes in a list or a run of GNU specifiers ask for. The rest are
    /// accepted: the hints and the ones only a diagnostic reads (<c>noinline</c>, <c>format</c>,
    /// <c>nonnull</c>, <c>pure</c>, <c>section</c>, <c>visibility</c>, ...) do nothing, and the
    /// ones that would change the program are warned about where they are parsed
    /// (<see cref="ReportUnloweredAttributes"/>).</summary>
    private AttrFacts CollectAttrs(Item? list, bool gnuSyntax)
    {
        var facts = default(AttrFacts);
        ForEachAttr(list, gnuSyntax, (name, gnu, a, _) =>
        {
            var arg = a is null ? null : AttrArgOf(a);
            facts = facts.Merge(name switch
            {
                "noreturn" => new AttrFacts(NoReturn: true),
                "volatile" when gnu => new AttrFacts(NoReturn: true),   // its name in old GNU C
                "always_inline" when gnu => new AttrFacts(Inline: true),
                // A null argument (no clause, or `()`) gives the empty message.
                "deprecated" => new AttrFacts(Deprecated: TryStringLiteral(arg) ?? ""),
                "nodiscard" when !gnu => new AttrFacts(Nodiscard: TryStringLiteral(arg) ?? ""),
                "warn_unused_result" when gnu => new AttrFacts(Nodiscard: "", WarnUnusedResult: true),
                // The function runs before main; with no priority, after those that have one.
                "constructor" when gnu => new AttrFacts(Constructor: arg is null
                    ? IrModule.DefaultConstructorPriority
                    : (int)(ConstEval(BuildExpr(arg))
                        ?? throw new IrUnsupportedException("a constructor priority that is not an integer constant expression"))),
                "unused" when gnu => new AttrFacts(Unused: true),
                "maybe_unused" when !gnu => new AttrFacts(Unused: true),
                "fallthrough" => new AttrFacts(Fallthrough: true),
                _ => default,
            });
        });
        return facts;
    }

    /// <summary>gcc's warning for each use of an attribute that changes what a program does and
    /// that dotcc does not lower. <paramref name="specifiers"/> are the unit's attribute
    /// specifiers as the parser built them, so every position is covered, also those the binder
    /// has nothing to do with.</summary>
    internal void ReportUnloweredAttributes(IEnumerable<object> specifiers)
    {
        foreach (var node in specifiers)
        {
            var (list, gnuSyntax) = node switch
            {
                C.GnuAttr g => (g.Arg3, true),
                C.AttrFn f => (f.Arg1, false),
                C.AttrStmt s => (s.Arg1, false),
                _ => (null, false),
            };
            ForEachAttr(list, gnuSyntax, (name, gnu, _, at) =>
            {
                if (gnu && _unloweredAttrs.Contains(name))
                {
                    Diagnostics.Add(new Diagnostic(Severity.Warning, $"'{name}' attribute directive ignored", SrcPos.From(at), _file));
                }
            });
        }
    }

    /// <summary>A GNU attribute's name without the double underscores it may be
    /// wrapped in (<c>__noreturn__</c> is <c>noreturn</c>).</summary>
    private static string GnuAttrName(string name) =>
        name.Length > 4 && name.StartsWith("__", StringComparison.Ordinal) && name.EndsWith("__", StringComparison.Ordinal)
            ? name[2..^2]
            : name;

    /// <summary>Apply to a declared function what attributes ask of it. Additive: a marker
    /// spelled on either the prototype or the definition sticks to the shared symbol, so the
    /// emitted method carries it either way.</summary>
    private static void ApplyAttrFacts(Symbol sym, AttrFacts facts)
    {
        if (facts.NoReturn) { sym.IsNoReturn = true; }
        if (facts.Inline) { sym.IsInline = true; }
        if (facts.Deprecated is { } dep && sym.Deprecated is null) { sym.Deprecated = dep; }
        if (facts.Nodiscard is { } nd && sym.Nodiscard is null)
        {
            sym.Nodiscard = nd;
            sym.WarnUnusedResult = facts.WarnUnusedResult;
        }
        if (facts.Constructor is { } prio) { sym.ConstructorPriority ??= prio; }
    }

    /// <summary>Apply to one declared function the attribute runs that belong to its
    /// declarator alone (<see cref="Declarator.Attrs"/>).</summary>
    private void ApplyGnuAttrs(Symbol sym, IReadOnlyList<Item>? runs)
    {
        if (runs is null) { return; }
        foreach (var run in runs) { ApplyAttrFacts(sym, CollectAttrs(run, gnuSyntax: true)); }
    }

    /// <summary>Whether any of a declarator's runs says the declared thing may go unused.</summary>
    private bool AnyUnused(IReadOnlyList<Item>? runs)
    {
        if (runs is null) { return false; }
        foreach (var run in runs)
        {
            if (CollectAttrs(run, gnuSyntax: true).Unused) { return true; }
        }
        return false;
    }

    /// <summary>The statement a block-scope declaration lowered to, with its locals marked as
    /// ones that may go unused, so the backend keeps C# from warning about them.</summary>
    private static CStmt MarkUnused(CStmt s) => s switch
    {
        DeclStmt d => d with { MaybeUnused = true },
        Seq q => new Seq(System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select(q.Stmts, MarkUnused))) { Pos = q.Pos },
        _ => s,
    };

    /// <summary>List a function defined <c>constructor</c> among those the program runs before
    /// <c>main</c>, which calls it with no arguments.</summary>
    private void RegisterConstructor(Symbol sym, int parameters, string name, SrcPos pos)
    {
        if (sym.ConstructorPriority is null || Module.Constructors.Contains(sym)) { return; }
        if (parameters > 0)
        {
            Diagnostics.Add(new Diagnostic(Severity.Error, $"constructor '{name}' must take no parameters", pos, _file));
            return;
        }
        Module.Constructors.Add(sym);
    }
}
