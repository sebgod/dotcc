#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Statements: <c>LowerBlock</c> / <c>LowerStmt</c> (the dispatch over every statement form, with
/// defer/errdefer), assignment (plain, compound, through a pointer, into an array, the const and narrowing checks) and
/// the plain <c>if</c> statement. The larger statement concerns live beside it: local declarations (LocalDecls), loops
/// (Loops), labeled blocks (Labeled), switches (Switch), captures (Captures), comptime statements (ComptimeExec) and
/// conditions (Conditions), control flow as a value (ValueFlow), returns and catch / orelse fallbacks (Returns), the ANF
/// statement hoist (Hoist) and error sets (ErrorSets). One concern of the <see cref="ZigLowering"/> binder; class doc +
/// shared state live in the main file.</summary>
internal sealed partial class ZigLowering
{

    // ---- statements ------------------------------------------------------

    private Block LowerBlock(Item block)
    {
        var items = new List<Item>();
        switch (block.Content)
        {
            case Zig.Block b: items.AddRange(Flatten(b.Arg1)); break;
            default: throw new IrUnsupportedException("zig block: " + (block.Content?.GetType().Name ?? "null"));
        }
        return new Block(LowerStmtsWithDefers(items, 0));
    }
    /// <summary>Lower a block's statement items, restructuring <c>defer</c>/<c>errdefer</c> into
    /// nested <see cref="DeferGuard"/>s (Milestone H). Each guard wraps the statements that FOLLOW
    /// it within the block (built by recursion), so nesting them in lexical declaration order yields
    /// Zig's LIFO cleanup — the last-declared defer/errdefer is innermost, hence runs first. A
    /// <c>defer</c> guards every exit (a try/finally); an <c>errdefer</c> only the error exit (a
    /// try/catch). The cleanup expression is lowered AT the defer's position (before the rest), so it
    /// resolves against the variables in scope there — and runs reading their values at scope exit
    /// (its render site is the finally/catch), matching Zig's defer semantics.</summary>
    private List<CStmt> LowerStmtsWithDefers(List<Item> items, int start)
    {
        var stmts = new List<CStmt>();
        for (int i = start; i < items.Count; i++)
        {
            var it = items[i];
            Item? cleanupBody;
            bool onErrorOnly;
            switch (it.Content)
            {
                case Zig.StmtDefer d:    cleanupBody = d.Arg1; onErrorOnly = false; break;
                // `errdefer comptime unreachable;` (std.hash_map's putAssumeCapacityNoClobber): zig's compile-time
                // assertion that no error return follows. Valid zig never runs its body, so it lowers to nothing.
                case Zig.StmtErrdefer { Arg1: var assertItem } when IsComptimeUnreachableStmt(assertItem):
                    continue;
                case Zig.StmtErrdefer d: cleanupBody = d.Arg1; onErrorOnly = true;  break;
                default:
                    var lowered = LowerStmt(it);
                    stmts.Add(lowered);
                    // A statement that comptime-folded to an unconditional terminator (a taken
                    // `if (n < 2) return n;` in a generic instance, wall-plan W3a; debug.zig's
                    // `if (!runtime_safety) return;` under dotcc's ReleaseFast) makes the REST of the
                    // block comptime-DEAD, which zig does not analyse: stop, so a pruned branch's generic
                    // calls never instantiate and a name only the other mode declares (`.locked`) is never
                    // resolved. Sound everywhere: zig rejects unreachable code after a plain terminator,
                    // so only a folded one can have statements after it.
                    if (Terminates(lowered)) { return stmts; }
                    continue;
            }
            // An `errdefer` makes the function's later `return error.X` propagate via a thrown
            // ZigErrorReturn (so it reaches this catch) — flagged BEFORE lowering the rest, so every
            // statement the guard wraps sees it (a guarded error-return always follows its errdefer
            // lexically, hence is lowered after this point).
            if (onErrorOnly) { _currentFnHasErrdefer = true; }
            var cleanup = LowerStmt(cleanupBody);
            var rest = new Block(LowerStmtsWithDefers(items, i + 1));
            stmts.Add(new DeferGuard(rest, cleanup, onErrorOnly));
            return stmts;   // the remaining statements now live inside the guard
        }
        return stmts;
    }
    /// <summary>Lower a statement <c>if</c> (<c>stmtIf</c> / <c>stmtIfThen</c>): a plain one through
    /// <see cref="LowerIfStmt"/>, and one with a payload on either side through <see cref="LowerIfCapture"/>, which binds an
    /// optional's payload (<c>|x|</c>, or <c>|*x|</c> pointing at it) or an error union's value and error
    /// (<c>else |e|</c>).</summary>
    private CStmt LowerIfStatement(Item cond, Item? payload, Item then, Item? elseClause)
    {
        var (capture, byRef, _) = PayloadParts(payload);
        var (elseBody, errName) = ElseStmtParts(elseClause);
        return capture is null && errName is null
            ? LowerIfStmt(cond, then, elseBody)
            : LowerIfCapture(cond, capture ?? "_", then, elseBody, errName, byRef, thenCaptured: capture is not null);
    }
    /// <summary>The statement and error-capture name of an <c>else Payload? Stmt</c> clause (null for none). An error
    /// capture is by value: zig has no <c>else |*e|</c>.</summary>
    private static (Item? Body, string? ErrName) ElseStmtParts(Item? elseClause)
    {
        if (elseClause?.Content is not Zig.ElseStmt e) { return (null, null); }
        var (errName, errByRef, _) = PayloadParts(e.Arg1);
        if (errByRef) { throw new IrUnsupportedException("zig `else |*e|`: an error capture cannot be by reference"); }
        return (e.Arg2, errName);
    }
    private CStmt LowerStmt(Item stmt)
    {
        if (IsRuntimeLoopStmt(stmt.Content) && !ReferenceEquals(_loopBeingWrapped, stmt))
        {
            return LowerLoopWithBreakTarget(stmt);
        }
        switch (stmt.Content)
        {
            // A `const` may be a comptime allocator/namespace binding (`const std = @import("std");`,
            // `const a = std.heap.page_allocator;`) — recorded with NO runtime decl (Milestone F).
            case Zig.ConstDecl d:       return DeclOrComptime(d.Arg1, null, d.Arg3);
            case Zig.ConstDeclTyped d:  return DeclOrComptime(d.Arg1, d.Arg3, d.Arg5);
            case Zig.VarDecl d:         return DeclOf(d.Arg1, null, d.Arg3);
            case Zig.VarDeclTyped d:    return DeclOf(d.Arg1, d.Arg3, d.Arg5);
            // The shared VarDecl nonterminal lets a statement-position `threadlocal var` parse;
            // real zig allows `threadlocal` only at container level, so reject it like zig does.
            case Zig.VarDeclThreadLocal:
                throw new IrUnsupportedException(
                    "'threadlocal' is only allowed on a container-level `var` (a function-local threadlocal is rejected by real zig too)");
            // An in-function container decl (wall-plan W2): `const P = struct { … };` inside a body.
            // Registered on the fly into the module type section (top-level containers pre-register in
            // pass 0; a local one is first seen here mid-pass-2) and emits NO runtime statement. A local
            // enum / union (task #111) registers the same way, fields only.
            case Zig.StructDecl s:       return LowerLocalStruct(Tok(s.Arg1), s.Arg5, AggregateLayout.Default);
            case Zig.ExternStructDecl s: return LowerLocalStruct(Tok(s.Arg1), s.Arg6, AggregateLayout.Sequential);
            case Zig.PackedStructDecl s: return LowerLocalStruct(Tok(s.Arg1), s.Arg6, AggregateLayout.Packed);
            case Zig.PackedStructDeclBacked s: return LowerLocalStruct(Tok(s.Arg1), s.Arg9, AggregateLayout.Packed);
            case Zig.EnumDecl d:          return LowerLocalEnumOrUnion(Tok(d.Arg1), d);
            case Zig.EnumDeclTyped d:     return LowerLocalEnumOrUnion(Tok(d.Arg1), d);
            case Zig.UnionDecl d:         return LowerLocalEnumOrUnion(Tok(d.Arg1), d);
            // `const/var x: T align(N)/linksection(".s") = e;` (Milestone R, part 5) — the modifiers
            // are a no-op on the managed target, so lower exactly like the unmodified typed decl
            // (the DeclMods arg is ignored). RhsExpr is one slot right of the Type (DeclMods between).
            case Zig.ConstDeclTypedMods d: return DeclOrComptime(d.Arg1, d.Arg3, d.Arg6);
            case Zig.VarDeclTypedMods d:   return DeclOf(d.Arg1, d.Arg3, d.Arg6);
            case Zig.ConstDeclMods d:      return DeclOrComptime(d.Arg1, null, d.Arg4);  // const IDENT DeclMods = RhsExpr ;
            case Zig.VarDeclMods d:        return DeclOf(d.Arg1, null, d.Arg4);
            // `const a, const b = e;` (Milestone G) — destructure a tuple value: single-eval the
            // RHS, then bind each name to its positional element. See LowerDestructure.
            case Zig.StmtDestructure sd: return LowerDestructure(sd);
            // `return E;` — E may contain a hoistable catch/orelse in a sub-expression (ANF), so lower
            // under a hoist buffer (the hoisted temps run before the `return`).
            case Zig.StmtReturn r:      return Hoisted(() => LowerReturn(r.Arg1));
            case Zig.StmtReturnVoid:    return LowerReturnVoid();
            // `a catch return [x];` / `a orelse return [x];` as a STATEMENT (Milestone N, part 6) —
            // a control-flow early-out; the unwrapped value is discarded (common for a `!void` `a`).
            case Zig.StmtExpr e when IsControlFlowFallback(e.Arg0, out var cfL, out var cfC, out var cfCap, out var cfArm):
                return LowerControlFlowFallback(cfL, cfC, cfCap, cfArm, null);
            // `@setEvalBranchQuota(n);` — a COMPTIME budget setter (road-to-zig-std S7). It is a
            // statement because zig types it `void`; it raises the interpreter's step budget and emits
            // nothing, so no `_ = …;` discard is left behind.
            case Zig.StmtExpr { Arg0.Content: Zig.BuiltinCall { Arg2: not null } q } when Tok(q.Arg0) == "@setEvalBranchQuota":
                SetEvalBranchQuota(Flatten(q.Arg2));
                return new Seq(new List<CStmt>());
            // `@branchHint(.cold);` (hash_map's grow path, std's error paths): a layout hint to zig's optimizer
            // that must be a block's first statement; dotcc has nothing to emit for it.
            case Zig.StmtExpr { Arg0.Content: Zig.BuiltinCall { Arg2: not null } branchHint } when Tok(branchHint.Arg0) == "@branchHint":
                return new Seq(new List<CStmt>());
            // `@setRuntimeSafety(false);` (std.math.divCeil) / `@setFloatMode(.optimized);`: zig's per-scope safety and
            // float-mode switches. dotcc's C# is unchecked arithmetic with IEEE floats either way, so nothing to emit.
            case Zig.StmtExpr { Arg0.Content: Zig.BuiltinCall { Arg2: not null } scopeMode } when Tok(scopeMode.Arg0) is "@setRuntimeSafety" or "@setFloatMode":
                return new Seq(new List<CStmt>());
            // `@disableInstrumentation();` / `@disableIntrinsics();` (std's panic and memcpy paths): hints to
            // zig's own codegen, with nothing for dotcc to emit.
            case Zig.StmtExpr { Arg0.Content: Zig.BuiltinCall { Arg2: null } hint }
                when Tok(hint.Arg0) is "@disableInstrumentation" or "@disableIntrinsics":
                return new Seq(new List<CStmt>());
            // `comptime assert(c);` (std.math.cast's `comptime assert(@typeInfo(T) == .int);`): the assertion is
            // checked NOW. False is zig's compile error; true emits nothing. An `assert` returns void, which
            // the deferred comptime fold cannot splice, so it is never deferred. A condition that does not
            // fold here is taken on trust (a leniency: zig would evaluate it).
            case Zig.StmtExpr { Arg0.Content: Zig.PreComptime { Arg1.Content: Zig.CallArgs { Arg2: not null } ac } }
                when IsAssertCallee(ac.Arg0) && Flatten(ac.Arg2) is { Count: 1 } assertArgs:
            {
                bool? holds = TryFoldComptimeCondition(assertArgs[0]);
                if (holds is null)
                {
                    CExpr cond;
                    using (EnterThrowawayHoist()) { cond = LowerExpr(assertArgs[0]); }
                    holds = _ir.ConstEval(cond) is { } cv ? cv != 0 : null;
                }
                if (holds == false) { throw new IrUnsupportedException("zig: a `comptime assert(…)` failed (a compile error in zig)"); }
                return new Seq(new List<CStmt>());
            }
            // `if (opt) |p| if (n > 0) { … };` (std's Io/Writer.zig): an `if` expression standing as a statement (P3a).
            case Zig.StmtExpr e when IsStatementIf(e.Arg0): return LowerStatementIf(e.Arg0);
            case Zig.EmptyStmt:         return new Seq(new List<CStmt>());   // the `;` after a block-armed `if` expression statement
            case Zig.StmtExpr e:        return Hoisted(() => new ExprStmt(LowerExpr(e.Arg0)));

            // `x = value;`  → an assignment used as a statement. `_ = value;` is Zig's
            // explicit DISCARD (it forbids ignoring a non-void result) — lower it to a
            // bare expression statement, evaluated for its side effects.
            // A `catch`/`orelse` in the RHS (or a discarded `_ = f(a catch b())`) may hoist (ANF), so
            // lower the assignment under a hoist buffer.
            // `x op= y`, every operator (see LowerAssignOpStmt).
            case Zig.StmtAssign a:
                return LowerAssignOpStmt(a.Arg0, a.Arg1, a.Arg2);


            // if (cond) then [else else]  — `then`/`else`/`body` are themselves Stmts
            // (a single statement or a brace Block), which LowerStmt handles uniformly.
            // `if (c) S [else S]`, with an optional payload on either side (`if (opt) |x|`, `|*x|`, `if (eu) |v| … else |e| …`,
            // `if (eu) S else |e| S`); the no-`;` then-arm twin (`if (c) f() else …`, `if (c) i += 1 else …`) is the same.
            case Zig.StmtIf f:          return LowerIfStatement(f.Arg2, f.Arg4, f.Arg5, f.Arg6);
            case Zig.StmtIfThen f:      return LowerIfStatement(f.Arg2, f.Arg4, f.Arg5, f.Arg6);
            case Zig.StmtComptimeIf f:     return LowerComptimeIfStmt(f.Arg3, f.Arg5, null);
            case Zig.StmtComptimeIfElse f: return LowerComptimeIfStmt(f.Arg3, f.Arg5, f.Arg7);

            // An expression then-arm of a statement `if` (`if (c) f() else …`, `if (x) |s| s.close(io) else |_| {}`).
            case Zig.ThenExpr t:        return LowerArmStmt(t.Arg0);
            // The jump body of a statement `if` / prong (`if (c) return v else …`, `=> if (x) |v| break`), zig-grammar-peg P1b.
            case Zig.ReturnExpr or Zig.FbBreak or Zig.FbBreakLabel or Zig.FbBreakLabelValue or Zig.FbBreakValue
              or Zig.FbContinue or Zig.FbContinueLabel or Zig.FbContinueLabelValue:
                return LowerExitArm(stmt);
            case Zig.AssignArm a:                  return LowerAssignOpStmt(a.Arg0, a.Arg1, a.Arg2);
            // `while (c) [|x|] [: (cont)] body [else [|e|] body]` (zig's WhileStatement) and `for (objs) |caps| body [else body]`:
            // see LowerWhileStatement / LowerForStatement.
            case Zig.WhileStmt w:       return LowerWhileLoop(w.Arg2, w.Arg4, w.Arg5, w.Arg6, w.Arg7);
            case Zig.ForStmt f:         return LowerForLoop(f.Arg2, f.Arg6, f.Arg9, f.Arg10);
            // The no-`;` body twins (`for (…) |*n| n.* = f() orelse continue else …;`, zig's `AssignExpr else Statement`).
            case Zig.WhileStmtThen w:   return LowerWhileLoop(w.Arg2, w.Arg4, w.Arg5, w.Arg6, w.Arg7);
            case Zig.ForStmtThen f:     return LowerForLoop(f.Arg2, f.Arg6, f.Arg9, f.Arg10);
            // An else-less value loop where a statement stands (a prong body `=> for (xs) |x| f(x),`, std's Build.zig): its
            // value is void, so it is the statement loop.
            case Zig.WhileValue { Arg7: null } w: return LowerWhileLoop(w.Arg2, w.Arg4, w.Arg5, w.Arg6, null);
            case Zig.ForValue { Arg10: null } f:  return LowerForLoop(f.Arg2, f.Arg6, f.Arg9, null);
            case Zig.InlineForValue { Arg11: null } f: return LowerInlineForLoop(f.Arg3, f.Arg7, f.Arg10, null, stmt);
            case Zig.LabeledLoopExpr l when IsVoidLoop(l.Arg2): return LowerLabeledLoop(Tok(l.Arg0), l.Arg2);

            // `break;` / `continue;` — reuse the C IR loop-control nodes (the C# backend
            // renders them verbatim; valid inside the while/for forms above).
            // `return struct { pub fn inner … }.inner;` (the closure idiom): return the method as a function
            // value. An instance reified it when it was created; a plain function reifies it here.
            case Zig.ReturnStructMember rsm:
            {
                var method = ReifyClosureStruct(_currentFnName, rsm.Arg3, Tok(rsm.Arg6),
                    System.Array.Empty<TypeSeed>(), System.Array.Empty<ValueSeed>(),
                    System.Array.Empty<(string, bool, long, CType)>(), inBody: true);
                return new Return(FunctionValue(method));
            }
            case Zig.StmtBreak:    return LowerUnlabeledBreak();
            case Zig.StmtContinue: return new Continue();

            // `break v;` — an unlabeled value break (Milestone Y, part 2): yield `v` from the innermost
            // value-position loop (`while/for … else`). Assigns its result temp and jumps to its end
            // label (skipping the loop's `else`).
            // The value's hoisted pre-statements (a struct literal's array copy-in, task #78) belong right before the
            // break, after the block's own locals; the enclosing statement's hoist would run them before the block.
            case Zig.StmtBreakValue b: return Hoisted(() => LowerBreakValue(b.Arg1));

            // `break :blk v;` — yield a value from the enclosing labeled value-block (Milestone L,
            // part 2). Assigns the block's result temp and jumps to its end label (LowerLabeledBreak).
            case Zig.StmtBreakLabelValue b: return Hoisted(() => LowerLabeledBreak(Tok(b.Arg2), b.Arg3));

            // `lbl: while/for (…) { … }` — a labeled loop (Milestone L, part 3); `break :lbl;` /
            // `continue :lbl;` exit / next-iterate it (possibly an OUTER loop) via a goto.
            case Zig.LabeledLoop ll:       return LowerLabeledLoop(Tok(ll.Arg0), ll.Arg2);
            case Zig.StmtBreakLabel b:     return LowerLabeledLoopJump(Tok(b.Arg2), isContinue: false);
            case Zig.StmtContinueLabel c:  return LowerLabeledLoopJump(Tok(c.Arg2), isContinue: true);
            case Zig.StmtContinueLabelValue cv: return LowerSwitchContinue(Tok(cv.Arg2), cv.Arg3);

            // `lbl: { … break :lbl; … }` — a labeled block STATEMENT (task #130): a void block `break :lbl;` leaves.
            case Zig.LabeledBlockStmt lbs: return LowerLabeledBlockStmt(lbs.Arg0);

            // `inline for (lo..hi) |i| body` — comptime loop UNROLLING (Milestone T, part 3): replicate
            // the body once per index, with `i` bound to a compile-time constant in each copy.
            case Zig.InlineLoop il:        return LowerInlineLoop(il.Arg1);

            // `comptime var i = …;` — a compile-time value local (Milestone T, part 3). Tracked at
            // lowering time, no runtime decl; references substitute its current value (the `inline
            // while` counter).
            case Zig.ComptimeVarDecl cv:   return LowerComptimeVarDecl(cv.Arg1);

            // `comptime { … }` — a compile-time block statement (Milestone T, part 3): run the block's
            // comptime-value statements at lowering time, emit no runtime code.
            case Zig.ComptimeBlock cb:     return LowerComptimeBlock(cb.Arg1);
            // `comptime for (…) |…| { … }` (std's asn1/Oid.zig): runs at compile time, as a comptime block's body does.
            case Zig.ComptimeLoop cl:
                using (EnterSymbolScope())
                using (EnterComptime()) { ExecuteComptimeStmt(cl.Arg1); }
                return new Seq(new List<CStmt>());

            // `switch (subject) { prongs ,? } ;?` → the C IR Switch (subject=Arg2, prongs=Arg5; the optional
            // trailing comma and semicolon come after both). A tagged-union subject takes the capture path.
            case Zig.StmtSwitch s:         return LowerSwitchStmt(s.Arg2, s.Arg5);

            // A brace block in statement position (`Stmt -> Block`, pass-through).
            case Zig.Block:             return LowerBlock(stmt);
            // A value loop's brace-less body (`for (xs) |x| switch (x) { … } else v`): the expression runs as a statement.
            case Zig.LoopBodyExpr b:    return LowerArmStmt(b.Arg0);

            default: throw new IrUnsupportedException("zig statement: " + (stmt.Content?.GetType().Name ?? "null"));
        }
    }
    /// <summary>Lower a Zig compound assignment <c>target op= value</c> to the shared
    /// <see cref="Assign"/> node with a non-null <see cref="BinOp"/>. The C# backend renders a
    /// native <c>target op= value</c>, so the lvalue is evaluated EXACTLY ONCE — correct binding
    /// for a side-effecting lvalue like <c>a[i()] += 1</c> or <c>p.* += 1</c> (a textual
    /// <c>x = x op y</c> desugar would double-evaluate it). The RHS is sink-typed to the target
    /// type for parity with plain <see cref="Zig.StmtAssign"/> (harmless for a numeric RHS).</summary>
    private CStmt CompoundAssign(Item targetItem, BinOp op, Item valueItem)
        => TryAssignComptimeVar(targetItem, op, valueItem)
           ?? RejectConstStore(targetItem)
           ?? TryCompoundAssignOptionalPayload(targetItem, op, valueItem)
           ?? TryCompoundAssignValueControlFlow(targetItem, op, valueItem)
           // A hoist point, as a plain assignment is: `total += if (opt) |_| 100 else 2;` lowers its captured `if`
           // ahead of the statement.
           ?? Hoisted(() => new ExprStmt(CompoundAssignExpr(targetItem, op, valueItem)));
    /// <summary><c>total += switch (u) { .n =&gt; |v| v, … };</c> (task #109): a value <c>switch</c> / <c>if</c> / labeled block
    /// that needs statements (a capture or block prong) fills a temp at the target's type, as a plain assignment's
    /// does, and the compound operator then applies it. Null for any other right-hand side.</summary>
    private CStmt? TryCompoundAssignValueControlFlow(Item targetItem, BinOp op, Item valueItem)
    {
        var labeled = IsLabeledValue(valueItem);
        if (!labeled && !IsValueControlFlowStmt(valueItem)) { return null; }
        var target = LowerExpr(targetItem);
        CStmt Apply(Symbol temp)
        {
            var value = new VarRef(temp) { Type = temp.Type };
            if (op is BinOp.Div or BinOp.Mod) { CheckZigDivision(op, target, value, IntegerTypeOf(target.Type)); }
            return new ExprStmt(new Assign(op, target, value) { Type = target.Type });
        }
        return labeled ? LowerLabeledValue(valueItem, target.Type, Apply) : LowerValueControlFlowStmt(valueItem, target.Type, Apply);
    }
    /// <summary>A statement that is just <c>unreachable</c> or <c>comptime unreachable</c>.</summary>
    private static bool IsComptimeUnreachableStmt(Item stmt)
    {
        var e = stmt.Content is Zig.StmtExpr se ? se.Arg0 : stmt;
        if (e.Content is Zig.PreComptime pc) { e = pc.Arg1; }
        return e.Content is Zig.Ident { Arg0: var tok } && Tok(tok) == "unreachable";
    }
    /// <summary>An array expression that NAMES existing storage (a local, a field, an element): read as a value it
    /// must be copied, since its C# rep is the storage's element pointer.</summary>
    /// <remarks>A conditional selects one of two arrays (an optional array's <c>x orelse fallback</c>, task #151): binding it
    /// without a copy would alias whichever it picked, so it counts too (a fresh arm is merely copied once more). So does
    /// the array a pointer names (`var c = p.*;`, task #184), whose C# rep is the pointer itself, and the one a <c>switch</c>
    /// picks, and one cut out of another (<c>buf[1..4].*</c>, <see cref="AtArray"/>).</remarks>
    private static bool IsArrayLvalue(CExpr e) =>
        e is VarRef or Member or DotCC.Ir.Index or CondExpr or SwitchExpr or Unary { Op: UnOp.Deref } or Binary { Type.Unqualified: CType.Array } || e is Paren p && IsArrayLvalue(p.Inner);
    /// <summary>Declare <paramref name="sym"/> as a fresh <c>[N]T</c> local and copy <paramref name="source"/>'s elements
    /// into it, the sentinel of a <c>[N:s]T</c> with them.</summary>
    private CStmt ArrayValueCopyDecl(Symbol sym, CType.Array arr, CExpr source)
    {
        _arrayCopySources[sym] = source;
        // A multi-dimensional array (`const plane = cube[1];` of a `[2][2][2]u8`, task #152) is one flat run: its storage
        // and its copy count the innermost elements.
        var flatCount = FlatElementCount(arr);
        var countLit = new LitInt(flatCount.ToString(CultureInfo.InvariantCulture), flatCount) { Type = CType.Int };
        var target = new VarRef(sym) { Type = arr, IsLValue = true };
        return new Seq(new List<CStmt>
        {
            new ArrayDecl(sym, arr.FlatElement, countLit, null),
            new ExprStmt(ArrayElementCopy(target, source, arr)),
        });
    }
    /// <summary>The array each local that <see cref="ArrayValueCopyDecl"/> declared is a copy of: a <c>const</c> copy of a constant
    /// is that constant's value (<see cref="StaticValue"/>).</summary>
    private readonly Dictionary<Symbol, CExpr> _arrayCopySources = new();
    /// <summary>The innermost elements per outer element of <paramref name="arr"/>: 1 for a plain array, the row's flat
    /// count for a multi-dimensional one.</summary>
    private static long RowFlatCount(CType.Array arr) => arr.Element.Unqualified is CType.Array row ? FlatElementCount(row) : 1;
    /// <summary>What an array of type <paramref name="arr"/> stores, copied from <paramref name="source"/> into
    /// <paramref name="target"/> (both arrays, rendered as their element pointers; a multi-dimensional one copies its flat
    /// run).</summary>
    private static CExpr ArrayElementCopy(CExpr target, CExpr source, CType.Array arr)
    {
        var elem = arr.FlatElement.Unqualified;
        var count = FlatElementCount(arr);
        var len = new LitInt(count.ToString(CultureInfo.InvariantCulture), count) { Type = CType.ULong };
        return new ZigMemCall("CopyForwards", elem, new List<CExpr>
        {
            new SliceNew(target, len, elem, false) { Type = new CType.Slice(elem) },
            new SliceNew(source, len, elem, true) { Type = new CType.Slice(elem) },
        }) { Type = CType.Void };
    }
    /// <summary>Whether an expression lowers to a slice (so its <c>.*</c> is the array it views), judged by lowering it
    /// into a throwaway buffer.</summary>
    private bool IsSliceOperand(Item item)
    {
        using var _ = EnterThrowawayHoist();
        try { return LowerExpr(item).Type?.Unqualified is CType.Slice; }
        catch (IrUnsupportedException) { return false; }
    }
    /// <summary><c>r.? *= 10;</c> (std.fmt.parseIntSizeSuffix): a value optional's payload is C#'s read-only
    /// <c>Nullable&lt;T&gt;.Value</c>, so the compound assignment writes the whole optional back:
    /// <c>r = (T?)(T)(r.Value * 10)</c> (a null <c>r</c> throws on the read, as zig's <c>.?</c> panics). Null for any
    /// other target. The optional is read twice, so only a plain variable qualifies.</summary>
    private CStmt? TryCompoundAssignOptionalPayload(Item targetItem, BinOp op, Item valueItem)
    {
        if (targetItem.Content is not Zig.Unwrap { Arg0: var optItem } || optItem.Content is not Zig.Ident) { return null; }
        var opt = LowerExpr(optItem);
        if (opt is not VarRef || opt.Type.Unqualified is not CType.Optional { Inner: var inner } optType) { return null; }
        var payload = new Member(opt, "Value", false) { Type = inner };
        var combined = new Cast(inner, new Binary(op, payload, LowerExprSink(valueItem, inner)) { Type = inner }) { Type = inner };
        return new ExprStmt(new Assign(null, opt, new Cast(optType, combined) { Type = optType }) { Type = optType });
    }
    /// <summary>An assignment to a <c>comptime var</c> (<c>i += 1;</c> in an unrolled <c>inline while</c>, std.Io.Writer
    /// .print's scan): executed NOW, at lowering time, updating the value later references substitute; it
    /// emits nothing. A runtime value is a loud error (zig rejects storing one into a comptime var). Null
    /// when the target is not a comptime var.</summary>
    private CStmt? TryAssignComptimeVar(Item targetItem, BinOp? op, Item valueItem, bool saturates = false)
    {
        if (targetItem.Content is not Zig.Ident id || _symbols.Resolve(Tok(id.Arg0)) is not { } sym) { return null; }
        // A comptime STRING var: `literal = literal ++ fmt[start..end];` folds to its new value.
        if (_comptimeStringVars.ContainsKey(sym))
        {
            if (op is not null || AsLitStr(TryEvalComptime(valueItem)) is not LitStr newStr)
            {
                throw new IrUnsupportedException(
                    $"zig: `comptime var {sym.Name}` (a comptime string) can only be assigned a compile-time-known string");
            }
            _comptimeStringVars[sym] = newStr;
            return new Seq(new List<CStmt>());
        }
        if (!_comptimeVars.ContainsKey(sym)) { return null; }
        return StepComptimeVar(sym, op, valueItem, saturates)
            ? new Seq(new List<CStmt>())
            : throw new IrUnsupportedException($"zig: `comptime var {sym.Name}` can only be assigned a compile-time-known value");
    }
    /// <summary>Give the <c>comptime var</c> <paramref name="sym"/> its next value, by the <c>AssignOp</c>
    /// <paramref name="opItem"/>, or null for a plain <c>=</c>.</summary>
    private bool StepComptimeVar(Symbol sym, Item? opItem, Item valueItem) =>
        opItem is not null && SaturatingOpOf(opItem) is { } saturating ? StepComptimeVar(sym, saturating, valueItem, saturates: true)
            : StepComptimeVar(sym, opItem is null ? null : CompoundOpOf(opItem), valueItem);
    /// <summary>Give the <c>comptime var</c> <paramref name="sym"/> its next value, that of <c>x op= value</c> or, without an
    /// operator, of <c>x = value</c>. The value stays in the variable's type: a saturating operator stops at its bounds and a
    /// wrapping one wraps, while zig says of every other that its result fits. False when the compiler does not know the
    /// value.</summary>
    private bool StepComptimeVar(Symbol sym, BinOp? op, Item valueItem, bool saturates = false)
    {
        var (current, type) = _comptimeVars[sym];
        var declared = _annotatedLocals.Contains(sym) ? IntegerTypeOf(type) : null;
        CExpr? value;
        using (EnterThrowawayHoist()) { value = LowerExpr(valueItem); }
        if (op is { } bop)
        {
            var left = ComptimeVarLit(current, type);
            value = saturates ? TryFoldSaturating(bop, left, value, declared)
                : new Binary(bop, left, value) { Type = declared is { Bits: > 64 } ? type : CType.Long };
        }
        if (value is null || _ir.ConstEval128(value) is not { } next) { return false; }
        if (declared is not null) { next = declared.Wrap(next); }
        // What does not fit the 64 bits that hold it is a `u64`, held as its bit pattern (ComptimeVarLit), or not supported.
        if ((next < long.MinValue || next > long.MaxValue) && !(declared is not null && IsUnsigned64(type))) { return false; }
        _comptimeVars[sym] = (unchecked((long)next), type);
        return true;
    }
    /// <summary>The <c>Assign</c> CExpr for <c>target op= value</c> (a non-null <see cref="BinOp"/>) —
    /// the core shared by the statement form (wrapped in an <see cref="ExprStmt"/>) and the
    /// <c>while (…) : (i += 1)</c> continue-expression (used directly as the <see cref="For"/> post).</summary>
    private CExpr CompoundAssignExpr(Item targetItem, BinOp op, Item valueItem)
    {
        // `v[i] +%= x` on a SIMD vector lane (task #155) replaces the lane.
        if (TryVectorLaneStore(targetItem, op, valueItem) is { } laneStore) { return laneStore; }
        var target = LowerExpr(targetItem);
        // A shift's count is not the target's type (std.math.gcd's `x >>= @intCast(xz)`, task #86): a cast builtin there takes
        // C#'s `int` shift count.
        var value = op is BinOp.Shl or BinOp.Shr && valueItem.Content is Zig.BuiltinCall { Arg2: not null, Arg0: var shiftCast }
                    && Tok(shiftCast) is "@intCast" or "@truncate"
            ? LowerExprSink(valueItem, CType.Int)
            : LowerExprSink(valueItem, target.Type.Unqualified is CType.Pointer ? CType.ULong : target.Type);   // `p += 1` moves by a `usize`
        RejectOperands(op, targetItem, target, valueItem, value);
        // `a /= 2` / `a %= 3` follow the same signed-integer rule as `/` and `%` (task #98).
        if (op is BinOp.Div or BinOp.Mod) { CheckZigDivision(op, target, value, IntegerTypeOf(target.Type)); }
        return new Assign(op, target, value) { Type = target.Type };
    }
    /// <summary>The plain-<c>=</c> continue-expression post (<c>while (…) : (i = i + 1)</c>) — a
    /// null-op <see cref="Assign"/> CExpr, byte-identical to the legacy <c>=</c>-only form this
    /// widening replaced.</summary>
    private CExpr PlainAssignPost(Item lhsItem, Item rhsItem)
    {
        var lhs = LowerExpr(lhsItem);
        var rhs = LowerExprSink(rhsItem, lhs.Type);
        return new Assign(null, lhs, rhs) { Type = lhs.Type };
    }
    /// <summary>Build the <see cref="For"/>-post CExpr for a <c>while (…) : (lhs op rhs)</c>
    /// continue-expression, dispatching on the <c>AssignOp</c> operator node. Each arm mirrors the
    /// matching statement-level assignment case: plain <c>=</c> → a null-op Assign; a compound or
    /// wrapping op → an Assign carrying the same <see cref="BinOp"/> (wrap folds to the same node,
    /// like <c>stmtAddWrapAssign</c>); a saturating op → the <c>ZigMath.Sat…</c> clamp assignment.
    /// Shared by the plain (<see cref="Zig.StmtWhileContAssign"/>) and capture-while
    /// (<see cref="Zig.StmtWhileCaptureContAssign"/>) continue forms.</summary>
    /// <summary>A BLOCK continue expression (<c>while (c) : ({ a += 1; b += 1; }) body</c>) as the loop's
    /// update list: each statement lowers as it would anywhere, and must come out as a single expression
    /// statement (an assignment of any kind, a call), which becomes one item of the C#
    /// <c>for (;; a += 1, b += 1)</c> update clause (<see cref="CommaSeq"/>). A statement that needs more
    /// (a declaration, control flow, a hoisted temporary) is a loud cut.</summary>
    private CExpr ContBlockPost(Item blockItem)
    {
        var items = new List<CExpr>();
        IReadOnlyList<Item> stmts = blockItem.Content is Zig.Block b ? Flatten(b.Arg1) : [];
        foreach (var stmt in stmts)
        {
            var lowered = LowerStmt(stmt);
            while (lowered is Seq { Stmts.Count: 1 } single) { lowered = single.Stmts[0]; }
            if (lowered is not ExprStmt es)
            {
                throw new IrUnsupportedException(
                    "zig `while (…) : ({ … })`: the continue block may hold only assignments and calls (each "
                    + "becomes one item of the loop's update list); got " + (stmt.Content?.GetType().Name ?? "?"));
            }
            items.Add(es.Expr);
        }
        return items.Count == 1 ? items[0] : new CommaSeq(items) { Type = CType.Void };
    }
    private CExpr ContAssignPost(Item lhsItem, Item opItem, Item rhsItem) => opItem.Content switch
    {
        Zig.AopAssign  => PlainAssignPost(lhsItem, rhsItem),
        Zig.AopAdd     => CompoundAssignExpr(lhsItem, BinOp.Add, rhsItem),
        Zig.AopSub     => CompoundAssignExpr(lhsItem, BinOp.Sub, rhsItem),
        Zig.AopMul     => CompoundAssignExpr(lhsItem, BinOp.Mul, rhsItem),
        Zig.AopDiv     => CompoundAssignExpr(lhsItem, BinOp.Div, rhsItem),
        Zig.AopMod     => CompoundAssignExpr(lhsItem, BinOp.Mod, rhsItem),
        Zig.AopShl     => CompoundAssignExpr(lhsItem, BinOp.Shl, rhsItem),
        Zig.AopShr     => CompoundAssignExpr(lhsItem, BinOp.Shr, rhsItem),
        Zig.AopBitAnd  => CompoundAssignExpr(lhsItem, BinOp.BitAnd, rhsItem),
        Zig.AopBitOr   => CompoundAssignExpr(lhsItem, BinOp.BitOr, rhsItem),
        Zig.AopBitXor  => CompoundAssignExpr(lhsItem, BinOp.BitXor, rhsItem),
        // Wrapping ops fold to the same node as the plain compound: a native C# `target op= rhs`
        // already truncates to the LHS width in the unchecked context (two's-complement wrap).
        Zig.AopAddWrap => CompoundAssignExpr(lhsItem, BinOp.Add, rhsItem),
        Zig.AopSubWrap => CompoundAssignExpr(lhsItem, BinOp.Sub, rhsItem),
        Zig.AopMulWrap => CompoundAssignExpr(lhsItem, BinOp.Mul, rhsItem),
        _ when SaturatingOpOf(opItem) is { } op => SatCompoundAssignExpr(lhsItem, op, rhsItem),
        _ => throw new IrUnsupportedException(
            $"unexpected while-continue assignment operator: {opItem.Content?.GetType().Name ?? "null"}"),
    };
    private CStmt LowerIfStmt(Item condItem, Item thenItem, Item? elseItem)
    {
        // `if (@inComptime()) { … } else { … }` (std.mem.swap): both arms stay. Emitted code takes the runtime one (the
        // condition renders `false`), and the comptime interpreter, which reads `@inComptime()` as true, the other.
        if (IsInComptimeTest(condItem))
        {
            return new If(LowerExpr(condItem), LowerStmt(thenItem), elseItem is { } inElse ? LowerStmt(inElse) : null);
        }
        // A COMPTIME TAG condition (road-to-zig-std S3a) — `builtin.cpu.arch == .x86_64`,
        // `builtin.os.tag != .windows`. Folded before the operand is lowered at all, because the
        // untaken arm is exactly the platform code that must not be lowered: the inline asm, the
        // syscall wrappers, the per-arch intrinsics the branch exists to avoid. See LowerBinary's
        // own tag fold, which is where the comparison would otherwise settle to a runtime bool.
        if (TryFoldComptimeCondition(condItem) is { } tagCond)
        {
            if (tagCond) { return LowerStmt(thenItem); }
            return elseItem is { } tagTaken ? LowerStmt(tagTaken) : new Seq(new List<CStmt>());
        }
        // In an unrolled `inline for` or a generic instance, `c and rest` with a constant-false `c` (or `c or rest` with
        // a constant-true one) is settled whatever `rest` is, and zig analyses no dead branch: std.mem.eqlBytes' unrolled
        // `if (n <= Scan.size and a.len <= n) { const V = @Vector(n / 2, u8); … }` must not form `@Vector(128, u8)`.
        if ((_inlineUnrollDepth > 0 || _inGenericInstance) && TrySettleByLeftOperand(condItem) is { } settled)
        {
            if (settled) { return LowerStmt(thenItem); }
            return elseItem is { } settledElse ? LowerStmt(settledElse) : new Seq(new List<CStmt>());
        }
        // The same when a LATER operand settles it (std.mem.reverse's `use_vectors and !@inComptime() and @bitSizeOf(T) > 0
        // and std.math.isPowerOfTwo(@bitSizeOf(T))` over a 24-byte struct, task #108): the dead arm is not lowered, and the
        // condition still runs for its runtime operands.
        if ((_inlineUnrollDepth > 0 || _inGenericInstance) && (SettlesShortCircuit(condItem, false) || SettlesShortCircuit(condItem, true)))
        {
            var always = SettlesShortCircuit(condItem, true);
            var arm = always ? LowerStmt(thenItem) : elseItem is { } laterElse ? LowerStmt(laterElse) : new Seq(new List<CStmt>());
            return new Seq(new List<CStmt> { new ExprStmt(LowerExpr(condItem)), arm });
        }
        var cond = LowerExpr(condItem);
        if (_inGenericInstance && _ir.ConstEval(cond) is { } cv)
        {
            if (cv != 0) { return LowerStmt(thenItem); }
            return elseItem is { } taken ? LowerStmt(taken) : new Seq(new List<CStmt>());
        }
        return new If(cond, LowerStmt(thenItem), elseItem is { } el ? LowerStmt(el) : null);
    }
    /// <summary>Dispatch a <c>switch</c> statement: lower the subject once, then route a
    /// tagged-union subject (a value or pointer-to a registered <c>union(enum)</c>) to
    /// <see cref="LowerUnionSwitch"/> (the tag-discriminant + payload-capture path) and any other
    /// subject to the plain <see cref="LowerSwitch"/>.</summary>
    /// <summary>Each container const whose address was taken, by (container, name): its static global.</summary>
    private readonly Dictionary<(string Container, string Name), Symbol> _staticContainerConsts = new();
    /// <summary>Container consts whose labeled block evaluated to a <c>comptime_int</c>, kept as that literal rather than a
    /// static (task #108), by container and name.</summary>
    private readonly Dictionary<(string Container, string Name), CExpr> _foldedContainerConsts = new();
    /// <summary>The static of a compile-time const named by <paramref name="operand"/> whose address is being taken: a container's (a
    /// bare sibling, or <c>Container.name</c>: <c>&amp;vtable</c> in std.Io.Writer.Allocating's <c>.vtable = &amp;vtable</c>), or
    /// a module's (<c>&amp;builtin.cpu</c>). Such a const is re-lowered as a VALUE at each use, so its address was a copy on
    /// the current frame, which dangles once that frame returns (a silent crash). Memoized, so every <c>&amp;</c> is the same
    /// address, as in zig. Null when the operand names no such const, or its value is not an aggregate.</summary>
    private Symbol? TryStaticConst(Item operand)
    {
        if (operand.Content is Zig.Grouped g) { return TryStaticConst(g.Arg1); }
        // `&rich` in the module that declares it, `&lib.rich` from another: a top-level value const of a module that is
        // lowered lazily (a root unit's own is a global already).
        if (operand.Content is Zig.Ident top && _symbols.Resolve(Tok(top.Arg0)) is null && StaticLazyConst(Tok(top.Arg0)) is { } own)
        {
            return own;
        }
        if (operand.Content is Zig.Field dotted && !IsCuratedStdPath(dotted.Arg0)
            && !(TryResolveStdPath(operand, out var stdPath) && ZigCuratedStd.Find(stdPath, CuratedShape.Value) is not null))
        {
            var dottedName = Tok(dotted.Arg2);
            if (ResolveModulePath(dotted.Arg0) is { Lowering: { } module })
            {
                return module.StaticLazyConst(dottedName);
            }
            // `&std.Target.x86.cpu.x86_64_v3`: a const of a container another module declares.
            if (dotted.Arg0.Content is Zig.Field && TryResolveModuleNestedType(dotted.Arg0) is { Type: var nestedType, Owner: var owner }
                && ContainerTypeName(nestedType) is { } nested
                && owner._containerConsts.TryGetValue(nested, out var nestedConsts) && nestedConsts.TryGetValue(dottedName, out var entry)
                && owner.TryContainerTypeConst(nested, dottedName) is null)
            {
                return owner.StaticContainerConst(nested, dottedName, entry.typeItem, entry.rhs);
            }
        }
        (string Container, string Name, Item? TypeItem, Item Rhs)? found = null;
        if (operand.Content is Zig.Ident id && _symbols.Resolve(Tok(id.Arg0)) is null)
        {
            for (var cc = _currentConstContainer ?? _currentContainer; cc is not null; cc = _containerParents.GetValueOrDefault(cc))
            {
                if (_containerConsts.TryGetValue(cc, out var sibs) && sibs.TryGetValue(Tok(id.Arg0), out var sib))
                {
                    found = (cc, Tok(id.Arg0), sib.typeItem, sib.rhs);
                    break;
                }
            }
        }
        else if (operand.Content is Zig.Field { Arg0.Content: Zig.Ident baseId } f && _symbols.Resolve(Tok(baseId.Arg0)) is null
                 && TryLookupContainerType(Tok(baseId.Arg0), out var baseType) && ContainerTypeName(baseType) is { } cn
                 && _containerConsts.TryGetValue(cn, out var consts) && consts.TryGetValue(Tok(f.Arg2), out var member))
        {
            found = (cn, Tok(f.Arg2), member.typeItem, member.rhs);
        }
        // A TYPE const (`const I = Inner;`) has no storage: a path through it (`&C.I.two`) names a member of the type.
        return found is var (container, name, typeItem, rhs) && TryContainerTypeConst(container, name) is null
            ? StaticContainerConst(container, name, typeItem, rhs)
            : null;
    }

