#nullable enable

using System;
using System.Collections.Generic;

namespace DotCC.Ir;

// ---- operators ----------------------------------------------------------

/// <summary>Unary operators. The C# backend (<c>CSharpBackend</c>) maps each to its C# form.</summary>
public enum UnOp { Plus, Neg, BitNot, LogNot, PreInc, PreDec, PostInc, PostDec, AddrOf, Deref }

/// <summary>Binary operators (also reused as compound-assignment operators —
/// <c>+=</c> is <see cref="BinOp.Add"/>).</summary>
public enum BinOp
{
    Add, Sub, Mul, Div, Mod,
    Shl, Shr, BitAnd, BitOr, BitXor,
    Lt, Gt, Le, Ge, Eq, Ne,
    LogAnd, LogOr,
}

// ---- expressions --------------------------------------------------------

/// <summary>Base of the typed expression IR. Every expression carries its
/// synthesized <see cref="Type"/> (the half-built "type-synthesis layer" of the
/// legacy emitter, now first-class) and a source <see cref="Pos"/>.</summary>
public abstract record CExpr
{
    public required CType Type { get; init; }
    public SrcPos Pos { get; init; }
    /// <summary>True for an expression that names an object. The C binder refuses a store to any other, and its address
    /// (<c>IrBuilder.Lvalues.cs</c>).</summary>
    public bool IsLValue { get; init; }
}

/// <summary>An integer constant. <see cref="Digits"/> is the target-neutral
/// numeric core — the source digits with octal normalised to decimal and the
/// suffix stripped; the backend re-adds a target suffix from <see cref="CExpr.Type"/>
/// via <see cref="ITarget.RenderIntLit"/>. <see cref="Value"/> is the folded value
/// when it fits a long (for const-expression contexts).</summary>
public sealed record LitInt(string Digits, long? Value) : CExpr;

/// <summary>A boolean literal — the Zig front-end's <c>true</c>/<c>false</c> (C has no bool
/// literal node; its <c>true</c>/<c>false</c> are <c>&lt;stdbool.h&gt;</c> macros → 1/0). The
/// backend renders it as C# <c>true</c>/<c>false</c>; its <see cref="CExpr.Type"/> is
/// <see cref="CType.Bool"/> (→ the store-normalising <c>CBool</c>, which takes a C# <c>bool</c>).</summary>
public sealed record LitBool(bool Value) : CExpr;

/// <summary>A floating constant. <see cref="Text"/> is the target-neutral decimal
/// spelling (a hex-float normalised to round-trippable decimal; a long-double
/// suffix dropped, an <c>f</c> kept); the backend emits it via
/// <see cref="ITarget.RenderFloatLit"/>.</summary>
public sealed record LitFloat(string Text) : CExpr;

/// <summary>A string literal — the raw adjacent quoted C segments (e.g.
/// <c>["\"a\\n\"", "\"b\""]</c>), NOT yet encoded. The backend decodes the C
/// escapes and emits its own representation (the C# backend: <c>Libc.L("…"u8)</c>
/// or a byte-array); keeping the IR free of target text is what lets a different
/// backend lower the same literal differently.</summary>
public sealed record LitStr(IReadOnlyList<string> Segments) : CExpr;

/// <summary>A C11 <c>char16_t</c> string literal (<c>u"…"</c>) — the raw adjacent
/// quoted segments with the <c>u</c> prefix already stripped (so each is a plain
/// <c>"…"</c> lexeme). Decays to <c>char16_t*</c> (C# <c>char*</c>). The backend
/// lowers it to a pooled, pinned <c>Libc.L16("…")</c> pointer over UTF-16 data —
/// the 16-bit-code-unit sibling of <see cref="LitStr"/>.</summary>
public sealed record LitU16Str(IReadOnlyList<string> Segments) : CExpr;

/// <summary>A C11 <c>char32_t</c> string literal (<c>U"…"</c>) — the raw adjacent
/// quoted segments with the <c>U</c> prefix already stripped. Decays to
/// <c>char32_t*</c> (C# <c>uint*</c>). The backend lowers it to a pooled, pinned
/// <c>Libc.L32("…")</c> pointer over UTF-32 data — the 32-bit-code-unit sibling of
/// <see cref="LitU16Str"/> (one code unit per Unicode scalar).</summary>
public sealed record LitU32Str(IReadOnlyList<string> Segments) : CExpr;

/// <summary>A reference to a resolved variable / parameter / function.</summary>
public sealed record VarRef(Symbol Sym) : CExpr;

/// <summary>A reference to an enumerator of a real (named) C# enum — renders as
/// <c>EnumName.Member</c>. <see cref="Symbol.ConstValue"/> carries the integer
/// value for constant-expression contexts (array bounds, case labels). An
/// enumerator of an anonymous, un-typedef'd enum has no enum type, so the builder
/// emits a plain <see cref="LitInt"/> for it instead.</summary>
public sealed record EnumConstRef(Symbol Sym) : CExpr;

/// <summary>A unary operation.</summary>
public sealed record Unary(UnOp Op, CExpr Operand) : CExpr;

/// <summary>A binary operation.</summary>
public sealed record Binary(BinOp Op, CExpr Left, CExpr Right) : CExpr
{
    /// <summary>Whether the operands are converted to their common type first (C's usual arithmetic conversions, C11
    /// 6.3.1.8), so <c>-1 &lt; sizeof(int)</c> is false. The C binder sets it for the constant evaluator; a backend
    /// reconciles the operands from their types. Not set by the zig binder: zig compares integers of different types by
    /// value.</summary>
    public bool UsualConversions { get; init; }
}

/// <summary>An assignment. <see cref="CompoundOp"/> is null for a plain
/// <c>=</c>, or the arithmetic/bitwise op for a compound assignment (<c>+=</c>).</summary>
public sealed record Assign(BinOp? CompoundOp, CExpr Target, CExpr Value) : CExpr
{
    /// <summary>The type a compound assignment computes in. C converts the target's value and the right operand as the
    /// plain operator would, and the result back to the target's type (C11 6.5.16.2p3), so <c>i *= 1.5</c> multiplies in
    /// <c>double</c>. Null when the right operand already has the target's type (zig), which is then the type.</summary>
    public CType? OpType { get; init; }

    /// <summary>The type the value is stored at. A variable's is its symbol's, which can be settled after this store was
    /// built: several places supply the result temp of a zig block, and a later one may widen it.</summary>
    public CType StoreType => Target is VarRef { Sym: { Kind: SymKind.Var } variable } ? variable.Type : Target.Type;
}

/// <summary>A function call by name (a named function or libc builtin).
/// <see cref="ParamTypes"/> is the resolved callee's fixed-parameter types (null
/// when the callee has no known signature), used by the backend to coerce each
/// argument to its parameter type — C's implicit conversion at a call, which C#
/// requires made explicit. How a particular libc name renders (e.g. printf's
/// fluent form) is the backend's decision, keyed off <see cref="Callee"/>.
/// <see cref="CalleeSym"/> is the resolved callee symbol when the call binds to a
/// user function (null for libc builtins / unresolved names); the backend emits
/// its <see cref="Symbol.TargetName"/> so a TU-local <c>static</c> renamed out of
/// the way (internal-linkage collision with an external of the same name) is
/// called under its renamed identifier rather than the raw C name.</summary>
public sealed record Call(string Callee, IReadOnlyList<CExpr> Args,
    IReadOnlyList<CType>? ParamTypes = null, Symbol? CalleeSym = null) : CExpr
{
    /// <summary>The element type of a zig allocator helper (<c>ZigAlloc.Dupe</c> and the sentinel ones), which the
    /// backend names as the helper's type argument: C# would infer it from the source slice, whose element is not the
    /// slice's (a <c>[][2]u8</c> is a slice of bytes, GH #481). Null for any other call.</summary>
    public CType? ElementArg { get; init; }
}

