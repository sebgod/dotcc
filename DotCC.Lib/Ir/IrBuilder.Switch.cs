#nullable enable

using System.Collections.Generic;
using System.Linq;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

/// <summary>
/// The <c>switch</c> statement (C11 6.8.4.2). A <c>case</c> or <c>default</c> label is a label like any other and may stand on
/// any statement of the body. When all of them stand in the body's own list, the switch is a <see cref="Switch"/> of sections.
/// Otherwise (Duff's device, a <c>case</c> in a nested block, a label ahead of the first <c>case</c>) it is the computed jump
/// that it means, and no back end knows the difference:
/// <code>
///   { switch (e) { case v1: goto L1; case v2: goto L2; default: goto Ld; } body with L1:, L2:, Ld: in it  Lend: ; }
/// </code>
/// </summary>
internal sealed partial class IrBuilder
{
    /// <summary>The <c>switch</c> whose body is being bound: what its labels are converted to and checked against, and the
    /// names they get should it become a computed jump.</summary>
    private sealed class SwitchContext(int number, CExpr subject, CType promoted)
    {
        public CExpr Subject => subject;
        public CType Promoted => promoted;

        /// <summary>The labels of the switch in source order, with the value of each (null for <c>default</c>).</summary>
        public List<(CExpr? Value, string Name)> Labels { get; } = new();

        /// <summary>Whether a label stands inside another statement of the body.</summary>
        public bool HasNested { get; set; }

        /// <summary>The label that <c>break</c> goes to. It and the others start with <c>__</c>, which no C name does, and
        /// none of them is one a back end makes up.</summary>
        public string End => $"__switch{number}_end";

        /// <summary>Name the next label of the switch, whose value is <paramref name="value"/>.</summary>
        public string Add(CExpr? value)
        {
            var name = $"__switch{number}_{(value is null ? "default" : "case")}{Labels.Count}";
            Labels.Add((value, name));
            return name;
        }
    }

    private SwitchContext? _switch;
    private int _switchCount;   // in the current function

    /// <summary>The value of the label <paramref name="at"/> of <paramref name="context"/>, converted and checked; null for
    /// <c>default</c>.</summary>
    private CExpr? BuildLabelValue(Item at, SwitchContext? context)
    {
        if (at.Content is not C.CaseLabel label) { return null; }
        var value = BuildCaseExpr(label, at);
        if (context is null) { return value; }
        value = CaseLabelValue(value, context.Promoted);
        CheckCaseInRange(value, context.Subject, at);
        return value;
    }

    /// <summary>A <c>case</c> or <c>default</c> label inside another statement of a switch body: a label on its statement, which
    /// the innermost switch around it jumps to.</summary>
    private CStmt BuildNestedLabel(Item it, SrcPos pos)
    {
        CheckCaseLabel(it);
        var context = _switch;
        var value = BuildLabelValue(it, context);
        var name = context?.Add(value);
        var body = BuildStmt(it.Content switch
        {
            C.CaseLabel c => c.Arg3,
            C.DefaultLabel d => d.Arg2,
            var other => throw new IrUnsupportedException(TypeName(other)),
        });
        if (context is null || name is null) { return body; }   // no switch: reported above
        context.HasNested = true;
        return new Labeled(name, body) { Pos = pos };
    }

