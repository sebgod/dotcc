/* Every file declares its types for itself (C11 6.2.7): those of a header are the same in
   all that include it, while each file can have a private `struct node` (GH #660). This one
   points to queues and does not know what they are. */
#include <stdio.h>
#include "shared.h"

int private_report(int *out);
int queue_report(int *out);

struct node { int a; short b; };
enum state { IDLE = 3, BUSY };
typedef struct { char name[5]; } entry;

static int twice(struct queue *q, int n) { return queue_sum(q) * 2 + n; }
static struct queue *choose(int c, struct queue *q) { return c ? current : q; }

static void show(const char *name, int n, const int *values)
{
    int i;
    printf("%s:", name);
    for (i = 0; i < n; i++) { printf(" %d", values[i]); }
    printf("\n");
}

int main(void)
{
    struct node n = { 1, 2 };
    entry e = { "abcd" };
    enum state s = BUSY;
    int values[9], count;
    printf("main: %d %d %d\n", n.a + n.b, (int)sizeof e, s);

    {   /* What another file knows goes through as it is: as an argument, a result, a value. */
        struct queue *q = queue_new(4), *r = queue_new(5);
        struct hook h = { twice, q };
        int (*sum)(const struct queue *) = queue_sum;
        const struct queue *seen = choose(0, q);
        printf("queues: %d %d %d %d\n", queue_sum(q), sum(r), queue_each(q, twice), queue_run(h));
        printf("current: %d %d %d\n", queue_sum(current), current == r, queue_sum(choose(1, q)));
        current = q;
        queues[1] = r;
        printf("stored: %d %d %d\n", queue_sum(current), queue_sum(queues[1]), queue_sum(seen));
        queue_new(1);
        printf("left: %d %d\n", queue_sum(q), queue_sum(current));
    }
    {
        struct pair x = { 1, 1.5 }, y = pair_add(x, x);
        struct { struct queue *q; struct pair p; } own;
        cursor c;
        own.q = current;
        own.p = y;
        c = (cursor)&own;
        printf("pairs: %d %.1f %d %.1f %d\n", y.a, y.b, best.a, pairs[1].b, queue_sum(cursor_next(c)) + c->p.a);
    }
    count = private_report(values);
    show("private", count, values);
    count = queue_report(values);
    show("queue", count, values);
    printf("best: %d %.1f\n", best.a, best.b);
    return 0;
}