/// <summary>A call through a computed function-pointer expression — <c>(*fp)(x)</c>,
/// <c>tbl[i](x)</c>, <c>s.fn(x)</c>. (A call of a named function or fn-ptr
/// variable uses <see cref="Call"/> instead.) <see cref="ParamTypes"/> is the
/// function pointer's fixed-parameter types when the C binder knows them, so each
/// argument gets the same implicit conversion as at a direct call (the null
/// pointer constant <c>0</c> to a pointer parameter, GH #230); null leaves the
/// arguments as lowered (the Zig front end, which coerces them itself).</summary>
public sealed record IndirectCall(CExpr Callee, IReadOnlyList<CExpr> Args,
    IReadOnlyList<CType>? ParamTypes = null) : CExpr;

/// <summary>A cast (explicit or inserted by a coercion pass). To an integer type it converts as C does: the value modulo
/// 2^N for a type of N bits (<see cref="CType.Prim.Wrap"/>), also where a wider type carries it.</summary>
public sealed record Cast(CType Target, CExpr Operand) : CExpr
{
    /// <summary>Whether this is a C scalar compound literal (<c>(int){ 5 }</c>), which lowers to a cast and, unlike one,
    /// may stand by itself in a static's initializer.</summary>
    public bool FromLiteral { get; init; }

    /// <summary>Whether the value is known to be one of <see cref="Target"/>'s, so the conversion has nothing to cut off
    /// (zig's <c>@intCast</c>, or a sum that zig says does not overflow).</summary>
    public bool InRange { get; init; }

    /// <summary>Whether <see cref="Operand"/> is this very value, in the <c>int</c> that C# promotes a narrow type to: the
    /// cast only gives it its own type back, and is not needed where C# would promote it again. It is not needed at all where
    /// the operand has the type already, and only the zig front end wants to know that the source declares it.</summary>
    public bool UndoesPromotion { get; init; }
}

/// <summary>Zig <c>@bitCast(x)</c> — reinterpret the bit pattern of <paramref name="Operand"/>
/// as <paramref name="Target"/> (same byte size; e.g. <c>f32</c>↔<c>u32</c>). Distinct from
/// <see cref="Cast"/> (a value conversion): codegen emits
/// <c>System.Runtime.CompilerServices.Unsafe.BitCast&lt;TFrom, TTo&gt;</c>, which is AOT-clean
/// and verifies the size match. Zig-only (the C front-end never produces it); the wat backend,
/// which Zig never targets, leaves it on the default throw like <c>Slice</c>/<c>ErrorUnion</c>.</summary>
public sealed record BitCast(CType Target, CExpr Operand) : CExpr;

/// <summary>A conditional (ternary) expression <c>c ? a : b</c>. Codegen renders
/// the condition as a C# <c>bool</c> with C-truthy semantics.</summary>
public sealed record CondExpr(CExpr Cond, CExpr Then, CExpr Else) : CExpr
{
    /// <summary>Whether the chosen arm is converted to the arms' common type (C11 6.5.15p5, see
    /// <see cref="Binary.UsualConversions"/>): <c>(1 ? -1 : 0u) &gt; 0</c> is true.</summary>
    public bool UsualConversions { get; init; }
}

/// <summary>A C# switch EXPRESSION — <c>subject switch { labels =&gt; value, …, _ =&gt; value }</c>
/// — the lowering of Zig's switch-as-a-value (Milestone L). Each arm's <see cref="SwitchExprArm.Labels"/>
/// are constant patterns (rendered joined with <c>or</c>); a null-label arm is the <c>_</c> default
/// (Zig's <c>else</c>). Distinct from the <see cref="Switch"/> STATEMENT (no fall-through, yields a
/// value at the result location). Codegen self-parenthesizes (like <see cref="CondExpr"/>) and
/// coerces each arm to the result <see cref="CExpr.Type"/>. Zig-only.</summary>
public sealed record SwitchExpr(CExpr Subject, IReadOnlyList<SwitchExprArm> Arms) : CExpr;

/// <summary>One arm of a <see cref="SwitchExpr"/>: pattern <paramref name="Labels"/>
/// (null = the <c>_</c> default) yielding <paramref name="Value"/>. A label with a non-null
/// <see cref="SwitchLabel.HiExpr"/> is an inclusive range (Zig <c>lo...hi</c>) → a relational
/// pattern; a single-value label is a constant pattern.</summary>
public sealed record SwitchExprArm(IReadOnlyList<SwitchLabel>? Labels, CExpr Value);

/// <summary>An array subscript <c>base[index]</c> — an lvalue.</summary>
public sealed record Index(CExpr Base, CExpr Idx) : CExpr;

/// <summary>A struct/union member access — <c>base.field</c> (<see cref="Arrow"/>
/// false) or <c>base-&gt;field</c> (true). Both forms are legal C# in the unsafe
/// context user code lives in, so codegen emits the operator verbatim.</summary>
public sealed record Member(CExpr Base, string Field, bool Arrow) : CExpr;

/// <summary>A comma-separated expression sequence used in <c>for</c>-init /
/// <c>for</c>-update position (<c>i = 0, j = n</c>). C# has a list there too, of
/// assignments, steps and calls only.</summary>
public sealed record CommaSeq(IReadOnlyList<CExpr> Items) : CExpr;

/// <summary>The C comma operator <c>e1, e2, …, eN</c> in value context: every
/// operand is evaluated left-to-right and all but the last are discarded; the
/// value and type are the last operand's. C# has no comma operator, so codegen
/// picks a lowering by position: a statement-level comma becomes one statement
/// per operand; a value-context comma becomes a left-to-right ValueTuple whose
/// <c>.ItemN</c> picks the last (or, when a leading operand is <c>void</c> — a
/// void call or a <c>(void)x</c> discard — an immediately-invoked delegate, the
/// only form that keeps the side effects lazy inside a short-circuit).</summary>
public sealed record CommaOp(IReadOnlyList<CExpr> Items) : CExpr;

/// <summary><c>sizeof</c> — of a type (<c>sizeof(int)</c>) or, when synthesized
/// from <c>sizeof expr</c>, of the operand's type. Codegen prints C#'s
/// <c>sizeof(T)</c> for a scalar/struct, or <c>count * sizeof(elem)</c> for an
/// array (which lowered to a pointer, so C#'s <c>sizeof</c> would be wrong).</summary>
public sealed record SizeOfExpr(CType Of) : CExpr;

/// <summary><c>offsetof(T, member-designator)</c> — the byte offset of the member
/// within struct/union <paramref name="StructType"/>. Codegen computes it via the
/// address-through-a-null-pointer idiom (<c>(nint)&amp;((T*)null)-&gt;m</c>), so it
/// respects the real .NET blittable layout (alignment included).
/// <see cref="Path"/> is the designator as segments — one field name in the
/// common case, or a dotted walk into nested members (C99 7.17:
/// <c>offsetof(struct S, value.type.f)</c>, chibi's <c>sexp_offsetof</c>).
/// <see cref="MemberType"/> is the FINAL member's declared type (null if the
/// struct/field isn't modelled) — a neutral fact from which the backend decides
/// rendering: an array member that lowers to a C# <c>fixed</c> buffer already
/// evaluates to its own address, so the backend omits the <c>&amp;</c> (taking it
/// would be CS0211).</summary>
public sealed record OffsetOf(CType StructType, IReadOnlyList<string> Path, CType? MemberType) : CExpr;

/// <summary>A positional struct/union aggregate initializer — lowered from
/// <c>struct Point p = {3, 4}</c>. Codegen emits a C# object initializer
/// <c>new Point { x = 3, y = 4 }</c>; <see cref="Members"/> pairs each supplied
/// field (in declaration order) with its value. Fields the brace list doesn't
/// reach are omitted, so they take C#'s zero default — exactly C's partial-init
/// rule. A nested brace over a struct/union-typed field is itself a
/// <see cref="StructInit"/>.</summary>
public sealed record StructInit(IReadOnlyList<FieldInit> Members) : CExpr;

