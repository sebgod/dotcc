/* The C23 shapes of jump-past-declaration/: a constexpr that a later case
 * names, and a declaration behind two labels.
 */
#include <stdio.h>

/* A goto over a declaration that stands behind two labels. */
static int over_two_labels(int n)
{
    if (n) goto done;
L1: L2: int x[2];
    x[0] = 1;
done:
    x[1] = 2;
    return x[1];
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

/* The constexpr a later case names takes its value from another one. */
static int case_constexpr_chain(int n)
{
    switch (n) {
    case 1:;
        constexpr int k1 = 3;
        constexpr int k2 = k1 + 1;
        return k2;
    case 2:
        return k2 + 10;
    }
    return -1;
}

int main(void)
{
    printf("%d %d\n", over_two_labels(0), over_two_labels(1));
    printf("%d %d\n", case_constexpr(1), case_constexpr(2));
    printf("%d %d\n", case_constexpr_chain(1), case_constexpr_chain(2));
    return 0;
}
