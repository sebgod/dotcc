/* Widths, precisions, * and length modifiers of the integer conversions (GH #399), through
   printf, snprintf and vsnprintf. The expected output is gcc's. Kept to what gcc, MSVC and
   the wat target agree on: %j/%z/%t arguments are cast, no %p, no %n. */
#include <stdarg.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>

static void show(const char *fmt, ...)
{
    char buf[128];
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    printf("%s|%d\n", buf, n);
}

int main(void)
{
    /* The four lines of #399. */
    printf("[%.3lu] [%#lx]\n", 5UL, 255UL);
    printf("[%.8x] [%.4o]\n", 0xabcu, 8u);
    printf("[%*d] [%-*d] [%.*f]\n", 5, 42, 4, 7, 2, 3.14159);
    printf("[%jd] [%td]\n", (intmax_t)9, (ptrdiff_t)8);
    char buf[128];
    snprintf(buf, sizeof buf, "[%.3lu] [%#lx] [%.8x] [%.4o]", 5UL, 255UL, 0xabcu, 8u);
    printf("%s\n", buf);
    snprintf(buf, sizeof buf, "[%*d] [%-*d] [%.*f] [%jd] [%td]", 5, 42, 4, 7, 2, 3.14159,
             (intmax_t)9, (ptrdiff_t)8);
    printf("%s\n", buf);
    show("[%.3lu] [%#lx] [%.8x] [%.4o]", 5UL, 255UL, 0xabcu, 8u);
    show("[%*d] [%-*d] [%.*f] [%jd] [%td]", 5, 42, 4, 7, 2, 3.14159, (intmax_t)9, (ptrdiff_t)8);

    /* A negative * width is the - flag, a negative * precision is none. */
    printf("[%*d] [%.*d]\n", -4, 7, -1, 0);
    show("[%*d] [%.*d]", -4, 7, -1, 0);

    /* Flags and precision. */
    printf("[%05d] [%+06d] [%#08x] [% 05d]\n", -42, 42, 255, 7);
    printf("[%08.3d] [%-05d]\n", 7, 3);
    printf("[%.0d] [%.0x] [%+.0d] [%5.0d]\n", 0, 0, 0, 0);
    printf("[%#x] [%#X] [%#o] [%#o] [%#.4o] [%#.0o]\n", 0, 255, 0, 8, 8, 0);
    printf("[%+u] [% x] [%+i] [% d]\n", 5, 5, 5, 5);
    printf("[%-6u] [%6X] [%.12d]\n", 7u, 0xbeefu, -5);
    show("[%05d] [%+06d] [%#08x] [% 05d] [%08.3d]", -42, 42, 255, 7, 7);

    /* The conversion decides the sign, hh and h narrow first. */
    unsigned int big = 4294967295u;
    printf("[%d] [%u] [%x]\n", big, -1, -1);
    printf("[%hhd] [%hhx] [%hd] [%hu] [%hhu]\n", 300, -1, 70000, -1, 513);
    show("[%d] [%hhd] [%hhx] [%hd] [%hu]", big, 300, -1, 70000, -1);

    /* 64-bit arguments keep their bits. */
    printf("[%lld] [%llu] [%llx]\n", -5000000000LL, 18446744073709551615ULL, -1LL);
    printf("[%zu] [%td] [%jd]\n", (size_t)7, (ptrdiff_t)-7, (intmax_t)-7);
    printf("[%20lld] [%-20llu]|\n", -5000000000LL, 42ULL);
    return 0;
}
