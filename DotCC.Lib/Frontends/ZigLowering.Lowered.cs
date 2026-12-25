#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Runtime.ExceptionServices;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Zig binder: lowerings kept for a moment. Some questions about an operand only its lowering answers (which
/// function a call reaches, and so how wide its result is), and lowering it once more to ask doubles the work at every
/// level of <c>f(f(f(x)))</c>. So a question asked right after an operand was lowered reads that lowering, and an
/// <c>anytype</c> argument, whose type selects the function before the call is built, is lowered once for both.
/// One concern of the <see cref="ZigLowering"/> binder; class doc + shared state live in the main file.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>One lowering of an expression: the result, the scope it was made in, and its number.</summary>
    private readonly record struct Lowering(CExpr Value, SymbolTable.Scope Scope, long Number);

    /// <summary>The latest lowering of each call, subscript and field read in the function at hand.</summary>
    private readonly Dictionary<Item, Lowering> _lowerings = new(ReferenceEqualityComparer.Instance);

    /// <summary>How many lowerings <see cref="Remember"/> has numbered. A caller notes it before it lowers an operand, to
    /// tell that operand's lowerings from older ones.</summary>
    private long _loweringCount;

    /// <summary>For a question about an operand that has not been lowered yet: no lowering is this late.</summary>
    private const long NotLoweredYet = long.MaxValue;

    /// <summary>Keep <paramref name="value"/> as the latest lowering of <paramref name="expr"/>, and return it.</summary>
    private CExpr Remember(Item expr, CExpr value)
    {
        _lowerings[expr] = new Lowering(value, _symbols.Innermost, ++_loweringCount);
        return value;
    }

    /// <summary>What <paramref name="expr"/> lowers to, to look at and not to emit. Its latest lowering answers when that
    /// came after number <paramref name="since"/> and in the scope that is open now: then it was made as part of the
    /// operand the caller has just lowered, with every name meaning what it means now. Otherwise it is lowered here, into
    /// a throwaway hoist.</summary>
    private CExpr LoweringOf(Item expr, long since)
    {
        if (_lowerings.TryGetValue(expr, out var made) && made.Number > since && ReferenceEquals(made.Scope, _symbols.Innermost))
        {
            return made.Value;
        }
        using (EnterThrowawayHoist()) { return LowerExpr(expr); }
    }

    /// <summary>An <c>anytype</c> argument lowered ahead of its call (<see cref="ReadAhead"/>).</summary>
    /// <param name="Value">What it lowered to; null when it did not lower.</param>
    /// <param name="Failure">Why it did not.</param>
    /// <param name="Since">The <see cref="_loweringCount"/> before it: the lowerings of its parts are later.</param>
    /// <param name="Hoisted">It put statements ahead of the one at hand. They went into a throwaway hoist, so the call has
    /// to lower it again, in its place.</param>
    /// <param name="Impure">It holds a call, which a later operand's hoisted statements must not pass.</param>
    internal sealed record ReadArgument(CExpr? Value, ExceptionDispatchInfo? Failure, long Since, bool Hoisted, bool Impure);

    /// <summary>A generic call resolved: the instance it selects, the runtime arguments that are left for the call, and
    /// the <c>anytype</c> ones as they were read to select it.</summary>
    internal sealed record ResolvedCall(Symbol Instance, IReadOnlyList<Item> RuntimeArgs, IReadOnlyDictionary<Item, ReadArgument> Read);

    /// <summary>Lower <paramref name="arg"/> before the call that takes it can be built, since its type selects the
    /// function. A failure is kept rather than thrown: an argument that is no runtime value (a comptime tuple, a pointer to
    /// a type) may still bind another way.</summary>
    private ReadArgument ReadAhead(Item arg)
    {
        var since = _loweringCount;
        using var hoist = EnterThrowawayHoist();
        try
        {
            var value = LowerExpr(arg);
            return new ReadArgument(value, null, since, Hoisted: _hoist is { Count: > 0 }, Impure: _hoistImpureSeen);
        }
        catch (IrUnsupportedException ex)
        {
            return new ReadArgument(null, ExceptionDispatchInfo.Capture(ex), since, Hoisted: false, Impure: false);
        }
    }

    /// <summary>The argument <see cref="LowerArgument"/> is passing to its parameter, and its lowering, which
    /// <see cref="LowerExpr"/> returns in place of making another.</summary>
    private (Item Item, ReadArgument Read)? _readArgument;

    /// <summary>Lower argument <paramref name="arg"/> at its parameter's type <paramref name="sink"/>, or take the lowering
    /// <paramref name="read"/> holds for it when that can stand as it is.</summary>
    /// <param name="since">The lowerings of the argument's parts are later than this (see <see cref="LoweringOf"/>).</param>
    private CExpr LowerArgument(Item arg, CType? sink, IReadOnlyDictionary<Item, ReadArgument>? read, out long since)
    {
        since = _loweringCount;
        if (read is null || !read.TryGetValue(arg, out var ready) || ready.Value is null || ready.Hoisted) { return LowerExprSink(arg, sink); }
        since = ready.Since;
        _readArgument = (arg, ready);
        try { return LowerExprSink(arg, sink); }
        finally { _readArgument = null; }
    }

    /// <summary>The lowering <see cref="LowerArgument"/> has at hand for <paramref name="expr"/>, or null.</summary>
    private CExpr? TakeReadArgument(Item expr)
    {
        if (_readArgument is not var (item, read) || !ReferenceEquals(item, expr)) { return null; }
        _readArgument = null;
        if (_hoist is not null && read.Impure) { _hoistImpureSeen = true; }
        return read.Value;
    }

    /// <summary>The literal of integer <paramref name="value"/> in type <paramref name="type"/>. A type narrower than
    /// <c>int</c> takes an <c>int</c> literal under a cast, since a <c>7u</c> would not narrow.</summary>
    private static CExpr IntegerLiteral(System.Int128 value, CType type)
    {
        var carrier = type.SizeOf < 4 ? CType.Int : type;
        var magnitude = value < 0 ? -value : value;
        CExpr literal = new LitInt(magnitude.ToString(CultureInfo.InvariantCulture), magnitude <= long.MaxValue ? (long)magnitude : null) { Type = carrier };
        if (value < 0) { literal = new Unary(UnOp.Neg, literal) { Type = carrier }; }
        return type.SizeOf < 4 ? new Cast(type, literal) { Type = type } : literal;
    }

    /// <summary>A constant's value: integer arithmetic over literals alone becomes the literal it comes to, any other value
    /// stays as it is. A constant is inlined where it is read, so without this <c>const b = a + a; const c = b + b;</c>
    /// doubles the text with every constant. A result its type does not hold stays too, for C# to reject.</summary>
    private CExpr FoldConstant(CExpr value)
    {
        var core = value;
        while (core is Paren or Cast) { core = core is Paren p ? p.Inner : ((Cast)core).Operand; }
        return core is Binary && IsArithmeticOverLiterals(core)
               && value.Type.Unqualified is CType.Prim { Integer: true, Name: not "_Bool" } type
               && _ir.ConstEval128(value) is { } exact && _ir.EvalComptimeValue(value) is IrModule.CtInt { Value: var folded } && folded == exact
            ? IntegerLiteral(folded, type)
            : value;
    }

    /// <summary>Whether <paramref name="e"/> is an integer literal, or arithmetic (no comparison) over nothing else.</summary>
    private static bool IsArithmeticOverLiterals(CExpr e) => e switch
    {
        LitInt => true,
        Paren p => IsArithmeticOverLiterals(p.Inner),
        Cast c => IsArithmeticOverLiterals(c.Operand),
        Unary { Op: UnOp.Neg or UnOp.BitNot or UnOp.Plus } u => IsArithmeticOverLiterals(u.Operand),
        Binary { Op: BinOp.Add or BinOp.Sub or BinOp.Mul or BinOp.Div or BinOp.Mod or BinOp.Shl or BinOp.Shr
                     or BinOp.BitAnd or BinOp.BitOr or BinOp.BitXor } b => IsArithmeticOverLiterals(b.Left) && IsArithmeticOverLiterals(b.Right),
        _ => false,
    };
}
