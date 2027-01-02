// GH #470: a `case` or `default` label may stand on any statement of a switch body (C11 6.8.4.2), not only in
// the body's own list. dotcc compiles such a switch to the computed jump that it means.
#include <setjmp.h>
#include <stdio.h>

// Duff's device: the switch enters the middle of the loop.
static void duff(int count)
{
    int src[32], dst[32];
    for (int i = 0; i < 32; i++) {
        src[i] = i + 1;
        dst[i] = 0;
    }
    int *from = src;
    int *to = dst;
    int n = (count + 7) / 8;
    switch (count % 8) {
    case 0: do { *to++ = *from++;
    case 7:      *to++ = *from++;
    case 6:      *to++ = *from++;
    case 5:      *to++ = *from++;
    case 4:      *to++ = *from++;
    case 3:      *to++ = *from++;
    case 2:      *to++ = *from++;
    case 1:      *to++ = *from++;
            } while (--n > 0);
    }
    int sum = 0;
    for (int i = 0; i < 32; i++) {
        sum += dst[i];
    }
    printf("duff %d: %d elements, sum %d\n", count, (int)(to - dst), sum);
}

static int in_a_dead_if(int n)
{
    int k = 0;
    switch (n) {
    case 1:
        k += 1;
        if (0) {
    case 2:
            k += 10;
        }
        k += 100;
        break;
    default:
        k = -1;
    }
    return k;
}

static int in_braced_arms(int n, int m)
{
    int k = 0;
    switch (n) {
    case 0:
        if (m) {
    case 1:
            k += 1;
        } else {
    case 2:
            k += 2;
        }
        k += 10;
        break;
    }
    return k;
}

static int in_bare_arms(int n, int m)
{
    int k = 0;
    switch (n) {
    case 0:
        if (m)
    case 1: k += 1;
        else
    case 2: k += 2;
        k += 10;
        break;
    }
    return k;
}

static int in_a_loop_that_is_an_arm(int n, int m)
{
    int k = 0;
    switch (n) {
    case 0:
        if (m)
            while (k < 5) {
    case 1:
                k++;
            }
        else
            do
    case 2:
                k += 3;
            while (k < 10);
        break;
    }
    return k;
}

// The block declares an array, and the label stands behind the declaration.
static int past_an_array(int n)
{
    int k = 0;
    switch (n) {
    case 0: {
        int a[4];
    case 1:
        a[0] = n + 5;
        a[3] = a[0] * 2;
        k = a[3];
    }
    }
    return k;
}

// A coroutine: every call goes on where the last one returned.
static int next(void)
{
    static int state = 0;
    static int i;
    switch (state) {
    case 0:
        for (i = 0; i < 3; i++) {
            state = 1;
            return i * 10;
    case 1:;
        }
    }
    state = 2;
    return -1;
}

// A `break` of a loop stays the loop's; every other leaves the switch.
static int breaks(int n)
{
    int k = 0;
    switch (n) {
    case 0:
        for (int i = 0; i < 10; i++) {
            if (i == 3) {
                break;
            }
    case 1:
            if (n == 1) {
                k += 100;
                break;
            }
            k++;
        }
        k += 1000;
        if (k > 1000) {
            break;
        }
        k = -1;
        break;
    case 2:
        if (n == 2) {
            break;
        }
        k = -1;
        break;
    case 3:
        k = 3;
        if (0) {
    case 4:
            k += 4;
            break;
        }
        k += 30;
    }
    return k;
}

// `continue` goes on with the loop around the switch.
static int continues(void)
{
    int k = 0;
    for (int i = 0; i < 6; i++) {
        switch (i % 3) {
        case 0:
            if (0) {
        case 1:
                continue;
            }
            k += 10;
            break;
        default:
            k += 1;
        }
        k += 100;
    }
    return k;
}

static int in_loops(int n)
{
    int k = 0;
    int w = 0;
    switch (n) {
    case 0:
        do {
            k += 1;
    case 1:
            k += 2;
        } while (++w < 2);
        break;
    case 2:
        while (w < 3) {
            k += 10;
    case 3:
            w++;
        }
        break;
    case 4:
        for (int j = 0; j < 3; j++) {
            k += 1000;
    case 5:
            j = 2;
            k += 100;
        }
        break;
    }
    return k;
}

// A statement ahead of the first `case` that a label leads into.
static int loop_ahead(int n)
{
    int k = 0;
    switch (n) {
        do {
    case 1:
            n--;
            k++;
        } while (n > 0);
    }
    return k * 100 + n;
}

static int label_ahead(int n)
{
    int k = 0;
    switch (n) {
    again:
        n--;
        k++;
    case 3:
        if (n > 0) {
            goto again;
        }
    }
    return k * 100 + n;
}

static int one_in_another(int a, int b)
{
    int k = 0;
    switch (a) {
    case 0:
        if (0) {
    case 1:
            k += 1;
        }
        switch (b) {
        case 0:
            if (0) {
        case 1:
                k += 10;
                break;
            }
            k += 100;
            break;
        default:
            k += 1000;
        }
        k += 10000;
        break;
    }
    return k;
}

// A `goto` label and a `case` label on the same statement inside another one.
static int stacked_on_a_goto_label(int n)
{
    int k = 0;
    int again = 0;
    switch (n) {
    case 0:
        if (n == 0) {
    retry:
    case 1:
            k += 5;
        }
        if (again++ == 0) {
            goto retry;
        }
        break;
    case 2:
        goto retry;
    }
    return k;
}

static jmp_buf env;

static void jumps(void)
{
    longjmp(env, 1);
}

