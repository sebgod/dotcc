#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace DotCC.Backends;

using DotCC.Ir;

/// <summary>
/// C#-backend IR pass: make every <c>goto</c> target legal under C# label
/// scoping. C lets a <c>goto</c> jump INTO a nested block (chibi:
/// <c>goto adjust;</c> from outside the <c>if</c> whose body declares
/// <c>adjust:</c>); C# scopes a label to its enclosing block, so that render
/// is CS0159.
/// </summary>
/// <remarks>
/// The normalization hoists the labeled TAIL of the offending block out to the
/// parent, one level at a time, until the label is visible from every goto:
/// <code>
///   if (P) { head; L: tail; }   rest;
/// </code>
/// becomes
/// <code>
///   if (P) { head; goto L; }  goto __skip;  L: tail;  __skip: ;  rest;
/// </code>
/// Control-flow equivalent: head still falls into the tail (via the explicit
/// goto), every other exit of the <c>if</c> skips the tail, and the tail's own
/// fall-through reaches <c>rest</c> exactly as block-exit did. If-arms and plain
/// nested blocks are hoisted through directly. A label that must leave a LOOP
/// body (CPython's dtoa.c jumps into a <c>for</c> body at <c>bump_up</c>) first
/// has that loop lowered to labels and gotos at its own level (see
/// <see cref="FlattenLoop"/>), which leaves the body a plain nested block the
/// next step hoists through.
/// <para>C makes every <c>if</c> arm and loop body a block of its own (C99 6.8.4p3, 6.8.5p5), braces or not.
/// So one that holds a label gets its braces first (<see cref="BraceLabelled"/>): C# takes no labelled
/// statement in such a place (CS1023), and the label there has a scope that a goto may have to enter.</para>
/// <para>A label inside a switch is hoisted to the top level of its case section
/// (ceval's <c>PREDICTED(op)</c> label, inside the block of a <c>TARGET(op)</c>
/// case, reached from the other cases): from there RenderSwitch's own machinery
/// takes a goto from another section (<c>goto case</c>, or the shared-handler
/// hoist). A goto that machinery does not serve takes the label out of the switch
/// instead: one from a switch nested in a case to a label inside a case body's
/// braces, and one whose label's tail could not stand outside as RenderSwitch
/// would leave it (it names a local of the case's head, or jumps back into the
/// switch). A goto from outside the switch (fileio.c's <c>goto bad_mode</c> after
/// the loop around the switch, chibi's <c>goto call_error_handler</c> before its
/// dispatch switch) needs the label out of the switch: its tail leaves the section,
/// as a tail leaves an <c>if</c>, with the section's own <c>break</c>s now jumping
/// past it, and a tail that falls through into the next case takes the cases it
/// falls into along (see <see cref="Hoister.SplitSwitch"/>).</para>
/// A function with no scope violation and no label in a bare arm or loop body comes out as it went in.
/// </remarks>
internal static class GotoScopeNormalizer
{
    public static Block Normalize(Block body)
    {
        // Each hoist lifts one label one block level (or flattens one loop); a C
        // function body has bounded nesting, so this converges — the guard is a
        // backstop sized for a many-label function like dtoa.c's _Py_dg_dtoa.
        // The skip labels already placed, so a label hoisted through several
        // blocks gets a distinct skip label at each level.
        var skips = new HashSet<string>(StringComparer.Ordinal);
        var renamed = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        body = (Block)BraceLabelled(body);
        for (var step = 0; step < 256; step++)
        {
            var label = FindViolation(body);
            if (label == null) { return DeclareBeforeGotos(body); }
            // The step number is unique within the function, so it names the
            // labels of the (at most one) loop this step flattens, and a skip
            // label whose plain name is taken.
            var h = new Hoister(label, step, skips, renamed);
            body = h.Rewrite(body);
            if (!h.Done)
            {
                throw new IrUnsupportedException(
                    $"goto into a block the normalizer cannot hoist through (label '{label}' — a switch body, or an unhandled nesting shape)");
            }
        }
        throw new IrUnsupportedException("goto/label normalization did not converge");
    }

    /// <summary><paramref name="s"/> with braces around every <c>if</c> arm and loop body that is no block and holds
    /// a label. The <c>if</c> of an <c>else if</c> stays as it is, so the chain keeps its shape: its own arms get
    /// theirs.</summary>
    private static CStmt BraceLabelled(CStmt s) => s switch
    {
        Block b => b with { Stmts = b.Stmts.Select(BraceLabelled).ToList() },
        Seq q => q with { Stmts = q.Stmts.Select(BraceLabelled).ToList() },
        Labeled l => l with { Body = BraceLabelled(l.Body) },
        If f => f with
        {
            Then = BraceArm(f.Then),
            Else = f.Else switch { null => null, If chained => BraceLabelled(chained), var e => BraceArm(e) },
        },
        While w => w with { Body = BraceArm(w.Body) },
        DoWhile dw => dw with { Body = BraceArm(dw.Body) },
        For fo => fo with { Body = BraceArm(fo.Body) },
        CaseLabelStmt cl => cl with { Body = BraceLabelled(cl.Body) },
        SetjmpRegion r => r with { Body = (Block)BraceLabelled(r.Body) },
        Switch sw => sw with
        {
            Sections = sw.Sections.Select(sec => sec with { Body = sec.Body.Select(BraceLabelled).ToList() }).ToList(),
        },
        _ => s,
    };

    /// <summary>An <c>if</c> arm or a loop body, as a block when it holds a label.</summary>
    private static CStmt BraceArm(CStmt arm)
    {
        var inner = BraceLabelled(arm);
        if (arm is Block || !HoldsLabel(arm)) { return inner; }
        return new Block(inner is Seq q ? q.Stmts : [inner]) { Pos = arm.Pos };
    }

    /// <summary>Whether <paramref name="s"/> is or contains a labelled statement.</summary>
    private static bool HoldsLabel(CStmt s) => s is Labeled || s.SubStatements().Any(HoldsLabel);

