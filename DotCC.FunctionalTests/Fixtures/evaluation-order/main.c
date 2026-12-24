/* What stands before a sequence point is evaluated before what stands after it (C11 5.1.2.3p3), also where dotcc puts an
   operand ahead of the statement it is in: in the variables of one declaration, in a comma inside a comma, and in an arm of
   a conditional whose value nobody reads, which runs only when it is chosen. */
#include <stdio.h>
struct s { int i; };
static int n;
static int say(int v) { printf("%d ", v); return v; }
static int bump(void) { return ++n; }
static int get(struct s *p) { return p->i; }
static void take(struct s *p) { printf("<%d> ", p->i); }
static void put(int v) { printf("(%d) ", v); }

static void declarations(void) {
    int a = say(1), b = (say(2), say(3)), c = get(&(struct s){ say(4) }), *e = (int[]){ say(5), 0 }, g = say(6);
    printf("| %d %d %d %d %d\n", a, b, c, e[0], g);
    int x = bump(), y = get(&(struct s){ bump() }), z = bump();
    printf("%d %d %d\n", x, y, z);
}

static void commas(void) {
    struct s *p; int x;
    x = ((say(1), p = &(struct s){ say(2) }), say(3));
    printf("| %d %d\n", p->i, x);
    x = ((say(4), (void)say(5)), (say(6), p = &(struct s){ say(7) }), say(8));
    printf("| %d %d\n", p->i, x);
}

static void arms(int c) {
    int x;
    x = (c ? take(&(struct s){ bump() }) : put(9), 5);
    x += (c ? (bump(), put(n)) : (put(2), put(bump())), 6);
    x += (c ? (c ? put((bump(), n)) : put((bump(), 50))) : put((n += 10, 4)), 7);
    printf("%d %d\n", x, n);
}

int main(void) { declarations(); commas(); arms(1); arms(0); return 0; }
