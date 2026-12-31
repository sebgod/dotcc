#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace DotCC.Ir;

/// <summary>
/// <c>setjmp</c> returns once, and then again for every <c>longjmp</c> to its buffer, as long as its function runs (C11 7.13.2.1p2).
/// What the binder has for it is the place where control comes back (<see cref="SetjmpPoint"/>). No target language can enter a
/// function in the middle, but each can run a part of it again. So this pass makes a <see cref="SetjmpRegion"/> of the statements
/// that can run after the <c>setjmp</c>: a <c>longjmp</c> ends it early, and it starts over with the value.
/// <para>
/// When everything that may call <c>longjmp</c> from there on is in the statement list of the <c>setjmp</c>, behind it, the region is
/// the rest of that list, and it starts where control comes back. That is the usual case, and in the function's own list the only
/// one: <c>if (setjmp(b)) { …; return; } …</c>.
/// </para>
/// <para>
/// Otherwise (<c>while (next()) { if (setjmp(b)) … }</c>, where <c>next</c> may call it too, or two <c>setjmp</c>s in a row) the
/// region is the rest of the function, from the first statement with a <c>setjmp</c> in it. It holds all of them, each behind a
/// label, and goes to the right one first when it starts over. The back ends know how to jump into a nested statement, as C's
/// <c>goto</c> can.
/// </para>
/// </summary>
internal sealed class SetjmpRegions
{
    private readonly IrModule _module;

    /// <summary>Where the <c>setjmp</c>s of the function are: in which list of statements, and at which place there.</summary>
    private readonly List<(SetjmpPoint Point, IReadOnlyList<CStmt> List, int At)> _points = [];

    /// <summary>The number of each, from 1.</summary>
    private readonly Dictionary<SetjmpPoint, int> _numbers = new(ReferenceEqualityComparer.Instance);

    /// <summary>The statements with a <c>setjmp</c> in them.</summary>
    private readonly HashSet<CStmt> _with = new(ReferenceEqualityComparer.Instance);

    /// <summary>Which call of the function this is.</summary>
    private readonly Symbol _frame = Local("__sjframe", CType.LongLong);

    /// <summary>Which of its <c>setjmp</c>s a region that holds several goes to when it starts over; 0 the first time.</summary>
    private readonly Symbol _point = Local("__sjpoint", CType.Int);

    private SetjmpRegions(IrModule module) => _module = module;

    /// <summary>Give every function that calls <c>setjmp</c> its regions.</summary>
    internal static void Run(IrModule module)
    {
        for (var i = 0; i < module.Functions.Count; i++)
        {
            if (module.Functions[i] is { CallsSetjmp: true } function)
            {
                module.Functions[i] = function with { Body = new SetjmpRegions(module).Lower(function.Body) };
            }
        }
    }

    /// <summary>The label of a region, or of a <c>setjmp</c> in one that holds several.</summary>
    internal static string Label(int number) => $"__setjmp_{number}";

    /// <summary>A variable of the lowering's own. C reserves names like these (7.1.3).</summary>
    internal static Symbol Local(string name, CType type)
        => new() { Name = name, TargetName = name, Kind = SymKind.Var, Type = type, Storage = Storage.Auto };

    /// <summary>What the runtime has for a call of a function that calls <c>setjmp</c>: a number of its own.</summary>
    private static readonly Symbol FrameFunction = LibraryFunction("__setjmp_frame", CType.LongLong);

    /// <summary>The runtime's <c>setjmp</c>: it stores in the buffer which call of the function it is in and which of the
    /// function's <c>setjmp</c>s it is, and returns 0.</summary>
    private static readonly Symbol SetjmpFunction = LibraryFunction("setjmp", CType.Int, new CType.Pointer(CType.LongLong), CType.LongLong, CType.Int);

    /// <summary>A function of the runtime's that the compiler calls by itself.</summary>
    private static Symbol LibraryFunction(string name, CType result, params CType[] parameters) => new()
    {
        Name = name,
        TargetName = name,
        Kind = SymKind.Func,
        Type = new CType.Func(result, parameters, Variadic: false),
        IsGlobal = true,
        FromSystemHeader = true,
        IsCompilersOwn = true,
    };

