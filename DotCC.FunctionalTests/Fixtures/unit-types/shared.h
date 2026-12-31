/* What main.c and queue.c share. */
struct pair { int a; double b; };
struct queue;                       /* only queue.c knows what is in one */
typedef int (*visit)(struct queue *, int);
typedef struct { struct queue *q; struct pair p; } *cursor;
struct hook { visit run; struct queue *on; };

struct queue *queue_new(int first);
int queue_sum(const struct queue *q);
int queue_each(struct queue *q, visit v);
int queue_run(struct hook h);
struct queue *cursor_next(cursor c);
extern struct queue *current;
extern struct queue *queues[2];

struct pair pair_add(struct pair x, struct pair y);
extern struct pair best;
extern struct pair pairs[];
