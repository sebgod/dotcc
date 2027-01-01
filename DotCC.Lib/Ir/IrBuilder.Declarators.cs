#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

/// <summary>
/// Init-declarators (C11 6.7, 6.7.6, 6.7.9): a declaration is a type followed by a
/// list of declarators, and every declarator form (a plain name, pointers, an array,
/// a function pointer, an array of them, a bit-field) takes part in every list at
/// every scope, with an expression or a brace-enclosed initializer. The grammar
/// parses them as <c>InitDeclarator</c>s; <see cref="WalkDeclList"/> turns each into a
/// <see cref="Declarator"/> (name, full type, initializer), and each scope decides
/// the storage: a block-scope local (<see cref="BuildLocalArray"/> for an array), a
/// <c>DotCcGlobals</c> field for file scope and <c>static</c> locals
/// (<see cref="StaticArray"/>), a struct member.
/// </summary>
internal sealed partial class IrBuilder
{
    /// <summary>One init-declarator of a declaration.</summary>
    /// <param name="Name">The declared identifier.</param>
    /// <param name="Type">The declaration's base type with the declarator's pointers,
    /// array bounds and function parameters applied. An array declared <c>name[]</c>
    /// has a null outer extent (sized by its initializer, or an <c>extern</c>
    /// declaration, or a flexible array member).</param>
    /// <param name="Init">The initializer: an expression item, or a <c>BraceInit</c>
    /// item (<see cref="C.BraceInit"/>, a null InitList for the C23 empty <c>{ }</c>); null when there
    /// is none.</param>
    /// <param name="At">The declarator's name token, for diagnostics.</param>
    /// <param name="VlaDims">An array declarator's bound expressions, outermost first,
    /// when one is not an integer constant expression (the type then has a null outer
    /// extent); block scope lowers a one-dimensional one VLA-style, every other scope
    /// rejects it.</param>
    /// <param name="Attrs">The GNU attribute runs that apply to this declarator alone:
    /// the one after its list's comma, the one after it, and those inside its grouping
    /// parentheses.</param>
    /// <param name="PointerLayout">The <c>packed</c> / <c>aligned</c> among the qualifiers
    /// after its <c>*</c>s.</param>
    private sealed record Declarator(string Name, CType Type, Item? Init, Item At, IReadOnlyList<Item>? VlaDims = null,
        IReadOnlyList<Item>? Attrs = null, GnuLayout PointerLayout = default);

    /// <summary>What a declarator (C11 6.7.6) or an abstract declarator (6.7.7) gives
    /// over a base type.</summary>
    /// <param name="Name">The declared identifier's token; null for an abstract
    /// declarator.</param>
    /// <param name="Type">The base type with the declarator's pointers, array bounds and
    /// function parameters applied.</param>
    /// <param name="Params">The parameters of a function declarator, the one whose
    /// parameter list follows the name itself (<c>f(int a)</c>, <c>(f)(int a)</c>,
    /// <c>(*f(int a))(int)</c>); null for any other declarator. A function definition
    /// takes its parameter names from it.</param>
    /// <param name="Variadic">Whether <paramref name="Params"/> ends in <c>...</c>.</param>
    /// <param name="VlaDims">See <see cref="Declarator.VlaDims"/>.</param>
    /// <param name="Scope">What the list of <paramref name="Params"/> declares beside them: tags, enumerators.</param>
    private readonly record struct DeclaratorParts(
        Item? Name, CType Type, List<ParamInfo>? Params = null, bool Variadic = false, IReadOnlyList<Item>? VlaDims = null,
        SymbolTable.Scope? Scope = null);

