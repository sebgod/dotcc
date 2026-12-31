#nullable enable

using System;
using System.Collections.Generic;

namespace DotCC.Ir;

/// <summary>A source location, carried on IR nodes for diagnostics.</summary>
public readonly record struct SrcPos(int Line, int Column)
{
    /// <summary>
    /// Line numbers at or above this base belong to a synthetic system header's
    /// reserved band: the <c>#include</c> sub-lexer starts an embedded header here
    /// (via <c>BytesLexer</c>'s <c>initialLine</c>) so every prototype it declares is
    /// distinguishable by position from the user's translation unit. Far above any
    /// real source-line count (~1.05M), so a band line never collides with a user line.
    /// </summary>
    public const int SyntheticLineBase = 1 << 20;

    /// <summary>True if this position lies in the synthetic-header band — i.e. the
    /// token came from one of dotcc's embedded system headers, not user source.</summary>
    public bool IsSystemHeader => Line >= SyntheticLineBase;

    public static SrcPos From(global::LALR.CC.LexicalGrammar.Item it) =>
        new(it.Position.Line, it.Position.Column);

    /// <summary>
    /// Render a line number for a user-facing diagnostic, masking the synthetic band
    /// so a message never prints a 1048576-based number: a band line shows as
    /// <c>&lt;system header&gt;:N</c> (N = 1-based line within that header).
    /// </summary>
    public static string DescribeLine(int line) =>
        line >= SyntheticLineBase ? $"<system header>:{line - SyntheticLineBase + 1}" : $"{line}";

    public override string ToString() =>
        Line >= SyntheticLineBase ? $"<system header>:{Line - SyntheticLineBase + 1}:{Column}" : $"{Line}:{Column}";
}

/// <summary>What a <see cref="Symbol"/> names.</summary>
public enum SymKind { Var, Param, Func, EnumConst, Typedef, Field }

/// <summary>C storage class. Drives linkage + where codegen places the symbol
/// (a file-scope <c>static</c> field, a function-static global, a local).</summary>
public enum Storage { None, Auto, Static, Extern, Register, Typedef }

/// <summary>
/// A resolved name. Replaces the legacy emitter's ~dozen parallel side-tables
/// (<c>_localTypes</c>/<c>_globalTypes</c>/<c>_fnStatics</c>/<c>_localNames</c>/…)
/// with a single typed record. <see cref="TargetName"/> is the identifier the
/// backend actually prints — escaped and (where the target forbids shadowing)
/// uniquified by the injected <see cref="INameLegalizer"/> — while
/// <see cref="Name"/> stays the raw source spelling for lookups.
/// </summary>
public sealed class Symbol
{
    public required string Name { get; init; }
    public required SymKind Kind { get; init; }
    /// <summary>The resolved C type. Settable so a post-build IR pass can retype a
    /// symbol — the malloc→stack-value peephole demotes a <c>T*</c> local to the
    /// value type <c>T</c> in place, so every shared <see cref="VarRef"/> sees it.</summary>
    public required CType Type { get; set; }
    public Storage Storage { get; init; } = Storage.None;
    /// <summary>For an <see cref="SymKind.EnumConst"/> or a C23 <c>constexpr</c>
    /// object (<see cref="IsConstexpr"/>): its integer value. C enums lower to plain
    /// integer constants (dotcc emits the literal value at each use), sidestepping
    /// C#'s enum-arithmetic restrictions; a constexpr binds it after its initializer
    /// is built + folded (hence settable), so the name resolves in every ICE
    /// position via <c>ConstEval</c>.</summary>
    public long ConstValue { get; set; }
    /// <summary>The identifier the backend emits (set by
    /// <see cref="SymbolTable.Declare"/> via the target's <see cref="INameLegalizer"/>:
    /// escaped, and uniquified when the target forbids shadowing).</summary>
    public string TargetName { get; set; } = "";
    /// <summary>True for a file-scope (global) symbol — codegen emits it as a
    /// <c>DotCcGlobals</c> field rather than a block local.</summary>
    public bool IsGlobal { get; init; }

    /// <summary>True for a name only its own translation unit can reach: one with internal
    /// linkage (a <c>static</c> function or file-scope object, C11 6.2.2p3) or a function-scope
    /// <c>static</c>'s backing field. Every unit has its own, whatever another one's are called
    /// (<see cref="IrModule.LinkNames"/>).</summary>
    public bool IsTuLocal { get; set; }