    /// <summary>A call of <paramref name="function"/>.</summary>
    private static Call CallOf(Symbol function, params CExpr[] arguments)
    {
        var type = (CType.Func)function.Type;
        return new Call(function.Name, arguments, type.Params, function) { Type = type.Return };
    }

    private static VarRef Read(Symbol variable) => new(variable) { Type = variable.Type, IsLValue = true };

    private static LitInt Number(int value) => new(value.ToString(System.Globalization.CultureInfo.InvariantCulture), value) { Type = CType.Int };

    private static DeclStmt Declare(Symbol variable, CExpr value) => new([new LocalDecl(variable, value)]);

    private Block Lower(Block body)
    {
        body = body with { Stmts = InLists(body.Stmts) };
        Find(body);
        if (_points.Count == 0) { return body; }

        var stmts = body.Stmts;
        var first = stmts.TakeWhile(s => !_with.Contains(s)).Count();
        var runs = GoesBackTo(stmts, first);
        var start = Entrance(stmts, runs);
        var frame = Declare(_frame, CallOf(FrameFunction));
        if (_points.All(p => Covers(p.List, p.At, stmts, runs)))
        {
            return body with { Stmts = [.. stmts.Take(start), frame, .. WithValue(RestOfLists(stmts.Skip(start)))] };
        }

        // The region may start at a setjmp, which needs no label then.
        var atStart = stmts[start] as SetjmpPoint;
        var rest = Labelled(stmts.Skip(atStart is null ? start : start + 1));
        var goTo = _points.Where(p => !ReferenceEquals(p.Point, atStart)).Select(p => _numbers[p.Point]).Select(CStmt (n)
            => new If(new Binary(BinOp.Eq, Read(_point), Number(n)) { Type = CType.Int }, new Goto(Label(n)), null));
        var region = new SetjmpRegion(0, _frame, Value, _point, new Block([.. goTo, .. rest]));
        return body with
        {
            Stmts = [.. stmts.Take(start), frame, Declare(_point, Number(0)), .. WithValue(atStart is null ? [region] : [Arm(atStart), region])],
        };
    }

    /// <summary>What the <c>setjmp</c>s return, in one variable for the function.</summary>
    private Symbol Value => _points[0].Point.Value;

    /// <summary><paramref name="list"/> behind the declaration of <see cref="Value"/>, which gets its value right away when the list
    /// starts with a <c>setjmp</c>.</summary>
    private IEnumerable<CStmt> WithValue(IReadOnlyList<CStmt> list)
        => list[0] is ExprStmt { Expr: Assign { Target: VarRef { Sym: var target }, Value: var returned } } && ReferenceEquals(target, Value)
            ? [Declare(Value, returned), .. list.Skip(1)] : [Declare(Value, Number(0)), .. list];

    // ---- where the setjmps are ---------------------------------------------

    /// <summary>The statements with each <c>setjmp</c> in a list of statements, right before the one that reads its value: not
    /// behind a label, nor as what an <c>if</c> or a loop controls without braces.</summary>
    private static List<CStmt> InLists(IEnumerable<CStmt> list)
    {
        var result = new List<CStmt>();
        void Add(CStmt s)
        {
            switch (s)
            {
                case Seq q:
                    foreach (var x in q.Stmts) { Add(x); }
                    break;
                case Labeled { Body: Seq or Labeled } l:
                    result.Add(new Labeled(l.Name, Nothing) { Pos = l.Pos });
                    Add(l.Body);
                    break;
                default:
                    result.Add(Nested(s));
                    break;
            }
        }
        foreach (var s in list) { Add(s); }
        return result;
    }

    /// <summary><paramref name="s"/> with the lists of statements in it as <see cref="InLists"/> makes them.</summary>
    private static CStmt Nested(CStmt s) => s switch
    {
        Block b => b with { Stmts = InLists(b.Stmts) },
        If f => f with { Then = Controlled(f.Then), Else = f.Else is { } e ? Controlled(e) : null },
        While w => w with { Body = Controlled(w.Body) },
        DoWhile dw => dw with { Body = Controlled(dw.Body) },
        For fr => fr with { Body = Controlled(fr.Body) },
        Labeled l => l with { Body = Nested(l.Body) },
        CaseLabelStmt cl => cl with { Body = Controlled(cl.Body) },
        Switch sw => sw with { Sections = sw.Sections.Select(x => x with { Body = InLists(x.Body) }).ToList() },
        _ => s,
    };