    /// <summary>The const at the root of the place being lowered by <see cref="LowerConstPlace"/>, and its static.</summary>
    private (Item Root, Symbol Static)? _placeRoot;

    /// <summary>Lower a place that is, or is part of, a compile-time array or struct const (<c>&amp;S.table[1]</c>,
    /// <c>S.cfg.key[2..]</c>); null for any other. Such a const is re-lowered as a value at each use, so the place reads it from
    /// its static: every pointer into it then shares one base, as in zig (GH #151).</summary>
    private CExpr? LowerConstPlace(Item place)
    {
        for (var root = place; root is not null; root = root.Content switch
             {
                 Zig.Grouped g => g.Arg1,
                 Zig.Index ix => ix.Arg0,
                 Zig.Field f => f.Arg0,
                 _ => null,
             })
        {
            if (TryStaticConst(root) is not { Type.Unqualified: CType.Array or CType.Named } sym) { continue; }
            var saved = _placeRoot;
            _placeRoot = (root, sym);
            try { return LowerExpr(place); }
            finally { _placeRoot = saved; }
        }
        return null;
    }

    /// <summary>The static holding container <paramref name="container"/>'s const <paramref name="name"/>, made on first
    /// use; null when the const has no static form (a function, an untyped scalar).</summary>
    private Symbol? StaticContainerConst(string container, string name, Item? typeItem, Item rhs)
    {
        if (_staticContainerConsts.TryGetValue((container, name), out var known)) { return known; }
        var (value, pre) = LowerConstValue(() => LowerContainerConst(container, name, typeItem, rhs));
        // A labeled block's const made its own static while lowering.
        if (_staticContainerConsts.TryGetValue((container, name), out var made)) { return made; }
        var declared = typeItem is null ? null : LowerType(typeItem);
        return ConstStatic($"{container}__{name}__static", value, pre, declared) is { } sym ? _staticContainerConsts[(container, name)] = sym : null;
    }