    /// <summary>Find a label declared in a block that does NOT enclose one of
    /// its gotos (C# visibility rule: the label's scope chain must be a prefix
    /// of the goto's). A case section is a scope of the chain too; a label at a
    /// section's top level is left to C# or to RenderSwitch (its goto-case /
    /// section-hoist machinery) where they can reach it. Then, the labels whose
    /// move out of a switch by RenderSwitch would not compile.</summary>
    private static string? FindViolation(Block body)
    {
        var labelChain = new Dictionary<string, List<object>>(StringComparer.Ordinal);
        var gotos = new List<(string Label, List<object> Chain)>();
        var chain = new List<object>();
        var switches = new List<Switch>();
        // Each case section's switch, by identity (sections are records, compared by value).
        var sectionSwitch = new Dictionary<object, Switch>(ReferenceEqualityComparer.Instance);

        void Walk(CStmt? s)
        {
            switch (s)
            {
                case null: return;
                case Block b:
                    chain.Add(b);
                    foreach (var st in b.Stmts) { Walk(st); }
                    chain.RemoveAt(chain.Count - 1);
                    return;
                case Seq q: // braceless — no scope of its own
                    foreach (var st in q.Stmts) { Walk(st); }
                    return;
                case Labeled l:
                    labelChain[l.Name] = new List<object>(chain);
                    Walk(l.Body);
                    return;
                case Goto g: gotos.Add((g.Label, new List<object>(chain))); return;
                case If f: Walk(f.Then); Walk(f.Else); return;
                case While w: Walk(w.Body); return;
                case DoWhile dw: Walk(dw.Body); return;
                case For fo: Walk(fo.Init); Walk(fo.Body); return;
                // The region's own label and the goto to it are the back end's (never IR
                // nodes), so only its body carries gotos and labels to normalize.
                case SetjmpRegion r: Walk(r.Body); return;
                case CaseLabelStmt cl: Walk(cl.Body); return;
                case Switch sw:
                    switches.Add(sw);
                    foreach (var sec in sw.Sections)
                    {
                        sectionSwitch[sec] = sw;
                        chain.Add(sec);
                        foreach (var st in sec.Body) { Walk(st); }
                        chain.RemoveAt(chain.Count - 1);
                    }
                    return;
                default: return;
            }
        }
        Walk(body);

        foreach (var (label, gchain) in gotos)
        {
            if (!labelChain.TryGetValue(label, out var lchain)) { continue; }
            if (IsPrefix(lchain, gchain)) { continue; }
            if (SectionOfTopLevelLabel(lchain) is { } sec && sectionSwitch.TryGetValue(sec, out var sw))
            {
                // A label directly in a section is visible to every goto inside its switch, a nested switch
                // included. One inside the braces of a case body is not: RenderSwitch reaches it from the
                // switch's own sections (`goto case`, or by moving its tail out), so only when the innermost
                // section around the goto is one of them.
                var reaches = lchain[^1] is Block
                    ? gchain.LastOrDefault(scope => scope is SwitchSection) is { } around && ReferenceEquals(sectionSwitch[around], sw)
                    : gchain.Any(scope => scope is SwitchSection && ReferenceEquals(sectionSwitch[scope], sw));
                if (reaches) { continue; }
            }
            return label;
        }
        return switches.Select(LabelBrokenByMove).FirstOrDefault(label => label is not null);
    }

    /// <summary>A case section's statements, seen through the one block that is its whole body
    /// (<c>case X: { … }</c>).</summary>
    internal static IReadOnlyList<CStmt> Effective(SwitchSection s) => s.Body is [Block b] ? b.Stmts : s.Body;

    /// <summary>The labels stacked on <paramref name="s"/> (<c>x: hit: r += 10;</c>), the outermost first.</summary>
    internal static IEnumerable<string> StackedLabels(CStmt s)
    {
        for (; s is Labeled l; s = l.Body) { yield return l.Name; }
    }

    /// <summary>The statement under the labels stacked on <paramref name="s"/>.</summary>
    private static CStmt UnderLabels(CStmt s) => s is Labeled l ? UnderLabels(l.Body) : s;

    /// <summary>Whether one of the labels stacked on <paramref name="s"/> is <paramref name="label"/>.</summary>
    private static bool Declares(CStmt s, string label) => StackedLabels(s).Contains(label);

    /// <summary>What <c>RenderSwitch</c> moves out of a switch: <paramref name="Cuts"/> maps a section to the
    /// position of the label its tail is moved from, and <paramref name="Whole"/> are the sections moved
    /// entirely (their cut, if any, is not used).</summary>
    internal readonly record struct SwitchMoves(Dictionary<int, int> Cuts, HashSet<int> Whole);

    /// <summary>Which parts of <paramref name="sw"/> leave it when it is rendered. A label that does not start
    /// its section and is targeted from another one is a shared handler: its tail moves out. A tail that does
    /// not end control flow takes the sections it falls into along.</summary>
    internal static SwitchMoves MovesOutOfSwitch(Switch sw)
    {
        // The section of each label a section declares at its top level, and the labels that start one.
        var labelSection = new Dictionary<string, int>(StringComparer.Ordinal);
        var starts = new HashSet<string>(StringComparer.Ordinal);
        for (var si = 0; si < sw.Sections.Count; si++)
        {
            var eff = Effective(sw.Sections[si]);
            foreach (var st in eff)
            {
                foreach (var name in StackedLabels(st)) { labelSection[name] = si; }
            }
            if (eff is [var first, ..]) { starts.UnionWith(StackedLabels(first)); }
        }

        var shared = new HashSet<string>(StringComparer.Ordinal);
        for (var si = 0; si < sw.Sections.Count; si++)
        {
            var targets = new List<string>();
            foreach (var st in sw.Sections[si].Body) { CollectGotos(st, targets, nestedSwitches: false); }
            foreach (var target in targets)
            {
                if (labelSection.TryGetValue(target, out var at) && at != si && !starts.Contains(target)) { shared.Add(target); }
            }
        }

        var moves = new SwitchMoves(new Dictionary<int, int>(), new HashSet<int>());
        for (var si = 0; si < sw.Sections.Count; si++)
        {
            var eff = Effective(sw.Sections[si]);
            var cut = 0;
            while (cut < eff.Count && !StackedLabels(eff[cut]).Any(shared.Contains)) { cut++; }
            if (cut == eff.Count) { continue; }
            moves.Cuts[si] = cut;
            if (CSharpBackend.Terminates(eff[^1])) { continue; }
            for (var t = si + 1; t < sw.Sections.Count; t++)
            {
                if (!moves.Whole.Add(t)) { break; }
                if (Effective(sw.Sections[t]) is [.., var last] && CSharpBackend.Terminates(last)) { break; }
            }
        }
        return moves;
    }

