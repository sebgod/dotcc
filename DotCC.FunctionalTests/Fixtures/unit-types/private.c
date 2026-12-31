/* Types of its own under the names that other files use, and `struct pair` in other words. */
typedef double real;
struct queue { struct queue *up; char kind; real rate[2]; };
struct node { real weight; struct node *left, *right; };
enum state { IDLE, BUSY = 70 };
typedef struct { short key; struct node *at; } entry;
struct hook { char barb; };

struct pair { signed int a; real b; };
struct pair pair_add(struct pair x, struct pair y);
extern struct pair best;
extern struct pair pairs[];

int private_report(int *out)
{
    struct queue top = { 0, 'a', { 0.5, 1.5 } }, q = { &top, 'b', { 2.5, 3.5 } };
    struct node leaf = { 2.25, 0, 0 }, root = { 1.5, &leaf, 0 };
    entry e = { 6, &root };
    struct hook h = { 7 };
    enum state s = BUSY;
    struct pair p = pair_add(best, pairs[1]);
    struct pair *b = &best;
    out[0] = (int)(q.up->rate[1] * 10) + q.kind;
    out[1] = (int)(e.at->left->weight * 4) + e.key;
    out[2] = s + h.barb;
    out[3] = p.a;
    out[4] = (int)(p.b * 2);
    b->a += 1;
    best.b = p.b;
    out[5] = pair_add(*b, p).a;
    return 6;
}
