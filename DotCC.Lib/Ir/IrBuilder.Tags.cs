#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Item = global::LALR.CC.LexicalGrammar.Item;
using Fp = DotCC.Frontends.ParseFingerprints.Fp;

namespace DotCC.Ir;

/// <summary>
/// Struct, union and enum tags (C11 6.7.2.1 to 6.7.2.3). A tag has the scope that it is declared in, as every name has, and a
/// definition in another scope makes another type. So a declaration asks what the tag means where it stands
/// (<see cref="SymbolTable.ResolveTag"/>), and each type gets the one name that the IR knows it by from
/// <see cref="ProgramTypes"/>, which also tells when the types of two files are the same.
/// </summary>
internal sealed partial class IrBuilder
{
    /// <summary>The program's types by the names the IR knows them by.</summary>
    private readonly ProgramTypes _types;

    /// <summary>Whether the program has other C units than this one.</summary>
    internal bool SeveralUnits { get; init; }

    /// <summary>The types this unit has the definitions of so far. Any other struct or union is incomplete to it, whatever another
    /// unit knows.</summary>
    private readonly HashSet<string> _definedHere = new(StringComparer.Ordinal);

    // ---- what a tag means ------------------------------------------------

    /// <summary><c>struct T</c> or <c>union T</c> as a type, which declares the tag if nothing in scope does (C11 6.7.2.3p8). A
    /// tag the program's own sources name is recorded (<see cref="IrModule.DeclaredTags"/>), so one it never completes still gets
    /// a type; one a synthetic header names is the runtime's (<see cref="IrModule.RuntimeTags"/>).</summary>
    private CType TaggedReference(Item? attrs, Item at, TagKind kind)
    {
        CheckTagReference(attrs, at);
        var name = Tok(at);
        var tag = _symbols.ResolveTag(name) ?? DeclareTag(name, kind, byMention: true);
        CheckTagKind(tag, kind, name, at);
        if (tag.Type is CType.Named type)
        {
            (at.Position.Line < SrcPos.SyntheticLineBase ? Module.DeclaredTags : Module.RuntimeTags).Add(type.Name);
        }
        return tag.Type;
    }

    /// <summary><c>enum T</c> as a type: the enum in scope, or plain <c>int</c> if there is none (GNU's forward
    /// reference).</summary>
    private CType EnumReference(C.TypeEnum te, Item it)
    {
        CheckTagReference(te.Arg1, it);
        var name = Tok(te.Arg2);
        if (_symbols.ResolveTag(name) is not { } tag) { return CType.Int; }
        CheckTagKind(tag, TagKind.Enum, name, te.Arg2);
        return tag.Type;
    }

    /// <summary>Declare the tag <paramref name="name"/>, whose type nothing completes yet. <paramref name="byMention"/>: see
    /// <see cref="SymbolTable.DeclareTag"/>.</summary>
    private Tag DeclareTag(string name, TagKind kind, bool byMention)
    {
        var type = _symbols.TagGoesToFileScope(byMention) ? _types.AtFileScope(new(kind, name)) : BlockTypeName(name);
        _tagKinds[type] = kind;
        return _symbols.DeclareTag(name, new Tag { Kind = kind, Type = new CType.Named(type) }, byMention);
    }

    /// <summary>The tag that a definition at <paramref name="at"/> defines: the one that its scope has already, or a new one, even
    /// if a scope around it has one of that name. In C23 the new one is of the same type as that one if the two definitions say the
    /// same (6.2.7p1).</summary>
    private Tag TagToDefine(string name, TagKind kind, Item at)
    {
        if (_symbols.InnermostTag(name) is { } tag && CheckTagKind(tag, kind, name, at)) { return tag; }
        return Dialect.Version >= 2023 && _symbols.ResolveTag(name) is { IsDefined: true } outer && outer.Kind == kind && outer.Text == Fingerprints.Of(at)
            ? _symbols.DeclareTag(name, new Tag { Kind = kind, Type = outer.Type }, byMention: false)
            : DeclareTag(name, kind, byMention: false);
    }

    /// <summary>Note that <paramref name="tag"/> has its definition, the one at <paramref name="at"/>.</summary>
    private void Complete(Tag tag, Item at) => (tag.IsDefined, tag.Text) = (true, Fingerprints.Of(at));