    /// <summary>True when this symbol was declared in one of dotcc's synthetic system
    /// headers (detected via the reserved line band — see <see cref="SrcPos.SyntheticLineBase"/>).
    /// A proto-only function with this set is runtime-provided (libc, surfaced by
    /// <c>using static DotCC.Libc.Libc</c>), so import mode never treats it as an <c>-l</c> candidate;
    /// a user-declared proto (band-free) IS importable.</summary>
    public bool FromSystemHeader { get; init; }

    /// <summary>True for a function or an object of the C library that dotcc refers to by itself, where the source names
    /// nothing: the <c>fprintf</c> and the <c>stderr</c> of zig's <c>std.debug.print</c>. The program may have one of that
    /// name too, so a back end that finds the program's names first says which it means (GH #644).</summary>
    public bool IsCompilersOwn { get; init; }

    /// <summary>The target-neutral C-level fact that this object's address is taken
    /// (<c>&amp;x</c>) somewhere — set for any var or param at the single site every
    /// <c>&amp;</c> node is built (<see cref="IrBuilder"/>). A pure semantic flag; each
    /// backend decides what it implies. The C# backend stores an address-taken pointer
    /// <em>global</em> as <c>nint</c> (see <c>CSharpBackend.NintStorage</c>); the wat backend
    /// gives any address-taken local/param a linear-memory frame slot.</summary>
    public bool AddressTaken { get; set; }

    /// <summary>For an object that a file declares <c>extern</c> with a type of that file's own (<see cref="ProgramTypes"/>): the
    /// type it is defined with. Null for any other.</summary>
    internal CType? DefinedType { get; set; }

    /// <summary>The number of elements of a variable-length array, as an expression that may be read again without
    /// running the bound again: a constant only C# can compute, or the hidden local that holds the bound's value.
    /// <c>sizeof</c> multiplies it by the element's size (C11 6.5.3.4p2). Null for every other symbol.</summary>
    public CExpr? VlaCount { get; init; }

    /// <summary>True for a variable-length array, whose symbol is typed as the pointer to its elements
    /// (<see cref="IrBuilder"/> declares it so) and so cannot be told from a pointer by its type: <c>&amp;</c> of it is the
    /// array's own pointer, not the address of a variable that holds it.</summary>
    public bool IsVla => VlaCount is not null;

    /// <summary>True when the function is declared to never return to its caller —
    /// the C11 <c>_Noreturn</c> specifier, its C23 <c>noreturn</c> spelling, or the
    /// C23 <c>[[noreturn]]</c> attribute (any declaration marks the shared symbol).
    /// The C# backend surfaces it as
    /// <c>[System.Diagnostics.CodeAnalysis.DoesNotReturn]</c> on the emitted method.</summary>
    public bool IsNoReturn { get; set; }

    /// <summary>The priority of a function declared <c>[[gnu::constructor]]</c> (or
    /// <c>[[gnu::constructor(N)]]</c>), which the program runs before <c>main</c>: N, or 65536
    /// for none, which GCC runs after every one with a priority. Null for any other function.
    /// Any declaration marks the shared symbol; the definition puts it on
    /// <see cref="IrModule.Constructors"/>.</summary>
    public int? ConstructorPriority { get; set; }

    /// <summary>True when the function is declared <c>inline</c> (C99; any
    /// declaration marks the shared symbol). The C# backend surfaces it as
    /// <c>[MethodImpl(MethodImplOptions.AggressiveInlining)]</c> — a real JIT
    /// hint, the faithful lowering of C's "please inline this".</summary>
    public bool IsInline { get; set; }

    /// <summary>True when the object has THREAD storage duration — C11
    /// <c>_Thread_local</c> (C23 <c>thread_local</c>) or Zig <c>threadlocal var</c>.
    /// The C# backend emits <c>[ThreadStatic]</c> on the global's field. Constraint
    /// (enforced at build time): only a zero/default initializer — a .NET
    /// [ThreadStatic] initializer would run on the first thread only, breaking C's
    /// "every thread starts at the initial value".</summary>
    public bool IsThreadLocal { get; init; }