    /// <summary>A label of <paramref name="sw"/> that must leave the switch here, because what
    /// <c>RenderSwitch</c> would move out of it no longer compiles outside: a moved part names a local
    /// declared by a part that stays (CS0103), or jumps to a label that stays (CS0159). Null otherwise.</summary>
    private static string? LabelBrokenByMove(Switch sw)
    {
        var moves = MovesOutOfSwitch(sw);
        if (moves.Cuts.Count == 0) { return null; }

        var locals = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        var labels = new HashSet<string>(StringComparer.Ordinal);
        void Declared(CStmt st)
        {
            switch (st)
            {
                case DeclStmt d: foreach (var ld in d.Decls) { locals.Add(ld.Sym); } break;
                case ArrayDecl a: locals.Add(a.Sym); break;
                case Seq q: foreach (var x in q.Stmts) { Declared(x); } break;
                case Labeled l: labels.Add(l.Name); Declared(l.Body); break;
            }
        }
        var moved = new List<(int Section, IEnumerable<CStmt> Stmts)>();
        for (var si = 0; si < sw.Sections.Count; si++)
        {
            var eff = Effective(sw.Sections[si]);
            var from = moves.Whole.Contains(si) ? 0 : moves.Cuts.GetValueOrDefault(si, eff.Count);
            foreach (var st in eff.Take(from)) { Declared(st); }
            if (from < eff.Count) { moved.Add((si, eff.Skip(from))); }
        }

        foreach (var (section, stmts) in moved)
        {
            var targets = new List<string>();
            foreach (var st in stmts) { CollectGotos(st, targets, nestedSwitches: true); }
            if (targets.FirstOrDefault(labels.Contains) is { } stays) { return stays; }
            if (locals.Count > 0 && stmts.Any(st => MayName(st, locals)))
            {
                // The label whose move takes this part out: its own, or the one that falls into it.
                var origin = section;
                while (moves.Whole.Contains(origin)) { origin--; }
                return ((Labeled)Effective(sw.Sections[origin])[moves.Cuts[origin]]).Name;
            }
        }
        return null;
    }

    /// <summary>Whether <paramref name="s"/> names one of <paramref name="symbols"/>, or holds a node
    /// that cannot be looked into and so may.</summary>
    private static bool MayName(CStmt s, HashSet<Symbol> symbols)
    {
        var found = false;
        void Visit(CExpr e) => found |= e is VarRef v && symbols.Contains(v.Sym);
        void Unknown() => found = true;
        // The one expression ForEachExpr leaves out.
        void Counts(CStmt st)
        {
            if (st is ArrayDecl a) { StmtTree.VisitExpr(a.CountExpr, Visit, Unknown); }
            if (st is For { Init: { } init }) { Counts(init); }
            foreach (var sub in st.SubStatements()) { Counts(sub); }
        }
        StmtTree.ForEachExpr(s, Visit, Unknown);
        Counts(s);
        return found;
    }

    /// <summary>The targets of the <c>goto</c>s in <paramref name="s"/>. Without
    /// <paramref name="nestedSwitches"/> a nested <c>switch</c> is not looked into: a goto there reaches
    /// a section of the outer switch only when C# already sees the label from it, or when
    /// <see cref="FindViolation"/> has moved the label out.</summary>
    private static void CollectGotos(CStmt s, List<string> into, bool nestedSwitches)
    {
        if (s is Goto g) { into.Add(g.Label); }
        if (s is Switch && !nestedSwitches) { return; }
        foreach (var sub in s.SubStatements()) { CollectGotos(sub, into, nestedSwitches); }
    }

    /// <summary>Whether scope chain <paramref name="outer"/> is a prefix of <paramref name="inner"/>:
    /// what is declared in <paramref name="outer"/>'s innermost scope is visible from
    /// <paramref name="inner"/>'s.</summary>
    private static bool IsPrefix(List<object> outer, List<object> inner)
        => outer.Count <= inner.Count && !outer.Where((scope, i) => !ReferenceEquals(scope, inner[i])).Any();

    /// <summary>The case section a label is declared at the top level of, from the label's
    /// scope chain: the chain ends at the section, or at the one block that is the section's
    /// whole body (<c>case X: { … }</c>, which RenderSwitch sees through). Null otherwise.</summary>
    private static SwitchSection? SectionOfTopLevelLabel(List<object> lchain) => lchain switch
    {
        [.., SwitchSection sec] => sec,
        [.., SwitchSection sec, Block b] when sec.Body is [var only] && ReferenceEquals(only, b) => sec,
        _ => null,
    };

    /// <summary>One hoist of one label: finds the statement whose if-arm /
    /// nested block declares the label at top level, splits the arm there, and
    /// splices the tail (plus the skip jump) into the parent statement list.</summary>
    private sealed class Hoister
    {
        private readonly string _label;
        private readonly int _step;
        private readonly HashSet<string> _skips;
        private readonly HashSet<Symbol> _renamed;
        public bool Done { get; private set; }

        /// <summary>The declarations a split moves out of its head (see <see cref="HoistDecls"/>),
        /// which go before the split statement in the enclosing list.</summary>
        private readonly List<CStmt> _hoisted = new();

        /// <summary>How many regions that a <c>longjmp</c> comes back to are around the statement being rewritten. A region's
        /// body runs again, so what a split inside one moves out goes ahead of the region.</summary>
        private int _regions;

        /// <summary>The statements a split puts before the split statement: the moved declarations, unless they go ahead of a
        /// region around it (<see cref="RewriteRegion"/>).</summary>
        private List<CStmt> Ahead() => _regions > 0 ? new List<CStmt>() : new List<CStmt>(_hoisted);

        public Hoister(string label, int step, HashSet<string> skips, HashSet<Symbol> renamed)
        {
            _label = label;
            _step = step;
            _skips = skips;
            _renamed = renamed;
        }

        /// <summary>Move the top-level declarations of a split head out to the enclosing list, since
        /// the tail that leaves the head's block may read them (unicodeobject.c's
        /// <c>{ Py_UCS4 ch; restart: ch = …; }</c>). Each takes a name no other local has, since the
        /// enclosing block may declare the same one. Returns the head's remaining statements.</summary>
        private List<CStmt> HoistDecls(IEnumerable<CStmt> head)
        {
            var kept = new List<CStmt>();
            foreach (var st in head) { SplitDecl(st, _ => _hoisted, kept, Rename, comesBack: _regions > 0); }
            return kept;
        }

        /// <summary>Give a hoisted local a name unique in its function, once.</summary>
        private void Rename(Symbol sym)
        {
            if (_renamed.Add(sym)) { sym.TargetName = $"{sym.TargetName}__h{_step}"; }
        }

        public Block Rewrite(Block b) => Done ? b : new Block(RewriteList(b.Stmts)) { Pos = b.Pos };

