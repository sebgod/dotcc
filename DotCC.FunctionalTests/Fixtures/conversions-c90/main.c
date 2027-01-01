/* What C90 compilers took without a cast, and gcc takes for -std=c90 with a warning: a pointer from an integer and the reverse, a
   pointer to another type, and a `return` that does not fit its function (GH #680). C99 and later refuse all of it. */
#include <stdio.h>

static int first(int *p) { return *p; }
static int *at(long address) { return address; }
static long address_of(int *p) { return p; }
static int may_return(int x) { if (x) return x; return; }
static void gives_back(int x) { return x; }

struct holder { int *p; long l; unsigned char *bytes; };

int main(void)
{
    int a[2], *p;
    long l;
    unsigned char *bytes;
    struct holder h;
    double d;
    a[0] = 0x01020304;
    a[1] = 5;
    p = a;
    l = p;
    p = l;
    bytes = a;
    d = 2.5;
    printf("%d %d %d\n", p == a, bytes[0], bytes[3]);
    bytes = &d;
    printf("%d\n", bytes[7]);
    printf("%d %d %d\n", first(l), *at(l), first(address_of(p) + sizeof(int)));
    h.p = l; h.l = a; h.bytes = h.l;
    printf("%d %d %d\n", h.p[1], h.l == l, h.bytes[1]);
    gives_back(1);
    may_return(0);
    printf("%d\n", may_return(6));
    return 0;
}