    /// <summary>Declare at file scope the tag <paramref name="name"/>, if this unit has not, that a definition it shares with
    /// another unit declares there (<see cref="ReuseHeaderDefinition"/>).</summary>
    private void AdoptTag(string name, Tag tag)
    {
        if (_symbols.ResolveTag(name) is not null) { return; }
        _symbols.DeclareTag(name, new Tag { Kind = tag.Kind, Type = tag.Type, IsDefined = tag.IsDefined, Text = tag.Text }, byMention: false);
        if (tag.IsDefined) { _definedHere.Add(NameOfType(tag.Type)); }
    }

    /// <summary>One tag is of one kind (C11 6.7.2.3p2, p3); gcc's error for a specifier of another.</summary>
    private bool CheckTagKind(Tag tag, TagKind kind, string name, Item at)
    {
        if (tag.Kind == kind) { return true; }
        ReportError($"'{name}' defined as wrong kind of tag", at);
        return false;
    }

    /// <summary>A name for a type that is declared in a block or a parameter list. In an object it holds the unit's key, as the
    /// name of a <c>static</c> does: another object's type must not get it.</summary>
    private string BlockTypeName(string name) => _types.NewName(ObjectKey is null ? name : $"{name}__{ObjectKey}", name);

    /// <summary>The name of a type without a tag that a typedef gives the name <paramref name="alias"/>.</summary>
    private string TypedefTypeName(string alias) => _symbols.AtFileScope ? _types.AtFileScope(new(null, alias)) : BlockTypeName(alias);

    /// <summary>The name of the struct or union without a tag that <paramref name="typeItem"/> defines with the members
    /// <paramref name="memberList"/>: the one a typedef gives it, or a synthesized <c>__AnonN</c>. A whole program numbers
    /// these, each a type of its own but for <c>typedef struct { … } *P;</c> at file scope, which other files can have too:
    /// that one is known by what the typedef declares. An object names them by their members' parse fingerprint: a
    /// header struct's anonymous member is then the same type, behind the same hidden field,
    /// in every unit that includes it, as the linker's one copy of the struct requires. One in a
    /// block is this unit's alone, and its members can have types of the block's. The
    /// <c>#pragma pack</c> cap and the <c>packed</c> / <c>aligned</c> are part of that name, since the same
    /// members under another cap are another layout.</summary>
    private string UntaggedTypeName((string Name, bool IsPlain)? hint, Item typeItem, Item memberList, bool isUnion)
    {
        if (hint is { IsPlain: true } typedef) { return TypedefTypeName(typedef.Name); }
        if (ObjectKey is null)
        {
            return hint is { } first && _symbols.AtFileScope ? _types.AtFileScope(new(null, first.Name), Next) : Next();
        }
        if (_symbols.InBlock) { return $"{Next()}__{ObjectKey}"; }
        var (pack, layout, print) = (PackOfDefinition(typeItem), TagLayout(typeItem), Fingerprints.Of(memberList));
        return $"{Untagged}{(isUnion ? 'U' : 'S')}{(pack > 0 ? $"P{pack}" : "")}{(layout.Packed ? "K" : "")}{(layout.Align > 0 ? $"A{layout.Align}" : "")}_{print.A:x16}";

        string Next() => $"{Untagged}{_untaggedCount++}";
    }

    /// <summary>What the name of a struct or union that C has no name for begins with.</summary>
    private const string Untagged = "__Anon";
    private int _untaggedCount;

    /// <summary>Whether <paramref name="name"/> is the IR's own for a type without a tag.</summary>
    private static bool IsUntagged(string name) => name.StartsWith(Untagged, StringComparison.Ordinal);

    // ---- definitions -----------------------------------------------------

    /// <summary>The types the tag definitions resolved so far define, by their Type
    /// item: however often a declaration's type is resolved, its definition runs once.</summary>
    private readonly Dictionary<Item, CType> _tagDefs = new(ReferenceEqualityComparer.Instance);

    /// <summary>What a typedef declares first (<see cref="FirstDeclared"/>). A definition without a tag takes the
    /// name when that is the type's own (<c>typedef struct { … } Foo;</c> emits the
    /// C# type <c>Foo</c>, not a synthesized <c>__AnonN</c>). Set by
    /// <see cref="BuildTypedefs"/>, taken by the first definition resolved.</summary>
    private (string Name, bool IsPlain)? _untaggedHint;

    /// <summary>Take (and clear) <see cref="_untaggedHint"/>, so one nested inside the definition
    /// never sees it.</summary>
    private (string Name, bool IsPlain)? TakeUntaggedHint()
    {
        var hint = _untaggedHint;
        _untaggedHint = null;
        return hint;
    }

