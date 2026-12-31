/* An assignment, ++ and -- have a value also where the object is volatile (C11 6.5.16p3,
   6.5.2.4p2), in every place that takes one. The value is the stored one, converted to the
   object's type; that of a postfix ++ or -- is the old one (GH #661). */
#include <stdio.h>

struct pair { int a; double b; };
enum level { LOW, MIDDLE, HIGH, BELOW = -1 };
typedef int *cursor;
typedef int (*step)(int);

static volatile int g, h;
static int cells[4] = { 10, 20, 30, 40 };
static volatile cursor at;                      /* the pointers are volatile, not what they point to */
static struct { volatile cursor p; volatile step f; volatile unsigned char n; } holder;
static volatile int row[3];
static int calls;

static int twice(int x) { return x * 2; }
static int less(int x) { return x - 1; }
static int next(void) { return calls++ % 3; }
static int set(int x) { return g = x; }
static int bump(volatile int *p) { return (*p)++; }

static void integers(void)
{
    volatile int v = 1;
    volatile unsigned char c = 250;
    int y = (v = 41), n = 0;
    printf("%d %d", y, v);
    g = h = 21;
    printf(" %d %d %d", g, h, twice(v = 5));
    n = set(7) * 10;
    n += g;
    printf(" %d %d", n, v += 3);
    printf(" %d", ++v);
    y = v++; n = v--;
    printf(" %d %d %d", y, n, v);
    y = c += 10; n = c--;
    printf(" %d %d %d", y, n, c);
    y = v = c = 300;
    printf(" %d %d %d\n", y, v, c);
}

static void conditions(void)
{
    volatile int v = 3, n = 0;
    int i, sum = 0;
    if (v = 0) { sum = 1000; }
    while (v++ < 4) { sum += v; }
    do { sum += 10; } while (--v);
    for (v = 0; v < 6; v += 2) { sum += v; }
    for (i = 0; i < 4; i++, i & 1 ? (void)(n = i) : (void)0) { sum += n; }
    sum += (v = 9) ? v-- : v++;
    sum += (v = 0) || (n = 5);
    printf("%d %d %d", sum, v, n);
    i = (v = 2, v + 1);
    switch (n = 4) { case 4: i += v++; break; default: i = 0; }
    printf(" %d %d", i, v);
    printf(" %d\n", cells[v = 1]);
}

static void others(void)
{
    volatile float f = 0.1f;
    volatile _Bool b = 0;
    volatile enum level l = LOW;
    volatile struct pair p = { 1, 1.5 };
    struct pair q = { 2, 2.5 };
    float old = f++;
    double kept = (f = 0.25);
    int was = b++, now = b, set_again = (b = 7);
    enum level before = l++, after = ++l;
    printf("%.9g %.9g %.2f", old, kept, f *= 3);
    printf(" %d %d %d", was, now, set_again);
    printf(" %d %d %d", before, after, l);
    printf(" %d %d", p.a, (int)sizeof(p = q));
    printf(" %d", (p = q).a);
    printf(" %.1f %d\n", (q = p).b, p.a);
}

static void pointers(void)
{
    volatile cursor p = cells;
    cursor q = p++;
    int n = *q;
    n = n * 100;
    n += *(p += 2);
    q = at = cells + 1;
    n += *at++;
    n += *--at;
    n += *q;
    holder.p = at;
    q = holder.p--;
    printf("%d %d %d", n, (int)(q - holder.p), *holder.p);
    n = (holder.f = twice)(4);
    printf(" %d %d", n, (holder.f = less)(4));
    printf(" %d %d", holder.f(n), holder.n = 260);
    printf(" %d", holder.n++);
    printf(" %d\n", holder.n);
}

static void places(void)
{
    volatile int *p = row;
    int n = row[next()] = 5;
    n += row[next()]++;
    n += row[next()] += 7;
    n += *p++;
    n += *p = 3;
    n += bump(p);
    printf("%d %d %d %d %d\n", n, row[0], row[1], row[2], calls);
}

int main(void)
{
    integers();
    conditions();
    others();
    pointers();
    places();
    return 0;
}
