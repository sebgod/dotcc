#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DotCC.Ir;

// ---------------------------------------------------------------------------
// Milestone T — the unified compile-time interpreter.
//
// dotcc historically grew several ad-hoc constant folders (the C-side
// `ConstEval`/`ApplyConstBin`, the Zig-side `ZigConstEval`, `ConstEvalArraySize`).
// They diverged: the Zig one handled only literals + unary, the C one added
// binary arithmetic/bitwise but no relational/logical, neither computed wider
// than `long`. This file replaces them with ONE tree-walk over the lowered,
// typed `CExpr` — the seed of comptime VALUES (Milestone T). Both front-ends
// route their constant positions through it, so a feature added here (binary-op
// enum initializers, relational/logical folding, 128-bit arithmetic) lights up
// for both languages at once.
//
// The value domain is deliberately int / float / bool ONLY: NO `type` variant
// and NO pointer variant. That single omission is the firewall that keeps
// value-comptime from sliding into type-comptime — the moment a comptime
// expression would need a type-as-value or a comptime pointer, it simply isn't
// a `ComptimeValue` and the eval returns null (the caller decides whether that
// position requires a constant). One deliberate hole (the comptime-engine segment
// E1): the aggregates are MUTABLE references, so a pointer to a comptime struct or
// array evaluates to the aggregate itself (`self: *Acc`, `fill(&buf, v)`), with no
// pointer variant; a pointer to a scalar still is not a value. Integer arithmetic is carried in
// <see cref="System.Int128"/> so a comptime computation that genuinely exceeds
// 64 bits (now that the i128/u128/__int128 types exist) has somewhere to live.
// ---------------------------------------------------------------------------
internal sealed partial class IrModule
{
    /// <summary>A side-effect-free compile-time VALUE — the result of evaluating
    /// the C/Zig value subset at dotcc compile time. No <c>type</c> variant and no
    /// pointer variant (the value-/type-comptime firewall — see the file header).</summary>
    internal abstract record ComptimeValue;

    /// <summary>A comptime integer, carried in 128 bits so a computation can exceed
    /// <c>long</c>. <see cref="Type"/> is the C type the value is typed at (drives the
    /// usual-arithmetic conversions and, eventually, the splice-back literal's carrier).</summary>
    internal sealed record CtInt(System.Int128 Value, CType Type) : ComptimeValue;

    /// <summary>A comptime floating value (always evaluated in <c>double</c>;
    /// <see cref="Type"/> records <c>float</c> vs <c>double</c> for splice typing).</summary>
    internal sealed record CtFloat(double Value, CType Type) : ComptimeValue;

    /// <summary>A comptime boolean — the result of a relational/equality/logical
    /// operator. Each front-end's adapter coerces it: C reads it as an <c>int</c>
    /// (0/1), Zig as a <c>bool</c>.</summary>
    internal sealed record CtBool(bool Value) : ComptimeValue;

    /// <summary>A comptime struct value (Milestone T — comptime aggregates) — a field-name → value
    /// map, MUTABLE in place so a comptime <c>c.field = v;</c> updates it and a later read sees the
    /// store. <see cref="Type"/> is the struct's <see cref="CType.Named"/>, which drives the
    /// splice-back field order/types (<see cref="SpliceStruct"/>) and the zero-fill of an
    /// <c>undefined</c>-initialized struct (<see cref="ZeroValue"/>). Still NO pointer variant — a
    /// struct value is a flat by-value record, the firewall holds (an array sibling, <c>CtArray</c>,
    /// is the next increment).</summary>
    internal sealed record CtStruct(Dictionary<string, ComptimeValue> Fields, CType Type) : ComptimeValue
    {
        /// <summary>For the payload of a tagged UNION (an overlaid C# struct), the variant last written: only
        /// it splices back, since writing every overlaid field would let the last one clobber it.</summary>
        public string? Active { get; set; }
    }

    /// <summary>A comptime fixed-array value (Milestone T — comptime aggregates / lookup tables) —
    /// N element values, MUTABLE in place so a comptime <c>t[i] = v;</c> updates an element and a
    /// later read sees it. <see cref="Element"/> is the element type, <see cref="Type"/> the array
    /// <see cref="CType.Array"/>. Splices back as a <see cref="StackArray"/>. Still NO pointer
    /// variant — the array is a flat by-value vector, the firewall holds.</summary>
    internal sealed record CtArray(ComptimeValue[] Elems, CType Element, CType Type) : ComptimeValue
    {
        /// <summary>The bytes of a string literal, which splice back as the literal. dotcc gives equal literals one
        /// address (their bytes are one blob of the assembly), so pointers into it agree without a static.</summary>
        public bool IsLiteral { get; init; }
    }

    /// <summary>A comptime <c>null</c> (the comptime engine's E2): what a <c>?comptime_int</c> function
    /// such as <c>std.simd.suggestVectorLength</c> returns when it has no answer. A present optional is
    /// just its payload, so this is the only optional value there is. <see cref="Type"/> is the optional
    /// (or pointer) type it was typed at; it splices back as <c>default(T)</c>.</summary>
    internal sealed record CtNull(CType Type) : ComptimeValue;

    /// <summary>The result of a comptime call to a <c>void</c> function (<c>std.debug.assert(…)</c>): no value, but
    /// not a failure either. It is only ever discarded.</summary>
    /// <summary>A comptime ERROR (the failure side of an error union: <c>error.Overflow</c> from
    /// <c>std.math.ceilPowerOfTwo</c>). A success is just its payload, so this is the only error-union value there is.</summary>
    internal sealed record CtError(System.Int128 Code) : ComptimeValue;

    /// <summary>A comptime enum literal with no result type yet (<c>.kw_if</c> in a tuple, task #113): its name, so two
    /// tuples that differ only in one key their own instances.</summary>
    internal sealed record CtEnumLiteral(string Name) : ComptimeValue;

    internal sealed record CtVoid : ComptimeValue
    {
        /// <summary>The one void value.</summary>
        public static readonly CtVoid Value = new();
    }

    /// <summary>A comptime SLICE (the comptime engine, for std.fmt's format strings): a window of
    /// <see cref="Length"/> elements of a comptime array starting at <see cref="Offset"/>. A string literal is a
    /// byte array, so <c>fmt[a..b]</c>, <c>.len</c> and <c>fmt[i]</c> evaluate. <see cref="Type"/> is the slice
    /// type; a byte slice splices back as a string literal.</summary>
    internal sealed record CtSlice(CtArray Backing, long Offset, long Length, CType Type) : ComptimeValue;

    /// <summary>A pointer to an element of a comptime array (a slice's <c>.Ptr</c>, moved by pointer
    /// arithmetic): the one pointer the interpreter models, since it never leaves the array it points into.</summary>
    internal sealed record CtElemPtr(CtArray Backing, long Index, CType Type) : ComptimeValue;

    /// <summary>The comptime engine's E3: comptime variables that outlive one evaluation, keyed by their
    /// <see cref="Symbol"/>. A Zig <c>comptime var s: S = .{…}</c> of an aggregate type lives here while its
    /// function lowers, so each <c>comptime s.method()</c> sees (and mutates) the value the previous one
    /// left. Read after the call frame; assigned in place.</summary>
    internal Dictionary<Symbol, ComptimeValue> ComptimeGlobals { get; } = new();

    /// <summary>A front end's top-level CONST aggregates by symbol, with their initializers: a comptime
    /// evaluation reading one evaluates the initializer, once (<see cref="EvalConstGlobal"/>).</summary>
    internal Dictionary<Symbol, CExpr> ConstGlobalInits { get; } = new();

    /// <summary>Each evaluated <see cref="ConstGlobalInits"/> entry (a const is never written, so one value
    /// serves every read); null marks one being evaluated, so a self-reference stops.</summary>
    private readonly Dictionary<Symbol, ComptimeValue?> _constGlobalValues = new();

    /// <summary>The comptime value of a top-level const aggregate (see <see cref="ConstGlobalInits"/>).</summary>
    private ComptimeValue? EvalConstGlobal(Symbol sym, CExpr init)
    {
        if (_constGlobalValues.TryGetValue(sym, out var known)) { return known; }
        _constGlobalValues[sym] = null;
        var saved = _comptimeFrame;
        _comptimeFrame = null;   // an initializer reads no caller's locals
        ComptimeValue? value = null;
        try
        {
            value = AtComptime(init);
            if (value is CtArray flat) { value = Shaped(flat, sym.Type); }
            return value;
        }
        finally
        {
            _comptimeFrame = saved;
            // Only a value is remembered. A miss may be this evaluation's own (ConstEval runs no calls, and `builtin.cpu`
            // holds one), so the next reader asks again.
            if (value is null) { _constGlobalValues.Remove(sym); } else { _constGlobalValues[sym] = value; }
            // Comptime data pointing at this const points at its global, wherever it is spliced back.
            if (value is CtArray { IsLiteral: false } && sym.Type.Unqualified is CType.Array || value is CtStruct && sym.Type.Unqualified is CType.Named)
            {
                _staticOfValue.TryAdd(value, (sym, value));
            }
        }
    }

    /// <summary>Evaluate <paramref name="e"/> to a comptime value, calls included (the comptime engine's
    /// E3: the initial value of a comptime aggregate variable). Null when it is not a compile-time value.
    /// The result is a fresh copy, never an alias of a value another variable holds.</summary>
    internal ComptimeValue? EvalComptimeValue(CExpr e) =>
        TryEvalTop(e, allowCalls: true) is { } v ? CloneComptime(v, e.Type) : null;

    /// <summary>The value that <paramref name="e"/> will have when the program comes to it, as far as that can be told now:
    /// <see cref="EvalComptimeValue"/> for an expression that zig does not evaluate at compile time. The functions it calls
    /// run as the program runs them, and <paramref name="asked"/> says that one of them does something else at compile time
    /// (<see cref="AsksInComptime"/>).</summary>
    internal ComptimeValue? ForeseeValue(CExpr e, out bool asked)
    {
        var outer = _asked;
        _asked = false;
        try { return TryEvalTop(e, allowCalls: true, atComptime: false) is { } v ? CloneComptime(v, e.Type) : null; }
        finally { (asked, _asked) = (_asked, outer); }
    }

    /// <summary>Whether the functions that the interpreter runs are called at compile time in the program too, and not only
    /// looked at ahead of time (<see cref="ForeseeValue"/>).</summary>
    private bool _calledAtComptime = true;

    /// <summary>Whether the evaluation has come through a function of <see cref="AsksInComptime"/>.</summary>
    private bool _asked;

    /// <summary>Evaluate what zig evaluates at compile time wherever it stands: a <c>comptime</c> expression, the initializer
    /// of a constant.</summary>
    private ComptimeValue? AtComptime(CExpr e)
    {
        var outer = _calledAtComptime;
        _calledAtComptime = true;
        try { return EvalComptime(e); }
        finally { _calledAtComptime = outer; }
    }

    /// <summary>The array that a constant of type <paramref name="type"/> holds when it is declared as a copy of
    /// <paramref name="source"/>: an array, or a pointer to the first element copied. <paramref name="constants"/> gives the
    /// initializer of each constant the front end knows. Null unless constants alone settle every element: no call is run,
    /// and no variable read, not a comptime one either, which may have been written since.</summary>
    internal CtArray? EvalConstantArray(CExpr source, CType.Array type, System.Func<Symbol, CExpr?> constants)
    {
        var outer = _constantInits;
        _constantInits = constants;
        try
        {
            return type.Slots is { } slots && ComptimeArrayWindow(TryEvalTop(source, allowCalls: false)) is var (elems, offset, _)
                && offset >= 0 && offset + slots <= elems.Length
                ? new CtArray(elems.Skip((int)offset).Take(slots).Select(e => CloneComptime(e, type.Element)).ToArray(), type.Element, type)
                : null;
        }
        finally { _constantInits = outer; }
    }

    /// <summary>The initializers <see cref="EvalConstantArray"/> reads names by, null outside of it.</summary>
    private System.Func<Symbol, CExpr?>? _constantInits;

    /// <summary>A short, stable digest of a comptime value's contents (FNV-1a over a canonical spelling), for keying
    /// a generic instance by a comptime STRUCT argument (<c>comptime cpu: std.Target.Cpu</c>).</summary>
    internal static string ComptimeDigest(ComptimeValue v)
    {
        var sb = new System.Text.StringBuilder();
        void Spell(ComptimeValue x)
        {
            switch (x)
            {
                case CtInt i: sb.Append('i').Append(i.Value.ToString(CultureInfo.InvariantCulture)); break;
                case CtFloat f: sb.Append('f').Append(f.Value.ToString("R", CultureInfo.InvariantCulture)); break;
                case CtBool b: sb.Append(b.Value ? 'T' : 'F'); break;
                case CtNull: sb.Append('n'); break;
                case CtEnumLiteral el: sb.Append('e').Append(el.Name).Append(';'); break;
                case CtArray a: sb.Append('['); foreach (var e in a.Elems) { Spell(e); sb.Append(','); } sb.Append(']'); break;
                case CtSlice sl:
                    sb.Append('<');
                    for (var k = 0; k < sl.Length; k++) { Spell(sl.Backing.Elems[sl.Offset + k]); sb.Append(','); }
                    sb.Append('>');
                    break;
                case CtStruct s:
                    sb.Append('{');
                    foreach (var kv in s.Fields.OrderBy(kv => kv.Key, System.StringComparer.Ordinal))
                    {
                        sb.Append(kv.Key).Append('=');
                        Spell(kv.Value);
                        sb.Append(';');
                    }
                    sb.Append('}');
                    break;
                default: sb.Append('?'); break;
            }
        }
        Spell(v);
        var h = 2166136261u;
        foreach (var ch in sb.ToString()) { h = unchecked((h ^ ch) * 16777619u); }
        return h.ToString("x8", CultureInfo.InvariantCulture);
    }

    /// <summary>Splice a comptime value back as an IR literal (see <see cref="Splice"/>); null when it has no C#
    /// literal form (a non-zero inline array), so a runtime use of it stays loud.</summary>
    internal CExpr? SpliceComptimeValue(ComptimeValue v)
    {
        try { return Splice(v); }
        catch (UnspliceableComptime) { return null; }
    }

    /// <summary>Splice a comptime value back at the <paramref name="type"/> of the place it is stored in, which tells a
    /// pointer to an aggregate from the aggregate; null as for the overload without one.</summary>
    internal CExpr? SpliceComptimeValue(ComptimeValue v, CType type)
    {
        try { return SpliceAt(v, type); }
        catch (UnspliceableComptime) { return null; }
    }

    /// <summary>A copy of a comptime value of type <paramref name="type"/> (null: not known, a value). Struct and array
    /// values are mutable references, so a value stored under a second name must not share them. What the value POINTS at is
    /// shared: a pointer to an aggregate is the aggregate itself here, and copying a pointer copies no pointee (GH #151).</summary>
    private ComptimeValue CloneComptime(ComptimeValue v, CType? type = null) => v switch
    {
        CtStruct or CtArray when type is not null && HeldType(type) is CType.Pointer => v,
        CtStruct s => new CtStruct(s.Fields.ToDictionary(kv => kv.Key, kv => CloneComptime(kv.Value, FieldTypeOf(s, kv.Key))), s.Type) { Active = s.Active },
        // A zig `[N:s]T` in a place of type `[N]T` leaves its sentinel behind.
        CtArray a when type?.Unqualified is CType.Array { Sentinel: null, Count: { } count, Element.Unqualified: not CType.Array } && a.Elems.Length == count + 1
            => new CtArray(a.Elems.Take(count).Select(e => CloneComptime(e, a.Element)).ToArray(), a.Element, type),
        CtArray a => a with { Elems = a.Elems.Select(e => CloneComptime(e, a.Element)).ToArray() },
        _ => v,
    };

    /// <summary>The type of a value here that has the type <paramref name="type"/>: an optional that is not null and an error
    /// union without an error are their payload.</summary>
    private static CType HeldType(CType type) => type.Unqualified switch
    {
        CType.Optional optional => HeldType(optional.Inner),
        CType.ErrorUnion union => HeldType(union.Payload),
        var held => held,
    };

