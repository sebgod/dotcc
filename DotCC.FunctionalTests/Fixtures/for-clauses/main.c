/* The first and the third clause of a `for` are any expression in C, whose value
   nobody reads. C# takes a list of assignments, steps and calls there (GH #655). */

#include <assert.h>
#include <stdio.h>

struct pair { int a, b; };

static int calls;
static int next(void) { return ++calls; }
static struct pair both(int x) { struct pair p = { x, x }; calls += x; return p; }
static void one(void) { calls++; }
static void add(int x) { calls += x; }
static void bump(int *p) { ++*p; }

/* The arguments of a call come in no set order, so each loop returns its result. */

/* An operand without effect is left out. */
static int idle(void)
{
    int i, j = 7, n = 0;
    for (j, i = 0; i < 5; j, i++) { n += j; }
    for (; i; j) { i--; n++; }
    for ((void)0; i < 3; i++, (void)0, sizeof i, "text", &next) { n++; }
    return n;
}

/* A comma inside parentheses, and one inside a cast to void. */
static int commas(void)
{
    int i, j, k = 0;
    for ((i = 0, j = 10); i < j; (i++, j--)) { k++; }
    for (i = 0, (j = 0, k += 100); i < 3; i++, (j++, (void)(k++, j++))) { }
    return i + 10 * j + 1000 * k;
}

/* A value that is computed and dropped. */
static int values(void)
{
    int words[] = { 3, 4, 5, 0 }, *p, i, sum = 0;
    for (p = words; *p; *p++) { sum += *p; }
    for (i = 0; i < 4; words[i++]) { sum += 10; }
    for (i = 0; i < 4; -i++) { sum += 100; }
    for (calls = 0; calls < 6; next() + next()) { sum += 1000; }
    for (calls = 0; calls < 6; both(2).b) { sum += 10000; }
    for (calls = 0; calls < 6; (long)next()) { sum += 100000; }
    return sum;
}

/* A choice between calls, with a value and without one. */
static int choices(void)
{
    int i, n = 0;
    calls = 0;
    for (i = 0; i < 10; i & 1 ? next() : both(2).a, i++) { }
    for (i = 0; i < 10; i & 1 ? one() : add(100), i++) { if (i == 3) { continue; } n++; }
    for (i = 0; i < 10; i & 1 ? (one(), add(1000)) : (void)0, i++) { }
    for (i = 0; i < 10; i & 1 ? i & 2 ? add(10000) : bump(&n) : (void)0, i++) { }
    for (i > 5 ? one() : add(100000), i = 0; i < 10; i > 6 && next(), i++) { }
    return calls + 1000000 * n;
}

/* `assert` is such a choice. */
static int asserted(void)
{
    int i, n = 0;
    for (i = 0, assert(n == 0); i < 5; assert(i < 100), i++) { n += i; }
    return n;
}

int main(void)
{
    printf("idle: %d\n", idle());
    printf("commas: %d\n", commas());
    printf("values: %d\n", values());
    printf("choices: %d\n", choices());
    printf("asserted: %d\n", asserted());
    return 0;
}
