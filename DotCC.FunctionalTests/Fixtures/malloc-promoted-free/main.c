/* A malloc that never leaves its function lives on the stack, and its `free` goes. That `free` may
   be all there is to an `if`, a loop or a label, and it may stand inside a larger expression
   (GH #388). */
#include <stdio.h>
#include <stdlib.h>

typedef struct { int x, y; } P;
struct Both { int v[2]; P in; };

static int two(const int *a) { return a[0] + a[1]; }
static int sum(P q) { return q.x + q.y; }

static int if_alone(int x) { char *p = malloc(16); p[0] = (char)x; int r = p[0]; if (x) free(p); return r; }
static int if_else(int x) { char *p = malloc(16); p[0] = (char)x; int r = p[0]; if (x > 3) free(p); else free(p); return r; }
static int label(int x) {
    P *p = malloc(sizeof(P)); p->x = x; int r = p->x;
    if (x) goto done;
    r++;
done: free(p);
    return r;
}
static int do_while(int x) { P *p = malloc(sizeof(P)); p->x = x; int r = p->x; do free(p); while (0); return r; }
static int for_loop(int x) { P *p = malloc(sizeof(P)); p->x = x; int r = p->x; for (int i = 0; i < 1; i++) free(p); return r; }
static int while_loop(int x) { P *p = malloc(sizeof(P)); p->x = x; int r = p->x, n = 1; while (n--) free(p); return r; }
static int in_switch(int x) {
    char *p = malloc(8); p[1] = (char)x; int r = p[1];
    switch (x) { case 1: free(p); break; case 2: r += 5; default: free(p); }
    return r;
}

static int literal(int x) { P *p = malloc(sizeof(P)); p->x = x; int r = two((int[]){ p->x, 1 }); free(p); return r; }
static int by_value(int x) { P *p = malloc(sizeof(P)); p->x = x; int r = sum((P){ p->x, p->x + 1 }); free(p); return r; }
static int initializers(int x) {
    P *p = malloc(sizeof(P)); p->x = x;
    int v[2] = { p->x, 2 }; struct Both w = { { p->x, 3 }, { p->x, 4 } };
    int r = two(v) + two(w.v) + sum(w.in);
    free(p);
    return r;
}

static int in_comma(int x) {
    char *p = malloc(16); p[0] = (char)x; int r = p[0];
    if (x > 9) { free(p); return 1; }
    r += (free(p), 1);
    return r;
}
static int in_ternary(int x) {
    P *p = malloc(sizeof(P)); p->x = x; int r = p->x;
    if (x > 9) { free(p); return 1; }
    x ? free(p) : (void)0;
    return r;
}
static int in_for_step(int x) {
    P *p = malloc(sizeof(P)); p->x = x; int r = p->x;
    if (x > 9) { free(p); return 1; }
    for (; x; x = 0, free(p)) r++;
    return r;
}

int main(void) {
    printf("%d %d %d %d\n", if_alone(5), if_alone(0), if_else(4), if_else(1));
    printf("%d %d %d %d %d\n", label(3), label(0), do_while(7), for_loop(8), while_loop(9));
    printf("%d %d %d\n", in_switch(1), in_switch(2), in_switch(3));
    printf("%d %d %d\n", literal(5), by_value(5), initializers(5));
    printf("%d %d %d\n", in_comma(5), in_ternary(5), in_for_step(5));
    return 0;
}
