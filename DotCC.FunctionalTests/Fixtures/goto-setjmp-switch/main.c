/* A goto into another case of a switch, in a function that uses setjmp.
 * The wat target refuses these, so they stand apart from goto-nested-switch/.
 */
#include <stdio.h>
#include <setjmp.h>

static jmp_buf env;

/* The goto stands in the `if (setjmp(env))` of a case. */
static int from_setjmp(int a) {
    int r = 0;
    switch (a) {
    case 1:
        if (setjmp(env)) goto hit;
        else { r += 1; longjmp(env, 1); }
    case 2: { r += 2; hit: r += 10; break; }
    }
    return r;
}

static jmp_buf again;

/* A label taken out of `switch (setjmp(env))`: the second run of the capture
 * finds x as the first one left it. */
static int out_of_capture(int n) {
    int r = 0;
    switch (setjmp(again)) {
    case 0:;
        volatile int x = 5;
        switch (n) { case 7: longjmp(again, 1); default: goto hit; }
    case 1: { r += x; hit: r += 10; break; }
    }
    return r;
}

int main(void) {
    printf("%d %d\n", from_setjmp(1), from_setjmp(2));
    printf("%d %d\n", out_of_capture(7), out_of_capture(0));
    return 0;
}