// The longjmp runs the switch again. The variable declared in the body keeps what it was given before.
static int with_setjmp(void)
{
    int k = 0;
    switch (setjmp(env)) {
        volatile int x;
    case 0:
        x = 42;
        jumps();
        break;
        if (0) {
    case 1:
            k = x;
        }
        break;
    default:
        k = -1;
    }
    return k;
}

static int without_default(unsigned n)
{
    int k = 7;
    switch (n) {
    case 1:
        if (k) {
    case 2:
            k += 1;
        }
        break;
    case -1:
        {
    case 'a':
            k += 2;
        }
    }
    return k;
}

static int with_default(int n)
{
    int k = 7;
    switch (n) {
    case 1:
        if (k) {
    default:
            k += 1;
        }
        break;
    case 2:
        k = 0;
    }
    return k;
}

// The body of a switch is any statement (C11 6.8.4), not only a block.
static int one_statement(int n)
{
    int r = 0;
    switch (n) case 1: r = 5;
    return r;
}

static int stacked_body(int n)
{
    int r = 0;
    switch (n) case 1: case 2: r = 7;
    return r;
}

static int only_default(int n)
{
    int r = 0;
    switch (n) default: r = n + 1;
    return r;
}

static int loop_body(int n)
{
    int k = 0;
    int w = 0;
    switch (n) while (w < 3) {
    case 0:
        k += 1;
    case 1:
        k += 10;
        w++;
    }
    return k;
}

static int do_body(int n)
{
    int k = 0;
    switch (n) do case 1: k++; while (k < 3);
    return k;
}

static int if_body(int n, int m)
{
    int k = 0;
    switch (n)
        if (m) {
    case 1:
            k = 1;
        } else {
    default:
            k = 2;
        }
    return k;
}

static int subjects;

static int subject(int n)
{
    subjects++;
    return n;
}

// Without a label nothing of the body runs, and the subject is evaluated all the same.
static int no_label(int n)
{
    int k = 3;
    switch (subject(n)) ;
    switch (subject(n)) k = 100;
    return k + subjects * 1000;
}

// Each `else` goes with the nearest `if` that has none.
static int else_goes_where(int a, int b, int c, int d)
{
    int r = 0;
    if (a)
        switch (b)
        case 1:
            if (c)
                r = 1;
            else if (d)
                r = 2;
            else
                r = 3;
    return r;
}

static int in_an_if_and_a_loop(int n)
{
    int k = 0;
    if (n > 0)
        switch (n) case 2: k = 20;
    else
        k = -20;
    for (int i = 0; i < 5; i++)
        switch (i) default: k++;
    return k;
}

static int break_in_a_body(int n)
{
    int k = 0;
    for (int i = 0; i < 4; i++) {
        switch (i) case 1: if (n) break; else k += 100;
        switch (n) break;
        switch (i) case 2: continue;
        k++;
    }
    return k;
}

static int goto_in_a_body(int n)
{
    int k = 0;
    switch (n) again: case 1: if (++k < 3) goto again;
    return k;
}

int main(void)
{
    for (int count = 1; count <= 19; count++) {
        duff(count);
    }
    for (int n = 0; n < 4; n++) {
        printf("dead if %d: %d\n", n, in_a_dead_if(n));
    }
    for (int n = 0; n < 4; n++) {
        printf("arms %d: %d %d, %d %d\n", n, in_braced_arms(n, 0), in_braced_arms(n, 1), in_bare_arms(n, 0),
            in_bare_arms(n, 1));
    }
    for (int n = 0; n < 4; n++) {
        printf("loop arm %d: %d %d\n", n, in_a_loop_that_is_an_arm(n, 0), in_a_loop_that_is_an_arm(n, 1));
    }
    for (int n = 0; n < 3; n++) {
        printf("array %d: %d\n", n, past_an_array(n));
    }
    for (int i = 0; i < 5; i++) {
        printf("next: %d\n", next());
    }
    for (int n = 0; n < 6; n++) {
        printf("breaks %d: %d\n", n, breaks(n));
    }
    printf("continues: %d\n", continues());
    for (int n = 0; n < 7; n++) {
        printf("loops %d: %d\n", n, in_loops(n));
    }
    printf("loop ahead: %d %d %d\n", loop_ahead(1), loop_ahead(2), loop_ahead(3));
    printf("label ahead: %d %d %d\n", label_ahead(1), label_ahead(3), label_ahead(4));
    for (int a = 0; a < 3; a++) {
        printf("nested %d: %d %d %d\n", a, one_in_another(a, 0), one_in_another(a, 1), one_in_another(a, 2));
    }
    for (int n = 0; n < 4; n++) {
        printf("stacked %d: %d\n", n, stacked_on_a_goto_label(n));
    }
    printf("setjmp: %d\n", with_setjmp());
    printf("no default: %d %d %d %d %d\n", without_default(1), without_default(2), without_default(3),
        without_default(4294967295u), without_default('a'));
    printf("default: %d %d %d\n", with_default(1), with_default(2), with_default(3));
    for (int n = 0; n < 4; n++) {
        printf("body %d: %d %d %d, %d %d, %d %d\n", n, one_statement(n), stacked_body(n), only_default(n),
            loop_body(n), do_body(n), if_body(n, 0), if_body(n, 1));
    }
    for (int n = 0; n < 3; n++) {
        printf("no label %d: %d\n", n, no_label(n));
    }
    for (int i = 0; i < 16; i++) {
        printf("else %d: %d\n", i, else_goes_where(i & 8, (i >> 2) & 1, i & 2, i & 1));
    }
    for (int n = 0; n < 3; n++) {
        printf("braceless %d: %d %d %d\n", n, in_an_if_and_a_loop(n), break_in_a_body(n), goto_in_a_body(n));
    }
    return 0;
}
