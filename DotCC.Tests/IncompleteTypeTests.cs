#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// A struct or union without a definition in scope is incomplete (C11 6.2.5p22): a program can point to it and pass the pointer
/// on, and that is all. Every use that needs its size or its members is an error, in gcc's words.
/// </summary>
[Collection("Tags")]
public sealed class IncompleteTypeTests
{
    private static string Emit(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-incomplete-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }, emit: EmitMode.Translation, dialect: CDialect.Parse("c23")); }
        finally { File.Delete(path); }
    }

    private const string Main = "\nint main(void) { return 0; }\n";

    [Theory]
    [InlineData("struct s x;", "storage size of 'x' isn't known")]
    [InlineData("static struct s x;", "storage size of 'x' isn't known")]
    [InlineData("typedef struct s T; T x;", "storage size of 'x' isn't known")]
    [InlineData("struct s x[2];", "array type has incomplete element type 'struct s'")]
    [InlineData("extern struct s x[];", "array type has incomplete element type 'struct s'")]
    [InlineData("int f(struct s x[]);", "array type has incomplete element type 'struct s'")]
    [InlineData("struct t { struct s x; };", "field 'x' has incomplete type")]
    [InlineData("struct t { struct t x; };", "field 'x' has incomplete type")]
    [InlineData("struct t { int n; struct s x[]; };", "array type has incomplete element type 'struct s'")]
    [InlineData("int f(struct s x) { return 0; }", "parameter 1 ('x') has incomplete type")]
    [InlineData("struct s f(void) { }", "return type is an incomplete type")]
    [InlineData("int n = sizeof(struct s);", "invalid application of 'sizeof' to incomplete type 'struct s'")]
    [InlineData("int n = _Alignof(union u);", "invalid application of '_Alignof' to incomplete type 'union u'")]
    [InlineData("#include <stddef.h>\nint n = offsetof(struct s, a);", "invalid use of undefined type 'struct s'")]
    public void A_declaration_needs_a_complete_type(string declaration, string error) =>
        Should.Throw<CompileException>(() => Emit(declaration + Main)).Message.ShouldContain(error);

    [Theory]
    [InlineData("struct s x; return 0;", "storage size of 'x' isn't known")]
    [InlineData("static struct s x; return 0;", "storage size of 'x' isn't known")]
    [InlineData("return p->a;", "invalid use of undefined type 'struct s'")]
    [InlineData("return (*p).a;", "invalid use of undefined type 'struct s'")]
    [InlineData("return p[0].a;", "invalid use of undefined type 'struct s'")]
    [InlineData("*p = *q; return 0;", "invalid use of undefined type 'struct s'")]
    [InlineData("return p - q;", "invalid use of undefined type 'struct s'")]
    [InlineData("p++; return 0;", "invalid use of undefined type 'struct s'")]
    [InlineData("p += 1; return 0;", "invalid use of undefined type 'struct s'")]
    [InlineData("make(); return 0;", "invalid use of undefined type 'struct s'")]
    [InlineData("return sizeof *p;", "invalid application of 'sizeof' to incomplete type 'struct s'")]
    [InlineData("return &(struct s){ 0 } == p;", "invalid use of undefined type 'struct s'")]
    // The definition is out of scope, or not reached yet.
    [InlineData("{ struct s { int a; } x = { 1 }; } struct s x; return 0;", "storage size of 'x' isn't known")]
    [InlineData("struct done; struct done *d = 0; return d->a;", "invalid use of undefined type 'struct done'")]
    [InlineData("struct later *l = 0; return l->a;", "invalid use of undefined type 'struct later'")]
    public void An_expression_needs_a_complete_type(string body, string error) =>
        Should.Throw<CompileException>(() => Emit("struct done { int a; }; struct s make(void); int f(struct s *p, struct s *q) { " + body + " }\nstruct later { int a; };" + Main))
            .Message.ShouldContain(error);

    /// <summary>What needs neither size nor members is fine, and so is an object whose type the file completes later.</summary>
    [Theory]
    [InlineData("struct s *f(struct s *p) { return &*p; }")]
    [InlineData("int f(struct s *p, struct s *q) { return p == q ? sizeof p : sizeof(struct s *); }")]
    [InlineData("extern struct s x; struct s *f(void) { return &x; }")]
    [InlineData("struct s f(void); int g(struct s x); struct s (*h)(struct s) = 0;")]
    [InlineData("int f(struct s *p) { typeof(*p) *q = p; return q == p; }")]
    [InlineData("struct s x; struct s { int a; }; int f(void) { return x.a; }")]
    [InlineData("typedef struct s T; T *p; struct s { int a; }; int f(T x) { return x.a + p->a; }")]
    [InlineData("#include <dirent.h>\nint f(DIR *d) { struct dirent *e = readdir(d); return e->d_name[0]; }")]
    [InlineData("#include <stdio.h>\nint f(FILE *a, FILE *b) { return a == b; }")]
    public void A_pointer_does_not(string program) => Emit(program + Main);
}
