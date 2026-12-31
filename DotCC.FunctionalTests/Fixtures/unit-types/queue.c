/* The only file that knows what a queue is. */
#include "shared.h"

struct node { struct queue *owner; int v; };
struct queue { int count; struct node nodes[3]; };
enum state { IDLE = 9 };

struct queue *current;
struct queue *queues[2];
struct pair best = { 7, 0.5 };
struct pair pairs[3] = { { 1, 1.5 }, { 2, 2.5 } };

static struct queue pool[4];
static int used;

struct queue *queue_new(int first)
{
    struct queue *q = &pool[used++];
    int i;
    q->count = 3;
    for (i = 0; i < q->count; i++) { q->nodes[i].owner = q; q->nodes[i].v = first + i; }
    current = q;
    return q;
}

int queue_sum(const struct queue *q)
{
    int i, sum = 0;
    for (i = 0; i < q->count; i++) { sum += q->nodes[i].owner == q ? q->nodes[i].v : 1000; }
    return sum;
}

int queue_each(struct queue *q, visit v) { return v(q, 1) + v(current, IDLE); }
int queue_run(struct hook h) { return h.run(h.on, h.on->nodes[0].v); }
struct queue *cursor_next(cursor c) { return c->q == &pool[0] ? &pool[1] : c->q; }
struct pair pair_add(struct pair x, struct pair y) { struct pair r = { x.a + y.a, x.b + y.b }; return r; }

int queue_report(int *out)
{
    out[0] = queues[1]->nodes[2].v;
    out[1] = current->count;
    out[2] = best.a;
    out[3] = (int)(best.b * 10);
    return 4;
}
