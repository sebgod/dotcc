/* Two scopes of tags that not every compiler has: a statement that controls others is a
   block, and so is each of those, with or without braces (C99 6.8.4p3, 6.8.5p5); and
   `struct T;` declares a T of its block's own, whatever T means around it (6.7.2.3p7). */
#include <stdio.h>

struct node { int id, more; };

static int statements(void)
{
    int n, i;
    if (sizeof(struct item { char c[3]; }) == 3) { struct item t = { "ab" }; n = t.c[1]; }
    else n = (int)sizeof(struct item { char c[9]; });
    for (i = 0; i < 2; i++) n += (int)sizeof(struct item { short s[4]; });
    do n += (int)sizeof(struct item { char c; }); while (n % 7);
    while (sizeof(struct item { char c[5]; }) == 5) { struct item t = { "abcd" }; n += t.c[3]; break; }
    switch (sizeof(struct item { short s; })) { case 2: n += (int)sizeof(struct item { char c[11]; }); }
    { struct item { int last; } it; it.last = n; return it.last; }
}

static int hidden(void)
{
    struct node outer = { 5, 6 };
    struct node;
    struct hold { struct node *n; } h;
    struct node { short v; } inner = { 4 };
    h.n = &inner;
    return h.n->v * 100 + outer.more * 10 + (int)sizeof(struct node);
}

int main(void)
{
    printf("statements: %d\n", statements());
    printf("hidden: %d\n", hidden());
    return 0;
}