/// <summary>The contents of an ARRAY-typed struct/union member inside a
/// <see cref="StructInit"/> (<c>struct S s = {{1, 2}, 3};</c>'s <c>{1, 2}</c>): the
/// leading flat elements in memory order (a multi-dimensional member flattens), each of
/// <see cref="Element"/> type; the rest of the member zero-fills. Its
/// <see cref="CExpr.Type"/> is the member's array type. An array member is inline
/// storage the backend can't assign in an object initializer, so it renders through
/// the struct's init helper rather than as a value of its own. A zig literal may also
/// give the member an array that lives somewhere, an ordinary expression of array type,
/// whose elements the helper copies.</summary>
public sealed record ArrayValue(CType Element, IReadOnlyList<CExpr> Elems) : CExpr;

/// <summary>One member of a <see cref="StructInit"/>: the field name, its
/// declared <see cref="FieldType"/> (so codegen coerces the value as C would at
/// the store), and the value expression.</summary>
public readonly record struct FieldInit(string Name, CType FieldType, CExpr Value);

/// <summary>An array aggregate as a value — a C99 array compound literal
/// (<c>(int[]){1,2,3}</c>) or any array initializer. Codegen lowers it to a C#
/// <c>stackalloc T[]{ … }</c>, valid in initializer position (a stackalloc can't
/// escape to a pointer elsewhere in C#). <see cref="Elems"/> is the dense element
/// list the builder already computed (designators resolved, dimensions
/// zero-filled).</summary>
public sealed record StackArray(CType Element, IReadOnlyList<CExpr> Elems) : CExpr;

/// <summary>A file-scope / static-local array's backing store — a pinned, rooted
/// managed array exposed as a stable <c>T*</c> (the <c>Libc.GlobalArray*</c>
/// helpers). Unlike <see cref="StackArray"/> (a block-local <c>stackalloc</c>),
/// this persists for the program lifetime. <see cref="Elems"/> is the dense
/// initializer (null for a zeroed array, where <see cref="Count"/> gives the
/// length). Codegen picks the helper by element kind: a pointer / function-pointer
/// element can't be a C# generic type argument, so it round-trips through a pinned
/// <c>nint[]</c> reinterpreted as <c>T**</c>.</summary>
public sealed record PinnedArray(CType Element, IReadOnlyList<CExpr>? Elems, CExpr? Count) : CExpr;

/// <summary>A Zig array-by-value return (the Milestone K "array-by-value return" cut, made
/// sound). A function returning a fixed array <c>[N]T</c> decays its return type to <c>T*</c> in
/// the emitted C# signature, but <c>return t;</c> of a <c>stackalloc</c>'d array local would hand
/// back a pointer into the callee's dead frame (a dangling pointer) — yet Zig arrays are VALUE
/// types, so the caller must receive a copy that outlives the call. Codegen copies the
/// <see cref="Count"/> elements of <see cref="Source"/> (a <c>T*</c>) into a heap-owned buffer and
/// returns the pointer (<c>ZigAlloc.CopyArrayResult&lt;T&gt;(src, n)</c>). <see cref="Element"/> is
/// the element type. <see cref="CExpr.Type"/> is the array type, so the return coercion is a no-op.
/// V1: the buffer is NOT freed (leaked — sound values, unfreed); a caller-allocated result pointer
/// (sret) would avoid the leak but rewrites the call ABI. Zig-lowering / C#-target only (the C
/// front-end never produces it; the wat backend, which Zig never targets, leaves it on the
/// default throw like <c>SliceNew</c>).</summary>
public sealed record ArrayByValReturn(CExpr Source, CType Element, int Count) : CExpr;

/// <summary>A curated <c>std.mem</c> helper or <c>@memcpy</c>/<c>@memset</c> mem-builtin, rendered
/// as <c>ZigMem.{Method}&lt;{Element}&gt;(args)</c> (the runtime <see cref="Libc.ZigMem"/> class,
/// auto-spliced like <see cref="Libc.ZigAlloc"/>). The BACKEND supplies the C# element-type name
/// from <see cref="Element"/> (the frontend renders no C# types) — the same shape
/// <see cref="AllocCall"/> / <see cref="ArrayByValReturn"/> use for their generic runtime calls.
/// One node covers <c>eql</c> (→ <see cref="CExpr.Type"/> <c>bool</c>), <c>copyForwards</c> /
/// <c>@memcpy</c> / <c>@memset</c> (→ <c>void</c>), and <c>span</c> (→ a <c>[]const T</c> slice).
/// Zig-lowering / C#-target only (the C front-end never produces it; the wat backend, which Zig
/// never targets, leaves it on the default throw like <see cref="SliceNew"/>).</summary>
public sealed record ZigMemCall(string Method, CType Element, IReadOnlyList<CExpr> Args) : CExpr;

/// <summary>A curated <c>std.ArrayList(T)</c> member call (wall-plan W0), rendered as
/// <c>{Recv}.{Method}(args)</c> — an INSTANCE method on the runtime <c>ZigList&lt;T&gt;</c>
/// value type, so calling it on an lvalue receiver mutates the list in place (zig's
/// <c>*Self</c> methods on an addressable list). The generic element type rides the
/// receiver's <c>ZigList&lt;T&gt;</c> C# type — no explicit type argument at the call site.
/// One node covers <c>append</c>/<c>appendSlice</c> (→ <see cref="CExpr.Type"/>
/// <c>ErrorUnion(void)</c>, the OOM code appended by the lowering as a trailing arg),
/// <c>pop</c> (→ <c>Optional(T)</c>), and <c>deinit</c>/<c>clearRetainingCapacity</c>
/// (→ <c>void</c>). Zig-lowering / C#-target only (the C front-end never produces it; the
/// wat backend, which Zig never targets, leaves it on the default throw like
/// <see cref="ZigMemCall"/>).</summary>
public sealed record ZigListCall(CExpr Recv, string Method, IReadOnlyList<CExpr> Args) : CExpr;

/// <summary>The stack-value replacement for a promoted <c>malloc</c> — the
/// malloc→stack peephole rewrites <c>T* p = (T*)malloc(sizeof(T))</c> (used only
/// via <c>-&gt;</c> and freed, never escaping) to <c>T p = new T()</c>. Codegen
/// emits <c>new T()</c> (a zero-initialized struct value).</summary>
public sealed record StackNew(CType StructType) : CExpr;

/// <summary>A C23 empty initializer (<c>{}</c> / <c>(T){}</c>) — a zero value of
/// the carried <see cref="CExpr.Type"/>. Codegen emits <c>default(T)</c>, which
/// zero-fills a scalar, pointer, struct, or union uniformly.</summary>
public sealed record DefaultLit : CExpr;

/// <summary><c>va_arg(ap, T)</c> — pull the next variadic argument of type
/// <see cref="Target"/> from the <see cref="Ap"/> cursor. Codegen lowers it to the
/// matching <c>VaList</c> accessor (<c>(T)ap.Next()</c>, or <c>(T)ap.NextPtr()</c>
/// for a pointer target). Special syntax — its second operand is a type — so it's
/// a dedicated node rather than an ordinary call.</summary>
public sealed record VaArgGet(CExpr Ap, CType Target) : CExpr;

/// <summary>A parenthesized sub-expression — kept so codegen can preserve
/// explicit grouping (precedence-driven parens come later).</summary>
public sealed record Paren(CExpr Inner) : CExpr;

/// <summary>A deferred Zig <c>comptime EXPR</c> value (Milestone T). The inner expression
/// must evaluate to a compile-time constant; the result is spliced into <see cref="Resolved"/>
/// by a post-pass that runs AFTER every function body is lowered — so a <c>comptime fib(10)</c>
/// can interpret its callee, whose body may be defined later or be a forward reference.
/// The backend forwards transparently to <see cref="Resolved"/> (a <see cref="LitInt"/> /
/// <see cref="LitFloat"/> / <see cref="LitBool"/> / aggregate literal). A mutable property —
/// the node is shared by reference in the IR, so resolving it in place patches every use.</summary>
public sealed record ComptimeFold(CExpr Inner) : CExpr
{
    public CExpr? Resolved { get; set; }

    /// <summary>A reference to a comptime AGGREGATE variable (the Zig comptime engine's E3): the
    /// interpreter reads <see cref="CExpr"/> <see cref="Inner"/>, the variable's CURRENT value (so a comptime
    /// method call mutates it in place), while <see cref="Resolved"/> is the snapshot taken where the
    /// reference was lowered, which is what a runtime use renders.</summary>
    public bool Live { get; init; }
}