    /// <summary>Lower a compile-time constant's value under a hoist buffer of its own, returning the statements it needed
    /// first: they belong to the constant's initializer, never to the statement that happens to read it.</summary>
    private (CExpr Value, List<CStmt> Pre) LowerConstValue(System.Func<CExpr> lower)
    {
        using var hoist = EnterFreshHoist();
        var value = lower();
        return (value, _hoist ?? new List<CStmt>());
    }

    /// <summary>A static named <paramref name="name"/> holding the constant <paramref name="value"/>, as zig keeps a
    /// compile-time constant in static memory; null for a value with no static form. An array or a struct has its own type;
    /// a scalar takes the <paramref name="declared"/> one, and an untyped scalar (a <c>comptime_int</c>) has none. The static
    /// is initialized once, by <paramref name="pre"/> first when the value needed statements, and the comptime interpreter
    /// reads it through its value (<see cref="IrModule.ConstGlobalInits"/>), so a comptime read of it folds as the inlined
    /// constant did.</summary>
    private Symbol? ConstStatic(string name, CExpr value, List<CStmt> pre, CType? declared = null)
    {
        var scalar = declared?.Unqualified is CType.Prim { IsComptimeInt: false } or CType.Enum or CType.Slice or CType.Optional or CType.Pointer
            ? declared.Unqualified
            : null;
        Symbol sym;
        if (value is StackArray { Type: CType.Array arrayType } literal && pre.Count == 0)
        {
            var (element, elems) = FlattenArrayLiteral(name, literal);
            sym = AddArrayGlobal(name, arrayType, new PinnedArray(element, elems, null) { Type = new CType.Pointer(element) }, unitLocal: true);
        }
        else if (value.Type.Unqualified is CType.Named && value is not VarRef || scalar is not null)
        {
            sym = _symbols.Declare(new Symbol { Name = name, Kind = SymKind.Var, Type = scalar ?? value.Type, Storage = Storage.Static, IsGlobal = true, IsTuLocal = true });
            _ir.Globals.Add(new GlobalVar(sym, pre.Count == 0 ? value : InitFunctionCall(name, pre, value)));
        }
        else
        {
            return null;
        }
        sym.AddressTaken = true;
        _ir.NoteReference(null, sym);
        _ir.ConstStatics.Add(sym);
        if (pre.Count == 0) { _ir.ConstGlobalInits[sym] = value; }
        return sym;
    }

