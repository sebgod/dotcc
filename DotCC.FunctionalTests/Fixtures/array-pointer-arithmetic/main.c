/* Arithmetic on a pointer to an array steps by rows (GH #469), with gcc's answers. */
#include <stdio.h>

static int (*gp)[3];
static int (*g2)[3];
static int *ip;

static int sum(int m[][2], int rows) { int t = 0; while (rows--) { t += (*m)[0] * 10 + (*m)[1]; m++; } return t; }
static int sum2(int (*m)[2], int rows) { int t = 0; for (int i = 0; i < rows; i++, m++) t += m[0][1]; return t; }

static void steps(void)
{
    int m[4][3] = { { 1, 2, 3 }, { 4, 5, 6 }, { 7, 8, 9 }, { 10, 11, 12 } };
    int (*r)[3] = m, (*q)[3];
    printf("plus %d\n", (*(r + 1))[0]);
    printf("minus %d\n", (*(m + 3 - 1))[0]);
    printf("index %d\n", r[2][1]);
    q = r; q++; printf("postinc %d\n", (*q)[0]);
    q = r; ++q; printf("preinc %d\n", (*q)[0]);
    q = m + 2; q--; printf("postdec %d\n", (*q)[0]);
    q = m + 2; --q; printf("predec %d\n", (*q)[0]);
    q = r; q += 2; printf("addassign %d\n", (*q)[0]);
    q = m + 3; q -= 2; printf("subassign %d\n", (*q)[0]);
    q = m + 3; printf("diff %d\n", (int)(q - r));
    q = r; printf("value of q++ %d\n", (*q++)[0]); printf("after %d\n", (*q)[0]);
    int n = 0; for (q = m; q < m + 4; q++) n++; printf("rows %d\n", n);
    n = 0; for (q = m; q != m + 4 && n < 20; ++q) n++; printf("rows %d\n", n);
    int i = 0; for (q = m; i < 3; q++, i++) { } printf("comma %d\n", (*q)[0]);
    char names[3][4] = { "ab", "cd", "ef" }; char (*s)[4] = names; s++; printf("text %s\n", *s);
    q = m; (*q++)[0] = 90; printf("stored %d %d\n", m[0][0], (*q)[0]);
}

static void wholes(void)
{
    int a[3] = { 1, 2, 3 }, m[4][3];
    int (*q)[3] = &a;
    int (*p)[4][3] = &m;
    p++; q++;
    printf("%d %d\n", (int)((char *)p - (char *)m) == (int)sizeof m, (int)((char *)q - (char *)a) == (int)sizeof a);
    int c[3][2][3];
    int (*d)[2][3] = c;
    printf("stride %d %d\n", (int)((char *)(d + 1) - (char *)d) / (int)sizeof(int), (int)((d + 2) - c));
}

static void rows_of_two(void)
{
    int a[3][2] = { { 1, 2 }, { 3, 4 }, { 5, 6 } };
    printf("%d %d\n", sum(a, 3), sum2(a, 3));
    int m[3][2] = { { 1, 2 }, { 3, 4 }, { 5, 6 } };
    int *p = *(m + 1);
    int (*r)[2] = m + 2;
    printf("%d %d %d %d\n", p[0], **(m + 1), (*r)[1], *(*(m + 1) + 1));
}

static void between(void)
{
    int m[4][3];
    int (*a)[3] = &m[1], (*b)[3] = &m[3];
    printf("%d %d %d\n", (int)(b - a), a < b, (int)((char *)b - (char *)a) / (int)sizeof(int));
}

static void through_a_global(void)
{
    static int m[6][3] = { { 0 }, { 1 }, { 2 }, { 3 }, { 4 }, { 5 } };
    int (**pp)[3] = &gp;
    gp = m;
    g2 = gp++;
    printf("global %d %d\n", (*g2)[0], (*gp)[0]);
    ++gp;
    gp += 2;
    (*pp)--;
    printf("global %d\n", (*gp)[0]);
    static int cells[3] = { 7, 8, 9 };
    int **q = &ip;
    ip = cells;
    ip++;
    printf("plain %d %d\n", *ip, **q);
}

int main(void)
{
    steps();
    wholes();
    rows_of_two();
    between();
    through_a_global();
    return 0;
}