    /// <summary>The declared type of a comptime struct's field, or of a tuple's element; null when it is not known.</summary>
    private CType? FieldTypeOf(CtStruct s, string field) => s.Type.Unqualified is CType.Tuple tuple
        ? int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var k) && k < tuple.Elements.Count ? tuple.Elements[k] : null
        : StructFieldType(s.Type, field);

    // The eval-step budget. Expression-only folding (Milestone T part 1) is bounded by
    // the tree size, so this is a safety net here; comptime calls / `inline` loops
    // (later parts) lean on it to reject a non-terminating comptime computation
    // (Zig's `@setEvalBranchQuota` exists for exactly this reason).
    private int _comptimeSteps;

    /// <summary>The budget dotcc has always used, and the floor
    /// <see cref="ComptimeStepBudget"/> can never be lowered below.</summary>
    internal const int DefaultComptimeStepBudget = 4_000_000;

    /// <summary>The eval-step budget in force. Raised by Zig's <c>@setEvalBranchQuota</c>
    /// (road-to-zig-std S7) and never lowered — zig's own rule for that builtin, and the reason the
    /// unit mismatch is harmless: zig counts BACKWARD BRANCHES while this counts eval STEPS, a
    /// strictly finer unit, so a quota that suffices there suffices here when taken as a floor.</summary>
    internal long ComptimeStepBudget { get; set; } = DefaultComptimeStepBudget;

    // The largest comptime array (element count) the interpreter will materialize — a backstop on
    // a `var t: [N]T = undefined;` with an absurd N (the fill loop is step-budgeted, but the array
    // allocation itself is not). Generous: a comptime lookup table is typically ≤ a few thousand.
    private const long ComptimeArrayCap = 1 << 20;

    // The active comptime call frame: a locals/params environment keyed by Symbol IDENTITY
    // (Symbol is a reference type — the SAME instance is shared by every VarRef/LocalDecl that
    // names it, so reference equality is the correct key under shadowing). Null outside a comptime
    // function call (plain const folding has no locals). Saved/restored around each nested call, so
    // recursion (e.g. fib) gets a fresh frame.
    private Dictionary<Symbol, ComptimeValue>? _comptimeFrame;

    // Whether a function CALL may be interpreted. A C function call is NOT a constant expression
    // (C §6.6), so the C const-folding entry (`ConstEval`) leaves this false and a call folds to
    // null (rejected as non-constant). Only the Zig `comptime` resolver enables it — comptime
    // function evaluation is a Zig-only capability in this milestone.
    private bool _comptimeAllowCalls;

    private void StepComptime()
    {
        if (++_comptimeSteps > ComptimeStepBudget)
        {
            throw new IrUnsupportedException(
                $"comptime evaluation exceeded the step budget ({ComptimeStepBudget}) — a non-terminating "
                + "comptime expression? Zig's `@setEvalBranchQuota(n)` raises it (never lowers it)");
        }
    }

    /// <summary>Whether a static initializer is the all-zero value default
    /// initialization gives (C11 6.7.9p10): the empty initializer, a null pointer, or a
    /// constant that folds to 0. A thread-local with any other initializer is set per
    /// thread on first access (GlobalVar.PerThreadInit), since every thread's slot
    /// otherwise starts zeroed.</summary>
    internal bool IsZeroInitializer(CExpr e) => e switch
    {
        DefaultLit or NullPtr => true,
        Paren p => IsZeroInitializer(p.Inner),
        _ => ConstEval(e) is 0,
    };

    /// <summary>Evaluate an integer constant expression to a signed <c>long</c>, or null
    /// if it is not a constant the interpreter folds (or its value does not fit
    /// <c>long</c>). The constant-expression entry point for both front-ends: C array
    /// bounds, enum/case/bit-field/designator values, and Zig array sizes / enum
    /// initializers all route here. A relational/logical result reads as C's <c>int</c>
    /// (0/1).</summary>
    internal long? ConstEval(CExpr e) =>
        TryEvalTop(e, allowCalls: false) switch
        {
            CtInt i when InLongRange(i.Value) => (long)i.Value,
            CtBool b => b.Value ? 1L : 0L,
            _ => null,
        };

    /// <summary>Evaluate an integer constant expression in 128 bits, for a value beyond
    /// <c>long</c>: an <c>enum(u64)</c> member of <c>maxInt(u64)</c> (std.Io.Limit's <c>unlimited</c>).
    /// Null when it is not a constant the interpreter folds.</summary>
    internal System.Int128? ConstEval128(CExpr e) =>
        TryEvalTop(e, allowCalls: false) switch
        {
            CtInt i => i.Value,
            CtBool b => b.Value ? 1 : 0,
            _ => null,
        };

    /// <summary><see cref="ConstEval128"/> together with whether a conversion or an operator on the way made an integer
    /// another number than it got (zig's <c>255 +% 1</c> on a <c>u8</c> is 0, C's <c>-1</c> beside an unsigned is its
    /// maximum), or shifted by a count outside the width, which C# masks. A back end whose target language computes the
    /// constant itself may only take it as this value when nothing did.</summary>
    internal (System.Int128 Value, bool Wrapped)? ConstEval128Noting(CExpr e) =>
        ConstEval128(e) is { } value ? (value, _lastEvalWrapped) : null;

    /// <summary>Whether the evaluation in progress has changed a number so far, see <see cref="ConstEval128Noting"/>.</summary>
    private bool _wrapped;

    /// <summary><see cref="_wrapped"/> of the evaluation that <see cref="TryEvalTop"/> ended last.</summary>
    private bool _lastEvalWrapped;

    /// <summary><see cref="ConvertTo"/>, noting an integer that comes out as another number than went in. A fraction
    /// is dropped, not wrapped; a float that is not finite has no integer at all.</summary>
    private ComptimeValue Converted(ComptimeValue v, CType t)
    {
        var converted = ConvertTo(v, t);
        if (converted is CtInt { Value: var result }
            && v switch
            {
                CtInt i => i.Value != result,
                CtFloat f => !double.IsFinite(f.Value) || (System.Int128)f.Value != result,
                _ => false,
            })
        {
            _wrapped = true;
        }
        return converted;
    }

    /// <summary>The top-level eval entry: reset the step budget + call frame, then evaluate. A
    /// <see cref="ComptimeAbort"/> (a body construct the interpreter doesn't evaluate) maps to null
    /// (not a compile-time constant); the step-budget overflow surfaces as a loud error.</summary>
    private ComptimeValue? TryEvalTop(CExpr e, bool allowCalls, bool atComptime = true)
    {
        // Re-entrant: a body lowered on demand (DemandFuncBody) may fold a constant of its own while an
        // outer evaluation is suspended mid-call, so the outer frame, budget and mode are put back.
        var (steps, frame, calls, called) = (_comptimeSteps, _comptimeFrame, _comptimeAllowCalls, _calledAtComptime);
        // The reason a miss is reported for is the OUTERMOST evaluation's: a nested one (a fold during a body lowered on
        // demand) keeps its miss to itself, so the outer diagnostic names what actually stopped the outer evaluation.
        var (outerMiss, nested) = (ComptimeMiss, _topEvalDepth > 0);
        if (!nested) { ComptimeMiss = null; }
        var outerWrapped = _wrapped;
        _wrapped = false;
        _topEvalDepth++;
        _comptimeSteps = 0;
        _comptimeFrame = null;
        _comptimeAllowCalls = allowCalls;
        _calledAtComptime = atComptime;
        // A question about a part of a `comptime` operand does not run the part: what would write to memory has no answer.
        var asked = OperandMemory is { Hidden: false, Running: false } memory ? SaveMemory(memory.Variables) : null;
        try
        {
            var value = EvalComptime(e);
            return asked is { IsChanged: true } ? null : value;
        }
        catch (ComptimeAbort ex) { ComptimeMiss ??= ex.Message; return null; }
        catch (ComptimeGoto) { return null; }   // a backward or stray jump: not evaluated
        finally
        {
            asked?.Restore();
            (_comptimeSteps, _comptimeFrame, _comptimeAllowCalls, _calledAtComptime) = (steps, frame, calls, called);
            _topEvalDepth--;
            if (nested) { ComptimeMiss = outerMiss; }
            (_lastEvalWrapped, _wrapped) = (_wrapped, outerWrapped);
        }
    }

    /// <summary>How many <see cref="TryEvalTop"/> evaluations are in progress (re-entrant through on-demand lowering).</summary>
    private int _topEvalDepth;

    /// <summary>Run <paramref name="body"/> in a fresh comptime frame (calls allowed) and return the value it left in
    /// <paramref name="result"/>: a container const computed by a labeled block (std.hash.crc's
    /// <c>const lookup_table = blk: { … break :blk table; };</c>), which zig evaluates at compile time. Null when the
    /// body is not something the interpreter runs; <see cref="ComptimeMiss"/> then says why.</summary>
    internal ComptimeValue? EvalComptimeBlock(CStmt body, Symbol result, bool returnIsResult = false)
    {
        var (steps, frame, calls, called) = (_comptimeSteps, _comptimeFrame, _comptimeAllowCalls, _calledAtComptime);
        _calledAtComptime = true;
        _comptimeSteps = 0;
        var local = new Dictionary<Symbol, ComptimeValue>();
        _comptimeFrame = local;
        _comptimeAllowCalls = true;
        ComptimeMiss = null;
        ComptimeReturned = false;
        try
        {
            EvalComptimeStmt(body);
            return local.TryGetValue(result, out var v) ? CloneComptime(v, result.Type) : null;
        }
        catch (ComptimeAbort ex) { ComptimeMiss ??= ex.Message; return null; }
        catch (ComptimeGoto) { return null; }
        // A function's whole-body `comptime { … return x; }` (task #100): an early `return` IS the block's result.
        catch (ComptimeReturn r) when (returnIsResult) { return r.Value is { } rv ? CloneComptime(rv) : null; }
        catch (ComptimeReturn) { ComptimeReturned = true; ComptimeMiss ??= "a `return` inside a const's initializer block"; return null; }
        finally { (_comptimeSteps, _comptimeFrame, _comptimeAllowCalls, _calledAtComptime) = (steps, frame, calls, called); }
    }

    /// <summary>A comptime block run ONE STATEMENT AT A TIME against a persistent frame (task #100): the front end lowers a
    /// statement, runs it here, and the frame's locals are published to <see cref="ComptimeGlobals"/> so the NEXT statement's
    /// lowering can fold them (std.StaticStringMap.initComptime's <c>var len_indexes: [self.max_len + 1]u32</c>, sized by what the
    /// block computed so far). <see cref="EndComptimeSession"/> withdraws them.</summary>
    internal sealed class ComptimeSession
    {
        internal readonly Dictionary<Symbol, ComptimeValue> Frame = new();
        internal int Steps;
    }

    /// <summary>Start a <see cref="ComptimeSession"/>.</summary>
    internal ComptimeSession BeginComptimeSession() => new();

    /// <summary>Run one lowered statement of a <see cref="ComptimeSession"/>: (true, value) when it returned (the block's
    /// result), (false, null) when it ran through, null when it does not evaluate at compile time. Its locals are published
    /// for the lowering of the next statement.</summary>
    internal (bool Returned, ComptimeValue? Value)? RunComptimeSessionStmt(ComptimeSession session, CStmt stmt)
    {
        var (steps, frame, calls, called) = (_comptimeSteps, _comptimeFrame, _comptimeAllowCalls, _calledAtComptime);
        _calledAtComptime = true;
        _comptimeSteps = session.Steps;
        _comptimeFrame = session.Frame;
        _comptimeAllowCalls = true;
        ComptimeMiss = null;
        try
        {
            EvalComptimeStmt(stmt);
            return (false, null);
        }
        catch (ComptimeReturn r) { return (true, r.Value is { } rv ? CloneComptime(rv) : null); }
        catch (ComptimeAbort ex) { ComptimeMiss ??= ex.Message; return null; }
        catch (ComptimeGoto) { return null; }
        finally
        {
            session.Steps = _comptimeSteps;
            (_comptimeSteps, _comptimeFrame, _comptimeAllowCalls, _calledAtComptime) = (steps, frame, calls, called);
            foreach (var (sym, value) in session.Frame) { ComptimeGlobals[sym] = value; }
        }
    }

    /// <summary>End a <see cref="ComptimeSession"/>: its locals stop being comptime values for the lowering.</summary>
    internal void EndComptimeSession(ComptimeSession session)
    {
        foreach (var sym in session.Frame.Keys) { ComptimeGlobals.Remove(sym); }
    }

    /// <summary>The comptime engine's E2 hook: asked for a callee whose body is not lowered yet, it lowers
    /// the body now (the Zig front-end's on-demand lowering) and answers whether it did. Installed by the
    /// Zig front-end for the length of its lowering, null otherwise (the C front-end has no deferred
    /// bodies).</summary>
    internal System.Func<Symbol, bool>? DemandFuncBody { get; set; }

    /// <summary>The functions that ask whether they run at compile time (zig's <c>@inComptime()</c>), found as their bodies
    /// were lowered for the program, where the answer is no.</summary>
    internal HashSet<Symbol> AsksInComptime { get; } = new();

    /// <summary>Asked for the body that a function of <see cref="AsksInComptime"/> has at compile time, which is another one
    /// than the program's: the two answers settle conditions, constants and sizes while the body is lowered. Null while the
    /// body is being lowered. Installed by the Zig front-end with <see cref="DemandFuncBody"/>.</summary>
    internal System.Func<Symbol, FuncDef?>? DemandComptimeBody { get; set; }

    private static bool InLongRange(System.Int128 v) =>
        v >= long.MinValue && v <= long.MaxValue;

    /// <summary>Resolve a deferred <c>comptime EXPR</c> to a spliced literal <see cref="CExpr"/>, or
    /// null if it does not evaluate to a compile-time constant value. The Zig front-end's post-pass
    /// calls this once every function body is lowered, so a comptime call can interpret its callee.</summary>
    internal CExpr? ResolveComptimeFold(CExpr inner)
    {
        ComptimeMiss = null;
        var outer = _asked;
        _asked = false;
        try
        {
            if (TryEvalTop(inner, allowCalls: true) is not { } v) { return null; }
            // An enum-typed call (`comptime Indexer.keyForIndex(i)`) evaluates to its tag integer, which C# will not store
            // into the enum without a cast (`E key = 0UL;` had been emitted).
            return inner.Type?.Unqualified is CType.Enum or CType.ErrorUnion ? SpliceAt(v, inner.Type) : Splice(v);
        }
        // A value with no C# literal form (a struct with a non-zero inline-array field: std.Target's
        // `Feature.Set{ .ints = … }`) keeps the expression it came from. The fold's callee is interpreted, so
        // it is pure, and running it yields the same value, unless it does something else at compile time.
        catch (UnspliceableComptime) when (!_asked) { return inner; }
        catch (UnspliceableComptime)
        {
            ComptimeMiss = "a value that C# has no literal for, of a function that does something else at runtime (`@inComptime()`)";
            return null;
        }
        finally { _asked = outer; }
    }

    /// <summary>Run <paramref name="body"/> at compile time and splice what it left in <paramref name="result"/> back as a
    /// literal (the statements that the operand of a <c>comptime</c> needs ahead of itself). Null when it does not evaluate
    /// or the value has no literal; <paramref name="returned"/> says that a <c>return</c> was reached.</summary>
    internal CExpr? ResolveComptimeBlock(CStmt body, Symbol result, out bool returned)
    {
        var value = EvalComptimeBlock(body, result);
        returned = value is null && ComptimeReturned;
        if (value is null) { return null; }
        try { return result.Type.Unqualified is CType.Enum or CType.ErrorUnion ? SpliceAt(value, result.Type) : Splice(value); }
        catch (UnspliceableComptime) { return null; }
    }

    /// <summary>Whether the last <see cref="EvalComptimeBlock"/> stopped at a <c>return</c>.</summary>
    private bool ComptimeReturned { get; set; }

    /// <summary>A comptime value C# cannot write as a literal (see <see cref="ResolveComptimeFold"/>).</summary>
    private sealed class UnspliceableComptime : System.Exception { }

    /// <summary>Why the most recent comptime evaluation stopped (the construct the interpreter does not
    /// evaluate), for the "did not evaluate" diagnostic. Null when nothing was recorded.</summary>
    internal string? ComptimeMiss { get; private set; }

    /// <summary>The loud error for a <c>comptime</c> value that does not fold, naming where the
    /// interpreter stopped when it knows.</summary>
    internal IrUnsupportedException ComptimeFoldFailure(CExpr inner) => new(
        "`comptime` expression did not evaluate to a compile-time constant value"
        + (inner is Call { CalleeSym: { } callee } ? $" (a call to '{callee.Name}')" : "")
        + (ComptimeMiss is { } why ? $"; the interpreter stopped at {why}" : ""));

    /// <summary>Re-materialize a <see cref="ComptimeValue"/> as an IR literal, so the rest of the
    /// pipeline (lower → emit) sees an ordinary constant. Int / float / bool splice to the matching
    /// literal; a comptime STRUCT splices to a <see cref="StructInit"/> (the array sibling is a later
    /// increment).</summary>
    private CExpr Splice(ComptimeValue v) => v switch
    {
        // A `std.mem.Alignment` (its byte units, task #108): rebuilt through the carrier's constructor.
        CtInt { Type.Unqualified: CType.Named { Name: RuntimeTypeNames.Alignment } } al => new Call("Alignment.fromByteUnits",
            new List<CExpr> { SpliceInt(new CtInt(al.Value, CType.ULong)) }, new List<CType> { CType.ULong }, null) { Type = al.Type },
        CtInt i => SpliceInt(i),
        CtFloat f => new LitFloat(FormatComptimeFloat(f.Value)) { Type = f.Type },
        CtBool b => new LitBool(b.Value) { Type = CType.Bool },
        // A tuple (an overflow builtin's `.{ result, bit }`): its elements, in order, each at its element type (an enum
        // member in std.meta.stringToEnum's `.{ name, @field(T, name) }` is the member, not its tag integer, task #116).
        CtStruct { Type.Unqualified: CType.Tuple tupleType } ts => new TupleNew(
            tupleType.Elements.Select((elementType, k) => ts.Fields.TryGetValue(k.ToString(CultureInfo.InvariantCulture), out var tv)
                ? SpliceAt(tv, elementType) : throw new UnspliceableComptime()).ToList(), tupleType) { Type = tupleType },
        CtStruct s => SpliceStruct(s),
        CtArray a => SpliceArray(a),
        CtNull n => new DefaultLit { Type = n.Type },
        CtSlice sl => SpliceSlice(sl),
        // A void result (`comptime std.debug.assert(…)` as a statement): zig's `{}`, which lowers to the same node.
        CtVoid => new DefaultLit { Type = CType.Void },
        // An enum literal with no result type yet (task #113): the node it came from, coerced where it meets an enum.
        CtEnumLiteral el => new DefaultLit { Type = new CType.EnumLiteral(el.Name) },
        _ => throw new IrUnsupportedException("comptime value cannot be spliced back (int/float/bool/struct/array)"),
    };

    /// <summary>Splice a comptime value at the type of the array element, tuple element or field it is stored in. An
    /// integer stored into an enum (std.enums' `r.* = @enumFromInt(f_value)`, still a comptime_int) is cast from the enum's
    /// underlying type, since C# has no conversion from a 128-bit carrier to an enum. A pointer to comptime data
    /// (std.StaticStringMap's `kvs = &.{ .keys = &final_keys, … }`, task #100) points at that data's static.</summary>
    private CExpr SpliceAt(ComptimeValue v, CType type) => type.Unqualified switch
    {
        CType.Enum en when v is CtInt ci => new Cast(en, SpliceInt(new CtInt(ci.Value, en.Underlying))) { Type = en },
        CType.Pointer pointer when SplicePointerTo(v, pointer) is { } pointed => pointed,
        // A null is that of the place, whatever it was written as: C# converts no `void*` to a `byte?` or a `byte*`.
        CType.Optional or CType.Pointer when v is CtNull => new DefaultLit { Type = type.Unqualified },
        // An error union is its payload or its error here, and has to be a union again where the running program reads it
        // (`try comptime f(2)`, GH #601).
        CType.ErrorUnion when v is CtError failed => new ErrUnionErr(SpliceInt(new CtInt(failed.Code, CType.ErrorSet))) { Type = type },
        CType.ErrorUnion { Payload: var payload } => new ErrUnionOk(v is CtVoid ? null : SpliceAt(v, payload)) { Type = type },
        _ => Splice(v),
    };

    /// <summary>Splice a comptime array value back as a <see cref="StackArray"/> — a dense element
    /// list (each element recursively spliced). At a local <c>const</c> use site this lowers to a
    /// <c>stackalloc</c>; the post-pass re-homes a global one into a pinned, program-lifetime store.</summary>
    private CExpr SpliceArray(CtArray a)
    {
        var elems = new List<CExpr>(a.Elems.Length);
        foreach (var e in a.Elems) { elems.Add(SpliceAt(e, a.Element)); }
        return new StackArray(a.Element, elems) { Type = a.Type };
    }

    /// <summary>Splice a comptime struct value back as a <see cref="StructInit"/> object initializer,
    /// emitting each field in DECLARED order (from the struct field table) with its declared type, so
    /// the backend renders <c>new T { f = …, … }</c>. A field the comptime value never set (an
    /// unsupplied member of a partial init) is omitted, taking C#'s zero default — exactly C's
    /// partial-init rule. Anonymous padding bit-fields have no member, so they are skipped.</summary>
    private CExpr SpliceStruct(CtStruct s)
    {
        if (s.Type.Unqualified is not CType.Named named || !StructFields.TryGetValue(named.Name, out var fields))
        {
            throw new IrUnsupportedException("comptime struct value cannot be spliced (unknown struct type)");
        }
        var isUnion = StructIsUnion.GetValueOrDefault(named.Name);
        var members = new List<FieldInit>();
        foreach (var f in fields)
        {
            if (f.Name.Length == 0) { continue; }                       // anonymous padding bit-field
            if (isUnion && f.Name != s.Active) { continue; }            // an overlaid union: the active variant only
            if (!s.Fields.TryGetValue(f.Name, out var fv)) { continue; } // unsupplied → C# zero default
            if (f.Type.Unqualified is CType.Array { Element: var element })
            {
                if (IsZero(fv)) { continue; }   // C#'s zero-init
                if (fv is not CtArray contents) { throw new UnspliceableComptime(); }
                var flat = PinnedElements(contents with { Element = element });
                members.Add(new FieldInit(f.Name, f.Type, new ArrayValue(flat.Element, flat.Elems ?? []) { Type = f.Type }));
                continue;
            }
            members.Add(new FieldInit(f.Name, f.Type, SpliceAt(fv, f.Type)));
        }
        return new StructInit(members) { Type = named };
    }

    /// <summary>A pointer to comptime data as a pointer into program-lifetime memory (task #100): E1 evaluates <c>&amp;arr</c> to
    /// the array and <c>&amp;.{ … }</c> to the struct themselves, so a place of pointer type holding one points at its static
    /// (<see cref="StaticOf"/>); a pointer INTO an array (<see cref="CtElemPtr"/>) is that array's, offset. Null for any
    /// other value (a null pointer, an integer address), spliced as usual.</summary>
    private CExpr? SplicePointerTo(ComptimeValue v, CType.Pointer pointerType) => v switch
    {
        CtArray a => PointerInto(a, 0, pointerType),
        CtElemPtr ep => PointerInto(ep.Backing, ep.Index, pointerType),
        CtStruct { Type.Unqualified: CType.Named named } s
            => new Unary(UnOp.AddrOf, new VarRef(StaticOf(s)) { Type = named, IsLValue = true }) { Type = pointerType },
        _ => null,
    };

    /// <summary>Splice a comptime slice back: a view of the array it points into, which is program-lifetime memory (std.enums'
    /// <c>[]const E</c>, std.fmt's <c>Placeholder.specifier_arg</c>).</summary>
    private CExpr SpliceSlice(CtSlice sl)
    {
        if (sl.Type.Unqualified is not CType.Slice { Element: var elem })
        {
            throw new IrUnsupportedException("comptime slice value cannot be spliced (not a slice type)");
        }
        var len = new LitInt(sl.Length.ToString(CultureInfo.InvariantCulture), sl.Length) { Type = CType.ULong };
        return new SliceNew(PointerInto(sl.Backing, sl.Offset, new CType.Pointer(elem.Unqualified)), len, elem, elem.IsConst) { Type = sl.Type };
    }

    /// <summary>A pointer to element <paramref name="index"/> of a comptime array. Every pointer into one array is based on
    /// the same storage, as in zig (GH #151): the string literal it came from, or the array's static.</summary>
    private CExpr PointerInto(CtArray backing, long index, CType.Pointer type)
    {
        CExpr start = backing switch
        {
            { IsLiteral: true } => LiteralOf(backing),
            { Elems.Length: 0 } => new PinnedArray(backing.Element.Unqualified, new List<CExpr>(), null) { Type = type },
            _ => new VarRef(StaticOf(backing)) { Type = type },
        };
        // The storage of a nested array is flat, so a row is as many elements on as it holds.
        var flat = backing.Element.Unqualified;
        while (flat is CType.Array { Count: { } count } nested)
        {
            index *= count;
            flat = nested.Element.Unqualified;
        }
        if (index == 0) { return start; }
        // An offset in the IR counts elements of the pointer's own pointee, which the back end scales (GH #469): the
        // start may point at rows, as the backing array does, or at something flatter.
        long stride = 1;
        for (var pointee = start.Type.Unqualified switch { CType.Pointer p => p.Pointee, CType.Array a => a.Element, _ => flat };
             pointee.Unqualified is CType.Array { Count: { } n } row; pointee = row.Element)
        {
            stride *= n;
        }
        if (stride != 0 && index % stride == 0) { return Offset(start, index / stride, type); }
        // Not a whole number of the pointer's rows: step over the flat elements, then take the result as the pointer.
        var cells = new CType.Pointer(flat);
        return new Cast(type, Offset(new Cast(cells, start) { Type = cells }, index, cells)) { Type = type };

        static CExpr Offset(CExpr from, long by, CType.Pointer result)
            => new Binary(BinOp.Add, from, new LitInt(by.ToString(CultureInfo.InvariantCulture), by) { Type = CType.Long }) { Type = result };
    }

    /// <summary>The string literal whose bytes (its NUL last) <paramref name="bytes"/> holds.</summary>
    internal static LitStr LiteralOf(CtArray bytes)
    {
        var sb = new System.Text.StringBuilder("\"");
        foreach (var b in bytes.Elems.Take(bytes.Elems.Length - 1))
        {
            sb.Append("\\x").Append((b is CtInt ci ? (int)(ci.Value & 0xFF) : 0).ToString("X2", CultureInfo.InvariantCulture));
        }
        sb.Append('"');
        var segments = new List<string> { sb.ToString() };
        DotCC.EmitHelpers.EncodeStringLiteral(segments, out var byteLen);
        return new LitStr(segments) { Type = new CType.Array(CType.Char, byteLen) };
    }

    /// <summary>The static of each comptime array and struct that spliced data points at, by the identity of the value, with
    /// the contents it was made from. A <c>comptime var</c>'s memory may have been written since, and then what points at it
    /// now gets a static of its own.</summary>
    private readonly Dictionary<ComptimeValue, (Symbol Sym, ComptimeValue Contents)> _staticOfValue = new(ReferenceEqualityComparer.Instance);

    /// <summary>The static holding a comptime array or struct: the global of the const it is the value of, or one made on
    /// first use (see <see cref="ConstStatics"/>). Its own pointers are spliced first, so their statics come before it.</summary>
    private Symbol StaticOf(ComptimeValue value)
    {
        if (_staticOfValue.TryGetValue(value, out var known) && SameContents(known.Contents, value))
        {
            known.Sym.AddressTaken = true;
            return known.Sym;
        }
        (CType type, CExpr init) = value switch
        {
            CtArray a => (new CType.Array(a.Element.Unqualified, a.Elems.Length), PinnedElements(a)),
            CtStruct s => (s.Type.Unqualified, SpliceStruct(s)),
            _ => throw new UnspliceableComptime(),
        };
        var name = $"comptime__anon{AnonStaticCount++}";
        var sym = new Symbol
        {
            Name = name, TargetName = name, Kind = SymKind.Var, Type = type, Storage = Storage.Static, IsGlobal = true, IsTuLocal = true,
            AddressTaken = true,
        };
        Globals.Add(new GlobalVar(sym, init));
        NoteReference(null, sym);
        ConstStatics.Add(sym);
        // Read back by the interpreter (a spliced value that is evaluated again), it is this same memory.
        ConstGlobalInits[sym] = init;
        _constGlobalValues[sym] = value;
        _staticOfValue[value] = (sym, CloneComptime(value));
        return sym;
    }

    /// <summary>A comptime array as the initializer of static storage; null when an element has no static form.</summary>
    internal PinnedArray? SplicePinnedArray(CtArray array)
    {
        try { return PinnedElements(array); }
        catch (UnspliceableComptime) { return null; }
    }

    /// <summary>A comptime array's elements as a pinned initializer, rows of a nested one laid out flat.</summary>
    private PinnedArray PinnedElements(CtArray array)
    {
        var elems = new List<CExpr>(array.Elems.Length);
        void Add(CtArray row)
        {
            foreach (var e in row.Elems)
            {
                if (e is CtArray inner && row.Element.Unqualified is CType.Array) { Add(inner); } else { elems.Add(SpliceAt(e, row.Element)); }
            }
        }
        Add(array);
        var element = new CType.Array(array.Element, array.Elems.Length).FlatElement.Unqualified;
        return new PinnedArray(element, elems, null) { Type = new CType.Pointer(element) };
    }

    /// <summary>Do two comptime values hold the same data? What they point at is compared by identity.</summary>
    private static bool SameContents(ComptimeValue a, ComptimeValue b) => ReferenceEquals(a, b) || (a, b) switch
    {
        (CtArray x, CtArray y) => x.Elems.Length == y.Elems.Length && x.Elems.Zip(y.Elems).All(p => SameContents(p.First, p.Second)),
        (CtStruct x, CtStruct y) => x.Active == y.Active && x.Fields.Count == y.Fields.Count
            && x.Fields.All(f => y.Fields.TryGetValue(f.Key, out var other) && SameContents(f.Value, other)),
        (CtSlice x, CtSlice y) => ReferenceEquals(x.Backing, y.Backing) && x.Offset == y.Offset && x.Length == y.Length,
        (CtElemPtr x, CtElemPtr y) => ReferenceEquals(x.Backing, y.Backing) && x.Index == y.Index,
        (CtArray or CtStruct or CtSlice or CtElemPtr, _) => false,
        _ => a.Equals(b),
    };

    /// <summary>True for a comptime value that is all zeros (an integer 0, a false, an array or struct of them).</summary>
    private static bool IsZero(ComptimeValue v) => v switch
    {
        CtInt i => i.Value == 0,
        CtBool b => !b.Value,
        CtFloat f => f.Value == 0,
        CtArray a => a.Elems.All(IsZero),
        CtStruct s => s.Fields.Values.All(IsZero),
        CtNull => true,
        _ => false,
    };

    /// <summary>The elements a comptime slice views (its window of the backing array), or null for any other value. An array
    /// is not taken: a string literal's counts its NUL, which the slice a zig string coerces to does not.</summary>
    private static IReadOnlyList<ComptimeValue>? ComptimeSequence(ComptimeValue? v) => v switch
    {
        CtSlice s when s.Offset >= 0 && s.Offset + s.Length <= s.Backing.Elems.Length
            => (IReadOnlyList<ComptimeValue>)new System.ArraySegment<ComptimeValue>(s.Backing.Elems, (int)s.Offset, (int)s.Length),
        _ => null,
    };

    /// <summary>A string literal as the comptime byte array it denotes (its NUL included, as its C type counts it).</summary>
    private static CtArray StringBytes(LitStr ls)
    {
        var bytes = DotCC.EmitHelpers.StringByteValues(ls.Segments);
        var count = ls.Type.Unqualified is CType.Array { Count: { } n } && n > bytes.Count ? n : bytes.Count + 1;
        var elems = new ComptimeValue[count];
        for (var k = 0; k < count; k++) { elems[k] = new CtInt(k < bytes.Count ? bytes[k] : 0, CType.UChar); }
        return new CtArray(elems, CType.UChar, new CType.Array(CType.UChar, count)) { IsLiteral = true };
    }

    /// <summary>The zero comptime value of a type — for an <c>undefined</c> / default-initialized
    /// comptime local. A scalar zeroes; a struct zero-fills every (named) field recursively. Returns
    /// null when the type has no comptime zero (a pointer, an array — not yet, an aggregate with an
    /// unmodelled field), so the position is "not a compile-time constant".</summary>
    private ComptimeValue? ZeroValue(CType t)
    {
        var u = t.Unqualified;
        if (u is CType.Prim p)
        {
            if (p.Name == "_Bool") { return new CtBool(false); }
            return p.Integer ? new CtInt(System.Int128.Zero, t) : new CtFloat(0.0, t);
        }
        // `{}`, the void value (a `context: anytype` passed `{}` to std.mem.sortUnstable).
        if (u is CType.VoidType) { return CtVoid.Value; }
        // The runtime `std.mem.Alignment` carrier: its byte units, zero as a default-constructed C# value is (task #108).
        if (u is CType.Named { Name: RuntimeTypeNames.Alignment }) { return new CtInt(System.Int128.Zero, t); }
        // A bare enum literal (task #113): its value is its type's name.
        if (u is CType.EnumLiteral enumLiteral) { return new CtEnumLiteral(enumLiteral.Name); }
        // An enum tag zeroes to its first value; an optional / pointer to null; a slice to the empty one.
        if (u is CType.Enum) { return new CtInt(System.Int128.Zero, t); }
        if (u is CType.Optional or CType.Pointer) { return new CtNull(t); }
        // The runtime's one is a success (its code is 0), whose payload is zero.
        if (u is CType.ErrorUnion { Payload: var success }) { return ZeroValue(success); }
        if (u is CType.Slice { Element: var se })
        {
            return new CtSlice(new CtArray(System.Array.Empty<ComptimeValue>(), se, new CType.Array(se, 0)), 0, 0, t);
        }
        if (u is CType.Named named && StructFields.TryGetValue(named.Name, out var fields))
        {
            var map = new Dictionary<string, ComptimeValue>(System.StringComparer.Ordinal);
            foreach (var f in fields)
            {
                if (f.Name.Length == 0) { continue; }   // anonymous padding bit-field — no member
                if (ZeroValue(f.Type) is not { } fv) { return null; }   // a field we can't zero yet
                map[f.Name] = fv;
            }
            return new CtStruct(map, named);
        }
        // The zig front end's `void` as data (`[N]void`, std.StaticStringMap(void)'s values, task #114): the runtime's
        // empty `Unit`, which no struct registry holds, is the void value.
        if (u is CType.Named { Name: RuntimeTypeNames.Unit }) { return CtVoid.Value; }
        // A tuple (std.meta.stringToEnum's `var kvs_array: [n]struct { []const u8, T } = undefined;`, task #116): a struct keyed
        // by position, the shape a tuple literal evaluates to.
        if (u is CType.Tuple tuple)
        {
            var positional = new Dictionary<string, ComptimeValue>(tuple.Elements.Count);
            for (var k = 0; k < tuple.Elements.Count; k++)
            {
                if (ZeroValue(tuple.Elements[k]) is not { } elementZero) { return null; }
                positional[k.ToString(CultureInfo.InvariantCulture)] = elementZero;
            }
            return new CtStruct(positional, t);
        }
        if (u is CType.Array arr && arr.Slots is int ac)
        {
            if (ac < 0 || ac > ComptimeArrayCap) { return null; }
            var elems = new ComptimeValue[ac];
            for (int k = 0; k < ac; k++)
            {
                // A fresh zero per element — array elements are independent (a struct element must
                // not share one mutable CtStruct reference across slots).
                if (ZeroValue(arr.Element) is not { } ev) { return null; }
                elems[k] = ev;
            }
            // The slot after the elements. A sentinel of `null` is the zero value that is there already.
            if (arr.Sentinel?.Value is { } last)
            {
                var place = arr.Element.Unqualified is CType.Optional { Inner: var payload } ? payload : arr.Element;
                elems[ac - 1] = ConvertTo(new CtInt(last, place), place);
            }
            else if (arr.Sentinel?.Fraction is { } fraction) { elems[ac - 1] = ConvertTo(new CtFloat(fraction, arr.Element), arr.Element); }
            return new CtArray(elems, arr.Element, arr);
        }
        return null;
    }

    /// <summary>The value of a <see cref="Symbol.IsConstexpr"/> variable, as a literal of its type.</summary>
    internal static CExpr ConstexprValue(Symbol sym)
    {
        CtInt At(CType type) => new(type.Unqualified is CType.Prim { Signed: false } ? (ulong)sym.ConstValue : sym.ConstValue, type);
        return sym.Type.Unqualified switch
        {
            CType.Enum en => new Cast(en, SpliceInt(At(en.Underlying))) { Type = en },
            var t when t == CType.Bool => new LitBool(sym.ConstValue != 0) { Type = CType.Bool },
            var t => SpliceInt(At(t)),
        };
    }

    private static CExpr SpliceInt(CtInt i)
    {
        // A non-negative magnitude splices straight to a LitInt; the fast-path Value is set when it
        // fits long, else left null so the literal rides the 128-bit decimal-Digits path (Milestone ß).
        if (i.Value >= System.Int128.Zero)
        {
            long? fast = i.Value <= (System.Int128)long.MaxValue ? (long)i.Value : null;
            // A narrow UNSIGNED value (`u16` from std.atomic.cacheLineForCpu): C#'s only unsigned literal is a
            // `uint`, which does not narrow implicitly, so it is an int literal cast to the type.
            if (i.Type.Unqualified is CType.Prim { Integer: true, Signed: false, Bytes: < 4 } && fast is { } small)
            {
                var intLit = new LitInt(i.Value.ToString(CultureInfo.InvariantCulture), small) { Type = CType.Int };
                return new Cast(i.Type, intLit) { Type = i.Type, InRange = true, UndoesPromotion = true };
            }
            return new LitInt(i.Value.ToString(CultureInfo.InvariantCulture), fast) { Type = i.Type };
        }
        // Int128.MinValue has no in-range positive magnitude — splice it as a signed-decimal literal.
        if (i.Value == System.Int128.MinValue)
        {
            return new LitInt(i.Value.ToString(CultureInfo.InvariantCulture), null) { Type = i.Type };
        }
        // A negative value splices as -(magnitude), matching how literals are otherwise carried.
        var mag = -i.Value;
        long? fastMag = mag <= (System.Int128)long.MaxValue ? (long)mag : null;
        CExpr lit = new LitInt(mag.ToString(CultureInfo.InvariantCulture), fastMag) { Type = i.Type };
        return new Unary(UnOp.Neg, lit) { Type = i.Type };
    }

    private static string FormatComptimeFloat(double d)
    {
        var s = d.ToString("R", CultureInfo.InvariantCulture);
        // Keep a decimal point / exponent so the backend renders a FLOATING literal, not an integer.
        return s.IndexOfAny(['.', 'e', 'E', 'n', 'N', 'i', 'I']) >= 0 ? s : s + ".0";
    }

    /// <summary>The interpreter core: a tree-walk of the lowered, typed
    /// <see cref="CExpr"/>. Returns the <see cref="ComptimeValue"/>, or null when the
    /// expression is not a foldable compile-time value (a variable, a call, a pointer,
    /// an un-foldable cast, division by zero …). Pure and side-effect-free.</summary>
    private ComptimeValue? EvalComptime(CExpr e)
    {
        StepComptime();
        if (_ran.Count > 0 && _ran.TryGetValue(e, out var ran)) { return MayRead(null, ran) ? CloneComptime(ran, e.Type) : null; }
        switch (e)
        {
            case LitInt i:
                // `Value` is the fast path (fits long); past long the magnitude lives in
                // the decimal `Digits` (a u128-range / i128 literal) — parse it into 128 bits.
                // An unsigned 64-bit literal may carry its bit pattern (`0xFFFF_FFFF_FFFF_FFFF` is -1 as a long): its value
                // is the unsigned reading.
                if (i.Value is { } lv)
                {
                    return new CtInt(lv < 0 && i.Type.Unqualified is CType.Prim { Integer: true, Signed: false, Bytes: 8 }
                        ? (System.Int128)unchecked((ulong)lv) : lv, i.Type);
                }
                return System.Int128.TryParse(i.Digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var big)
                    ? new CtInt(big, i.Type)
                    : null;

            case LitBool lb:
                return new CtBool(lb.Value);

            case LitFloat lf:
            {
                var digits = lf.Text.TrimEnd('f', 'F');
                // An `f32` is the one nearest to its spelling, which the nearest `double` need not round to.
                if (lf.Type.Unqualified == CType.Float)
                {
                    return float.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var single) ? new CtFloat(single, lf.Type) : null;
                }
                return double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? new CtFloat(d, lf.Type) : null;
            }

            case EnumConstRef ec:
                return new CtInt(ec.Sym.ConstValue, ec.Type.Unqualified is CType.Prim or CType.Enum ? ec.Type : CType.Int);

            case SizeOfExpr s:
                return SizeOfConst(s.Of) is { } sz ? new CtInt(sz, CType.SizeT) : null;

            case OffsetOf o:
                return StructCanonical(o.StructType) is { } sn && OffsetOfConstPath(sn, o.Path) is { } off
                    ? new CtInt(off, CType.SizeT)
                    : null;

            case Paren p:
                return EvalComptime(p.Inner);

            case ComptimeFold cf:
                // A `comptime EXPR` value. If the post-pass already resolved it, read the spliced
                // literal; otherwise evaluate the inner inline (an array-size or other type position
                // needs the value DURING lowering, before the post-pass runs).
                // A LIVE reference to a comptime aggregate variable (E3) reads the current value instead, but for a constant
                // made from one, which keeps the value the variable had there.
                return AtComptime(cf.Live && _constantInits is null ? cf.Inner : cf.Resolved ?? cf.Inner);

            case Cast c:
                return EvalCast(c);

            case CondExpr q:
            {
                var arm = EvalComptime(q.Cond) is { } cnd ? EvalComptime(Truthy(cnd) ? q.Then : q.Else) : null;
                return arm is not null && q.UsualConversions ? Converted(arm, q.Type) : arm;
            }

            // A value switch (`switch (cpu.arch) { .x86_64, .aarch64 => 128, … }` in std.atomic.cacheLineForCpu).
            case SwitchExpr se:
            {
                if (EvalComptime(se.Subject) is not CtInt subject) { return null; }
                CExpr? chosen = null;
                CExpr? fallback = null;
                foreach (var arm in se.Arms)
                {
                    if (arm.Labels is null) { fallback ??= arm.Value; continue; }
                    if (arm.Labels.Any(l => LabelMatches(l, subject.Value))) { chosen = arm.Value; break; }
                }
                return (chosen ?? fallback) is { } value ? EvalComptime(value) : null;
            }

            // A pointer that is a number, and the distance of two such.
            case Unary or Member or Index or Binary when PointerNumber(e) is { } number:
                return new CtInt(number, CType.SizeT);
            case Binary { Op: BinOp.Sub } apart when PointerNumber(apart.Left) is { } to && PointerNumber(apart.Right) is { } from
                && StepOf(apart.Left.Type) is { } step:
                return new CtInt((to - from) / step, CType.Long);

            // A pointer to a comptime AGGREGATE is the aggregate itself (the comptime-engine segment E1): a
            // CtStruct / CtArray is a mutable reference, so `&a` handed to a `self: *@This()` method and a
            // store through it (`self.n += v`) mutate the caller's value in place, by-reference for free. A
            // pointer to a SCALAR is still not a comptime value: the firewall holds for everything that
            // would need a pointer variant.
            // `&t[i]` / `&s.Ptr[i]`: a pointer to one element (a `for (&t, 0..) |*e, i|` capture), which the body
            // then stores through (`e.* = v`).
            case Unary { Op: UnOp.AddrOf, Operand: Index elemIx } pElem when ElementSlot(elemIx) is ({ } elemBacking, var elemAt):
                return new CtElemPtr(elemBacking, elemAt, pElem.Type);
            case Unary { Op: UnOp.AddrOf or UnOp.Deref } pu:
            {
                var pointee = EvalComptime(pu.Operand);
                if (pu.Op == UnOp.Deref && pointee is CtElemPtr derefPtr)
                {
                    return derefPtr.Index >= 0 && derefPtr.Index < derefPtr.Backing.Elems.Length
                        ? derefPtr.Backing.Elems[derefPtr.Index]
                        : null;
                }
                return pointee is CtStruct or CtArray ? pointee : EvalUnary(pu);
            }
            // `i++` / `--i` (a lowered `for` loop's step): the compound assignment by one, yielding the old
            // value (post) or the new one (pre).
            case Unary { Op: UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec } step:
            {
                var before = EvalComptime(step.Operand);
                var one = new LitInt("1", 1) { Type = CType.Int };
                var op = step.Op is UnOp.PreInc or UnOp.PostInc ? BinOp.Add : BinOp.Sub;
                var after = EvalComptimeAssign(new Assign(op, step.Operand, one) { Type = step.Operand.Type });
                return step.Op is UnOp.PostInc or UnOp.PostDec ? before : after;
            }
            case Unary u:
                return EvalUnary(u);

            // `s.Ptr + i` / `p - i`: an element pointer moves within its array.
            case Binary { Op: BinOp.Add or BinOp.Sub, Left.Type: var plt } pb when plt?.Unqualified is CType.Pointer or CType.Array:
            {
                // An array operand (a string literal, `"abc" + 1`) decays to a pointer to its first element.
                var leftPtr = EvalComptime(pb.Left) switch
                {
                    CtElemPtr ep => ep,
                    CtArray arr => new CtElemPtr(arr, 0, new CType.Pointer(arr.Element)),
                    _ => null,
                };
                if (leftPtr is not { } lp || EvalComptime(pb.Right) is not CtInt ptrStep) { return null; }
                var moved = pb.Op == BinOp.Add ? lp.Index + (long)ptrStep.Value : lp.Index - (long)ptrStep.Value;
                return new CtElemPtr(lp.Backing, moved, lp.Type);
            }

            case Binary b:
                return EvalBinary(b);

            // Inside a comptime call frame: read a local/param, mutate one, or recurse into a call.
            // Outside a frame (`_comptimeFrame` null — plain const folding) a variable read is not a
            // compile-time constant, so these fall through to null.
            case VarRef v:
                // A `void` variable holds the one value there is, so it needs no binding (zig's `|x|` over a void
                // variant declares none).
                if (v.Type.Unqualified is CType.VoidType) { return CtVoid.Value; }
                // A C23 `constexpr` object IS its value in any constant expression —
                // this single substitution lights up every ICE position at once
                // (array bounds, case labels, _Static_assert, bit-field widths,
                // _Generic). Checked before the frame: a constexpr is never a
                // frame-bound param, and a comptime call body may legitimately
                // read one.
                if (v.Sym.IsConstexpr)
                {
                    var ct = v.Sym.Type.Unqualified;
                    return new CtInt(v.Sym.ConstValue, ct is CType.Prim or CType.Enum ? ct : CType.Int);
                }
                if (_comptimeFrame is { } fr && fr.TryGetValue(v.Sym, out var bound)) { return bound; }
                if (_constantInits is null && ComptimeGlobals.TryGetValue(v.Sym, out var global)) { return MayRead(v.Sym, global) ? global : null; }
                if (ConstGlobalInits.TryGetValue(v.Sym, out var constInit)) { return EvalConstGlobal(v.Sym, constInit); }
                return _constantInits?.Invoke(v.Sym) is not { } constantInit ? null
                    : EvalComptime(constantInit) is var constant && constant is CtArray flatRows ? Shaped(flatRows, v.Sym.Type) : constant;

            case Assign a:
                return EvalComptimeAssign(a);

            // What the header of a loop does after each turn, when that is more than one thing.
            case CommaSeq steps when _comptimeFrame is not null:
                foreach (var each in steps.Items) { RunComptime(each); }
                return CtVoid.Value;

            case Call c:
                return EvalComptimeCall(c);

            // --- comptime aggregates (Milestone T) -----------------------------
            // A struct value: build from a struct initializer, read a field by value, or zero-fill an
            // `undefined`/default. (`c.field = v` is the write side — see EvalComptimeAssign.)
            case StructInit si:
                return EvalComptimeStructInit(si);

            // `s.f`, and `p->f` through a pointer to a comptime struct (E1: the pointer is the struct).
            case Member { Base.Type: var sbt, Field: "Ptr" or "Len" } sm when sbt?.Unqualified is CType.Slice:
            {
                if (EvalComptime(sm.Base) is not CtSlice slv) { return null; }
                return sm.Field == "Len"
                    ? new CtInt(slv.Length, CType.ULong)
                    : new CtElemPtr(slv.Backing, slv.Offset, sm.Type);
            }

            case Member { Base.Type: var ebt, Field: "IsErr" or "Value" or "Code" } em when ebt?.Unqualified is CType.ErrorUnion:
            {
                if (EvalComptime(em.Base) is not { } eu) { return null; }
                return em.Field switch
                {
                    "IsErr" => new CtBool(eu is CtError),
                    "Code" => eu is CtError err ? new CtInt(err.Code, CType.ErrorSet) : new CtInt(0, CType.ErrorSet),
                    _ => eu is CtError ? throw new ComptimeAbort("comptime: `.Value` of an error") : eu,
                };
            }

            // An OPTIONAL's `.HasValue` / `.Value` (a lowered `orelse` / `if (opt) |x|`): a present optional
            // is its payload, an absent one a CtNull (E3).
            case Member { Base.Type: var obt, Field: "HasValue" or "Value" } om when obt?.Unqualified is CType.Optional:
            {
                if (EvalComptime(om.Base) is not { } ov) { return null; }
                if (om.Field == "HasValue") { return new CtBool(ov is not CtNull); }
                return ov is CtNull ? throw new ComptimeAbort("comptime: `.Value` of a null optional") : ov;
            }
            case Member mem:
            {
                return EvalComptime(mem.Base) is CtStruct ms && ms.Fields.TryGetValue(mem.Field, out var mv)
                    ? mv : null;
            }

            // An array literal value (`.{…}` / `[N]T{…}` in a comptime body, or a return of one), or the contents one gives
            // a struct literal's array field.
            case StackArray sa:
                return EvalComptimeElements(sa.Elems, sa.Element, sa.Type);
            case ArrayValue av:
                return EvalComptimeElements(av.Elems, av.Element, av.Type);

            // An array element read `t[i]` — the base is a comptime array, the index a comptime int.
            case Index ix:
            {
                if (ElementSlot(ix) is not ({ } arr, var n)) { return null; }
                return n >= 0 && n < arr.Elems.Length ? arr.Elems[n] : null;   // OOB → not foldable
            }

            // A string literal is its byte array; a slice is a window onto an array (std.fmt's format strings).
            case LitStr ls:
                return StringBytes(ls);

            // `ZigMem.CopyForwards(dst, src)` / `CopyBackwards`: an array copy (`const final = result;`, `@memcpy`,
            // `dst[a..b].* = src`) between comptime arrays, element by element. Anything else is not a comptime value.
            case ZigMemCall { Method: "CopyForwards" or "CopyBackwards", Args: [var copyDst, var copySrc] }:
            {
                if (ComptimeArrayWindow(EvalComptime(copyDst)) is not var (dstElems, dstOffset, _)
                    || EvalComptime(copySrc) is not CtSlice srcSlice)
                {
                    return null;
                }
                var copyCount = srcSlice.Length;
                if (dstOffset + copyCount > dstElems.Length) { return null; }
                var copied = new ComptimeValue[copyCount];
                for (long k = 0; k < copyCount; k++) { copied[k] = CloneComptime(srcSlice.Backing.Elems[srcSlice.Offset + k], srcSlice.Backing.Element); }
                for (long k = 0; k < copyCount; k++) { dstElems[dstOffset + k] = copied[k]; }
                return CtVoid.Value;
            }

            // The curated `std.mem.eql` (std.Io.Writer.printValue's `const is_any = comptime std.mem.eql(u8, fmt, ANY);`,
            // task #121): equal lengths and equal elements.
            case ZigMemCall { Method: "Eql", Args: [var eqlLeft, var eqlRight] }:
            {
                if (ComptimeSequence(EvalComptime(eqlLeft)) is not { } xs || ComptimeSequence(EvalComptime(eqlRight)) is not { } ys)
                {
                    return null;
                }
                if (xs.Count != ys.Count) { return new CtBool(false); }
                for (var k = 0; k < xs.Count; k++)
                {
                    if (xs[k] is not CtInt xi || ys[k] is not CtInt yi) { return null; }
                    if (xi.Value != yi.Value) { return new CtBool(false); }
                }
                return new CtBool(true);
            }

            // A tuple literal (`.{ .{ "one", 1 }, .{ "two", 2 } }`, task #100): a struct keyed by position, the shape an
            // overflow builtin's result and the splice already use.
            case TupleNew tupleNew:
            {
                var fields = new Dictionary<string, ComptimeValue>(tupleNew.Elements.Count);
                for (var k = 0; k < tupleNew.Elements.Count; k++)
                {
                    if (EvalComptime(tupleNew.Elements[k]) is not { } element) { return null; }
                    fields[k.ToString(CultureInfo.InvariantCulture)] = element;
                }
                return new CtStruct(fields, tupleNew.TupleType);
            }

            // `r[1]` of a comptime tuple (an overflow builtin's result).
            case TupleIndex ti:
                return EvalComptime(ti.Tuple) is CtStruct tupleValue
                       && tupleValue.Fields.TryGetValue(ti.Index.ToString(CultureInfo.InvariantCulture), out var tupleElem)
                    ? tupleElem : null;

            case SliceNew sliceNew:
            {
                var (backing, at) = EvalComptime(sliceNew.Ptr) switch
                {
                    CtArray a => (a, 0L),
                    CtElemPtr ep => (ep.Backing, ep.Index),
                    _ => ((CtArray?)null, 0L),
                };
                if (backing is null || EvalComptime(sliceNew.Len) is not CtInt sliceLen) { return null; }
                return new CtSlice(backing, at, (long)sliceLen.Value, sliceNew.Type);
            }

            // A pinned static array with its elements (a comptime block's result spliced back, std.enums.valuesFromFields):
            // the comptime array it was spliced from.
            case PinnedArray { Elems: { } pinnedElems } pinned:
            {
                var values = new ComptimeValue[pinnedElems.Count];
                for (var k = 0; k < values.Length; k++)
                {
                    if (EvalComptime(pinnedElems[k]) is not { } pv) { return null; }
                    values[k] = StoreAs(pv, pinned.Element);
                }
                return new CtArray(values, pinned.Element, new CType.Array(pinned.Element, values.Length));
            }

            // A `[N]T` by-value return (Increment A's node) is transparent at comptime — the heap
            // copy is a runtime concern; the comptime VALUE is just the source array.
            case ArrayByValReturn abr:
                return EvalComptime(abr.Source);

            case DefaultLit dl:
                // A pointer's default is null (a labeled block's `T* __blkN = default;` result temp, before its break).
                return dl.Type.Unqualified is CType.Optional or CType.Pointer ? new CtNull(dl.Type) : ZeroValue(dl.Type);

            case NullPtr np:
                return new CtNull(np.Type);

            // Error unions (std.math.ceilPowerOfTwo … `catch unreachable` in std.simd): a success is its payload, a
            // failure a CtError; `try` passes the error out of the call, `catch` takes the fallback on one.
            case ErrUnionOk euOk:
                return euOk.Payload is { } okPayload ? EvalComptime(okPayload) : CtVoid.Value;
            case ErrUnionErr euErr:
                return EvalComptime(euErr.Code) is CtInt code ? new CtError(code.Value) : null;
            case ZigTry zt:
            {
                var tried = EvalComptime(zt.Inner);
                if (tried is CtError) { throw new ComptimeReturn { Value = tried }; }
                return tried;
            }
            case ZigCatch zc:
                return EvalComptime(zc.Union) is { } caught ? caught is CtError ? EvalComptime(zc.Fallback) : caught : null;

            // `a orelse b`: the payload, or the fallback when `a` is null (E3).
            case NullCoalesce nc:
                return EvalComptime(nc.Left) is { } left ? left is CtNull ? EvalComptime(nc.Right) : left : null;

            default:
                ComptimeMiss ??= "a " + e.GetType().Name + " expression";
                return null;
        }
    }

    /// <summary>The comptime array of <paramref name="type"/> whose flat elements are <paramref name="elems"/>; null when one
    /// does not evaluate.</summary>
    private ComptimeValue? EvalComptimeElements(IReadOnlyList<CExpr> elems, CType element, CType type)
    {
        var values = new ComptimeValue[elems.Count];
        for (var k = 0; k < values.Length; k++)
        {
            if (EvalComptime(elems[k]) is not { } value) { return null; }
            values[k] = StoreAs(value, element);
        }
        return Shaped(new CtArray(values, element, type), type);
    }

    /// <summary>Evaluate a struct initializer at comptime: start from a fully zero-filled struct (so
    /// an unsupplied field reads as zero — C's partial-init rule), then overlay each supplied member
    /// (retyped to its field type). Null if the struct type or a member value is not foldable.</summary>
    private ComptimeValue? EvalComptimeStructInit(StructInit si)
    {
        if (si.Type.Unqualified is not CType.Named named || ZeroValue(named) is not CtStruct st) { return null; }
        foreach (var fi in si.Members)
        {
            if (EvalComptime(fi.Value) is not { } v) { return null; }
            st.Fields[fi.Name] = StoreAs(v, fi.FieldType);
            st.Active = fi.Name;   // meaningful for a union payload: the variant written
        }
        return st;
    }

    /// <summary>A comptime <c>memcpy(dst, src, bytes)</c> between two comptime arrays (or element pointers into
    /// them): the elements are copied, each a deep copy, and the destination is returned as the call's value. Null
    /// when either end is not a comptime array or the byte count does not divide into whole elements, so the
    /// statement aborts the evaluation rather than being skipped.</summary>
    private ComptimeValue? EvalComptimeMemcpy(CExpr dstArg, CExpr srcArg, CExpr bytesArg)
    {
        if (EvalComptime(bytesArg) is not CtInt { Value: var bytes } || bytes < 0) { return null; }
        if (ComptimeArrayWindow(EvalComptime(dstArg)) is not var (dst, dstOffset, element)
            || ComptimeArrayWindow(EvalComptime(srcArg)) is not var (src, srcOffset, srcElement))
        {
            return null;
        }
        if (SizeOfConst(element) is not { } size || size <= 0 || bytes % size != 0) { return null; }
        var count = (long)(bytes / size);
        if (dstOffset + count > dst.Length || srcOffset + count > src.Length) { return null; }
        var copied = new ComptimeValue[count];
        for (long k = 0; k < count; k++) { copied[k] = CloneComptime(src[srcOffset + k], srcElement); }
        for (long k = 0; k < count; k++) { dst[dstOffset + k] = copied[k]; }
        return EvalComptime(dstArg);
    }

    /// <summary>The element storage an array-valued comptime operand denotes, with the starting index and the
    /// element type: a whole array, an element pointer, or a slice. Null for anything else.</summary>
    private static (ComptimeValue[] Elems, long Offset, CType Element)? ComptimeArrayWindow(ComptimeValue? v) => v switch
    {
        CtArray a => (a.Elems, 0, a.Element),
        CtElemPtr p => (p.Backing.Elems, p.Index, p.Backing.Element),
        CtSlice sl => (sl.Backing.Elems, sl.Offset, sl.Backing.Element),
        _ => null,
    };

    /// <summary>Fold a cast at comptime: the conversion every store makes (<see cref="ConvertTo"/>). A pointer goes to a pointer
    /// that reads what it does (<see cref="ReadsTheSame"/>); any other cast of one would read the bytes, which a value here has
    /// none of. A number out of something that is none (an array's address) is not a compile-time value.</summary>
    private ComptimeValue? EvalCast(Cast c)
    {
        if (EvalComptime(c.Operand) is not { } v) { return null; }
        var target = c.Target.Unqualified;
        if (v is CtNull)
        {
            // An optional that is there and holds a null (`@as(?E!?T, …)`): there is one null here, which would say it is not.
            if (target is CType.Optional { Inner: var held } && held.Unqualified.Equals(c.Operand.Type.Unqualified)) { return null; }
            return target is CType.Optional or CType.Pointer ? new CtNull(c.Target) : null;
        }
        if (target is CType.Pointer { Pointee: var pointee } && !ReadsTheSame(v, pointee)) { return null; }
        return v is CtInt or CtFloat or CtBool || target is not CType.Prim ? Converted(v, c.Target) : null;
    }

    /// <summary>The number that the pointer <paramref name="e"/> is, where it comes from one and not from an object: a constant made
    /// a pointer (<c>(T *)0</c>), or what is reached from such a one without reading anything (C11 6.6p9), as the hand-written
    /// <c>offsetof</c> does, <c>(size_t)&amp;((T *)0)-&gt;m</c> (GH #682). An array is the address of its first element. Null for
    /// any other expression.</summary>
    private System.Int128? PointerNumber(CExpr e)
    {
        switch (e)
        {
            case Paren p:
                return PointerNumber(p.Inner);
            case NullPtr:
                return 0;
            case Cast { Target.Unqualified: CType.Pointer } c:
                return c.Operand.Type is not { IsInteger: true } ? PointerNumber(c.Operand) : EvalComptime(c.Operand) is CtInt made ? made.Value : null;
            case Unary { Op: UnOp.AddrOf } u:
                return PlaceNumber(u.Operand);
            case Binary { Op: BinOp.Add or BinOp.Sub, Type.Unqualified: CType.Pointer } b:
            {
                var (pointer, count) = b.Left.Type is { IsInteger: true } ? (b.Right, b.Left) : (b.Left, b.Right);
                return PointerNumber(pointer) is { } from && StepOf(pointer.Type) is { } step && EvalComptime(count) is CtInt n
                    ? b.Op == BinOp.Add ? from + n.Value * step : from - n.Value * step
                    : null;
            }
            default:
                return e.Type?.Unqualified is CType.Array ? PlaceNumber(e) : null;
        }
    }

    /// <summary>The address of the object <paramref name="place"/> names where it is a number (see <see cref="PointerNumber"/>).</summary>
    private System.Int128? PlaceNumber(CExpr place) => place switch
    {
        Paren p => PlaceNumber(p.Inner),
        Unary { Op: UnOp.Deref } u => PointerNumber(u.Operand),
        Index ix => PointerNumber(ix.Base) is { } from && SizeOfConst(ix.Type) is { } step && EvalComptime(ix.Idx) is CtInt n
            ? from + n.Value * step : null,
        Member m => (m.Arrow ? PointerNumber(m.Base) : PlaceNumber(m.Base)) is { } from
            && MemberOwner(m) is { } owner && OffsetOfConst(owner.Name, m.Field) is { } offset ? from + offset : null,
        _ => null,
    };

    /// <summary>The bytes one step of a pointer or array of type <paramref name="type"/> takes: GNU C has a pointer to <c>void</c> or
    /// to a function step by one. Null where the size is unknown or none.</summary>
    private long? StepOf(CType type)
    {
        var pointee = type.Unqualified switch { CType.Pointer p => p.Pointee, CType.Array a => a.Element, _ => null };
        return pointee?.Unqualified is null or CType.VoidType or CType.Func ? 1 : SizeOfConst(pointee) is > 0 and var size ? size : null;
    }

    /// <summary>Whether a pointer to <paramref name="pointee"/> reads from <paramref name="pointer"/> the values that are there: an
    /// element of an array, several of them, or a whole aggregate. Behind an opaque pointer they stay what they are.</summary>
    private static bool ReadsTheSame(ComptimeValue pointer, CType pointee)
    {
        if (pointee.Unqualified is CType.VoidType) { return true; }
        return pointer switch
        {
            CtElemPtr { Backing.Element: var element } => IsOrHolds(pointee, element),
            CtArray { Element: var element } => IsOrHolds(pointee, element),
            CtSlice { Backing.Element: var element } => IsOrHolds(pointee, element),
            CtStruct { Type: var type } => pointee.Unqualified.Equals(type.Unqualified),
            _ => true,
        };

        static bool IsOrHolds(CType type, CType element) => type.Unqualified.Equals(element.Unqualified)
            || type.Unqualified is CType.Array { Element: var inner } && IsOrHolds(inner, element);
    }

    private ComptimeValue? EvalUnary(Unary u)
    {
        if (EvalComptime(u.Operand) is not { } v) { return null; }
        // The operand takes the operator's type first, C's integer promotions (`~(unsigned char)0` is -1), and the result
        // wraps to it (`-1u` is 2^32 - 1 and `~@as(u64, 0)` is 2^64 - 1, not the 128-bit -1).
        if (u.Op is UnOp.Plus or UnOp.Neg or UnOp.BitNot) { v = Converted(v, u.Type); }
        return u.Op switch
        {
            UnOp.Plus => v,
            UnOp.Neg => v switch
            {
                CtInt i => Converted(new CtInt(unchecked(-i.Value), i.Type), u.Type),
                CtFloat f => new CtFloat(-f.Value, f.Type),
                _ => null,
            },
            UnOp.BitNot => v is CtInt i ? Converted(new CtInt(~i.Value, i.Type), u.Type) : null,
            UnOp.LogNot => new CtBool(!Truthy(v)),
            _ => null,   // ++/--/&/* are not compile-time values
        };
    }

    private ComptimeValue? EvalBinary(Binary b)
    {
        // Logical operators short-circuit and yield a bool.
        if (b.Op is BinOp.LogAnd or BinOp.LogOr)
        {
            if (EvalComptime(b.Left) is not { } lo) { return null; }
            var lb = Truthy(lo);
            if (b.Op == BinOp.LogAnd && !lb) { return new CtBool(false); }
            if (b.Op == BinOp.LogOr && lb) { return new CtBool(true); }
            return EvalComptime(b.Right) is { } ro ? new CtBool(Truthy(ro)) : null;
        }

        if (EvalComptime(b.Left) is not { } l || EvalComptime(b.Right) is not { } r) { return null; }
        if (b.UsualConversions && b.Left.Type.IsArithmetic && b.Right.Type.IsArithmetic)
        {
            var common = CType.UsualArithmetic(b.Left.Type, b.Right.Type);
            (l, r) = (Converted(l, common), Converted(r, common));
        }
        // A shift by a count outside the width C# computes in is masked there.
        if (b.Op is BinOp.Shl or BinOp.Shr && r is CtInt { Value: var count }
            && b.Type?.Unqualified is CType.Prim { Integer: true, IsComptimeInt: false } shifted
            && (count < 0 || count >= shifted.Computed.Bits))
        {
            _wrapped = true;
        }
        var combined = CombineBin(b.Op, l, r);
        // Arithmetic wraps at the width the expression is typed (task #171): zig's `a +% 2` over a `u32` is a `Binary` typed
        // `uint` (no cast below 4 bytes' promotion), whose exact 128-bit sum had folded 0xFFFFFFFF +% 2 to 2^32 + 1, not 1.
        // That is C's unsigned modulo and C#'s unchecked overflow too. A comptime_int stays exact. An `f32` is computed in
        // `double`, whose result rounds to what `f32` arithmetic gives.
        return combined switch
        {
            CtInt { Value: var exact } sum when b.Type?.Unqualified is CType.Prim { Integer: true, IsComptimeInt: false } wrapAt => Converted(sum, wrapAt),
            CtFloat when b.Type?.Unqualified == CType.Float => ConvertTo(combined, CType.Float),
            _ => combined,
        };
    }

    /// <summary>Apply a non-logical binary operator to two already-evaluated comptime values.
    /// Shared by <see cref="EvalBinary"/> and compound assignment. Relational/equality → bool;
    /// a floating operand pulls into <c>double</c>; otherwise integer arithmetic/bitwise computed
    /// exact in 128 bits (wrap at 128, never trap — the const-folding flavour) at C's usual
    /// arithmetic-conversion result type.</summary>
    private ComptimeValue? CombineBin(BinOp op, ComptimeValue l, ComptimeValue r)
    {
        if (op is BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge or BinOp.Eq or BinOp.Ne)
        {
            return Compare(op, l, r) is { } holds ? new CtBool(holds) : null;
        }
        // There is no arithmetic on anything else that a value here can be (the distance of two pointers).
        if (l is not (CtInt or CtFloat or CtBool) || r is not (CtInt or CtFloat or CtBool)) { return null; }

        if (l is CtFloat || r is CtFloat)
        {
            double x = ToDouble(l), y = ToDouble(r);
            return op switch
            {
                BinOp.Add => new CtFloat(x + y, CType.Double),
                BinOp.Sub => new CtFloat(x - y, CType.Double),
                BinOp.Mul => new CtFloat(x * y, CType.Double),
                BinOp.Div => new CtFloat(x / y, CType.Double),
                _ => null,
            };
        }

        System.Int128 a = ToInt128(l), c = ToInt128(r);
        var ty = CType.UsualArithmetic(TypeOf(l), TypeOf(r));
        return op switch
        {
            BinOp.Add => new CtInt(unchecked(a + c), ty),
            BinOp.Sub => new CtInt(unchecked(a - c), ty),
            BinOp.Mul => new CtInt(unchecked(a * c), ty),
            BinOp.Div => c != System.Int128.Zero ? new CtInt(a / c, ty) : null,
            BinOp.Mod => c != System.Int128.Zero ? new CtInt(a % c, ty) : null,
            // A count of 128 or more shifts every bit out (a comptime_int is unbounded; C#'s Int128 would mask the count to
            // 7 bits, so `x >> 128` stayed `x` and std.math.log2's comptime loop never ended).
            BinOp.Shl => new CtInt(c >= 128 ? System.Int128.Zero : unchecked(a << (int)c), ty),
            // A right shift sees the left operand at its own width: an unsigned one is never sign-extended, so
            // `~@as(u64, 0) >> 42` (std.bit_set's last_item_mask) keeps its 22 low bits, not 128 bits of ones.
            BinOp.Shr => new CtInt(ShiftRightSaturating(TypeOf(l).Unqualified is CType.Prim { Integer: true } lp ? lp.Wrap(a) : a, c), ty),
            BinOp.BitAnd => new CtInt(a & c, ty),
            BinOp.BitOr => new CtInt(a | c, ty),
            BinOp.BitXor => new CtInt(a ^ c, ty),
            _ => null,
        };
    }

    /// <summary><paramref name="a"/> shifted right by <paramref name="count"/> at full width: a count of 128 or more leaves
    /// only the sign (0 or -1), where C#'s shift would mask the count.</summary>
    private static System.Int128 ShiftRightSaturating(System.Int128 a, System.Int128 count)
        => count >= 128 ? (a < 0 ? System.Int128.NegativeOne : System.Int128.Zero) : a >> (int)count;

    /// <summary>Whether a comparison holds, null when it is not known here. Two numbers compare by value, where a NaN is
    /// neither less than, equal to nor greater than any. Of what is no number, only what is there and what is not can be told
    /// apart (<c>p != null</c>), and one pointer from another into the same memory.</summary>
    private static bool? Compare(BinOp op, ComptimeValue l, ComptimeValue r)
    {
        if (l is not (CtInt or CtFloat or CtBool) || r is not (CtInt or CtFloat or CtBool))
        {
            bool? same = (l, r) switch
            {
                (CtNull, CtNull) => true,
                // C's 0 beside a pointer is the null one.
                (CtNull { Type.Unqualified: CType.Pointer or CType.Func }, CtInt n) => n.Value == 0,
                (CtInt n, CtNull { Type.Unqualified: CType.Pointer or CType.Func }) => n.Value == 0,
                (CtNull, _) or (_, CtNull) => false,
                (CtElemPtr a, CtElemPtr b) when ReferenceEquals(a.Backing, b.Backing) => a.Index == b.Index,
                (CtStruct or CtArray, CtStruct or CtArray) when ReferenceEquals(l, r) => true,
                (CtError a, CtError b) => a.Code == b.Code,
                (CtEnumLiteral a, CtEnumLiteral b) => a.Name == b.Name,
                _ => null,
            };
            return op switch { BinOp.Eq => same, BinOp.Ne => !same, _ => null };
        }
        if (l is CtFloat || r is CtFloat)
        {
            var (x, y) = (ToDouble(l), ToDouble(r));
            return op switch
            {
                BinOp.Lt => x < y,
                BinOp.Gt => x > y,
                BinOp.Le => x <= y,
                BinOp.Ge => x >= y,
                BinOp.Eq => x == y,
                BinOp.Ne => x != y,
                _ => null,
            };
        }
        var cmp = ToInt128(l).CompareTo(ToInt128(r));
        return op switch
        {
            BinOp.Lt => cmp < 0,
            BinOp.Gt => cmp > 0,
            BinOp.Le => cmp <= 0,
            BinOp.Ge => cmp >= 0,
            BinOp.Eq => cmp == 0,
            BinOp.Ne => cmp != 0,
            _ => null,
        };
    }

    /// <summary>Whether a condition of this value holds: a number that is not 0, a pointer that is not null.</summary>
    private static bool Truthy(ComptimeValue v) => v switch
    {
        CtBool b => b.Value,
        CtInt i => i.Value != System.Int128.Zero,
        CtFloat f => f.Value != 0.0,
        // A pointer to an aggregate, which is the aggregate here, or to an element of one.
        CtStruct or CtArray or CtElemPtr => true,
        _ => false,
    };

    private static System.Int128 ToInt128(ComptimeValue v) => v switch
    {
        CtInt i => i.Value,
        CtBool b => b.Value ? System.Int128.One : System.Int128.Zero,
        _ => System.Int128.Zero,
    };

    private static double ToDouble(ComptimeValue v) => v switch
    {
        CtFloat f => f.Value,
        CtInt i => (double)i.Value,
        CtBool b => b.Value ? 1.0 : 0.0,
        _ => 0.0,
    };

    private static CType TypeOf(ComptimeValue v) => v switch
    {
        CtInt i => i.Type,
        CtFloat f => f.Type,
        _ => CType.Int,   // a bool participates in arithmetic as int
    };

    // ---- comptime function calls (Milestone T, part 2b) -------------------
    //
    // A `comptime f(args)` interprets the callee's already-lowered body in a fresh call frame.
    // Control flow inside the body unwinds through these signals; the step budget bounds it.

    /// <summary>A comptime <c>return</c> — carries the value back to the call boundary.</summary>
    private sealed class ComptimeReturn : System.Exception { public ComptimeValue? Value; }

    /// <summary>A comptime <c>break</c> — unwinds to the nearest enclosing comptime loop.</summary>
    private sealed class ComptimeBreak : System.Exception { }

    /// <summary>A comptime <c>continue</c> — unwinds to the nearest enclosing comptime loop.</summary>
    private sealed class ComptimeContinue : System.Exception { }

    /// <summary>A comptime <c>goto</c> — unwinds to the statement list that holds its label AFTER the
    /// jump (a labeled value block's <c>break :blk v</c> lowers to one). A backward jump is not
    /// evaluated.</summary>
    private sealed class ComptimeGoto : System.Exception
    {
        public ComptimeGoto(string label) { Label = label; }
        public string Label { get; }
    }

    /// <summary>The body contains a construct the comptime interpreter does not evaluate (a goto,
    /// a switch, a pointer/aggregate op, a read of a non-frame symbol, …). Caught at the top-level
    /// entry, where it maps to "not a compile-time constant" — the caller decides if that position
    /// required one.</summary>
    private sealed class ComptimeAbort : System.Exception
    {
        public ComptimeAbort(string reason) : base(reason) { }
    }

    /// <summary>The operator that a <c>ZigMath</c> helper computes, and whether it saturates (zig's <c>+|</c>) or detects an
    /// overflow (<c>@addWithOverflow</c>). Null for any other function.</summary>
    private static (BinOp Op, bool Saturates)? CheckedOperator(string? callee) => callee switch
    {
        "ZigMath.SatAdd" => (BinOp.Add, true),
        "ZigMath.SatSub" => (BinOp.Sub, true),
        "ZigMath.SatMul" => (BinOp.Mul, true),
        "ZigMath.SatShl" => (BinOp.Shl, true),
        "ZigMath.AddWithOverflow" => (BinOp.Add, false),
        "ZigMath.SubWithOverflow" => (BinOp.Sub, false),
        "ZigMath.MulWithOverflow" => (BinOp.Mul, false),
        "ZigMath.ShlWithOverflow" => (BinOp.Shl, false),
        _ => null,
    };

    /// <summary>Evaluate one of the runtime's <c>std.testing</c> assertions, whose last arguments are the errors it fails with.
    /// One that holds gives nothing. A failed <c>expect</c> is an error like that of any function, and the others would print
    /// what they found, for which zig refuses the program.</summary>
    private ComptimeValue? EvalAssertion(Call c)
    {
        var name = c.Callee["ZigTesting.".Length..];
        var told = c.Args switch
        {
            [var wanted, var got, _, _] => EvalComptime(wanted) is CtInt error && EvalComptime(got) is { } result
                ? new CtBool(result is CtError found && found.Code == error.Value) : null,
            [var left, var right, _] => EvalComptime(new ZigMemCall("Eql", CType.UChar, [left, right]) { Type = CType.Bool }),
            [var holds, _] => EvalComptime(holds),
            _ => null,
        };
        if (told is null)
        {
            ComptimeMiss ??= $"an argument of 'std.testing.{name}'";
            return null;
        }
        if (Truthy(told)) { return CtVoid.Value; }
        return name == "expect" && ConstEval(c.Args[^1]) is { } code
            ? new CtError((int)code) : throw new ComptimeAbort($"a 'std.testing.{name}' that does not hold");
    }

    /// <summary>Interpret a function call at compile time: evaluate the arguments in the caller's
    /// frame, bind them to the callee's parameters in a fresh frame, walk the lowered body, and
    /// return the value carried by its <c>return</c>. Null when the call cannot be a compile-time
    /// value — calls disabled (the C path), an extern/libc/runtime function (no body), a variadic,
    /// an arity mismatch, or a non-constant argument. The result is re-typed to the function's
    /// declared return type so the spliced literal carries the right carrier.</summary>
    private ComptimeValue? EvalComptimeCall(Call c)
    {
        // zig's saturating and overflow-detecting operators, in the type of the call. The runtime helper of a type narrower than
        // its C# one is told the width too, as a last argument.
        if (CheckedOperator(c.Callee) is var (checkedOp, saturates) && c.Args is [var checkedA, var checkedB, ..])
        {
            if (EvalComptime(checkedA) is not CtInt x || EvalComptime(checkedB) is not CtInt y) { return null; }
            if (saturates)
            {
                return c.Type.Unqualified is CType.Prim { Integer: true } type && type.Saturated(checkedOp, x.Value, y.Value) is { } value ? new CtInt(value, c.Type) : null;
            }
            // The wrapped result and the overflow bit, as the two-element tuple the helper returns (a struct with fields "0" and "1").
            return c.Type.Unqualified is CType.Tuple { Elements: [var element, var bit] }
                   && (element.Unqualified as CType.Prim)?.WithOverflow(checkedOp, x.Value, y.Value) is var (wrapped, overflowed)
                ? new CtStruct(new Dictionary<string, ComptimeValue>(System.StringComparer.Ordinal)
                {
                    ["0"] = new CtInt(wrapped, element),
                    ["1"] = new CtInt(overflowed ? 1 : 0, bit),
                }, c.Type)
                : null;
        }
        // `System.Math.Min(count, bits)`: `@ctz` of an integer narrower than its carrier caps the carrier's count at the
        // declared width (std.math.gcd's `@ctz(a)` over an IntFittingRange type, std.math.lcm, task #183).
        if (c is { Callee: "System.Math.Min" or "System.Math.Max", Args: [var minA, var minB] })
        {
            if (EvalComptime(minA) is not CtInt ia || EvalComptime(minB) is not CtInt ib) { return null; }
            var picked = c.Callee == "System.Math.Min" ? System.Int128.Min(ia.Value, ib.Value) : System.Int128.Max(ia.Value, ib.Value);
            return new CtInt(picked, c.Type);
        }
        // The float math builtins over a comptime float (std.math.log10_int's `bit_size > … * @log2(10.0)`, task #171):
        // System.Math is pure, so the value is the one the runtime call would compute.
        if (c is { Callee: var mathCallee, Args: [var mathArg] } && mathCallee.StartsWith("System.Math.", System.StringComparison.Ordinal))
        {
            if (EvalComptime(mathArg) is not CtFloat mf) { return null; }
            double? folded = mathCallee["System.Math.".Length..] switch
            {
                "Sqrt" => System.Math.Sqrt(mf.Value), "Sin" => System.Math.Sin(mf.Value), "Cos" => System.Math.Cos(mf.Value),
                "Tan" => System.Math.Tan(mf.Value), "Exp" => System.Math.Exp(mf.Value), "Log" => System.Math.Log(mf.Value),
                "Log2" => System.Math.Log2(mf.Value), "Log10" => System.Math.Log10(mf.Value),
                "Floor" => System.Math.Floor(mf.Value), "Ceiling" => System.Math.Ceiling(mf.Value),
                "Truncate" => System.Math.Truncate(mf.Value), "Abs" => System.Math.Abs(mf.Value),
                _ => null,
            };
            return folded is { } fv ? new CtFloat(fv, mf.Type) : null;
        }
        // `memcpy(&s.arr, src, bytes)`: how a struct literal's array field is filled (Zig task #78), e.g. std.bit_set's
        // `break :full .{ .masks = masks }` in a const's labeled block. Both ends are comptime arrays, copied by element.
        if (c is { Callee: "memcpy", CalleeSym: null or { IsCompilersOwn: true }, Args: [var dstArg, var srcArg, var bytesArg] })
        {
            return EvalComptimeMemcpy(dstArg, srcArg, bytesArg);
        }
        // The bit-count builtins over a value only known during the evaluation (`@popCount(self.used_args)`
        // in std.fmt.ArgState): the runtime helpers they lower to, computed at the operand's width.
        if (c is { Callee: "ZigMath.PopCount" or "ZigMath.Clz" or "ZigMath.Ctz", Args: [var bitArg] })
        {
            if (EvalComptime(bitArg) is not CtInt bi
                || (bitArg.Type ?? bi.Type).Unqualified is not CType.Prim { Integer: true, Bytes: 1 or 2 or 4 or 8 } bp)
            {
                return null;
            }
            var width = bp.Bytes * 8;
            var bits = unchecked((ulong)bi.Value) & (width == 64 ? ulong.MaxValue : (1UL << width) - 1);
            var count = c.Callee switch
            {
                "ZigMath.PopCount" => System.Numerics.BitOperations.PopCount(bits),
                "ZigMath.Clz" => bits == 0 ? width : System.Numerics.BitOperations.LeadingZeroCount(bits) - (64 - width),
                _ => bits == 0 ? width : System.Numerics.BitOperations.TrailingZeroCount(bits),
            };
            return new CtInt(count, CType.Int);
        }
        // `@bitReverse` (std.hash.crc's comptime lookup table reflects its polynomial) and `@byteSwap`, at the width the
        // call names. A byte swap names none when it is that of the operand's carrier.
        if (c is { Callee: "ZigMath.BitReverse", Args: [var brArg, var brBitsArg] })
        {
            if (EvalComptime(brArg) is not CtInt bv || EvalComptime(brBitsArg) is not CtInt { Value: var brBits }
                || brBits < 0 || brBits > 128)
            {
                return null;
            }
            var src = unchecked((System.UInt128)bv.Value);
            System.UInt128 reversed = 0;
            for (var k = 0; k < (int)brBits; k++)
            {
                reversed = (reversed << 1) | (src & 1);
                src >>= 1;
            }
            return ConvertTo(new CtInt(unchecked((System.Int128)reversed), c.Type), c.Type);
        }
        if (c is { Callee: "ZigMath.ByteSwap", Args: [var bsArg, ..] })
        {
            if (EvalComptime(bsArg) is not CtInt sv
                || (bsArg.Type ?? sv.Type).Unqualified is not CType.Prim { Integer: true, Bytes: var bsBytes and (1 or 2 or 4 or 8) }
                || (c.Args.Count == 1 ? bsBytes * 8 : ConstEval(c.Args[1])) is not { } bsBits)
            {
                return null;
            }
            var swapped = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(unchecked((ulong)(long)sv.Value)) >> (int)(64 - bsBits);
            return ConvertTo(new CtInt(swapped, c.Type), c.Type);
        }
        // `@max` / `@min` and zig's integer division builtins over values known only during the evaluation
        // (`@max(8, ceilPowerOfTwo(…))` in std.simd): the runtime helpers they lower to, over 128-bit integers.
        if (c is { Callee: "ZigMath.Max" or "ZigMath.Min" or "ZigMath.DivTrunc" or "ZigMath.DivFloor" or "ZigMath.Rem" or "ZigMath.Mod",
                   Args: [var lhsArg, var rhsArg] })
        {
            if (EvalComptime(lhsArg) is not CtInt l || EvalComptime(rhsArg) is not CtInt r) { return null; }
            if (c.Callee is not ("ZigMath.Max" or "ZigMath.Min") && r.Value == 0) { throw new ComptimeAbort("comptime division by zero"); }
            var result = c.Callee switch
            {
                "ZigMath.Max" => System.Int128.Max(l.Value, r.Value),
                "ZigMath.Min" => System.Int128.Min(l.Value, r.Value),
                "ZigMath.DivTrunc" => l.Value / r.Value,
                "ZigMath.DivFloor" => l.Value / r.Value - ((l.Value % r.Value != 0) && ((l.Value < 0) != (r.Value < 0)) ? 1 : 0),
                "ZigMath.Rem" => l.Value % r.Value,
                _ => ((l.Value % r.Value) + r.Value) % r.Value,
            };
            return new CtInt(result, c.Type);
        }
        // The curated `std.mem.Alignment` carrier, modeled as its byte units (task #108, std.MultiArrayList's comptime
        // `.big_align = mem.Alignment.fromByteUnits(big_align)`).
        if (c.Callee is "Alignment.fromByteUnits" or "Alignment.ToByteUnits" or "Alignment.Forward" or "Alignment.Backward" or "Alignment.Check")
        {
            if (c.Args.Count == 0 || EvalComptime(c.Args[0]) is not CtInt a0) { return null; }
            if (c.Callee == "Alignment.fromByteUnits")
            {
                if (a0.Value <= 0 || (a0.Value & (a0.Value - 1)) != 0) { throw new ComptimeAbort($"alignment {a0.Value} is not a power of two"); }
                return new CtInt(a0.Value, c.Type);
            }
            if (c.Callee == "Alignment.ToByteUnits") { return new CtInt(a0.Value, c.Type); }
            if (c.Args.Count != 2 || EvalComptime(c.Args[1]) is not CtInt addr) { return null; }
            var mask = a0.Value - 1;
            return c.Callee switch
            {
                "Alignment.Forward" => new CtInt((addr.Value + mask) & ~mask, c.Type),
                "Alignment.Backward" => new CtInt(addr.Value & ~mask, c.Type),
                _ => new CtBool((addr.Value & mask) == 0),
            };
        }
        if (c.Callee == "__dotcc_unreachable")
        {
            throw new ComptimeAbort("`unreachable` (or a `@compileError` on a path the evaluation took)"
                + (_comptimeCallStack.Count > 0 ? $" in '{string.Join("' called from '", _comptimeCallStack)}'" : ""));
        }
        if (_comptimeAllowCalls && c.Callee.StartsWith("ZigTesting.", System.StringComparison.Ordinal)) { return EvalAssertion(c); }
        if (!_comptimeAllowCalls || c.CalleeSym is not { } cs)
        {
            ComptimeMiss ??= $"a call to '{c.Callee}' (not a function the interpreter runs)";
            return null;
        }
        var fn = FindFuncDef(cs);
        if (fn is not null && AsksInComptime.Contains(cs))
        {
            _asked = true;
            if (_calledAtComptime) { fn = DemandComptimeBody?.Invoke(cs); }
        }
        if (fn is null || fn.Variadic || fn.Params.Count != c.Args.Count)
        {
            ComptimeMiss ??= $"a call to '{cs.Name}' (no lowered body with {c.Args.Count} parameters)";
            return null;
        }

        var argVals = new ComptimeValue[c.Args.Count];
        for (int i = 0; i < c.Args.Count; i++)
        {
            if (EvalComptime(c.Args[i]) is not { } av)
            {
                ComptimeMiss ??= $"argument {i + 1} of a call to '{cs.Name}'";
                return null;
            }
            // Its value now: a later argument may write to where a struct or an array came from.
            argVals[i] = StoreAs(av, fn.Params[i].Type);
        }

        // A runaway comptime recursion (`fn f(comptime y: comptime_int) … f(y - 2)` never reaching its base case) is zig's
        // "evaluation exceeded 1000 backwards branches"; without a quota the interpreter's own stack overflowed, which ends
        // the process.
        if (_comptimeCallStack.Count >= MaxComptimeCallDepth || !System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new ComptimeAbort($"evaluation exceeded {MaxComptimeCallDepth} nested calls (zig: \"evaluation exceeded 1000 "
                + $"backwards branches\") in '{cs.Name}'");
        }
        var frame = new Dictionary<Symbol, ComptimeValue>();   // Symbol identity (reference) keys
        for (int i = 0; i < fn.Params.Count; i++)
        {
            frame[fn.Params[i]] = argVals[i];
        }

        var saved = _comptimeFrame;
        _comptimeFrame = frame;
        _comptimeCallStack.Push(cs.Name);
        try
        {
            EvalComptimeStmt(fn.Body);
            // A function without a value returns by falling off its end: a `void` one (`std.debug.assert`), and an `!void`
            // one, whose success that is (`std.testing.expect`).
            if (c.Type.Unqualified is CType.VoidType or CType.ErrorUnion { Payload.Unqualified: CType.VoidType }) { return CtVoid.Value; }
            ComptimeMiss ??= $"the end of '{cs.Name}' (no return value)";
            return null;   // fell off the end with no `return` value — treat as non-constant
        }
        catch (ComptimeReturn r)
        {
            if (r.Value is null && c.Type.Unqualified is CType.VoidType) { return CtVoid.Value; }   // a bare `return;`
            return r.Value is { } rv ? ConvertTo(rv, c.Type) : null;
        }
        finally
        {
            _comptimeFrame = saved;
            _comptimeCallStack.Pop();
        }
    }

    /// <summary>The functions the interpreter is inside, innermost first, for a diagnostic that names where an
    /// evaluation stopped.</summary>
    private readonly Stack<string> _comptimeCallStack = new();

    /// <summary>How deep comptime calls may nest before the evaluation is abandoned, zig's default branch quota.</summary>
    private const int MaxComptimeCallDepth = 1000;

    /// <summary>Symbol → <see cref="FuncDef"/> index over <see cref="Functions"/>, keyed by
    /// reference identity (<see cref="Symbol"/> is a plain class — the same instance is shared by
    /// the declaration and every call site, so the default comparer is exactly right). Built
    /// lazily and re-synced by count — <see cref="Functions"/> is append-only while comptime folds can
    /// run (both front-ends only <c>Add</c>; the one removal, of Zig's comptime-only instances, happens
    /// after the last fold resolves), so a count mismatch is the complete invalidation signal. Replaces
    /// a per-call linear scan of the function list.</summary>
    private readonly Dictionary<Symbol, FuncDef> _funcDefIndex = new();

    /// <summary>The lowered <see cref="FuncDef"/> for a callee symbol, by reference identity (the
    /// same <see cref="Symbol"/> instance is shared by the declaration and every call site), or null
    /// if the function has no lowered body (extern / not a user function).</summary>
    private FuncDef? FindFuncDef(Symbol sym)
    {
        if (_funcDefIndex.Count != Functions.Count)
        {
            _funcDefIndex.Clear();
            foreach (var f in Functions) { _funcDefIndex[f.Sym] = f; }
        }
        if (_funcDefIndex.TryGetValue(sym, out var fn)) { return fn; }
        // Not lowered yet: ask the front-end to lower it now (E2), then look again.
        if (DemandFuncBody is { } demand && demand(sym))
        {
            _funcDefIndex.Clear();
            foreach (var f in Functions) { _funcDefIndex[f.Sym] = f; }
            return _funcDefIndex.TryGetValue(sym, out var demanded) ? demanded : null;
        }
        return null;
    }

    /// <summary>What a place of type <paramref name="t"/> holds once <paramref name="v"/> is stored in it: a number at that
    /// type, and a struct or an array as a COPY, so a later write to the original does not show through (<c>const t = s;
    /// s.n = 5;</c>) and the two are different memory.</summary>
    private ComptimeValue StoreAs(ComptimeValue v, CType t) => v is CtStruct or CtArray ? CloneComptime(v, t) : ConvertTo(v, t);

    /// <summary>A comptime array whose elements the IR lists flat (a <c>[2][2]u8</c> as four bytes) as the array of rows its
    /// <paramref name="type"/> says it is; any other array unchanged.</summary>
    private static CtArray Shaped(CtArray flat, CType type)
    {
        if (type.Unqualified is not CType.Array { Count: { } rows, Element: { Unqualified: CType.Array rowType } element }
            || rows <= 0 || flat.Element.Unqualified is CType.Array || flat.Elems.Length % rows != 0)
        {
            return flat;
        }
        var width = flat.Elems.Length / rows;
        var shaped = new ComptimeValue[rows];
        for (var r = 0; r < rows; r++)
        {
            shaped[r] = Shaped(new CtArray(flat.Elems[(r * width)..((r + 1) * width)], flat.Element, rowType), rowType);
        }
        return new CtArray(shaped, element, type);
    }

    /// <summary>The number <paramref name="v"/> converted to the arithmetic type <paramref name="t"/>, the one conversion a
    /// cast, a store, an argument, a return and an operand all make (C11 6.3.1): to an integer, the value without its
    /// fraction, wrapped to the type's width, since the arithmetic runs in 128 bits (std.hash.crc's non-reflected table:
    /// <c>crc = (crc &lt;&lt; 1) ^ …</c> on a u32); to <c>_Bool</c>, whether it is not 0; to a floating type, rounded to its
    /// precision. An enum converts as its underlying integer, and an optional and an error union hold their payload. Any other
    /// value, or one going to a type without arithmetic, is unchanged.</summary>
    private static ComptimeValue ConvertTo(ComptimeValue v, CType t)
    {
        t = HeldType(t);
        if (v is not (CtInt or CtFloat or CtBool) || CType.OperandType(t).Unqualified is not CType.Prim p) { return v; }
        if (p.Name == "_Bool") { return new CtBool(Truthy(v)); }
        if (p.Integer) { return new CtInt(p.Wrap(v is CtFloat f ? (System.Int128)f.Value : ToInt128(v)), t); }
        if (p.Bytes != sizeof(float)) { return new CtFloat(ToDouble(v), t); }
        return new CtFloat(v is CtInt i ? (float)i.Value : (float)ToDouble(v), t);   // rounded once
    }

    /// <summary>The array and absolute element index an <see cref="Index"/> names: the base is a comptime array, an
    /// element pointer (<c>s.Ptr[i]</c>) or a slice, the index a comptime int. Null backing when either is not.</summary>
    private (CtArray? Backing, long Index) ElementSlot(Index ix)
    {
        var (arr, start) = EvalComptime(ix.Base) switch
        {
            CtArray a => (a, 0L),
            CtElemPtr ep => (ep.Backing, ep.Index),
            CtSlice sl => (sl.Backing, sl.Offset),
            _ => ((CtArray?)null, 0L),
        };
        return arr is not null && EvalComptime(ix.Idx) is CtInt i ? (arr, start + (long)i.Value) : (null, 0L);
    }

    /// <summary>Store <paramref name="rhs"/> (combined with the current element under <paramref name="compoundOp"/>)
    /// into element <paramref name="at"/> of <paramref name="arr"/>, in place.</summary>
    private ComptimeValue? StoreElement(CtArray arr, long at, BinOp? compoundOp, ComptimeValue rhs)
    {
        if (at < 0 || at >= arr.Elems.Length) { throw new ComptimeAbort("comptime array index out of bounds"); }
        if (compoundOp is { } op)
        {
            if (CombineBin(op, arr.Elems[at], rhs) is not { } combined) { return null; }
            rhs = combined;
        }
        var stored = StoreAs(rhs, arr.Element);
        arr.Elems[at] = stored;
        return stored;
    }

    /// <summary>Store <paramref name="rhs"/> (combined with the current value under <paramref name="compoundOp"/>) into the
    /// field <paramref name="field"/> of <paramref name="s"/>, or the element at that position of a tuple, in place.</summary>
    private ComptimeValue? StoreField(CtStruct s, string field, BinOp? compoundOp, ComptimeValue rhs)
    {
        if (compoundOp is { } op)
        {
            if (!s.Fields.TryGetValue(field, out var current) || CombineBin(op, current, rhs) is not { } combined) { return null; }
            rhs = combined;
        }
        return s.Fields[field] = FieldTypeOf(s, field) is { } type ? StoreAs(rhs, type) : rhs;
    }

    /// <summary>Apply a comptime assignment (simple or compound) to a frame local or a struct field,
    /// returning the stored value. A local/param l-value (<c>x = v</c>) or a struct member
    /// (<c>c.field = v</c>, mutating the frame's struct value in place) is assignable at comptime;
    /// anything else aborts.</summary>
    private ComptimeValue? EvalComptimeAssign(Assign a)
        => EvalComptime(a.Value) is { } value ? StoreComptime(a.Target, a.CompoundOp, value) : null;

    /// <summary>Store <paramref name="rhs"/>, combined with what is there under <paramref name="compoundOp"/>, in
    /// <paramref name="target"/> (see <see cref="EvalComptimeAssign"/>).</summary>
    private ComptimeValue? StoreComptime(CExpr target, BinOp? compoundOp, ComptimeValue rhs)
    {
        switch (target)
        {
            // What an optional holds, `o.? = v` (GH #560). An optional that is not null is its payload, so that takes the
            // place of the one before.
            case Member { Field: "Value", Base: { Type.Unqualified: CType.Optional } optional } payload:
            {
                if (EvalComptime(optional) is not { } held) { return null; }
                if (held is CtNull) { throw new ComptimeAbort("comptime: `.Value` of a null optional"); }
                if (compoundOp is { } pop)
                {
                    if (CombineBin(pop, held, rhs) is not { } combined) { return null; }
                    rhs = combined;
                }
                return StoreComptime(optional, null, StoreAs(rhs, payload.Type));
            }

            // A variable of the running program has no value yet.
            case VarRef { Sym: { IsGlobal: true } global } when !ComptimeGlobals.ContainsKey(global):
                throw new ComptimeAbort($"a store to '{global.Name}', a variable of the running program");

            // A local / parameter.
            case VarRef vr:
            {
                // A frame local, else a comptime variable that outlives the evaluation (E3).
                var store = _comptimeFrame is { } fr && fr.ContainsKey(vr.Sym) ? fr
                    : ComptimeGlobals.ContainsKey(vr.Sym) ? ComptimeGlobals
                    : _comptimeFrame ?? throw new ComptimeAbort("comptime assignment outside a call frame");
                if (compoundOp is { } vop)
                {
                    if (!store.TryGetValue(vr.Sym, out var vcur) || CombineBin(vop, vcur, rhs) is not { } vcomb)
                    {
                        return null;
                    }
                    rhs = vcomb;
                }
                return store[vr.Sym] = StoreAs(rhs, vr.Sym.Type);
            }

            // A struct field — `c.field = v`. EvalComptime(m.Base) returns the SAME CtStruct the
            // frame holds (by reference), so mutating its field map writes through to the local; a
            // nested `c.inner.field = v` likewise mutates the nested struct in place.
            case Member m when EvalComptime(m.Base) is CtStruct st:
                return StoreField(st, m.Field, compoundOp, rhs);
            // An element of a tuple, `t[1] = v`, likewise.
            case TupleIndex ti when EvalComptime(ti.Tuple) is CtStruct tuple:
                return StoreField(tuple, ti.Index.ToString(CultureInfo.InvariantCulture), compoundOp, rhs);

            // An array element — `t[i] = v`, `s.Ptr[i] = v`, or `e.* = v` through an element pointer (mutates the
            // frame's array value in place).
            case Index ix when ElementSlot(ix) is ({ } arr, var ai):
                return StoreElement(arr, ai, compoundOp, rhs);
            case Unary { Op: UnOp.Deref, Operand: var derefTarget } when EvalComptime(derefTarget) is CtElemPtr targetPtr:
                return StoreElement(targetPtr.Backing, targetPtr.Index, compoundOp, rhs);

            default:
                throw new ComptimeAbort("comptime assignment target must be a local variable, a field of a struct, or an element of a tuple or an array");
        }
    }

    /// <summary>Walk a statement of a comptime function body. Supports the side-effect-free
    /// control-flow subset — blocks, local decls, expression statements (assignments), if/else,
    /// while/do-while/for loops (break/continue), and return. Any other statement aborts the
    /// evaluation (→ the value is not compile-time-constant). The step budget bounds every loop.</summary>
    private void EvalComptimeStmt(CStmt s)
    {
        StepComptime();
        switch (s)
        {
            case Block b:
                EvalComptimeList(b.Stmts);
                break;

            case Seq q:
                EvalComptimeList(q.Stmts);
                break;

            case Goto g:
                throw new ComptimeGoto(g.Label);

            // A switch statement: run the matching section (or the default one); a `break` leaves the switch.
            case Switch sw:
            {
                if (EvalComptime(sw.Subject) is not CtInt subject) { throw new ComptimeAbort("non-constant comptime switch subject"); }
                var section = sw.Sections.FirstOrDefault(sec => sec.Labels.Any(l => l.CaseExpr is not null && LabelMatches(l, subject.Value)))
                    ?? sw.Sections.FirstOrDefault(sec => sec.Labels.Any(l => l.CaseExpr is null));
                if (section is null) { break; }
                try { EvalComptimeList(section.Body); }
                catch (ComptimeBreak) { }
                break;
            }

            case Labeled l:
                EvalComptimeStmt(l.Body);
                break;

            case DeclStmt d:
                foreach (var decl in d.Decls)
                {
                    if (decl.Init is not { } init) { continue; }   // uninitialized — bound on first store
                    _comptimeFrame![decl.Sym] = EvalComptime(init) is { } v
                        ? StoreAs(v, decl.Sym.Type)
                        : throw new ComptimeAbort($"the initializer of the local '{decl.Sym.Name}' (a {init.GetType().Name})");
                }
                break;

            // A `[N]T` array local — `var t: [N]T = undefined;` (zero-filled) or a brace init. Bound
            // to a comptime array value the body then fills via `t[i] = …`. The element count is
            // capped so an absurd `[1<<30]T` can't blow up the interpreter (the loop that fills it is
            // step-budgeted, but the allocation itself is not).
            case ArrayDecl ad:
            {
                ComptimeValue[] elems;
                if (ad.Inits is { Count: > 0 } inits)
                {
                    elems = new ComptimeValue[inits.Count];
                    for (int k = 0; k < inits.Count; k++)
                    {
                        elems[k] = EvalComptime(inits[k]) is { } ev ? StoreAs(ev, ad.Element)
                            : throw new ComptimeAbort("non-constant comptime array initializer");
                    }
                }
                else
                {
                    if (ad.CountExpr is null || EvalComptime(ad.CountExpr) is not CtInt cn)
                    {
                        throw new ComptimeAbort("comptime array declaration needs a constant size");
                    }
                    long n = (long)cn.Value;
                    if (n < 0 || n > ComptimeArrayCap)
                    {
                        throw new IrUnsupportedException(
                            $"comptime array of {n} elements exceeds the interpreter cap ({ComptimeArrayCap})");
                    }
                    elems = new ComptimeValue[n];
                    for (int k = 0; k < n; k++)
                    {
                        elems[k] = ZeroValue(ad.Element)
                            ?? throw new ComptimeAbort("comptime array element type has no compile-time zero");
                    }
                }
                _comptimeFrame![ad.Sym] = Shaped(new CtArray(elems, ad.Element, ad.Sym.Type), ad.Sym.Type);
                break;
            }

            case ExprStmt e:
                RunComptime(e.Expr);
                break;

            case DeferGuard guard:
                RunGuarded(guard);
                break;

            case If i:
                if (ComptimeCondition(i.Cond)) { EvalComptimeStmt(i.Then); }
                else if (i.Else is { } el) { EvalComptimeStmt(el); }
                break;

            case While w:
                while (ComptimeCondition(w.Cond))
                {
                    StepComptime();
                    try { EvalComptimeStmt(w.Body); }
                    catch (ComptimeContinue) { }
                    catch (ComptimeBreak) { break; }
                }
                break;

            case DoWhile dw:
                do
                {
                    StepComptime();
                    try { EvalComptimeStmt(dw.Body); }
                    catch (ComptimeContinue) { }
                    catch (ComptimeBreak) { break; }
                }
                while (ComptimeCondition(dw.Cond));
                break;

            case For fo:
                if (fo.Init is { } ini) { EvalComptimeStmt(ini); }
                while (fo.Cond is null || ComptimeCondition(fo.Cond))
                {
                    StepComptime();
                    try { EvalComptimeStmt(fo.Body); }
                    catch (ComptimeContinue) { }
                    catch (ComptimeBreak) { break; }
                    if (fo.Post is { } post) { RunComptime(post); }
                }
                break;

            case Return r:
                // As a copy: what runs on the way out (a `defer`) no longer changes it.
                throw new ComptimeReturn
                {
                    Value = r.Value is not { } returned ? null
                        : StoreAs(EvalComptime(returned) ?? throw new ComptimeAbort("a returned value that is not known at compile time"), returned.Type),
                };

            // `return error.X;` through an errdefer boundary.
            case ZigErrorThrow zet:
                throw new ComptimeReturn { Value = EvalComptime(zet.Code) is CtInt thrown ? new CtError(thrown.Value) : null };

            case Break:
                throw new ComptimeBreak();

            case Continue:
                throw new ComptimeContinue();

            default:
                throw new ComptimeAbort("comptime: unsupported statement " + s.GetType().Name);
        }
    }

    /// <summary>Run the region that a <c>defer</c> or an <c>errdefer</c> guards. The first cleans up however the region is left,
    /// at its end or by a jump out of it, the second only where it returns an error.</summary>
    private void RunGuarded(DeferGuard guard)
    {
        try { EvalComptimeStmt(guard.Body); }
        catch (System.Exception leaving) when (leaving is ComptimeReturn or ComptimeBreak or ComptimeContinue or ComptimeGoto)
        {
            if (!guard.OnErrorOnly || leaving is ComptimeReturn { Value: CtError }) { EvalComptimeStmt(guard.Cleanup); }
            throw;
        }
        if (!guard.OnErrorOnly) { EvalComptimeStmt(guard.Cleanup); }
    }

    /// <summary>Whether the condition of an <c>if</c> or a loop holds. One that is not known stops the evaluation: a loop
    /// that ended there had left what it was to compute at its first value.</summary>
    private bool ComptimeCondition(CExpr condition)
        => Truthy(EvalComptime(condition) ?? throw new ComptimeAbort("non-constant comptime condition"));

    /// <summary>Evaluate <paramref name="e"/> for its effect on the frame, its value unread. One that the interpreter cannot
    /// evaluate stops the evaluation, as skipping it would leave out an effect: an assignment of a runtime value had left
    /// its target at the default, a memory copy a struct's array field zeroed, and a check (<c>try expect(…)</c>) that
    /// was never made had passed. Only what has none is skipped (<c>_ = &amp;x;</c>).</summary>
    private void RunComptime(CExpr e)
    {
        if (EvalComptime(e) is not null || HasNoEffect(e)) { return; }
        throw new ComptimeAbort(e switch
        {
            Assign => "an assignment of a value not known at compile time",
            Call { Callee: "memcpy" or "memmove" or "memset" } mem => $"a `{mem.Callee}` over values not known at compile time",
            _ => "a call whose effect is not known at compile time",
        });
    }

    /// <summary>Whether evaluating <paramref name="e"/> only gives a value: it names or reads storage, and computes.</summary>
    private static bool HasNoEffect(CExpr e) => e switch
    {
        LitInt or LitBool or LitFloat or LitStr or NullPtr or DefaultLit or VarRef or EnumConstRef or SizeOfExpr or OffsetOf => true,
        Paren p => HasNoEffect(p.Inner),
        Cast c => HasNoEffect(c.Operand),
        BitCast c => HasNoEffect(c.Operand),
        Unary u => u.Op is not (UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec) && HasNoEffect(u.Operand),
        Binary b => HasNoEffect(b.Left) && HasNoEffect(b.Right),
        Member m => HasNoEffect(m.Base),
        Index ix => HasNoEffect(ix.Base) && HasNoEffect(ix.Idx),
        TupleIndex t => HasNoEffect(t.Tuple),
        SliceNew s => HasNoEffect(s.Ptr) && HasNoEffect(s.Len),
        _ => false,
    };

    /// <summary>True when a switch label (a value or an inclusive range) matches <paramref name="value"/>.</summary>
    private bool LabelMatches(SwitchLabel label, System.Int128 value)
    {
        if (label.CaseExpr is not { } lo || EvalComptime(lo) is not CtInt low) { return false; }
        if (label.HiExpr is null) { return low.Value == value; }
        return EvalComptime(label.HiExpr) is CtInt high && value >= low.Value && value <= high.Value;
    }

    /// <summary>Run a statement list, resuming at a label later in THIS list when a <c>goto</c> from
    /// inside it names one (a labeled value block's exit). Any other jump propagates.</summary>
    private void EvalComptimeList(IReadOnlyList<CStmt> stmts)
    {
        for (var k = 0; k < stmts.Count; k++)
        {
            try
            {
                EvalComptimeStmt(stmts[k]);
            }
            catch (ComptimeGoto g)
            {
                var at = -1;
                for (var j = k + 1; j < stmts.Count && at < 0; j++)
                {
                    if (stmts[j] is Labeled { Name: var name } && name == g.Label) { at = j; }
                }
                if (at < 0) { throw; }
                k = at - 1;
            }
        }
    }
}
