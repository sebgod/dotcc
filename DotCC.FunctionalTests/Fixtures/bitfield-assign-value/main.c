/* An assignment to a bit-field has the value the field then holds, cut to its width (C11 6.5.16p3), and so
   have a compound one and a prefix ++ or --, which are assignments too. A postfix step has the old value (GH #451). */
#include <stdio.h>
enum E { E0, E1, E2, E3, E4 };
struct B { int b : 6; unsigned a : 5; short s : 3; unsigned char u : 4; long long w : 40; unsigned long long v : 33; _Bool f : 1; enum E e : 3; unsigned full : 32; signed char sc : 8; };
static struct B g;
static struct B *next(int *n) { ++*n; return &g; }
static void values(void) {
    struct B f = { 31, 31 };
    int r = ++f.b; printf("%d %d\n", r, f.b);
    r = (f.a = 77); printf("%d %d\n", r, (int)f.a);
    r = (f.a += 40); printf("%d %d\n", r, (int)f.a);
    r = --f.b; printf("%d %d\n", r, f.b);
    r = f.b++; printf("%d %d\n", r, f.b);
    r = f.b--; printf("%d %d\n", r, f.b);
    r = (f.s = 5); printf("%d %d\n", r, f.s);
    r = (f.u = 0xAB); printf("%d %d\n", r, f.u);
    long long l = (f.w = 0x123456789ABCDELL); printf("%lld %lld\n", l, (long long)f.w);
    unsigned long long ul = (f.v = ~0ULL); printf("%llu %llu\n", ul, (unsigned long long)f.v);
    r = (f.f = 5); printf("%d %d\n", r, f.f);
    r = (f.e = E3); printf("%d %d\n", r, (int)f.e);
    unsigned q = (f.full = 0xFFFFFFFFu); printf("%u %u\n", q, f.full);
    r = (f.sc = 200); printf("%d %d\n", r, f.sc);
    int x; x = f.b = f.a = 100; printf("%d %d %d\n", x, f.b, (int)f.a);
    if (f.a = 32) printf("true\n"); else printf("false\n");
    if (!(f.a = 64)) printf("zero\n");
    int n = 0; r = (next(&n)->a = 99); printf("%d %d %d\n", r, n, (int)g.a);
    r = (next(&n)->a *= 13); printf("%d %d %d\n", r, n, (int)g.a);
    r = ++next(&n)->b; printf("%d %d %d\n", r, n, g.b);
    r = (g.b = 40, g.b - 1); printf("%d\n", r);
    for (f.a = 0, f.b = 30; f.a < 3; f.a++, ++f.b) printf("[%d %d]", (int)f.a, f.b);
    for (f.a = 30; (f.a += 1) != 0; ) printf("(%d)", (int)f.a);
    printf("\n");
    (void)(f.a = 9); (f.b = 7); ++f.b; (++f.a);
    printf("%d %d\n", (int)f.a, f.b);
    int arr[40] = { 0 }; arr[f.a = 35] = 4; printf("%d %d\n", arr[3], arr[35]);
    r = n ? (f.a = 33) : (f.b = 70); printf("%d\n", r);
    r = (f.u += 9.5); printf("%d\n", r);
    r = (f.s |= 7); printf("%d\n", r);
    r = (f.b <<= 3); printf("%d\n", r);
    r = (f.b /= 3); printf("%d\n", r);
    do { f.a--; } while (f.a -= 7, f.a > 20);
    printf("%d\n", (int)f.a);
}

struct U { union { struct { unsigned lo : 4, hi : 4; }; unsigned char all; }; unsigned char a : 4; };
typedef struct { struct U u; } W;
static W gw; static struct U gu[2];
static int twice(int x) { return 2 * x; }
static void places(void) {
    W w = {0}, *p = &w; int i = 0;
    int r = (int)(p->u.lo = 0x35); printf("%d %d\n", r, (int)p->u.lo);
    r = twice(p->u.hi = 0x1f); printf("%d %d\n", r, (int)p->u.hi);
    r = gu[i++].a = 0x7f; printf("%d %d\n", r, i);
    printf("%d\n", (gw.u.a = 31, ++gw.u.a));
    for (i = 0, p->u.lo = 14; p->u.lo; (++p->u.lo), i++) ;
    printf("%d\n", i);
    int k = (p->u.lo = 17) == 1 && (p->u.hi += 1) == 0; printf("%d\n", k);
    switch (p->u.lo = 18) { case 2: printf("two\n"); break; default: printf("?\n"); }
    printf("%d\n", -(int)(p->u.lo = 19) + 5);
}

int main(void) { values(); places(); return 0; }
