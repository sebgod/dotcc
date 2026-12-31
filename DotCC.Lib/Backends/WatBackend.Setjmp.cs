#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.Backends;

using DotCC.Ir;

/// <summary><c>setjmp</c> and <c>longjmp</c> over wasm's exceptions.</summary>
internal sealed partial class WatBackend
{
    /// <summary>True once the program uses <c>setjmp</c> or <c>longjmp</c>, which need
    /// <see cref="SetjmpDeclarations"/>.</summary>
    private bool _usesLongjmp;

    /// <summary>What a <c>longjmp</c> throws: the call of a function it goes to, the number of the
    /// <c>setjmp</c> there and the value; and the last number that such a call got.</summary>
    private const string SetjmpDeclarations =
        "  (tag $__longjmp (param i64 i32 i32))\n  (global $__jmpseq (mut i64) (i64.const 0))\n";

    /// <summary>The regions of the function being laid out as a flow graph, each with the block it
    /// starts over at.</summary>
    private readonly List<(SetjmpRegion Region, CfgBlock Start)> _cfgRegions = new();

    /// <summary>What <see cref="SetjmpRegions"/> and the program call: <c>__setjmp_frame()</c>, a
    /// number for this call of the function; <c>setjmp(env, frame, point)</c>, which fills the
    /// buffer and returns 0; and <c>longjmp(env, value)</c>, which throws what the buffer holds
    /// with the value, which C makes 1 when it is 0 (7.13.2.1p4).</summary>
    private void EmitSetjmpCall(Call c)
    {
        _usesLongjmp = true;
        if (c.Callee == "__setjmp_frame")
        {
            Line("global.get $__jmpseq");
            Line("i64.const 1");
            Line("i64.add");
            Line("global.set $__jmpseq");
            Line("global.get $__jmpseq");
            return;
        }
        var env = AcquireScratch("addr");
        EmitExpr(c.Args[0]);
        Line($"local.tee {env}");
        if (c.Callee == "setjmp")
        {
            EmitExpr(c.Args[1]);
            Line("i64.store");
            Line($"local.get {env}");
            EmitExpr(c.Args[2]);
            Line("i32.store offset=8");
            Line("i32.const 0");
            ReleaseScratch("addr");
            return;
        }
        var value = AcquireScratch("i32");
        Line("i64.load");
        Line($"local.get {env}");
        Line("i32.load offset=8");
        EmitExpr(c.Args[1]);
        EmitConvert(c.Args[1].Type, CType.Int);
        Line($"local.tee {value}");
        Line($"local.get {value}");
        Line("i32.eqz");
        Line("i32.add");
        Line("throw $__longjmp");
        ReleaseScratch("i32");
        ReleaseScratch("addr");
        if (c.Type.Unqualified is not CType.VoidType) { Line($"{ValType(c.Type)}.const 0"); }
    }

    /// <summary>Run <paramref name="body"/> in a <c>try</c> inside a <c>loop</c>, and again after a
    /// <c>longjmp</c> to a <c>setjmp</c> of this call of the function. <paramref name="landed"/> is
    /// the end of the handler for one of <paramref name="regions"/> (which share their variables):
    /// it gets the scratch local with the number of the <c>setjmp</c>. The stack pointer comes back
    /// to this function's, which the ones the exception left never restored; any other
    /// <c>longjmp</c> goes on to where it belongs.</summary>
    private void EmitStartingOver(string loop, IReadOnlyList<SetjmpRegion> regions, System.Action body, System.Action<string> landed)
    {
        var sp = AcquireScratch("addr");
        Line("global.get $__sp");
        Line($"local.set {sp}");
        Line($"loop {loop}");
        _indent++;
        Line("try");
        _indent++;
        body();
        _indent--;
        Line("catch $__longjmp");
        _indent++;
        var point = AcquireScratch("i32");
        Line($"local.set ${LocalName(regions[0].Value)}");
        Line($"local.set {point}");
        Line($"local.get ${LocalName(regions[0].Frame)}");
        Line("i64.ne");
        if (regions is [{ Point: null } only])
        {
            Line($"local.get {point}");
            Line($"i32.const {only.Number}");
            Line("i32.ne");
            Line("i32.or");
        }
        Line("if");
        Line("  rethrow 1");
        Line("end");
        Line($"local.get {sp}");
        Line("global.set $__sp");
        landed(point);
        ReleaseScratch("i32");
        Line($"br {loop}");
        _indent--;
        Line("end");
        _indent--;
        Line("end");
        ReleaseScratch("addr");
    }

    /// <summary>A region in structured code: its statements, which start over from the top.</summary>
    private void EmitSetjmpRegion(SetjmpRegion r)
        => EmitStartingOver($"$__sj{r.Number}", [r], () => EmitStmt(r.Body), point => EmitPoint(r, point));

    /// <summary>Tell a region that holds several <c>setjmp</c>s which one to go to.</summary>
    private void EmitPoint(SetjmpRegion r, string point)
    {
        if (r.Point is not { } variable) { return; }
        Line($"local.get {point}");
        Line($"local.set ${LocalName(variable)}");
    }

    /// <summary>The regions of a function laid out as a flow graph. A <c>longjmp</c> can enter the
    /// graph at any block, so one <c>try</c> around the dispatch does for all of them.</summary>
    private void EmitCfgRegions(System.Action dispatch)
    {
        // One that no block goes to has no place in the graph.
        var regions = _cfgRegions.Where(x => x.Start.Index >= 0).ToList();
        if (regions.Count == 0)
        {
            dispatch();
            return;
        }
        EmitStartingOver("$__sj", regions.ConvertAll(x => x.Region), dispatch, point =>
        {
            Line($"i32.const {regions[0].Start.Index}");
            Line("local.set $__lbl");
            EmitPoint(regions[0].Region, point);
            foreach (var (region, start) in regions.Skip(1))
            {
                Line($"local.get {point}");
                Line($"i32.const {region.Number}");
                Line("i32.eq");
                Line("if");
                Line($"  i32.const {start.Index}");
                Line("  local.set $__lbl");
                Line("end");
            }
        });
        Line("unreachable");
    }
}