    /// <summary>True for a C23 <c>constexpr</c> object declaration. The symbol's
    /// <see cref="Type"/> is const-qualified (writes reject via the standard
    /// const-correctness error) and <see cref="ConstValue"/> holds the folded
    /// initializer, which <c>ConstEval</c> substitutes at every use in a constant
    /// expression — the emitted C# stays an ordinary field/local (reads and
    /// <c>&amp;</c> work; runtime behavior is identical).</summary>
    public bool IsConstexpr { get; init; }

    /// <summary>Non-null when the function carries the C23 <c>[[nodiscard]]</c> /
    /// <c>[[nodiscard("reason")]]</c> attribute — the decoded reason, or <c>""</c> for
    /// the message-less form. Unlike the others this drives no C# attribute (the BCL
    /// has no must-use-result marker); instead <see cref="IrBuilder"/> emits a
    /// gcc-shaped warning when a call's non-void result is discarded in statement
    /// position (a <c>(void)</c> cast suppresses it, as in C).</summary>
    public string? Nodiscard { get; set; }

    /// <summary>Whether <see cref="Nodiscard"/> was written as GNU's
    /// <c>warn_unused_result</c>, which the discard warning names.</summary>
    public bool WarnUnusedResult { get; set; }

    /// <summary>Non-null when the function carries the C23 <c>[[deprecated]]</c> /
    /// <c>[[deprecated("msg")]]</c> attribute — the decoded message, or <c>""</c> for
    /// the message-less form. The C# backend surfaces it as <c>[System.Obsolete(…)]</c>,
    /// so the .NET build of the emitted program warns at call sites the way a C
    /// compiler warns on a call to a deprecated function.</summary>
    public string? Deprecated { get; set; }
}

/// <summary>What a C tag stands for: tags of all three kinds share one name space (C11 6.2.3).</summary>
internal enum TagKind { Struct, Union, Enum }

/// <summary>A struct, union or enum tag where it is in scope (C11 6.7.2.3).</summary>
internal sealed class Tag
{
    internal required TagKind Kind { get; init; }

    /// <summary>The type, a <see cref="CType.Named"/>, or for an enum its <see cref="CType.Enum"/>.</summary>
    internal required CType Type { get; set; }

    /// <summary>Whether the scope has the type's definition by now. Until then the type is incomplete, and one in the same scope
    /// completes it.</summary>
    internal bool IsDefined { get; set; }

    /// <summary>The fingerprint of the definition.</summary>
    internal DotCC.Frontends.ParseFingerprints.Fp Text { get; set; }
}

/// <summary>
/// Lexically-scoped symbol table, of one translation unit at a time (<see cref="BeginUnit"/>). Owns name
/// resolution (<see cref="Resolve"/>) and the shadow alpha-rename, but only the
/// neutral MECHANISM: it tracks the identifiers used in the current function and,
/// when the injected <see cref="INameLegalizer"/> says the target forbids
/// shadowing (C# — CS0136; C does not), uniquifies a colliding local. The escape
/// rule, the shadow rule, and the uniquified spelling are all the legalizer's
/// POLICY. The rename rides only <see cref="Symbol.TargetName"/>; all lookups stay
/// keyed by the raw source name.
/// </summary>
public sealed class SymbolTable
{
    /// <summary>One open scope: the symbols declared in it, and the changes to a front end's own name maps that last
    /// as long as it does (<see cref="TieToScope"/>).</summary>
    internal sealed class Scope
    {
        internal Dictionary<string, Symbol> Names { get; } = new(StringComparer.Ordinal);
        internal List<Action>? Swaps { get; set; }

        /// <summary>The struct, union and enum tags declared in the scope.</summary>
        internal Dictionary<string, Tag>? Tags { get; set; }

        /// <summary>Whether this is the scope of a parameter list (C11 6.2.1p4).</summary>
        internal bool IsParameterList { get; init; }

        /// <summary>The emitted names of the functions and file-scope objects used in this scope so far, or in one inside it.
        /// C's local begins where it is declared, and before that the name means the global one; C#'s has the whole block.</summary>
        internal HashSet<string>? GlobalsUsed { get; set; }

        /// <summary>Undo this scope's tied changes, the latest first.</summary>
        internal void Undo()
        {
            if (Swaps is not { } swaps) { return; }
            for (var i = swaps.Count - 1; i >= 0; i--) { swaps[i](); }
        }

