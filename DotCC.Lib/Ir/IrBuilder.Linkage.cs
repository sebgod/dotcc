#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using LALR.CC.LexicalGrammar;
using Fp = DotCC.Frontends.ParseFingerprints.Fp;

namespace DotCC.Ir;

/// <summary>
/// Linkage (C11 6.2.2): which declarations, in one translation unit and across the program's, are of one function or one
/// object. Every unit has a file scope of its own (<see cref="SymbolTable.BeginUnit"/>). What has internal linkage is that
/// unit's alone, whatever other units call theirs. What has external linkage is the program's, one for each name: a function
/// is one <see cref="Symbol"/> in all the units that declare it, and an object is the symbol of its definition, or in a unit
/// that only declares it <c>extern</c> (and may know less of its type) a symbol of the same name.
/// <see cref="IrModule.LinkNames"/> settles the names of the emitted program once every unit is bound.
/// </summary>
internal sealed partial class IrBuilder
{
    // ---- functions -------------------------------------------------------

    /// <summary>The functions with external linkage that some unit has declared so far, by name.</summary>
    private readonly Dictionary<string, Symbol> _externalFunctions = new(StringComparer.Ordinal);

    /// <summary>Those of <see cref="_externalFunctions"/> that are defined, with their definition's fingerprint and the unit it
    /// is in.</summary>
    private readonly Dictionary<string, (Fp Print, string File)> _externalDefinitions = new(StringComparer.Ordinal);

    /// <summary>The functions this unit has defined so far.</summary>
    private readonly HashSet<Symbol> _unitDefinitions = new(ReferenceEqualityComparer.Instance);

    /// <summary>The types that this unit declares functions of the program with, where they have types of its own in the place of
    /// another unit's (<see cref="ProgramTypes"/>).</summary>
    private readonly Dictionary<Symbol, CType.Func> _signaturesHere = new(ReferenceEqualityComparer.Instance);

    /// <summary>The type of <paramref name="sym"/> to this unit.</summary>
    private CType TypeHere(Symbol sym) => _signaturesHere.Count > 0 && _signaturesHere.TryGetValue(sym, out var here) ? here : sym.Type;

    /// <summary>Note how this unit declares the function <paramref name="sym"/>, which others have declared before. All else that
    /// is known of it holds here too, as the parameters that <c>int f();</c> leaves open.</summary>
    private void NoteSignatureHere(Symbol sym, FnSig sig)
    {
        if (sym.Type is not CType.Func known || !Module.DifferByFile(known, SignatureType(sig))) { return; }
        CType Here(CType there, CType here) => Module.DifferByFile(there, here) ? here : there;
        _signaturesHere[sym] = new(Here(known.Return, sig.Return),
            known.Params.Select((p, i) => i < sig.Params.Count ? Here(p, sig.Params[i].Type) : p).ToList(), known.Variadic);
    }

    /// <summary>The function that a declaration is of: the one that a declaration in scope is of, whose linkage it has too (C11
    /// 6.2.2p4 and p5), or for one with external linkage the program's one of that name. Any other is a new one.</summary>
    private Symbol DeclareFunc(FnSig sig, bool fromSystemHeader = false)
    {
        if (_symbols.Resolve(sig.Name) is { Kind: SymKind.Func } visible)
        {
            visible.Type = visible.Type.CompositeWith(SignatureType(sig));   // C11 6.2.7p4
            if (_declaredHere.TryGetValue(visible, out var here) && here.CompositeWith(SignatureType(sig)) is CType.Func both) { _declaredHere[visible] = both; }
            return visible;
        }
        if (_symbols.AtFile(sig.Name) is { Kind: SymKind.Func } hidden) { return _symbols.DeclareAlias(hidden); }
        if (!sig.IsStatic && _externalFunctions.TryGetValue(sig.Name, out var external))
        {
            NoteSignatureHere(external, sig);
            _declaredHere[external] = SignatureType(sig);
            return _symbols.DeclareAlias(external);
        }
        var sym = new Symbol
        {
            Name = sig.Name,
            Kind = SymKind.Func,
            Type = SignatureType(sig),
            Storage = sig.IsStatic ? Storage.Static : Storage.None,
            IsGlobal = true,
            IsTuLocal = sig.IsStatic,
            FromSystemHeader = fromSystemHeader,
        };
        if (!sig.IsStatic) { _externalFunctions.Add(sig.Name, sym); }
        return _symbols.Declare(sym);
    }

    /// <summary>The type of a function with the signature <paramref name="sig"/>.</summary>
    private static CType.Func SignatureType(FnSig sig) => new(sig.Return, sig.Params.Select(p => p.Type).ToList(), sig.Variadic) { NoPrototype = sig.NoPrototype };

