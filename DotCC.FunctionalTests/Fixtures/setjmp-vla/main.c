/* A longjmp back into the scope of a variable-length array finds the array as
   it is, however it was left (C11 7.13.2.1p2 has it defined as long as control
   has not left the scope). */
#include <setjmp.h>
#include <stdio.h>

static jmp_buf b;
static void grow(int *p, int by) { p[0] += by; longjmp(b, 1); }

static int sum(int n) {
    volatile int total = 0;
    for (volatile int i = 1; i <= n; i++) {
        int some[i + 1];
        some[0] = 0;
        some[i] = i;
        if (setjmp(b)) { total += some[0] * some[i] + (int)(sizeof some / sizeof some[0]); continue; }
        grow(some, 10);
    }
    if (setjmp(b) == 0) { grow(&(int){ 1 }, 1); }
    return total;
}

int main(void) {
    printf("%d\n", sum(4));
    return 0;
}