/// <summary>The null pointer constant (C23 <c>nullptr</c>). A typed node rather
/// than a literal so the backend spells it per target (the C# backend: <c>null</c>).</summary>
public sealed record NullPtr : CExpr;

/// <summary>A Zig <c>a orelse b</c> over a VALUE optional (<c>?T</c> → C# <c>T?</c>):
/// lowers to C#'s null-coalescing <c>a ?? b</c> — single-evaluation of the left, lazy
/// right, exactly Zig's <c>orelse</c> semantics. (An optional-POINTER <c>orelse</c> uses
/// a <see cref="CondExpr"/> instead — C# <c>??</c> doesn't apply to pointer types.) The whole may be
/// an optional too, or hold another number or slice than <paramref name="Left"/> does, which is then
/// converted. The C front-end never produces this; it is a Zig-lowering / C#-target construct.</summary>
public sealed record NullCoalesce(CExpr Left, CExpr Right) : CExpr;

/// <summary>A Zig <c>return e;</c> in a <c>!T</c> function, lowered to a success error
/// union — <c>ErrUnion&lt;T&gt;.Ok(payload)</c>. <see cref="Payload"/> is null for a
/// <c>!void</c> success (<c>return;</c> / fall-off → <c>ErrUnion&lt;Unit&gt;.Ok(default)</c>).
/// <see cref="CExpr.Type"/> is the <see cref="CType.ErrorUnion"/> the function returns, so
/// the backend reads the payload type from it. The C front-end never produces this; it is a
/// Zig-lowering / C#-target construct (Milestone B2).</summary>
public sealed record ErrUnionOk(CExpr? Payload) : CExpr;

/// <summary>A Zig <c>return error.Foo;</c> (or <c>return e;</c> of a runtime error VALUE — a
/// <c>catch |e|</c> capture), lowered to an error error union — <c>ErrUnion&lt;T&gt;.Err(code)</c>.
/// <see cref="Code"/> is the error's code in the flat global error set: a constant literal for a
/// named error, or any <see cref="CType.ErrorSet"/>-typed expression for a value. <see cref="CExpr.Type"/>
/// is the <see cref="CType.ErrorUnion"/> the function returns. Zig-lowering / C#-target only.</summary>
public sealed record ErrUnionErr(CExpr Code) : CExpr;

/// <summary>A Zig <c>try e</c> — unwrap the payload of the error union <see cref="Inner"/>,
/// or propagate its error by throwing <c>ZigErrorReturn</c> (caught at the enclosing
/// function's emitted boundary). Lowers to <c>ErrUnion.Try(inner)</c>; <see cref="CExpr.Type"/>
/// is the unwrapped payload type. The early-return-out-of-an-expression construct, modeled on
/// the <c>setjmp</c> lowering. Zig-lowering / C#-target only (Milestone B2).</summary>
public sealed record ZigTry(CExpr Inner) : CExpr;

/// <summary>A Zig <c>u catch fallback</c> — the payload of the error union
/// <see cref="Union"/> on success, else <see cref="Fallback"/> (no propagation). Lowers to
/// <c>ErrUnion.Catch(union, fallback)</c> where <see cref="CExpr.Type"/> is the payload type. The
/// lowering only builds that when <see cref="Fallback"/> is side-effect-free, so the eager
/// helper matches Zig's lazy semantics. Where the type is an optional, or another number or slice,
/// it lowers to <c>ErrUnion.OrNull(union) ?? fallback</c>, which is lazy.
/// Zig-lowering / C#-target only (Milestone B2).</summary>
public sealed record ZigCatch(CExpr Union, CExpr Fallback) : CExpr;

/// <summary>A Zig slice value constructed from a <c>{ ptr, len }</c> pair — the result of an
/// array→slice coercion (a string literal / <c>[N]T</c>) or the slicing operator
/// <c>a[lo..hi]</c>. Lowers to <c>new Slice&lt;T&gt;(ptr, len)</c> (or <c>ConstSlice&lt;T&gt;</c>
/// when <see cref="Const"/>). <see cref="Ptr"/> renders to a <c>T*</c>, <see cref="Len"/> to the
/// element count (a <c>ulong</c>); <see cref="Element"/> is the unqualified element type.
/// <see cref="CExpr.Type"/> is the <see cref="CType.Slice"/> produced. The C front-end never
/// produces this; it is a Zig-lowering / C#-target construct (Milestone E).</summary>
public sealed record SliceNew(CExpr Ptr, CExpr Len, CType Element, bool Const) : CExpr;

/// <summary>A Zig allocator <c>a.alloc(T, n)</c> (Milestone F). <see cref="Element"/> is the
/// element type <c>T</c>, <see cref="Count"/> the element count <c>n</c>, <see cref="OomCode"/>
/// the <c>error.OutOfMemory</c> code returned on a failed allocation. <see cref="CExpr.Type"/>
/// is <c>ErrorUnion(Slice(Element))</c> — matching Zig's <c>Error![]T</c> — so it composes with
/// <c>try</c>/<c>catch</c>. <see cref="Receiver"/> null = the DEVIRTUALIZED C-heap default →
/// <c>ZigAlloc.AllocCHeap&lt;T&gt;(n, oom)</c> (a direct <c>Libc.malloc</c>, no vtable); non-null
/// = an opaque/runtime allocator → <c>recv.Alloc&lt;T&gt;(n, oom)</c> (the indirect vtable
/// dispatch inside the runtime <c>Allocator</c>). <see cref="FbaCtx"/> non-null ⇒ a FBA-SITE
/// devirtualization (Milestone U): a provable <c>fba.allocator()</c> result → a direct
/// <c>ZigAlloc.AllocFba&lt;T&gt;(&amp;fba, n, oom)</c> (the <c>&amp;fba</c> context, no vtable);
/// it takes precedence over <see cref="Receiver"/>. Zig-lowering / C#-target only.</summary>
public sealed record AllocCall(CExpr? Receiver, CType Element, CExpr Count, int OomCode, CExpr? FbaCtx = null) : CExpr;

/// <summary>A Zig allocator <c>a.free(slice)</c> (Milestone F). <see cref="SliceExpr"/> is the
/// slice to free, <see cref="Element"/> its element type. <see cref="Receiver"/> null = the
/// DEVIRTUALIZED C-heap default → <c>ZigAlloc.FreeCHeap&lt;T&gt;(slice)</c> (a direct
/// <c>Libc.free</c>); non-null = an opaque/runtime allocator → <c>recv.Free&lt;T&gt;(slice)</c>
/// (indirect). <see cref="FbaCtx"/> non-null ⇒ FBA-site devirt (Milestone U) →
/// <c>ZigAlloc.FreeFba&lt;T&gt;(&amp;fba, slice)</c>, precedence over <see cref="Receiver"/>.
/// <see cref="CExpr.Type"/> is <c>void</c>. Zig-lowering / C#-target only.</summary>
public sealed record FreeCall(CExpr? Receiver, CExpr SliceExpr, CType Element, CExpr? FbaCtx = null) : CExpr;

/// <summary>A Zig allocator <c>a.create(T)</c> (Milestone U) — single-object allocation,
/// Zig's <c>Error!*T</c>. <see cref="Element"/> is <c>T</c>, <see cref="OomCode"/> the
/// <c>error.OutOfMemory</c> code. <see cref="CExpr.Type"/> is <c>ErrorUnion(Pointer(Element))</c>,
/// so it composes with <c>try</c> (which casts the unwrapped <c>nint</c> back to <c>T*</c>).
/// The runtime carrier is <c>ErrUnion&lt;nint&gt;</c>: a pointer cannot be an <c>ErrUnion&lt;T&gt;</c>
/// generic argument, so the address rides as an <c>nint</c>. <see cref="Receiver"/> null = the
/// DEVIRTUALIZED C-heap default → <c>ZigAlloc.CreateCHeap&lt;T&gt;(oom)</c>; non-null = an
/// opaque/runtime allocator → <c>recv.Create&lt;T&gt;(oom)</c>. <see cref="FbaCtx"/> non-null ⇒
/// FBA-site devirt (Milestone U) → <c>ZigAlloc.CreateFba&lt;T&gt;(&amp;fba, oom)</c>, precedence
/// over <see cref="Receiver"/>. Zig-lowering / C#-target only.</summary>
public sealed record CreateCall(CExpr? Receiver, CType Element, int OomCode, CExpr? FbaCtx = null) : CExpr;

