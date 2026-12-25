#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* The scanf family is driven by its format (C11 7.21.6.2), dotcc #474 and #402. */

/* This fixture also runs against gcc and MSVC, so it holds only what both agree
   with C on. A number cut short after its prefix ("0x", "1e+") and strtol
   on "0xg" differ between C libraries; LibcScanfTests and LibcStdlibTests pin them. */

/* One int behind a format that may skip, match or assign. */
static void one(const char *input, const char *format) {
    int y = -99;
    int n = sscanf(input, format, &y);
    printf("\"%s\" \"%s\": %d y=%d\n", input, format, n, y);
}

static void strto(const char *text, int base) {
    char *end;
    long v = strtol(text, &end, base);
    printf("strtol(\"%s\", %d) = %ld, rest \"%s\"\n", text, base, v, end);
    unsigned long u = strtoul(text, &end, base);
    printf("strtoul(\"%s\", %d) = %lu, rest \"%s\"\n", text, base, u, end);
}

int main(void) {
    int y = 0, m = 0, d = 0, a = 0, b = 0, c = 0, k = 0;
    char buf[16] = "none", other[16] = "none";
    int n;

    /* #474 */
    n = sscanf("x=5", "x=%d", &y);
    printf("literal: %d y=%d\n", n, y);
    n = sscanf("2026-12-25", "%d-%d-%d", &y, &m, &d);
    printf("date: %d %d %d %d\n", n, y, m, d);
    n = sscanf("key=val", "%*[a-z]=%7s", buf);
    printf("scanset: %d %s\n", n, buf);
    n = sscanf("42 rest", "%d%n", &a, &k);
    printf("%%n: %d a=%d k=%d\n", n, a, k);
    one("12 34", "%*d %d");
    one("", "%d");
    a = 7;
    n = sscanf("x 5", "%d %7s", &a, other);
    printf("first failure: %d a=%d b=%s\n", n, a, other);

    one("12", "%*d %d");
    one("", "x");
    one("", " ");
    one("y", "x%d");
    n = sscanf("12", "%d %d", &a, &b);
    printf("one of two: %d a=%d\n", n, a);
    n = sscanf("", "%s", buf);
    printf("empty %%s: %d\n", n);
    printf("no targets: %d %d\n", sscanf("12", "%*d"), sscanf("", "x"));

    n = sscanf("a]b-c", "%[]a]%[^c]%n", buf, other, &k);
    printf("sets: %d %s %s %d\n", n, buf, other, k);
    n = sscanf("50% off", "%d%% %s", &a, buf);
    printf("percent: %d %d %s\n", n, a, buf);
    n = sscanf("0x1f 017 -9", "%i %i %i", &a, &b, &c);
    printf("%%i: %d %d %d %d\n", n, a, b, c);
    n = sscanf("\xC3\xA9 5", "%*s%n %d", &k, &a);
    printf("bytes: %d %d %d\n", n, k, a);
    n = sscanf("  ab cd", "%2c%3c", buf, other);
    printf("%%c: %d [%.2s] [%.3s]\n", n, buf, other);

    /* #402 */
    unsigned u = 0, v = 0;
    n = sscanf("0x20 4294967295", "%x %u", &u, &v);
    printf("unsigned: %d %u %u\n", n, u, v);
    a = 0;
    n = sscanf("0x1f", "%i", &a);
    printf("%%i hex: %d %d\n", n, a);
    double x = 0, z = 0;
    float f = 0;
    n = sscanf("inf -INFINITY 0x1.8p1", "%lf %lf %f", &x, &z, &f);
    printf("floats: %d %g %g %g\n", n, x, z, f);
    n = sscanf("nan", "%lf", &x);
    printf("nan: %d %d\n", n, x != x);
    strto("- 5", 10);
    strto("- 5", 0);

    /* lengths, and a 64-bit value cut to the target's width */
    signed char hh = 0;
    short h = 0;
    long long l = 0;
    size_t size = 0;
    n = sscanf("-1 -2 -5000000000 7", "%hhd %hd %lld %zu", &hh, &h, &l, &size);
    printf("lengths: %d %d %d %lld %zu\n", n, hh, h, l, size);
    n = sscanf("99999999999", "%d", &a);
    printf("cut: %d %d\n", n, a);
    n = sscanf("12345", "%2d%3d", &a, &b);
    printf("widths: %d %d %d\n", n, a, b);
    return 0;
}
