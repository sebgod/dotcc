// A compound assignment with a complex operand computes in complex numbers and stores what its target takes (C11 6.5.16.2p3, 6.3.1.7p2):
// both parts, or the real one alone. Every printf argument is a plain value, since C does not say in which order they are evaluated.
#include <complex.h>
#include <stdio.h>

static double _Complex global;

static void show(const char *what, double _Complex z) { printf("%s: %g %g\n", what, creal(z), cimag(z)); }

static void complex_targets(void)
{
    double _Complex z = 3 + 4 * I, values[3] = { 1, 2 * I, 3 + I }, *at = values;
    struct { int a; double _Complex z; } s = { 5, 1 + I };
    z += 5; show("+= int", z);
    z -= 1.5; show("-= real", z);
    z *= 2 - I; show("*= complex", z);
    z /= 2; show("/= real", z);
    z /= 1 + 2 * I; show("/= complex", z);
    z += z; show("+= itself", z);
    z = (z *= I) + 1; show("value", z);
    *at++ += 10; *at++ *= I; *at -= at[-1];
    show("first", values[0]); show("second", values[1]); show("third", values[2]);
    s.z *= s.z; show("member", s.z);
    global += 2 + 2 * I; global /= 2; global *= global; show("global", global);
}

static void real_targets(void)
{
    int whole = 7;
    double real = 2.5, *through = &real;
    float narrow = 1.5f;
    unsigned char small = 20;
    long long wide = 1000000;
    _Bool flag = 0, kept = 1;
    volatile double seen = 8;
    struct { int bits : 6; } s = { 5 };
    whole += 2.75 + 9 * I;
    *through *= 2 + 3 * I;
    narrow /= 1 + I;
    small -= 4 + 2 * I;
    wide /= 2 * I - 2;
    flag += 0 + 1 * I;
    kept *= 0 * I;
    seen -= 2 + I;
    s.bits -= 2 + I;
    double last = seen;
    printf("real targets: %d %g %g %d %lld, %d %d, %g %d\n", whole, real, narrow, small, wide, flag, kept, last, s.bits);
}

// GNU C counts with a complex number: its real part moves.
static void steps(void)
{
    double _Complex z = 1 + 2 * I, before = z++, after = ++z, down = z--, lower = --z;
    show("before", before); show("after", after); show("down", down); show("lower", lower); show("left", z);
}

int main(void)
{
    complex_targets();
    real_targets();
    steps();
    return 0;
}