        /// <summary>Make the changes <see cref="Undo"/> undid again, in the order they were first made.</summary>
        internal void Redo()
        {
            foreach (var swap in Swaps ?? []) { swap(); }
        }
    }

    private readonly List<Scope> _scopes = new();
    // Identifiers already emitted in the CURRENT function — drives uniquification.
    private readonly HashSet<string> _usedNames = new(StringComparer.Ordinal);
    // The target's identifier policy (escape + shadow rule), always injected by
    // the caller — which backend's policy applies is the COMPILER's decision
    // (Compiler.BuildIr), so the neutral IR namespace never references a
    // concrete backend. The mechanism below stays target-neutral.
    private readonly INameLegalizer _names;

    /// <summary>What the program calls a file-scope name of this unit, where that is not the name itself: a language
    /// whose units keep their names to themselves shares one emitted class (<see cref="Frontends.ZigRootUnit"/>).</summary>
    private readonly System.Func<string, string>? _fileScopeName;

    /// <summary>The symbols <see cref="_fileScopeName"/> gave a name of their own.</summary>
    internal List<Symbol> Qualified { get; } = new();

    /// <summary>Construct over a specific identifier policy. Internal because the
    /// policy type is a backend detail.</summary>
    internal SymbolTable(INameLegalizer names, HashSet<string> blockNames, System.Func<string, string>? fileScopeName = null)
    {
        BlockNames = blockNames;
        _names = names;
        _fileScopeName = fileScopeName;
        _scopes.Add(new Scope()); // file scope
    }

    /// <summary>Escape a raw source name to a legal target identifier via the
    /// active policy — for a symbol the builder names itself (a function-static
    /// local's program-unique backing field) rather than through <see cref="Declare"/>.</summary>
    public string Escape(string rawName) => _names.Escape(rawName);

    /// <summary>Begin another translation unit. Its file scope is its own (C11 6.2.1p4): a name that only an earlier unit
    /// declared means nothing in it.</summary>
    internal void BeginUnit()
    {
        TruncateScopes(1);
        _scopes[0] = new Scope();
    }

    /// <summary>What <paramref name="name"/> means at file scope, whatever hides it in a block, or null.</summary>
    internal Symbol? AtFile(string name) => _scopes[0].Names.GetValueOrDefault(name);

    /// <summary>How many names the file scope has.</summary>
    internal int FileScopeCount => _scopes[0].Names.Count;

    /// <summary>The names a piece of the program looked up that no block declares, with what they mean at file scope: a name's
    /// symbol (null: nothing the table has), a tag's type.</summary>
    internal sealed class Lookups
    {
        internal Dictionary<string, Symbol?> Names { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, Tag> Tags { get; } = new(StringComparer.Ordinal);
    }

    private Lookups? _lookups;

    /// <summary>Run <paramref name="bind"/> and return what it looked up at file scope.</summary>
    internal Lookups Recorded(Action bind)
    {
        var (outer, own) = (_lookups, new Lookups());
        _lookups = own;
        try { bind(); }
        finally { _lookups = outer; }
        if (outer is not null)
        {
            foreach (var (name, meaning) in own.Names) { outer.Names.TryAdd(name, meaning); }
            foreach (var (name, meaning) in own.Tags) { outer.Tags.TryAdd(name, meaning); }
        }
        return own;
    }

    /// <summary>The emitted names of every function's parameters and locals so far (<see cref="IrModule.BlockNames"/>).</summary>
    internal HashSet<string> BlockNames { get; }

    /// <summary>The scope that is open now, the innermost: another one after any <see cref="EnterScope"/>.</summary>
    internal Scope Innermost => _scopes[^1];

    public void EnterScope() => _scopes.Add(new Scope());
    public void ExitScope() { if (_scopes.Count > 1) { CloseInnermost(); } }

    /// <summary>Open the scope of a parameter list. Of a function's definition it goes on in the body: close it, and open it
    /// again there (<see cref="EnterScope(Scope)"/>).</summary>
    internal Scope EnterParameterList()
    {
        var scope = new Scope { IsParameterList = true };
        _scopes.Add(scope);
        return scope;
    }

    /// <summary>Open <paramref name="scope"/>, closed before, again.</summary>
    internal void EnterScope(Scope scope)
    {
        _scopes.Add(scope);
        scope.Redo();
    }

