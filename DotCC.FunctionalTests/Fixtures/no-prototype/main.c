// Before C23 `int f();` does not say what f takes (C11 6.7.6.3p14). A call passes its arguments promoted (6.5.2.2p6), whether the
// definition comes later, in another file or through a pointer that leaves it open as well (GH #680).
#include <stdio.h>

enum color { RED, GREEN, BLUE };
struct pair { int a; double d; };
struct bits { unsigned low : 3; int high : 5; };

int weighted();
double product();
long long mixed();
int nothing();
enum color shifted();
struct pair scaled();
int first();
static int later();

static int through(int (*f)(), char c, float x) { return f(c, x, c); }

int main(void) {
    char c = 'a';
    float x = 2.5f;
    short s = -3;
    _Bool b = 1;
    unsigned char u = 200;
    long long l = 1LL << 40;
    int a[2] = { 5, 6 };
    enum color e = BLUE;
    struct bits bits = { 5, -7 };

    printf("%d %g %lld %d\n", weighted(c, x, s), product(x, x), mixed(l, b, u), nothing());
    printf("%d %d\n", later(a, &a[1], "text"), weighted('b', 1.25f, (short)7));

    int (*f)() = weighted;
    double (*g)() = product;
    printf("%d %g %d\n", f(c, x, s), g(x, 2.0f), through(weighted, c, x));
    printf("%d %d\n", weighted(bits.low, (double)bits.high, e), f(bits.high, x, bits.low));

    enum color (*h)() = shifted;
    printf("%d %d %d\n", shifted(e, 1), shifted(GREEN, b), h(e, 0));

    struct pair p = { 5, 2.5 };
    struct pair (*m)() = scaled;
    int (*n)() = first;
    p = scaled(p, 1);
    printf("%d %g %d\n", p.a, p.d, first(p));
    p = m(p, 2);
    printf("%d %g %d\n", p.a, p.d, n(p));
    return 0;
}

static int later(int *p, int *q, char *t) { return *p * 100 + *q * 10 + (t[1] == 'e'); }
