#nullable enable

using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Expressions, names: identifiers and <c>base.field</c> access.
/// One concern of the <see cref="ZigLowering"/> binder; class doc + shared state live
/// in the main file.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>A function used as a value. Whoever holds it can call it (<see cref="RejectAtRuntime"/>).</summary>
    private CExpr FunctionValue(Symbol fn)
    {
        _functionValues.Add(fn);
        if (_shared.CCallFunctions.Contains(fn)) { fn = CdeclThunk(fn); }
        return new VarRef(fn) { Type = fn.Type };
    }

    /// <summary>The thunk the address of <paramref name="fn"/> is, a function with the C calling convention: dotcc's own
    /// functions are managed methods, and a <c>callconv(.c)</c> pointer type is <c>delegate* unmanaged[Cdecl]</c>, so the
    /// address is that of an <c>[UnmanagedCallersOnly]</c> function that calls <paramref name="fn"/> (GH #488). A call of
    /// <paramref name="fn"/> by name goes to it directly. The first use makes the thunk.</summary>
    private Symbol CdeclThunk(Symbol fn)
    {
        if (_shared.CdeclThunks.TryGetValue(fn, out var thunk)) { return thunk; }
        var signature = (CType.Func)fn.Type.Unqualified;
        var name = fn.TargetName + "__cdecl";
        thunk = new Symbol
        {
            Name = name, TargetName = name, Kind = SymKind.Func, IsGlobal = true, IsTuLocal = fn.IsTuLocal,
            Type = signature with { IsNativeCallConv = true },
        };
        var parameters = signature.Params
            .Select((type, i) => new Symbol { Name = "a" + i, TargetName = "a" + i, Kind = SymKind.Param, Type = type }).ToList();
        var call = new Call(fn.Name, parameters.Select(p => (CExpr)new VarRef(p) { Type = p.Type, IsLValue = true }).ToList(),
            signature.Params, fn) { Type = signature.Return };
        CStmt body = signature.Return.Unqualified is CType.VoidType ? new ExprStmt(call) : new Return(call);
        _ir.Functions.Add(new FuncDef(thunk, parameters, new Block([body]), false) { IsUnmanagedCdecl = true });
        _ir.NoteReference(null, fn);
        _shared.CdeclThunks[fn] = thunk;
        return thunk;
    }

    /// <summary>An argument of an <c>extern fn</c> as it is passed: a thunk's address (<see cref="CdeclThunk"/>) is the
    /// function's own again, since what the call binds to, a C unit's function or the runtime's, takes a managed one.</summary>
    private CExpr WithoutCdeclThunk(CExpr arg)
    {
        var named = arg is Unary { Op: UnOp.AddrOf } address ? address.Operand : arg;
        if (named is not VarRef { Sym: var thunk }) { return arg; }
        var fn = _shared.CdeclThunks.FirstOrDefault(pair => pair.Value == thunk).Key;
        return fn is null ? arg : new VarRef(fn) { Type = fn.Type };
    }

    /// <summary>Lowers a bare identifier to the value, type or declaration it names.</summary>
    private CExpr LowerIdentExpr(Zig.Ident id)
    {
        var name = Tok(id.Arg0);
        // A const bound to a provable allocator (Milestone F/U) emitted no runtime decl; used
        // here as a VALUE (e.g. passed to a `std.mem.Allocator` parameter) it materializes the
        // matching fat pointer — `ZigAlloc.CHeap()` for the C-heap default, or
        // `ZigAlloc.FbaAllocator(&fba)` for a devirtualized `fba.allocator()` site. (As a
        // `.alloc`/`.free` RECEIVER it never reaches this case — LowerMethodCall
        // short-circuits to the devirt path.)
        if (_defaultAllocatorBindings.TryGetValue(name, out var boundKind))
        {
            return boundKind == AllocKind.Fba ? MaterializeFba(_fbaAllocatorSites[name]) : MaterializeCHeap();
        }
        if (_symbols.Resolve(name) is { } sym)
        {
            // A `comptime var`/`comptime const` (Milestone T) — substitute its CURRENT
            // lowering-time value as a literal, so an `inline while` condition / body folds.
            if (_comptimeVars.TryGetValue(sym, out var cv))
            {
                var current = ComptimeVarLit(cv.Value, cv.Type);
                return _annotatedLocals.Contains(sym) ? OfDeclaredType(current, cv.Type) : current;
            }
            // A comptime OPTIONAL (a `comptime x: ?T` seed, `const arg_pos = comptime switch (…) { .none => null, … }`):
            // `null` or its payload, as a literal the interpreter and a runtime use both read.
            if (_comptimeOptionalVars.TryGetValue(sym, out var co))
            {
                var optType = new CType.Optional(co.Inner);
                return co.HasValue
                    ? new Cast(optType, ComptimeVarLit(co.Value, co.Inner)) { Type = optType }
                    : new DefaultLit { Type = optType };
            }
            // A comptime STRING var (`comptime var literal: []const u8 = "";`): its current value.
            if (_comptimeStringVars.TryGetValue(sym, out var csv)) { return csv; }
            // A comptime AGGREGATE var (the comptime engine's E3): a live reference the interpreter
            // reads and mutates, rendered at runtime as the value it has here.
            if (_ir.ComptimeGlobals.TryGetValue(sym, out var agg))
            {
                return new ComptimeFold(new VarRef(sym) { Type = sym.Type, IsLValue = true })
                {
                    Type = sym.Type,
                    Live = true,
                    Resolved = _ir.SpliceComptimeValue(agg),
                };
            }
            return sym.Kind is SymKind.Func ? FunctionValue(sym) : new VarRef(sym) { Type = sym.Type, IsLValue = sym.Kind is SymKind.Var or SymKind.Param };
        }
        // A lazy module's top-level function named as a VALUE (`.drain = fixedDrain` in
        // std.Io.Writer.fixed): declared on demand, like a bare call to it, then a function
        // reference exactly as a root unit's is. A generic template has no one address to take.
        if (_lazy && EnsureDeclLowered(name) is { } lazyFn)
        {
            if (_genericFns.ContainsKey(lazyFn) || _typeReturningGenerics.ContainsKey(lazyFn))
            {
                throw new IrUnsupportedException(
                    $"zig: generic function '{name}' used as a value (it has no single address) is not supported");
            }
            return FunctionValue(lazyFn);
        }
        // A bare (unqualified) sibling container const (Milestone R, part 6): inside a
        // container const's RHS re-lower (`_currentConstContainer` set), an unresolved name may
        // name a SIBLING const — inline it (comptime), or one of an ENCLOSING container's, zig's
        // lexical scoping for a nested container. A METHOD body sees its container's consts the same
        // way (`self == slot_tombstone` in hash_map's Metadata). Outside those, the unresolved error holds.
        if (TryLowerSiblingMember(name, null) is { } sibling) { return sibling; }
        // A sibling FUNCTION named bare as a value, from the same scopes (std.Io.Writer.Allocating's
        // `.rebase = growingRebase` in its vtable const).
        for (var fc = _currentConstContainer ?? _currentContainer; fc is not null; fc = _containerParents.GetValueOrDefault(fc))
        {
            if (EnsureMethodDeclared(fc, name) is { Kind: SymKind.Func } siblingFn && !_genericFns.ContainsKey(siblingFn))
            {
                return FunctionValue(siblingFn);
            }
        }
        // A name bound to a COMPTIME value with no runtime symbol — today an `inline for`
        // capture over a member list of strings or enum values (road-to-zig-std S6), which
        // deliberately emits no `const`. Substituting the folded literal is what makes the
        // capture usable as an ordinary value (printed, compared, passed) inside the body.
        // Narrow by construction: an ordinary comptime `const` also emits its runtime decl,
        // so it resolves as a symbol above and never reaches here.
        if (_comptimeValues.TryGetValue(name, out var comptimeBound)) { return IsDeclaredInteger(name, comptimeBound) && LowerLazyValueConst(name) is { } typed ? typed : comptimeBound; }
        // A `const X = @compileError("…");` tombstone named in a VALUE position (road-to-zig-std
        // S7) — the declaration was inert; the reference is what zig analyses, so raise here.
        RaiseIfPoisoned(name);
        // A bound IMPORT reaching the value path means a navigation into it found nothing and
        // fell back to lowering the base. Saying so beats "unresolved identifier", which reads
        // as if the import itself were missing — and it is the failure a synthetic module
        // produces most (road-to-zig-std S3: `root` is empty by design, so every probe misses).
        if (_importSpecs.TryGetValue(name, out var importedSpec))
        {
            throw new IrUnsupportedException(
                $"zig: `{name}` is the imported module `{importedSpec}`, not a value — the declaration "
                + "named on it is one dotcc does not model");
        }
        // A comptime FUNCTION alias or parameter named as a value: its function's address.
        if (_fnAliases.TryGetValue(name, out var fnValue))
        {
            return FunctionValue(fnValue.Sym);
        }
        // A lazy module's top-level value const (`use_vectors_for_comparison` in mem.zig).
        if (LowerLazyValueConst(name) is { } lazyConst) { return lazyConst; }
        RaiseIfSkippedDecl(name);   // declared here, but the declaration did not parse
        if (_externVars.Contains(name))
        {
            throw new IrUnsupportedException(
                $"zig: `{name}` is an `extern var`, data a linked library defines; dotcc binds extern functions, not extern data");
        }
        // `unreachable` (a keyword; an identifier in this grammar) as a statement or a statement
        // prong (`0 => unreachable,` in std.Io.Writer.print): zig's safe builds panic "reached
        // unreachable code", and C23's `unreachable()` already lowers to that loud throw.
        if (name == "unreachable") { return UnreachableCall(); }
        // The enclosing function is named, since a deep std wall is otherwise hard to place.
        throw new IrUnsupportedException(_currentFnName.Length > 0
            ? $"unresolved identifier '{name}' (in '{_currentFnName}')"
            : $"unresolved identifier '{name}'");
    }

    /// <summary>Lowers <c>base.field</c>: a container-namespace value, an enum member, a <c>@typeInfo</c> payload field or a struct field access.</summary>
    // `base.field` (Suffix '.' IDENT) — three meanings split here. When the base is a bare
    // identifier naming a container TYPE (not a variable): `Type.NAME` resolves to a
    // namespaced VALUE const if the container declares one (the comptime RHS, inlined fresh
    // here with its annotation as the sink); else `EnumName.member` → an EnumConstRef.
    // Otherwise it's struct field access on a value/pointer; Zig has no `->`, so `p.x` on a
    // pointer auto-derefs (emit `->`). The field type comes from the shared aggregate table.
    private CExpr LowerFieldExpr(Item expr, Zig.Field fld)
    {
        // A `@typeInfo(T)` payload field (road-to-zig-std S5) folds to a literal before any
        // runtime meaning is considered — the base is a comptime `std.builtin.Type` value, not
        // a variable or a container, so no other arm below could resolve it. The member-LIST
        // use (`field_names.len`) is checked first: its base is itself a payload field, so the
        // plain payload fold would see `.len` on a list and have nothing to say about it.
        if (TryFoldTypeInfoListValue(expr, out var tiListValue)) { return tiListValue; }
        if (TryFoldTypeInfoValue(expr, out var tiValue)) { return tiValue; }
        // A comptime constant a MODULE exports — `builtin.link_libc`, `builtin.cpu.arch`
        // (road-to-zig-std S3a). Restricted to module-rooted reads on purpose: a local struct
        // constant's field access still lowers to an ordinary runtime field read, so nothing
        // that worked before changes shape. A cross-module constant had no lowering at all.
        if (TryFoldImportedComptimeValue(expr, out var importedValue)) { return importedValue; }
        var fieldName = Tok(fld.Arg2);
        // `E.member` where E names an error set (Milestone X, part 2): the set-qualified form of `error.member`, the same
        // flat code. A USE as a value: bound to a const/var, compared (`x == E.member`), a `catch`/`switch` operand. The
        // error-RETURN form is handled in LowerReturn. A member that is not in the set is refused. Ahead of the module
        // paths below, which would read `util.E` of `util.E.member` as a value const.
        if (TryErrorSetMember(expr, out var esSet, out var esSpelled, out var esMember))
        {
            ValidateSetMember(esSet, esSpelled, esMember);
            return LowerErrorLit(esMember, esSet);
        }
        // A dotted std path used as a VALUE (Milestone F): the C-heap default
        // (`std.heap.page_allocator`/`c_allocator`) materializes a runtime Allocator; a std
        // TYPE used as a value, or any unmodeled std path, errors. (A `.alloc(…)` /
        // `.init(…)` CALL never reaches here — the callee Field goes through LowerMethodCall.)
        // `std.Target.x86.cpu.x86_64_v3` — a VALUE const (or an enum member) of a container ANOTHER
        // module declares, named through the module path: lowered in the owning module, where its
        // initializer resolves (the target-identity segment T3: a CPU model for builtin.cpu).
        if (fld.Arg0.Content is Zig.Field && !IsCuratedStdPath(fld.Arg0)
            && TryResolveModuleNestedType(fld.Arg0) is { Type: var moduleType, Owner: var moduleOwner })
        {
            // Only a member the enum has: its body's `const`, `var` and functions are found below (GH #453).
            if (moduleType.Unqualified is CType.Enum moduleEnum
                && moduleOwner.TryEnumMember(fieldName, moduleEnum) is { } moduleEnumMember)
            {
                return moduleEnumMember;
            }
            if (ContainerTypeName(moduleType) is { } moduleContainer
                && moduleOwner._containerConsts.TryGetValue(moduleContainer, out var moduleConsts)
                && moduleConsts.TryGetValue(fieldName, out var moduleEntry))
            {
                return moduleOwner.LowerContainerConst(moduleContainer, fieldName, moduleEntry.typeItem, moduleEntry.rhs);
            }
        }
        // `builtin.cpu` as a VALUE (`cacheLineForCpu(builtin.cpu)`): a top-level value const of the module
        // the base names, lowered there on demand.
        if (!IsCuratedStdPath(fld.Arg0) && !TryResolveStdPath(expr, out _)
            && ResolveModulePath(fld.Arg0) is { Lowering: { } constModule }
            && constModule.LowerExportedValueConst(fieldName) is { } moduleConst)
        {
            return moduleConst;
        }
        // A module's top-level FUNCTION as a value (`const f = util.helper;`, `&root.helper`): declared on
        // demand in its own module, then a function reference exactly as a bare `helper` is.
        if (!IsCuratedStdPath(fld.Arg0) && !TryResolveStdPath(expr, out _)
            && ResolveModulePath(fld.Arg0) is { Lowering: { } fnModule }
            && fnModule.ResolveExportedDecl(fieldName, raiseIfSkipped: true) is { Sym.Kind: SymKind.Func } fnDecl)
        {
            if (fnDecl.Owner.IsGenericTemplate(fnDecl.Sym))
            {
                throw new IrUnsupportedException(
                    $"zig: generic function '{fieldName}' used as a value (it has no single address) is not supported");
            }
            return FunctionValue(fnDecl.Sym);
        }
        // `std.options.fmt_max_depth`: a FIELD of a module's value const (`pub const options: Options = …`
        // in std.zig), the const lowered in its own module and the field read off it.
        if (fld.Arg0.Content is Zig.Field { Arg0: var constModulePath, Arg2: var constNameTok }
            && !IsCuratedStdPath(constModulePath)
            && ResolveModulePath(constModulePath) is { Lowering: { } aggregateModule })
        {
            // A default-initialized const: only the field's default, so its struct need not lower whole.
            if (aggregateModule.LowerDefaultedConstField(Tok(constNameTok), fieldName) is { } defaulted) { return defaulted; }
            if (aggregateModule.LowerExportedValueConst(Tok(constNameTok)) is { } aggregateConst
                && _ir.StructFieldType(aggregateConst.Type, fieldName) is not null)
            {
                return LowerFieldOfValue(aggregateConst, fld.Arg0, fieldName);
            }
        }
        if (TryResolveStdPath(expr, out var stdPath))
        {
            // Both default-allocator value rows are the C heap today, so a value use
            // materializes the one runtime fat pointer; a distinct AllocKind row would
            // switch on the kind here. A curated TYPE path used as a value gets the
            // specific "type, not a value" message; the rest the registry-derived list.
            if (ZigCuratedStd.Find(stdPath, CuratedShape.Value) is not null) { return MaterializeCHeap(); }
            // Any other std VALUE (`std.atomic.cache_line`, array_list's growth policy) is the real
            // std's: a top-level value const of the module the path names, lowered there.
            if (!IsCuratedTypePath(stdPath)
                && ResolveModulePath(fld.Arg0) is { Lowering: { } valueOwner }
                && valueOwner.LowerExportedValueConst(fieldName) is { } exportedValue)
            {
                return exportedValue;
            }
            throw new IrUnsupportedException(
                IsCuratedTypePath(stdPath)
                    ? $"zig `{stdPath}` is a type, not a value"
                    : $"zig std path `{stdPath}` is not modeled (values: {string.Join(" / ", ZigCuratedStd.Paths(CuratedShape.Value))})");
        }
        // A member of a CONTAINER, however the base spells it: a name (`Type.NAME`, only when no symbol of that name is in
        // scope), a type call (`Decimal(T).min_exponent`, std.fmt.parse_float's convertSlow; `G(u8).s`) or a dotted path
        // (`Outer.Inner.NAME`, an alias `C.I.s`, another module's `m.C.s`, a re-exported module's `m.n.N.s`). The base
        // resolves once, for every arm below.
        var baseNamesValue = fld.Arg0.Content is Zig.Ident baseIdent && _symbols.Resolve(Tok(baseIdent.Arg0)) is not null;
        var baseType = MemberBaseType(fld.Arg0)
            ?? (fld.Arg0.Content is Zig.Field && !IsCuratedStdPath(fld.Arg0) ? TryResolveModuleNestedType(fld.Arg0)?.Type : null);
        var baseContainer = !baseNamesValue && baseType is not null ? ContainerTypeName(baseType) : null;
        if (baseContainer is not null)
        {
            // A namespaced container const: re-lower its RHS (comptime; inlined per use), in the module that declares it.
            if (TryLowerContainerConstAnywhere(baseContainer, fieldName) is { } containerConst) { return containerConst; }
            // A namespaced container `var` (Milestone R, part 6): the mangled global's VarRef, an lvalue, so
            // `Type.name = x` / `+= x` write through it (GH #453).
            if (TryLowerContainerVarAnywhere(baseContainer, fieldName) is { } containerVar) { return containerVar; }
        }
        if (baseType is not null && MemberOfEnum(baseType, fieldName) is { } enumMember)
        {
            return enumMember;
        }
        // `Allocating.drain` — a container's own FUNCTION named as a value (std.Io.Writer.Allocating's vtable
        // literal, `.drain = Allocating.drain`): declared on demand, then a function reference as a bare one is.
        // Declared by the module that owns the container, as a static call through the same path is (GH #453).
        if (baseContainer is not null)
        {
            var owner = _moduleGraph?.OwnerOfContainer(baseContainer) ?? this;
            if (owner.EnsureMethodDeclared(baseContainer, fieldName) is { Kind: SymKind.Func } containerFn)
            {
                return owner._genericFns.ContainsKey(containerFn)
                    ? throw new IrUnsupportedException(
                        $"zig: generic function '{fieldName}' used as a value (it has no single address) is not supported")
                    : FunctionValue(containerFn);
            }
            // The base is a type, so there is no value to read a field off: name what it does not declare. A file's own
            // struct is left to the value path, its top-level declarations being the module's.
            if (baseContainer != owner._fileContainer)
            {
                throw new IrUnsupportedException(
                    $"zig: '{baseContainer}' has no `const`, `var`, enum member or function '{fieldName}'");
            }
        }
        return LowerFieldOfValue(LowerExpr(fld.Arg0), fld.Arg0, fieldName);
    }

    /// <summary>The tuple that a value is, or that it points at, which zig dereferences by itself. Null for any other
    /// value.</summary>
    private static CExpr? TupleOf(CExpr value) => value.Type.Unqualified switch
    {
        CType.Tuple => value,
        CType.Pointer { Pointee: { Unqualified: CType.Tuple } pointee } => new Unary(UnOp.Deref, value) { Type = pointee, IsLValue = true },
        _ => null,
    };

    /// <summary>The element at <paramref name="position"/> of <paramref name="tuple"/>, which names a place when that
    /// does.</summary>
    private static TupleIndex ElementOfTuple(CExpr tuple, CType.Tuple type, int position)
        => new(tuple, position, type.Elements[position]) { Type = type.Elements[position], IsLValue = tuple.IsLValue };

    /// <summary>The <c>.len</c> of <paramref name="value"/>, which its type alone tells. What evaluating the value does is done all
    /// the same.</summary>
    private CExpr LengthOfType(CExpr value, int length)
    {
        if (_comptimeDepth == 0 && HasEffect(value)) { _ = ExprOperands.IsPlace(value) ? Renameable(".len", value) : Rereadable(".len", value); }
        return ZigLen(length);
    }

    /// <summary>The field <paramref name="fieldName"/> of the value <paramref name="structExpr"/>, lowered from
    /// <paramref name="baseItem"/>: a struct's, a slice's or an array's, read through a pointer when the value is one.</summary>
    private CExpr LowerFieldOfValue(CExpr structExpr, Item baseItem, string fieldName)
    {
        var arrow = structExpr.Type.Unqualified is CType.Pointer;   // Zig `p.x` auto-derefs
        // Slice `.len` / `.ptr` — the runtime Slice<T> exposes `Len` (ulong) and
        // `Ptr` (T*); a `[]const T`'s `.ptr` is a pointer-to-const. Through a single pointer to a slice too, which zig
        // auto-dereferences (`e.key_ptr.len` with `key_ptr: *[]const u8`, std.StringHashMap's iterator, task #118).
        if ((structExpr.Type.Unqualified as CType.Slice
             ?? (structExpr.Type.Unqualified is CType.Pointer { Pointee.Unqualified: CType.Slice pointedSlice } ? pointedSlice : null))
            is { } slc)
        {
            return fieldName switch
            {
                "len" => new Member(structExpr, "Len", arrow) { Type = CType.ULong, IsLValue = true },
                "ptr" => new Member(structExpr, "Ptr", arrow) { Type = new CType.Pointer(slc.Element), IsLValue = true },
                _ => throw new IrUnsupportedException($"slice has no field '{fieldName}' (only .len / .ptr)"),
            };
        }
        // A field row of the receiver's curated runtime type (wall-plan W0: `std.ArrayList(T)`'s `items`, the
        // occupied prefix as a mutable `[]T`, and `capacity`); anything else is a clear error.
        if (ZigCuratedStd.PathOfType(structExpr.Type) is { } fieldOwner && ZigCuratedStd.MembersOf(fieldOwner, CuratedShape.Field).Any())
        {
            return ZigCuratedStd.FindMember(fieldOwner, fieldName, CuratedShape.Field) is { } fieldRow
                ? LowerCuratedMember(fieldRow, new CuratedMemberCall(fieldName, [], structExpr, baseItem, Arrow: arrow))
                : throw new IrUnsupportedException(
                    $"zig {fieldOwner} has no modeled field '{fieldName}' (only "
                    + string.Join(" / ", ZigCuratedStd.MembersOf(fieldOwner, CuratedShape.Field).Select(r => "." + r.Member)) + ")");
        }
        // Fixed-array `.len` — a `[N]T`'s length is the comptime-known element count N
        // (Zig). The array lowered to a pointer (no runtime length field), so fold to a
        // literal. A fixed array has no `.ptr` (that's a slice / many-item-pointer field —
        // take `&arr` for a pointer); reject any other field clearly.
        if (structExpr.Type.Unqualified is CType.Array arrTy)
        {
            if (fieldName != "len")
            {
                throw new IrUnsupportedException($"array has no field '{fieldName}' (only .len)");
            }
            if (arrTy.Count is not int arrLen)
            {
                throw new IrUnsupportedException("array `.len` requires a compile-time-known length");
            }
            // A string literal is `*const [N:0]u8` — its `.len` is N, while the lowered array
            // type counts the NUL too (C's `char[N+1]`), as CoerceToSlice already accounts for.
            if (IsStringLiteralValue(structExpr)) { arrLen--; }
            return LengthOfType(structExpr, arrLen);
        }
        // A TUPLE's `.len` is its element count (std.StaticStringMap.initComptime's `kvs_list.len` over `.{ .{ "one", 1 }, … }`).
        if (fieldName == "len" && TupleOf(structExpr) is { Type.Unqualified: CType.Tuple lenTuple }) { return LengthOfType(structExpr, lenTuple.Elements.Count); }
        // A TUPLE's `@"0"` field (std.StaticStringMap's `kv.@"0"`, task #100): its element by position, as `t[0]`. The
        // name arrives legalized (`_0`); a tuple has no named fields, so a numeric one is always a position.
        if (TupleOf(structExpr) is { Type.Unqualified: CType.Tuple fieldTuple } tuple
            && int.TryParse(fieldName.TrimStart('_'), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var position))
        {
            if (position >= fieldTuple.Elements.Count)
            {
                throw new CompileException(
                    $"zig: index {position} outside tuple of length {fieldTuple.Elements.Count}");
            }
            return ElementOfTuple(tuple, fieldTuple, position);
        }
        // `.len` through a pointer to an array (`tables.len` with `tables = &small`, std.fmt.float.render's table
        // pointers): the pointee's comptime count, as zig reads it.
        if (fieldName == "len" && structExpr.Type.Unqualified is CType.Pointer { Pointee: var lenPointee }
            && lenPointee.Unqualified is CType.Array { Count: int ptrArrLen })
        {
            return LengthOfType(structExpr, ptrArrLen);
        }
        // `.ptr` through a pointer to an array (`slice.ptr` with `slice = &arr`, std.mem.reverseIterator, task #147): the
        // many-item pointer to its first element, the same address.
        if (fieldName == "ptr" && structExpr.Type.Unqualified is CType.Pointer { Pointee: var ptrPointee }
            && ptrPointee.Unqualified is CType.Array ptrArray)
        {
            var firstElem = new CType.Pointer(ptrPointee.IsConst ? ptrArray.Element.WithQuals(TypeQual.Const) : ptrArray.Element);
            return new Cast(firstElem, structExpr) { Type = firstElem };
        }
        // Tagged-union payload access `u.variant` → `u.__payload.variant` (unchecked,
        // like Zig's release-mode field access; the tag isn't a user-facing field).
        if (TryContainerName(structExpr.Type, out var cname)
            && _unions.TryGetValue(cname, out var uinfo)
            && uinfo.Variants.TryGetValue(fieldName, out var vpayload))
        {
            // A void variant has no storage: the read is the void value, which the backend spells without the access. So
            // the base is not evaluated there, and one that may have an effect (`mk().b`) runs first, into a temp.
            if (vpayload.Unqualified is CType.VoidType)
            {
                if (!IsPureReread(structExpr))
                {
                    structExpr = HoistLowered($"read of the void variant .{fieldName} through a side-effecting operand", new List<CStmt>(), structExpr);
                }
                return new Member(structExpr, fieldName, arrow) { Type = CType.Void, IsLValue = true };
            }
            if (uinfo.PayloadTypeName is { } payloadName)
            {
                var payloadBase = new Member(structExpr, uinfo.PayloadFieldName, arrow) { Type = new CType.Named(payloadName), IsLValue = true };
                return new Member(payloadBase, fieldName, false) { Type = vpayload, IsLValue = true };
            }
        }
        var ftype = _ir.StructFieldType(structExpr.Type, fieldName)
            ?? throw new IrUnsupportedException($"no field '{fieldName}' on type {structExpr.Type.Describe()}");
        return new Member(structExpr, fieldName, arrow) { Type = ftype, IsLValue = true };
    }
}