/// <summary>A Zig allocator <c>a.destroy(p)</c> (Milestone U) — free a single object from
/// <see cref="CreateCall"/>. <see cref="Ptr"/> is the <c>*T</c> to free, <see cref="Element"/> its
/// pointee type (the byte size at free). <see cref="Receiver"/> null = the DEVIRTUALIZED C-heap
/// default → <c>ZigAlloc.DestroyCHeap&lt;T&gt;(p)</c> (a direct <c>Libc.free</c>); non-null = an
/// opaque/runtime allocator → <c>recv.Destroy&lt;T&gt;(p)</c>. <see cref="FbaCtx"/> non-null ⇒
/// FBA-site devirt (Milestone U) → <c>ZigAlloc.DestroyFba&lt;T&gt;(&amp;fba, p)</c>, precedence
/// over <see cref="Receiver"/>. <see cref="CExpr.Type"/> is <c>void</c>. Zig-lowering / C#-target only.</summary>
public sealed record DestroyCall(CExpr? Receiver, CExpr Ptr, CType Element, CExpr? FbaCtx = null) : CExpr;

/// <summary>A Zig allocator <c>a.realloc(slice, n)</c> (Milestone U) — grow/shrink a slice (may
/// move), Zig's <c>Error![]T</c>. <see cref="OldSlice"/> is the existing slice, <see cref="Element"/>
/// its element type, <see cref="NewCount"/> the new element count, <see cref="OomCode"/> the
/// <c>error.OutOfMemory</c> code. <see cref="CExpr.Type"/> is <c>ErrorUnion(Slice(Element))</c> (so it
/// composes with <c>try</c>/<c>catch</c>, like <see cref="AllocCall"/>). The devirt fork mirrors
/// <see cref="AllocCall"/>: <see cref="FbaCtx"/> non-null ⇒ FBA-devirt (<c>ZigAlloc.ReallocFba</c>);
/// else <see cref="Receiver"/> null ⇒ C-heap-devirt (<c>ZigAlloc.ReallocCHeap</c>, a direct
/// <c>Libc.realloc</c>), non-null ⇒ indirect (<c>recv.Realloc</c>). <see cref="Terminated"/>: the slice is a
/// <c>[:s]T</c>, which owns one element past its length. Zig-lowering / C#-target only.</summary>
public sealed record ReallocCall(CExpr? Receiver, CExpr OldSlice, CType Element, CExpr NewCount, int OomCode, CExpr? FbaCtx = null, bool Terminated = false) : CExpr;

/// <summary>A Zig allocator <c>a.resize(slice, n)</c> — in-place resize (no move), Zig's <c>bool</c>.
/// <see cref="OldSlice"/> is the existing slice, <see cref="Element"/> its element type,
/// <see cref="NewCount"/> the new element count. <see cref="CExpr.Type"/> is <c>_Bool</c> (the
/// runtime <c>CBool</c>). The fork mirrors <see cref="ReallocCall"/>: <see cref="FbaCtx"/> non-null ⇒
/// FBA-devirt (<c>ZigAlloc.ResizeFba</c>); else <see cref="Receiver"/> non-null ⇒ indirect vtable
/// dispatch (<c>recv.Resize</c>, whose answer is whatever the runtime allocator's <c>resize</c> fn
/// gives — deterministic for dotcc's own allocators). Both null (the C-heap <em>devirt</em> path)
/// never reaches here: an in-place page/<c>malloc_usable_size</c> result would diverge from the
/// oracle, so that one case stays a loud deferred error at lowering (use <c>.realloc</c>).
/// <see cref="Terminated"/> is <see cref="ReallocCall"/>'s. Zig-lowering / C#-target only.</summary>
public sealed record ResizeCall(CExpr? Receiver, CExpr OldSlice, CType Element, CExpr NewCount, CExpr? FbaCtx = null, bool Terminated = false) : CExpr;

/// <summary>A Zig allocator <c>a.remap(slice, n)</c> — resize-possibly-moving, Zig's <c>?[]T</c>
/// (the resized slice, or null when it can't be honored). <see cref="CExpr.Type"/> is
/// <c>Optional(Slice(Element))</c>. Same fork as <see cref="ResizeCall"/>: <see cref="FbaCtx"/>
/// non-null ⇒ FBA-devirt (<c>ZigAlloc.RemapFba</c>, same pointer since an FBA never moves);
/// <see cref="Receiver"/> non-null ⇒ indirect (<c>recv.Remap</c>); the C-heap devirt path (both
/// null) stays a loud deferred error at lowering. <see cref="Terminated"/> is <see cref="ReallocCall"/>'s.
/// Zig-lowering / C#-target only.</summary>
public sealed record RemapCall(CExpr? Receiver, CExpr OldSlice, CType Element, CExpr NewCount, CExpr? FbaCtx = null, bool Terminated = false) : CExpr;

/// <summary>A Zig tuple literal <c>.{ a, b, … }</c> (Milestone G), at a tuple sink or with an
/// inferred type. <see cref="Elements"/> are the positional element expressions in order;
/// <see cref="TupleType"/> is the <see cref="CType.Tuple"/> produced (and <see cref="CExpr.Type"/>).
/// The C# backend renders it <c>new System.ValueTuple&lt;T1, …&gt;(e1, …)</c>, coercing each element
/// to its declared element type. Zig-lowering / C#-target only.</summary>
public sealed record TupleNew(IReadOnlyList<CExpr> Elements, CType TupleType) : CExpr;

/// <summary>A Zig tuple index <c>t[N]</c> with a literal <c>N</c> (Milestone G) → the Nth element
/// (zero-based). The C# backend renders it <c><see cref="Tuple"/>.Item{Index+1}</c>;
/// <see cref="Element"/> is the element type (and <see cref="CExpr.Type"/>). Used both for an
/// explicit <c>t[N]</c> and for the per-binder reads a destructure desugars into. Zig-lowering /
/// C#-target only.</summary>
public sealed record TupleIndex(CExpr Tuple, int Index, CType Element) : CExpr;

/// <summary>A bare identifier the binder left unresolved — a runtime/library symbol
/// surfaced by name (the <c>&lt;complex.h&gt;</c> imaginary unit), or an
/// incremental-growth safety net for a name not in any header. Carries the RAW
/// source name; the backend escapes it for emission. (Replaces the old verbatim-C#
/// <c>Raw</c> escape hatch — the IR no longer carries output-language text.)</summary>
public sealed record NameRef(string RawName) : CExpr;

/// <summary>An expression in which the front end has reported an error. Binding goes on with it to find the other errors of the
/// program, and says nothing more about this one. No back end sees it.</summary>
public sealed record ErrorExpr : CExpr;

// ---- statements ---------------------------------------------------------

/// <summary>Base of the statement IR.</summary>
public abstract record CStmt
{
    public SrcPos Pos { get; init; }
}

/// <summary>A brace block with its own lexical scope.</summary>
public sealed record Block(IReadOnlyList<CStmt> Stmts) : CStmt;

/// <summary>A flat statement sequence WITHOUT scope braces — one C statement that
/// lowers to several target statements sharing the enclosing scope. Produced by a
/// multi-declarator declaration whose items need different stmt kinds
/// (<c>char *str=NULL, numbuf[LEN];</c> → a <see cref="DeclStmt"/> + an
/// <see cref="ArrayDecl"/>); a <see cref="Block"/> would wrongly scope the names.</summary>
public sealed record Seq(IReadOnlyList<CStmt> Stmts) : CStmt;

