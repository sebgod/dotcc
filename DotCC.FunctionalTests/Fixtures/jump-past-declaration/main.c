/* A variable exists from the moment control enters its block, however control
 * gets to the use (C11 6.2.4p6): past a goto over its declaration, or in a later
 * case than the one that declares it. Nothing here reads an indeterminate value.
 */
#include <setjmp.h>
#include <stdio.h>

struct pt { int x, y; };

/* A goto over an array. */
static int over_array(int n)
{
    if (n) goto done;
    int a[2];
    a[0] = 1;
done:
    a[1] = 2;
    return a[1];
}

/* A goto over an initialized array, and a jump back over it. */
static int over_init(int n)
{
    int r = 0;
again:
    if (n) { n = 0; goto done; }
    int a[3] = { 4, 5 };
    r += a[0] + a[1] + a[2];
done:
    a[2] = 2;
    r += a[2];
    if (r < 12) goto again;
    return r;
}

/* A jump back must not reset the variable: it is the same one. */
static int back(void)
{
    int pass = 0, r = 0;
again:;
    if (pass++) goto done;
    int x = 7;
    r += 1;
done:
    r += x;
    if (pass < 2) goto again;
    return r;
}

/* The labelled statement holds the goto. */
static int back_labelled_goto(void)
{
    int pass = 0, r = 0;
again:
    if (pass++) goto done;
    int x = 7;
    r += 1;
done:
    r += x;
    if (pass < 2) goto again;
    return r;
}

/* The goto stands before the label. */
static int back_goto_first(int n)
{
    int r = 0, pass = 0;
    if (n) goto mid;
    r += 100;
mid:;
    pass++;
    if (pass == 2) goto done;
    int x = 7;
    r += 1;
done:
    r += x;
    if (pass < 2) goto mid;
    return r;
}

static int case_array(int n)
{
    switch (n) {
    case 1:;
        int b[4];
        b[0] = 1;
        return b[0];
    case 2:
        b[0] = 8;
        return b[0];
    }
    return -1;
}

static int case_scalar(int n)
{
    switch (n) {
    case 1:;
        int x = 3;
        n += x;
        /* fall through */
    case 2:
        if (n == 4) return x;
        x = 9;
        return x;
    }
    return -1;
}

static int case_struct_array(int n)
{
    switch (n) {
    case 1:;
        struct pt ps[2] = { { 1, 2 }, { 3, 4 } };
        return ps[0].x + ps[1].y;
    case 2:
        ps[1].x = 5;
        ps[1].y = 6;
        return ps[1].x * ps[1].y;
    }
    return -1;
}

static int case_struct(int n)
{
    switch (n) {
    case 1:;
        struct pt p = { 7, 8 };
        return p.x + p.y;
    case 2:
        p.x = 2;
        p.y = 3;
        return p.x * 10 + p.y;
    }
    return -1;
}

static int case_constexpr(int n)
{
    switch (n) {
    case 1:;
        constexpr int k = 5;
        return k;
    case 2:
        return k + 1;
    }
    return -1;
}

static jmp_buf env;

/* The second run of the capture must find x as the first one left it. */
static int case_setjmp(void)
{
    switch (setjmp(env)) {
    case 0:;
        volatile int x = 5;
        longjmp(env, 1);
    case 1:
        return x;
    }
    return -1;
}

int main(void)
{
    printf("%d %d\n", over_array(0), over_array(1));
    printf("%d %d\n", over_init(0), over_init(1));
    printf("%d %d %d %d\n", back(), back_labelled_goto(), back_goto_first(0), back_goto_first(1));
    printf("%d %d\n", case_array(1), case_array(2));
    printf("%d %d\n", case_scalar(1), case_scalar(2));
    printf("%d %d\n", case_struct_array(1), case_struct_array(2));
    printf("%d %d\n", case_struct(1), case_struct(2));
    printf("%d %d\n", case_constexpr(1), case_constexpr(2));
    printf("%d\n", case_setjmp());
    return 0;
}