    /// <summary>Bind a declaration at file scope by <paramref name="bind"/>, and note which names are in it, whose words have the
    /// fingerprint <paramref name="text"/> (<see cref="ProgramTypes.AddMentions"/>).</summary>
    private void BindTypeDeclaration(Fp text, Action bind)
    {
        if (!SeveralUnits || !_symbols.AtFileScope || _types.HasMentions(text))
        {
            bind();
            return;
        }
        var found = _symbols.Recorded(bind);
        _types.AddMentions(text, found.Names.Keys.Select(name => new ProgramTypes.Key(null, name))
            .Concat(found.Tags.Select(tag => new ProgramTypes.Key(tag.Value.Kind, tag.Key))));
    }

    /// <summary>A struct or union definition used as a type: defined under its tag,
    /// under the typedef name an anonymous one is given, or as a synthesized
    /// <c>__AnonN</c>.</summary>
    private CType DefineAggregate(Item typeItem, string? tag, Item members, bool isUnion)
    {
        if (_tagDefs.TryGetValue(typeItem, out var done)) { return done; }
        // Taken before the members resolve, tagged or not: the hint names the
        // declaration's own type, never an anonymous aggregate nested inside it.
        var hint = TakeUntaggedHint();
        CType type;
        if (tag is null)
        {
            type = new CType.Named(UntaggedTypeName(hint, typeItem, members, isUnion));
            if (!BuildStructDef(NameOfType(type), typeItem, members, isUnion)) { ReportRedefinition(type, typeItem, again: false); }
        }
        else
        {
            // In scope in its own members (C11 6.2.1p7), where it is incomplete.
            var declared = TagToDefine(tag, isUnion ? TagKind.Union : TagKind.Struct, typeItem);
            BindTypeDeclaration(Fingerprints.Of(typeItem), () =>
            {
                if (BuildStructDef(NameOfType(declared.Type), typeItem, members, isUnion)) { return; }
                if (declared.IsDefined || _symbols.AtFileScope)
                {
                    ReportRedefinition(declared.Type, typeItem, again: declared.IsDefined);
                    return;
                }
                // The definition in a scope around this one has the same words, and they mean something else here.
                declared.Type = new CType.Named(BlockTypeName(tag));
                BuildStructDef(NameOfType(declared.Type), typeItem, members, isUnion);
            });
            if (declared.IsDefined) { Gate(2023, $"redefinition of '{SpelledType(declared.Type)}'", typeItem); }
            Complete(declared, typeItem);
            type = declared.Type;
        }
        return _tagDefs[typeItem] = type;
    }

    /// <summary>The <c>#pragma pack</c> cap a struct or union definition was written
    /// under: the one <see cref="PragmaPackRewriter"/> stamped on its keyword, 0 for
    /// natural alignment.</summary>
    private static int PackOfDefinition(Item typeItem) => typeItem.Content switch
    {
        C.TypeStructDef t => PackedTagKeyword.Of(t.Arg0),
        C.TypeUnionDef t => PackedTagKeyword.Of(t.Arg0),
        _ => 0,
    };

    /// <summary>Define the struct or union <paramref name="name"/> with the members <paramref name="memberList"/>: emit a C#
    /// struct for it and record its fields for member-type resolution. A body a synthetic header gives a runtime-owned aggregate
    /// (<see cref="RuntimeTypeNames.IsRuntimeOwnedAggregate"/>) is registered the same way, marked
    /// <see cref="StructTypeDef.IsRuntimeOwned"/> so the backend emits no second type for it. False if the type is defined already,
    /// by another unit's inclusion of the same header, say, and has other members there.</summary>
    private bool BuildStructDef(string name, Item typeItem, Item memberList, bool isUnion)
    {
        var priorPromoted = _promoted.TryGetValue(name, out var prior) ? new Dictionary<string, (string Hidden, string Nested)>(prior, StringComparer.Ordinal) : null;
        var fields = BuildStructFields(memberList, name);
        _definedHere.Add(name);
        if (_emittedTypes.Add(name))
        {
            var pack = PackOfDefinition(typeItem);
            _structFields[name] = fields;
            _structIsUnion[name] = isUnion;
            RecordPack(name, pack);
            ApplyGnuLayout(name, fields, isUnion, TagLayout(typeItem), memberList);
            var runtimeOwned = typeItem.Position.Line >= SrcPos.SyntheticLineBase && RuntimeTypeNames.IsRuntimeOwnedAggregate(name);
            Types.Add(new StructTypeDef(name, fields, isUnion, IsRuntimeOwned: runtimeOwned, Pack: pack));
            return true;
        }
        // The first definition's fields stand, and so must its anonymous members' routes, which building this one renumbered.
        if (priorPromoted is null) { _promoted.Remove(name); }
        else { _promoted[name] = priorPromoted; }
        return _structIsUnion[name] == isUnion && SameMembers(fields, _structFields[name]);
    }