        /// <summary>One hoist within a statement list (a block's, or a case section's):
        /// flatten a loop, or split an if-arm / nested block / labeled block / switch, whose
        /// top level declares the label; else recurse into the statements.</summary>
        private List<CStmt> RewriteList(IReadOnlyList<CStmt> list)
        {
            var stmts = new List<CStmt>(list);
            for (var i = 0; i < stmts.Count; i++)
            {
                // A loop whose body declares the label at top level: lower the loop
                // in place, so its body becomes a plain nested block of this one.
                // A labeled loop (`retry: for (…) …`) keeps its label on the loop's
                // first statement, the top of its first iteration.
                var loop = UnderLabels(stmts[i]);
                if (DeclaresAtTop(LoopBody(loop)) && FlattenLoop(loop, _step) is { } flat)
                {
                    flat.InsertRange(0, StackedLabels(stmts[i]).Select(Mark));
                    stmts.RemoveAt(i);
                    stmts.InsertRange(i, flat);
                    Done = true;
                    return stmts;
                }
                if (TryExtract(stmts[i], out var replaced, out var tail))
                {
                    var skip = _skips.Add($"__skip_{_label}") ? $"__skip_{_label}" : $"__skip{_step}_{_label}";
                    _skips.Add(skip);
                    var insert = Ahead();
                    insert.AddRange([replaced, new Goto(skip)]);
                    insert.AddRange(tail);
                    insert.Add(new Labeled(skip, new Block(Array.Empty<CStmt>())));
                    stmts.RemoveAt(i);
                    stmts.InsertRange(i, insert);
                    Done = true;
                    return stmts;
                }
                if (stmts[i] is Switch sw && SplitSwitch(sw, out var head, out var switchTail, out var past))
                {
                    var insert = Ahead();
                    insert.AddRange([head, new Goto(past)]);
                    insert.AddRange(switchTail);
                    insert.Add(new Labeled(past, new Block(Array.Empty<CStmt>())));
                    stmts.RemoveAt(i);
                    stmts.InsertRange(i, insert);
                    Done = true;
                    return stmts;
                }
            }
            for (var i = 0; i < stmts.Count && !Done; i++) { stmts[i] = RewriteStmt(stmts[i]); }
            return stmts;
        }

        /// <summary>When a case section of <paramref name="sw"/> declares the label at its top
        /// level (in its body, or in the one block that is its body), and a goto from outside
        /// the switch reaches for it: the switch with that section cut at the label (the head
        /// now ends in <c>goto label;</c>), and the section's tail, which leaves the switch. In
        /// the tail, the section's own <c>break</c>s (not a nested loop's or switch's) become
        /// <c>goto past</c>, the label just after the tail, where leaving the switch lands. A
        /// tail that falls through into the next case takes that case's statements along, and so
        /// on until a section ends its flow (chibi's <c>call_error_handler:</c> falls into
        /// <c>case SEXP_OP_RAISE</c>): each relocated section's case now jumps to its statements'
        /// new place, as RenderSwitch relocates a shared handler's fall-through.</summary>
        internal bool SplitSwitch(Switch sw, out CStmt head, out List<CStmt> tail, out string past)
        {
            head = sw;
            tail = new List<CStmt>();
            past = "";
            for (var si = 0; si < sw.Sections.Count; si++)
            {
                var sec = sw.Sections[si];
                var wrapped = sec.Body is [Block only] ? only : null;
                var eff = wrapped?.Stmts ?? sec.Body;
                var at = -1;
                for (var k = 0; k < eff.Count; k++)
                {
                    if (Declares(eff[k], _label)) { at = k; break; }
                }
                if (at < 0) { continue; }
                var leave = _skips.Add($"__sw_leave_{_label}") ? $"__sw_leave_{_label}" : $"__sw_leave{_step}_{_label}";
                _skips.Add(leave);
                past = leave;
                var moved = eff.Skip(at).Select(x => RetargetJumps(x, leave, continueLabel: null)).ToList();
                var sections = sw.Sections.ToList();
                var relocated = new HashSet<int>();
                for (var t = si + 1; t < sections.Count && !(moved.Count > 0 && EndsFlow(moved[^1])); t++)
                {
                    var entry = _skips.Add($"__sw_case{_step}_{t}") ? $"__sw_case{_step}_{t}" : $"__sw_case{_step}_{t}_{_label}";
                    _skips.Add(entry);
                    moved.Add(new Labeled(entry, new Block(Array.Empty<CStmt>())));
                    moved.AddRange(HoistDecls(sections[t].Body).Select(x => RetargetJumps(x, leave, continueLabel: null)));
                    sections[t] = sections[t] with { Body = new List<CStmt> { new Goto(entry) } };
                    relocated.Add(t);
                }
                tail = moved;
                var kept = HoistDecls(eff.Take(at));
                kept.Add(new Goto(_label));
                IReadOnlyList<CStmt> body = wrapped is null ? kept : new List<CStmt> { new Block(kept) { Pos = wrapped.Pos } };
                sections[si] = sec with { Body = body };
                for (var other = 0; other < sections.Count; other++)
                {
                    if (other != si && !relocated.Contains(other)) { sections[other] = sections[other] with { Body = HoistDecls(sections[other].Body) }; }
                }
                head = sw with { Sections = sections };
                return true;
            }
            return false;
        }

        /// <summary>When <paramref name="s"/> is an <c>if</c> (either arm) or a
        /// plain nested block, labelled or not, whose TOP-LEVEL statements declare the label:
        /// produce the statement with the labeled tail replaced by
        /// <c>goto label;</c>, and the extracted tail.</summary>
        private bool TryExtract(CStmt s, out CStmt replaced, out List<CStmt> tail)
        {
            switch (s)
            {
                case If f when SplitArm(f.Then, out var thenHead, out tail!):
                    replaced = f with { Then = thenHead };
                    return true;
                case If f when f.Else is { } el && SplitArm(el, out var elseHead, out tail!):
                    replaced = f with { Else = elseHead };
                    return true;
                // An else-if chain: `if … else if (P) { L: tail }` — the nested If
                // hangs off the Else slot, not a block statement list. Extract
                // within it and rebuild the chain spine.
                case If f when f.Else is If nested && TryExtract(nested, out var newNested, out tail!):
                    replaced = f with { Else = newNested };
                    return true;
                case Block nb when SplitArm(nb, out var head, out tail!):
                    replaced = head;
                    return true;
                // Under a label (ceval's `TARGET_op: { … PRED_op: … }` case body, `retry: if (…) { … }`): the
                // label stays on what is left of the statement.
                case Labeled outer when TryExtract(outer.Body, out var labelled, out tail!):
                    replaced = outer with { Body = labelled };
                    return true;
            }
            replaced = s;
            tail = new List<CStmt>();
            return false;
        }

        /// <summary>Split a block at <c>label:</c> (top level only): head keeps
        /// everything before it plus the re-entry <c>goto label;</c>.</summary>
        private bool SplitArm(CStmt arm, out CStmt head, out List<CStmt> tail)
        {
            if (arm is Block ab)
            {
                for (var k = 0; k < ab.Stmts.Count; k++)
                {
                    if (Declares(ab.Stmts[k], _label))
                    {
                        tail = ab.Stmts.Skip(k).ToList();
                        var headStmts = HoistDecls(ab.Stmts.Take(k));
                        headStmts.Add(new Goto(_label));
                        head = new Block(headStmts) { Pos = ab.Pos };
                        return true;
                    }
                }
            }
            head = arm;
            tail = new List<CStmt>();
            return false;
        }

        /// <summary>Whether <paramref name="body"/> declares the label as one of its
        /// top-level statements. A body that is that labeled statement has its braces by now.</summary>
        private bool DeclaresAtTop(CStmt? body) => body is Block b && b.Stmts.Any(x => Declares(x, _label));