    /// <summary>
    /// Fold a declarator into the type it declares, inside out (C11 6.7.6): a pointer
    /// applies to what is left of it, an array bound or a parameter list to the direct
    /// declarator before it, so <c>*a[3]</c> is an array of pointers and
    /// <c>(*a)[3]</c> a pointer to an array. <paramref name="t"/> is the type the
    /// declarator is applied to: the declaration's specifiers at the top, then each
    /// derived type on the way in. One fold serves every declarator in every position
    /// (a declaration, a member, a parameter, a function definition) and the abstract
    /// ones of a type name.
    /// </summary>
    private DeclaratorParts DeclaratorType(CType t, Item it)
    {
        switch (it.Content)
        {
            case C.Declarator d: return DeclaratorType(PointerOver(t, d.Arg0), d.Arg1);
            case C.DeclaratorName n: return new(n.Arg0, t);
            case C.DeclaratorParen p: return DeclaratorType(t, p.Arg2);
            case C.DeclaratorFunction f:
            {
                var fn = FunctionOver(t, f.Arg2, out var ps, out var variadic, out var scope);
                var inner = DeclaratorType(fn, f.Arg0);
                return IsBareName(f.Arg0) ? inner with { Params = ps, Variadic = variadic, Scope = scope } : inner;
            }
            case C.DeclaratorArray:
            {
                // `a[2][3]` is ((a [2]) [3]): the bounds from here inwards are the
                // array's, innermost first.
                var bounds = new List<Item?>();
                var of = it;
                while (of.Content is C.DeclaratorArray a) { bounds.Insert(0, a.Arg2); of = a.Arg0; }
                var arr = ArrayOver(t, bounds, it, out var vla);
                var inner = DeclaratorType(arr, of);
                if (vla is null) { return inner; }
                return IsBareName(of)
                    ? inner with { VlaDims = vla }
                    : throw new IrUnsupportedException("a pointer to (or function returning) an array needs constant bounds");
            }
            case C.AbstractPointer a: return new(null, PointerOver(t, a.Arg0));
            case C.AbstractDeclarator a: return DeclaratorType(PointerOver(t, a.Arg0), a.Arg1);
            case C.AbstractParen p: return DeclaratorType(t, p.Arg2);
            case C.AbstractFunction f:
            {
                var fn = FunctionOver(t, f.Arg2, out _, out _, out _);
                return f.Arg0 is { } of ? DeclaratorType(fn, of) : new(null, fn);
            }
            case C.AbstractArray:
            {
                var bounds = new List<Item?>();
                Item? of = it;
                while (of is { Content: C.AbstractArray a }) { bounds.Insert(0, a.Arg2); of = a.Arg0; }
                var arr = ArrayOver(t, bounds, it, out var vla);
                if (of is null) { return new(null, arr, VlaDims: vla); }
                return vla is null
                    ? DeclaratorType(arr, of)
                    : throw new IrUnsupportedException("a pointer to (or function returning) an array needs constant bounds");
            }
            default: throw new IrUnsupportedException(TypeName(it.Content));
        }
    }

    /// <summary>The type a Pointer (<c>*</c>, <c>*const</c>, <c>**</c>, …) gives over
    /// <paramref name="t"/>, its stars applied in source order; <paramref name="t"/>
    /// itself for a null Pointer (the optional one absent). The qualifiers after a
    /// <c>*</c> are that pointer's own, not what it points to: with <c>const</c>,
    /// <c>p = q</c> trips the const check and <c>*p = v</c> does not. <c>restrict</c>
    /// is a promise to the optimizer, and dropped.</summary>
    private CType PointerOver(CType t, Item? pointer)
    {
        CType Star(CType pointee, Item? quals) => PointerQuals(PointerTo(pointee), quals);
        return pointer?.Content switch
        {
            null => t,
            C.Pointer p => Star(t, p.Arg1),
            C.PointerCons p => Star(PointerOver(t, p.Arg0), p.Arg2),
            { } other => throw new IrUnsupportedException(TypeName(other)),
        };
    }

    /// <summary><paramref name="pointer"/> with the qualifiers of a TypeQualList (after
    /// a declarator's <c>*</c>), of which a null list (the optional one absent) has none.</summary>
    private CType PointerQuals(CType pointer, Item? quals) => quals?.Content switch
    {
        null or C.TypeQualRestrict or C.GnuAttr => pointer,
        C.TypeQualConst => pointer.WithQuals(TypeQual.Const),
        C.TypeQualVolatile => pointer.WithQuals(TypeQual.Volatile),
        C.TypeQualAtomic => AtomicType(pointer, quals),
        C.TypeQualListCons q => PointerQuals(PointerQuals(pointer, q.Arg0), q.Arg1),
        { } other => throw new IrUnsupportedException(TypeName(other)),
    };

    /// <summary>The function type a parameter list gives over return type
    /// <paramref name="ret"/>, with the parameters as declared (names included) and the list's scope. A
    /// null list (<c>()</c>) and <c>(void)</c> both declare no parameters, but before C23 the first says
    /// nothing about what the function takes (C11 6.7.6.3p14).</summary>
    private CType.Func FunctionOver(CType ret, Item? paramList, out List<ParamInfo> ps, out bool variadic, out SymbolTable.Scope? scope)
    {
        ps = BuildParams(paramList, out variadic, out scope);
        var types = new List<CType>(ps.Count);
        foreach (var p in ps) { types.Add(p.Type); }
        return new CType.Func(ret, types, variadic) { IsFunctionType = true, NoPrototype = paramList is null && Dialect.Version < 2023 };
    }