    /// <summary>The symbol of a function this unit defines here, or null where there is nothing to bind: the program has the
    /// function already, or an earlier unit has one with internal linkage that is the same (<see cref="ReuseHeaderDefinition"/>).
    /// <paramref name="print"/> is the definition's fingerprint.</summary>
    private Symbol? DefineFunc(FnSig sig, Fp print, SrcPos pos)
    {
        var known = _symbols.AtFile(sig.Name) is { Kind: SymKind.Func } declared ? declared : null;
        if (known is not null && _unitDefinitions.Contains(known))
        {
            Diagnostics.Add(new Diagnostic(Severity.Error, $"redefinition of '{sig.Name}'", pos, _file));
            return null;
        }
        // Without `static` it has the linkage of the declaration in scope.
        if (known?.IsTuLocal ?? sig.IsStatic)
        {
            if (ReuseHeaderDefinition(print)) { return null; }
        }
        else if (_externalDefinitions.TryGetValue(sig.Name, out var prior))
        {
            // A library unit's definition is weak: the program's own of that name wins. And a header's function (`inline`,
            // most often) comes with each unit that includes it: one copy serves them all.
            if (!_libraryUnit && prior.Print != print) { MultipleDefinition(sig.Name, pos, prior.File); }
            DeclareFunc(sig);
            return null;
        }
        var sym = DeclareFunc(sig, fromSystemHeader: pos.IsSystemHeader);
        // The definition says what the parameters are, which a declaration `int f();` before it need not (C11 6.7.6.3p14).
        sym.Type = SignatureType(sig).CompositeWith(sym.Type);
        _signaturesHere.Remove(sym);
        _declaredHere.Remove(sym);
        _unitDefinitions.Add(sym);
        if (!sym.IsTuLocal)
        {
            _externalDefinitions.Add(sig.Name, (print, _file));
            _protoOnlyFuncs.Remove(sig.Name);   // no import then
        }
        return sym;
    }

    /// <summary>The program can have only one definition with external linkage of <paramref name="name"/> (C11 6.9p5): what a
    /// linker says of the one at <paramref name="pos"/>, as dotcc's own does of two objects.</summary>
    private void MultipleDefinition(string name, SrcPos pos, string first)
        => Diagnostics.Add(new Diagnostic(Severity.Error, $"multiple definition of '{name}', first defined in '{first}'", pos, _file));

    // ---- objects ---------------------------------------------------------

    /// <summary>The definition of a file-scope object, in the unit <paramref name="File"/>. A <paramref name="Tentative"/> one has
    /// no initializer: a later one in the unit may give it (C11 6.9.2p2). <paramref name="Print"/> is the declaration's
    /// fingerprint and <paramref name="Pos"/> its place.</summary>
    private sealed record ObjectDefinition(GlobalVar Global, bool Tentative, Fp Print, string File, SrcPos Pos);

    /// <summary>The program's objects with external linkage that some unit has defined so far, by name.</summary>
    private readonly Dictionary<string, ObjectDefinition> _externalObjects = new(StringComparer.Ordinal);

    /// <summary>The file-scope objects this unit has defined so far, by name.</summary>
    private readonly Dictionary<string, ObjectDefinition> _unitObjects = new(StringComparer.Ordinal);

    /// <summary>The symbols of the objects that units declare <c>extern</c>, by name.</summary>
    private readonly Dictionary<string, List<Symbol>> _externSymbols = new(StringComparer.Ordinal);

    /// <summary>A declaration <c>extern T x;</c>, at file scope or in a block, that defines nothing. It is of the object that a
    /// declaration at file scope is of (C11 6.2.2p4): after <c>static T x;</c> the unit's own, and after a definition that one.
    /// Any other gets a symbol for what this unit knows of it.</summary>
    private void DeclareExternObject(Declarator d)
    {
        if (_symbols.AtFile(d.Name) is { Kind: SymKind.Var } known && (known.IsTuLocal || _unitObjects.ContainsKey(d.Name)))
        {
            if (_symbols.AtFileScope) { known.Type = known.Type.CompositeWith(d.Type); }
            else { _symbols.DeclareAlias(known); }
            return;
        }
        if (d.At.Position.Line >= SrcPos.SyntheticLineBase) { _systemExternData.Add(d.Name); }
        // With what the declaration in scope says (C11 6.2.7p4): `extern int a[4]; extern int a[];` has a size.
        var before = _symbols.Resolve(d.Name) is { Kind: SymKind.Var, IsGlobal: true } visible ? visible.Type : d.Type;
        var sym = _symbols.DeclareAlias(new Symbol
        {
            Name = d.Name, Kind = SymKind.Var, Storage = Storage.Extern, IsGlobal = true,
            Type = d.Type.CompositeWith(before),
            IsThreadLocal = _symbols.AtFileScope && _sawThreadLocalSpec,
            TargetName = _symbols.Escape(d.Name),
        });
        if (!_externSymbols.TryGetValue(d.Name, out var symbols)) { _externSymbols[d.Name] = symbols = []; }
        symbols.Add(sym);
    }

