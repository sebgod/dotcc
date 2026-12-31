/* In C a local's scope begins where it is declared, so a name can mean the global
   one first and then the local one in the same block. In C# the local has the
   whole block. */
#include <stdio.h>

static int n = 40;
static char *text = "global";
static int twice(int x) { return 2 * x; }
static int apply(int (*f)(int), int x) { return f(x); }

static int object(void) { int a = n; int n = 2; return a + n; }
static int function(void) { int a = twice(20); int twice = 2; return a + twice; }
static int address(void) { int a = apply(twice, 20); int twice = 2; return a + twice; }
static int inner(void) { int a = 0; { { a += n; } } { int n = 1; a += n; } int n = 1; return a + n; }
static int array(void) { int a = n; int n[2] = { 1, 1 }; return a + n[0] + n[1]; }
static int after_loop(void) { int a; for (a = n; a < 42; a++) { } int n = 0; return a + n; }
static int pointer(void) { char **p = &text; char *text = "local"; return (*p)[0] * 1000 + text[0]; }
static int is_static(void) { int a = n; static int n = 2; return a + n++; }

int main(void)
{
    int printed = printf("%d %d %d\n", object(), function(), address());
    int printf = printed;
    puts(printf == 9 ? "nine" : "not nine");
    fprintf(stdout, "%d %d %d\n", inner(), array(), after_loop());
    fprintf(stdout, "%d %d %d\n", pointer(), is_static() + is_static(), n);
    return 0;
}
