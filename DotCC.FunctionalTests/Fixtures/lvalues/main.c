/* What can be stored to and has an address (C11 6.3.2.1, 6.5.3.2): an object, however the program
   names it. A compound literal is one, though nothing else names it, and `&*fp` is `fp` for a
   pointer to a function too (GH #666). */
#include <stdio.h>

struct point { int x, y; };
struct line { struct point from, to; int marks[3]; union { int i; char c[4]; } tag; };
typedef int (*op)(int);

static int twice(int n) { return n * 2; }
static int negate(int n) { return -n; }
static op chosen = twice;
static op table[2] = { twice, negate };

static struct line make(int n)
{
    struct line l = { { n, n + 1 }, { n + 2, n + 3 }, { n * 10, n * 20, n * 30 }, { n } };
    return l;
}

/* A literal's object is there once for each time that control comes to it. */
static void literals(void)
{
    struct point o = { 1, 2 };
    int i, sum = 0;
    int whole = ((struct point){ 3, 4 } = o).y;
    int member = ((struct point){ 3, 4 }.x = 9);
    int step = (struct point){ 3, 4 }.y++;
    int nested = ((struct line){ { 1, 2 }, { 3, 4 } }.to.y += 5);
    int number = ++(int){ 6 };
    int shorter = ((unsigned char){ 250 } += 10);
    double half = ((double){ 5 } /= 2);
    const char *text = ((const char *){ "first" } = "second");
    printf("%d %d %d %d %d %d %.1f %s\n", whole, member, step, nested, number, shorter, half, text);
    for (i = 0; i < 4; i++)
    {
        sum += ((struct point){ i, 1 }.x += 10);
        sum += (int){ i }++;
        if (((int){ i } -= 2) > 0) { sum += 100; }
    }
    for (i = 0; ((int){ i } += 1) < 5; i++) { sum += 1000; }
    printf("%d\n", sum);
    int *kept = &(int){ 7 };
    *kept += 1;
    int *cells = (int[]){ 1, 2, 3 };
    cells[1] *= 10;
    printf("%d %d %d\n", *kept, cells[1], (int[]){ 4, 5, 6 }[2] = 8);
}

static void functions(void)
{
    op local = negate, copy = &*local;
    op *place = &chosen;
    int a = copy(3), b = (&*chosen)(3), c = (**place)(4), d = (&*table[1])(5), e = (&*twice)(6);
    printf("%d %d %d %d %d", a, b, c, d, e);
    *place = **table;
    table[0] = *local;
    *(table + 1) = &*chosen;
    a = chosen(1); b = table[0](1); c = table[1](1);
    printf(" %d %d %d %d\n", a, b, c, place == &chosen);
}

/* The value of a comma operator, an assignment or a call is no object, but its parts can be read. */
static void values(void)
{
    struct line l = make(1), other = make(5), *p = &l;
    int n = 0;
    int a = (n++, l).marks[1], b = (n++, make(2)).marks[2], c = (l = other).to.x, d = make(3).from.y, e = (n++, p)->marks[0];
    printf("%d %d %d %d %d %d", a, b, c, d, e, n);
    (n++, p)->to.y = 70;
    (n++, p)->marks[n - 4] += 1;
    *(n++, &l.from.x) = 9;
    printf(" %d %d %d %d\n", l.to.y, l.marks[1], l.from.x, n);
}

static void places(void)
{
    int x = 1, y = 2, row[3] = { 5, 6, 7 }, grid[2][3] = { { 1, 2, 3 }, { 4, 5, 6 } };
    int *p = row, (*rows)[3] = grid;
    struct line a = make(1), b = make(2), *q = &b;
    int *raw = &x;
    ((x)) = 3;
    *(y == 2 ? &x : &y) += 4;
    *&y = 8;
    (&y)[0]++;
    1[row] = 60;
    *p++ += 1;
    ++*p++;
    (*rows)[2] = 30;
    rows++;
    (*rows)[0]--;
    printf("%d %d %d %d %d %d %d %d\n", x, y, row[0], row[1], (int)(p - row), grid[0][2], grid[1][0], &*raw == &x);
    a.to = b.from;               /* a struct is assigned, with the arrays in it */
    (*q) = a;
    q->tag.i = 0x41424344;
    q->marks[1]++;
    (q->tag.c)[0] = 'z';
    printf("%d %d %d %d %d", b.to.x, b.marks[0], b.marks[1], a.marks[1], b.tag.c[0]);
    _Generic(x, int: x, default: y) = 11;
    _Generic(x, double: x, default: y)++;
    printf(" %d %d\n", x, y);
}

int main(void)
{
    literals();
    functions();
    values();
    places();
    return 0;
}