    /// <summary>The address of a constant's static. An array's renders as its element pointer, which is already the pointer
    /// to the array (as <c>&amp;arr</c> of a local is).</summary>
    private static CExpr AddressOfStatic(Symbol sym)
        => sym.Type.Unqualified is CType.Array
            ? new VarRef(sym) { Type = new CType.Pointer(sym.Type.WithQuals(TypeQual.Const)) }
            : new Unary(UnOp.AddrOf, new VarRef(sym) { Type = sym.Type, IsLValue = true }) { Type = new CType.Pointer(sym.Type.WithQuals(TypeQual.Const)) };

    /// <summary>An operand whose address is being taken (<c>&amp;x</c>, or <c>x[a..b]</c> of an array): a comptime-known array or
    /// struct literal, and a <c>const</c> local holding a comptime-known value, are read from static storage, where zig keeps
    /// them; any other operand is returned as it is. On the current frame they dangled as soon as it returned:
    /// <c>fn f() []const u8 { return &amp;.{ 1, 2, 3 }; }</c> handed out stack memory (GH #163).</summary>
    private CExpr InStaticStorage(CExpr operand)
    {
        // Under the comptime interpreter a value is comptime memory already.
        if (_loweringForComptimeEval > 0) { return operand; }
        var local = Unparen(operand) switch
        {
            VarRef { Sym: { IsGlobal: false } s } => s,
            // A `const` that the interpreter holds (`const a = comptime "abc".*;`) reads as its value.
            ComptimeFold { Live: true, Inner: VarRef { Sym: var s } } when _constLocalValues.ContainsKey(s) => s,
            _ => null,
        };
        if (local is not null && _constLocalStatics.TryGetValue(local, out var known)) { return new VarRef(known) { Type = known.Type, IsLValue = true }; }
        var value = local is null ? operand : ConstLocalInit(local);
        if (value is null || local is null && value is not (StackArray { Elems.Count: > 0 } or StructInit) || StaticValue(value) is not { } constant
            || ConstStatic($"{_modulePrefix ?? "root"}__anon{_ir.AnonStaticCount++}", constant, [], local?.Type) is not { } sym)
        {
            return operand;
        }
        if (local is not null) { _constLocalStatics[local] = sym; }
        return new VarRef(sym) { Type = sym.Type, IsLValue = true };
    }