    /// <summary>A type has two definitions that differ: in one scope (<paramref name="again"/>), an error in C, or in two units.
    /// Those are told apart by their words and what the names in these mean, so all that is left are words that depend on more,
    /// as on the size of an object.</summary>
    private void ReportRedefinition(CType type, Item at, bool again) => ReportError(again
        ? $"{(type is CType.Enum ? "redeclaration" : "redefinition")} of '{SpelledType(type)}'"
        : $"dotcc cannot tell this '{SpelledType(type)}' from the one of another file, and they differ", at);

    /// <summary>Whether two definitions of one type give it the same members. The types of anonymous members have other names in
    /// each.</summary>
    private bool SameMembers(IReadOnlyList<StructField> these, IReadOnlyList<StructField> those)
    {
        if (these.Count != those.Count) { return false; }
        for (var i = 0; i < these.Count; i++)
        {
            var (a, b) = (these[i], those[i]);
            var sameName = a.Name == b.Name
                || a.Type is CType.Named { Name: var one } && b.Type is CType.Named { Name: var other } && IsUntagged(one) && IsUntagged(other);
            if (!sameName || a.BitWidth != b.BitWidth || !SameMemberType(a.Type, b.Type)) { return false; }
        }
        return true;
    }

    /// <summary>Whether a member has one type in two definitions of the struct (<see cref="SameMembers"/>).</summary>
    private bool SameMemberType(CType here, CType there)
    {
        if (here.Quals != there.Quals) { return false; }
        switch (here.Unqualified, there.Unqualified)
        {
            case (CType.Pointer a, CType.Pointer b): return SameMemberType(a.Pointee, b.Pointee);
            case (CType.Array a, CType.Array b): return a.Count == b.Count && SameMemberType(a.Element, b.Element);
            case (CType.Func a, CType.Func b):
                return a.Variadic == b.Variadic && a.Params.Count == b.Params.Count && SameMemberType(a.Return, b.Return)
                    && a.Params.Zip(b.Params).All(p => SameMemberType(p.First, p.Second));
            case (CType.Named a, CType.Named b) when a.Name != b.Name:
                return IsUntagged(a.Name) && IsUntagged(b.Name) && SameMembers(_structFields[a.Name], _structFields[b.Name]);
            case var (a, b): return a.Equals(b);
        }
    }

    /// <summary>Record the <c>#pragma pack</c> cap of an aggregate being registered, for
    /// the layout model (<see cref="IrModule.StructPack"/>); natural alignment records
    /// nothing.</summary>
    private void RecordPack(string name, int pack)
    {
        if (pack > 0) { Module.StructPack[name] = pack; }
    }

    // ---- enums -----------------------------------------------------------

    /// <summary>An enum definition used as a type: a real C# enum named by its tag or
    /// by the typedef name an anonymous one is given, else (untagged, un-typedef'd)
    /// plain int constants.</summary>
    private CType DefineEnum(Item typeItem, string? tag, Item? baseType, Item list)
    {
        if (_tagDefs.TryGetValue(typeItem, out var done)) { return done; }
        var name = TakeUntaggedHint() is { IsPlain: true } hint && tag is null ? hint.Name : null;
        var layout = TagLayout(typeItem);
        if (layout.Align > 0) { WarnLayout(typeItem, "'aligned' attribute on an enum is ignored"); }
        var type = CType.Int;
        BindTypeDeclaration(Fingerprints.Of(typeItem), () => type = RegisterEnum(typeItem, tag, baseType, list, name, layout.Packed));
        return _tagDefs[typeItem] = type;
    }

