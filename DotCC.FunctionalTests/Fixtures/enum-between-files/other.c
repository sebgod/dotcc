// The other file, which has an integer for each enum of main.c and an enum for each integer.
enum color { RED, GREEN, BLUE };
struct paint { enum color color; int coats; };
struct table { int (*visit)(enum color, enum color *); enum color (*make)(unsigned); };

int ten_times(unsigned c) { return (int)c * 10; }
unsigned next(int c) { return c + 1; }
void step_all(unsigned *p, int n) { for (int i = 0; i < n; i++) { p[i]++; } }

struct paint paint(unsigned c) { struct paint p = { c, 5 }; return p; }
int coats(struct paint *p, enum color extra) { return p->coats * 10 + extra; }
enum color color_of(struct paint p) { return p.color; }
struct paint *find(enum color c) {
    static struct paint all[3] = { { RED, 1 }, { GREEN, 2 }, { BLUE, 3 } };
    return &all[c];
}

static unsigned store = 7;
unsigned one = 1;
enum color two = GREEN, list[3] = { RED, GREEN, BLUE };
unsigned *at = &store;
enum color *const fixed = &list[2];
unsigned grid[2][2] = { { 1, 2 }, { 3, 4 } };
enum color *address(void) { return &two; }

int visit(int (*f)(unsigned, unsigned *), unsigned c) { unsigned out; int r = f(c, &out); return r * 10 + out; }
static unsigned after(enum color c) { return c + 1; }
unsigned (*made)(enum color) = after;
static int five_times(enum color c, enum color *out) { *out = GREEN; return c * 5; }
static enum color chosen(unsigned x) { return x ? RED : BLUE; }
struct table table = { five_times, chosen };
