/* Not one header here, so all of these names are free. */

static char heap[64];
static int allocations, frees;

/* Each call counts, also for a buffer that never leaves its function. */
static void *malloc(unsigned long size) { allocations += (int)size; return heap; }
static void free(void *p) { if (p == heap) { frees++; } }

int counted(void)
{
    char *p = malloc(8);
    p[0] = 1;
    p[1] = 2;
    int sum = p[0] + p[1];
    free(p);
    return sum + 10 * frees + 100 * allocations;
}

/* A few with other parameters than the library's. */
static int sprintf(int a, int b) { return a * b; }
static int scanf(int a) { return a + 1; }
static int atomic_load(int *p) { return *p + 2; }
static int atomic_fetch_add(int a, int b, int c) { return a + b + c; }
static int va_start(int a) { return -a; }
static int setjmp(int a) { return a + 3; }
static void exit(int code) { frees += code; }
static void abort(void) { frees += 1000; }

int formatted(void)
{
    int x = 5;
    exit(20);
    abort();
    return sprintf(3, 4) + scanf(1) + atomic_load(&x) + atomic_fetch_add(1, 2, 3) + va_start(1) + setjmp(1) + frees;
}

int shadowed(int (*printf)(int), int (*puts)(int))
{
    static int (*sscanf)(int);
    int strlen = 5;
    sscanf = puts;
    return printf(10) + puts(1) + sscanf(strlen);
}
