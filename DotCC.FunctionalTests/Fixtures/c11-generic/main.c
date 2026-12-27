/* C11 _Generic — type-generic selection, resolved at compile time.
 * Exercises: multi-arm type dispatch (incl. unsigned int and pointer
 * arms), string-literal decay to char*, usual-arithmetic promotion of
 * the controlling expression (int + double -> double), the tgmath-style
 * per-type function dispatch macro, array decay, and qualifier drop on
 * a const compound literal, and the types of `LL` constants and limits
 * (only cases where gcc and MSVC agree: nothing that depends on the width
 * of long, and no hex or octal `LL` constant past the signed range, which
 * MSVC types `long long`; the unit tests pin those). Verified
 * byte-identical vs gcc -std=c17. */
#include <stdio.h>
#include <math.h>
#include <limits.h>

#define typename(x) _Generic((x), \
    int: "int", unsigned int: "unsigned int", long: "long", \
    unsigned long: "unsigned long", long long: "long long", \
    unsigned long long: "unsigned long long", \
    double: "double", float: "float", char *: "char *", \
    int *: "int *", default: "other")

#define my_sqrt(x) _Generic((x), float: sqrtf(x), default: sqrt(x))
#define my_cbrt(X) _Generic((X), float: cbrtf, default: cbrt)(X)

int main(void) {
    int i = 0; double d = 0; float f = 0; long l = 0; unsigned u = 0;
    int *p = &i;
    printf("%s %s %s %s %s %s %s %s\n", typename(i), typename(d), typename(f),
           typename(l), typename(u), typename(p), typename("str"), typename(i + d));
    printf("%.1f %.1f\n", (double)my_sqrt(9.0f), my_sqrt(16.0));
    printf("%.1f %.1f %.1f\n", (double)my_cbrt(27.0f), my_cbrt(64.0), my_cbrt(8));
    int arr[3] = {1, 2, 3};
    printf("decay=%d qual=%d\n", _Generic(arr, int *: 1, default: 0),
           _Generic((const int){5}, int: 1, default: 0));
    unsigned long ul = 0;
    printf("%s, %s, %s, %s\n", typename(1L), typename(1UL), typename(1LL), typename(1ull));
    printf("%s, %s, %s\n", typename(i + 1LL), typename(ul + 1ULL), typename(1 ? 1L : 1LL));
    printf("%s, %s, %s\n", typename(0x7FFFFFFFFFFFFFFFLL), typename(0xFFFFFFFFFFFFFFFFULL),
           typename(01777777777777777777777ULL));
    printf("%s, %s\n", typename(LLONG_MAX), typename(ULLONG_MAX));
    return 0;
}
