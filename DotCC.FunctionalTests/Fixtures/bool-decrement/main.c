/* `b--` on a _Bool that holds 0 stores 0 - 1 converted to _Bool, which is 1 (C11 6.5.2.4p3,
   6.3.1.2), in a local, in memory and in a bit-field (GH #420). */
#include <stdio.h>

struct S { _Bool plain; _Bool bit : 1; };

int main(void) {
    _Bool b = 0; struct S s = { 0, 0 }, *p = &s;
    int r = b--; printf("%d %d\n", r, b);
    r = --b; printf("%d %d\n", r, b);
    r = p->plain--; printf("%d %d\n", r, s.plain);
    r = --p->plain; printf("%d %d\n", r, s.plain);
    s.bit--; printf("%d\n", s.bit);
    s.bit--; printf("%d\n", s.bit);
    return 0;
}
