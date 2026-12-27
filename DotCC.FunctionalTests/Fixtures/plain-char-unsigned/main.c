/* Plain char is unsigned in dotcc, which C leaves to the implementation (C11 6.2.5p15): in <limits.h>, in
   memory, in a register, in a bit-field and in a constant, on both targets. gcc -funsigned-char agrees. */
#include <stdio.h>
#include <limits.h>

struct S { char bits : 4; char whole; char many[2]; };
enum { WRAPPED = (char)200, MINUS = (char)-1 };
static char global = (char)200;

static int below(char c) { return c < 0; }
static char half(char c) { c /= 2; return c; }

int main(void) {
    char c = (char)200, arr[2] = { (char)200, (char)-1 }, *p = arr;
    signed char s = (signed char)200;
    struct S z = { 15, (char)200, { 1, (char)-2 } };
    int i = 200;
    char d = i;
    long l = c;
    printf("%d %d %d\n", CHAR_MIN, CHAR_MAX, SCHAR_MIN);
    printf("%d %d %d %d %d %d\n", c, s, p[0], p[1], d, global);
    printf("%d %d %d\n", z.bits, z.whole, z.many[1]);
    printf("%d %d %d\n", below(c), WRAPPED, MINUS);
    c = 255; c++; printf("%d ", c); c--; printf("%d %d\n", c, c >> 1);
    printf("%d %ld %d\n", half((char)-3), l, (int)(char)i);
    printf("%d %d\n", "\xff"[0], "\x80"[0] > 0);
#ifdef __CHAR_UNSIGNED__
    printf("%d\n", __CHAR_UNSIGNED__);
#endif
    return 0;
}