        /// <summary>A statement that is the whole body of another (of a loop, an <c>if</c> arm, a label,
        /// a setjmp). A switch there gets the treatment of a one-statement block, since splitting it
        /// takes a statement list.</summary>
        private CStmt RewriteBody(CStmt s)
        {
            if (s is not Switch) { return RewriteStmt(s); }
            var list = RewriteList([s]);
            return list is [var one] ? one : new Block(list) { Pos = s.Pos };
        }

        private CStmt RewriteStmt(CStmt s) => s switch
        {
            Block b => Rewrite(b),
            Seq q => new Seq(q.Stmts.Select(RewriteStmt).ToList()) { Pos = q.Pos },
            Labeled l => l with { Body = RewriteBody(l.Body) },
            If f => f with { Then = RewriteBody(f.Then), Else = f.Else is { } e ? RewriteBody(e) : null },
            While w => w with { Body = RewriteBody(w.Body) },
            DoWhile dw => dw with { Body = RewriteBody(dw.Body) },
            For fo => fo with { Body = RewriteBody(fo.Body) },
            SetjmpRegion r => RewriteRegion(r),
            CaseLabelStmt cl => cl with { Body = RewriteBody(cl.Body) },
            Switch sw => sw with
            {
                Sections = sw.Sections.Select(RewriteSection).ToList(),
            },
            _ => s,
        };

        /// <summary>What a <c>longjmp</c> comes back to. What a split inside it moves out goes ahead of the outermost region, in
        /// a block with it: left in the body, its storage would be reset when the body runs again.</summary>
        private CStmt RewriteRegion(SetjmpRegion r)
        {
            _regions++;
            var rewritten = r with { Body = Rewrite(r.Body) };
            _regions--;
            return _regions == 0 && _hoisted.Count > 0 ? new Block([.. _hoisted, rewritten]) { Pos = r.Pos } : rewritten;
        }

        /// <summary>A case section's body gets the statement-list treatment, so a label nested
        /// in it is hoisted to the section's top level.</summary>
        private SwitchSection RewriteSection(SwitchSection sec)
            => Done ? sec : new SwitchSection(sec.Labels, RewriteList(sec.Body));
    }

    /// <summary>Whether a statement ends control flow: nothing after it in its list runs by
    /// falling off it. A loop does when its body ends in a <c>goto</c> or <c>return</c> (the
    /// <c>do { …; goto exit; } while (0)</c> of a statement macro, sre's RETURN_FAILURE); its
    /// own <c>break</c> and <c>continue</c> only leave the loop.</summary>
    private static bool EndsFlow(CStmt s) => EndsFlow(s, inLoop: false);

    private static bool EndsFlow(CStmt s, bool inLoop) => s switch
    {
        Return or Goto => true,
        Break or Continue => !inLoop,
        Block b => b.Stmts.Count > 0 && EndsFlow(b.Stmts[^1], inLoop),
        Seq q => q.Stmts.Count > 0 && EndsFlow(q.Stmts[^1], inLoop),
        Labeled l => EndsFlow(l.Body, inLoop),
        If { Else: { } el } f => EndsFlow(f.Then, inLoop) && EndsFlow(el, inLoop),
        DoWhile dw => EndsFlow(dw.Body, inLoop: true),
        _ => false,
    };

    /// <summary>Split a declaration into its storage and what runs where it stood. A declarator for which
    /// <paramref name="storageFor"/> names a list gets its storage there (defaulted), and its initializer stays in
    /// <paramref name="kept"/> as an assignment (<see cref="ArrayStore"/> for an array's). A <c>constexpr</c> variable is
    /// its value and takes it along, folded: its initializer may name what stays behind (in C, or a zig <c>const</c> whose
    /// value folds). A variable-length array stays where it is, since C forbids a jump into
    /// its scope (C11 6.8.6.1), unless a <c>longjmp</c> <paramref name="comesBack"/> there: it finds the array by the pointer to
    /// it, which moves. Every other statement goes to <paramref name="kept"/>, through <paramref name="other"/> when
    /// given.</summary>
    private static void SplitDecl(CStmt st, Func<Symbol, List<CStmt>?> storageFor, List<CStmt> kept, Action<Symbol>? rename = null,
        Func<CStmt, CStmt>? other = null, bool comesBack = false)
    {
        switch (st)
        {
            case DeclStmt ds when ds.Decls.Any(d => storageFor(d.Sym) is not null):
                foreach (var d in ds.Decls)
                {
                    if (storageFor(d.Sym) is not { } storage)
                    {
                        kept.Add(ds with { Decls = new[] { d } });
                        continue;
                    }
                    rename?.Invoke(d.Sym);
                    var keeps = d.Sym.IsConstexpr && d.Init is not null ? IrModule.ConstexprValue(d.Sym) : null;
                    storage.Add(new DeclStmt(new[] { new LocalDecl(d.Sym, keeps) }) { MaybeUnused = ds.MaybeUnused, Pos = ds.Pos });
                    if (d.Init is { } init && !d.Sym.IsConstexpr)
                    {
                        var target = new VarRef(d.Sym) { Type = d.Sym.Type, IsLValue = true };
                        kept.Add(new ExprStmt(new Assign(null, target, init) { Type = d.Sym.Type }) { Pos = ds.Pos });
                    }
                }
                break;
            case ArrayDecl ad when !ad.IsVariableLength && (ad.Inits is null || ad.CountExpr is LitInt) && storageFor(ad.Sym) is { } into:
                rename?.Invoke(ad.Sym);
                into.Add(ad with { CountExpr = FoldConstexprs(ad.CountExpr), Inits = null });
                if (ad is { Inits: { } elems, CountExpr: LitInt { Value: { } count } })
                {
                    kept.Add(new ArrayStore(ad.Sym, ad.Element, count, elems) { Pos = ad.Pos });
                }
                break;
            case ArrayDecl { IsVariableLength: true } ad when comesBack && storageFor(ad.Sym) is { } ahead:
                rename?.Invoke(ad.Sym);
                ahead.Add(new DeclStmt([new LocalDecl(ad.Sym, null)]) { Pos = ad.Pos });
                kept.Add(ad with { IsDeclaredAhead = true });
                break;
            case Seq q:
                foreach (var x in q.Stmts) { SplitDecl(x, storageFor, kept, rename, other, comesBack); }
                break;
            default:
                kept.Add(other is null ? st : other(st));
                break;
        }
    }