    /// <summary>Define the file-scope object that <paramref name="d"/> declares. All its definitions in this unit are of one
    /// object, and one of them may have an initializer (C11 6.9.2p2). So is one that another unit has too because it is in a
    /// header, a common mistake that costs nothing here; any other second definition is one too many.</summary>
    private void DefineFileScopeObject(Declarator d, Item typeItem, bool internalLinkage, Fp print)
    {
        var (name, pos) = (d.Name, SrcPos.From(d.At));
        var here = _unitObjects.GetValueOrDefault(name);
        // Declared `extern` before, it has external linkage, as a function has that of its first declaration.
        var isStatic = here?.Global.Sym.IsTuLocal ?? internalLinkage && _symbols.AtFile(name) is not { Kind: SymKind.Var };
        if (here is null && !isStatic && _externalObjects.TryGetValue(name, out var elsewhere))
        {
            // A library unit's definition is weak: the program's own of that name wins.
            if (!_libraryUnit && elsewhere.Print != print) { MultipleDefinition(name, pos, elsewhere.File); }
            _symbols.DeclareAlias(elsewhere.Global.Sym);
            _unitObjects[name] = elsewhere;
            return;
        }
        if (here is not null)
        {
            if (d.Init is null)
            {
                here.Global.Sym.Type = here.Global.Sym.Type.CompositeWith(d.Type);
                return;
            }
            if (!here.Tentative)
            {
                Diagnostics.Add(new Diagnostic(Severity.Error, $"redefinition of '{name}'", pos, _file));
                return;
            }
        }
        var type = _sawConstexprSpec ? Qualified(d.Type, TypeQual.Const) : d.Type;   // C23 6.7.1p5
        Symbol sym;
        if (here is not null)
        {
            // What the unit has bound so far holds this symbol.
            sym = here.Global.Sym;
            sym.Type = type;
            Globals.Remove(here.Global);
        }
        else
        {
            if (d.Init is null && _symbols.AtFile(name) is { Kind: SymKind.Var } known) { type = type.CompositeWith(known.Type); }
            sym = _symbols.Declare(new Symbol
            {
                Name = name, Kind = SymKind.Var, Storage = Storage.Static, IsGlobal = true, IsTuLocal = isStatic, Type = type,
                IsThreadLocal = _sawThreadLocalSpec, IsConstexpr = _sawConstexprSpec,
            });
        }
        var global = type.Unqualified switch
        {
            CType.Array { Count: null } when d is { Init: null, VlaDims: null } => OpenArray(sym, d),
            CType.Array array => StaticArray(sym, d, array, inFunction: false),
            _ => StaticObject(sym, d, typeItem),
        };
        Globals.Add(global);
        var definition = new ObjectDefinition(global, Tentative: d.Init is null, print, _file, pos);
        _unitObjects[name] = definition;
        if (!isStatic) { _externalObjects[name] = definition; }
    }

    /// <summary>What every unit says of an external object holds for the object: when one takes its address, each unit that names
    /// it has to know (<see cref="Symbol.AddressTaken"/>). So it is when one has another type for it than the unit that defines it
    /// (<see cref="Symbol.DefinedType"/>), since that reads the object as it would through a pointer.</summary>
    private void LinkExternSymbols()
    {
        foreach (var (name, declared) in _externSymbols)
        {
            var symbols = declared;
            if (_externalObjects.TryGetValue(name, out var definition))
            {
                var defined = definition.Global.Sym;
                foreach (var s in declared)
                {
                    if (Module.DifferByFile(s.Type, defined.Type)) { (s.DefinedType, s.AddressTaken) = (defined.Type, true); }
                }
                symbols = [.. declared, defined];
            }
            if (!symbols.Exists(s => s.AddressTaken)) { continue; }
            foreach (var s in symbols) { s.AddressTaken = true; }
        }
    }

    // ---- what several units have word for word -----------------------------

    /// <summary>What a name at file scope means: a function, an object or an enumerator, or a type.</summary>
    private readonly record struct Meaning(Symbol? Symbol, CType? Type);

    /// <summary>A definition with internal linkage that says the same in every unit that has it word for word, a header's
    /// <c>static inline</c> function or <c>static const</c> table, so that one copy serves them all: the
    /// <paramref name="Symbols"/> it defines (with an object's <paramref name="Objects"/>), and what each other of the
    /// <paramref name="Names"/> and the <paramref name="Tags"/> in it meant where it was bound.</summary>
    private sealed record HeaderDefinition(IReadOnlyList<Symbol> Symbols, IReadOnlyList<ObjectDefinition> Objects,
        IReadOnlyDictionary<string, Meaning> Names, IReadOnlyDictionary<string, Tag> Tags);

