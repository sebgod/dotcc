/* GCC's alternate keywords (GH #676): an ordinary keyword between underscores,
   for a header that must compile under every -std, C90 included, where `inline`
   and `typeof` are names like any other. */
#include <complex.h>
#include <stdio.h>

static __inline__ int next(int x) { return x + 1; }
static __inline __attribute__((__always_inline__)) int twice(int x) { return 2 * x; }
__attribute__((__const__)) static int square(int x) { return x * x; }

typedef __signed__ char s8;
typedef unsigned char u8;
struct device { __volatile__ unsigned status; int __volatile count; };
struct field { __signed__ int low : 3; __signed high : 5; };
struct node { char tag; double weight; short marks[3]; };
struct __attribute__((packed)) wire { char kind; long length; };

/* The type of an argument, whatever it is. */
#define SWAP(a, b) do { __typeof__(a) kept = (a); (a) = (b); (b) = kept; } while (0)

static int sum(__const__ int *p, int n) {
    int s = 0;
    while (n--) s += *p++;
    return s;
}

/* A header may still define one of them away. */
#define __volatile__
static __volatile__ int plain = 3;
#undef __volatile__

static int evaluated = 0;
static int *count(void) { evaluated++; return &evaluated; }

int main(void) {
    static __const int table[] = { 1, 2, 3, 4 };
    int inline = next(1), typeof = twice(2), size;   /* names, in C90 */
    const char *first = "first", *second = "second";
    double x = 1.5, y = 2.5;
    char buffer[2];
    char *__const__ start = buffer;
    s8 wrapped = (s8)200;
    struct device device, *at = &device;
    struct field field;
    struct node node;
    struct wire wire;
    __complex__ double z = 1.0 + 2.0 * I;

    printf("%d %d %d %d\n", inline, typeof, square(7), sum(table, 4));

    SWAP(x, y);
    SWAP(first, second);
    SWAP(inline, typeof);
    printf("%.1f %.1f %s %s %d %d\n", x, y, first, second, inline, typeof);

    start[0] = 'b'; start[1] = 0;
    at->status = 5;
    device.count = -2;
    *(__volatile__ int *)&device.count += 1;
    field.low = -3; field.high = -9;
    printf("%s %d %u %d %d %d %d\n", start, wrapped, device.status, device.count, field.low, field.high, plain);

    /* The alignment of a type, of an object and of a member, which a packed struct gives
       another one. Nothing in the operand runs. */
    switch ((int)__alignof__(double)) { case 8: puts("double"); }
    size = (int)__alignof(struct node);
    printf("%d %d %d %d %d\n", size, (int)__alignof__(u8), (int)__alignof__ node, (int)__alignof__(node.marks), (int)__alignof__(*start));
    printf("%d %d %d %d\n", (int)__alignof__(wire), (int)__alignof__(wire.length), (int)__alignof__(*count()), evaluated);

    z = z * z;
    printf("%.1f %.1f\n", creal(z), cimag(z));
    return 0;
}