    /// <summary>Register an enum definition. Enumerator values auto-increment from
    /// the previous (starting at 0), with an explicit <c>= expr</c> overriding (a
    /// constant integer expression). A TAGGED or TYPEDEF-named enum becomes a real
    /// C# enum: each enumerator is a <see cref="SymKind.EnumConst"/> typed AS the
    /// enum (so it renders <c>EnumName.Member</c> and decays to its underlying int
    /// only at C's plain-int contexts), and an <see cref="EnumTypeDef"/> is emitted.
    /// An ANONYMOUS, un-typedef'd enum has no C# name, so its enumerators stay plain
    /// constants (named constants) of its underlying type rather than synthesizing a
    /// type: <see cref="CType.Int"/>, or the fixed underlying type of a C23
    /// <c>enum : T { … }</c>. Returns the enum's <see cref="CType"/> (the
    /// <see cref="CType.Enum"/>, or that underlying type for the anonymous form), so
    /// a typedef caller can alias the name to it.</summary>
    private CType RegisterEnum(Item typeItem, string? tag, Item? baseType, Item enumList, string? typedefName, bool packed)
    {
        var underlying = baseType is { } bt ? ResolveType(bt) : CType.Int;
        if (baseType is { } baseItem) { Gate(2023, "enum with a fixed underlying type", baseItem); }
        // The C# enum name: the tag, else the typedef alias; anonymous + un-typedef'd
        // ⇒ null ⇒ plain int constants.
        var declared = tag is null ? null : TagToDefine(tag, TagKind.Enum, typeItem);
        var enumName = declared is not null ? NameOfType(declared.Type) : typedefName is not null ? TypedefTypeName(typedefName) : null;
        CType.Enum? enumType = enumName is null ? null : new CType.Enum(enumName, underlying);
        var members = new List<EnumMember>();
        var enumerators = new List<Symbol>();
        var values = new List<long>();
        long next = 0;
        void Walk(Item it)
        {
            switch (it.Content)
            {
                case C.EnumListCons c: Walk(c.Arg0); Walk(c.Arg2); break;
                case C.EnumListOne o: Walk(o.Arg0); break;
                case C.EnumListTrail t: Walk(t.Arg0); break;  // a trailing `,` is no member
                case C.EnumItem e: WarnPackedIgnored(LayoutOfRuns([e.Arg1]), e.Arg0); Add(Tok(e.Arg0), null); break;
                case C.EnumItemInit e: WarnPackedIgnored(LayoutOfRuns([e.Arg1]), e.Arg0); Add(Tok(e.Arg0), e.Arg3); break;
                default: throw new IrUnsupportedException(TypeName(it.Content));
            }
        }
        void Add(string name, Item? valueItem)
        {
            if (valueItem is { } vi)
            {
                next = ConstEval(BuildExpr(vi))
                    ?? throw new IrUnsupportedException("non-constant enum initializer for " + name);
            }
            enumerators.Add(_symbols.Declare(new Symbol
            {
                Name = name, Kind = SymKind.EnumConst,
                Type = (CType?)enumType ?? underlying, ConstValue = next, IsGlobal = true,
            }));
            values.Add(next);
            if (enumType is not null) { members.Add(new EnumMember(name, next)); }
            next++;
        }
        Walk(enumList);
        // GNU `packed`: the smallest integer type that holds every enumerator (a fixed
        // underlying type stands). An untagged enum's constants stay `int`.
        if (packed && baseType is null)
        {
            underlying = SmallestIntegerFor(values);
            if (enumType is not null)
            {
                enumType = new CType.Enum(enumType.Name, underlying);
                foreach (var sym in enumerators) { sym.Type = enumType; }
            }
        }
        if (enumType is null) { return underlying; }
        if (Enums.Find(e => e.Name == enumType.Name) is { } known && !(known.Underlying.Equals(underlying) && known.Members.SequenceEqual(members)))
        {
            if (tag is null || declared is { IsDefined: true } || _symbols.AtFileScope)
            {
                ReportRedefinition(enumType, typeItem, again: declared is { IsDefined: true });
                return enumType;
            }
            // As for a struct (DefineAggregate): the same words as in a scope around this one, which mean something else here.
            enumType = new CType.Enum(BlockTypeName(tag), underlying);
            foreach (var sym in enumerators) { sym.Type = enumType; }
        }
        if (declared is not null)
        {
            declared.Type = enumType;
            Complete(declared, typeItem);
        }
        _enumTypes[enumType.Name] = enumType;
        AddEnumDef(enumType.Name, underlying, members);
        if (baseType is not null) { _fixedEnums.Add(enumType.Name); }
        else if (!packed && !values.Exists(v => v < 0)) { _unsignedToGcc.Add(enumType.Name); }
        return enumType;
    }

    /// <summary>The enums that say which type carries them (C23 6.7.2.2), which is the type of their constants too.</summary>
    private readonly HashSet<string> _fixedEnums = new(StringComparer.Ordinal);

