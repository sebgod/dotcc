/* Unary plus (C89) — a value-preserving no-op beyond the integer promotions.
 * Patterns from chibi-scheme: `+1` as a call argument (vm.c's
 * sexp_inc_context_depth(ctx, +1)) and the branch-free sign trick
 * `(+1 | (x >> 63))` (sexp_fx_sign). Also `sizeof(S) + n`, whose `+` must bind
 * as binary rather than be read as a cast `sizeof((S) + n)` (the grammar's
 * cast-expression tier keeps a cast out of sizeof's operand). Two signs in a
 * row, which macros write, stay two signs: `+ +b` is no `++b`. */
#include <stdio.h>

struct pair { long a, b; };

static long sign(long x) {
    return (+1 | (x >> (sizeof(long) * 8 - 1)));
}

static long add(long base, long delta) { return base + delta; }

#define TWICE(x) x x

static int plus(int b) { int c = + +b; return b * 100 + c; }
static int minus(int b) { int c = - -b; return b * 100 + c; }
static int steps(int a, int b) { return + ++a - - --b; }
static int signs(int a, int b) { return a + + + +b - - - -b + a TWICE(TWICE(-)) b + a TWICE(TWICE(+)) b; }

int main(void) {
    printf("%ld\n", +5L);
    printf("%ld\n", add(10, +1));
    printf("%ld\n", sign(-42));
    printf("%ld\n", sign(42));
    printf("%lu\n", (unsigned long)(sizeof(struct pair) + +4));
    double d = +1.5;
    printf("%g\n", +d);
    printf("%d %d %d %d\n", plus(5), minus(5), steps(5, 9), signs(10, 3));
    return 0;
}
