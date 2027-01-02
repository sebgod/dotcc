#nullable enable

using System.Linq;

namespace DotCC.Backends;

using DotCC.Ir;

/// <summary>
/// The .NET / C# backend's projection. Lowers to low-level <c>unsafe</c> C#: C's
/// <c>char</c> walks bytes (so <c>byte</c>), <c>_Bool</c> is the store-normalizing
/// <c>CBool</c> value type, every array decays to a flat pointer, and a function
/// type is a <c>delegate*</c>. This reproduces exactly the spellings the IR type
/// model used to bake in via the old <c>CType.CsType</c> property.
/// </summary>
internal sealed class CSharpTarget : ITarget
{
    public string RenderType(CType t) => t switch
    {
        CType.Prim p => RenderPrim(p),
        CType.VoidType => "void",
        // A pointer-TO-array collapses to the array's own flat row pointer (no extra
        // `*`); every other pointer is the pointee's spelling plus `*`.
        CType.Pointer ptr => ptr.Pointee is CType.Array ? RenderType(ptr.Pointee) : RenderType(ptr.Pointee) + "*",
        // An array lowers to a single pointer to its innermost scalar.
        CType.Array a => RenderType(a.FlatElement) + "*",
        // A native-call-conv fn-ptr (a dlsym'd address) lowers to an unmanaged cdecl
        // delegate* so the JIT/AOT uses the C calling convention (matching the
        // `-shared` exports' [UnmanagedCallersOnly(CallConvs=CallConvCdecl)]); the
        // `CallConvCdecl` modifier resolves without a using. Default (managed) is
        // unchanged — `&fn` of dotcc's own methods stays a managed delegate*.
        // A variadic function takes its `...` as a last parameter `VaArg[]` (the emitted method's `params VaArg[] _va`,
        // where `params` is no part of the signature, so `&fn` converts). A native one keeps the fixed parameters
        // only: C# has no unmanaged variadic call, and no managed array may go to native code (GH #462).
        CType.Func f => (f.IsNativeCallConv ? "delegate* unmanaged[Cdecl]<" : "delegate*<")
            + string.Join(", ", f.Params.Where(p => !CSharpBackend.IsVoidParam(p)).Select(RenderType)
                .Concat(f is { Variadic: true, IsNativeCallConv: false } ? ["VaArg[]"] : System.Array.Empty<string>())
                .Append(RenderType(f.Return))) + ">",
        CType.Named n => TypeName(NoteNamed(n.Name)),
        CType.Enum e => TypeName(e.Name),
        // A Zig SIMD vector: a bool one is its lane bitmask, a numeric one .NET's vector of its width.
        CType.Vector { IsMask: true } => "ulong",
        CType.Vector v => "System.Runtime.Intrinsics." + (v.NetFamily
            ?? throw new IrUnsupportedException($"zig {v.Describe()}: {v.Bits} bits has no .NET vector type (64 / 128 / 256 / 512)"))
            + "<" + RenderType(v.Element) + ">",
        CType.ComplexType => "System.Numerics.Complex",
        CType.Float128Type => "Float128",
        // A Zig optional ARRAY `?[N]T` (std.crypto.blake3's `Options.key: ?[key_length]u8`, task #151): an array lowers to
        // a pointer and `T*?` is no C# type, so it is a generated value type with Nullable's surface (OptionalArrayTypesText).
        CType.Optional { Inner.Unqualified: CType.Array optionalArray } => OptionalArrayName(optionalArray),
        // A Zig value optional `?T` → C# Nullable<T> (`T?`): null = none, `.?` = .Value,
        // `orelse` = `??`. (An optional POINTER `?*T` is a bare nullable `T*`, never this.)
        // C# has no Nullable of a Nullable, so zig's `??T` (an optional whose payload may itself be null) is a loud cut.
        CType.Optional { Inner.Unqualified: CType.Optional } nested => throw new IrUnsupportedException(
            $"zig `{nested.Describe()}`: an optional of an optional"),
        // Over a payload of size zero it is the flag alone (GH #483).
        CType.Optional o when IsZeroSize(o.Inner) => "ZeroOptional<" + ZeroPayloadName(o.Inner) + ">",
        CType.Optional o => RenderType(o.Inner) + "?",
        // A Zig error union `E!T` → the runtime `ErrUnion<Payload>` value type (ErrorUnionName).
        CType.ErrorUnion eu => ErrorUnionName(eu.Payload),
        // A Zig error-set value (a bare `error.Foo` / a captured error, Milestone N) → the raw
        // `ushort` error code. The emitted program has one flat code space and no sets, so an error value
        // IS its code; error-value equality and a future error `switch` compare the codes directly.
        CType.ErrorSetType => "ushort",
        // A Zig slice `[]T` → the runtime `Slice<T>` fat-pointer value type; `[]const T`
        // (a const-qualified element) → `ConstSlice<T>`. The element is rendered unqualified
        // (the const lives in the slice type's identity, not a C# `const`).
        CType.Slice s => SliceType(s.Element.Unqualified, s.Element.IsConst),
        // A Zig `std.mem.Allocator` → the runtime `Allocator` fat-pointer value type
        // (Milestone F). The concrete `FixedBufferAllocator` is a `CType.Named` (renders its name).
        CType.Allocator => "Allocator",
        // Zig's curated `std.ArrayList(T)` → the runtime `ZigList<T>` value type (wall-plan W0).
        // The element renders unqualified, like the slice above.
        CType.ZigList zl => "ZigList<" + TypeArgument(zl.Element) + ">",
        // A Zig tuple `struct { T1, T2, … }` → `System.ValueTuple<T1, …>` (Milestone G).
        // Arity-uniform — including arity 1 (`System.ValueTuple<T>`), where C#'s `(T)` shorthand
        // would be a parenthesised expression, not a tuple. Empty → the non-generic `System.ValueTuple`;
        // arity > 7 nests via the 8th `TRest` field (`ValueTuple<T1..T7, ValueTuple<T8..>>`).
        CType.Tuple tup => RenderValueTuple(tup.Elements),
        // zig's comptime-only enum-literal type (task #113) reaching runtime code: zig rejects a runtime value of it too.
        CType.EnumLiteral el => throw new IrUnsupportedException(
            $"zig enum literal `.{el.Name}` needs a known result type at runtime (use a typed declaration, a return, an assignment, or a switch on the enum)"),
        _ => throw new IrUnsupportedException("C# target cannot render type " + t.GetType().Name),
    };

