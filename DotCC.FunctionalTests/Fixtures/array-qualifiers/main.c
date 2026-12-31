/* The qualifiers of an array are those of its elements (C11 6.7.3p9): an array type that a typedef
   names, or a member of a struct that is const or volatile, has const or volatile elements. */
#include <stdio.h>

typedef int row[3];
typedef row grid[2];
struct table { int cells[3]; char name[6]; int pair[2][2]; double scale[2]; int *links[2]; };

#define ELEMENT(a) _Generic(&(a)[0], int *: "int", const int *: "const int", volatile int *: "volatile int", \
    const volatile int *: "const volatile int", char *: "char", const char *: "const char", default: "other")

static const row fixed = { 1, 2, 3 };
const grid both = { { 4, 5, 6 }, { 7, 8, 9 } };
volatile row live;
volatile struct table state;
static int target = 5;

static int sum(const int *p, int n)
{
    int s = 0;
    while (n--) { s += *p++; }
    return s;
}

static void constants(const struct table *t)
{
    const row local = { 10, 20, 30 };
    const int (*rows)[3] = both;
    const int *cells = t->cells;
    const char *name = t->name;
    printf("%d %d %d %d", sum(fixed, 3), sum(both[1], 3), sum(local, 3), sum(t->cells, 3));
    printf(" %d %d %s %d %.1f %d\n", rows[1][2], cells[1], name, t->pair[1][0], t->scale[1], *t->links[0]);
    printf("%s, %s, %s, %s, %s, %s\n", ELEMENT(fixed), ELEMENT(both[0]), ELEMENT(local), ELEMENT(t->cells), ELEMENT(t->name), ELEMENT(t->pair[1]));
}

static void volatiles(volatile struct table *t)
{
    int i, *plain = &target;
    volatile int *cells = t->cells;
    for (i = 0; i < 3; i++) { t->cells[i] = i * 2; live[i] = t->cells[i] + 1; }
    t->cells[1] += 40;
    state.cells[2]++;
    --live[0];
    live[2] *= 3;
    t->name[0] = 'v'; t->name[1] = state.name[0] + 1; state.name[2] = 0;
    t->pair[1][0] = 9; state.pair[1][1]--;
    t->scale[1] = 1.5; state.scale[1] += 1;
    t->links[1] = plain; *state.links[1] += 1; ++*t->links[1];
    printf("%d %d %d %d %d %d", t->cells[0], cells[1], state.cells[2], live[0], live[1], live[2]);
    printf(" %c%c %d %d %.1f %d %d\n", t->name[0], state.name[1], state.pair[1][0], t->pair[1][1], t->scale[1], target, t->links[1] == &target);
    printf("%s, %s, %s\n", ELEMENT(live), ELEMENT(state.cells), ELEMENT(t->pair[0]));
}

int main(void)
{
    const struct table t = { { 1, 2, 4 }, "table", { { 1, 2 }, { 3, 4 } }, { 0.5, 2.5 }, { &target, 0 } };
    const volatile struct table *seen = &state;
    constants(&t);
    volatiles(&state);
    printf("%d %d %s\n", seen->cells[1], seen->pair[1][0], ELEMENT(seen->cells));
    return 0;
}
