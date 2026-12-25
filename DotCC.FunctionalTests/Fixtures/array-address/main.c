/* The address of an array is the array, whichever array it is (GH #468): a local,
   a static local, a file-scope one, a row and a struct member. */
#include <stdio.h>
#include <string.h>

static int g[3] = { 1, 2, 3 };
static int first(int (*p)[3]) { return (*p)[0]; }

struct s { int a[3]; };

static void locals(void)
{
    int src[3] = { 1, 2, 3 }, dst[3] = { 0 };
    memcpy(&dst, &src, sizeof dst);
    printf("%d %d %d\n", dst[0], dst[1], dst[2]);

    char buf[8] = "abcdefg";
    memset(&buf, 0, sizeof buf);
    printf("%d %d\n", buf[0], buf[7]);

    int a[3] = { 1, 2, 3 };
    int (*q)[3] = &a;
    (*q)[1] = 5;
    printf("%d %d\n", a[1], (int)(sizeof *q / sizeof (*q)[0]));
    printf("%d %d\n", (&a)[0][1], (*&(a))[2]);
}

static void statics(void)
{
    static int count[3] = { 7, 8, 9 };
    int (*p)[3] = &count;
    (*p)[0]++;
    printf("%d %d\n", count[0], first(&count));
}

static void file_scope(void)
{
    int h[3];
    memcpy(&h, &g, sizeof g);
    printf("%d %d\n", first(&g), h[2]);
}

static void members(void)
{
    struct s x = { { 1, 2, 3 } };
    int h[3];
    memcpy(h, &x.a, sizeof h);
    int (*p)[3] = &(x.a);
    printf("%d %d\n", h[2], (*p)[1]);
}

static void rows(void)
{
    int m[3][2] = { { 1, 2 }, { 3, 4 }, { 5, 6 } };
    int (*r)[2] = &(m[1]);
    int (*w)[3][2] = &m;
    printf("%d %d\n", (*r)[1], (*w)[2][0]);
}

static void literals(void)
{
    int (*p)[3] = &(int[]){ 4, 5, 6 };
    char (*s)[4] = &"abc";
    printf("%d %d %s\n", (*p)[0], (*p)[2], *s);
}

int main(void)
{
    locals();
    statics();
    file_scope();
    members();
    rows();
    literals();
    return 0;
}