    /// <summary>The enums that gcc carries by <c>unsigned int</c>: no enumerator is negative, and nothing says the type.</summary>
    private readonly HashSet<string> _unsignedToGcc = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="type"/> is the integer type that gcc carries <paramref name="e"/> by, which it is compatible with
    /// (C11 6.7.2.2p4). <c>_Generic</c> goes by it, since a program can ask there which type it is. Everywhere else an enum without a
    /// type of its own is an <c>int</c>.</summary>
    private bool CarriesToGcc(CType.Enum e, CType type) => type.Equals(_unsignedToGcc.Contains(e.Name) ? CType.UInt : e.Underlying.Unqualified);

    /// <summary>The smallest integer type that holds every one of an enum's values, unsigned
    /// when none is negative (gcc's choice for a <c>packed</c> enum).</summary>
    private static CType SmallestIntegerFor(IReadOnlyList<long> values)
    {
        long min = 0, max = 0;
        foreach (var v in values)
        {
            min = Math.Min(min, v);
            max = Math.Max(max, v);
        }
        if (min >= 0)
        {
            return max <= byte.MaxValue ? CType.UChar : max <= ushort.MaxValue ? CType.UShort : max <= uint.MaxValue ? CType.UInt : CType.ULong;
        }
        return min >= sbyte.MinValue && max <= sbyte.MaxValue ? CType.SChar
            : min >= short.MinValue && max <= short.MaxValue ? CType.Short
            : min >= int.MinValue && max <= int.MaxValue ? CType.Int : CType.Long;
    }

    // ---- declarations without declarators --------------------------------

    /// <summary>Whether a type specifier declares something on its own: a tag
    /// (defined or forward-declared) or enumeration constants. An untagged struct or
    /// union definition (a null tag) declares neither.</summary>
    private static bool DeclaresTag(Item typeItem) => typeItem.Content switch
    {
        C.TypeStruct or C.TypeUnion or C.TypeEnum
            or C.TypeStructDef { Arg2: not null } or C.TypeUnionDef { Arg2: not null }
            or C.EnumSpecifier => true,
        C.TypeDeclSpec q => DeclaresTag(q.Arg1),
        C.TypeDeclSpecPost q => DeclaresTag(q.Arg0),
        C.TypeConstPre q => DeclaresTag(q.Arg1),
        C.TypeConstPost q => DeclaresTag(q.Arg0),
        C.TypeVolatile q => DeclaresTag(q.Arg1),
        C.TypeVolatilePost q => DeclaresTag(q.Arg0),
        _ => false,
    };

    /// <summary>A declaration with no declarators (<c>struct Node { … };</c>,
    /// <c>struct Node;</c>, <c>enum { A, B };</c>): resolving its type defines what it
    /// declares. One that declares nothing gets gcc's warnings.</summary>
    private void BuildTagDecl(Item typeItem)
    {
        CheckDeclSpecs(typeItem);
        var core = typeItem;
        while (core.Content is C.TypeDeclSpec or C.TypeDeclSpecPost)
        {
            core = core.Content switch { C.TypeDeclSpec pre => pre.Arg1, C.TypeDeclSpecPost post => post.Arg0, _ => core };
        }
        // `struct T;` is the one mention that declares the tag for its scope even if one around it has it (C11 6.7.2.3p7).
        var (forward, kind) = core.Content switch
        {
            C.TypeStruct s => (s.Arg2, TagKind.Struct),
            C.TypeUnion u => (u.Arg2, TagKind.Union),
            _ => (null, default),
        };
        if (forward is not null && _symbols.InnermostTag(Tok(forward)) is null) { DeclareTag(Tok(forward), kind, byMention: false); }
        ResolveType(typeItem);
        // Attributes before the keyword belong to the declared objects, and there are none.
        var specs = Merge(SpecifierLayout(typeItem), _pendingLayout);
        WarnPackedIgnored(specs, typeItem);
        if (specs.Align > 0) { WarnLayout(typeItem, "'aligned' attribute ignored"); }
        if (core.Content is C.TypeStructDef { Arg2: null } or C.TypeUnionDef { Arg2: null })
        {
            Diagnostics.Add(new Diagnostic(Severity.Warning, "unnamed struct/union that defines no instances", SrcPos.From(typeItem), _file));
            return;
        }
        if (!DeclaresTag(core))
        {
            Diagnostics.Add(new Diagnostic(Severity.Warning, "useless type name in empty declaration", SrcPos.From(typeItem), _file));
            return;
        }
        // A declaration that declares only a tag has no object for a specifier to
        // apply to (C11 6.7p2); gcc's diagnostics.
        foreach (var s in DeclSpecsOf(typeItem))
        {
            var (severity, msg) = s.Kw switch
            {
                SpecKw.Inline or SpecKw.Noreturn => (Severity.Error, $"'{Spelling(s.Kw)}' in empty declaration"),
                SpecKw.ThreadLocal or SpecKw.Constexpr => (Severity.Warning, $"useless '{Spelling(s.Kw)}' in empty declaration"),
                _ => (Severity.Warning, "useless storage class specifier in empty declaration"),
            };
            Diagnostics.Add(new Diagnostic(severity, msg, SrcPos.From(s.At), _file));
        }
    }

