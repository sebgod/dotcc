/* GNU C computes with a pointer to void, or to a function, in steps of one byte
   (GH #674): gcc and clang take it without a warning, and much code uses it. */
#include <stdatomic.h>
#include <stddef.h>
#include <stdio.h>
#include <string.h>

enum step { ONE = 1, TWO };
struct record { int id; short tag[3]; double weight; };
struct reader { const void *at, *end; int reads; };

static char text[] = "abcdefghij";
static void *cursor = (void *)text + 2;      /* an address constant */
static void *const ends[2] = { (void *)text + 1, 3 + (void *)text };
static void *volatile shared;
static _Atomic(void *) counter;
static int calls;

static int one(void) { return 1; }
static int (*routine)(void) = one;

/* The usual uses: a buffer that is filled and read back, and a sort of anything. */
static void *put(void *at, const void *from, size_t n) { memcpy(at, from, n); return at + n; }

static int get(struct reader *r, void *to, size_t n) {
    if (r->end - r->at < (ptrdiff_t)n) return 0;
    memcpy(to, r->at, n);
    r->at += n;
    return ++r->reads;
}

static void swap(void *a, void *b, size_t n) {
    while (n--) {
        char kept = *(char *)a;
        *(char *)a++ = *(char *)b;
        *(char *)b++ = kept;
    }
}

static void sort(void *base, size_t n, size_t size, int (*compare)(const void *, const void *)) {
    for (void *i = base + size; i < base + n * size; i += size)
        for (void *j = i; j > base && compare(j - size, j) > 0; j -= size) swap(j, j - size, size);
}

static int by_value(const void *a, const void *b) { return *(const int *)a - *(const int *)b; }

static void **slot(void) { static void *held[2]; calls++; return &held[1]; }

int main(void) {
    char local[] = "0123456789";
    void *v = local;
    const void *c = local;
    int n = 3;

    v = v + 2; v++; v += 1;
    printf("%s %d\n", (char *)v, (int)(v - (void *)local));
    v -= 2; --v;
    printf("%s %s %s\n", (char *)v, (char *)(n + v), (char *)(v - 1));
    printf("%c", *(char *)v++); printf("%c", *(char *)++v); printf("%c", *(char *)v--); printf("%c\n", *(char *)--v);
    v += n; v += -1; v += TWO; v -= sizeof(short); v += (char)1; v += (n > 2); v -= 2L;
    printf("%s %d %d\n", (char *)v, v > c, (int)(c - v));
    printf("%s %s\n", (const char *)&c[4], (const char *)&*c);

    /* In every kind of object, which is evaluated once. */
    cursor += n; cursor++;
    printf("%s %s %s\n", (char *)cursor, (char *)ends[0], (char *)ends[1]);
    shared = text; shared += 2; shared++; ++shared; shared -= 1;
    counter = text; counter += 4; counter++; --counter;
    printf("%s %s %d\n", (char *)shared, (char *)counter, (int)(counter - shared));
    *slot() = text; *slot() += 5; (*slot())++; v = (*slot())--;
    c = *slot();
    printf("%s %s %d\n", (char *)v, (const char *)c, calls);
    struct reader r = { text, text + 4, 0 };
    r.at++; (&r)->at += 2; --r.at;
    printf("%s %d\n", (const char *)r.at, (int)(r.end - r.at));

    /* A buffer, written and read. */
    struct record record = { 7, { 1, 2, 3 }, 2.5 }, copy;
    char buffer[64];
    int id = 42, back = 0;
    void *end = put(put(buffer, &id, sizeof id), &record, sizeof record);
    r = (struct reader){ buffer, end, 0 };
    while (get(&r, r.reads ? (void *)&copy : &back, r.reads ? sizeof copy : sizeof back)) { }
    printf("%d %d %d %.1f %d\n", back, copy.id, copy.tag[2], copy.weight, r.reads);
    v = &record;
    *(short *)(v + offsetof(struct record, tag) + sizeof(short)) = 9;
    printf("%d %d\n", record.tag[1], (int)((void *)&record.weight - v));

    int numbers[] = { 5, 2, 9, 1, 7 };
    sort(numbers, 5, sizeof numbers[0], by_value);
    for (int i = 0; i < 5; i++) printf("%d ", numbers[i]);
    puts("");

    /* A pointer to a function steps by one byte too, and both have the size 1. */
    int (*f)(void) = one + 2;
    f--; routine++; routine -= 1;
    printf("%d %d %d %d\n", (int)(f - one), (f - 1)(), routine(), f == one + 1);
    printf("%d %d %d %d %d\n", (int)sizeof(void), (int)sizeof *v, (int)sizeof one, (int)sizeof *f, (int)sizeof f);
    return 0;
}