    /// <summary>Every struct / union name rendered so far: what the program reaches, which decides the prunable
    /// aggregates the backend emits (<see cref="IrModule.PrunableTypes"/>, task #194).</summary>
    internal HashSet<string> RenderedNamedTypes { get; } = new(System.StringComparer.Ordinal);

    /// <summary>The C# spelling of a struct, union or enum tag: the raw C name, <c>@</c>-escaped when it is a C# keyword, and
    /// another name for one that is taken. Every point the backend writes a type name goes through here; side tables keep the
    /// raw name.</summary>
    internal static string TypeName(string rawName) =>
        _runtimeTypes.TryGetValue(rawName, out var runtimes) ? runtimes
        : _capturedTypeNames.Contains(rawName) || DotCC.EmitHelpers.IsTaken(rawName) ? CapturedPrefix + rawName
        : _escapedTypeNames.Contains(rawName) || DotCC.EmitHelpers.IsKeyword(rawName) ? "@" + rawName
        : rawName;

    /// <summary>The runtime's empty struct, zig's <c>void</c> as data.</summary>
    internal const string UnitType = "Unit";

    /// <summary>How the runtime spells the types that the IR calls by names of its own.</summary>
    private static readonly Dictionary<string, string> _runtimeTypes = new(System.StringComparer.Ordinal)
    {
        [RuntimeTypeNames.Unit] = UnitType,
        [RuntimeTypeNames.FixedBufferAllocator] = "FixedBufferAllocator",
        [RuntimeTypeNames.ArenaAllocator] = "ArenaAllocator",
        [RuntimeTypeNames.AllocatorVTable] = "AllocatorVTable",
        [RuntimeTypeNames.Alignment] = "Alignment",
        [RuntimeTypeNames.VaList] = "VaList",
    };

    /// <summary>Prefix of the spelling a C tag gets when its name is taken, or a contextual keyword the emitted program or the
    /// spliced runtime uses. C reserves a leading double underscore, so no C program can declare a clash.</summary>
    private const string CapturedPrefix = "__dotcc_tag_";

