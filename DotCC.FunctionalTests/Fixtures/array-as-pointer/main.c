/* An array used as a value is a pointer to its first element (C11 6.3.2.1p3): the left operand of ->, and an arm of a
   conditional whose other arm is a null pointer. */
#include <stdio.h>
struct D { double d; unsigned u; signed char c; float *fp; struct { int q; } in; union { int i; float f; }; };
struct H { struct D v[2]; };
int main(void) {
    float fs[2] = { 1.5f, 2.5f };
    struct D a[2] = { { 7.5, 3, -4, fs, { 8 }, { 9 } }, { 0.5, 4 } };
    struct H h = { { { 1.5, 6 }, { 2.5, 7 } } };
    int i = a->d; long l = a->c;
    printf("%d %ld %g %d %d %g %d %d\n", i, l, a->d / 2, a->u - 10 > 0, (int)sizeof a->d, a->fp[1], a->in.q, a->i);
    a->i = 5; h.v->i = 11; h.v->u++;
    printf("%d %d %d %u %g %g\n", a[0].i, h.v[0].i, h.v->i, h.v->u, h.v->d, (h.v + 1)->d);
    int nums[2] = { 4, 5 }, on = 1;
    const char *text = on ? "yes" : 0, *none = !on ? "yes" : 0;
    int *np = on ? nums : 0, *nn = on ? 0 : nums;
    printf("%s %d %d %d\n", text, none == 0, np[1], nn == 0);
    printf("%d %d\n", sizeof(on ? nums : nums) == sizeof(int *), sizeof(on ? "text" : "other") == sizeof(char *));
    return 0;
}