    /// <summary>The count of an array whose storage moves, with the value of every <c>constexpr</c> variable it names in
    /// place of the name (<c>char b[sizeof(va_list) * k]</c>), since the variable may stay behind. It looks into what
    /// <see cref="ArrayDecl.IsVariableLength"/> takes for a constant.</summary>
    private static CExpr? FoldConstexprs(CExpr? e) => e switch
    {
        VarRef { Sym: { IsConstexpr: true } sym } => IrModule.ConstexprValue(sym),
        Paren p when FoldConstexprs(p.Inner) is { } inner => p with { Inner = inner },
        Unary u when FoldConstexprs(u.Operand) is { } operand => u with { Operand = operand },
        Cast c when FoldConstexprs(c.Operand) is { } operand => c with { Operand = operand },
        Binary b when FoldConstexprs(b.Left) is { } left && FoldConstexprs(b.Right) is { } right => b with { Left = left, Right = right },
        CondExpr ce when FoldConstexprs(ce.Cond) is { } cond && FoldConstexprs(ce.Then) is { } then && FoldConstexprs(ce.Else) is { } otherwise
            => ce with { Cond = cond, Then = then, Else = otherwise },
        _ => e,
    };

    /// <summary>
    /// In C a variable exists from the moment control enters its block, however control gets to a use of it
    /// (C11 6.2.4p6): a <c>goto</c> may jump past its declaration (pythonrun.c's <c>goto done;</c> before
    /// <c>PyObject *dict = …</c>), and a <c>switch</c> may enter at a later case. C# requires it definitely
    /// assigned there (CS0165), so the storage of such a variable goes ahead of the jump, defaulted, and its
    /// initializer stays where it ran (<see cref="SplitDecl"/>). The storage goes to the start of the block, so that
    /// no jump back runs it again while the block lives. A declaration with no jump before it is untouched.
    /// </summary>
    private static Block DeclareBeforeGotos(Block body) => (Block)Declare(body, []);

    /// <summary><see cref="DeclareBeforeGotos(Block)"/> over one statement. <paramref name="storage"/> gathers what goes
    /// to the start of the block around <paramref name="s"/>.</summary>
    private static CStmt Declare(CStmt s, List<CStmt> storage) => s switch
    {
        Block b => DeclareBlock(b),
        Seq q => q with { Stmts = q.Stmts.Select(x => Declare(x, storage)).ToList() },
        Labeled l => l with { Body = Declare(l.Body, storage) },
        If f => f with { Then = Declare(f.Then, storage), Else = f.Else is { } e ? Declare(e, storage) : null },
        While w => w with { Body = Declare(w.Body, storage) },
        DoWhile dw => dw with { Body = Declare(dw.Body, storage) },
        For fo => fo with { Body = Declare(fo.Body, storage) },
        CaseLabelStmt cl => cl with { Body = Declare(cl.Body, storage) },
        SetjmpRegion r => DeclareRegion(r, storage),
        Switch sw => DeclareSwitch(sw, null),
        _ => s,
    };

    /// <summary>A block with its storage at its start.</summary>
    private static Block DeclareBlock(Block b)
    {
        var storage = new List<CStmt>();
        var afterGoto = false;
        var stmts = DeclareList(b.Stmts, storage, ref afterGoto);
        return b with { Stmts = [.. storage, .. stmts] };
    }

    /// <summary>What a <c>longjmp</c> comes back to runs again, and it is no block of its own in C (it is the rest of one), so
    /// its storage goes to the block around it: declared inside, a variable would be reset on the second run. So does that of a
    /// <c>switch</c> it starts with, which is one on the value: another case finds what the last one left.</summary>
    private static CStmt DeclareRegion(SetjmpRegion r, List<CStmt> storage)
    {
        var afterGoto = false;
        var body = new List<CStmt>();
        var rest = r.Body.Stmts;
        if (rest is [Switch onValue, ..])
        {
            body.Add(DeclareSwitch(onValue, storage));
            afterGoto = ContainsGoto(onValue);
            rest = rest.Skip(1).ToList();
        }
        body.AddRange(DeclareList(rest, storage, ref afterGoto, comesBack: r.Point is not null));
        return r with { Body = r.Body with { Stmts = body } };
    }

    /// <summary>One statement list: a declaration that follows a statement holding a <c>goto</c> puts its storage in
    /// <paramref name="storage"/>. <paramref name="alsoAhead"/> names a list for a variable that needs its storage
    /// elsewhere whether or not a <c>goto</c> precedes it. <paramref name="comesBack"/> as for <see cref="SplitDecl"/>.</summary>
    private static List<CStmt> DeclareList(IEnumerable<CStmt> list, List<CStmt> storage, ref bool afterGoto,
        Func<Symbol, List<CStmt>?>? alsoAhead = null, bool comesBack = false)
    {
        var result = new List<CStmt>();
        foreach (var st in list)
        {
            var jumped = afterGoto;
            var next = st;
            // `L: int x = 1;` (C23): the labels stay, the declaration is split like any other.
            if (UnderLabels(st) is DeclStmt or ArrayDecl or Seq)
            {
                result.AddRange(StackedLabels(st).Select(Mark));
                next = UnderLabels(st);
            }
            if (next is DeclStmt or ArrayDecl or Seq)
            {
                SplitDecl(next, sym => alsoAhead?.Invoke(sym) ?? (jumped ? storage : null), result,
                    other: x => Declare(x, storage), comesBack: comesBack);
            }
            else
            {
                result.Add(Declare(next, storage));
            }
            afterGoto |= ContainsGoto(st);
        }
        return result;
    }

    /// <summary>A switch's case sections. A variable declared directly in a section and named in a later one (C# sees the
    /// name, but not that it is assigned) puts its storage ahead of the switch. So does nothing else unless a section
    /// needs it, since a dispatch switch runs often. Storage for a jump inside a section stays in the part that holds
    /// the declaration, after the label it starts with: <c>RenderSwitch</c> may move a labelled tail out of the switch
    /// (ceval's <c>PREDICTED(op)</c>), and the tail keeps its locals. A part another one jumps into the middle of, or
    /// whose start runs again, puts its storage ahead of the switch too. <paramref name="around"/> takes the storage that
    /// goes ahead of the switch; when null, the switch gets a block of its own for it.</summary>
    private static CStmt DeclareSwitch(Switch sw, List<CStmt>? around)
    {
        var ahead = new List<CStmt>();
        var moves = MovesOutOfSwitch(sw);
        // Two parts for each section: what stays, and the tail that leaves the switch (all of it, or nothing).
        var parts = new List<List<CStmt>>();
        for (var si = 0; si < sw.Sections.Count; si++)
        {
            var eff = Effective(sw.Sections[si]);
            var cut = moves.Whole.Contains(si) ? 0 : moves.Cuts.GetValueOrDefault(si, 0);
            parts.Add(eff.Take(cut).ToList());
            parts.Add(eff.Skip(cut).ToList());
        }
        var flow = new PartFlow(parts);

        var sections = new List<SwitchSection>(sw.Sections.Count);
        for (var si = 0; si < sw.Sections.Count; si++)
        {
            var sec = sw.Sections[si];
            var wrapped = sec.Body is [Block only] ? only : null;
            // Only a bare section's declarations are visible to the sections after it.
            var later = wrapped is null ? sw.Sections.Skip(si + 1).SelectMany(x => x.Body).ToList() : [];
            List<CStmt>? NamedLater(Symbol sym)
            {
                var one = new HashSet<Symbol>(ReferenceEqualityComparer.Instance) { sym };
                return later.Any(x => MayName(x, one)) ? ahead : null;
            }
            var afterGoto = false;
            var body = new List<CStmt>();
            for (var p = 2 * si; p < 2 * si + 2; p++)
            {
                body.AddRange(DeclarePart(parts[p], ahead, ref afterGoto, NamedLater, flow.RunsAgain(p), flow.EnteredAt(p)));
            }
            sections.Add(sec with { Body = wrapped is null ? body : new List<CStmt> { wrapped with { Stmts = body } } });
        }
        var result = sw with { Sections = sections };
        if (around is not null)
        {
            around.AddRange(ahead);
            return result;
        }
        return ahead.Count == 0 ? result : new Block([.. ahead, result]) { Pos = sw.Pos };
    }