    /// <summary>Contextual keywords C# refuses as a type name but accepts after an <c>@</c> escape (Roslyn CS9029,
    /// CS9056, CS9062, CS9306 for <c>extension</c>, and the CS8860 warning for <c>record</c>), or takes for a modifier where
    /// a method returns the type (CS0267 for <c>partial</c>).</summary>
    private static readonly HashSet<string> _escapedTypeNames = new(System.StringComparer.Ordinal)
    {
        "record", "required", "file", "scoped", "extension", "partial",
    };

    /// <summary>Names the emitted shell and the runtime use as contextual keywords. The type declarations sit at the
    /// top level, so a type named like one captures every use (<c>var x = ...</c>, <c>nint</c>, <c>nuint</c>, the
    /// <c>where T : unmanaged</c> constraint), and <c>@var</c> still declares a type named <c>var</c>. These get the
    /// reserved <see cref="CapturedPrefix"/> rename instead, a pure function of the name so every site agrees.</summary>
    private static readonly HashSet<string> _capturedTypeNames = new(System.StringComparer.Ordinal)
    {
        "var", "nint", "nuint", "unmanaged",
    };

    /// <summary>Record <paramref name="name"/> in <see cref="RenderedNamedTypes"/> and return it.</summary>
    private string NoteNamed(string name)
    {
        RenderedNamedTypes.Add(name);
        return name;
    }

    /// <summary>Render a <c>System.ValueTuple</c> type of arbitrary arity: empty → the non-generic
    /// <c>System.ValueTuple</c>; 1..7 → <c>ValueTuple&lt;T1, …&gt;</c>; &gt; 7 → the first 7 plus an
    /// 8th <c>TRest</c> that is itself a <c>ValueTuple</c> of the remaining elements (C#'s open-arity
    /// ValueTuple nesting). An element is what stands for its type as a type argument (<see cref="TypeArgument"/>): a pointer, as
    /// the string literal in std.fmt's <c>.{ "hey", x }</c>, is an <c>nint</c>, which the backend converts where the tuple is
    /// made and at each read. An array lies in the tuple, as zig has it (GH #607), so a copy of the tuple is one of the array
    /// too; it is read as the pointer to its elements there.</summary>
    private string RenderValueTuple(IReadOnlyList<CType> all)
    {
        var elems = all.Where(StoresTupleElement).ToList();
        if (elems.Count == 0) { return "System.ValueTuple"; }
        if (elems.Count <= 7)
        {
            return "System.ValueTuple<" + string.Join(", ", elems.Select(TypeArgument)) + ">";
        }
        var head = string.Join(", ", elems.Take(7).Select(TypeArgument));
        var rest = RenderValueTuple(elems.Skip(7).ToList());
        return "System.ValueTuple<" + head + ", " + rest + ">";
    }

    /// <summary>Whether the emitted <c>ValueTuple</c> holds a field for this element: one of size zero takes no room
    /// (GH #483), where C# would give it a byte, or a pointer for an array of no elements.</summary>
    internal bool StoresTupleElement(CType element) => !IsZeroSize(element);

    public string RenderIntLit(LitInt lit) =>
        lit.Type.Unqualified is CType.Prim { Integer: true, Bytes: >= 16 } p128
            ? Render128Lit(lit.Digits, p128.Signed)
            : lit.Digits + IntSuffix(lit.Type);

    /// <summary>Emit a 128-bit integer literal. C# has no <c>Int128</c>/<c>UInt128</c> literal
    /// suffix, so a magnitude that fits <c>ulong</c> is written as a plain literal cast to the
    /// 128-bit type (the cast pins overload resolution), and a larger magnitude — which has no C#
    /// literal form at all — is materialized via <c>Parse</c>. The digit string is the normalized
    /// decimal magnitude (any sign rides on an outer <c>Unary(Neg)</c>).</summary>
    private static string Render128Lit(string digits, bool signed)
    {
        var ty = signed ? "System.Int128" : "System.UInt128";
        return ulong.TryParse(digits, out _) ? $"({ty}){digits}UL" : $"{ty}.Parse(\"{digits}\")";
    }

    /// <summary>The C# integer-literal suffix for a type: <c>u</c> (uint), <c>L</c>
    /// (long), <c>UL</c> (ulong), none (int / narrower) — reproducing exactly what
    /// the builder used to append before the suffix moved behind this seam. 128-bit types are
    /// handled separately by <see cref="Render128Lit"/> (no C# suffix exists for them).</summary>
    private static string IntSuffix(CType t) => t.Unqualified is CType.Prim { Integer: true } p
        ? (p.Signed, p.Bytes >= 8) switch
        {
            (true, false) => "",
            (false, false) => "u",
            (true, true) => "L",
            (false, true) => "UL",
        }
        : "";

