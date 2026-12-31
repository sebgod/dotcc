#nullable enable

using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

/// <summary>Selection and iteration statements (C11 6.8.4, 6.8.5).</summary>
internal sealed partial class IrBuilder
{
    /// <summary>A statement that controls others. It is a block, and so is each statement it controls, with or without braces (C99
    /// 6.8.4p3, 6.8.5p5): a tag that one of these or the controlling expression declares, as <c>sizeof(struct p { int a; })</c>
    /// does, means nothing after it.</summary>
    private CStmt BuildControlStmt(Item it, SrcPos pos)
    {
        _symbols.EnterScope();
        var built = Build();
        _symbols.ExitScope();
        return built;

        CStmt Build()
        {
            switch (it.Content)
            {
                case C.StmtIf s:
                {
                    var cond = BuildExpr(s.Arg2);
                    var then = BuildControlled(s.Arg4);
                    return SetjmpGuardOf(cond, then, null, pos) ?? new If(cond, then, null) { Pos = pos };
                }
                case C.StmtIfElse s:
                {
                    var cond = BuildExpr(s.Arg2);
                    var then = BuildControlled(s.Arg4);
                    var els = BuildControlled(s.Arg6);
                    return SetjmpGuardOf(cond, then, els, pos) ?? new If(cond, then, els) { Pos = pos };
                }
                case C.StmtWhile s: return new While(BuildExpr(s.Arg2), BuildControlled(s.Arg4)) { Pos = pos };
                case C.StmtDoWhile s: return new DoWhile(BuildControlled(s.Arg1), BuildExpr(s.Arg4)) { Pos = pos };
                // for ( <decl> ; <cond>? ; <post>? ) <body>: Arg2 is the ScopeEnter epsilon;
                // Decl=Arg3, cond=Arg5, post=Arg7 (each null when absent), body=Arg9.
                case C.StmtForDecl s:
                    Gate(1999, "for-loop initializer declaration", s.Arg3);
                    return new For(BuildForInitDecl(s.Arg3), BuildForCond(s.Arg5), BuildForClause(s.Arg7), BuildControlled(s.Arg9)) { Pos = pos };
                // for ( init? ; cond? ; post? ) body: Arg2, Arg4, Arg6, each null when absent.
                case C.StmtForExpr s:
                {
                    var init = BuildForClause(s.Arg2) is { } initExpr ? new ExprStmt(initExpr) : null;
                    return new For(init, BuildForCond(s.Arg4), BuildForClause(s.Arg6), BuildControlled(s.Arg8)) { Pos = pos };
                }
                case C.StmtSwitch s: return BuildSwitch(s, pos);
                default: throw new IrUnsupportedException(TypeName(it.Content));
            }
        }
    }

    /// <summary>A statement that another one controls.</summary>
    private CStmt BuildControlled(Item it)
    {
        if (it.Content is C.Block) { return BuildStmt(it); }   // has a scope for its braces
        _symbols.EnterScope();
        var built = BuildStmt(it);
        _symbols.ExitScope();
        return built;
    }
}