    /// <summary>The array type a run of bounds gives over element type
    /// <paramref name="elem"/>, outermost bound first; a null bound is <c>[]</c>. Only
    /// the outermost may be omitted (C11 6.7.6.2p1 via 6.2.5p22: the element type must
    /// be complete), which leaves a null outer extent (sized by the initializer, an
    /// <c>extern</c> declaration, a flexible array member, a parameter); an inner one
    /// omitted is gcc's error, reported at <paramref name="at"/> (the declarator). When
    /// a bound is not an integer constant expression the type has a null outer extent
    /// and <paramref name="vla"/> carries the bound expressions.</summary>
    private CType ArrayOver(CType elem, List<Item?> bounds, Item at, out IReadOnlyList<Item>? vla)
    {
        CheckElementType(elem, at);
        vla = null;
        var who = DeclaredName(at) is { } name ? $"'{Tok(name)}': " : "";
        var open = bounds[0] is null;
        var sized = new List<Item>(bounds.Count);
        for (var i = open ? 1 : 0; i < bounds.Count; i++)
        {
            if (bounds[i] is { } bound) { sized.Add(bound); continue; }
            // Reported, then left out so the rest of the declaration still binds.
            Diagnostics.Add(new Diagnostic(Severity.Error,
                DeclaredName(at) is { } n ? $"array type has incomplete element type in '{Tok(n)}'" : "array type has incomplete element type",
                SrcPos.From(at), _file));
        }
        var dims = new List<int>(sized.Count);
        foreach (var b in sized)
        {
            if (ConstEval128(BuildExpr(b)) is { } n) { dims.Add(ArrayExtent(n, at)); continue; }
            if (open)
            {
                throw new IrUnsupportedException($"{who}the inner bounds of an array declared with `[]` must be constant");
            }
            vla = sized;
            return new CType.Array(elem, null);
        }
        var rows = MakeArrayType(elem, dims);
        return open ? new CType.Array(rows, null) : rows;
    }

    /// <summary>A constant array bound as an extent. C requires a diagnostic for one
    /// below zero (C11 6.7.6.2p1), and build systems lean on it: meson's
    /// <c>static int a[1-2*!(expr)]</c> reads a failed compile as "false" (GH #207).
    /// Reported at <paramref name="at"/> (the declarator), then bound as one element so
    /// the rest of the declaration still checks. A zero bound is GNU C's zero-length
    /// array, accepted as gcc does, with its <c>-pedantic</c> diagnostic. A bound past
    /// <c>int</c> is a loud cut: a .NET array's length is one. <paramref name="value"/>
    /// is 128 bits wide so that an unsigned bound (<c>sizeof(int) - 8</c>) reads as the
    /// large size it is.</summary>
    private int ArrayExtent(Int128 value, Item at)
    {
        var name = DeclaredName(at) is { } n ? $"'{Tok(n)}'" : null;
        if (value < 0)
        {
            Diagnostics.Add(new Diagnostic(Severity.Error,
                name is null ? "size of unnamed array is negative" : $"size of array {name} is negative",
                SrcPos.From(at), _file));
            return 1;
        }
        if (value > int.MaxValue)
        {
            throw new IrUnsupportedException($"an array of more than {int.MaxValue} elements{(name is null ? "" : $" ({name})")}");
        }
        if (value == 0)
        {
            _gate?.Report(name is null ? "ISO C forbids zero-size array" : $"ISO C forbids zero-size array {name}", at.Position.Line);
        }
        return (int)value;
    }

    /// <summary>The name token a declarator declares, or null for an abstract one.</summary>
    private static Item? DeclaredName(Item declarator) => declarator.Content switch
    {
        C.Declarator d => DeclaredName(d.Arg1),
        C.DeclaratorName n => n.Arg0,
        C.DeclaratorParen p => DeclaredName(p.Arg2),
        C.DeclaratorArray a => DeclaredName(a.Arg0),
        C.DeclaratorFunction f => DeclaredName(f.Arg0),
        _ => null,
    };

    /// <summary>Whether a direct declarator is the declared name itself, alone or in
    /// grouping parentheses (<c>f</c>, <c>(f)</c>): what an array bound or a parameter
    /// list right after it applies to.</summary>
    private static bool IsBareName(Item direct) => direct.Content switch
    {
        C.DeclaratorName => true,
        C.DeclaratorParen { Arg2.Content: C.Declarator { Arg0: null } d } => IsBareName(d.Arg1),
        _ => false,
    };

    /// <summary>Whether a declarator is a function declarator: a parameter list
    /// follows the name itself, so it declares a function (<c>f(int)</c>,
    /// <c>*f(int)</c>, <c>(f)(int)</c>, <c>(*f(int))(int)</c>), where
    /// <c>(*fp)(int)</c> declares a pointer.</summary>
    private static bool IsFunctionDeclarator(Item declarator) => declarator.Content switch
    {
        C.Declarator d => IsFunctionDeclarator(d.Arg1),
        C.DeclaratorParen p => IsFunctionDeclarator(p.Arg2),
        C.DeclaratorArray a => IsFunctionDeclarator(a.Arg0),
        C.DeclaratorFunction f => IsBareName(f.Arg0) || IsFunctionDeclarator(f.Arg0),
        _ => false,
    };