    public string RenderFloatLit(LitFloat lit)
    {
        var text = RealLiteral(lit.Text);
        // A `float`-typed literal without its suffix (a zig untyped literal at an `f32` sink: std.fmt.parse_float's
        // `[_]f32{ 1e0, 1e1, … }`) is spelled with `F`, since C# will not narrow a double literal (CS0664).
        if (lit.Type?.Unqualified == CType.Float && text.Length > 0 && text[^1] is not ('f' or 'F'))
        {
            return text + "F";
        }
        // A binary128-typed literal (a zig untyped literal at an `f128` sink, task #214) is the binary128 nearest its
        // spelling: through `double` when that is exact, else from its bits, rounded at compile time.
        if (lit.Type?.Unqualified is CType.Float128Type)
        {
            if (Binary128Literal.IsExactDouble(lit.Text)) { return "Float128.FromDouble(" + text + ")"; }
            var (hi, lo) = Binary128Literal.ToBits(lit.Text);
            return System.FormattableString.Invariant($"Float128.FromBits(new System.UInt128(0x{hi:X16}UL, 0x{lo:X16}UL))");
        }
        return text;
    }

    /// <summary>
    /// The neutral decimal spelling <paramref name="text"/> as a C# REAL literal. C# lexes a real literal only with a
    /// digit after its point and only when it has a point, an exponent or a real suffix. So C's empty fraction takes a
    /// zero (<c>1.</c>, and <c>1.e5</c>, which C# reads as a member access), and a spelling with neither point nor
    /// exponent (a hex float's decimal, <c>0x1p0</c> as <c>1</c>) takes <c>.0</c>, since as an INT literal
    /// <c>0x1p0 / 3</c> would divide as integers.
    /// </summary>
    private static string RealLiteral(string text)
    {
        var suffix = text.Length > 0 && text[^1] is 'f' or 'F' ? 1 : 0;
        var body = text[..^suffix];
        var dot = body.IndexOf('.');
        if (dot >= 0 && (dot + 1 == body.Length || body[dot + 1] is 'e' or 'E'))
        {
            body = body.Insert(dot + 1, "0");
        }
        else if (dot < 0 && suffix == 0 && body.Length > 0 && char.IsAsciiDigit(body[^1]) && body.IndexOfAny(['e', 'E']) < 0)
        {
            body += ".0";
        }
        return body + text[^suffix..];
    }

    /// <summary>Map a C primitive (keyed on its canonical C name) to the C# type it
    /// lowers to. <c>char</c>→<c>byte</c> so <c>char*</c> arithmetic walks bytes;
    /// <c>_Bool</c>→<c>CBool</c> for C store-normalization; <c>long</c>/<c>long
    /// long</c> are both 64-bit <c>long</c> (LP64). An integer of a width C# has no type of (zig's <c>u21</c>) is carried
    /// in the C# integer of its size and sign (a <c>uint</c>).</summary>
    private static string RenderPrim(CType.Prim p) => p.Name switch
    {
        "_Bool" => "CBool",
        "char" => "byte",
        "char8_t" => "byte",    // C23 char8_t → C# byte (an 8-bit UTF-8 code unit)
        "signed char" => "sbyte",
        "unsigned char" => "byte",
        "short" => "short",
        "unsigned short" => "ushort",
        "char16_t" => "char",   // C11 char16_t → C# char (both 16-bit UTF-16 code units)
        "wchar_t" => "char",    // wchar_t → C# char — dotcc's MSVC-shaped 16-bit UTF-16 wchar_t
        "char32_t" => "uint",   // C11 char32_t → C# uint (a 32-bit UTF-32 code unit)
        "int" => "int",
        "unsigned int" => "uint",
        "long" => "long",
        "unsigned long" => "ulong",
        "long long" => "long",
        "unsigned long long" => "ulong",
        "__int128" => "System.Int128",            // C __int128 / Zig i128 → BCL Int128
        "unsigned __int128" => "System.UInt128",  // C unsigned __int128 / Zig u128 → BCL UInt128
        "float" => "float",
        "double" => "double",
        "long double" => "double",
        _ when p is { Integer: true, Bits: <= 128 } && CType.IntegerOf(p.Bytes * 8, p.Signed) is var carrier && carrier.Name != p.Name
            => RenderPrim(carrier),
        _ => throw new IrUnsupportedException("C# target has no spelling for primitive " + p.Name),
    };

