#nullable enable

using System;
using System.IO;
using System.Text.RegularExpressions;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// C# lets no member have the name of its type (CS0542). In C the members of a struct are a name space of their own, and
/// <c>struct list { struct list *list; }</c> is ordinary, so the back end gives such a field another name wherever it writes one
/// (<c>CSharpBackend.FieldName</c>, GH #652). End-to-end in <c>member-named-like-struct/</c> (gcc-matched).
/// </summary>
[Collection("MemberNamedLikeStruct")]
public sealed class MemberNamedLikeStructTests
{
    private static T With<T>(string source, string extension, Func<string, T> compile)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-members-{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, source);
        try { return compile(path); }
        finally { File.Delete(path); }
    }

    private static string Emit(string source, string extension = ".c") => With(source, extension, path => Compiler.EmitCSharp([path]));

    [Theory]
    [InlineData("struct s { int s; }; int main(void) { struct s x = { 1 }; return x.s; }", "return x.__dotcc_id_s;")]
    [InlineData("struct s { int s; }; int main(void) { struct s x = { 1 }; return x.s; }", "new s { __dotcc_id_s = 1 }")]
    [InlineData("struct s { struct s *s; }; int f(struct s *p) { return p->s->s == 0; } int main(void) { return 0; }", "(p->__dotcc_id_s->__dotcc_id_s == null)")]
    [InlineData("union u { int u; long l; }; int main(void) { union u x = { 1 }; return x.u; }", "public int __dotcc_id_u;")]
    [InlineData("typedef struct { int t; } t; int main(void) { t x = { 1 }; return x.t; }", "return x.__dotcc_id_t;")]
    [InlineData("struct b { unsigned a : 3, b : 5; }; int main(void) { struct b x = { 1, 2 }; return x.b; }", "public uint __dotcc_id_b { get =>")]
    [InlineData("struct a { int a[2]; }; int main(void) { struct a x = { { 1, 2 } }; return x.a[1]; }", "a.__dotcc_init(new a {  }, __dotcc_id_a: [1, 2])")]
    [InlineData("struct a { int a[2]; }; struct a x = { { 1, 2 } }; int main(void) { return x.a[1]; }", "->__dotcc_id_a")]
    [InlineData("struct n { int new; }; struct new { int new; }; int main(void) { struct n x = { 1 }; struct new y = { 2 }; return x.new + y.new; }", "return x.@new + y.__dotcc_id_new;")]
    [InlineData("#include <stddef.h>\nstruct s { char c; int s; }; struct t { long l; struct s t; }; int main(void) { return (int)offsetof(struct t, t.s); }", "->__dotcc_id_t.__dotcc_id_s")]
    [InlineData("struct s { int s; }; struct t { struct s s; }; int main(void) { struct t x = { { 1 } }; return x.s.s; }", "return x.s.__dotcc_id_s;")]
    public void Such_a_member_has_another_name_wherever_it_is_named(string source, string expected) => Emit(source).ShouldContain(expected);

    /// <summary>Only the names of the two decide, not what else a unit declares, so any two objects link.</summary>
    [Fact]
    public void Two_objects_agree_on_the_name()
    {
        const string type = "struct list { int v; struct list *list; };\n";
        static string Record(string obj) => Regex.Match(obj, @"//!!dotcc-obj type:list\n(.*?)(?=\n//!!|\z)", RegexOptions.Singleline).Groups[1].Value;
        var one = With(type + "struct list a; int main(void) { return a.list != 0; }", ".c", path => Compiler.EmitObject(path));
        var other = With(type + "int list; int f(struct list *p) { return p->v + list; }", ".c", path => Compiler.EmitObject(path));
        Record(one).ShouldContain("public unsafe list* __dotcc_id_list;");
        Record(other).ShouldBe(Record(one));
    }

    [Fact]
    public void An_enumerator_may_have_the_name_of_its_enum()
        => Emit("enum color { color, RED }; int main(void) { return color + RED; }").ShouldContain("return (int)color.color + (int)color.RED;");

    [Theory]
    [InlineData("const S = struct { S: u8 }; pub fn main() u8 { const x = S{ .S = 42 }; return x.S; }", "return x.__dotcc_id_S;")]
    [InlineData("const P = packed struct { a: u4, P: u4 }; pub fn main() u8 { const x = P{ .a = 1, .P = 2 }; return x.P; }", "return x.__dotcc_id_P;")]
    [InlineData("const S = struct { S: u8 = 7 }; pub fn main() u8 { const x: S = .{}; return x.S; }", "new S { __dotcc_id_S = 7 }")]
    public void A_zig_field_named_like_its_container(string source, string expected) => Emit(source, ".zig").ShouldContain(expected);
}