    /// <summary><see cref="InStaticStorage"/> for a place that may be PART of a constant: an array element or a struct field is
    /// in the same storage as the whole, so <c>&amp;arr[1]</c> is <c>&amp;arr</c> moved by one and outlives the function as it
    /// does (GH #151). An element read through a pointer or a slice is wherever that points.</summary>
    private CExpr PlaceInStaticStorage(CExpr place) => place switch
    {
        Paren p => p with { Inner = PlaceInStaticStorage(p.Inner) },
        Ir.Index { Base.Type.Unqualified: CType.Array } element => element with { Base = PlaceInStaticStorage(element.Base) },
        Member { Arrow: false, Base.Type.Unqualified: CType.Named } field => field with { Base = PlaceInStaticStorage(field.Base) },
        _ => InStaticStorage(place),
    };

    /// <summary>The initializer of each <c>const</c> local, which <see cref="InStaticStorage"/> moves to a static when
    /// something takes the local's address and the value is comptime-known.</summary>
    private readonly Dictionary<Symbol, CExpr> _constLocalValues = new();

    /// <summary>The value the <c>const</c> local <paramref name="local"/> was declared with, or null for a local without one. An
    /// array that is a copy of another (<c>const a = s.*;</c>, <c>"abcdef"[1..4].*</c>, a block's <c>"abc".*</c>) is given by
    /// its elements where constants alone settle them, since a static of it has to spell them out (GH #434).</summary>
    private CExpr? ConstLocalInit(Symbol local)
    {
        if (!_constLocalValues.TryGetValue(local, out var value)) { return null; }
        if (value is StackArray || local.Type.Unqualified is not CType.Array array || _stringLiteralSyms.Contains(local)) { return value; }
        // Only what the interpreter gives back exactly: a pointer or a slice out of it points at a copy of the data, the
        // success of an error union is its bare payload, and a float is computed in `double`.
        var elements = StaticValue(value) is StackArray literal ? AtArray(literal, array)
            : array.FlatElement.Unqualified is not (CType.Prim { Integer: true } or CType.Enum) ? null
            : _ir.EvalConstantArray(value, array, ConstantInit) is { } known ? _ir.SpliceComptimeValue(known) : null;
        return _constLocalValues[local] = elements ?? value;
    }

