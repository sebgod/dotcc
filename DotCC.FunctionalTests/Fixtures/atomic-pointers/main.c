/* Atomic pointers, pointers to functions, enums and _Bool, wherever an object can stand (C11 6.7.3, 7.17;
   GH #667). `_Atomic` after a `*` is the pointer's own qualifier, also before a parenthesis:
   `int *_Atomic (p)` declares `p`. */
#include <stdio.h>
#include <stdatomic.h>

enum level { LOW, MIDDLE, HIGH, TOP = 7 };
typedef int (*op)(int);
struct pair { int a, b; };
struct holder { char tag; int *_Atomic at; _Atomic op run; _Atomic enum level level; _Atomic _Bool on; int tail; };

static int twice(int n) { return n * 2; }
static int negate(int n) { return -n; }

static int cells[8] = { 10, 11, 12, 13, 14, 15, 16, 17 };
static struct pair pairs[4] = { { 1, 2 }, { 3, 4 }, { 5, 6 }, { 7, 8 } };
static int *_Atomic at = cells;
static _Atomic(struct pair *) pair_at;
static _Atomic op run = twice;
static int (*_Atomic also)(int) = negate;
static _Atomic enum level level = MIDDLE;
static atomic_bool on;
static struct holder global = { 'g', cells + 1, negate, HIGH, 1, 9 };
static int *_Atomic table[3] = { cells, cells + 1, cells + 2 };

static int index_of(const int *p) { return p ? (int)(p - cells) : -1; }

static int *walk(int *_Atomic *where, int by)
{
    int *old = (*where)++;
    *where += by;
    --*where;
    **where += 100;
    return old;
}

static void pointers(void)
{
    int *_Atomic (local) = cells + 2;
    int *_Atomic const fixed = cells + 7;
    int *plain = local, *old = walk(&at, 2);
    static int *_Atomic kept;
    printf("%d %d %d %d %d", index_of(old), index_of(at), cells[2], index_of(plain), *fixed);
    kept = local = plain = at + 1;
    local -= 2;
    old = local--;
    printf(" %d %d %d", index_of(kept), index_of(old), index_of(local));
    plain = ++local;
    printf(" %d %d %d\n", index_of(plain), *local, local[1]);
    pair_at = pairs;
    pair_at++;
    pair_at->a += 20;
    printf("%d", pair_at->a);
    pair_at += 2;
    printf(" %d", pair_at->b);
    pair_at = 0;
    printf(" %d %d %d\n", !pair_at, pair_at == 0, pair_at ? 1 : 2);
    table[1] = at;
    table[2]++;
    walk(&table[0], 1);
    walk(table + 1, 1);
    printf("%d %d %d\n", index_of(table[0]), index_of(table[1]), index_of(table[2]));
}

static void functions(void)
{
    _Atomic op local = run;
    printf("%d %d %d", run(5), also(5), (*local)(6));
    local = also;
    run = local;
    also = twice;
    printf(" %d %d", run(7), global.run(8));
    global.run = 0;
    printf(" %d %d\n", global.run == 0, also ? also(9) : 0);
}

static void values(struct holder *h)
{
    _Atomic enum level l = LOW;
    _Atomic _Bool b = 0;
    int old = l++, then = b++;
    printf("%d %d %d %d", old, l, then, b);
    l |= HIGH; b--; b--;
    printf(" %d %d", l, b);
    l = TOP; b = 5; level += 1; on = !on;
    printf(" %d %d %d %d\n", l, b, level, on);
    h->at += 2; h->level = l; h->on ^= 1; h->on = h->on || h->level == TOP;
    ++*h->at;
    printf("%c %d %d %d %d %d", h->tag, index_of(h->at), h->level, h->on, h->tail, cells[3]);
    switch (h->level) { case TOP: puts(" top"); break; default: puts(" other"); }
}

static void generic_functions(void)
{
    int *want = cells, *old = atomic_exchange(&at, cells + 5);
    printf("%d %d", index_of(old), index_of(atomic_load(&at)));
    printf(" %d", atomic_compare_exchange_strong(&at, &want, cells));
    printf(" %d", index_of(want));
    printf(" %d", atomic_compare_exchange_strong(&at, &want, cells + 1));
    printf(" %d %d\n", index_of(at), atomic_is_lock_free(&at));
    atomic_store(&global.at, cells + 6);
    atomic_init(&table[0], cells + 4);
    atomic_flag flag = ATOMIC_FLAG_INIT;
    atomic_flag_test_and_set(&flag);
    printf("%d %d %d", *atomic_load(&global.at), *atomic_load(table), atomic_flag_test_and_set(&flag));
    op was = atomic_exchange(&run, twice), next = twice;
    printf(" %d %d", was(3), atomic_load(&run)(3));
    printf(" %d", atomic_compare_exchange_strong(&run, &next, negate));
    printf(" %d\n", run(4));
    enum level l = atomic_fetch_add(&level, 5);
    printf("%d %d", l, level);
    l = atomic_exchange(&level, LOW);
    printf(" %d", l);
    printf(" %d", atomic_fetch_or(&level, 3));
    printf(" %d %d\n", level, atomic_exchange(&on, 1));
}

int main(void)
{
    pointers();
    functions();
    values(&global);
    generic_functions();
    return 0;
}
