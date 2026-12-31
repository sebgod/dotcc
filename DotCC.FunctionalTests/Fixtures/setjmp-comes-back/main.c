/* setjmp returns again after each longjmp to its buffer, as long as the
   function that called it runs (C11 7.13.2.1p2): from the statements that
   follow it, and also when control has long left the block it stands in. */
#include <setjmp.h>
#include <stdio.h>
#include <stdlib.h>

static jmp_buf b, c;
static void leave(int value) { longjmp(b, value); }

/* The usual one: the handler first, then the work. */
static int handler_first(void) {
    if (setjmp(b)) { return 42; }
    leave(1);
    return 1;
}

/* A handler that goes on, so that the work is done again. */
static int tries(void) {
    volatile int n = 0;
    if (setjmp(b)) { n += 10; }
    n++;
    if (n < 30) { leave(1); }
    return n;
}

/* The work and the handler are done, and what follows jumps back. */
static int after_both(void) {
    volatile int n = 0;
    if (setjmp(b) == 0) { n += 1; } else { n += 100; }
    if (n < 300) { leave(1); }
    return n;
}

static int in_a_loop(void) {
    volatile int sum = 0;
    for (volatile int i = 0; i < 6; i++) {
        if (setjmp(b)) { sum += 100; continue; }
        if (i % 2) { leave(1); }
        sum += i;
    }
    return sum;
}

/* What an iteration has armed, the condition of the next one uses. */
static volatile int steps;
static int step(void) {
    if (++steps == 3) { leave(1); }
    return steps;
}
static int from_the_condition(void) {
    volatile int n = 0;
    while (step() < 6) {
        if (setjmp(b)) { n += 100; continue; }
        n++;
    }
    return n;
}

static int out_of_its_block(int deep) {
    volatile int n = 1;
    if (deep) {
        volatile int inner = 5;
        for (;;) {
            volatile int kept = inner * 2;
            if (setjmp(b)) { return n * 1000 + inner * 10 + kept; }
            break;
        }
        inner++;
    }
    n = 7;
    leave(1);
    return 0;
}

/* A macro with a loop around it, and labels: one of them is gone to from
   before the setjmp as well. */
#define FAIL_TO(label) do { if (setjmp(b)) goto label; } while (0)
static int cleaned;
static int parse(int x) {
    char *volatile text = 0;
    if (x == 0) { goto fail; }
    FAIL_TO(fail);
    text = malloc(8);
    if (x == 2) { leave(1); }
    free(text);
    return x;
fail:
    free(text);
    cleaned++;
    return -1;
}

static int two_buffers(void) {
    volatile int n = 0;
    if (setjmp(b)) { n += 1; }
    if (n < 3) {
        if (setjmp(c)) { n += 10; if (n > 40) { return n; } leave(1); }
    }
    longjmp(c, 1);
    return 0;
}

static int conditions(void) {
    volatile int n = 0;
    while (setjmp(b) != 0) { n++; }
    if (n < 4) { leave(1); }
    if (setjmp(b) == 2) { return n; }
    n += 10;
    if (!setjmp(b)) { leave(2); }
    n += 100;
    for (; setjmp(b) < 3; n += 1000) { leave(3); }
    do { n += 10000; } while (setjmp(b) == 1);
    if (n < 40000) { leave(1); }
    return n;
}

static int values(void) {
    volatile int n = 0;
    int first = n + 1, r = setjmp(b), next = r + first;
    n += next;
    switch (setjmp(c)) {
        case 0: n += 10; break;
        case 5: n += 100; leave(3);
        default: return n;
    }
    if (r == 0) { longjmp(c, 5); }
    longjmp(c, 6);
    return 0;
}

/* Every call has a buffer of its own, and comes back to itself. */
static int nested(int depth) {
    jmp_buf mine;
    volatile int below = 0;
    if (setjmp(mine)) { return depth * 10 + below; }
    if (depth < 3) { below = nested(depth + 1); }
    longjmp(mine, 1);
}

/* The library calls the function that jumps. */
static int never_three(const void *x, const void *y) {
    int p = *(const int *)x, q = *(const int *)y;
    if (p == 3 || q == 3) { leave(1); }
    return p - q;
}
static int in_qsort(void) {
    int some[] = { 4, 1, 3, 2 };
    { if (setjmp(b)) { return 33; } }
    qsort(some, 4, sizeof some[0], never_three);
    return some[0];
}

int main(void) {
    printf("%d %d %d\n", handler_first(), tries(), after_both());
    printf("%d %d %d\n", in_a_loop(), from_the_condition(), out_of_its_block(1));
    printf("%d %d %d", parse(0), parse(1), parse(2));
    printf(", %d cleaned\n", cleaned);
    printf("%d %d %d\n", two_buffers(), conditions(), values());
    printf("%d %d\n", nested(0), in_qsort());
    return 0;
}
