#nullable enable

using System.Collections.Generic;
using System.Linq;
using DotCC.Ir;

namespace DotCC.Frontends;

/// <summary>Untyped floats, zig's <c>comptime_float</c>: which values are, and how one takes the type of what stands beside it.
/// The IR has one as a <c>double</c>, as it has an <c>f64</c>, and C computes in <c>double</c> beside an <c>f32</c> too, which
/// rounds twice and makes <c>x == 0.1</c> false. One concern of the <see cref="ZigLowering"/> binder.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>Whether a value is an untyped float: a literal, a constant or a part of one that stands for it, or what an operator,
    /// a math builtin or a choice makes of untyped numbers. A value whose type is spelled (<c>@as(f64, 0.1)</c>,
    /// <c>const t: f64 = 0.1;</c>) is a cast, or read from what was declared.</summary>
    private bool IsUntypedFloat(CExpr value)
    {
        bool IsOperand(CExpr operand) => IntegerTypeOf(operand.Type) is not null ? _ir.ConstEval(operand) is not null : IsUntypedFloat(operand);
        return value.Type.Unqualified == CType.Double && value switch
        {
            LitFloat => true,
            VarRef { Sym: var name } => _comptimeFloatConsts.ContainsKey(name) || _untypedTemps.Contains(name),
            Member or TupleIndex => PartOfLiteral(value) is { } part && IsUntypedFloat(part),
            Paren p => IsUntypedFloat(p.Inner),
            ComptimeFold f => IsUntypedFloat(f.Inner),
            Unary { Op: UnOp.Neg or UnOp.Plus } u => IsUntypedFloat(u.Operand),
            Binary { Op: BinOp.Add or BinOp.Sub or BinOp.Mul or BinOp.Div or BinOp.Mod } b => IsOperand(b.Left) && IsOperand(b.Right),
            // zig has settled which: one that only the running program knows would need a type.
            CondExpr c => IsUntypedFloat(c.Then) && IsUntypedFloat(c.Else),
            SwitchExpr s => s.Arms.All(arm => IsUntypedFloat(arm.Value)),
            Call { Callee: var callee, Args: var args } => (callee.StartsWith("System.Math.", System.StringComparison.Ordinal) || callee.StartsWith("ZigMath.", System.StringComparison.Ordinal))
                                                           && args.All(IsOperand),
            _ => false,
        };
    }

    /// <summary>What a constant that was given a literal without a type (<c>const cfg = .{ .scale = 0.5 };</c>) holds in a part of
    /// it, <c>cfg.scale</c> or <c>t[0]</c>. Null for a part of anything else, which has the type that was declared for it.</summary>
    private CExpr? PartOfLiteral(CExpr part)
    {
        CExpr? Whole(CExpr value) => Unparen(value) switch
        {
            VarRef { Sym: var name } when _annotatedLocals.Contains(name) => null,
            VarRef { Sym: var name } => _constLocalValues.TryGetValue(name, out var local) ? Unparen(local) : _ir.ConstGlobalInits.GetValueOrDefault(name),
            var inner => PartOfLiteral(inner),
        };
        return Unparen(part) switch
        {
            Member { Arrow: false } m when IsAnonymousStruct(m.Base.Type) && Whole(m.Base) is StructInit literal => literal.Members.Where(field => field.Name == m.Field).Select(field => field.Value).FirstOrDefault(),
            TupleIndex t when Whole(t.Tuple) is TupleNew literal => literal.Elements[t.Index],
            _ => null,
        };
    }

    /// <summary>Whether a type is the one that a <c>.{ .x = 1 }</c> gets where no type is wanted (<see cref="AnonStructType"/>). Its
    /// fields have the types of their values, which nothing spells.</summary>
    private bool IsAnonymousStruct(CType type) => type.Unqualified is CType.Named { Name: var name } && _shared.AnonStructs.ContainsValue(name);

    /// <summary>An untyped number as the float of type <paramref name="type"/> that is nearest to it. An <c>f128</c> is worked
    /// out from the spelling, and so is an <c>f32</c> of a single literal; any other has been a <c>double</c>.</summary>
    private CExpr FloatAt(CExpr number, CType type)
        => number.Type.Unqualified.Equals(type) ? number
            : RetypeFloatLiteralTree(number, type, _comptimeFloatConsts) is { } retyped
              && (type is CType.Float128Type || Unparen(retyped) is LitFloat or Unary { Operand: LitFloat }) ? retyped
            : new Cast(type, number) { Type = type, InRange = true };

    /// <summary>An operand of an operator whose <paramref name="other"/> one has a float type of its own: an untyped number takes
    /// that type, so it is the <c>f32</c> or the <c>f128</c> nearest its spelling (<c>x == 0.1</c>, <c>q > 0.1</c>), not the
    /// <c>double</c> nearest it (task #214).</summary>
    private CExpr BesideFloat(CExpr value, CExpr other)
        => FloatPrecision(other.Type) is not null && !IsUntypedFloat(other) && (IsUntypedFloat(value) || IntegerTypeOf(value.Type) is { IsComptimeInt: true })
            ? FloatAt(value, other.Type.Unqualified)
            : value;

    /// <summary>The value of an untyped float that an <c>anytype</c> parameter is given, or null for any other argument. As with an
    /// untyped integer (<see cref="ComptimeIntAnytypeArg"/>), zig makes an instance of the function for it.</summary>
    /// <param name="read">The argument, lowered ahead of the call.</param>
    private IrModule.CtFloat? ComptimeFloatAnytypeArg(ReadArgument read)
        => read.Value is { } value && IsUntypedFloat(value)
            ? _ir.EvalComptimeValue(RetypeFloatLiteralTree(value, CType.Double, _comptimeFloatConsts) ?? value) as IrModule.CtFloat   // a constant by its literal
            : null;
}