    /// <summary>Build a <c>switch</c>. Its body is any statement (C11 6.8.4); one that is no block is a list of that
    /// statement, in a scope of its own (C99 6.8.4p3). The grammar parses <c>case E:</c> / <c>default:</c> as statement-level labels whose body is
    /// the following statement (stacked labels nest: <c>case 0: case 1: stmt</c> is <c>CaseLabel(0, CaseLabel(1, stmt))</c>), so
    /// the body is a flat statement list with labels sprinkled in. Walk it, opening a new section whenever a label follows body
    /// statements and stacking consecutive labels into one section. Control does not come to what stands before the first label
    /// but by a label in it; without one, only its declarations count, since a name declared there is in scope in the whole body
    /// (C11 6.8.4.2p7 has the example).
    /// The switch compares in the promoted type of its controlling expression (C11 6.8.4.2p5): the subject of the
    /// <see cref="Switch"/> has that type, and so has every label (<see cref="CaseLabelValue"/>).</summary>
    private CStmt BuildSwitch(C.StmtSwitch s, SrcPos pos)
    {
        var subject = BuildExpr(s.Arg2);
        CheckSwitched(subject, s.Arg2);
        var point = TakeSetjmp(ref subject);
        var promoted = Module.PromotedBitField(subject) ?? CType.IntegerPromote(subject.Type);
        var raw = new List<Item>();
        if (s.Arg4.Content is not C.Block block) { raw.Add(s.Arg4); }   // a list of that one statement
        else if (block.Arg2 is { } stmtList) { FlattenStmts(stmtList, raw.Add); }

        var context = new SwitchContext(++_switchCount, subject, promoted);
        var sections = new List<SwitchSection>();
        var labels = new List<SwitchLabel>();
        var body = new List<CStmt>();
        var ahead = new List<CStmt>();   // what stands before the first label
        var listed = new List<CStmt>();  // the rest of the body as a computed jump has it, with the labels where they stand
        var open = false;   // a section has been started (≥1 label seen)
        // goto labels fused onto a case label (`lbl: case 'Q': stmt` — legal C,
        // both name the same statement; chibi main.c). C# requires the label
        // AFTER the case labels, so they're deferred here and re-attached to the
        // section's first statement (the same program point).
        var pendingLabels = new List<string>();

        void Flush()
        {
            if (open) { sections.Add(new SwitchSection(labels, body)); }
            labels = new List<SwitchLabel>();
            body = new List<CStmt>();
            open = false;
        }

        Labeled Mark(string name, Item at) => new(name, new Block([]) { Pos = SrcPos.From(at) }) { Pos = SrcPos.From(at) };

        void Walk(Item it)
        {
            switch (it.Content)
            {
                case C.CaseLabel or C.DefaultLabel:
                    var value = BuildLabelValue(it, context);
                    if (body.Count > 0) { Flush(); }   // label after body → new section
                    open = true;
                    labels.Add(new SwitchLabel(value));
                    CheckCaseLabel(it);
                    listed.Add(Mark(context.Add(value), it));
                    Walk(it.Content is C.CaseLabel cl ? cl.Arg3 : ((C.DefaultLabel)it.Content).Arg2);
                    break;
                case C.StmtLabel ls when LeadsToCase(ls.Arg3):
                    // Defer the goto label past the case labels it shares a
                    // statement with; the next plain statement picks it up.
                    var goTo = DefineLabel(ls.Arg0);
                    pendingLabels.Add(goTo);
                    listed.Add(Mark(goTo, it));
                    Walk(ls.Arg3);
                    break;
                default:
                    var st = BuildStmt(it);
                    if (!open)
                    {
                        ahead.Add(st);
                        break;
                    }
                    listed.Add(st);
                    for (var i = pendingLabels.Count - 1; i >= 0; i--)
                    {
                        st = new Labeled(pendingLabels[i], st) { Pos = st.Pos };
                    }
                    pendingLabels.Clear();
                    body.Add(st);
                    break;
            }
        }

        var outer = _switch;
        _switch = context;
        _symbols.EnterScope();
        foreach (var it in raw) { Walk(it); }
        Flush();
        _symbols.ExitScope();
        _switch = outer;

        // A cast where the type the subject has is not the one it is compared in: a char, a short, a _Bool, a narrow
        // bit-field or an enum with a small underlying type.
        var compared = promoted.Unqualified.Equals(CType.OperandType(subject.Type).Unqualified) && Module.PromotedBitField(subject) is null
            ? subject
            : new Cast(promoted, subject) { Type = promoted, Pos = subject.Pos };
        var entered = ahead.Any(HasLabel);   // a jump lands ahead of the first label
        var declared = entered ? [] : ahead.SelectMany(OnlyDeclared).ToList();
        var warns = (_warnings & WarningFlags.ImplicitFallthrough) != 0;
        if (context.HasNested || entered)
        {
            IReadOnlyList<CStmt> whole = entered ? [.. ahead, .. listed] : listed;
            if (warns) { CheckFallthroughIntoLabels(whole, context.Labels.Select(l => l.Name).ToHashSet(), null); }
            return ComputedJump(context, compared, point, declared, whole, pos);
        }

        if (warns) { CheckImplicitFallthrough(sections); }
        var result = After(point, new Switch(compared, sections) { Pos = pos });
        return declared.Count == 0 ? result : new Block([.. declared, result]) { Pos = pos };
    }