    /// <summary>The one rule for what stands for a zig type as a C# TYPE ARGUMENT (GH #481), since C# takes no pointer
    /// there (CS0306): a pointer or a function pointer is <c>nint</c>; an array is a generated value type holding all its
    /// elements (<see cref="ArrayValueTypesText"/>); anything else is itself. Every allocator call and every list member
    /// names its element through this, and views the result at the type the lowering gives it. An element of size zero
    /// (<see cref="IsZeroSize"/>, GH #416) is the runtime's <c>Unit</c>, or an array value of no elements where it is an
    /// array or has to keep an alignment above 1, so the runtime sees it takes no bytes.</summary>
    internal string TypeArgument(CType t)
    {
        if (!IsZeroSize(t)) { return ValueArgument(t); }
        var align = Module?.AlignOfConst(t) ?? 1;
        if (t.Unqualified is CType.Array array)
        {
            // A plain `[0]T` is the array value type of its element, which asks for the element's own alignment.
            return FlatCount(array) == 0 && !IsZeroSize(array.FlatElement)
                ? ArrayValueName(array)
                : ZeroArrayName(array.FlatElement.Unqualified, align);
        }
        return align > 1 ? ZeroArrayName(CType.IntegerOf(align, signed: false), align) : UnitType;
    }

    /// <summary>The module being emitted, whose layout model says which types have size zero.</summary>
    internal IrModule? Module { get; set; }

    /// <summary>Whether a value of <paramref name="t"/> takes no room (<see cref="IrModule.IsZeroSize"/>).</summary>
    private bool IsZeroSize(CType t) => Module is { } m && m.IsZeroSize(t);

    /// <summary>The stand-in of a value in a type argument, an error union's payload included.</summary>
    private string ValueArgument(CType t) => t.Unqualified switch
    {
        CType.Pointer or CType.Func => "nint",
        CType.Array array => ArrayValueName(array),
        var other => RenderType(other),
    };

    /// <summary>The type argument of the runtime <c>ErrUnion&lt;P&gt;</c> over <paramref name="payload"/>: <c>Unit</c> for
    /// <c>!void</c> (C# has no generic over <c>void</c>), else the payload's stand-in (GH #482), which keeps its own room.</summary>
    internal string ErrorPayloadArg(CType payload) => payload is CType.VoidType ? UnitType : ValueArgument(payload);

    /// <summary>The runtime error union over <paramref name="payload"/>: <c>ErrUnion&lt;P&gt;</c>, or, for a payload of
    /// size zero, <c>ZeroErrUnion&lt;P&gt;</c>, which is the code alone (GH #483).</summary>
    internal string ErrorUnionName(CType payload)
        => (payload.Unqualified is CType.VoidType || IsZeroSize(payload) ? "ZeroErrUnion<" : "ErrUnion<")
            + ErrorPayloadArg(payload) + ">";

    /// <summary>The C# type that stands for the payload of size zero <paramref name="payload"/> in an optional: its own,
    /// or <c>Unit</c> for <c>void</c>.</summary>
    internal string ZeroPayloadName(CType payload)
        => payload.Unqualified is CType.VoidType ? UnitType : RenderType(payload);

    /// <summary>Whether <see cref="TypeArgument"/> names something else than <paramref name="element"/> itself.</summary>
    internal bool HasStandIn(CType element)
        => element.Unqualified is CType.Pointer or CType.Func or CType.Array || IsZeroSize(element);

    /// <summary>The C# slice type over <paramref name="element"/> (a zig <c>[]T</c>, or <c>[]const T</c> when
    /// <paramref name="isConst"/>). A pointer is no C# type argument, so two element kinds take another shape: a slice of
    /// ARRAYS (<c>[][8]u32</c>, task #152) views rows of one flat run, so it is a slice of the innermost element whose
    /// <c>.Len</c> counts rows (<c>s[i]</c> is <c>s.Ptr + i * N</c>); a slice of POINTERS (<c>[][*]const u8</c>, task #153)
    /// is the runtime's <c>PtrSlice</c> over the pointees, whose <c>.Ptr</c> is a <c>T**</c>. What <c>PtrSlice</c> does not
    /// cover (function pointers, <c>*anyopaque</c>, a pointer to a pointer, rows of pointers) is a slice of <c>nint</c>,
    /// whose <c>.Ptr</c> the backend casts to the element pointer (<see cref="SliceOfWords"/>).</summary>
    internal string SliceType(CType element, bool isConst)
    {
        var slice = isConst ? "ConstSlice<" : "Slice<";
        if (SliceOfWords(element)) { return slice + "nint>"; }
        if (element is CType.Array rows)
        {
            return slice + RenderType(rows.FlatElement.Unqualified) + ">";
        }
        if (PtrSliceTarget(element) is { } target)
        {
            return (isConst ? "ConstPtrSlice<" : "PtrSlice<") + RenderType(target) + ">";
        }
        return slice + RenderType(element) + ">";
    }

