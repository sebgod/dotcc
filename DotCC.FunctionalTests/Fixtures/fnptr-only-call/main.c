/* A function that has nothing of pointers in it but a call through a variable
   that holds one. In C# that call needs an unsafe context too (GH #654). */

#include <stdio.h>

struct pair { int a, b; };

static int twice(int x) { return 2 * x; }
static int thrice(int x) { return 3 * x; }
static double half(double x) { return x / 2; }
static struct pair both(int x) { struct pair p = { x, x + 1 }; return p; }
static int calls;
static void count(void) { calls++; }

typedef int unary(int);

static int (*op)(int) = twice;
int (*shared)(int) = thrice;
static unary *const fixed = twice;
static double (*real)(double) = half;
static struct pair (*make)(int) = both;
static void (*tick)(void) = count;

static int by_op(int x) { return op(x); }
static int by_shared(int x) { return shared(op(x)); }
static int by_fixed(int x) { return fixed(x) + (fixed)(x); }
static int by_real(int x) { return (int)real(x); }
static int by_make(int x) { return make(x).b; }
static int by_local(int x) { static int (*own)(int) = thrice; return own(x); }

static int in_loop(int n)
{
    int i;
    for (i = 1; op(i) < n; i = op(i)) { tick(); }
    return i;
}

static int in_switch(int x)
{
    switch (op(x)) {
    case 2: return 20;
    default: return op(x) > 6 ? 60 : 0;
    }
}

int main(void)
{
    printf("%d %d %d\n", by_op(5), by_shared(5), by_fixed(5));
    printf("%d %d %d\n", by_real(10), by_make(5), by_local(5));
    printf("%d %d %d\n", in_loop(100), in_switch(1), in_switch(4));
    printf("%d\n", calls);
    return 0;
}
