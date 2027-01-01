#nullable enable

using System.Numerics;
using System.Runtime.CompilerServices;
using DotCC.Ir;
using DotCC.Libc;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The layout model against the types of the runtime that a field can have. An array bound over a <c>@sizeOf</c> or <c>sizeof</c> is the
/// model's number, and so is the offset in the address of a member, where the field itself has the size .NET gives it.
/// </summary>
public sealed class RuntimeTypeSizeTests
{
    [Fact]
    public unsafe void The_model_has_the_size_of_each_type_of_the_runtime()
    {
        var model = new IrModule();
        model.SizeOfConst(new CType.Allocator()).ShouldBe(sizeof(Allocator));
        model.SizeOfConst(new CType.Slice(CType.Long)).ShouldBe(Unsafe.SizeOf<Slice<long>>());
        model.SizeOfConst(new CType.Slice(CType.Long.WithQuals(TypeQual.Const))).ShouldBe(Unsafe.SizeOf<ConstSlice<long>>());
        model.SizeOfConst(new CType.ZigList(CType.UChar)).ShouldBe(Unsafe.SizeOf<ZigList<byte>>());
        model.SizeOfConst(new CType.ErrorUnion(CType.Long)).ShouldBe(Unsafe.SizeOf<ErrUnion<long>>());
        model.SizeOfConst(new CType.Optional(CType.Long)).ShouldBe(Unsafe.SizeOf<long?>());
        model.SizeOfConst(CType.Float128).ShouldBe(sizeof(Float128));
        model.SizeOfConst(CType.Complex).ShouldBe(sizeof(Complex));
        model.SizeOfConst(CType.Bool).ShouldBe(sizeof(CBool));
    }
}