    /// <summary>One part of a case section (all of it, or what stays or moves when its tail leaves the switch). Its storage
    /// goes to its start, after the labels it starts with. That is not enough, and the storage goes ahead of the switch,
    /// when the part's start <paramref name="runsAgain"/> while its variables live, or when another part jumps into the
    /// middle of it, past its start (<paramref name="enteredAt"/>, the index of the last statement so reached, or -1): the
    /// variables declared up to there need it even with no <c>goto</c> before them.</summary>
    private static List<CStmt> DeclarePart(List<CStmt> part, List<CStmt> ahead, ref bool afterGoto,
        Func<Symbol, List<CStmt>?> namedLater, bool runsAgain, int enteredAt)
    {
        if (part.Count == 0) { return part; }
        var labels = StackedLabels(part[0]).ToList();
        var first = UnderLabels(part[0]);
        var storage = new List<CStmt>();
        var passed = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        foreach (var st in part.Take(enteredAt + 1)) { CollectDeclared(UnderLabels(st), passed); }
        var result = DeclareList([first, .. part.Skip(1)], runsAgain || enteredAt >= 0 ? ahead : storage, ref afterGoto,
            sym => namedLater(sym) ?? (passed.Contains(sym) ? ahead : null));
        if (labels.Count == 0) { return [.. storage, .. result]; }
        // The label's statement stays under it when nothing has to come between them.
        if (storage.Count == 0 && first is not (DeclStmt or ArrayDecl or Seq) && result.Count > 0)
        {
            for (var i = labels.Count - 1; i >= 0; i--) { result[0] = new Labeled(labels[i], result[0]) { Pos = part[0].Pos }; }
            return result;
        }
        return [.. labels.Select(Mark), .. storage, .. result];
    }

    /// <summary>The variables <paramref name="s"/> declares in the block it stands in.</summary>
    private static void CollectDeclared(CStmt s, HashSet<Symbol> into)
    {
        switch (s)
        {
            case DeclStmt d: foreach (var ld in d.Decls) { into.Add(ld.Sym); } break;
            case ArrayDecl a: into.Add(a.Sym); break;
            case Seq q: foreach (var x in q.Stmts) { CollectDeclared(x, into); } break;
        }
    }

    /// <summary>How control gets from one part of a switch to another: by falling into the next, or by a <c>goto</c>.</summary>
    private sealed class PartFlow
    {
        private readonly IReadOnlyList<List<CStmt>> _parts;
        private readonly List<HashSet<string>> _labels = new();
        private readonly List<List<string>> _gotos = new();

        public PartFlow(IReadOnlyList<List<CStmt>> parts)
        {
            _parts = parts;
            foreach (var part in parts)
            {
                var labels = new HashSet<string>(StringComparer.Ordinal);
                var gotos = new List<string>();
                foreach (var st in part)
                {
                    CollectLabels(st, labels);
                    CollectGotos(st, gotos, nestedSwitches: true);
                }
                _labels.Add(labels);
                _gotos.Add(gotos);
            }
        }

        /// <summary>Whether control, having run part <paramref name="p"/>, can get to its start again without leaving the
        /// switch: by a <c>goto</c> to a label it starts with, or by falling in from a part it reaches.</summary>
        public bool RunsAgain(int p)
        {
            var seen = new HashSet<int>();
            var todo = new Stack<int>([p]);
            while (todo.TryPop(out var from))
            {
                foreach (var (to, atStart) in Next(from))
                {
                    if (to == p && atStart) { return true; }
                    if (seen.Add(to)) { todo.Push(to); }
                }
            }
            return false;
        }

        /// <summary>The index of the last statement of part <paramref name="p"/> that another part jumps to past the part's
        /// start, or -1.</summary>
        public int EnteredAt(int p)
        {
            var part = _parts[p];
            if (part.Count == 0) { return -1; }
            var targets = new HashSet<string>(_gotos.Where((_, q) => q != p).SelectMany(g => g), StringComparer.Ordinal);
            targets.ExceptWith(StackedLabels(part[0]));
            return part.FindLastIndex(st => StackedLabels(st).Any(targets.Contains));
        }

        private IEnumerable<(int Part, bool AtStart)> Next(int p)
        {
            var part = _parts[p];
            if (p + 1 < _parts.Count && !(part.Count > 0 && EndsFlow(part[^1]))) { yield return (p + 1, true); }
            foreach (var label in _gotos[p])
            {
                for (var q = 0; q < _parts.Count; q++)
                {
                    if (_labels[q].Contains(label)) { yield return (q, Declares(_parts[q][0], label)); }
                }
            }
        }

        private static void CollectLabels(CStmt s, HashSet<string> into)
        {
            if (s is Labeled l) { into.Add(l.Name); }
            foreach (var sub in s.SubStatements()) { CollectLabels(sub, into); }
        }
    }

    /// <summary>A label on an empty statement.</summary>
    private static CStmt Mark(string label) => new Labeled(label, new Block(Array.Empty<CStmt>()));

    /// <summary>Whether a statement contains a <c>goto</c> anywhere.</summary>
    private static bool ContainsGoto(CStmt? s) => s switch
    {
        null => false,
        Goto => true,
        Block b => b.Stmts.Any(ContainsGoto),
        Seq q => q.Stmts.Any(ContainsGoto),
        Labeled l => ContainsGoto(l.Body),
        If f => ContainsGoto(f.Then) || ContainsGoto(f.Else),
        While w => ContainsGoto(w.Body),
        DoWhile dw => ContainsGoto(dw.Body),
        For fo => ContainsGoto(fo.Body),
        CaseLabelStmt cl => ContainsGoto(cl.Body),
        SetjmpRegion r => ContainsGoto(r.Body),
        Switch sw => sw.Sections.Any(sec => sec.Body.Any(ContainsGoto)),
        _ => false,
    };