    // ---- what a file declares, before it is bound ------------------------

    /// <summary>The types that the declarations <paramref name="topLevel"/> of a file declare at file scope, and the enumerators
    /// and typedefs that a type can depend on. A tag defined in a member list has the scope that the struct is in.</summary>
    private List<ProgramTypes.Declared> TypesDeclaredBy(List<Item> topLevel)
    {
        var found = new List<ProgramTypes.Declared>();
        void Found(TagKind? kind, string name, Item at, Fp text) => found.Add(new(new(kind, name), text, at.Position.Line >= SrcPos.SyntheticLineBase));

        // Whether the declaration's declarators name types or constants.
        bool Specifiers(Item it)
        {
            var names = false;
            while (true)
            {
                switch (it.Content)
                {
                    case C.TypeDeclSpec t: names |= t.Arg0.Content is C.SpecTypedef or C.SpecConstexpr; it = t.Arg1; break;
                    case C.TypeDeclSpecPost t: names |= t.Arg1.Content is C.SpecTypedef or C.SpecConstexpr; it = t.Arg0; break;
                    case C.TypeConstPre t: it = t.Arg1; break;
                    case C.TypeConstPost t: it = t.Arg0; break;
                    case C.TypeVolatile t: it = t.Arg1; break;
                    case C.TypeVolatilePost t: it = t.Arg0; break;
                    case C.TypeAtomic t: it = t.Arg1; break;
                    case C.TypeAlignasType t: it = t.Arg4; break;
                    case C.TypeAlignasExpr t: it = t.Arg4; break;
                    case C.TypeStructDef t: Definition(TagKind.Struct, t.Arg2, it); Members(t.Arg4); return names;
                    case C.TypeUnionDef t: Definition(TagKind.Union, t.Arg2, it); Members(t.Arg4); return names;
                    case C.EnumSpecifier t: Definition(TagKind.Enum, t.Arg2, it); Enumerators(t.Arg5, Fingerprints.Of(it)); return names;
                    default: return names;
                }
            }
        }
        void Definition(TagKind kind, Item? tag, Item it)
        {
            if (OptTok(tag) is { } name) { Found(kind, name, it, Fingerprints.Of(it)); }
        }
        void Members(Item it)
        {
            switch (it.Content)
            {
                case C.MembersCons c: Members(c.Arg0); Members(c.Arg1); break;
                case C.MembersOne o: Members(o.Arg0); break;
                case C.StructMemberList m: Specifiers(m.Arg0); break;
                case C.MemberTagDecl m: Specifiers(m.Arg0); break;
            }
        }
        void Enumerators(Item it, Fp text)
        {
            switch (it.Content)
            {
                case C.EnumListCons c: Enumerators(c.Arg0, text); Enumerators(c.Arg2, text); break;
                case C.EnumListOne o: Enumerators(o.Arg0, text); break;
                case C.EnumListTrail t: Enumerators(t.Arg0, text); break;
                case C.EnumItem e: Found(null, Tok(e.Arg0), e.Arg0, text); break;
                case C.EnumItemInit e: Found(null, Tok(e.Arg0), e.Arg0, text); break;
            }
        }
        void Declarators(Item it, Fp text)
        {
            switch (it.Content)
            {
                case C.InitDeclaratorListCons c: Declarators(c.Arg0, text); Declarators(c.Arg3, text); break;
                case C.InitDeclaratorListOne o: Declarators(o.Arg0, text); break;
                case C.InitDeclarator d: Declarator(d.Arg0); break;
                case C.InitDeclaratorInit d: Declarator(d.Arg0); break;
            }
            void Declarator(Item d) { if (DeclaredName(d) is { } name) { Found(null, Tok(name), name, text); } }
        }
        foreach (var top in topLevel)
        {
            var it = top;
            while (it.Content is C.AttrFn a) { it = a.Arg4; }
            switch (it.Content)
            {
                case C.TagDecl t: Specifiers(t.Arg0); break;
                case C.FuncDef f: Specifiers(FnSigType(f.Arg0)); break;
                case C.GlobalDeclList g when Specifiers(g.Arg0): Declarators(g.Arg1, Fingerprints.Of(it)); break;
            }
        }
        return found;
    }