    /// <summary>Whether a slice of <paramref name="element"/> is a slice of <c>nint</c> words (see <see cref="SliceType"/>).</summary>
    internal static bool SliceOfWords(CType element) => element.Unqualified switch
    {
        CType.Array rows => rows.FlatElement.Unqualified is CType.Pointer or CType.Func,
        CType.Pointer or CType.Func => PtrSliceTarget(element.Unqualified) is null,
        _ => false,
    };

    /// <summary>The pointee a slice of <paramref name="element"/> is a <c>PtrSlice</c> over (see <see cref="SliceType"/>),
    /// or null when the element is not a pointer that shape covers. Also the type argument of a <c>ZigMem</c> helper over
    /// such a slice, whose <c>PtrSlice</c> overload takes the pointee (task #193).</summary>
    internal static CType? PtrSliceTarget(CType element)
        // A pointer to an array renders as the array's flat element pointer, so its pointee is that element.
        => element is CType.Pointer { Pointee: var pointee }
           && (pointee.Unqualified is CType.Array pointedRows ? pointedRows.FlatElement : pointee).Unqualified
               is var target && target is not (CType.Pointer or CType.VoidType or CType.Func or CType.Array)
            ? target
            : null;

    /// <summary>The generated value types standing for zig optional arrays <c>?[N]T</c> (task #151), by name: the
    /// element's C# spelling and the flat element count. Filled as types render; the backend emits one declaration per
    /// entry once everything has rendered (<see cref="OptionalArrayTypesText"/>).</summary>
    private readonly SortedDictionary<string, (string Element, int Count)> _optionalArrays = new(System.StringComparer.Ordinal);

    /// <summary>The name of the value type standing for <c>?[N]T</c>, registering it for <see cref="OptionalArrayTypesText"/>.
    /// Its elements are a <c>fixed</c> buffer, so the element must be a primitive C# allows there.</summary>
    private string OptionalArrayName(CType.Array array)
    {
        var element = RenderType(array.FlatElement);
        var spelled = "?[" + (array.Count?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "_") + "]" + array.Element.Describe();
        if (!CSharpBackend.IsFixedBufferType(element))
        {
            throw new IrUnsupportedException(
                $"zig optional array `{spelled}`: only an array of integers or floats is supported yet");
        }
        var count = FlatCount(array)
            ?? throw new IrUnsupportedException($"zig optional array `{spelled}`: the array needs a comptime-known length");
        var name = "ZigOptArray_" + element + "_" + count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _optionalArrays[name] = (element, count);
        return name;
    }

    /// <summary>A generated array value type: its name, the flat element's C# spelling, what stores an element of it
    /// (<c>nint</c> for a pointer), the flat slot count (a sentinel's included), and the optional array type a
    /// <c>pop</c> / <c>getLast</c> turns it into, when a program asks for one.</summary>
    private sealed record ArrayValue(string Name, string Element, string Storage, int Count)
    {
        /// <summary>The alignment a value of no elements asks for, or null for the element's own.</summary>
        public int? Align { get; init; }

        /// <summary>The name of the <c>?[N]T</c> value type <c>Optional</c> returns, or null when nothing asks for it.</summary>
        public string? OptionalName { get; set; }
    }

    /// <summary>The array value types rendered so far, by name (GH #481).</summary>
    private readonly SortedDictionary<string, ArrayValue> _arrayValues = new(System.StringComparer.Ordinal);

    /// <summary>The name of the value type standing for the array <paramref name="array"/> as a type argument, registering
    /// it for <see cref="ArrayValueTypesText"/>.</summary>
    private string ArrayValueName(CType.Array array) => ArrayValueOf(array).Name;

