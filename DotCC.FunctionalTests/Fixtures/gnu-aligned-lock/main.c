// A lock beside a cache-line aligned member: no member may share the mutex's bytes.
#include <stdio.h>
#include <threads.h>

struct Aligned { char c; int v __attribute__((aligned(64))); mtx_t m; int x; int y; };
struct Plain { mtx_t m; int x; };

static int lock_once(mtx_t *m)
{
    if (mtx_lock(m) != thrd_success) return 0;
    mtx_unlock(m);
    return 1;
}

int main(void)
{
    struct Aligned a;
    struct Plain p;
    if (mtx_init(&a.m, mtx_plain) != thrd_success || mtx_init(&p.m, mtx_plain) != thrd_success) return 1;
    a.c = 1; a.v = 2; a.x = -1; a.y = -2;
    p.x = -1;
    printf("aligned %d: %d %d %d %d\n", lock_once(&a.m), a.c, a.v, a.x, a.y);
    printf("plain %d: %d\n", lock_once(&p.m), p.x);
    mtx_destroy(&a.m);
    mtx_destroy(&p.m);
    return 0;
}
