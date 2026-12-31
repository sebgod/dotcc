/* Threads that push to and take from one list without a lock: an atomic pointer to its head, and
   compare-and-swap loops on it (C11 7.17.7.4). Each number goes through the list once (GH #667). */
#include <stdio.h>
#include <stdatomic.h>
#include <threads.h>

enum { THREADS = 4, EACH = 2000 };
enum phase { FILLING, DRAINING, DONE };
struct node { int value; struct node *next; };

static struct node nodes[THREADS][EACH];
static struct node *_Atomic head;
static struct node *_Atomic next_free = nodes[0];
static _Atomic enum phase phase = FILLING;
static atomic_int filled;
static atomic_long sum;

static void push(struct node *n)
{
    n->next = head;
    while (!atomic_compare_exchange_weak(&head, &n->next, n)) { }
}

static int fill(void *arg)
{
    int i;
    (void)arg;
    for (i = 0; i < EACH; i++)
    {
        struct node *n = next_free++;            /* no two threads get the same one */
        n->value = (int)(n - nodes[0]) + 1;
        push(n);
    }
    if (++filled == THREADS) { phase++; }
    return 0;
}

/* Nothing is pushed any more, so a node that was taken does not come back. */
static int drain(void *arg)
{
    struct node *n;
    (void)arg;
    while (phase != DRAINING) { thrd_yield(); }
    while ((n = head))
    {
        if (atomic_compare_exchange_strong(&head, &n, n->next)) { sum += n->value; }
    }
    return 0;
}

int main(void)
{
    thrd_t threads[2 * THREADS];
    int i;
    for (i = 0; i < 2 * THREADS; i++) { thrd_create(&threads[i], i < THREADS ? drain : fill, 0); }
    for (i = 0; i < 2 * THREADS; i++) { thrd_join(threads[i], 0); }
    phase = DONE;
    printf("%d nodes, sum %ld, list %s, phase %d\n", (int)(next_free - nodes[0]), sum, head ? "not empty" : "empty", phase);
    return 0;
}
