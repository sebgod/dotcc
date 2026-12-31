/* A program may use any name for its own things, also those of .NET (`Path`, `Math`), those of dotcc's
 * runtime (`Libc`, `Unit`, `Slice`) and what the C# around a program uses by itself (`System`, `Cond`,
 * `GetType`). */
#include <setjmp.h>
#include <stdarg.h>
#include <stdio.h>

struct Path { int File; char Buffer[4]; };
struct Unit { int GetType; struct Unit *Next; };
struct System { unsigned Equals : 3; unsigned ToString : 5; };
union Alignment { int Int32; char Bytes[4]; };
enum Thread { Running = 1, Stopped = 4 };
enum Libc { Finalize = 7 };
typedef struct { int Length; } String;
typedef struct Slice { int items[2]; } Slice;
typedef int (*Action)(int);
typedef unsigned char Object;
struct Program;

static int Console = 10;
int System = 1;
static int Math(int x) { return x + System; }
int Cond(int Libc) { return !Libc; }
static int Equals(int a, int b) { return a == b; }
static int ReferenceEquals(const struct Path *a, const struct Path *b) { return a == b; }
static Action Func[] = { Math, Cond };

/* Names of the runtime's C# types behind <stdarg.h> and <setjmp.h>. */
static int VaList(int VaArg, ...) {
    va_list _va;
    int LongJmpToken = 0;
    va_start(_va, VaArg);
    while (VaArg-- > 0) { LongJmpToken += va_arg(_va, int); }
    va_end(_va);
    return LongJmpToken;
}

static int Exception(int Task) {
    jmp_buf Environment;
    if (setjmp(Environment) == 0) { longjmp(Environment, Task); }
    return Task + 1;
}

static int locals(int System, int DotCC, volatile int Unsafe) {
    static int Atomic = 5;
    int _ = 2, Cond = 3;
    char Libc[] = "abc";
    int Unit[3] = { 1, 2, 3 };
    if (Cond) { Atomic++; }
    if (!System) { goto Equals; }
    Unsafe;
    return System / Cond + DotCC % _ + Unsafe + Atomic + Libc[0] + Unit[2];
Equals:
    return -1;
}

int main(void) {
    struct Path Path = { 3, "ab" }, *File = &Path;
    struct Unit Unit = { 4, 0 }, Next = { 5, &Unit };
    struct System Flags = { 5, 17 };
    union Alignment Alignment;
    enum Thread Thread = Stopped;
    enum Libc Libc = Finalize;
    String String = { 6 };
    Slice Slice = { { 7, 8 } };
    Object Object = 200;
    struct Program *Program = 0;
    double Double = 1.5;

    Alignment.Int32 = 0;
    Alignment.Bytes[0] = 9;
    printf("%d %s %d\n", File->File, File->Buffer, ReferenceEquals(File, &Path));
    printf("%d %d %u %u\n", Unit.GetType, Next.Next->GetType, Flags.Equals, Flags.ToString);
    printf("%d %d %d\n", Alignment.Bytes[0], Thread + Running, Libc);
    printf("%d %d %d %d\n", String.Length, Slice.items[1], Object, Program == 0);
    printf("%d %d %d %.1f\n", Console, Func[0](41), Func[1](0), Double);
    printf("%d %d %d\n", Equals(1, 1), VaList(3, 1, 2, 3), Exception(11));
    printf("%d\n", locals(12, 13, 14));
    printf("%d\n", locals(0, 0, 0));
    return 0;
}
