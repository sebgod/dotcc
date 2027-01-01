/* The value of an assignment to a pointer at file scope whose address is taken
   (found with GH #674). Its slot is an integer in C#, and the value was one too:
   `q = g = p` did not compile, and `while ((g = next()))` never ended. */
#include <stdio.h>

enum step { ONE = 1, TWO };
struct node { int value; struct node *next; };

static int numbers[] = { 1, 2, 3, 4, 0 };
static int *at;
static struct node last = { 30, 0 }, middle = { 20, &last }, first = { 10, &middle };
static struct node *head;
static int one(void) { return 1; }
static int two(void) { return 2; }
static int (*routine)(void) = one;

/* Each of them has its address taken. */
static void forward(int **p, int n) { *p += n; }
static void drop(struct node **p) { *p = (*p)->next; }
static void change(int (**p)(void)) { *p = *p == one ? two : one; }

static int load(const int *p) { return *p; }
static int *set(int *to) { return at = to; }
static int *next(void) { static int n; return n < 3 ? &numbers[n++] : 0; }

int main(void) {
    int *p, sum = 0;
    enum step k = TWO;

    p = at = numbers;
    forward(&at, 1);
    printf("%d %d\n", *p, *at);
    printf("%d ", load(at = numbers + 2)); printf("%d ", load(at += 1)); printf("%d ", load(--at)); printf("%d\n", load(at++));
    printf("%d ", *(at = numbers)); printf("%d ", (at = numbers)[1]); printf("%d\n", *set(numbers + 3));

    while ((at = next())) sum += *at;
    if (!(at = 0)) sum += 100;
    if ((at = numbers) != 0 && *at == 1) sum += 1000;
    for (at = numbers; *(at += 1); ) sum += 10000;
    printf("%d\n", sum);
    p = sum ? (at = numbers + 1) : (at = 0);
    p = (sum++, at = p + 1);
    printf("%d %d\n", *p, at == p);

    printf("%d ", (head = &first)->value);
    drop(&head);
    printf("%d ", head->value); printf("%d\n", (head = head->next)->value);

    printf("%d ", (routine = two)());
    change(&routine);
    int (*f)(void) = routine = one;
    change(&routine);
    printf("%d %d\n", f(), routine());

    /* C counts steps with an enum like with any integer. */
    at = numbers; at += k; at -= ONE; p = at; p += k; p -= ONE; *&p += ONE;
    printf("%d %d %d\n", *at, *p, *(at + k));
    return 0;
}
