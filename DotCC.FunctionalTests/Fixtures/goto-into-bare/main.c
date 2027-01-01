/* A goto to a label that stands on or inside a statement without braces of its own, or inside one that is itself
   labelled (GH #470). Each function runs with n 0, which enters from its start, and with n 1, which jumps in. */
#include <stdio.h>

static int in_labelled_if(int n)
{
    int r = 0, k = 0;
    if (n) goto middle;
again:
    if (r < 20) {
        r += 1;
    middle:
        r += 2;
        if (++k < 4) goto again;
    }
    return r * 10 + k;
}

static int in_labelled_else(int n)
{
    int r = 0, k = 0;
    if (n) goto middle;
again:
    if (k > 2)
        r += 100;
    else {
        r += 1;
    middle:
        r += 2;
        if (++k < 5) goto again;
    }
    return r * 10 + k;
}

static int in_while_of_if(int n)
{
    int r = 0, i = 0, c = 1;
    if (n) goto middle;
    if (c)
        while (i < 5) {
            r += 100;
        middle:
            i++;
            if (i == 2) continue;
            if (i == 4) break;
            r += i;
        }
    return r * 10 + i;
}

static int in_for_of_else(int n)
{
    int r = 0, i = 0;
    if (n) goto middle;
    if (r)
        r = 9;
    else
        for (; i < 5; i++) {
            r += 100;
        middle:
            if (i == 1) continue;
            if (i == 3) break;
            r += 1;
        }
    return r * 10 + i;
}

static int in_while_of_else_if(int n)
{
    int r = 0, i = 0, c = 1;
    if (n) goto middle;
    if (r)
        r = 9;
    else if (c)
        while (i < 3) {
            r += 100;
        middle:
            r += 1;
            i++;
        }
    else
        r = 7;
    return r * 10 + i;
}

static int in_if_of_while(int n)
{
    int r = 0, c = 3, d = 1;
    if (n) goto middle;
    while (c-- > 0)
        if (d) {
            r += 100;
        middle:
            r += 1;
        }
    return r * 10 + c;
}

static int in_while_of_while(int n)
{
    int r = 0, i = 0, j = 0;
    if (n) goto middle;
    while (i++ < 3)
        while (j < i * 2) {
            r += 100;
        middle:
            j++;
            if (j == 3) continue;
            if (j == 5) break;
            r += 1;
        }
    return r * 10 + j;
}

static int in_if_of_do(int n)
{
    int r = 0, d = 0, c = 1;
    if (n) goto middle;
    do
        if (c) {
            r += 100;
        middle:
            r += 1;
        }
    while (++d < 3);
    return r * 10 + d;
}

static int on_the_arm_of_if(int n)
{
    int r = 0, k = 0;
    if (n) goto middle;
    r = 1000;
again:
    if (k < 2)
    middle:
        r += 5;
    if (++k < 3) goto again;
    return r * 10 + k;
}

static int on_the_arm_of_else(int n)
{
    int r = 0, k = 0;
    if (n) goto middle;
    r = 1000;
again:
    if (k == 1)
        r += 100;
    else
    middle:
        r += 5;
    if (++k < 3) goto again;
    return r * 10 + k;
}

static int on_the_body_of_for(int n)
{
    int r = 0, i = 0;
    if (n) goto middle;
    r = 1000;
    for (; i < 4; i++)
    middle:
        r += i + 1;
    return r * 10 + i;
}

static int on_the_body_of_while(int n)
{
    int r = 0, i = 0;
    if (n) goto middle;
    r = 1000;
    while (i < 4)
    middle:
        r += ++i;
    return r * 10 + i;
}

static int on_the_body_of_do(int n)
{
    int r = 0, i = 0;
    if (n) goto middle;
    r = 1000;
    do
    middle:
        r += ++i;
    while (i < 4);
    return r * 10 + i;
}

/* No goto comes from outside: the label still may not stand there in C#. */
static int on_arms_only(int n)
{
    int r = 0;
    if (n) first: r += 1;
    else second: r += 2;
    while (r < 10)
    third:
        r += 3;
    if (r < 12) goto third;
    for (; r < 20;)
    fourth: fifth:
        r += 4;
    return r;
}

static int in_labelled_while(int n)
{
    int r = 0, i = 0, d = 1;
    if (n) goto middle;
again:
    while (i < 4)
        if (d) {
            r += 100;
        middle:
            r += ++i;
        }
    if (i < 6) {
        i++;
        goto again;
    }
    return r * 10 + i;
}

static int in_labelled_switch(int n)
{
    int r = 0, k = 0;
    if (n) goto middle;
again:
    switch (k) {
    case 0:
    case 1:
        if (r >= 0) {
            r += 100;
        middle:
            r += 1;
        }
        break;
    default:
        r += 1000;
    }
    if (++k < 3) goto again;
    return r * 10 + k;
}

static void show(const char *name, int (*f)(int))
{
    int from_start = f(0);
    int jumped_in = f(1);
    printf("%s %d %d\n", name, from_start, jumped_in);
}

int main(void)
{
    show("labelled-if", in_labelled_if);
    show("labelled-else", in_labelled_else);
    show("if-while", in_while_of_if);
    show("else-for", in_for_of_else);
    show("else-if-while", in_while_of_else_if);
    show("while-if", in_if_of_while);
    show("while-while", in_while_of_while);
    show("do-if", in_if_of_do);
    show("if-label", on_the_arm_of_if);
    show("else-label", on_the_arm_of_else);
    show("for-label", on_the_body_of_for);
    show("while-label", on_the_body_of_while);
    show("do-label", on_the_body_of_do);
    show("arms-only", on_arms_only);
    show("labelled-while", in_labelled_while);
    show("labelled-switch", in_labelled_switch);
    return 0;
}