    /// <summary>The initializer of the constant <paramref name="constant"/>, a local or a global one, or null for any other name.</summary>
    private CExpr? ConstantInit(Symbol constant) => _constLocalValues.GetValueOrDefault(constant)
        ?? (constant.IsGlobal && _zigConstBindings.Contains(constant) ? _ir.Globals.FirstOrDefault(g => ReferenceEquals(g.Sym, constant))?.Init : null);

    /// <summary>The static holding each <c>const</c> local whose address was taken.</summary>
    private readonly Dictionary<Symbol, Symbol> _constLocalStatics = new();

    /// <summary>The value a <c>const</c> local's lowered declaration gives it, or null for a declaration of another shape (one
    /// that fills the local with statements).</summary>
    private static CExpr? ConstLocalValue(CStmt declaration, Symbol local) => declaration switch
    {
        DeclStmt { Decls: [{ Init: { } init } decl] } when ReferenceEquals(decl.Sym, local) => init,
        ArrayDecl { Inits: { } inits } array when ReferenceEquals(array.Sym, local)
            && local.Type.Unqualified is CType.Array { Element: var element, Slots: { } count } arrayType
            && element.Unqualified is not CType.Array && inits.Count == count => new StackArray(element, inits) { Type = arrayType },
        // The statements that a block's value or a hoisted operand needs come before the declaration.
        Seq { Stmts: [.., var last] } => ConstLocalValue(last, local),
        _ => null,
    };
    /// <summary>Lower <c>&amp;.{ … }</c> result-located at a pointer to <paramref name="pointee"/>. zig puts a
    /// comptime-known literal in static storage (every evaluation yields the same address), so its
    /// struct value becomes a synthesized static global and the expression its address: std's VTable
    /// instances (<c>.vtable = &amp;.{ .drain = fixedDrain, .flush = noopFlush }</c>). A literal with a
    /// runtime field (a stack temporary in zig) is a loud cut.</summary>
    private CExpr LowerAddressOfStructLiteral(Item literal, CType pointee)
    {
        var value = LowerExprSink(literal, pointee.Unqualified);
        // Inside a block the comptime interpreter evaluates (TryComptimeReturnBlock, task #100) the literal is comptime
        // memory, whatever its fields: the interpreter reads `&` of an aggregate as the aggregate, and the splice pins it.
        if (_loweringForComptimeEval > 0) { return new Unary(UnOp.AddrOf, value) { Type = new CType.Pointer(pointee) }; }
        if (InStaticStorage(value) is not VarRef { Sym.IsGlobal: true } global)
        {
            throw new IrUnsupportedException(
                "zig `&.{ … }` with a runtime-known field (a pointer to a stack temporary) is not supported yet; "
                + "a comptime-known one (constants, function names) is");
        }
        return new Unary(UnOp.AddrOf, global) { Type = new CType.Pointer(pointee) };
    }

    /// <summary>The comptime-known data <paramref name="e"/> gives, as the initializer of a static, or null when it is not
    /// known at compile time. A <c>const</c> it reads by value (<c>S{ .x = n, .k = table }</c>) is replaced by that const's own
    /// value: a local is gone when the static is filled, and a root global may not be filled yet (GH #374).</summary>
    private CExpr? StaticValue(CExpr e)
    {
        switch (e)
        {
            case VarRef { Sym.IsConstexpr: true } v:
                return _ir.SpliceComptimeValue(new IrModule.CtInt(IsUnsignedInteger(v.Type) ? (ulong)v.Sym.ConstValue : v.Sym.ConstValue, v.Type));
            case VarRef v when !_ir.ConstStatics.Contains(v.Sym) && ConstValue(v) is { } value:
                return StaticValue(value);
            case Ir.Index { Base: var row, Idx: LitInt { Value: { } k } } when ConstValue(row) is StackArray { Elems: var cells }
                && row.Type.Unqualified is CType.Array { Element.Unqualified: not CType.Array } && k >= 0 && k < cells.Count:
                return StaticValue(cells[(int)k]);
            case Member { Arrow: false } field when ConstValue(field.Base) is StructInit whole:
                return whole.Members.FirstOrDefault(m => m.Name == field.Field) is { } given ? StaticValue(given.Value) : null;
            case StructInit si:
            {
                var members = new List<FieldInit>(si.Members.Count);
                foreach (var m in si.Members)
                {
                    if (StaticValue(m.Value) is not { } value) { return null; }
                    members.Add(m with { Value = FieldValue(value, m.FieldType) });
                }
                return si with { Members = members };
            }
            case StackArray sa:
                return StaticValues(sa.Elems) is { } items ? sa with { Elems = items } : null;
            case ArrayValue av:
                return StaticValues(av.Elems) is { } contents ? av with { Elems = contents } : null;
            case Paren p:
                return StaticValue(p.Inner) is { } inner ? p with { Inner = inner } : null;
            case Cast c:
                return StaticValue(c.Operand) is { } operand ? c with { Operand = operand } : null;
            case Unary u when u.Op is UnOp.Neg or UnOp.BitNot or UnOp.LogNot || IsStringLiteralArray(u):
                return StaticValue(u.Operand) is { } of ? u with { Operand = of } : null;
            case Binary b:
                return StaticValue(b.Left) is { } left && StaticValue(b.Right) is { } right ? b with { Left = left, Right = right } : null;
            default:
                return IsStaticInitializer(e) ? e : null;
        }
    }