    /// <summary>Whether a block is open: what is bound now is in a function, and not in the parameter list of a declaration at file
    /// scope.</summary>
    internal bool InBlock => _scopes.FindIndex(1, s => !s.IsParameterList) > 0;

    /// <summary>Close the innermost scope, undoing what was tied to it.</summary>
    private void CloseInnermost()
    {
        var scope = _scopes[^1];
        _scopes.RemoveAt(_scopes.Count - 1);
        if (scope.GlobalsUsed is { } used && !AtFileScope) { (_scopes[^1].GlobalsUsed ??= new(StringComparer.Ordinal)).UnionWith(used); }
        scope.Undo();
    }

    /// <summary>Tie a change a front end made to a name map of its own to the innermost scope, so it is undone when that
    /// scope closes and set aside while the function is (<see cref="SuspendFunction"/>). <paramref name="swap"/> exchanges
    /// the map's entry with the one it replaced, so running it twice changes nothing. At file scope nothing is tied: a
    /// file-scope name stays.</summary>
    internal void TieToScope(Action swap)
    {
        if (!AtFileScope) { (_scopes[^1].Swaps ??= new List<Action>()).Add(swap); }
    }

    /// <summary>Is <paramref name="name"/> declared in a scope opened after the table had <paramref name="depth"/> of them?
    /// Such a symbol hides what the name meant out there.</summary>
    internal bool IsDeclaredInside(string name, int depth)
    {
        for (var i = _scopes.Count - 1; i >= depth; i--)
        {
            if (_scopes[i].Names.ContainsKey(name)) { return true; }
        }
        return false;
    }

    /// <summary>How many scopes are open (the global one included), for <see cref="TruncateScopes"/>.</summary>
    internal int Depth => _scopes.Count;

    /// <summary>Close every scope opened past <paramref name="depth"/> (never the global one): what a body abandoned
    /// part-way left open.</summary>
    internal void TruncateScopes(int depth)
    {
        while (_scopes.Count > System.Math.Max(depth, 1)) { CloseInnermost(); }
    }

    /// <summary>Begin a function body: reset the per-function used-name set so
    /// renames are scoped to the function (two functions can each have a local
    /// <c>i</c>).</summary>
    public void BeginFunction() => _usedNames.Clear();

    /// <summary>Treat <paramref name="name"/> as already used in the current function, so a block local declared
    /// with it is uniquified: an identifier the body must still reach by that name (a function of another unit it
    /// calls, which a same-named C# local would shadow for the whole block).</summary>
    internal void Reserve(string name) => _usedNames.Add(name);

    /// <summary>A function's lowering, set aside while another body lowers in the middle of it: its
    /// block scopes (everything above file scope, with what is tied to them) and its used names.</summary>
    internal sealed record SuspendedFunction(List<Scope> Scopes, string[] UsedNames);

    /// <summary>Set the current function aside so a nested body lowers against file scope only, with its
    /// own used names (the Zig comptime engine lowers a callee on demand). Undone by
    /// <see cref="ResumeFunction"/>.</summary>
    internal SuspendedFunction SuspendFunction()
    {
        var scopes = _scopes.GetRange(1, _scopes.Count - 1);
        TruncateScopes(1);
        var used = _usedNames.ToArray();
        _usedNames.Clear();
        return new SuspendedFunction(scopes, used);
    }

    /// <summary>Put back a function <see cref="SuspendFunction"/> set aside, dropping whatever the nested
    /// body left above file scope.</summary>
    internal void ResumeFunction(SuspendedFunction saved)
    {
        TruncateScopes(1);
        foreach (var scope in saved.Scopes)
        {
            _scopes.Add(scope);
            scope.Redo();
        }
        _usedNames.Clear();
        _usedNames.UnionWith(saved.UsedNames);
    }

    public bool AtFileScope => _scopes.Count == 1;