    /// <summary>The GNU attribute runs written inside a declarator: in its grouping
    /// parentheses (<c>void (__attribute__((noreturn)) die)(void)</c>) and among the
    /// qualifiers after a <c>*</c>. They belong to what it declares.</summary>
    private static List<Item> ParenAttributes(Item declarator)
    {
        var acc = new List<Item>();
        void Quals(Item? quals)
        {
            switch (quals?.Content)
            {
                case C.GnuAttr: acc.Add(quals); break;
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
        while (true)
        {
            switch (it.Content)
            {
                case C.Declarator d: Stars(d.Arg0); it = d.Arg1; break;
                case C.DeclaratorParen p:
                    if (p.Arg1 is { } attrs) { acc.Add(attrs); }
                    it = p.Arg2;
                    break;
                case C.DeclaratorArray a: it = a.Arg0; break;
                case C.DeclaratorFunction f: it = f.Arg0; break;
                default: return acc;
            }
        }
    }

    /// <summary>
    /// Walk a comma-separated init-declarator list, invoking <paramref name="add"/>
    /// with each declarator in source order. Each declarator applies its own pointers,
    /// array bounds and parameters to the declaration's specifiers (so
    /// <c>int *a, b;</c> declares a:int*, b:int). Shared by block-scope, file-scope and
    /// <c>static</c>-local declarations and by struct / union member lists, which alone
    /// pass <paramref name="addBitField"/> (name, type, width item and attribute runs; the name
    /// is empty for an unnamed bit-field): a bit-field declarator anywhere else is an error.
    /// </summary>
    private void WalkDeclList(Item typeItem, Item listItem, Action<Declarator> add,
        Action<string, CType, Item, IReadOnlyList<Item>?>? addBitField = null)
    {
        var baseType = ResolveType(typeItem);
        // A typedef's naming hint belongs to its own type specifier only, never to
        // a type its declarators resolve (a parameter's anonymous struct).
        _untaggedHint = null;

        // A declaration that is no member list: `packed` does nothing there, and `aligned` is
        // only checked.
        if (addBitField is null) { WarnPackedIgnored(SpecifierLayout(typeItem), typeItem); }

        void BitField(string name, Item width, CType type, Item at, IReadOnlyList<Item>? attrs)
        {
            if (addBitField is null)
            {
                Diagnostics.Add(new Diagnostic(Severity.Error,
                    name.Length == 0 ? "unnamed bit-field outside a struct or union" : $"bit-field '{name}' outside a struct or union",
                    SrcPos.From(at), _file));
                return;
            }
            if (type.IsAtomic) { ReportError($"bit-field '{(name.Length == 0 ? "<anonymous>" : name)}' has atomic type", at); }
            addBitField(name, type, width, attrs);
        }

        Declarator Declared(Item declarator, Item? init, Item? leading, Item? trailing)
        {
            var p = DeclaratorType(baseType, declarator);
            var name = p.Name ?? throw new IrUnsupportedException(TypeName(declarator.Content));
            var attrs = ParenAttributes(declarator);
            if (leading is not null) { attrs.Add(leading); }
            if (trailing is not null) { attrs.Add(trailing); }
            var pointer = PointerLayout(declarator);
            if (addBitField is null) { WarnPackedIgnored(Merge(LayoutOfRuns(attrs), pointer), name); }
            return new(Tok(name), p.Type, init, name, p.VlaDims, attrs, pointer);
        }

        // `leading` is the attribute run after the list's comma, this declarator's own.
        void Declare(Item it, Item? leading)
        {
            switch (it.Content)
            {
                case C.InitDeclarator d: add(Declared(d.Arg0, null, leading, d.Arg1)); break;
                // An Initializer (Arg3) is an expression item or a BraceInit item.
                case C.InitDeclaratorInit d: add(Declared(d.Arg0, d.Arg3, leading, d.Arg1)); break;
                // An unnamed bit-field `: width` has a null Declarator.
                case C.BitFieldDeclarator { Arg0: null } bf:
                    BitField("", bf.Arg2, baseType, bf.Arg1, bf.Arg3 is { } unnamed ? [unnamed] : null);
                    break;
                case C.BitFieldDeclarator { Arg0: { } declarator } bf:
                {
                    var d = Declared(declarator, null, leading, bf.Arg3);
                    BitField(d.Name, bf.Arg2, d.Type, d.At, d.Attrs);
                    break;
                }
                default: throw new IrUnsupportedException(TypeName(it.Content));
            }
        }

        void Walk(Item it)
        {
            switch (it.Content)
            {
                case C.InitDeclaratorListCons c: Walk(c.Arg0); Declare(c.Arg3, c.Arg2); break;
                case C.InitDeclaratorListOne o: Declare(o.Arg0, null); break;
                default: Declare(it, null); break;
            }
        }
        Walk(listItem);
    }

    /// <summary>Whether a declarator list declares a function (such a declaration is
    /// a prototype, which a re-included header repeats harmlessly, so it is never
    /// deduplicated as a header-defined variable is).</summary>
    private static bool DeclaresFunction(Item listItem) => listItem.Content switch
    {
        C.InitDeclaratorListCons c => DeclaresFunction(c.Arg0) || DeclaresFunction(c.Arg3),
        C.InitDeclaratorListOne o => DeclaresFunction(o.Arg0),
        C.InitDeclarator d => IsFunctionDeclarator(d.Arg0),
        C.InitDeclaratorInit d => IsFunctionDeclarator(d.Arg0),
        _ => false,
    };

    /// <summary>A function declarator outside a definition: a prototype. Declares the
    /// function in the current scope (file scope, or a block for a block-scope
    /// declaration), applies its function specifiers and attributes, and tracks a
    /// declared-but-undefined function as a native-import candidate.</summary>
    private void DeclareFunctionDeclarator(Declarator d, CType.Func fn, bool internalLinkage)
    {
        var ps = new List<ParamInfo>(fn.Params.Count);
        for (var i = 0; i < fn.Params.Count; i++) { ps.Add(new ParamInfo(fn.Params[i], "_p" + i)); }
        var sig = new FnSig(fn.Return, d.Name, ps, fn.Variadic, internalLinkage, NoPrototype: fn.NoPrototype);
        // The declarator's position is its name token; the whole declaration lives in
        // one file, so the system-header band check is reliable.
        var sym = DeclareFunc(sig, fromSystemHeader: d.At.Position.Line >= SrcPos.SyntheticLineBase);
        ApplyFnMarkers(sym);
        ApplyGnuAttrs(sym, d.Attrs);
        // gcc also takes `constructor` from a prototype after the definition.
        if (_unitDefinitions.Contains(sym)) { RegisterConstructor(sym, ps.Count, sig.Name, SrcPos.From(d.At)); }
        // Import-mode candidate tracking: a prototype not (yet) defined in any TU is a
        // potential native `-l` import; a later definition retracts it (DefineFunc).
        if (!sym.IsTuLocal && !_externalDefinitions.ContainsKey(sig.Name)) { _protoOnlyFuncs[sig.Name] = sym; }
    }

    /// <summary>A block-scope <c>extern T x…;</c> (C11 6.2.2p4): a function declarator
    /// declares the function; an object declarator refers to the object of that name
    /// for the rest of the block (<see cref="DeclareExternObject"/>). Nothing is
    /// emitted.</summary>
    private void BuildBlockExternDecls(Item typeItem, Item listItem, bool forInit)
    {
        _specAttrs = default;
        WalkDeclList(typeItem, listItem, d =>
        {
            if (d.Type is CType.Func { IsFunctionType: true } fnType)
            {
                if (forInit) { ForInitNonVariable(d); }
                DeclareFunctionDeclarator(d, fnType, internalLinkage: false);
                return;
            }
            if (forInit)
            {
                _gate?.Report($"declaration of 'extern' variable '{d.Name}' in 'for' loop initial declaration", d.At.Position.Line);
            }
            if (d.Init is not null)
            {
                Diagnostics.Add(new Diagnostic(Severity.Error,
                    $"'{d.Name}' has both 'extern' and initializer", SrcPos.From(d.At), _file));
                return;
            }
            DeclareExternObject(d);
        });
    }

    // ---- initializer values ---------------------------------------------

    /// <summary>The initial value of a non-array object of <paramref name="type"/>:
    /// the expression, or a brace-enclosed initializer. A braced one initializes a
    /// struct or union through the current-object walk, a scalar through its single
    /// (optionally nested-braced) value (C11 6.7.9p11), and the C23 empty <c>{ }</c>
    /// is the zero value.</summary>
    private CExpr BuildInitValue(CType type, Item init)
    {
        switch (init.Content)
        {
            case C.BraceInit { Arg1: null }:
                Gate(2023, "empty initializer", init);
                return new DefaultLit { Type = type };
            case C.BraceInit { Arg1: { } list }:
                if (IsAggregateType(type)) { return BuildAggregateInit(type, list); }
                return BracedScalar(new InitGroup(ParseInitList(list)));
            default:
                var value = BuildExpr(init);
                EnsureNotEmbed(value);
                return value;
        }
    }

    // ---- array objects --------------------------------------------------

    /// <summary>An array object's storage, resolved from its declarator: the complete
    /// type (an open <c>[]</c> extent sized by the initializer), the innermost element
    /// type its flat storage holds, the number of such elements, and their values
    /// (dense, zero-filled; empty for the C23 <c>{ }</c>, which makes every element zero;
    /// null when the array is not initialized).</summary>
    private sealed record ArrayObject(CType.Array Type, CType Elem, int Count, List<CExpr>? Elems);

    /// <summary>Resolve an array declarator's storage from its initializer: none (the
    /// type must be complete), a brace-enclosed list (the current-object walk, which
    /// also sizes an open extent), the C23 empty <c>{ }</c>, or a string literal for a
    /// character array (C11 6.7.9p14, optionally braced). Any other initializer is
    /// C's constraint violation.</summary>
    private ArrayObject ResolveArrayObject(Declarator d, CType.Array arr)
    {
        var elem = arr.FlatElement;
        if (d.Init is not { } init) { return new(arr, elem, CompleteFlatCount(d, arr), null); }
        switch (init.Content)
        {
            case C.BraceInit { Arg1: null }:
                Gate(2023, "empty initializer", init);
                return new(arr, elem, CompleteFlatCount(d, arr), []);
            case C.BraceInit { Arg1: { } list }:
            {
                var items = ParseInitList(list);
                // `char s[] = { "…" }`: the string literal, optionally enclosed in braces.
                if (items is [InitVal { Value: var sole }] && StringArrayElems(arr, sole) is { } braced)
                {
                    return braced;
                }
                var node = NewNode(arr) ?? throw new IrUnsupportedException("array initializer for a non-array");
                FillAggregate(node, items);
                var elems = FlattenArray(node, full: true);
                var complete = arr.Count is null
                    ? arr with { Count = node.Values.Count == 0 ? 0 : node.Values.Keys.Max() + 1 }
                    : arr;
                return new(complete, elem, elems.Count, elems);
            }
            default:
            {
                var value = BuildExpr(init);
                if (StringArrayElems(arr, value) is { } text) { return text; }
                if (value is LitStr or LitU16Str or LitU32Str)
                {
                    throw new IrUnsupportedException($"'{d.Name}': a string literal of this width cannot initialize an array of '{SpelledType(arr.Element)}'");
                }
                if (!IsErroneous(value)) { ReportError("invalid initializer", init); }
                var sized = arr.Count is null ? arr with { Count = 1 } : arr;
                return new(sized, elem, FlatCount(sized), []);
            }
        }
    }

    /// <summary>The flat element count of an uninitialized array, which must be
    /// complete (gcc's "array size missing").</summary>
    private static int CompleteFlatCount(Declarator d, CType.Array arr)
        => arr.Count is null
            ? throw new IrUnsupportedException($"array size missing in '{d.Name}'")
            : FlatCount(arr);

    /// <summary>A one-dimensional character array initialized by a string literal of
    /// the element's width: the code units and the NUL, zero-padded to a declared
    /// extent (or truncated, where an exact fit drops the NUL, C's rule); an open
    /// extent takes the literal's length. Null when <paramref name="value"/> is not such
    /// a literal.</summary>
    private static ArrayObject? StringArrayElems(CType.Array arr, CExpr value)
    {
        if (StringArrayValue(arr, value) is not { } text) { return null; }
        var complete = arr.Count is null ? arr with { Count = text.Elems.Count } : arr;
        var count = complete.Count ?? text.Elems.Count;
        var elems = new List<CExpr>(text.Elems);
        while (elems.Count < count) { elems.Add(Zero); }
        return new(complete, arr.Element, count, elems);
    }

    /// <summary>A block-scope array: a C# <c>stackalloc</c> of its flat storage, added to <paramref name="stmts"/>, the
    /// symbol keeping the (possibly nested) array type so subscripts stride and
    /// <c>sizeof</c> / the length idiom resolve. A runtime extent (VLA-style) decays to
    /// a pointer over a <c>stackalloc</c> of that length. A length that really varies is
    /// evaluated once, into a hidden <c>size_t</c> local ahead of the array, which the
    /// <c>stackalloc</c> and <c>sizeof</c> both read (C11 6.7.6.2p5).</summary>
    private void BuildLocalArray(Declarator d, CType.Array arr, Storage storage, List<CStmt> stmts)
    {
        if (d.VlaDims is { } vla)
        {
            if (d.Init is not null)
            {
                throw new IrUnsupportedException($"variable-sized object '{d.Name}' may not be initialized");
            }
            var extents = new List<CExpr>(vla.Count);
            foreach (var bound in vla) { extents.Add(BuildExpr(bound)); }
            // A typedef'd row (`Row a[n]`) is as multi-dimensional as `a[n][16]`, and has one extent here. The
            // stackalloc below would give each row a pointer's size while sizeof counts the whole row.
            if (extents.Count != 1 || arr.Element.Unqualified is CType.Array)
            {
                throw new IrUnsupportedException("multi-dimensional array with a non-constant dimension");
            }
            var count = extents[0];
            if (ArrayDecl.IsVariableCount(count))
            {
                var length = _symbols.Declare(new Symbol { Name = "__vla_" + d.Name, Kind = SymKind.Var, Type = CType.SizeT, Storage = Storage.Auto });
                stmts.Add(new DeclStmt(new[] { new LocalDecl(length, count) }) { Pos = count.Pos });
                count = new VarRef(length) { Type = CType.SizeT, IsLValue = true };
                EnterVlaScope();
            }
            var vsym = _symbols.Declare(new Symbol { Name = d.Name, Kind = SymKind.Var, Type = new CType.Pointer(arr.Element), Storage = storage, VlaCount = count });
            stmts.Add(new ArrayDecl(vsym, arr.Element, count, null));
            return;
        }
        var a = ResolveArrayObject(d, arr);
        var sym = _symbols.Declare(new Symbol { Name = d.Name, Kind = SymKind.Var, Type = a.Type, Storage = storage });
        stmts.Add(new ArrayDecl(sym, a.Elem, CountLit(a.Count), a.Elems));
    }

    /// <summary>The definition of <paramref name="sym"/>, an array with static storage duration that
    /// <paramref name="d"/> declares (at file scope, or <paramref name="inFunction"/> a block-scope
    /// <c>static</c>): a pinned, rooted managed array behind a <c>T*</c> field, which persists for the
    /// program's lifetime (a <c>stackalloc</c> cannot).</summary>
    private GlobalVar StaticArray(Symbol sym, Declarator d, CType.Array arr, bool inFunction)
    {
        if (d.VlaDims is not null)
        {
            throw new IrUnsupportedException($"storage size of '{d.Name}' isn't constant");
        }
        // The array is in scope in its own initializer (C11 6.2.1p7: from the end of its
        // declarator), as parking_lot.c's `buckets[]` pointing into itself needs: it is declared
        // already, and gets the size its initializer counts here.
        var a = Owned(sym, () => ResolveArrayObject(d, arr));
        sym.Type = a.Type;
        if (d.Init is { } written && a.Elems is { } values
            && (values.Any(ComputesWithLiteral) || (inFunction && values.Any(UsesLiteralStorage))))
        {
            NotConstant(SrcPos.From(written));
        }
        // Static storage starts as zeros, so only elements that are given are stored (C11 6.7.9p10).
        var given = a.Elems is { Count: > 0 } ? a.Elems : null;
        var init = new PinnedArray(a.Elem, given, given is null ? CountLit(a.Count) : null) { Type = new CType.Pointer(a.Elem) };
        return new GlobalVar(sym, init);
    }

    /// <summary>An element count as an <c>int</c> literal.</summary>
    private static LitInt CountLit(int n) => new(n.ToString(System.Globalization.CultureInfo.InvariantCulture), n) { Type = CType.Int };

    // ---- members without declarators, and typedefs ------------------------

    /// <summary>A struct or union member declaration with no declarators: a C11
    /// anonymous struct or union, whose members are promoted into the parent, or a
    /// nested tag definition (C declares the tag at file scope).</summary>
    private void BuildMemberTagDecl(Item typeItem, string owner, List<StructField> fields, Item member)
    {
        switch (typeItem.Content)
        {
            // An untagged definition (a null tag) is a C11 anonymous member.
            case C.TypeStructDef { Arg2: null } or C.TypeUnionDef { Arg2: null }:
                Gate(2011, "anonymous struct/union member", member);
                AddAnonMember(typeItem, owner, fields, default, TypeQual.None);
                return;
        }
        // Specifiers around an anonymous aggregate are its member's.
        var core = typeItem;
        var quals = TypeQual.None;
        for (var peeling = true; peeling; )
        {
            switch (core.Content)
            {
                case C.TypeDeclSpec t: core = t.Arg1; break;
                case C.TypeDeclSpecPost t: core = t.Arg0; break;
                case C.TypeAlignasType t: core = t.Arg4; break;
                case C.TypeAlignasExpr t: core = t.Arg4; break;
                case C.TypeConstPre t: core = t.Arg1; quals |= TypeQual.Const; break;
                case C.TypeConstPost t: core = t.Arg0; quals |= TypeQual.Const; break;
                case C.TypeVolatile t: core = t.Arg1; quals |= TypeQual.Volatile; break;
                case C.TypeVolatilePost t: core = t.Arg0; quals |= TypeQual.Volatile; break;
                default: peeling = false; break;
            }
        }
        // By reference: two Items of one grammar symbol compare equal.
        if (!ReferenceEquals(core, typeItem) && core.Content is C.TypeStructDef { Arg2: null } or C.TypeUnionDef { Arg2: null })
        {
            Gate(2011, "anonymous struct/union member", member);
            ResolveAlignas(typeItem);
            // As in gcc, `_Alignas` aligns the member, and a GNU attribute among its specifiers
            // does nothing (one after the `}` is the aggregate's own).
            var own = SpecifierLayout(typeItem, gnu: false);
            var asked = SpecifierLayout(typeItem);
            WarnPackedIgnored(asked, typeItem);
            if (asked.Align > own.Align) { WarnLayout(typeItem, "'aligned' attribute ignored"); }
            AddAnonMember(core, owner, fields, own, quals);
            return;
        }
        ResolveType(typeItem);
        var ignored = SpecifierLayout(typeItem);
        WarnPackedIgnored(ignored, typeItem);
        if (ignored.Align > 0) { WarnLayout(typeItem, "'aligned' attribute ignored"); }
        if (!DeclaresTag(typeItem))
        {
            Diagnostics.Add(new Diagnostic(Severity.Warning, "declaration does not declare anything", SrcPos.From(typeItem), _file));
        }
    }

    /// <summary>Add a C11 anonymous struct/union member, which <paramref name="definition"/> defines: add a
    /// hidden container field of its type to the parent, and record
    /// each inner field as promoted (so <c>parent.inner</c> rewrites to
    /// <c>parent.hidden.inner</c> at access time, keeping the union's overlap /
    /// the struct's sequential layout). <paramref name="quals"/> qualify every inner field.</summary>
    private void AddAnonMember(Item definition, string owner, List<StructField> parentFields, GnuLayout member, TypeQual quals)
    {
        var type = ResolveType(definition);
        var nested = NameOfType(type);
        var hidden = "__anon_" + nested;
        parentFields.Add(new StructField(hidden, type.WithQuals(quals), Packed: member.Packed, Align: member.Align));

        if (!_promoted.TryGetValue(owner, out var pm)) { _promoted[owner] = pm = new(StringComparer.Ordinal); }
        foreach (var f in _structFields[nested]) { pm[f.Name] = (hidden, nested); }
        // The members an anonymous aggregate inside this one promotes are this one's too
        // (C11 6.7.2.1p13 applies at every level): the first hop is through this hidden
        // field, and `nested`'s own table takes the access the rest of the way.
        if (_promoted.TryGetValue(nested, out var deeper))
        {
            foreach (var name in deeper.Keys) { pm[name] = (hidden, nested); }
        }
    }

    /// <summary><c>typedef T d1, d2…;</c> at file or block scope: each declarator
    /// names an alias of its full type (C11 6.7.8). An anonymous tag definition is
    /// named after the first declarator when that is a plain name.</summary>
    private void BuildTypedefs(Item typeItem, Item listItem, bool forInit = false)
    {
        _untaggedHint = FirstDeclared(listItem);
        try
        {
            WalkDeclList(typeItem, listItem, d =>
            {
                if (forInit) { ForInitNonVariable(d); }
                if (d.Init is not null) { throw new IrUnsupportedException($"typedef '{d.Name}' is initialized"); }
                if (d.VlaDims is not null) { throw new IrUnsupportedException($"typedef '{d.Name}': a variably modified typedef is not supported"); }
                var aligned = Merge(Merge(_pendingLayout, SpecifierLayout(typeItem)), Merge(LayoutOfRuns(d.Attrs), d.PointerLayout)).Align;
                if (aligned > AlignOfConst(d.Type))
                {
                    WarnLayout(d.At, $"'aligned' attribute on typedef '{d.Name}' ignored: a typedef with a stricter alignment than its type is not supported");
                }
                DeclareTypedef(d.Name, d.Type);
            });
        }
        finally
        {
            _untaggedHint = null;
        }
    }

    /// <summary>A <c>for</c> loop's initial declaration declares something other than
    /// an object (a typedef or a function, C11 6.8.5p3): gcc's pedantic warning.</summary>
    private void ForInitNonVariable(Declarator d) =>
        _gate?.Report($"declaration of non-variable '{d.Name}' in 'for' loop initial declaration", d.At.Position.Line);

    /// <summary>The name that a declarator list declares first, and whether the declarator is no more
    /// than that name (no pointer, array or function part).</summary>
    private static (string Name, bool IsPlain)? FirstDeclared(Item listItem) => listItem.Content switch
    {
        C.InitDeclaratorListCons c => FirstDeclared(c.Arg0),
        C.InitDeclaratorListOne o => FirstDeclared(o.Arg0),
        C.InitDeclarator d when DeclaredName(d.Arg0) is { } name =>
            (Tok(name), d.Arg0.Content is C.Declarator { Arg0: null, Arg1.Content: C.DeclaratorName }),
        _ => null,
    };

    /// <summary>Bind a typedef name: at file scope in the program-wide typedef table,
    /// in a block as a scoped symbol that ends with the block (a block-scope typedef
    /// may shadow a file-scope one of the same name).</summary>
    private void DeclareTypedef(string name, CType type)
    {
        if (_symbols.AtFileScope)
        {
            _typedefs[name] = type;
            return;
        }
        _symbols.DeclareAlias(new Symbol
        {
            Name = name, Kind = SymKind.Typedef, Type = type, Storage = Storage.Typedef, TargetName = name,
        });
    }

    /// <summary>The type a declarator gives a struct or union member. An array member's
    /// bounds must be constant (codegen: a <c>fixed</c> buffer for a primitive element,
    /// an [InlineArray] wrapper otherwise; a multi-dimensional one strides through its
    /// nested type). A C99 flexible array member <c>T name[]</c> keeps its incomplete
    /// array type and a GNU zero-length one <c>T name[0]</c> its zero extent: neither
    /// has storage of its own, the layout model places it after the members before it
    /// (aligned to its element), and an access is its address in the object (GH #246).
    /// A member takes no initializer.</summary>
    private CType MemberDeclaratorType(Declarator d, Item member)
    {
        if (d.Init is not null)
        {
            throw new IrUnsupportedException($"struct or union member '{d.Name}' cannot have an initializer");
        }
        if (d.Type is CType.Func { IsFunctionType: true } fn)
        {
            // Reported, then kept as the fn-ptr so the rest of the layout still builds.
            Diagnostics.Add(new Diagnostic(Severity.Error,
                $"field '{d.Name}' declared as a function", SrcPos.From(d.At), _file));
            return fn with { IsFunctionType = false };
        }
        if (d.Type.Unqualified is not CType.Array && IncompleteIn(d.Type) is not null) { ReportError($"field '{d.Name}' has incomplete type", d.At); }
        if (d.Type.Unqualified is not CType.Array arr) { return d.Type; }
        if (d.VlaDims is not null) { throw new IrUnsupportedException("non-constant struct array bound"); }
        if (arr.Count is null) { Gate(1999, "flexible array member", member); }
        return d.Type;
    }
}
