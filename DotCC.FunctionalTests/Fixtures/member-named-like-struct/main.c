/* A member may have the name of its own struct, union or typedef: the members of
   each struct are a name space of their own (C11 6.2.3). C# has CS0542 for it
   (GH #652). */
#include <stdio.h>
#include "list.h"

/* Names that C# has a meaning for, too. */
struct new { int new; };
struct record { int record[3]; };
struct System { int System; };

static int twice(int x) { return 2 * x; }
static struct op ops[] = { { "twice", twice }, { .op = twice, .name = "again" } };

static struct buffer make(void) { return (struct buffer){ 'm', "made" }; }

int main(void)
{
    struct list first = { 1, second() };
    first.list->list = &first;
    printf("%d %d\n", first.list->value, first.list->list->list->value);

    struct buffer b = { 'b', "text" };
    b.buffer[0]++;
    printf("%s %s %c\n", b.buffer, make().buffer, *(b.buffer + 1));

    struct shape s = { { 3 }, { { 4 }, { 5 } } };
    struct point *p = &s.shape[1];
    p->point += s.point.point;
    s.point = s.shape[1];
    printf("%d %d %d\n", s.point.point, s.shape[1].point, corners.shape[1].point);

    union word w = { .word = 0x01020304 };
    printf("%d %d\n", w.bytes[0] + w.bytes[3], w.word == 0x01020304);

    struct flags f = { 1, 30, -1 };
    f.flags++;
    f.flags += 2;                               /* 33 in five bits */
    printf("%d %d %d\n", f.low, f.flags, f.rest);

    size z = { 7 }, *size = &z;
    int *q = &size->size;
    *q *= 6;
    printf("%d %d %s\n", z.size, ops[0].op(4) + ops[1].op(5), ops[1].name);

    printf("%d %d %d\n", (int)offsetof(struct list, list), (int)offsetof(struct shape, shape), (int)offsetof(struct shape, point.point));

    struct new n = { 1 };
    struct record r = { { 2, 3, 4 } };
    struct System t = { 5 };
    printf("%d %d %d\n", n.new, r.record[2], t.System);
    return 0;
}