    /// <summary><see cref="StaticValue"/> of each of <paramref name="elems"/>, or null when one has none.</summary>
    private List<CExpr>? StaticValues(IReadOnlyList<CExpr> elems)
    {
        var values = new List<CExpr>(elems.Count);
        foreach (var e in elems)
        {
            if (StaticValue(e) is not { } value) { return null; }
            values.Add(value);
        }
        return values;
    }

    /// <summary>Is <paramref name="type"/> an unsigned integer?</summary>
    private static bool IsUnsignedInteger(CType type) => type.Unqualified is CType.Prim { Integer: true, Signed: false };

    /// <summary>The initializer of the <c>const</c> that <paramref name="e"/> names, or null: a local's, or a root global's
    /// aggregate.</summary>
    private CExpr? ConstValue(CExpr e) => Unparen(e) is not VarRef { Sym: var s } ? null
        : ConstLocalInit(s) ?? _ir.ConstGlobalInits.GetValueOrDefault(s) switch
        {
            PinnedArray { Elems: { } elems } table when s.Type.Unqualified is CType.Array => new StackArray(table.Element, elems) { Type = s.Type },
            var init => init,
        };

    /// <summary>Is <paramref name="e"/> a struct literal that spells out an array, in a field of its own or of a nested
    /// literal?</summary>
    private static bool HoldsArrayLiteral(CExpr e) => e is StructInit si && si.Members.Any(m => m.Value is ArrayValue || HoldsArrayLiteral(m.Value));

    /// <summary>True when <paramref name="e"/> is comptime-known data a static initializer can hold: a
    /// literal, an enum constant, a function address, a default, the address of a static (or a slice over one), or a
    /// struct or array literal of those.</summary>
    private bool IsStaticInitializer(CExpr e) => e switch
    {
        LitInt or LitFloat or LitBool or LitStr or EnumConstRef or NullPtr or DefaultLit => true,
        VarRef { Sym.Kind: SymKind.Func } => true,
        Unary { Op: UnOp.Neg, Operand: LitInt or LitFloat } => true,
        Unary { Op: UnOp.AddrOf, Operand: VarRef { Sym.Kind: SymKind.Func } } => true,
        Unary { Op: UnOp.AddrOf, Operand: VarRef { Sym.IsGlobal: true, Sym.IsThreadLocal: false } } => true,
        // A constant's static, read by value or (an array) as the pointer to its elements: it is initialized before this one.
        VarRef v => _ir.ConstStatics.Contains(v.Sym),
        SliceNew sl => IsStaticInitializer(sl.Ptr) && IsStaticInitializer(sl.Len),
        // A pointer into a constant's static or a string literal, moved by a constant.
        Binary { Op: BinOp.Add, Left.Type.Unqualified: CType.Pointer or CType.Array } at => IsStaticInitializer(at.Left) && IsStaticInitializer(at.Right),
        Cast c => IsStaticInitializer(c.Operand),
        Paren p => IsStaticInitializer(p.Inner),
        ComptimeFold { Resolved: { } r } => IsStaticInitializer(r),
        StructInit si => si.Members.All(m => IsStaticInitializer(m.Value)),
        StackArray sa => sa.Elems.All(IsStaticInitializer),
        ArrayValue av => av.Elems.All(IsStaticInitializer),
        _ => false,
    };
    /// <summary>Lower an assignment statement <c>lhs = rhs;</c> (also a prong body <c>v =&gt; lhs = rhs</c>): a
    /// discard <c>_ = e</c>, a value-block / value-control-flow RHS temp-filled against the lvalue, or a plain
    /// store with the lvalue's type as the sink. Under an ANF hoist buffer, like every statement.</summary>
    /// <summary>The zig bindings that are immutable, <c>const</c> locals and globals (a parameter is immutable too, and is
    /// known by its kind): a store to one, or through a pointer to one, is "cannot assign to constant" (task #95).</summary>
    private readonly HashSet<Symbol> _zigConstBindings = new();
    /// <summary>True for a name zig lets nobody assign to: a <c>const</c>, a parameter, a by-value capture.</summary>
    private bool IsConstBinding(Symbol s) => _zigConstBindings.Contains(s) || s.Kind == SymKind.Param || _ir.ConstStatics.Contains(s);
    /// <summary>Reject a store whose target zig cannot write (task #95): a <c>const</c> binding or parameter, a field or array
    /// element of one, or anything reached through a pointer or slice to const (<c>&amp;y</c> of a const <c>y</c> is a
    /// <c>*const T</c>). Always returns null (so it chains with <c>??</c>): a legal store lowers normally.</summary>
    private CStmt? RejectConstStore(Item targetItem)
    {
        if (targetItem.Content is Zig.Ident discard && Tok(discard.Arg0) == "_") { return null; }
        CExpr target;
        using (EnterThrowawayHoist()) { target = LowerExpr(targetItem); }
        if (IsConstStorage(target))
        {
            throw new CompileException("zig: cannot assign to constant"
                + (Unparen(target) is VarRef v ? $" '{v.Sym.Name}'" : ""));
        }
        return null;
    }
    /// <summary>True when the lvalue names storage zig treats as immutable (see <see cref="RejectConstStore"/>).</summary>
    private bool IsConstStorage(CExpr lvalue) => lvalue switch
    {
        Paren p => IsConstStorage(p.Inner),
        // `p[1] = v` with `p: *[2]u32` indexes the array `p` POINTS AT (PointedArray retypes the pointer to its array), so
        // the storage is the pointee, not the binding: a `const p` or a parameter still writes through.
        _ when PointedArrayPointee(lvalue) is { } pointee => pointee.IsConst,
        VarRef { Sym: var s } => IsConstBinding(s),
        Member { Arrow: true } m => m.Base.Type.Unqualified is CType.Pointer { Pointee.IsConst: true },
        Member m => IsConstStorage(m.Base),
        DotCC.Ir.Index ix => ix.Base.Type.Unqualified switch
        {
            CType.Array => IsConstStorage(ix.Base),
            CType.Pointer ptr => ptr.Pointee.IsConst,
            CType.Slice sl => sl.Element.IsConst,
            _ => false,
        },
        _ when IsStringLiteralArray(lvalue) => true,
        Unary { Op: UnOp.Deref, Operand.Type: var pt } => pt.Unqualified is CType.Pointer { Pointee.IsConst: true },
        _ => false,
    };

    /// <summary>Whether a value is made where it stands: a literal, or what a call or an operator gives. zig has its address as
    /// that of a constant. It goes by the source, since a variable that the compiler knows lowers to its value.</summary>
    private static bool IsTemporary(Item item) => item.Content switch
    {
        Zig.Grouped g => IsTemporary(g.Arg1),
        Zig.TypedStructInit or Zig.CallArgs or Zig.IntLit or Zig.FloatLit or Zig.CharLit => true,
        _ => TypedByOperands(item).Count > 0,
    };

    /// <summary>The pointee of a pointer-to-array expression that lowering retyped to the array it points at (a variable or
    /// field declared <c>*[N]T</c>, typed <c>[N]T</c> here), or null when the expression is what it was declared as.</summary>
    private CType? PointedArrayPointee(CExpr e)
    {
        if (e.Type.Unqualified is not CType.Array) { return null; }
        CType? declared = e switch
        {
            VarRef v => v.Sym.Type,
            Member { Arrow: true } am when am.Base.Type.Unqualified is CType.Pointer { Pointee: var owner } => _ir.StructFieldType(owner, am.Field),
            Member m => _ir.StructFieldType(m.Base.Type, m.Field),
            _ => null,
        };
        return declared?.Unqualified is CType.Pointer { Pointee: var pointee } && pointee.Unqualified is CType.Array ? pointee : null;
    }
    /// <summary>An assignment as a statement, whichever form spells it (a statement, an <c>if</c> arm, a switch prong body),
    /// by its <c>AssignOp</c>: <c>=</c> a plain store (<c>_ = v</c> a discard, see <see cref="LowerAssignStmt"/>); a compound
    /// or wrapping operator the shared Assign node with its <see cref="BinOp"/> as CompoundOp (a native C# <c>op=</c>, which
    /// evaluates the lvalue once and already wraps in the unchecked context); a saturating one
    /// <c>x = ZigMath.Sat…(x, y)</c>.</summary>
    /// <summary>True for a control-flow expression (a value loop, a value `if`, a `switch`), which can never be assigned to.</summary>
    private static bool IsControlFlowExpr(Item e) => e.Content is Zig.WhileValue or Zig.ForValue or Zig.InlineForValue
        or Zig.LabeledLoopExpr or Zig.IfElseExpr or Zig.IfThenExpr or Zig.SwitchExpr;
    private CStmt LowerAssignOpStmt(Item lhs, Item opItem, Item rhs) => opItem.Content switch
    {
        // zig's "invalid left-hand side to assignment": a prong `=> for (xs) |x| sum += x,` assigns to the whole loop, since a
        // prong body is `Expr (AssignOp Expr)?` and a loop's brace-less body is an Expr (write `{ sum += x; }`).
        _ when IsControlFlowExpr(lhs) => throw new CompileException("zig: invalid left-hand side to assignment"),
        Zig.AopAssign => LowerAssignStmt(lhs, rhs),
        _ when SaturatingOpOf(opItem) is { } op => SatCompoundAssign(lhs, op, rhs),
        _ when CompoundOpOf(opItem) is { } op => CompoundAssign(lhs, op, rhs),
        _ => throw new IrUnsupportedException("zig: assignment operator " + (opItem.Content?.GetType().Name ?? "null")),
    };
    /// <summary>The locals declared with a type annotation (<c>var a: i32 = 0;</c>): an <c>int</c> is an <c>i32</c> there and
    /// not a <c>comptime_int</c> that is carried in one (<see cref="SpellsItsType"/>).</summary>
    private readonly HashSet<Symbol> _annotatedLocals = new();

