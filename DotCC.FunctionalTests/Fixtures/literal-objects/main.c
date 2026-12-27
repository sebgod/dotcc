/* A compound literal is an object of its own (C11 6.5.2.5), and so is a returned struct whose array member is used
   (6.2.4p8), wherever the expression stands: also in a comma statement, a loop's condition or one arm of a conditional,
   where no statement can go before it (GH #465). */
#include <stdarg.h>
#include <stdio.h>
struct s { int i; };
struct list { int v; struct list *next; };
struct arr { int a[3]; int n; };
static int n;
static int say(int v) { printf("%d ", v); return v; }
static int bump(void) { return ++n; }
static int get(struct s *p) { return p->i; }
static struct arr make(int k) { struct arr r = { { k, k + 1, k + 2 }, k }; return r; }

/* C11 6.5.2.5p16. */
static int example(void) {
    struct s *p = 0, *q;
    int j = 0;
again:
    q = p, p = &((struct s){ j++ });
    if (j < 2) goto again;
    return p == q && q->i == 1;
}

static void comma_statements(void) {
    struct s *p = 0, *q = 0; int *r; double *d; int k = 0;
    k++, p = &(struct s){ 1 };
    printf("%d ", p->i + k);
    if (k) k++, p = &(struct s){ k }; else k--, p = 0;
    if (!k) p = 0, q = 0; else k++, q = &(struct s){ k * 10 };
    while (k < 5) k++, p->i += get(&(struct s){ k });
    printf("%d %d %d ", k, p->i, q->i);
    k++, r = &(int){ 5 }, d = &(double){ 2.5 }, k += make(4).a[1];
    printf("%d %g %d\n", *r, *d, k);
}

static void in_order(void) {
    struct s *p, *q;
    say(1), p = &(struct s){ say(2) }, say(3), q = &(struct s){ say(4) + p->i }, say(5);
    printf("| %d %d\n", p->i, q->i);
}

/* Only the arm that is chosen runs. */
static void arms(int c) {
    struct s *p = c ? &(struct s){ bump() } : &(struct s){ bump() + 100 };
    int x = c && get(&(struct s){ bump() }) > 1;
    printf("%d %d %d\n", p->i, x, n);
}

static void loops(void) {
    int k = 0;
    while (get(&(struct s){ k }) < 6) k++;
    do k++; while (get(&(struct s){ k }) < 9);
    for (int i = 0; get(&(struct s){ i }) < 3; i += get(&(struct s){ 1 })) printf("%d ", i);
    struct list *l;
    for (k++, l = &(struct list){ 1, &(struct list){ 2 } }; l; l = l->next) printf("%d ", l->v);
    while (make(k).a[1] < 14) k++;
    int m = k > 100 ? make(1).a[0] : make(2).a[2];
    printf("%d %d %d\n", k, m, m && make(7).a[0] == 7);
}

static struct list *global = &(struct list){ 1, &(struct list){ 2 } };
static struct list table[2] = { { 3, &(struct list){ 4 } }, { 5 } };
static struct list *lists[] = { &(struct list){ 6 }, &(struct list){ 7 }, 0 };
static void elements(void) {
    global->v += 10;
    printf("%d %d %d %d %d ", global->v, global->next->v, table[0].next->v, lists[1]->v, lists[2] == 0);
    struct list *in[3] = { &(struct list){ 8 }, &(struct list){ 9, &(struct list){ 10 } } };
    printf("%d %d %d\n", in[0]->v, in[1]->next->v, in[2] == 0);
}

/* A scalar literal is an object behind any parentheses, and an array literal's elements may hold literals and calls
   (GH #466). */
static int first(int n, ...) { va_list ap; va_start(ap, n); int v = va_arg(ap, int); va_end(ap); return v; }
static void nested(int k) {
    int *p = &((int){ 5 }); double *d = &(((double){ 2.5 }));
    struct s **q = (struct s *[]){ &(struct s){ k }, &((struct s){ k + 1 }) };
    int *v = (int[]){ first(1, k + 2), first(2, k + 3, 0) };
    struct arr *m = (struct arr[]){ make(k), make(k + 4) };
    int **r = (int *[]){ &((int){ k + 5 }) };
    *p += 1;
    printf("%d %g %d %d %d %d %d %d %d\n", *p, *d, q[0]->i, q[1]->i, v[0], v[1], m[0].a[2], m[1].n, *r[0]);
}

/* An object reached again keeps its old value until the new one has been evaluated (GH #472). Every member is given
   and reads only its own old value, so the order C leaves open (6.7.9p23) does not show. */
struct pair { int x, y; };
static void self_reading(void) {
    struct s *p = 0; struct pair *q = 0; int *v = 0; int k = 0;
again:
    p = &(struct s){ p ? p->i + 1 : 1 };
    q = &(struct pair){ q ? q->x + 1 : 1, q ? q->y + 2 : 2 };
    v = (int[]){ v ? v[0] + 1 : 1, v ? v[1] + 10 : 10 };
    if (++k < 3) goto again;
    printf("%d %d %d %d %d ", p->i, q->x, q->y, v[0], v[1]);

    struct s *d = 0; struct pair *e = 0; int j = 0;
declared:;
    struct s one = { d ? d->i + 1 : 5 };
    struct pair two[2] = { { e ? e[0].x + 1 : 1, 2 }, { 3, e ? e[1].y + 1 : 4 } };
    d = &one, e = two;
    if (++j < 3) goto declared;
    printf("%d %d %d\n", d->i, e[0].x, e[1].y);
}

int main(void) { printf("%d\n", example()); comma_statements(); in_order(); arms(1); arms(0); loops(); elements(); nested(1); self_reading(); return 0; }