    /// <summary>The <see cref="HeaderDefinition"/>s so far, by fingerprint.</summary>
    private readonly Dictionary<Fp, List<HeaderDefinition>> _headerDefinitions = new();

    /// <summary>Take an earlier unit's definition of the text <paramref name="print"/>, if there is one and every name in it means
    /// here what it means there. The same words are another function where they read this unit's <c>static int count</c>. Not
    /// where this unit has declared the name before: what it has bound so far holds that symbol.</summary>
    private bool ReuseHeaderDefinition(Fp print)
    {
        if (!_headerDefinitions.TryGetValue(print, out var definitions)) { return false; }
        foreach (var definition in definitions)
        {
            if (!definition.Symbols.All(s => _symbols.AtFile(s.Name) is null) || !definition.Names.All(n => MeansTheSame(n.Key, n.Value))
                || !definition.Tags.All(t => _types.AtFileScope(new(t.Value.Kind, t.Key)) == NameOfType(t.Value.Type)))
            {
                continue;
            }
            foreach (var s in definition.Symbols) { _symbols.DeclareAlias(s); }
            foreach (var (name, tag) in definition.Tags) { AdoptTag(name, tag); }
            foreach (var o in definition.Objects) { _unitObjects[o.Global.Sym.Name] = o; }
            return true;
        }
        return false;
    }

    /// <summary>Whether <paramref name="name"/> means at this unit's file scope what it meant in another's.</summary>
    private bool MeansTheSame(string name, Meaning there) => (there.Symbol, _symbols.AtFile(name)) switch
    {
        (null, null) => Equals(there.Type, _typedefs.GetValueOrDefault(name)),
        (null, _) or (_, null) => false,
        ({ Kind: SymKind.EnumConst } a, { Kind: SymKind.EnumConst } b) => a.ConstValue == b.ConstValue && a.Type.Equals(b.Type),
        ({ IsTuLocal: false } a, { IsTuLocal: false } b) => a.Kind == b.Kind,
        var (a, b) => a == b,
    };

    /// <summary>Bind a definition with internal linkage by <paramref name="bind"/>, which returns the symbols it defines, and keep
    /// it for the units after this one when one copy can serve them all. It cannot when there is a state that is each unit's own
    /// (an object that can change, or a constructor, which runs once for each unit), when it declares more than those symbols
    /// (the enumerators of its type), or when a later declaration in the unit can still say the value (C11 6.9.2p2).</summary>
    private void BindHeaderDefinition(Fp print, Func<IReadOnlyList<Symbol>> bind)
    {
        var (names, globals) = (_symbols.FileScopeCount, Globals.Count);
        IReadOnlyList<Symbol> symbols = [];
        var lookups = _symbols.Recorded(() => symbols = bind());
        if (symbols.Count == 0 || _symbols.FileScopeCount != names + symbols.Count
            || symbols.Any(s => s is { IsTuLocal: false } or { ConstructorPriority: not null })
            || symbols.Any(s => _unitObjects.GetValueOrDefault(s.Name) is { Tentative: true })
            || !Globals.Skip(globals).All(IsReadOnly))
        {
            return;
        }
        var meanings = lookups.Names.Where(n => n.Value is not { } s || !symbols.Contains(s))
            .ToDictionary(n => n.Key, n => new Meaning(n.Value, n.Value is null ? _typedefs.GetValueOrDefault(n.Key) : null), StringComparer.Ordinal);
        if (!_headerDefinitions.TryGetValue(print, out var definitions)) { _headerDefinitions[print] = definitions = []; }
        definitions.Add(new HeaderDefinition(symbols, _unitObjects.Values.Where(o => symbols.Contains(o.Global.Sym)).ToList(), meanings, lookups.Tags));
    }

    /// <summary>Whether nothing can change the object <paramref name="g"/>: it is <c>const</c>, and no literal in its initializer
    /// has storage of its own that a pointer in it leads to.</summary>
    private bool IsReadOnly(GlobalVar g)
    {
        var initializes = g.Init is PinnedArray { Elems: { } elements } ? elements : g.Init is { } value ? [value] : [];
        return Fixed(g.Sym.Type) && !initializes.Any(UsesLiteralStorage);

        static bool Fixed(CType t) => t.Unqualified is CType.Array a ? Fixed(a.Element)
            : (t.Quals & (TypeQual.Const | TypeQual.Volatile | TypeQual.Atomic)) == TypeQual.Const;
    }
}
