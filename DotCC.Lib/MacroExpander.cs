#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using LALR.CC;
using LALR.CC.LexicalGrammar;

namespace DotCC;

/// <summary>
/// An <c>#include</c>'s place in the token stream of the file that holds it: the file it names, still to be read. It is
/// <see cref="CPreprocessor.OnInclude"/>'s answer, and never leaves the <see cref="MacroExpander"/>, which reads the file in
/// its place.
/// </summary>
/// <param name="symbol">The symbol of the directive, so that nothing takes this for a token of the text.</param>
/// <param name="position">Where the directive is.</param>
/// <param name="name">The file's name as the directive spells it, which <c>__FILE__</c> reports in it.</param>
/// <param name="file">The file.</param>
/// <param name="source">Its text.</param>
internal sealed class IncludedFile(int symbol, SourcePosition position, string name, Compiler.IncludeFile file, ReadOnlyMemory<byte> source)
    : Item(symbol, name, position)
{
    public string Name { get; } = name;
    public Compiler.IncludeFile File { get; } = file;
    public ReadOnlyMemory<byte> Source { get; } = source;
}

/// <summary>
/// A token of an included file that was macro-expanded in that file and then read as part of an invocation in the file
/// that includes it (<see cref="MacroExpander"/>). Macro expansion must happen exactly once, against the macro table as it
/// stands at that point, so the engine passes it through untouched. Rescanning it would apply a macro that the header
/// <c>#define</c>s AFTER the token (<c>int Py_Is(PyObject *x, …);</c> followed by <c>#define Py_Is(x, y) …</c>) and would
/// expand again a self-referential call the included file's rescan had already painted blue.
/// </summary>
internal sealed class ExpandedItem : Item
{
    /// <summary>Copy <paramref name="token"/> (symbol, content, position) as an
    /// already-expanded token.</summary>
    public ExpandedItem(Item token) : base(token.ID, token.Content, token.Position) { }
}

/// <summary>
/// The macro-replacement stage of the pipeline, between
/// <see cref="PreprocessorTokenStream"/> (which runs the directives and hands
/// ordinary text through untouched) and <see cref="DialectKeywordRewriter"/>.
/// Every token goes through the shared <see cref="MacroEngine"/>, which replaces
/// object-like and function-like macros alike and reads further tokens from
/// upstream only when a function-like macro name needs its <c>(</c> and
/// arguments.
/// </summary>
/// <remarks>
/// It is also where included files are read. An <c>#include</c> arrives as an <see cref="IncludedFile"/>, and the
/// expander goes on with that file's tokens until they end, then with the includer's. So a file is lexed, its directives
/// run and its macros replaced as its tokens are asked for, each use of a macro while the definition in force at that
/// point is live: chibi's param.c is <c>#define _I(x) … / use(s) / #undef _I</c>. Nothing is collected on the way, which
/// is what an included file cost most.
/// </remarks>
internal sealed class MacroExpander : ISyncIterator<Item>
{
    private readonly CPreprocessor _cpp;
    private readonly MacroEngine _engine;
    private readonly MacroEngine.Source _source;
    private readonly Action<Item> _emit;

    /// <summary>What the last replacement produced and nobody has taken yet.</summary>
    private readonly Queue<Item> _ready = new();

    /// <summary>The files whose <c>#include</c>s are being read, the innermost last.</summary>
    private readonly Stack<ISyncIterator<Item>> _includers = new();

    /// <summary>The file being read.</summary>
    private ISyncIterator<Item> _file;
    private Item? _current;

    /// <summary>Replace macros in <paramref name="unit"/> against
    /// <paramref name="cpp"/>'s macro table.</summary>
    public MacroExpander(ISyncIterator<Item> unit, CPreprocessor cpp)
    {
        _cpp = cpp;
        _engine = cpp.Macros;
        _file = unit;
        _source = new MacroEngine.Source(ReadUpstream);
        _emit = token => _ready.Enqueue(Own(token));
    }

    /// <inheritdoc/>
    public Item Current => _current ?? throw new InvalidOperationException("MoveNext has not returned a token yet");

    /// <inheritdoc/>
    public bool MoveNext()
    {
        while (true)
        {
            if (_ready.TryDequeue(out var ready)) { _current = ready; return true; }
            if (!_file.MoveNext())
            {
                if (_includers.Count == 0) { return false; }
                _file.Dispose();
                _cpp.LeaveInclude();
                _file = _includers.Pop();
                continue;
            }
            var token = _file.Current;
            if (token is IncludedFile included)
            {
                _includers.Push(_file);
                _file = _cpp.EnterInclude(included);
            }
            else if (_engine.MayReplace(token)) { _engine.Run(token, _source, _emit); }
            else { _current = Own(token); return true; }
        }
    }

    /// <summary><paramref name="token"/> for the stages that follow, down to the parser, which writes its state on it: a
    /// copy, when the units of the compile share the token (<see cref="Compiler.IncludeResolver.Lex"/>). What a
    /// replacement made is this unit's already.</summary>
    private Item Own(Item token) =>
        _includers.Count > 0 && _cpp.SharesHeaderTokens && token is not HiddenItem
            ? new Item(token.ID, token.Content, token.Position)
            : token;

    /// <summary>The engine's upstream reader, for a function-like macro's name whose <c>(</c> and arguments are still to
    /// come: the next token of the file. A file included there is read as a whole, since its tokens become part of the
    /// invocation; they are expanded in it already.</summary>
    private bool ReadUpstream([NotNullWhen(true)] out Item? item)
    {
        while (_file.MoveNext())
        {
            item = _file.Current;
            if (item is not IncludedFile included) { return true; }
            var tokens = new List<Item>();
            using (var inside = new MacroExpander(_cpp.EnterInclude(included), _cpp))
            {
                while (inside.MoveNext()) { tokens.Add(new ExpandedItem(inside.Current)); }
            }
            _cpp.LeaveInclude();
            if (tokens.Count == 0) { continue; }
            item = tokens[0];
            tokens.RemoveAt(0);
            _source.PushFront(tokens);
            return true;
        }
        item = null;
        return false;
    }

    /// <inheritdoc/>
    public void Reset() => throw new InvalidOperationException("Resetting is not supported");

    /// <inheritdoc/>
    public bool SupportsResetting => false;

    /// <inheritdoc/>
    public void Dispose()
    {
        _file.Dispose();
        while (_includers.TryPop(out var file)) { file.Dispose(); }
    }
}
