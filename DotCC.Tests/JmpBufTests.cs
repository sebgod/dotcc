#nullable enable

using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// A <c>jmp_buf</c> is an array of numbers (C11 7.13p2). It held an object of the runtime before, which the garbage collector
/// lost in memory from <c>malloc</c> (the program ended in "Internal CLR error"), of which C# makes no array, and which a function
/// got a copy of instead of its caller's. End to end in the <c>setjmp-buffers/</c> fixture.
/// </summary>
[Collection("JmpBuf")]
public sealed class JmpBufTests
{
    private static string Emit(string body)
    {
        var src = Path.Combine(Path.GetTempPath(), $"dotcc-jb-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(src, "#include <setjmp.h>\n" + body);
        try { return Compiler.EmitCSharp(new[] { src }); }
        finally { File.Delete(src); }
    }

    [Fact]
    public void A_buffer_in_a_struct_is_numbers_in_it()
        => Emit("""
            struct task { int id; jmp_buf back; };
            int main(void) { return sizeof(struct task) == sizeof(int) * 2 + sizeof(jmp_buf); }
            """).ShouldContain("public unsafe fixed long back[1];");

    [Fact]
    public void Several_buffers_are_one_array()
        => Emit("""
            int main(void) { jmp_buf two[2]; if (setjmp(two[1]) == 0) { longjmp(two[1], 1); } else { return 3; } return 0; }
            """).ShouldContain("long* two = stackalloc long[2];");

    [Fact]
    public void A_function_that_is_given_a_buffer_arms_its_caller_s()
    {
        var emitted = Emit("""
            static int guarded(jmp_buf back, void (*work)(void)) { if (setjmp(back) == 0) { work(); return 0; } else { return 1; } }
            static jmp_buf shared;
            static void fails(void) { longjmp(shared, 1); }
            int main(void) { return guarded(shared, fails); }
            """);
        emitted.ShouldContain("int guarded(long* back, ");
        emitted.ShouldContain("Libc.__setjmp_arm(back)");
    }

    [Fact]
    public void The_buffer_s_expression_is_evaluated_once()
    {
        var emitted = Emit("""
            static jmp_buf handlers[4];
            static int top;
            int main(void) { if (setjmp(handlers[top++]) == 0) { longjmp(handlers[--top], 1); } else { return 5; } return 0; }
            """);
        emitted.Split("top++").Length.ShouldBe(2, emitted);
    }
}