    /// <summary>A switch as the computed jump it is: a switch that only chooses where to go, and the body behind it with
    /// <paramref name="context"/>'s labels in it. The <paramref name="point"/> of a <c>setjmp</c> stands in the same list as
    /// both, so what a <c>longjmp</c> runs again keeps its storage outside.</summary>
    private static Block ComputedJump(SwitchContext context, CExpr subject, SetjmpPoint? point, IReadOnlyList<CStmt> declared,
        IReadOnlyList<CStmt> body, SrcPos pos)
    {
        var sections = context.Labels
            .Select(l => new SwitchSection([new SwitchLabel(l.Value)], [new Goto(l.Name) { Pos = pos }]))
            .ToList();
        if (context.Labels.All(l => l.Value is not null))
        {
            sections.Add(new SwitchSection([new SwitchLabel(null)], [new Goto(context.End) { Pos = pos }]));
        }
        // A `continue` stays one: no C# switch is around the body any more.
        var behind = new Block(body.ToList()).RetargetJumps(context.End, continueLabel: null).WithoutFallthroughMarkers();

        var stmts = new List<CStmt>(declared);
        if (point is not null) { stmts.Add(point); }
        stmts.Add(new Switch(subject, sections) { Pos = pos });
        stmts.AddRange(((Block)behind).Stmts);
        if (sections.Any(x => x.Body is [Goto g] && g.Label == context.End) || JumpsTo(behind, context.End))
        {
            stmts.Add(new Labeled(context.End, new Block([]) { Pos = pos }) { Pos = pos });
        }
        return new Block(stmts) { Pos = pos };
    }

    /// <summary>Whether <paramref name="s"/> has a <c>goto</c> to <paramref name="label"/>.</summary>
    private static bool JumpsTo(CStmt s, string label) => s is Goto g && g.Label == label || s.SubStatements().Any(x => JumpsTo(x, label));

    /// <summary><c>-Wimplicit-fallthrough</c> for a switch that has labels inside other statements, where gcc warns: a statement
    /// that goes on into one of <paramref name="caseLabels"/>, both in one list, or in the bare blocks of one. What goes into an
    /// <c>if</c> or a loop does not count. <paramref name="before"/> is the statement ahead of <paramref name="list"/>; the last
    /// one of the list is returned.</summary>
    private CStmt? CheckFallthroughIntoLabels(IReadOnlyList<CStmt> list, HashSet<string> caseLabels, CStmt? before)
    {
        foreach (var s in list) { before = Check(s, before); }
        return before;

        CStmt? Check(CStmt s, CStmt? previous)
        {
            switch (s)
            {
                case Block b: return CheckFallthroughIntoLabels(b.Stmts, caseLabels, previous);
                case Seq q: return CheckFallthroughIntoLabels(q.Stmts, caseLabels, previous);
                case Labeled l:
                    if (caseLabels.Contains(l.Name) && previous is not null)
                    {
                        if (!EndsWithFallthrough(previous) && !StmtTerminates(previous))
                        {
                            Diagnostics.Add(new Diagnostic(Severity.Warning, "this statement may fall through", previous.Pos, _file));
                        }
                        previous = null;   // said once, however many labels are stacked here
                    }
                    return Check(l.Body, previous);
                // A declaration that stores nothing is no statement that goes on: the one before it is.
                case DeclStmt d when d.Decls.All(v => v.Init is null): return previous;
                case ArrayDecl { Inits: null }: return previous;
                // A nested switch has been checked by itself.
                case Switch: return s;
                default:
                    foreach (var sub in s.SubStatements()) { Check(sub, null); }
                    return s;
            }
        }
    }

    /// <summary>What a statement before a switch's first label leaves behind when no jump lands there: the storage of the
    /// variables it declares. No initializer runs (a <c>constexpr</c> variable is its value, and keeps it), nor does anything
    /// else. A variable-length array has no storage here: no label may follow it.</summary>
    private static IEnumerable<CStmt> OnlyDeclared(CStmt s) => s switch
    {
        DeclStmt { Decls.Count: 0 } => [],
        DeclStmt d => [d with { Decls = d.Decls.Select(v => v.Sym.IsConstexpr ? v : v with { Init = null }).ToList() }],
        ArrayDecl { IsVariableLength: false } a => [a with { Inits = null }],
        Seq q => q.Stmts.SelectMany(OnlyDeclared),
        _ => [],
    };

    /// <summary>Whether a jump from outside <paramref name="s"/> can land in it: on the label of a <c>goto</c>, or on a case label
    /// of the switch around it, which is one by now.</summary>
    private static bool HasLabel(CStmt s) => s is Labeled || s.SubStatements().Any(HasLabel);
}
