/* The tag of a struct, union or enum has the scope of its declaration (C11 6.2.1,
   6.7.2.3): declared again in another function, in a block or in a parameter list, it
   is another type (GH #660). */
#include <stdio.h>

struct point { int x, y; };
enum level { LOW = 1, HIGH = 5 };

static int first(void) { struct point { char c; } p = { 3 }; return p.c * 10 + (int)sizeof p; }
static int second(void) { struct point { short s[5]; } p = { { 1, 2, 3, 4, 5 } }; return p.s[4] * 10 + (int)sizeof p; }
static int third(void) { struct point p = { 6, 7 }; return p.x * p.y * 10 + (int)sizeof p; }

/* Each block has its own, and what was declared outside keeps its type. */
static int blocks(void)
{
    struct point p = { 1, 2 }, *outer = &p;
    int n = 0;
    {
        struct point { struct point *next; double d[2]; } a = { 0, { 1.5, 2.5 } }, b = { &a, { 0 } };
        n += (int)sizeof a + (int)b.next->d[1];
        outer->x += 10;
        { union point { char c[3]; } u = { "ab" }; n += (int)sizeof u + u.c[1]; }
        { enum point { NONE, ALL = 40 } e = ALL; n += e; }
        { typedef struct { char t[7]; } level; level l = { "x" }; enum level h = HIGH; n += (int)sizeof l + h; }
        outer->y += sizeof(struct point) == sizeof a;
    }
    { struct point q = *outer; n = n * 100 + q.x * q.y + (int)sizeof q; }
    return n;
}

/* A type can be used before it is complete. */
static int forward(void)
{
    struct link;
    struct node { struct link *l; };
    struct link { int v; struct node *n; };
    struct node nd;
    struct link lk = { 9, &nd };
    nd.l = &lk;
    return lk.n->l->v;
}

/* A parameter list has a scope, which goes on in the function's body. */
static int in_params(int n, struct local { char a, b; } *p)
{
    struct local copy = { 1, 2 };
    if (p) { copy = *p; }
    return n + copy.a * 10 + copy.b + (int)sizeof(struct local);
}
static int after_params(void) { struct local { int a[3]; } l = { { 1, 2, 3 } }; return l.a[2] + (int)sizeof l; }

static int enums(void)
{
    enum level { LOW = 20, MIDDLE } l = MIDDLE;
    int n = l + LOW;
    { enum { LOW = 3 }; n = n * 10 + LOW; }
    return n + HIGH;
}

/* A static object and a compound literal of a block's type. */
static int kept(int add)
{
    static struct point { short total; } sum = { 100 };
    struct point *step = &(struct point){ (short)add };
    sum.total = (short)(sum.total + step->total);
    return sum.total;
}

int main(void)
{
    struct point p = { 1, 1 };
    enum level l = LOW;
    printf("functions: %d %d %d\n", first(), second(), third());
    printf("blocks: %d\n", blocks());
    printf("forward: %d\n", forward());
    printf("params: %d %d\n", in_params(5, NULL), after_params());
    printf("enums: %d %d\n", enums(), l + HIGH);
    printf("kept: %d", kept(5));
    printf(" %d\n", kept(7));
    printf("file: %d %d\n", p.x + p.y, (int)sizeof p);
    return 0;
}
