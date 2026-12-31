/* A jmp_buf is an array (C11 7.13p2) and holds nothing but numbers: it may be
   in memory from malloc, or one of an array of them, and a function that is
   given one arms its caller's. */
#include <setjmp.h>
#include <stdio.h>
#include <stdlib.h>

struct task { int id; jmp_buf back; int done; };

/* A garbage collector sees nothing that is in malloc's memory. If a buffer held
   an object, this loop would make enough of them for the task's to be lost. */
static jmp_buf inner;
static volatile int armed;
static void churn(void) {
    for (volatile int i = 0; i < 100000; i++) {
        if (setjmp(inner) == 0) { armed = i; } else { puts("never"); }
    }
}

static void run(struct task *t) {
    churn();
    t->done = t->id * 2;
    longjmp(t->back, t->id + 1);
}

static void in_malloc(void) {
    int sum = 0;
    for (int i = 0; i < 20; i++) {
        struct task *t = malloc(sizeof *t);
        t->id = i;
        if (setjmp(t->back) == 0) { run(t); }
        else { sum += t->done; }
        free(t);
    }
    printf("malloc %d\n", sum);
}

/* The buffer's expression is evaluated once. */
static jmp_buf handlers[4];
static int top;
static void drop(void) { longjmp(handlers[--top], 1); }

static void in_an_array(void) {
    volatile int seen = 0;
    if (setjmp(handlers[top++]) == 0) {
        if (setjmp(handlers[top++]) == 0) {
            if (setjmp(handlers[top++]) == 0) { seen += 1; drop(); }
            else { seen += 10; drop(); }
        } else { seen += 100; drop(); }
    } else { seen += 1000; }
    printf("array %d, %d left\n", seen, top);
}

static jmp_buf shared;
static void fails(void) { longjmp(shared, 1); }
static void works(void) { }
static int guarded(jmp_buf back, void (*work)(void)) {
    if (setjmp(back) == 0) { work(); return 1; }
    else { return 2; }
}

static void leave(jmp_buf *to) { longjmp(*to, 7); }
static void in_a_function(void) {
    jmp_buf two[2];
    volatile int seen = 0;
    if (setjmp(two[1]) == 0) { leave(&two[1]); } else { seen += 1; }
    if (setjmp(two[0]) == 0) { leave(two); } else { seen += 10; }
    printf("local %d\n", seen);
}

int main(void) {
    in_malloc();
    in_an_array();
    printf("callee %d %d\n", guarded(shared, fails), guarded(shared, works));
    in_a_function();
    return 0;
}
