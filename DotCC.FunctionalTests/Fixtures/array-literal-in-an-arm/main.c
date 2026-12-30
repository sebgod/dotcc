// An array literal in an arm that is not taken must not be evaluated: what it divides by or reads through is what the arm
// asks about.
#include <stdio.h>

struct S { int a, b; };
static int calls;

static int sum(const int *p) { return p[0] * 10 + p[1]; }
static int one(void) { calls++; return 1; }
static int over(int d) { return d ? sum((int[]){ 10 / d, 1 }) : 0; }
static int left(int d) { return d != 0 ? sum((int[]){ 7 % d, one() }) : one(); }
static int at(const int *p) { return p ? sum((int[]){ *p, 1 }) : 0; }
static int nth(const int *p, int i) { return p && sum((int[]){ p[i], 0 }); }
static int field(const struct S *s) { return !s || sum((int[]){ s->a, s->b }) == 34; }
static int deep(const int *p, int d) { return p ? d ? sum((int[]){ *p / d, 2 }) : sum((int[]){ *p, 3 }) : 4; }
static int fill(int n) {
    int r = 0;
    for (int i = 0; i < n; i++) r += i ? sum((int[]){ 100 / i, i }) : 0;
    return r;
}

int main(void) {
    int v[] = { 4, 5 };
    struct S s = { 3, 4 };
    printf("%d %d\n", over(5), over(0));
    printf("%d ", left(4));
    printf("%d ", left(0));
    printf("%d\n", calls);
    printf("%d %d\n", at(v), at(NULL));
    printf("%d %d %d\n", nth(v, 1), nth(NULL, 1), nth((int[]){ 0, 0 }, 1));
    printf("%d %d\n", field(&s), field(NULL));
    printf("%d %d %d\n", deep(v, 2), deep(v, 0), deep(NULL, 0));
    printf("%d\n", fill(5));
    return 0;
}