    /// <summary>The body of a loop statement, or null for any other statement.</summary>
    private static CStmt? LoopBody(CStmt s) => s switch
    {
        While w => w.Body,
        DoWhile dw => dw.Body,
        For fo => fo.Body,
        _ => null,
    };

    /// <summary>
    /// Lower the loop <paramref name="s"/> to labels and gotos at its own level, so a
    /// label inside its body becomes hoistable (C lets a <c>goto</c> jump into a loop
    /// body; C# does not):
    /// <code>
    ///   for (init; cond; post) body
    /// </code>
    /// becomes the statements
    /// <code>
    ///   init; __loopN_top: ; if (!cond) goto __loopN_end; body'
    ///   __loopN_cont: ; post; goto __loopN_top; __loopN_end: ;
    /// </code>
    /// where <c>body'</c> is <c>body</c> with the loop's own <c>break</c> /
    /// <c>continue</c> (not those of a nested loop, nor the <c>break</c> of a nested
    /// switch) turned into <c>goto __loopN_end</c> / <c>goto __loopN_cont</c>.
    /// <c>while</c> and <c>do … while</c> lower the same way, and a label is emitted
    /// only when something jumps to it. A comma list in the init or post becomes one
    /// statement per operand. An init that declares variables comes in a block with all
    /// of this, so their names stay the loop's: a sibling loop may declare the same ones.
    /// </summary>
    private static List<CStmt>? FlattenLoop(CStmt s, int n)
    {
        var top = $"__loop{n}_top";
        var cont = $"__loop{n}_cont";
        var end = $"__loop{n}_end";
        CStmt ExitUnless(CExpr cond) => new If(new Unary(UnOp.LogNot, cond) { Type = CType.Int }, new Goto(end), null);
        var stmts = new List<CStmt>();
        CStmt body;
        switch (s)
        {
            case While w:
                body = RetargetJumps(w.Body, end, top);
                stmts.Add(Mark(top));
                stmts.Add(ExitUnless(w.Cond));
                stmts.Add(body);
                stmts.Add(new Goto(top));
                stmts.Add(Mark(end));
                return stmts;
            case DoWhile dw:
                body = RetargetJumps(dw.Body, end, cont);
                stmts.Add(Mark(top));
                stmts.Add(body);
                if (JumpsTo(body, cont)) { stmts.Add(Mark(cont)); }
                stmts.Add(new If(dw.Cond, new Goto(top), null));
                if (JumpsTo(body, end)) { stmts.Add(Mark(end)); }
                return stmts;
            case For { Init: { } declared and not ExprStmt } fo:
                stmts.Add(declared);
                stmts.AddRange(FlattenLoop(fo with { Init = null }, n) ?? []);
                return [new Block(stmts) { Pos = fo.Pos }];
            case For fo:
                body = RetargetJumps(fo.Body, end, cont);
                if (fo.Init is ExprStmt { Expr: var init }) { stmts.AddRange(ExprStmts(init)); }
                stmts.Add(Mark(top));
                if (fo.Cond is { } c) { stmts.Add(ExitUnless(c)); }
                stmts.Add(body);
                if (JumpsTo(body, cont)) { stmts.Add(Mark(cont)); }
                if (fo.Post is { } post) { stmts.AddRange(ExprStmts(post)); }
                stmts.Add(new Goto(top));
                if (fo.Cond is not null || JumpsTo(body, end)) { stmts.Add(Mark(end)); }
                return stmts;
            default:
                return null;
        }
    }

    /// <summary>One expression statement per operand of a for-init / for-update comma
    /// list (a <see cref="CommaSeq"/> renders as <c>a, b</c>, legal only in a
    /// <c>for</c> header).</summary>
    private static IEnumerable<CStmt> ExprStmts(CExpr e)
        => e is CommaSeq cs ? cs.Items.Select(x => (CStmt)new ExprStmt(x)) : new CStmt[] { new ExprStmt(e) };

    /// <summary>Turn a loop body's own <c>break</c> / <c>continue</c> into gotos (a null
    /// <paramref name="continueLabel"/> keeps <c>continue</c>, for a case tail leaving its
    /// switch but not its loop); a nested loop keeps both, a nested switch keeps its
    /// <c>break</c>.</summary>
    private static CStmt RetargetJumps(CStmt s, string breakLabel, string? continueLabel)
    {
        CStmt Walk(CStmt st, bool inSwitch) => st switch
        {
            Break when !inSwitch => new Goto(breakLabel) { Pos = st.Pos },
            Continue when continueLabel is not null => new Goto(continueLabel) { Pos = st.Pos },
            Block b => b with { Stmts = b.Stmts.Select(x => Walk(x, inSwitch)).ToList() },
            Seq q => q with { Stmts = q.Stmts.Select(x => Walk(x, inSwitch)).ToList() },
            Labeled l => l with { Body = Walk(l.Body, inSwitch) },
            If f => f with { Then = Walk(f.Then, inSwitch), Else = f.Else is { } e ? Walk(e, inSwitch) : null },
            CaseLabelStmt cl => cl with { Body = Walk(cl.Body, inSwitch) },
            SetjmpRegion r => r with { Body = (Block)Walk(r.Body, inSwitch) },
            Switch sw => sw with
            {
                Sections = sw.Sections
                    .Select(sec => sec with { Body = sec.Body.Select(x => Walk(x, inSwitch: true)).ToList() })
                    .ToList(),
            },
            // A nested loop owns its break and continue.
            _ => st,
        };
        return Walk(s, inSwitch: false);
    }

    /// <summary>Whether <paramref name="s"/> contains a <c>goto</c> to
    /// <paramref name="label"/>.</summary>
    private static bool JumpsTo(CStmt? s, string label) => s switch
    {
        null => false,
        Goto g => g.Label == label,
        Block b => b.Stmts.Any(x => JumpsTo(x, label)),
        Seq q => q.Stmts.Any(x => JumpsTo(x, label)),
        Labeled l => JumpsTo(l.Body, label),
        If f => JumpsTo(f.Then, label) || JumpsTo(f.Else, label),
        While w => JumpsTo(w.Body, label),
        DoWhile dw => JumpsTo(dw.Body, label),
        For fo => JumpsTo(fo.Body, label),
        CaseLabelStmt cl => JumpsTo(cl.Body, label),
        SetjmpRegion r => JumpsTo(r.Body, label),
        Switch sw => sw.Sections.Any(sec => sec.Body.Any(x => JumpsTo(x, label))),
        _ => false,
    };
}

/// <summary>The initializer of an array whose declaration <see cref="GotoScopeNormalizer"/> moved ahead of it: stores
/// <paramref name="Elems"/>, and then zeros, into the <paramref name="Count"/> elements of <paramref name="Sym"/>, at the
/// place the declaration stood.</summary>
internal sealed record ArrayStore(Symbol Sym, CType Element, long Count, IReadOnlyList<CExpr> Elems) : CStmt;
