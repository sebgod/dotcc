/* A declaration before the first case label: control never reaches it, so its initializer does not run, but the name is in
   scope in the whole body and the object is there (C11 6.8.4.2p7 has the first example; GH #464). */
#include <stdio.h>
#include <string.h>
#include <setjmp.h>
static void f(int a) { printf("%d ", a); }
static void example(int expr) {
    switch (expr) {
        int i = 4;
        f(i);
    case 0:
        i = 17;
        /* falls through into default code */
    default:
        f(i == 17 ? i : 1);
    }
}

static int calls;
static int count(void) { return ++calls; }
static int not_run(int n) {
    switch (n) { int x = count(), y = 7; count(); case 1: x = 3; y = 1; return x + y; default: y = 2; x = 4; return x * y; }
}

/* Before, the assignment went to the outer variable. */
static void shadows(void) {
    int x = 2;
    switch (x) { int x; case 2: x = 7; f(x); break; case 7: f(-1); }
    f(x);
}

static int kinds(int n) {
    switch (n) {
        struct P { int x, y; } p, *q;
        typedef long T;
        enum { A = 5, B };
        static int kept = 40;
        extern int printf(const char *, ...);
        char buf[16], *s; int a[3] = { 1, 2, 3 }; double d; _Bool b; unsigned char c;
    case 1: p.x = A; q = &p; q->y = B; kept++; return p.x * p.y;
    case 2: { T t = sizeof(struct P); kept++; return (int)t + kept; }
    case 3: strcpy(buf, "seven"); s = buf; a[2] = 5; return (int)strlen(s) + a[2];
    case 4: d = 1.5; b = 9; c = 300; return (int)(d * 2) + b + c;
    }
    return 0;
}

static int in_a_loop(void) {
    int t = 0;
    for (int i = 0; i < 90000; i++) {
        switch (i % 3) {
            int k, big[100];
        case 0: k = i; big[99] = k; if (i % 2) continue; break;
        case 1: k = 2 * i; big[99] = 1; k += big[99]; break;
        default: k = 1; big[99] = 2; t += k + big[99]; break;
        }
        t += i % 7;
    }
    return t;
}

static int nested(int a, int b) {
    switch (a) {
        int x;
    case 1:
        switch (b) { int x, y; case 1: x = 1; y = 2; return x + y; case 2: y = 5; x = 6; return x * y; }
        x = 50; return x;
    case 2: x = 60; switch (b) { int z; default: z = x; return z + 1; }
    }
    return 0;
}

static jmp_buf env;
static void twice(void) {
    switch (setjmp(env)) { int x; case 0: x = 1; f(x); longjmp(env, 2); case 2: x = 5; f(x); }
}

/* No label at all: the subject is evaluated and nothing else. */
static void no_label(void) { switch (count()) { int x; x = 5; f(x); } }

int main(void) {
    example(0); f(not_run(1)); f(not_run(2)); f(calls); printf("\n");
    shadows(); printf("\n");
    for (int i = 0; i < 5; i++) f(kinds(i));
    printf("\n%d\n", in_a_loop());
    f(nested(1, 1)); f(nested(1, 2)); f(nested(1, 3)); f(nested(2, 9)); printf("\n");
    twice(); no_label(); f(calls); printf("\n");
    return 0;
}
