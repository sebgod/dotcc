// A volatile bit-field (GH #457): the access is volatile on the storage unit,
// so a field has to keep its value and its neighbours in the unit theirs.
// Covers a field declared volatile, and a plain field reached through a
// volatile struct or union (C11 6.5.2.3p3).
#include <stdio.h>

enum e { A, B, C };

struct V {
    volatile unsigned a : 5;
    volatile int s : 4;
    volatile _Bool f : 1;
    volatile enum e k : 3;
};

struct P {
    unsigned plain : 6;
    int sgn : 4;
    unsigned next : 7;
};

struct O {
    int before;
    struct P inner;
};

union U {
    volatile unsigned u : 7;
    unsigned whole;
};

static volatile struct P global_p;
static struct V global_v;

static struct V give(void)
{
    struct V r = {0};
    r.a = 21;
    r.s = -3;
    return r;
}

static void show_v(const char *what, volatile struct V *v)
{
    printf("%s: a=%d s=%d f=%d k=%d\n", what, (int)v->a, (int)v->s, (int)v->f, (int)v->k);
}

static void show_p(const char *what, volatile struct P *p)
{
    printf("%s: plain=%d sgn=%d next=%d\n", what, (int)p->plain, (int)p->sgn, (int)p->next);
}

static void issue_program(void)
{
    struct V v = {0};
    v.a = 40;
    v.s += 9;
    v.a++;
    printf("issue: a=%d s=%d\n", (int)v.a, (int)v.s);
}

static void declared_volatile(struct V *v)
{
    int x;

    v->a = 17;
    v->s = -2;
    v->f = 1;
    v->k = C;
    show_v("set", v);

    v->a += 20;
    v->s -= 7;
    show_v("compound", v);

    v->a <<= 2;
    v->a |= 1;
    v->s *= 3;
    show_v("shift", v);

    x = v->a++;
    printf("a++ gave %d\n", x);
    x = ++v->a;
    printf("++a gave %d\n", x);
    x = v->s--;
    printf("s-- gave %d\n", x);
    x = --v->s;
    printf("--s gave %d\n", x);
    show_v("steps", v);

    x = (v->a = 40);
    printf("a = 40 gave %d\n", x);
    x = (v->s += 9);
    printf("s += 9 gave %d\n", x);
    x = (v->f = 5);
    printf("f = 5 gave %d\n", x);
    x = (v->k = B);
    printf("k = B gave %d\n", x);
    show_v("stored", v);

    v->a;
    (void)v->s;

    for (v->a = 28; v->a != 2; v->a++) {
        printf("loop a=%d\n", (int)v->a);
    }
    show_v("after loop", v);
}

static void through_volatile(volatile struct P *p)
{
    int x;

    p->plain = 70;
    p->sgn = 9;
    p->next = 100;
    show_p("set", p);

    p->plain += 60;
    p->sgn -= 3;
    p->next ^= 5;
    show_p("compound", p);

    x = p->plain++;
    printf("plain++ gave %d\n", x);
    x = ++p->sgn;
    printf("++sgn gave %d\n", x);
    x = p->sgn--;
    printf("sgn-- gave %d\n", x);
    x = --p->plain;
    printf("--plain gave %d\n", x);
    show_p("steps", p);

    x = (p->plain = 200);
    printf("plain = 200 gave %d\n", x);
    x = (p->sgn += 12);
    printf("sgn += 12 gave %d\n", x);
    show_p("stored", p);

    p->plain;
    (void)p->next;

    for (p->sgn = 0; p->sgn < 3; ++p->sgn) {
        printf("loop sgn=%d\n", (int)p->sgn);
    }
    show_p("after loop", p);
}

int main(void)
{
    struct V v = {0};
    volatile struct V vv = {0};
    volatile struct P local_p = {1, 2, 3};
    volatile struct P array[3] = {{10, 1, 1}, {20, 2, 2}, {30, 3, 3}};
    volatile struct P *step = array;
    volatile struct O o = {0};
    struct O plain_o = {0};
    volatile union U w;
    union U d;
    int i;

    issue_program();

    printf("-- declared volatile\n");
    declared_volatile(&v);
    vv.a = 3;
    vv.s = 5;
    vv.a += vv.s;
    show_v("volatile object", &vv);
    global_v.a = 30;
    global_v.a += 5;
    global_v.s--;
    show_v("global", &global_v);

    printf("-- through a pointer\n");
    through_volatile(&local_p);

    printf("-- by value\n");
    local_p.plain = 63;
    local_p.plain++;
    local_p.next += 27;
    show_p("local", &local_p);

    printf("-- file scope\n");
    global_p.plain = 12;
    global_p.sgn = -1;
    global_p.plain *= 11;
    global_p.next++;
    show_p("global", &global_p);

    printf("-- stepped pointer\n");
    step++->plain += 1;
    step++->sgn++;
    printf("stepped %d\n", (int)(step - array));
    for (i = 0; i < 3; i++) {
        show_p("element", &array[i]);
    }

    printf("-- nested\n");
    o.before = 7;
    o.inner.plain = 33;
    o.inner.next = 90;
    o.inner.plain += 2;
    o.inner.sgn--;
    show_p("nested", &o.inner);
    {
        volatile struct O *po = &plain_o;
        po->inner.plain = 45;
        po->inner.plain++;
        po->inner.next -= 1;
        show_p("nested pointer", &po->inner);
    }
    printf("before=%d\n", o.before);

    printf("-- union\n");
    w.whole = 0xFFFFFF00u;
    w.u = 5;
    w.u += 3;
    w.u++;
    printf("volatile member: u=%d whole=%08x\n", (int)w.u, w.whole);
    d.whole = 0;
    d.u = 127;
    d.u++;
    printf("wrapped: u=%d whole=%08x\n", (int)d.u, d.whole);

    printf("-- returned struct\n");
    printf("give: a=%d s=%d\n", (int)give().a, (int)give().s);

    return 0;
}