    /// <summary>Declare a symbol in the innermost scope, computing its
    /// <see cref="Symbol.TargetName"/> via the target's <see cref="INameLegalizer"/>.
    /// File-scope symbols and params keep their escaped name; when the target forbids
    /// shadowing, a block local that collides with an identifier already used in the
    /// function is uniquified.</summary>
    public Symbol Declare(Symbol sym)
    {
        // An `extern` declaration names something another unit or the runtime defines, by the name it has there.
        var name = sym is { IsGlobal: true, FromSystemHeader: false } && _fileScopeName is { } own ? own(sym.Name) : sym.Name;
        if (name != sym.Name) { Qualified.Add(sym); }
        var escaped = _names.Escape(name);
        if (AtFileScope || sym.Kind is SymKind.Func or SymKind.Param)
        {
            sym.TargetName = escaped;
        }
        else
        {
            var emitted = escaped;
            if (_names.ForbidsShadowing && IsUsed(emitted))
            {
                var k = 1;
                while (IsUsed(emitted = _names.Uniquify(escaped, k))) { k++; }
            }
            sym.TargetName = emitted;
        }
        if (!AtFileScope) { BlockNames.Add(sym.TargetName); }
        _usedNames.Add(sym.TargetName);
        _scopes[^1].Names[sym.Name] = sym;
        return sym;

        bool IsUsed(string name) => _usedNames.Contains(name) || _scopes[^1].GlobalsUsed is { } globals && globals.Contains(name);
    }

    /// <summary>Give a target name to a symbol no source name reaches: zig's unnamed <c>_</c> parameter, of which one
    /// function may have several (GH #381). The name is unique in the function and never the bare <c>_</c>, which C# would
    /// read as this parameter in an emitted discard (<c>_ = x</c>). Declare the function's named parameters first: they
    /// keep their own spelling, so this has to find one that is free.</summary>
    public Symbol DeclareUnnamed(Symbol sym)
    {
        var k = 1;
        while (!_usedNames.Add(sym.TargetName = _names.Uniquify("_", k))) { k++; }
        return sym;
    }

    /// <summary>Register a symbol whose <see cref="Symbol.TargetName"/> is already
    /// set, in the innermost scope, WITHOUT recomputing it — for a function-scope
    /// <c>static</c> local, whose backing field is named (and made program-unique)
    /// by the builder, not by the per-function rename here.</summary>
    public Symbol DeclareAlias(Symbol sym)
    {
        _usedNames.Add(sym.TargetName);
        _scopes[^1].Names[sym.Name] = sym;
        return sym;
    }

    /// <summary>Resolve a raw C name innermost → outermost, or null if unbound.</summary>
    public Symbol? Resolve(string name)
    {
        for (var i = _scopes.Count - 1; i > 0; i--)
        {
            if (_scopes[i].Names.TryGetValue(name, out var s)) { return s; }
        }
        var atFile = AtFile(name);
        _lookups?.Names.TryAdd(name, atFile);
        if (atFile is { Kind: SymKind.Func or SymKind.Var } && !AtFileScope) { (_scopes[^1].GlobalsUsed ??= new(StringComparer.Ordinal)).Add(atFile.TargetName); }
        return atFile;
    }

    // ---- tags ------------------------------------------------------------

    /// <summary>What the tag <paramref name="name"/> means here, or null for one that nothing in scope declares.</summary>
    internal Tag? ResolveTag(string name)
    {
        for (var i = _scopes.Count - 1; i > 0; i--)
        {
            if (_scopes[i].Tags is { } tags && tags.TryGetValue(name, out var tag)) { return tag; }
        }
        if (_scopes[0].Tags?.GetValueOrDefault(name) is not { } atFile) { return null; }
        _lookups?.Tags.TryAdd(name, atFile);
        return atFile;
    }

    /// <summary>What the innermost scope itself declares <paramref name="name"/> to be, or null.</summary>
    internal Tag? InnermostTag(string name) => _scopes[^1].Tags?.GetValueOrDefault(name);

    /// <summary>Declare a tag in the innermost scope. With <paramref name="byMention"/>, a type specifier only names it. In a
    /// parameter list C would give it that scope, where nothing else could ever have the type, so (as in C++) it goes to the
    /// scope the function is declared in.</summary>
    internal Tag DeclareTag(string name, Tag tag, bool byMention)
    {
        var i = _scopes.Count - 1;
        while (byMention && i > 0 && _scopes[i].IsParameterList) { i--; }
        (_scopes[i].Tags ??= new(StringComparer.Ordinal))[name] = tag;
        if (i == 0) { _lookups?.Tags.TryAdd(name, tag); }
        return tag;
    }

    /// <summary>Whether a tag that <see cref="DeclareTag"/> declares goes to file scope.</summary>
    internal bool TagGoesToFileScope(bool byMention) => AtFileScope || byMention && !InBlock;
}
