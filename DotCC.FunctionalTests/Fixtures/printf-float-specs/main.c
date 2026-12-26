/* %f %e %g and their capital forms laid out as C does (C11 7.21.6.1p8, GH #275):
   %g's precision of 6 and its choice of style, an exponent of at least two
   digits, and the flags, which mean the same on every float conversion.
   %a is in the unit tests (LibcPrintfTests): MSVC lays it out differently. */
#include <math.h>
#include <stdarg.h>
#include <stdio.h>

static void show(const char *fmt, ...) {
    char b[256];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    puts(b);
}

int main(void) {
    double d = 1.0 / 3;
    printf("[%g] [%g] [%g] [%.3g] [%g] [%e] [%f]\n", d, 1234567.0, 0.1 + 0.2, d, 100.0, d, d);
    char s[256];
    snprintf(s, sizeof s, "[%g] [%g] [%g] [%.3g] [%g] [%e] [%f]", d, 1234567.0, 0.1 + 0.2, d, 100.0, d, d);
    puts(s);
    show("[%g] [%g] [%g] [%.3g] [%g] [%e] [%f]", d, 1234567.0, 0.1 + 0.2, d, 100.0, d, d);

    /* %g: the style follows the exponent after rounding */
    printf("[%g] [%g] [%g] [%g]\n", 999999.4, 999999.5, 100000.0, 1000000.0);
    printf("[%g] [%g] [%g] [%g]\n", 0.0001, 0.00001, 0.00009999995, 1e100);
    printf("[%g] [%g] [%G] [%G]\n", 0.0, -0.0, 1e-10, 2.5e20);
    printf("[%.0g] [%.0g] [%.1g] [%.10g]\n", 2.5, 0.0, 9.6, 0.1);
    printf("[%#g] [%#.3g] [%#g] [%#.0g]\n", 1.0, 100.0, 1e6, 3.0);
    printf("[%.20g] [%.50g]\n", 0.1, 1.0 / 7);

    /* %e and %E */
    printf("[%e] [%E] [%e] [%e]\n", d, 12345.678, 0.0, -0.0);
    printf("[%e] [%e] [%.0e] [%.0e]\n", 1e100, 1e-100, 2.5, 9.5);
    printf("[%.3e] [%.20e] [%E]\n", 9.99999, 0.1, 4.9e-324);

    /* flags */
    printf("[%#.0e] [%#.0f] [%#e] [%#.0E]\n", 3.0, 3.0, 1.0, -3.0);
    printf("[%+f] [% f] [%+e] [%+g]\n", -0.0, -0.0, -0.0, -0.0);
    printf("[%+f] [% f] [%+e] [% g]\n", 0.0, 0.0, 1.0, 2.5);
    printf("[%+.1f] [%.1f] [% .0f]\n", -0.04, -0.04, 0.4);
    printf("[%010.2f] [%+010.2f] [%012.3e] [%010g]\n", -1.5, 1.5, -1.5, -1.5);
    printf("[% 010.3f] [%-010.2f|] [%#010.0f] [%+08.3g]\n", 1.5, 1.5, -7.0, 3.14159);
    printf("[%10.3g] [%-10.3g|] [%+-10e|]\n", -3.14159, 3.14159, 2.0);
    printf("[%*.*f] [%*.*g] [%-*e|]\n", 9, 2, -3.14159, 8, 2, 1234.0, 14, 5.0);

    /* infinity and NaN are padded with spaces, whatever the flags */
    double inf = INFINITY;
    printf("[%010f] [%+010.3e] [%-010g|] [%010.2G]\n", inf, -inf, inf, -inf);
    printf("[%#f] [% e] [%+G]\n", inf, inf, inf);
    return 0;
}