    // ---- conversions -----------------------------------------------------

    /// <summary>A struct or union converts to no other, not even to one with the same tag from another scope (C11 6.5.16.1p1);
    /// gcc's errors. <paramref name="context"/>: see <see cref="CheckConversion"/>.</summary>
    private void CheckSameStruct(CExpr value, CType target, SrcPos pos, string context)
    {
        if (target.Unqualified is not CType.Named to || value.Type.Unqualified is not CType.Named from || to.Name == from.Name
            || !_structFields.ContainsKey(to.Name) || !_structFields.ContainsKey(from.Name))
        {
            return;
        }
        var (wanted, given) = (SpelledType(to), SpelledType(from));
        ReportError(context switch
        {
            "assignment" => $"incompatible types when assigning to type '{wanted}' from type '{given}'",
            "initialization" => $"incompatible types when initializing type '{wanted}' using type '{given}'",
            "return" => $"incompatible types when returning type '{given}' but '{wanted}' was expected",
            _ => $"incompatible types when {context}, '{wanted}' from '{given}'",
        }, pos);
    }

    // ---- messages --------------------------------------------------------

    /// <summary>The kind of the tag that each type has.</summary>
    private readonly Dictionary<string, TagKind> _tagKinds = new(StringComparer.Ordinal);

    /// <summary><paramref name="t"/> as C spells it, for a message: <c>const char *</c>, <c>int (*)[3]</c>.</summary>
    private string SpelledType(CType t)
    {
        return Around(t, "");

        // As in a declaration, what a type is derived from stands around what it is: `inner` is the part inside.
        string Around(CType type, string inner) => type switch
        {
            CType.Pointer p => Around(p.Pointee, Inside(p, inner) is var star && p.Pointee.Unqualified is CType.Array ? $"({star})" : star),
            CType.Array a => Around(a.Element, $"{inner}[{a.Count?.ToString(System.Globalization.CultureInfo.InvariantCulture)}]"),
            CType.Func f => Around(f.Return, $"{(f.IsFunctionType ? inner : $"({Inside(f, inner)})")}({Parameters(f)})"),
            _ => $"{Qualifiers(type)}{Name(type)}{(inner.Length == 0 || inner[0] == '[' ? "" : " ")}{inner}",
        };
        static string Inside(CType pointer, string inner) => $"*{Qualifiers(pointer)}{inner}".TrimEnd();
        static string Qualifiers(CType type) => (type.IsConst ? "const " : "") + (type.IsVolatile ? "volatile " : "") + (type.IsAtomic ? "_Atomic " : "");
        string Parameters(CType.Func f) => f.NoPrototype ? "" : f.Params.Count == 0 && !f.Variadic ? "void"
            : string.Join(", ", f.Params.Select(SpelledType).Concat(f.Variadic ? ["..."] : Array.Empty<string>()));
        string Name(CType type) => type.Unqualified switch
        {
            CType.Named n when IsUntagged(n.Name) => $"{KindOf(n)} <anonymous>",
            CType.Named n when _tagKinds.TryGetValue(n.Name, out var kind) => (kind == TagKind.Union ? "union " : "struct ") + _types.CName(n.Name),
            CType.Named { Name: not RuntimeTypeNames.VaList } n => _types.CName(n.Name),
            CType.Enum e => "enum " + _types.CName(e.Name),
            CType.ComplexType => "double _Complex",
            var other => other.Describe(),
        };
    }

    /// <summary>Collect an error at <paramref name="at"/>. The build fails once everything is bound.</summary>
    private void ReportError(string message, Item at) => ReportError(message, SrcPos.From(at));

    /// <inheritdoc cref="ReportError(string, Item)"/>
    private void ReportError(string message, SrcPos pos)
    {
        var error = new Diagnostic(Severity.Error, message, pos, _file);
        // Some expressions are bound twice, like the bound of a variable-length array.
        if (!Diagnostics.Contains(error)) { Diagnostics.Add(error); }
    }

    /// <summary>The name the IR has for the struct, union or enum <paramref name="t"/>.</summary>
    private static string NameOfType(CType t) => t switch
    {
        CType.Named n => n.Name,
        CType.Enum e => e.Name,
        _ => throw new IrUnsupportedException("a tag without a type of its own"),
    };
}
