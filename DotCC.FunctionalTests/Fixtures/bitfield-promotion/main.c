/* A bit-field whose values all fit in int takes part in an expression as an int, whatever type it was declared with
   (C11 6.3.1.1p2), and so does the value of an assignment to one (GH #456). */
#include <stdio.h>
#define T(x) _Generic((x), int: "int", unsigned: "unsigned", long long: "long long", default: "other")
struct V { unsigned a : 5; unsigned b : 31; unsigned c : 32; int d : 7; unsigned e; int s : 32; };
struct U { union { struct { unsigned lo : 3; }; unsigned all; }; };
struct W { struct U u[2]; };
static struct W *get(struct W *w) { return w; }

static void operands(void) {
    struct V v = { 3, 3, 3, 3, 3, 3 }, *p = &v;
    printf("%d %d %d %d %d\n", v.a - 10 < 0, v.b - 10 < 0, v.c - 10 < 0, v.d - 10 < 0, v.e - 10 < 0);
    printf("%d %d %d %d %d\n", -v.a < 0, -v.b < 0, -v.c < 0, ~v.a < 0, +v.a - 4 < 0);
    printf("%d %d %d\n", (v.a) - 10 < 0, p->a - 10 < 0, (*p).a - 10 < 0);
    printf("%d %d %d\n", v.a > -1, v.c > -1, -1 < v.b);
    printf("%d %d %d %d\n", (v.a - 10) / 2, (v.a - 10) >> 1, -7 / v.a, -7 % v.a);
    printf("%s %s %s %s %s %s %s\n", T(v.a + 0), T(-v.a), T(v.a << 1), T(v.a * v.b), T(v.c + 0), T(v.s + 0), T(v.a + 0u));
    long long big = v.a - 10; double real = v.a - 10;
    printf("%lld %g\n", big, real);
    int none = 0;
    printf("%d %d %d\n", (none ? 1 : v.a) - 10 < 0, (none ? v.a : -1) < 0, (none ? 1 : v.c) - 10 < 0);
    switch (v.a - 4) { case -1: printf("minus one\n"); break; default: printf("other\n"); }
    switch (v.a) { case -1: printf("no\n"); break; case 3: printf("three\n"); }
    struct W w = { { { { { 2 } } } } };
    printf("%d %d %d\n", w.u[0].lo - 5 < 0, get(&w)->u[0].lo - 5 < 0, w.u->lo - 5 < 0);
    printf("%d %d\n", v.a, v.b);
}

static void assignments(void) {
    struct V v = { 3, 60, 7 };
    printf("%d ", (v.a = 4) - 10 < 0);
    printf("%d ", (v.a += 1) - 10 < 0);
    printf("%d ", (++v.a) - 10 < 0);
    printf("%d ", (v.a--) - 10 < 0);
    printf("%d\n", (0, v.a) - 10 < 0);
    v.a = 3; v.a /= -1; printf("%d ", v.a);
    v.b %= -7; printf("%d ", v.b);
    int x = -100; x /= v.a; printf("%d ", x);
    x = -100; x %= v.a; printf("%d ", x);
    x = -100; x /= v.c; printf("%d ", x);
    v.a = 1; v.a <<= 4; printf("%d ", v.a);
    v.a -= 17; printf("%d ", v.a);
    v.a *= 0.5; printf("%d\n", v.a);
}

int main(void) { operands(); assignments(); return 0; }
