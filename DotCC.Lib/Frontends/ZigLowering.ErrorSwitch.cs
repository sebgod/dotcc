#nullable enable

using System.Collections.Generic;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>A <c>switch</c> over an error: which errors it has to handle, and which ones a prong's capture can hold. One
/// concern of the <see cref="ZigLowering"/> binder.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>Refuse, as zig does, a switch over an error without an <c>else</c> that leaves out an error of the subject's
    /// set, or whose subject is <c>anyerror</c>, and any switch over an error that lists one twice. A set that is not known
    /// asks for no prong. That a prong names no error outside the set is asked where its value is lowered, at the subject's
    /// type. <paramref name="prongsItem"/> is null for a switch without prongs.</summary>
    private void RejectUnhandledErrors(CType subject, Item? prongsItem)
    {
        if (subject.Unqualified is not CType.ErrorSetType { Set: var set }) { return; }
        List<Item> prongs = prongsItem is null ? [] : Flatten(prongsItem);
        var handled = new HashSet<string>(System.StringComparer.Ordinal);
        var allTold = true;
        foreach (var prong in prongs.Where(p => !IsElseProng(p)))
        {
            if (ProngErrors(prong) is not { } errors) { allTold = false; continue; }
            if (!errors.All(handled.Add)) { throw new CompileException("zig: duplicate switch value"); }
        }
        if (prongs.Any(IsElseProng)) { return; }
        if (set.IsAny) { throw new CompileException("zig: else prong required when switching on type 'anyerror'"); }
        if (allTold && set.Names?.All(handled.Contains) == false)
        {
            throw new CompileException("zig: switch must handle all possibilities");
        }
    }

    /// <summary><c>switch (e) {}</c>: right only over a set without errors (std's unicode.zig, <c>catch |err| switch (err)
    /// {}</c>) or over one that is not known. Nothing can reach it, so it is <c>unreachable</c>.</summary>
    private Call LowerEmptySwitch(Zig.SwitchExprEmpty empty)
    {
        using (EnterThrowawayHoist()) { RejectUnhandledErrors(LowerExpr(empty.Arg2).Type, null); }
        return UnreachableCall();
    }

    /// <summary>The type of the capture <c>|e|</c> of a prong: for a switch over an error, the errors that the prong lists, and
    /// for its <c>else</c> those that the other prongs leave over. Over <c>anyerror</c> an <c>else</c> captures
    /// <c>anyerror</c>. Where the errors cannot be told, the set is not known. Any other subject's type is its own.</summary>
    private CType ProngCaptureType(CType subject, Item prongItem, Item prongsItem)
    {
        if (subject.Unqualified is not CType.ErrorSetType { Set: var set }) { return subject; }
        var unknown = new CType.ErrorSetType { Set = CType.ErrorMembers.Unknown };
        if (!IsElseProng(prongItem))
        {
            return ProngErrors(prongItem) is { } listed ? new CType.ErrorSetType { Set = CType.ErrorMembers.Of(listed) } : unknown;
        }
        if (set.Names is not { } names) { return subject; }
        var others = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var prong in Flatten(prongsItem).Where(p => !IsElseProng(p)))
        {
            if (ProngErrors(prong) is not { } errors) { return unknown; }
            others.UnionWith(errors);
        }
        return new CType.ErrorSetType { Set = CType.ErrorMembers.Of(names.Where(n => !others.Contains(n))) };
    }

    /// <summary>Whether a prong is the <c>else</c> of its switch.</summary>
    private bool IsElseProng(Item prong) => DecomposeProng(prong).CaseVals.Content is Zig.CaseElse;

    /// <summary>The names of the errors a prong lists, each written as <c>error.X</c>, as <c>E.X</c>, or as a constant that
    /// holds one (<c>const ex = error.X;</c>); null when one of them cannot be told.</summary>
    private List<string>? ProngErrors(Item prong)
    {
        var names = new List<string>();
        foreach (var (value, high) in WalkCaseValItems(DecomposeProng(prong).CaseVals))
        {
            if (high is not null) { return null; }
            if (IsErrorLit(value, out var bare)) { names.Add(bare); }
            else if (TryErrorSetMember(value, out _, out _, out var member)) { names.Add(member); }
            else if (OneError(value) is { } only) { names.Add(only); }
            else { return null; }
        }
        return names;
    }

    /// <summary>The error that <paramref name="value"/> is known to be; null when it is not known.</summary>
    private string? OneError(Item value)
    {
        using (EnterThrowawayHoist()) { return KnownError(LowerExpr(value)); }
    }

    /// <summary>The error that a lowered value is known to be: an error written out, a constant that holds one
    /// (<see cref="NoteErrorConst"/>), or a value whose set holds one error; null for any other value.</summary>
    private string? KnownError(CExpr value)
    {
        value = Unparen(value);
        if (value.Type.Unqualified is not CType.ErrorSetType { Set: var set }) { return null; }
        return value switch
        {
            LitInt { Value: { } code } => _errorCodes.FirstOrDefault(e => e.Value == code).Key,
            VarRef v when _ir.ZigErrorConsts.TryGetValue(v.Sym, out var held) => held,
            _ => set.Names is [var only] ? only : null,
        };
    }

    /// <summary>Remember the error a <c>const</c> holds, whatever set it was declared with.</summary>
    private void NoteErrorConst(Symbol sym, bool isConst, CExpr init)
    {
        if (isConst && KnownError(init) is { } error) { _ir.ZigErrorConsts[sym] = error; }
    }
}