/// <summary>One or more local declarations from a single declaration statement
/// (<c>int a = 0, b;</c>).</summary>
public sealed record DeclStmt(IReadOnlyList<LocalDecl> Decls) : CStmt
{
    /// <summary>Set when the C23 <c>[[maybe_unused]]</c> attribute prefixed this
    /// block-scope declaration. The C# backend brackets the emitted local(s) with
    /// <c>#pragma warning disable / restore CS0168</c> (declared, never used) +
    /// <c>CS0219</c> (assigned, never used) — the faithful lowering of C's "don't
    /// warn if this stays unused". An init-only flag (default <c>false</c>) so the
    /// many <c>new DeclStmt(…)</c> temp sites are untouched and rewrite passes that
    /// re-emit with <c>with { … }</c> preserve it. No counterpart on a
    /// function/file-scope declaration — C# never warns on an unused
    /// <c>internal</c>/<c>public</c> member, so <c>[[maybe_unused]]</c> there is a
    /// genuine no-op.</summary>
    public bool MaybeUnused { get; init; }
}

/// <summary>An expression used for its side effects (<c>a = b;</c>, <c>f();</c>).</summary>
public sealed record ExprStmt(CExpr Expr) : CStmt
{
    /// <summary>The expression. Settable for a binder that lowers a store before the type of what it fills is settled: every
    /// <c>break :blk v</c> of a zig block stores into one temp, and the last of them may still change its type.</summary>
    public CExpr Expr { get; set; } = Expr;
}

public sealed record If(CExpr Cond, CStmt Then, CStmt? Else) : CStmt;
public sealed record While(CExpr Cond, CStmt Body) : CStmt;
public sealed record DoWhile(CStmt Body, CExpr Cond) : CStmt;

/// <summary>A C <c>for</c>. <see cref="Init"/> is an ExprStmt or any declaration a
/// block may hold (or null); <see cref="Cond"/>/<see cref="Post"/> are optional.</summary>
public sealed record For(CStmt? Init, CExpr? Cond, CExpr? Post, CStmt Body) : CStmt;

public sealed record Return(CExpr? Value) : CStmt;
public sealed record Break : CStmt;
public sealed record Continue : CStmt;

/// <summary>A <c>goto label;</c>. <see cref="Label"/> is the RAW C label name; the
/// backend escapes it for emission (C# keyword collisions).</summary>
public sealed record Goto(string Label) : CStmt;

/// <summary>A labeled statement <c>name: body</c> (<see cref="Name"/> is the RAW C
/// label name; the backend escapes it for emission).</summary>
public sealed record Labeled(string Name, CStmt Body) : CStmt;

/// <summary>A call of <c>setjmp</c> with the buffer <see cref="Env"/>, as the place in its function where control comes back: right
/// before the statement that follows, which reads what <c>setjmp</c> returns from <see cref="Value"/>. The C binder makes these, and
/// <see cref="SetjmpRegions"/> makes <see cref="SetjmpRegion"/>s of them before a back end sees the function.</summary>
public sealed record SetjmpPoint(CExpr Env, Symbol Value) : CStmt;

/// <summary>Statements that start over when a <c>longjmp</c> comes back to a <c>setjmp</c> of this call of the function, whose number
/// <see cref="Frame"/> holds. <see cref="Value"/> has what it passed then. The region is the one behind the <c>setjmp</c> of the number
/// <see cref="Number"/>, and any other <c>longjmp</c> passes it by; or <see cref="Point"/> gets the number of the <c>setjmp</c>, and
/// <see cref="Body"/> goes there (<see cref="SetjmpRegions"/>).
/// <code>
///   __setjmp_1:
///   try { Body }
///   catch (longjmp to this Frame, and to the setjmp of this Number) { Value = …; goto __setjmp_1; }
/// </code></summary>
public sealed record SetjmpRegion(int Number, Symbol Frame, Symbol Value, Symbol? Point, Block Body) : CStmt;

/// <summary>A Zig <c>defer</c> / <c>errdefer</c>-guarded region (Milestone H). Produced
/// by <c>ZigLowering</c>'s block restructuring: each <c>defer</c>/<c>errdefer</c> wraps the
/// statements that follow it within its block, so nesting in lexical order yields Zig's LIFO
/// cleanup. The C# backend renders it via the try-precedent of <see cref="SetjmpRegion"/>:
/// <c>defer</c> (<see cref="OnErrorOnly"/> = false) → <c>try { Body } finally { Cleanup }</c>
/// (the finally fires on EVERY exit — fall-through, return, break, continue, throw);
/// <c>errdefer</c> (<see cref="OnErrorOnly"/> = true) → <c>try { Body } catch (ZigErrorReturn)
/// { Cleanup; throw; }</c> (fires only on the propagating-error path, then re-throws to the
/// enclosing <c>!T</c> boundary that converts it to an <c>Err</c> return).</summary>
public sealed record DeferGuard(CStmt Body, CStmt Cleanup, bool OnErrorOnly) : CStmt;

/// <summary>An unconditional <c>throw new ZigErrorReturn(Code);</c> (Milestone H). A Zig
/// <c>return error.X;</c> normally lowers to a DIRECT <see cref="ErrUnionErr"/> return, but a
/// C# <c>catch</c> can't observe a direct return — so when the enclosing function carries an
/// <c>errdefer</c>, the error return is routed through this throw instead, so it propagates
/// through the errdefer <c>catch</c>(es) on the stack (and the <c>!T</c> boundary catch still
/// converts it back to an <c>Err</c>). Flow-terminating, like a C# <c>throw</c>. <see cref="Code"/>
/// is a constant literal or a runtime error value, exactly as for <see cref="ErrUnionErr"/>.</summary>
public sealed record ZigErrorThrow(CExpr Code) : CStmt;

/// <summary>A C <c>switch (Subject) { … }</c>, lowered to a C# switch. The body is
/// pre-grouped into <see cref="Sections"/> (the grammar parses <c>case E:</c> /
/// <c>default:</c> as statement-level labels, so the builder flattens and groups them;
/// a switch with a label inside another statement is a computed jump instead, whose
/// sections are one <c>goto</c> each). C lets a section fall into the next; C#
/// forbids implicit fall-through (CS0163) and a final case falling out (CS8070),
/// so codegen inserts the explicit jump C performs (<c>goto case</c> /
/// <c>goto default</c> / a trailing <c>break</c>) on any section that doesn't
/// already end control flow.</summary>
public sealed record Switch(CExpr Subject, IReadOnlyList<SwitchSection> Sections) : CStmt;

/// <summary>One case section: its (stacked) labels and the statements that follow
/// up to the next label.</summary>
public sealed record SwitchSection(IReadOnlyList<SwitchLabel> Labels, IReadOnlyList<CStmt> Body);

/// <summary>A C23 <c>[[fallthrough]];</c> marker (opt-in <c>-Wimplicit-fallthrough</c>).
/// dotcc's switch lowering already synthesizes C's implicit fall-through jump, so the
/// attribute carries NO codegen — this node exists only so <see cref="IrBuilder.BuildSwitch"/>
/// can tell an intentional fall-through from an accidental one and suppress the warning on the
/// former. Emits nothing (both backends) and does NOT terminate control flow, so the
/// synthesized <c>goto case</c> is still appended after it.</summary>
public sealed record FallthroughMarker : CStmt;

/// <summary>A <c>case E:</c> (<see cref="CaseExpr"/> set) or <c>default:</c>
/// (null) label. The case expression must be a constant per C# rules — an integer
/// literal, or an enumerator which codegen decays to <c>(int)EnumName.Member</c>
/// (still a constant), matching the int-decayed switch subject. When
/// <paramref name="HiExpr"/> is non-null the label is an INCLUSIVE range
/// <c>[CaseExpr, HiExpr]</c> (Zig <c>lo...hi</c>), rendered as a C# relational
/// pattern <c>>= lo and &lt;= hi</c> (both bounds comptime-known constants). Zig-only;
/// the C front-end never sets it (positional <c>new SwitchLabel(expr)</c> keeps it null).</summary>
public readonly record struct SwitchLabel(CExpr? CaseExpr, CExpr? HiExpr = null);

