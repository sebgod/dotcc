// A complex number that goes where a real one is asked for is its real part (C11 6.3.1.7p2), and as a `_Bool` whether either part is not
// zero (6.3.1.2), in every place that converts as if by assignment. The C# did not compile, and the wasm stored the number's address.
#include <complex.h>
#include <stdio.h>

enum color { RED, GREEN, BLUE };
struct parts { int i; double d; _Bool b; unsigned char c; enum color e; };

static double _Complex z = 0;
static int whole(int x) { return x; }
static double real(double x) { return x; }
static _Bool some(_Bool x) { return x; }
static float returned(double _Complex x) { return x; }
static enum color chosen(double _Complex x) { return x; }
static double _Complex widened(enum color x) { return x; }

int main(void) {
    z = 2.75 + 4.5 * I;
    double _Complex imaginary = 3.0 * I;

    int i = z;
    long long ll = -z;
    float f = z;
    unsigned char c = 300.5 - z;
    _Bool b = imaginary, none = imaginary - imaginary;
    enum color e = z;
    printf("%d %lld %g %d %d %d %d\n", i, ll, f, c, b, none, e);

    double d;
    short s;
    d = z; s = imaginary; b = z; *&i = z * 2;
    printf("%g %d %d %d\n", d, s, b, i);

    struct parts p = { z, z, imaginary, z, z - 1 }, *at = &p;
    printf("%d %g %d %d %d\n", p.i, p.d, p.b, p.c, p.e);
    at->i = imaginary; at->d = z * z; at->b = 0 * z;
    printf("%d %g %d\n", p.i, p.d, p.b);

    int a[3] = { z, imaginary, [2] = z + 1 };
    double row[2] = { [1] = z };
    printf("%d %d %d %g %g %d\n", a[0], a[1], a[2], row[0], row[1], (int){ z });

    printf("%d %g %d %d\n", whole(z), real(z), some(imaginary), some(0 * z));
    printf("%g %d\n", returned(z), chosen(z));

    // And the other way, with no imaginary part.
    double _Complex from_enum = BLUE, from_bool = b;
    struct { double _Complex m; } made = { GREEN };
    z = e;
    printf("%g %g %g %g %g %g\n", creal(from_enum), creal(from_bool), creal(made.m), creal(z), creal(widened(BLUE)), cimag(from_enum));
    return 0;
}
