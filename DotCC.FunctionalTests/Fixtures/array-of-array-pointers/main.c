/* GH #393: an array of pointers to arrays, in every storage. */
#include <stdio.h>

typedef int row3[3];

static int a[3] = {1, 2, 3};
static int b[3] = {4, 5, 6};
static int m[2][3] = {{7, 8, 9}, {10, 11, 12}};

static int (*gqs[2])[3] = { &a, &b };
static int (*gpart[3])[3] = { &b };
static row3 *grows[3] = { &a, m, &m[1] };

struct holder {
    int (*in[2])[3];
    row3 *rows[2];
};

static struct holder gh = { { &a, &b }, { m, &m[1] } };

static void locals(void)
{
    int x[3] = {1, 2, 3}, y[3] = {4, 5, 6};
    int (*qs[2])[3] = { &x, &y };
    int (*part[4])[3] = { &y };
    row3 *rows[3] = { &x, m, &m[1] };
    int (*later[2])[3];

    printf("%d %d %d\n", (*qs[1])[2], qs[1][0][2], (*qs[0])[0]);
    printf("%d %d %d\n", (*part[0])[1], part[1] == NULL, part[3] == NULL);
    printf("%d %d %d\n", (*rows[0])[2], (*rows[1])[0], rows[2][0][1]);
    later[0] = &y;
    later[1] = &m[1];
    (*later[0])[0] = 40;
    printf("%d %d %d\n", y[0], (*later[1])[2], (int)(sizeof qs / sizeof qs[0]));
}

static void statics(void)
{
    static int x[3] = {13, 14, 15};
    static int (*qs[3])[3] = { &x, &a };
    (*qs[0])[1]++;
    printf("%d %d %d %d\n", x[1], (*qs[1])[2], qs[0][0][2], qs[2] == NULL);
}

static void file_scope(void)
{
    printf("%d %d\n", (*gqs[1])[2], gqs[0][0][1]);
    printf("%d %d %d\n", (*gpart[0])[0], gpart[1] == NULL, gpart[2] == NULL);
    printf("%d %d %d\n", (*grows[0])[0], (*grows[1])[1], grows[2][0][2]);
}

static void members(void)
{
    int x[3] = {21, 22, 23};
    struct holder h = { { &x, &b } };
    printf("%d %d %d\n", (*h.in[0])[2], h.in[1][0][0], h.rows[0] == NULL);
    h.rows[1] = &x;
    printf("%d\n", (*h.rows[1])[1]);
    printf("%d %d %d %d\n", (*gh.in[0])[0], gh.in[1][0][1], (*gh.rows[0])[2], gh.rows[1][0][0]);
}

static void tables(void)
{
    int x[3] = {31, 32, 33};
    int (*t[2][2])[3] = { { &x, &a }, { &m[1] } };
    printf("%d %d %d\n", (*t[0][0])[2], t[0][1][0][1], (*t[1][0])[0]);
    printf("%d\n", t[1][1] == NULL);
}

int main(void)
{
    locals();
    statics();
    file_scope();
    members();
    tables();
    return 0;
}
