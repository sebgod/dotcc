/* Every translation unit has a file scope of its own (C11 6.2.1p4): a `static`
   name is the unit's, and an external one is the same in all of them (GH #657). */
#include <stdio.h>

int a_report(int *out);
int b_report(int *out);
char **label_slot(void);

int total = 0;
char *label = "old";
int table[3] = { 5, 6, 7 };
int thing[2] = { 1, 2 };
static int count = 1000;
static int helper(int x) { return x - 1; }
extern int hidden;

static void show(const char *name, int n, const int *values)
{
    int i;
    printf("%s:", name);
    for (i = 0; i < n; i++) { printf(" %d", values[i]); }
    printf("\n");
}

int main(void)
{
    int values[9], n;
    n = a_report(values);
    show("a", n, values);
    n = b_report(values);
    show("b", n, values);
    *label_slot() = "new";
    printf("main: %d %s %d %d %d %d\n", total, label, thing[1], count, helper(3), hidden);
    return 0;
}