    /// <summary>The <c>Optional</c> conversion of <paramref name="array"/>'s value type, as <c>Type.Optional</c>: a
    /// <c>Nullable</c> of it, from a list's <c>pop</c> / <c>getLast</c>, becomes zig's <c>?[N]T</c>.</summary>
    internal string ArrayValueToOptional(CType.Array array)
    {
        var value = ArrayValueOf(array);
        value.OptionalName = OptionalArrayName(array);
        return value.Name + ".Optional";
    }

    /// <summary>The registered <see cref="ArrayValue"/> of <paramref name="array"/>.</summary>
    private ArrayValue ArrayValueOf(CType.Array array)
    {
        var flat = array.FlatElement.Unqualified;
        var element = RenderType(flat);
        var count = FlatCount(array) ?? throw new IrUnsupportedException(
            $"zig array `{array.Describe()}` as an element type: the array needs a comptime-known length");
        var stem = "ZigArr_" + string.Concat(element.Replace("*", "Ptr").Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_'))
                   + "_" + count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var name = stem;
        for (var i = 2; _arrayValues.TryGetValue(name, out var taken); i++)
        {
            if (taken.Element == element) { return taken; }
            name = stem + "__" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        var value = new ArrayValue(name, element, flat is CType.Pointer or CType.Func ? "nint" : element, count);
        _arrayValues[name] = value;
        return value;
    }

    /// <summary>The array value type of no elements over <paramref name="element"/> that asks an allocator for
    /// <paramref name="align"/>.</summary>
    private string ZeroArrayName(CType element, int align)
    {
        var spelled = RenderType(element);
        var name = "ZigArr_" + string.Concat(spelled.Replace("*", "Ptr").Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_'))
                   + "_0_align" + align.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _arrayValues.TryAdd(name, new ArrayValue(name, spelled, element is CType.Pointer or CType.Func ? "nint" : spelled, 0)
        {
            Align = align,
        });
        return name;
    }

    /// <summary>One declaration per array value type rendered so far (GH #481): the flat elements inline, in a
    /// <c>fixed</c> buffer where C# allows the element there and an <c>[InlineArray]</c> otherwise. It converts from the
    /// element pointer (what an array IS here) by copying, gives back a heap copy (<c>Own</c>, as an array returned by
    /// value is one) or copies into storage the reader names (<c>CopyTo</c>, an error union's payload), and asks an allocator for its element's alignment (<c>IZigArrayValue</c>). <c>[0]T</c> is an empty
    /// struct, since C# has no zero-length buffer.</summary>
    internal string ArrayValueTypesText()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var (name, value) in _arrayValues)
        {
            var (element, storage, count) = (value.Element, value.Storage, value.Count);
            var fixedBuffer = count > 0 && CSharpBackend.IsFixedBufferType(storage);
            var bytes = $"sizeof({storage}) * {count}";
            sb.Append("/// <summary>zig `[").Append(count).Append(']').Append(element).Append("` as a value.</summary>\n");
            if (count > 0 && !fixedBuffer)
            {
                sb.Append("[System.Runtime.CompilerServices.InlineArray(").Append(count).Append(")]\n");
            }
            sb.Append("struct ").Append(name).Append(count == 0 ? " : IZigArrayValue, IZigZeroSize\n{\n" : " : IZigArrayValue\n{\n");
            if (fixedBuffer) { sb.Append("    public unsafe fixed ").Append(storage).Append(" Buf[").Append(count).Append("];\n"); }
            else if (count > 0) { sb.Append("    private ").Append(storage).Append(" _element0;\n"); }
            sb.Append("    public readonly ulong ZigAlignment => ");
            if (value.Align is int fixedAlign) { sb.Append(fixedAlign).Append("UL;\n"); }
            else { sb.Append("ZigAlloc.AlignOf<").Append(storage).Append(">().toByteUnits();\n"); }
            sb.Append("    public static unsafe implicit operator ").Append(name).Append('(').Append(element).Append("* p)\n    {\n")
              .Append("        var r = default(").Append(name).Append(");\n");
            if (count > 0)
            {
                sb.Append("        if (p != null) { System.Buffer.MemoryCopy(p, System.Runtime.CompilerServices.Unsafe.AsPointer(ref r), ")
                  .Append(bytes).Append(", ").Append(bytes).Append("); }\n");
            }
            sb.Append("        return r;\n    }\n")
              .Append("    public static unsafe ").Append(element).Append("* Own(").Append(name).Append(" v) => (")
              .Append(element).Append("*)ZigAlloc.CopyArrayResult<").Append(storage).Append(">((").Append(storage)
              .Append("*)&v, ").Append(count).Append(");\n")
              .Append("    public static unsafe ").Append(element).Append("* CopyTo(").Append(name).Append(" v, ")
              .Append(element).Append("* into)\n    {\n");
            if (count > 0)
            {
                sb.Append("        System.Buffer.MemoryCopy(&v, into, ").Append(bytes).Append(", ").Append(bytes).Append(");\n");
            }
            sb.Append("        return into;\n    }\n");
            if (value.OptionalName is { } optional)
            {
                sb.Append("    public static unsafe ").Append(optional).Append(" Optional(").Append(name).Append("? v)\n    {\n")
                  .Append("        if (!v.HasValue) { return default; }\n")
                  .Append("        var held = v.GetValueOrDefault();\n")
                  .Append("        return (").Append(element).Append("*)&held;\n    }\n");
            }
            sb.Append("}\n\n");
        }
        return sb.ToString();
    }

    /// <summary>The flat element count of a (possibly nested) array, or null when a dimension is not comptime-known.</summary>
    private static int? FlatCount(CType t) => t.Unqualified is CType.Array { Slots: var n } a
        ? n is int outer && FlatCount(a.Element) is int inner ? outer * inner : null
        : 1;

    /// <summary>One declaration per zig optional array type rendered so far (task #151): the elements inline in a
    /// <c>fixed</c> buffer beside a has-value flag, behind the <c>HasValue</c> / <c>Value</c> surface the lowering reads
    /// off a <c>Nullable</c>. <c>Value</c> is the element pointer (an array IS its element pointer here); a <c>T*</c>
    /// converts in by copying the elements, a null one to none (so <c>x = null</c> and a <c>null</c> field default need no
    /// rewrite); <c>x == null</c> tests for none, the only comparison zig allows an optional array.</summary>
    internal string OptionalArrayTypesText()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var (name, (element, count)) in _optionalArrays)
        {
            var bytes = $"sizeof({element}) * {count}";
            sb.Append("/// <summary>zig `?[").Append(count).Append(']').Append(element).Append("`: the elements inline beside a has-value flag.</summary>\n")
              .Append("struct ").Append(name).Append("\n{\n");
            // No elements, no buffer (C# has no zero-length one): the flag alone.
            if (count > 0) { sb.Append("    public unsafe fixed ").Append(element).Append(" Buf[").Append(count).Append("];\n"); }
            sb.Append("    public bool HasValue;\n")
              .Append("    public unsafe ").Append(element).Append("* Value => HasValue ? (").Append(element)
              .Append("*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref this) : throw new System.InvalidOperationException(\"attempt to use null value\");\n")
              .Append("    public static unsafe implicit operator ").Append(name).Append('(').Append(element).Append("* p)\n    {\n")
              .Append("        var r = default(").Append(name).Append(");\n")
              .Append("        if (p == null) { return r; }\n")
              .Append(count > 0 ? $"        System.Buffer.MemoryCopy(p, r.Buf, {bytes}, {bytes});\n" : "")
              .Append("        r.HasValue = true;\n        return r;\n    }\n")
              .Append("    public static unsafe bool operator ==(").Append(name).Append(" a, ").Append(element)
              .Append("* b) => b == null ? !a.HasValue : throw new System.InvalidOperationException(\"zig compares an optional array only with null\");\n")
              .Append("    public static unsafe bool operator !=(").Append(name).Append(" a, ").Append(element).Append("* b) => !(a == b);\n")
              .Append("    public override bool Equals(object o) => false;\n")
              .Append("    public override int GetHashCode() => HasValue ? 1 : 0;\n")
              .Append("}\n\n");
        }
        return sb.ToString();
    }
}

/// <summary>The .NET / C# backend's identifier policy: escape C# keywords with
/// <c>@</c>, forbid shadowing (CS0136), uniquify with a <c>__k</c> suffix.</summary>
internal sealed class CSharpNameLegalizer : INameLegalizer
{
    public string Escape(string rawName) => DotCC.EmitHelpers.Id(rawName);
    public bool ForbidsShadowing => true;
    public string Uniquify(string escaped, int collision) => $"{escaped}__{collision}";
}
