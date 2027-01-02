#nullable enable

using System;
using System.Collections.Generic;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

/// <summary>
/// Where the jumps of a function lead (C11 6.8.1, 6.8.4.2p2, 6.8.6). A <c>goto</c> goes to a label of its function, a <c>break</c> or
/// <c>continue</c> out of the statement around it, and neither a <c>goto</c> nor a <c>switch</c> may go into the scope of a
/// variable-length array from outside: control would not have come past the declaration, which evaluates the length and takes the
/// storage. A <c>goto</c> is checked once the function is bound, with what was in scope at each end.
/// </summary>
internal sealed partial class IrBuilder
{
    /// <summary>The scope of a variable-length array, inside that of the ones declared before it. It starts at the declaration and
    /// ends with the block.</summary>
    private sealed class VlaScope(VlaScope? outer)
    {
        public VlaScope? Outer => outer;
    }

    /// <summary>The statements around the one that is bound: whether a <c>continue</c> has a loop to go on with, whether a case label
    /// has a <c>switch</c>, and where that one is.</summary>
    private readonly record struct Surroundings(bool InLoop, bool InSwitch, VlaScope? AtSwitch);

    private VlaScope? _vlaScope;   // here
    private Surroundings _around;
    private readonly Dictionary<string, VlaScope?> _labels = new(StringComparer.Ordinal);
    private readonly List<(string Label, VlaScope? From, SrcPos Pos)> _gotos = new();

    /// <summary>A variable-length array is declared: what follows in the block is in its scope.</summary>
    private void EnterVlaScope()
    {
        var other = _vlaScope;
        _vlaScope = new VlaScope(_vlaScope);
        _symbols.TieToScope(() => (_vlaScope, other) = (other, _vlaScope));
    }

    /// <summary>What is around the statements that <paramref name="control"/> controls.</summary>
    private Surroundings Inside(Item control) => control.Content switch
    {
        C.StmtIf or C.StmtIfElse => _around,
        C.StmtSwitch => _around with { InSwitch = true, AtSwitch = _vlaScope },
        _ => _around with { InLoop = true },
    };

    /// <summary>The label that <paramref name="token"/> names, of the statement that comes next.</summary>
    private string DefineLabel(Item token)
    {
        var name = Tok(token);
        if (!_labels.TryAdd(name, _vlaScope)) { ReportError($"duplicate label '{name}'", token); }
        return name;
    }

    /// <summary>A <c>goto</c>, whose label may come later (<see cref="CheckJumps"/>).</summary>
    private Goto BuildGoto(C.StmtGoto s, SrcPos pos)
    {
        var name = Tok(s.Arg1);
        _gotos.Add((name, _vlaScope, pos));
        return new Goto(name) { Pos = pos };
    }

    /// <summary>A <c>break</c>, which is in or is the body of a loop or a <c>switch</c> (6.8.6.3p1).</summary>
    private Break BuildBreak(SrcPos pos)
    {
        if (!_around.InLoop && !_around.InSwitch) { ReportError("break statement not within loop or switch", pos); }
        return new Break { Pos = pos };
    }

    /// <summary>A <c>continue</c>, which is in or is the body of a loop (6.8.6.2p1).</summary>
    private Continue BuildContinue(SrcPos pos)
    {
        if (!_around.InLoop) { ReportError("continue statement not within a loop", pos); }
        return new Continue { Pos = pos };
    }

    /// <summary>Check the <c>case</c> or <c>default</c> label <paramref name="at"/> here against the <c>switch</c> around it.</summary>
    private void CheckCaseLabel(Item at)
    {
        if (!_around.InSwitch)
        {
            ReportError(at.Content is C.DefaultLabel ? "'default' label not within a switch statement" : "case label not within a switch statement", at);
        }
        else if (_vlaScope != _around.AtSwitch) { ReportError("switch jumps into scope of identifier with variably modified type", at); }
    }

    /// <summary>Forget the jumps of the function before.</summary>
    private void BeginJumps()
    {
        _labels.Clear();
        _gotos.Clear();
        _switchCount = 0;
        (_vlaScope, _around) = (null, default);
    }

    /// <summary>Check each <c>goto</c> of the function that has been bound.</summary>
    private void CheckJumps()
    {
        foreach (var (label, from, pos) in _gotos)
        {
            if (!_labels.TryGetValue(label, out var to)) { ReportError($"label '{label}' used but not defined", pos); }
            else if (!IsWithin(from, to)) { ReportError("jump into scope of identifier with variably modified type", pos); }
        }

        static bool IsWithin(VlaScope? here, VlaScope? scope)
        {
            while (here != scope)
            {
                if (here is null) { return false; }
                here = here.Outer;
            }
            return true;
        }
    }
}