    /// <summary>The same for what an <c>if</c> or a loop controls, which gets braces if it is more than one statement.</summary>
    private static CStmt Controlled(CStmt s) => s is Seq or Labeled ? new Block(InLists([s])) { Pos = s.Pos } : Nested(s);

    private static Block Nothing => new([]);

    /// <summary>Fill <see cref="_points"/>, <see cref="_numbers"/> and <see cref="_with"/> with what is in <paramref name="s"/>,
    /// and return whether anything is.</summary>
    private bool Find(CStmt s)
    {
        var found = false;
        void In(IReadOnlyList<CStmt> list)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] is SetjmpPoint p)
                {
                    _points.Add((p, list, i));
                    _numbers.Add(p, _points.Count);
                    _with.Add(p);
                    found = true;
                }
                else if (Find(list[i])) { found = true; }
            }
        }
        switch (s)
        {
            case Block b: In(b.Stmts); break;
            case Switch sw: foreach (var x in sw.Sections) { In(x.Body); } break;
            default: foreach (var x in s.SubStatements()) { found |= Find(x); } break;
        }
        if (found) { _with.Add(s); }
        return found;
    }

    // ---- what can run after them -------------------------------------------

    /// <summary><paramref name="s"/> and every statement in it.</summary>
    private static IEnumerable<CStmt> All(CStmt s) => s.SubStatements().SelectMany(All).Prepend(s);

    /// <summary>The labels in <paramref name="list"/>.</summary>
    private static HashSet<string> Labels(IEnumerable<CStmt> list) => list.SelectMany(All).OfType<Labeled>().Select(l => l.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>How many <c>goto</c>s in <paramref name="list"/> go to one of <paramref name="labels"/>.</summary>
    private static int GotosTo(HashSet<string> labels, IEnumerable<CStmt> list) => list.SelectMany(All).OfType<Goto>().Count(g => labels.Contains(g.Label));

    /// <summary>Where the statements of the function's own list start that can run once the one at <paramref name="from"/> has:
    /// there, or at a label before it that a <c>goto</c> goes back to.</summary>
    private static int GoesBackTo(IReadOnlyList<CStmt> list, int from)
    {
        for (var i = 0; i < from; i++)
        {
            if (Labels([list[i]]) is { Count: > 0 } labels && GotosTo(labels, list.Skip(from)) > 0) { return GoesBackTo(list, i); }
        }
        return from;
    }

    /// <summary>Where a region that is to hold the statements from <paramref name="from"/> on has to start, so that no
    /// <c>goto</c> goes into it from before: no target can enter a <c>try</c> so.</summary>
    private static int Entrance(IReadOnlyList<CStmt> list, int from)
    {
        var labels = Labels(list.Skip(from));
        for (var i = 0; i < from; i++)
        {
            if (GotosTo(labels, [list[i]]) > 0) { return Entrance(list, GoesBackTo(list, i)); }
        }
        return from;
    }

    /// <summary>Whether the statements of <paramref name="list"/> behind the <c>setjmp</c> at <paramref name="at"/> are all that
    /// a <c>longjmp</c> to it can come from, out of the function's <paramref name="body"/> from <paramref name="runs"/> on, and
    /// no <c>goto</c> goes into them.</summary>
    private bool Covers(IReadOnlyList<CStmt> list, int at, IReadOnlyList<CStmt> body, int runs)
    {
        var rest = list.Skip(at + 1).ToList();
        var labels = Labels(rest);
        return MayJump(rest) == MayJump(body.Skip(runs)) && GotosTo(labels, rest) == GotosTo(labels, body);
    }

    /// <summary>How many calls in <paramref name="list"/> may end in a <c>longjmp</c>.</summary>
    private int MayJump(IEnumerable<CStmt> list)
    {
        var count = 0;
        void Count(CExpr e) => count += MayJump(e) ? 1 : 0;
        foreach (var s in list)
        {
            StmtTree.ForEachExpr(s, Count, () => count++);
            foreach (var array in All(s).OfType<ArrayDecl>()) { StmtTree.VisitExpr(array.CountExpr, Count, () => count++); }
        }
        return count;
    }

    /// <summary>Whether <paramref name="e"/> is a call that may end in a <c>longjmp</c>: of a function of the program's, or of one of
    /// the library's that calls one, which it is given (<c>qsort</c>) or was (a signal's handler).</summary>
    private bool MayJump(CExpr e) => e switch
    {
        IndirectCall => true,
        Call c => !IsLibrarys(c) || c.Callee is "longjmp" or "raise" or "kill" or "abort"
            || c.Args.Any(a => a.Type.Unqualified is CType.Func or CType.Pointer { Pointee.Unqualified: CType.Func }),
        _ => false,
    };

    /// <summary>Whether <paramref name="c"/> calls the C library for certain. A function that the program only declares may be in
    /// another object file.</summary>
    private bool IsLibrarys(Call c) => _module.CallsLibrary(c) && c.CalleeSym switch
    {
        { } function => function.FromSystemHeader || function.IsCompilersOwn,
        null => c.Callee.StartsWith("__", StringComparison.Ordinal) || c.Callee is "va_start" or "va_end" or "va_copy",
    };

    // ---- the regions --------------------------------------------------------

    /// <summary>What <c>setjmp</c> itself does, the first time it returns.</summary>
    private ExprStmt Arm(SetjmpPoint p)
        => new(new Assign(null, Read(p.Value), CallOf(SetjmpFunction, p.Env, Read(_frame), Number(_numbers[p]))) { Type = CType.Int }) { Pos = p.Pos };

    /// <summary><paramref name="list"/> with each <c>setjmp</c> in it before a region of its own, which is the rest of its list.</summary>
    private List<CStmt> RestOfLists(IEnumerable<CStmt> list)
    {
        var result = new List<CStmt>();
        var rest = list.ToList();
        for (var i = 0; i < rest.Count; i++)
        {
            if (rest[i] is SetjmpPoint p)
            {
                result.Add(Arm(p));
                result.Add(new SetjmpRegion(_numbers[p], _frame, p.Value, null, new Block(RestOfLists(rest.Skip(i + 1)))) { Pos = p.Pos });
                break;
            }
            result.Add(WithLists(rest[i], RestOfLists));
        }
        return result;
    }

    /// <summary><paramref name="list"/> with a label behind each <c>setjmp</c> in it.</summary>
    private List<CStmt> Labelled(IEnumerable<CStmt> list)
    {
        var result = new List<CStmt>();
        foreach (var s in list)
        {
            if (s is not SetjmpPoint p) { result.Add(WithLists(s, Labelled)); continue; }
            result.Add(Arm(p));
            result.Add(new Labeled(Label(_numbers[p]), Nothing) { Pos = p.Pos });
        }
        return result;
    }

    /// <summary><paramref name="s"/> with <paramref name="rewrite"/> applied to each list of statements in it that has a
    /// <c>setjmp</c> somewhere.</summary>
    private CStmt WithLists(CStmt s, Func<IEnumerable<CStmt>, List<CStmt>> rewrite)
    {
        CStmt In(CStmt x) => WithLists(x, rewrite);
        return !_with.Contains(s) ? s : s switch
        {
            Block b => b with { Stmts = rewrite(b.Stmts) },
            If f => f with { Then = In(f.Then), Else = f.Else is { } e ? In(e) : null },
            While w => w with { Body = In(w.Body) },
            DoWhile dw => dw with { Body = In(dw.Body) },
            For fr => fr with { Body = In(fr.Body) },
            Labeled l => l with { Body = In(l.Body) },
            CaseLabelStmt cl => cl with { Body = In(cl.Body) },
            Switch sw => sw with { Sections = sw.Sections.Select(x => x with { Body = rewrite(x.Body) }).ToList() },
            _ => throw new IrUnsupportedException($"a setjmp in a statement of the kind {s.GetType().Name}"),
        };
    }
}
