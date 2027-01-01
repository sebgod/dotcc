#nullable enable

using System.Collections.Generic;

namespace DotCC.Ir;

/// <summary>What a call passes: the arguments that a prototype asks for (C11 6.5.2.2p2), each converted to its parameter, or without one
/// (<c>int f();</c> before C23) whatever arguments there are, promoted (p6).</summary>
internal sealed partial class IrBuilder
{
    // ---- with a prototype --------------------------------------------------

    /// <summary>What this unit says about functions of the program that an earlier unit has declared in other words
    /// (<see cref="DeclareFunc"/>). A call is checked against that, as each file is compiled alone.</summary>
    private readonly Dictionary<Symbol, CType.Func> _declaredHere = new(ReferenceEqualityComparer.Instance);

    /// <summary>The type of <paramref name="value"/> as an operand (<see cref="OperandType"/>), by what this unit has declared.</summary>
    private CType TypeToHere(CExpr value) => Unparen(value) switch
    {
        VarRef { Sym: { Kind: SymKind.Func } function } when _declaredHere.TryGetValue(function, out var here) => here,
        Unary { Op: UnOp.AddrOf, Operand: VarRef { Sym.Kind: SymKind.Func } function } => TypeToHere(function),
        Call { CalleeSym: { Kind: SymKind.Func } function } when _declaredHere.TryGetValue(function, out var here) => here.Return,
        _ => OperandType(value),
    };

    /// <summary>Check and convert the arguments of a call to a function of type <paramref name="fn"/> (C11 6.5.2.2p2, p6 and p7).
    /// <paramref name="name"/>: what the call names the function by, if it does.</summary>
    private void PassArguments(List<CExpr> args, CType.Func fn, string? name, SrcPos pos)
    {
        var (given, taken) = (args.Count, fn.Params.Count);
        if (!fn.NoPrototype && (given < taken || given > taken && !fn.Variadic))
        {
            var called = name is null ? "function" : $"function '{name}'";
            ReportError($"too {(given < taken ? "few" : "many")} arguments to {called}; expected {(fn.Variadic ? "at least " : "")}{taken}, have {given}", pos);
        }
        for (var i = 0; i < given; i++)
        {
            if (i < taken) { args[i] = Converted(args[i], fn.Params[i], args[i].Pos, new(Storing.Argument, i + 1, name)); }
            else if (args[i].Type.Unqualified is CType.VoidType && !IsErroneous(args[i])) { ReportError(VoidExpression, args[i].Pos); }
            else { args[i] = Module.Promoted(args[i]); }
        }
    }

    /// <summary>A call through a function pointer. Its parameter types drive the same conversion of the arguments as a direct call's do
    /// (GH #230: <c>s.fn(0)</c> passes <c>null</c>).</summary>
    private static IndirectCall CallThrough(CExpr callee, CType.Func fn, List<CExpr> args)
    {
        var called = AsCalledWith(callee, fn, args);
        return new IndirectCall(called, args, (called.Type.Unqualified as CType.Func)?.Params ?? fn.Params) { Type = fn.Return };
    }

    // ---- without one -------------------------------------------------------

    /// <summary>The type of a function that nothing declares. C90 has it declared by its call, as <c>extern int f();</c> (3.3.2.2).</summary>
    private static readonly CType.Func ImplicitFunction = new(CType.Int, [], Variadic: false) { NoPrototype = true };

    /// <summary>The calls of functions that no prototype was known of: the function, or its name if nothing declares it, and what it is
    /// taken to take.</summary>
    private readonly List<(Symbol? Function, string Name, List<CType> Taken)> _openCalls = [];

    /// <summary>What <paramref name="function"/>, declared as <c>int f();</c> or not at all, takes in a call with
    /// <paramref name="args"/>: what these are promoted to, until <see cref="SettleOpenCalls"/> has seen its definition.</summary>
    private List<CType> TakenBy(Symbol? function, string name, List<CExpr> args)
    {
        var taken = args.ConvertAll(a => CType.DefaultPromoted(a.Type));
        if (taken.Count > 0) { _openCalls.Add((function, name, taken)); }
        return taken;
    }

    /// <summary>Give each call of <see cref="TakenBy"/> the types that the function is defined with, if the program defines it. They are
    /// compatible with what the call passes, or the program is wrong, and an enum among them is a type of its own in C#.</summary>
    private void SettleOpenCalls()
    {
        foreach (var (function, name, taken) in _openCalls)
        {
            var type = (function ?? _externalFunctions.GetValueOrDefault(name))?.Type.Unqualified;
            if (type is not CType.Func { NoPrototype: false, Params: var own } || own.Count != taken.Count) { continue; }
            for (var i = 0; i < own.Count; i++) { taken[i] = own[i]; }
        }
    }

    /// <summary>A function pointer whose type does not say what the function takes, <c>int (*f)()</c>, as one to a function that takes
    /// <paramref name="args"/> as they are passed.</summary>
    private static CExpr AsCalledWith(CExpr callee, CType.Func fn, List<CExpr> args)
    {
        if (!fn.NoPrototype || args.Count == 0) { return callee; }
        var type = fn with { Params = args.ConvertAll(a => CType.DefaultPromoted(a.Type)), NoPrototype = false };
        return new Cast(type, callee) { Type = type, Pos = callee.Pos };
    }
}
