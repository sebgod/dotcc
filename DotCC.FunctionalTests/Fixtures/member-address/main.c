// The address of a member reads nothing (C11 6.5.3.2p3): it is the pointer plus the member's offset, also for a pointer to no object.
// GH #682: `offsetof` and `container_of` written by hand ended in a NullReferenceException on the C# target.
#include <stddef.h>
#include <stdio.h>

struct inner { char c; int n[4]; double d; };
struct s {
    int a;
    int arr[3];
    long long b;
    struct inner in;
    struct inner pair[2];
    struct { short x; union { char u; long long v; }; };
    struct s *next;
};
union u { int a; char b[8]; struct inner in; };

#define OFFSET_OF(T, m) ((size_t)&((T *)0)->m)
#define CONTAINER_OF(p, T, m) ((T *)((char *)(p) - OFFSET_OF(T, m)))

// It is a constant, as offsetof is.
enum { AT_B = OFFSET_OF(struct s, b), AT_D = OFFSET_OF(struct s, in.d) };
static char sized[OFFSET_OF(struct s, in.d)];
_Static_assert(OFFSET_OF(struct s, v) == offsetof(struct s, v), "through an anonymous member");
static size_t at_next = OFFSET_OF(struct s, next);
static int *first_in_null = &((struct s *)0)->a;

struct node { struct node *next, *prev; };
struct item { int value; struct node link; };

static void add(struct node *head, struct node *n) {
    n->prev = head->prev;
    n->next = head;
    head->prev->next = n;
    head->prev = n;
}

int main(void) {
    printf("%d %d %d %d\n", (int)AT_B, (int)AT_D, (int)sizeof sized, (int)at_next);
    printf("%d %d %d\n", (int)OFFSET_OF(struct s, a), (int)OFFSET_OF(struct s, arr[2]), (int)OFFSET_OF(struct s, pair[1].n[2]));
    printf("%d %d %d\n", (int)OFFSET_OF(union u, a), (int)OFFSET_OF(union u, b[3]), (int)OFFSET_OF(union u, in.d));
    printf("%d %d\n", (int)((char *)&((struct s *)0)->b - (char *)0), first_in_null == 0);
    printf("%d %d\n", (int)((size_t)&((struct s *)16)->b - 16), (int)((size_t)&((struct s *)0)[2].b - 2 * sizeof(struct s)));
    printf("%d %d\n", (int)sizeof(((struct s *)0)->arr), (int)(sizeof(((struct s *)0)->pair) / sizeof(((struct s *)0)->pair[0])));

    struct node head = { &head, &head };
    struct item items[3] = { { 1, { 0, 0 } }, { 2, { 0, 0 } }, { 3, { 0, 0 } } };
    for (int i = 0; i < 3; i++) { add(&head, &items[i].link); }
    // The last turn compares the address in an item that is not there.
    for (struct item *p = CONTAINER_OF(head.next, struct item, link); &p->link != &head; p = CONTAINER_OF(p->link.next, struct item, link)) {
        printf("%d ", p->value);
    }
    printf("\n");

    struct s v = { 4, { 5, 6, 7 }, 8 };
    // What is written through the address is in the member.
    struct s *p = &v;
    long long *b = &p->b;
    double *pd = &p->pair[1].d;
    int *pn = p->pair[1].n;
    *b += 1;
    *pd = 2.5;
    pn[3] = 9;
    *&p->in.n[1] = 10;
    *&(*p).v = 11;
    p->next = p;
    *&p->next->next->a = 12;
    printf("%lld %g %d %d %lld %d\n", v.b, v.pair[1].d, v.pair[1].n[3], v.in.n[1], v.v, v.a);
    return 0;
}
