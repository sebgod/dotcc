/* What the two files share. `limit` and `steps` are each file's own (C11 6.2.2p3), and only main.c says their values. */
extern int primes[];
extern long grid[][3];
static const int limit;
static const int steps[2];
int (*row(int n))[];
long total(void);
int tables_limit(void);
int tables_steps(void);
