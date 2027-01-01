/* C90 takes the call of a function that nothing declares for its declaration, `extern int f();` (C90 3.3.2.2), which says nothing of
   what it takes: the arguments arrive promoted. gcc warns, and C99 took it out. */
#include <stdio.h>

enum color { RED, GREEN, BLUE };
struct pair { int a; int b; };

int main(void)
{
    float x = 2.5;
    char c = 3;
    short s = -4;
    enum color e = BLUE;
    struct pair p;
    int cells[2];
    p.a = 5; p.b = 6;
    cells[0] = 7; cells[1] = 8;
    printf("%d %d %d\n", later(x, c), other_file(s, x, "abc"), of_color(e));
    printf("%d %d %d\n", nothing(), of_pair(p), last(cells, 2));
    {
        /* Each block has a declaration of its own. */
        int again = later(1.5, 1);
        printf("%d %d\n", again, later((float)0.25, 'a') - 'a');
    }
    return 0;
}

int later(double d, int c) { return (int)(d * 2) + c; }
int of_color(enum color e) { return e + 10; }
int of_pair(struct pair p) { return p.a * p.b; }
