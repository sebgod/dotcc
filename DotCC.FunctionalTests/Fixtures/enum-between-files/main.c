// An enum goes with the integer that carries it (C11 6.7.2.2p4), so one file can declare with an enum what another defines with an
// integer, and the reverse: what a function takes and returns, an object, and what a pointer leads to (GH #686). C# has two types there.
#include <stdio.h>

enum color { RED, GREEN, BLUE };
struct paint { enum color color; int coats; };
typedef int (*visitor)(enum color, enum color *);
typedef enum color (*maker)(unsigned);
struct table { visitor visit; maker make; };

int ten_times(enum color c);
enum color next(int c);
void step_all(enum color *p, int n);
unsigned *address(void);

struct paint paint(enum color c);
int coats(struct paint *p, unsigned extra);
unsigned color_of(struct paint p);
struct paint *find(unsigned c);

extern enum color one;
extern unsigned two, list[3];
extern enum color *at;
extern unsigned *const fixed;
extern enum color grid[2][2];

int visit(visitor f, enum color c);
extern maker made;
extern struct table table;

static int mine(enum color c, enum color *out) { *out = BLUE; return c + 1; }

int main(void) {
    int i = 2;
    enum color v[2] = { RED, GREEN };
    int (*p)(enum color) = ten_times;
    enum color (*q)(int) = next;
    void (*r)(enum color *, int) = step_all;
    step_all(v, 2);
    r(v, 1);
    printf("%d %d %d %d %d %d\n", ten_times(i), next(RED), p(GREEN), q(1), v[0], v[1]);

    struct paint x = paint(BLUE);
    enum color c = GREEN;
    printf("%d %d %d %u\n", x.color, x.coats, coats(&x, c), color_of(x));
    printf("%d %d\n", find(c)->coats, coats(find(2), RED));

    enum color was = one;
    unsigned k = two;
    one = BLUE;
    two++;
    list[1] = one;
    *at = GREEN;
    grid[1][0] = RED;
    unsigned *to_two = &two;
    enum color *to_one = &one, *row = list;
    *to_two += 1;
    *to_one = *to_one - 1;
    printf("%d %u %d %u %u %d\n", was, k, one, two, list[1], row[2]);
    printf("%d %u %u %d %d\n", *at, *fixed, *address(), grid[0][1], grid[1][0]);

    enum color out;
    printf("%d %d\n", visit(mine, GREEN), made(1));
    i = table.visit(BLUE, &out);
    printf("%d %d %d\n", i, out, table.make(0));
    return 0;
}
