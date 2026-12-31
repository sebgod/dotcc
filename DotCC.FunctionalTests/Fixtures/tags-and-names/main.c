/* A tag has a name space of its own (C11 6.2.3), so a variable, a parameter, a
   function or a member may have its name, wherever the type's enumerators and
   initializers are used beside it (GH #653). */
#include <stdio.h>
#include "tags.h"

static int parameter(int color) { return color * 10 + GREEN; }
static int of_the_type(enum color color) { return color == BLUE ? BLUE : RED; }
static int called(int (*color)(int)) { return color(BLUE) + GREEN; }
static int typedef_name(int state) { return state * 10 + ON; }

static int switched(int color)
{
    switch (color) {
    case RED: return 100;
    case GREEN: return 200;
    default: return BLUE;
    }
}

static struct color_box { enum color color; struct triple triple; } box = { BLUE, { { 4, 5, 6 } } };

/* C# has a type called record only since version 9. */
enum record { FIRST = 1, LAST };
static int contextual(int record) { return record * 10 + LAST; }

int main(void)
{
    enum color mix = GREEN;
    printf("%d %d %d %d\n", parameter(4), of_the_type(BLUE), called(typedef_name), typedef_name(3));
    printf("%d %d %d\n", switched(RED), switched(GREEN), switched(7));
    printf("%d %d %d\n", box.color, box.triple.a[BLUE], contextual(5));
    {
        int color = 7, triple = 1;
        struct triple t = { { 10, 20, 30 } };
        printf("%d %d\n", color + mix + GREEN, t.a[triple] + (struct triple){ { 1, 2, 3 } }.a[triple]);
    }
    {
        struct triple *triple = &(struct triple){ { 7, 8, 9 } };
        enum color *color = &mix;
        *color = BLUE;
        printf("%d %d\n", triple->a[*color], mix == BLUE);
    }
    {
        static int color = 3;
        static union both both = { { 11, 12 } };
        color += GREEN;
        printf("%d %d\n", color, both.a[GREEN]);
    }
    union both b = { { 21, 22 } };
    printf("%d %d %d %d\n", shade(), triple(), both, b.a[GREEN]);
    return 0;
}