/// <summary>The shape of the statement IR, for passes that look through it.</summary>
internal static class StmtTree
{
    /// <summary>The statements directly inside <paramref name="s"/>, in source order.</summary>
    internal static IEnumerable<CStmt> SubStatements(this CStmt s) => s switch
    {
        Block b => b.Stmts,
        Seq q => q.Stmts,
        If f => f.Else is { } els ? [f.Then, els] : [f.Then],
        While w => [w.Body],
        DoWhile dw => [dw.Body],
        For fr => [fr.Body],
        Labeled l => [l.Body],
        Switch sw => sw.Sections.SelectMany(section => section.Body),
        SetjmpRegion r => [r.Body],
        DeferGuard dg => [dg.Body, dg.Cleanup],
        _ => [],
    };

    /// <summary>Turn the <c>break</c>s and <c>continue</c>s that are <paramref name="s"/>'s own into gotos: the body of a loop
    /// or a <c>switch</c> that is being lowered, or a part that leaves one. A null <paramref name="continueLabel"/> keeps
    /// <c>continue</c> (for what leaves a switch but not its loop). A nested loop keeps both, a nested switch keeps its
    /// <c>break</c>.</summary>
    internal static CStmt RetargetJumps(this CStmt s, string breakLabel, string? continueLabel)
    {
        CStmt Walk(CStmt st, bool inSwitch) => st switch
        {
            Break when !inSwitch => new Goto(breakLabel) { Pos = st.Pos },
            Continue when continueLabel is not null => new Goto(continueLabel) { Pos = st.Pos },
            Block b => b with { Stmts = b.Stmts.Select(x => Walk(x, inSwitch)).ToList() },
            Seq q => q with { Stmts = q.Stmts.Select(x => Walk(x, inSwitch)).ToList() },
            Labeled l => l with { Body = Walk(l.Body, inSwitch) },
            If f => f with { Then = Walk(f.Then, inSwitch), Else = f.Else is { } e ? Walk(e, inSwitch) : null },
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

    /// <summary><paramref name="s"/> with an empty statement in place of each <see cref="FallthroughMarker"/>.</summary>
    internal static CStmt WithoutFallthroughMarkers(this CStmt s) => s switch
    {
        FallthroughMarker => new Block([]) { Pos = s.Pos },
        Block b => b with { Stmts = b.Stmts.Select(WithoutFallthroughMarkers).ToList() },
        Seq q => q with { Stmts = q.Stmts.Select(WithoutFallthroughMarkers).ToList() },
        Labeled l => l with { Body = l.Body.WithoutFallthroughMarkers() },
        If f => f with { Then = f.Then.WithoutFallthroughMarkers(), Else = f.Else?.WithoutFallthroughMarkers() },
        While w => w with { Body = w.Body.WithoutFallthroughMarkers() },
        DoWhile dw => dw with { Body = dw.Body.WithoutFallthroughMarkers() },
        For fr => fr with { Body = fr.Body.WithoutFallthroughMarkers() },
        Switch sw => sw with
        {
            Sections = sw.Sections.Select(sec => sec with { Body = sec.Body.Select(WithoutFallthroughMarkers).ToList() }).ToList(),
        },
        _ => s,
    };

    /// <summary>Visit every expression in <paramref name="s"/>, nested ones included: the wat
    /// backend's frame layout looks ahead at a function's calls with it, and GotoScopeNormalizer
    /// asks which locals a statement names. An <see cref="ArrayDecl.CountExpr"/> is not visited.
    /// <paramref name="unknown"/> is called for a node the walk does not look into (the Zig-only
    /// ones, a backend's own statements), which may hold anything.</summary>
    internal static void ForEachExpr(CStmt s, Action<CExpr> visit, Action? unknown = null)
    {
        void E(CExpr? e) => VisitExpr(e, visit, unknown);
        void Init(CExpr? init)
        {
            if (init is DefaultLit) { return; }
            if (init is StructInit si) { foreach (var m in si.Members) { Init(m.Value); } }
            else if (init is ArrayValue av) { foreach (var x in av.Elems) { Init(x); } }
            else { E(init); }
        }
        void S(CStmt? st)
        {
            switch (st)
            {
                case null: break;
                case Block b: foreach (var x in b.Stmts) { S(x); } break;
                case Seq q: foreach (var x in q.Stmts) { S(x); } break;
                // A declaration's own brace initializer is stored into the declared object's slot,
                // so only what is inside it is looked at.
                case DeclStmt d: foreach (var ld in d.Decls) { Init(ld.Init); } break;
                case ArrayDecl ad: if (ad.Inits is { } inits) { foreach (var x in inits) { Init(x); } } break;
                case ExprStmt es: E(es.Expr); break;
                case If i: E(i.Cond); S(i.Then); S(i.Else); break;
                case While w: E(w.Cond); S(w.Body); break;
                case DoWhile dw: S(dw.Body); E(dw.Cond); break;
                case For f: S(f.Init); E(f.Cond); E(f.Post); S(f.Body); break;
                case Return r: E(r.Value); break;
                case Switch sw: E(sw.Subject); foreach (var sec in sw.Sections) { foreach (var x in sec.Body) { S(x); } } break;
                case Labeled lab: S(lab.Body); break;
                case SetjmpPoint sp: E(sp.Env); break;
                case SetjmpRegion sr: S(sr.Body); break;
                case Break or Continue or Goto or FallthroughMarker: break;
                default: unknown?.Invoke(); break;
            }
        }
        S(s);
    }

    /// <summary>Visit <paramref name="e"/> and every expression nested in it (but not the
    /// statements around it): the expression half of <see cref="ForEachExpr"/>.</summary>
    internal static void VisitExpr(CExpr? e, Action<CExpr> visit, Action? unknown = null)
    {
        if (e is null) { return; }
        visit(e);
        switch (e)
        {
            case Paren p: VisitExpr(p.Inner, visit, unknown); break;
            case Unary u: VisitExpr(u.Operand, visit, unknown); break;
            case Binary b: VisitExpr(b.Left, visit, unknown); VisitExpr(b.Right, visit, unknown); break;
            case Assign a: VisitExpr(a.Target, visit, unknown); VisitExpr(a.Value, visit, unknown); break;
            case Cast c: VisitExpr(c.Operand, visit, unknown); break;
            case CondExpr ce: VisitExpr(ce.Cond, visit, unknown); VisitExpr(ce.Then, visit, unknown); VisitExpr(ce.Else, visit, unknown); break;
            case Index ix: VisitExpr(ix.Base, visit, unknown); VisitExpr(ix.Idx, visit, unknown); break;
            case Member m: VisitExpr(m.Base, visit, unknown); break;
            case Call c: foreach (var a in c.Args) { VisitExpr(a, visit, unknown); } break;
            case IndirectCall ic: VisitExpr(ic.Callee, visit, unknown); foreach (var a in ic.Args) { VisitExpr(a, visit, unknown); } break;
            case CommaOp co: foreach (var a in co.Items) { VisitExpr(a, visit, unknown); } break;
            case CommaSeq cs: foreach (var a in cs.Items) { VisitExpr(a, visit, unknown); } break;
            case StructInit si: foreach (var m in si.Members) { VisitExpr(m.Value, visit, unknown); } break;
            case ArrayValue av: foreach (var x in av.Elems) { VisitExpr(x, visit, unknown); } break;
            case StackArray sa: foreach (var x in sa.Elems) { VisitExpr(x, visit, unknown); } break;
            case VaArgGet va: VisitExpr(va.Ap, visit, unknown); break;
            case LitInt or LitBool or LitFloat or LitStr or LitU16Str or LitU32Str or VarRef or EnumConstRef
                or SizeOfExpr or OffsetOf or DefaultLit or NullPtr or NameRef or ErrorExpr or StackNew: break;
            default: unknown?.Invoke(); break;
        }
    }
}

// ---- declarations / translation unit ------------------------------------

/// <summary>A local array declaration, lowered to a C# <c>stackalloc</c>.
/// <see cref="CountExpr"/> is its number of elements. <see cref="Inits"/> non-null is the
/// initialized form: one value for each element, or none at all for the C23 <c>{ }</c>, which
/// makes every element zero. Without it the elements hold no value the program may rely on: a
/// declaration reached again may find the last pass's.</summary>
public sealed record ArrayDecl(Symbol Sym, CType Element, CExpr? CountExpr, IReadOnlyList<CExpr>? Inits) : CStmt
{
    /// <summary>Whether this is a variable-length array: its count is no constant expression. A constant need not be a
    /// number here, since only C# knows some sizes (<c>char b[sizeof(va_list)]</c>).</summary>
    public bool IsVariableLength => CountExpr is { } count && IsVariableCount(count);

    /// <summary>Whether the pointer to the array was declared before, so that this only gives it storage. The C# back end sets
    /// it for a variable-length array in a <see cref="SetjmpRegion"/>.</summary>
    public bool IsDeclaredAhead { get; init; }

    /// <summary>Whether <paramref name="count"/>, an array's number of elements, is no constant expression.</summary>
    public static bool IsVariableCount(CExpr count)
    {
        var constant = true;
        StmtTree.VisitExpr(count,
            e => constant &= e is LitInt or LitBool or SizeOfExpr or OffsetOf or EnumConstRef or Paren or Binary or Cast or CondExpr
                or Unary { Op: UnOp.Neg or UnOp.Plus or UnOp.BitNot or UnOp.LogNot } or VarRef { Sym.IsConstexpr: true },
            () => constant = false);
        return !constant;
    }
}

/// <summary>A local variable declaration with optional initializer.</summary>
public sealed record LocalDecl(Symbol Sym, CExpr? Init);

/// <summary>The C# memory layout a non-union aggregate is rendered with. <c>Default</c> emits no
/// attribute (C# value-type default, which the runtime treats as sequential). <c>Sequential</c>
/// pins it explicitly (Zig <c>extern struct</c> — guaranteed C-ABI layout). <c>Packed</c> emits
/// <c>[StructLayout(Sequential, Pack=1)]</c> (Zig <c>packed struct</c> — no inter-field padding).
/// A union always uses explicit overlapping layout regardless of this (see
/// <see cref="StructTypeDef.IsUnion"/>).</summary>
public enum AggregateLayout { Default, Sequential, Packed }

/// <summary>What GNU <c>packed</c> and <c>aligned(N)</c> say of a struct or union as a whole:
/// every member of a <see cref="Packed"/> one is aligned to 1 (unless it asks for more), and
/// the aggregate is aligned to at least <see cref="Align"/> (0 for none).</summary>
public readonly record struct GnuLayout(bool Packed, int Align)
{
    /// <summary>True when neither attribute is there.</summary>
    public bool IsDefault => !Packed && Align == 0;
}

/// <summary>A struct or union type definition. Codegen renders it into the
/// top-level type-declarations section (a plain <c>unsafe struct</c>, or an
/// explicit-layout one for a union). Field types are also registered in the
/// builder's struct table so member access resolves a field's type.
/// <see cref="Layout"/> drives an optional <c>[StructLayout]</c> attribute for a
/// non-union aggregate (Zig <c>extern</c>/<c>packed struct</c>).
/// <see cref="IsRuntimeOwned"/> marks a body a synthetic header declares for a type the runtime
/// supplies (<c>struct tm</c> is <c>Libc.tm</c>, see <see cref="RuntimeTypeNames.IsRuntimeOwnedAggregate"/>):
/// the IR has its fields and layout, and the backend emits nothing for it.
/// <see cref="Pack"/> is the alignment cap a C <c>#pragma pack(N)</c> put on the definition
/// (0 for none): no member is aligned beyond it, nor is the aggregate.</summary>
public sealed record StructTypeDef(string Name, IReadOnlyList<StructField> Fields, bool IsUnion, AggregateLayout Layout = AggregateLayout.Default, bool IsRuntimeOwned = false, int Pack = 0);

/// <summary>One field of a <see cref="StructTypeDef"/>. <see cref="BitWidth"/> is
/// <c>null</c> for a normal field, or the declared width of a bit-field —
/// including <c>0</c> for a zero-width anonymous bit-field (<c>int : 0;</c>),
/// which forces the following bit-field onto a fresh storage unit. An anonymous
/// bit-field (padding, <c>int : 3;</c>) carries an empty <see cref="Name"/>. The
/// backend packs consecutive same-size bit-fields into one shared backing field
/// (MSVC storage-unit layout) + masked/sign-extended accessor properties — so
/// <c>sizeof</c> and member offsets match C's layout while reads/writes keep C's
/// exact value semantics (modular truncation, signed sign-extension).
/// <see cref="Packed"/> is GNU <c>__attribute__((packed))</c> on the member (its alignment is 1)
/// and <see cref="Align"/> the minimum alignment <c>aligned(N)</c> or <c>_Alignas</c> gave it
/// (0 for none).</summary>
public readonly record struct StructField(string Name, CType Type, int? BitWidth = null, bool Packed = false, int Align = 0)
{
    /// <summary>True for any bit-field — named, anonymous, or zero-width.</summary>
    public bool IsBitField => BitWidth is not null;

    /// <summary>True for an anonymous bit-field (padding: a width but no name). It
    /// reserves bits in the layout but has no accessible member, so positional
    /// initializers skip it.</summary>
    public bool IsAnonBitField => BitWidth is not null && Name.Length == 0;
}

/// <summary>A C <c>enum</c> type definition (tagged or typedef-named). Codegen
/// renders it into the top-level type-declarations section as a real
/// <c>enum Name : Underlying { … }</c>. <see cref="Members"/> pairs each
/// enumerator with its (auto-incremented or explicit) integer value.</summary>
public sealed record EnumTypeDef(string Name, CType Underlying, IReadOnlyList<EnumMember> Members);

/// <summary>One enumerator of an <see cref="EnumTypeDef"/>: its C name and value.</summary>
public readonly record struct EnumMember(string Name, long Value);

/// <summary>A function parameter (or function-pointer parameter): its type and
/// name. Used while building signatures — a named record rather than a loose
/// tuple so members read as <c>.Type</c> / <c>.Name</c>.</summary>
public readonly record struct ParamInfo(CType Type, string Name)
{
    /// <summary>Declared <c>register</c> (C11 6.7.1p6: its address may not be taken).
    /// A C constraint only, so no backend reads it.</summary>
    public bool IsRegister { get; init; }
}

/// <summary>A function definition: signature symbol + parameter symbols + body.</summary>
public sealed record FuncDef(Symbol Sym, IReadOnlyList<Symbol> Params, Block Body, bool Variadic)
{
    /// <summary>Whether native code may call it: C# <c>[UnmanagedCallersOnly]</c> with the C calling convention, which
    /// no managed call reaches by name.</summary>
    public bool IsUnmanagedCdecl { get; init; }

    /// <summary>Whether it calls <c>setjmp</c>, so that <see cref="SetjmpRegions"/> has to see to it.</summary>
    public bool CallsSetjmp { get; init; }
}

/// <summary>A file-scope variable.</summary>
public sealed record GlobalVar(Symbol Sym, CExpr? Init)
{
    /// <summary>A thread-local whose initializer is not all-zero: each thread's slot
    /// takes the initial value on that thread's first access (C11 6.2.4p4), not only
    /// the first thread's, as a .NET [ThreadStatic] field initializer would.</summary>
    public bool PerThreadInit { get; init; }

    /// <summary>The initializer's elements for the object's flexible array member (a
    /// GNU extension C compilers accept for static storage): the object needs storage
    /// past its struct for them, so <see cref="Init"/> carries the rest of the struct
    /// and the backend places these after it, at the member's offset. Null when the
    /// member is not initialized.</summary>
    public FlexibleTail? Flexible { get; init; }
}

/// <summary>The elements a static initializer gives a struct's flexible array member
/// <paramref name="Field"/>, each of <paramref name="Element"/> type (GH #246).</summary>
public sealed record FlexibleTail(string Field, CType Element, IReadOnlyList<CExpr> Elems);

/// <summary>The whole compiled unit: the typed IR a backend consumes.</summary>
public sealed class TranslationUnit
{
    public List<FuncDef> Functions { get; } = new();
    public List<GlobalVar> Globals { get; } = new();
    public List<Diagnostic> Diagnostics { get; } = new();
}