    /// <summary>The locals without an annotation that hold an <c>i32</c>, an <c>i64</c>, an <c>i128</c> or an <c>f64</c> all the same,
    /// since their initializer spells its type (<c>const n = count();</c>, <see cref="SpellsItsType"/>).</summary>
    private readonly HashSet<Symbol> _typedLocals = new();
    private CStmt LowerAssignStmt(Item lhsItem, Item rhsItem)
        => TryAssignComptimeVar(lhsItem, null, rhsItem) ?? RejectConstStore(lhsItem) ?? Hoisted(() =>
        {
            if (lhsItem.Content is Zig.Ident lhs && Tok(lhs.Arg0) == "_")
            {
                // `_ = attr;` / `_ = T;` over a comptime-only binding (a `field_attrs` entry or a type an `inline for` capture
                // bound, task #162): there is no runtime value to evaluate.
                if (rhsItem.Content is Zig.Ident discardedName && Tok(discardedName.Arg0) is var discardedText
                    && _symbols.Resolve(discardedText) is null
                    && (_comptimeAttrs.ContainsKey(discardedText) || _typeAliases.ContainsKey(discardedText)))
                {
                    return new Seq(new List<CStmt>());
                }
                // `_ = a catch {};` / `_ = a orelse break;` — the value is DISCARDED, so the
                // fallback arm needs no payload (a void block is fine here, as in zig).
                if (IsControlFlowFallback(rhsItem, out var dL, out var dC, out var dCap, out var dArm))
                {
                    return LowerControlFlowFallback(dL, dC, dCap, dArm, null);
                }
                var discarded = LowerExpr(rhsItem);
                // `_ = ctx;` over a `void` value (an unused `context: void` parameter) has nothing to
                // evaluate and no C# spelling: it emits nothing.
                if (discarded.Type.Unqualified is CType.VoidType && IsErasableVoid(discarded))
                {
                    return new Seq(new List<CStmt>());
                }
                return new ExprStmt(discarded);
            }
            // `buf[index..][0..2].* = std.fmt.digits2(…);` (std.Io.Writer.printIntAny): the deref of a slice is
            // the ARRAY it views, so storing an array into it copies the elements, as `@memcpy` does.
            if (lhsItem.Content is Zig.Deref { Arg0: var viewedItem } && IsSliceOperand(viewedItem))
            {
                var copyDest = LowerMemSlice(viewedItem, wantConst: false, out var copyElem);
                // An anonymous list (`… [0..2].* = .{ high, low };` in std.unicode) is the array the slice views, so it lowers
                // at that array type when the view's length is known.
                var copyValue = rhsItem.Content is Zig.AnonStructInit && copyDest is SliceNew { Len: var viewLen }
                                && _ir.ConstEval(viewLen) is { } viewCount and >= 0 and <= int.MaxValue
                    ? LowerExprSink(rhsItem, new CType.Array(copyElem, (int)viewCount))
                    : LowerExpr(rhsItem);
                // A `@Vector` stored into the array the slice views (std.unicode.utf8ToUtf16LeImpl's
                // `utf16le[dest_index..][0..chunk_len].* = utf16_chunk;`, task #144) writes its lanes there.
                if (copyValue.Type.Unqualified is CType.Vector)
                {
                    var destPtr = new Member(copyDest, "Ptr", false) { Type = new CType.Pointer(copyElem) };
                    return new ExprStmt(new Call("ZigVec.Store", new List<CExpr> { copyValue, destPtr }) { Type = CType.Void });
                }
                var copySrcElem = SliceElementOf(copyValue).Unqualified;
                var copySrc = copyValue.Type.Unqualified is CType.Slice
                    ? copyValue
                    : CoerceToSlice(copyValue, new CType.Slice(copySrcElem.WithQuals(TypeQual.Const)));
                return new ExprStmt(new ZigMemCall("CopyForwards", copyElem, new List<CExpr> { copyDest, copySrc }) { Type = CType.Void });
            }
            // `buffer.* = @bitCast(value)` with `buffer: *[N]u8` (std.mem.writeInt): the value's BYTES stored into the array
            // the pointer names. (It was once a store to the pointer itself, `buffer = BitCast<ulong, byte*>(value)`.)
            if (lhsItem.Content is Zig.Deref { Arg0: var arrayPtrItem }
                && rhsItem.Content is Zig.BuiltinCall { Arg2: not null, Arg0: var bitCastTok } bitCast && Tok(bitCastTok) == "@bitCast"
                && Flatten(bitCast.Arg2) is [var bitsItem])
            {
                bool pointsAtArray;
                using (EnterThrowawayHoist())
                {
                    pointsAtArray = LowerExpr(arrayPtrItem).Type.Unqualified is CType.Pointer { Pointee.Unqualified: CType.Array };
                }
                if (pointsAtArray)
                {
                    return new ExprStmt(new Call("System.Runtime.CompilerServices.Unsafe.WriteUnaligned",
                        new List<CExpr> { LowerExpr(arrayPtrItem), LowerExpr(bitsItem) }) { Type = CType.Void });
                }
            }
            // `v[i] = x` on a SIMD vector lane (std.crypto.blake3's counterLow vector, task #155) replaces the lane.
            if (TryVectorLaneStore(lhsItem, null, rhsItem) is { } laneStore) { return new ExprStmt(laneStore); }
            var target = LowerExpr(lhsItem);
            // `d = a;` between arrays: an element copy (the C# rep is the element pointer, so a plain assignment
            // would alias the storage). `d = undefined;` changes nothing. A ROW of a multi-dimensional array
            // (`self.cv_stack[self.cv_stack_len] = new_cv;` in std.crypto.blake3, task #154) is such a target too, and so is
            // the array a `*[N]T` names (`out.* = @as(*[digest_length]u8, @ptrCast(&d.h)).*;` in std.crypto.blake2's final,
            // task #184): a plain assignment there rebound the pointer PARAMETER, and the caller's array was never written.
            // A variable that holds a string literal holds a pointer, whose text nothing can write, so it is stored to below.
            var holdsLiteral = StringArrayType(target);
            if (holdsLiteral is null && target.Type.Unqualified is CType.Array { Count: not null } assignArr
                && target is VarRef or Member or DotCC.Ir.Index or Unary { Op: UnOp.Deref })
            {
                if (rhsItem.Content is Zig.UndefinedLit) { return new Seq(new List<CStmt>()); }
                var assigned = LowerExprSink(rhsItem, assignArr);
                return new ExprStmt(ArrayElementCopy(target, assigned, assignArr));
            }
            // `x = blk: { … break :blk v; };` — a labeled value-block assignment (Milestone L,
            // part 2): temp-fill against the lvalue's type, then assign the result temp into it.
            if (IsLabeledValue(rhsItem))
            {
                return LowerLabeledValue(rhsItem, target.Type,
                    temp => FillFromArm(target, new VarRef(temp) { Type = temp.Type }, target.Type));
            }
            // `x = switch (y) { … blk: {…} };` / `x = if (c) blk:{…} else …;` — a value-position
            // if/switch with a statement-producing branch (Milestone Y, part 1): temp-fill against
            // the lvalue's type, then assign the result temp into it.
            if (IsValueControlFlowStmt(rhsItem))
            {
                return LowerValueControlFlowStmt(rhsItem, target.Type,
                    temp => FillFromArm(target, new VarRef(temp) { Type = temp.Type }, target.Type));
            }
            var value = LowerExprSink(rhsItem, target.Type);   // target type is the sink (`x = .member;`)
            if (holdsLiteral is not null && (StringArrayType(value) is { } text ? !text.Equals(holdsLiteral) : value.Type.Unqualified is CType.Slice))
            {
                throw Mismatch(ZigTypeOf(target), ZigTypeOf(value));
            }
            return StoreStatement(target, value);
        });

    /// <summary>The statement that stores <paramref name="value"/>, lowered at the target's type, in
    /// <paramref name="target"/>. Storing a void value into void storage (<c>unit = {};</c>) moves no data; nor into
    /// void-as-data storage (the runtime <c>Unit</c>), such as hash_map's <c>self.values()[idx] = value;</c> for a set
    /// (<c>V = void</c>, std.BufSet, task #198), where the value is an erased <c>void</c> parameter. A <c>void</c> variable
    /// has no C# declaration (<see cref="ResultTempDecl"/>), so only what the value does is left (GH #483).</summary>
    private static CStmt StoreStatement(CExpr target, CExpr value)
        => target is VarRef && target.Type.Unqualified is CType.VoidType ? RunVoid(value)
            : IsVoidValueType(target.Type) && IsErasableVoid(value) ? new Seq(new List<CStmt>())
            : new ExprStmt(new Assign(null, target, value) { Type = target.Type });

    /// <summary>True when a callee names <c>assert</c> (a bare alias, <c>const assert = std.debug.assert;</c>,
    /// or a dotted <c>std.debug.assert</c>).</summary>
    private static bool IsAssertCallee(Item callee) => callee.Content switch
    {
        Zig.Ident id => Tok(id.Arg0) == "assert",
        Zig.Field f => Tok(f.Arg2) == "assert",
        _ => false,
    };
}
