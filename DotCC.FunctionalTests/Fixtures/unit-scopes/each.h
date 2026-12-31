/* What a unit gets from this header is its own where it is `static`, and the
   program's where it is `extern`, whatever the words are. */
extern int total;
extern char *label;
extern int table[];

struct link { struct link *next; int value; };

/* State: each unit has one of these. */
static int count;
static int next_count(void) { return ++count; }
static int calls(void) { static int n; return ++n; }

/* The same words, but a unit's own enumerator, type and function in them. */
static int scaled(int x) { return x * SCALE; }
static int narrowed(int x) { return (narrow)x; }
static int own(void) { return id() * 2; }

/* Nothing in these is a unit's own. */
static const int weights[] = { 1, 10, 100 };
static inline int weigh(int i) { return weights[i]; }
static inline int factorial(int n) { return n < 2 ? 1 : n * factorial(n - 1); }

/* Declared before it is defined. */
static int odd(int n);
static int even(int n) { return n == 0 ? 1 : odd(n - 1); }
static int odd(int n) { return n == 0 ? 0 : even(n - 1); }
