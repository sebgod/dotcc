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

/* A jump back to a section's first label, from another section. */
static int back_to_section_start(int n)
{
    int r = 0, pass = 0;
    switch (n) {
    case 1:
    L:;
        if (pass++) goto done;
        int x = 7;
        r += 1;
    done:
        r += x;
        /* fall through */
    case 2:
        if (pass < 2) goto L;
        return r;
    }
    return -1;
}

/* A jump from a later section into the middle of an earlier one. */
static int back_into_section(int a)
{
    int r = 0, pass = 0;
    switch (a) {
    case 1:
        goto hit;
    case 2:
        r += 2;
    hit:;
        if (pass++) goto done;
        int x = 7;
        r += 1;
    done:
        r += x;
        /* fall through */
    case 3:
        r += 100;
        if (pass == 1) goto hit;
        break;
    }
    return r;
}

/* A goto from a nested switch, past a declaration, to a bare label in another case. */
static int nested_past_array(int a, int b)
{
    int r = 0;
    switch (a) {
    case 1:
        switch (b) { case 7: goto two; default: r = 1; }
        break;
    case 2:;
        int v[2];
        v[0] = 3;
        r = v[0];
    two:
        v[1] = 4;
        r += v[1];
        break;
    }
    return r;
}

static int nested_past_scalar(int a, int b)
{
    int r = 0;
    switch (a) {
    case 1:
        switch (b) { case 7: goto two; default: r = 1; }
        break;
    case 2:;
        int x = 3;
        r = x;
    two:
        if (b == 7) x = 1;
        r += x;
        break;
    }
    return r;
}

/* The goto stands in a nested switch of a later case. */
static int nested_back(int a)
{
    int r = 0;
    switch (a) {
    case 1:;
        int v[2] = { 1, 2 };
    back:
        v[0] = 9;
        v[1] = a;
        r += v[0] + v[1];
        break;
    case 2:
        switch (a) { case 2: goto back; }
        break;
    }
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

/* A switch is all that a section of another one holds. */
static int nested_whole_section(int a, int b)
{
    switch (a) {
    case 0:
        return 0;
    default:
        switch (b) {
        case 0:;
            int v = 1;
            return v;
        case 1:
            v = 2;
            return v;
        default:
            return 3;
        }
    }
    return 9;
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
    printf("%d\n", case_setjmp());
    printf("%d %d %d\n", back_to_section_start(1), back_into_section(1), back_into_section(2));
    printf("%d %d %d\n", nested_past_array(1, 7), nested_past_array(1, 0), nested_past_array(2, 0));
    printf("%d %d %d\n", nested_past_scalar(1, 7), nested_past_scalar(1, 0), nested_past_scalar(2, 0));
    printf("%d %d\n", nested_back(1), nested_back(2));
    printf("%d %d %d %d\n", nested_whole_section(0, 0), nested_whole_section(1, 0), nested_whole_section(1, 1), nested_whole_section(1, 2));
    return 0;
}
