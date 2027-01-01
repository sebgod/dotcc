enum color { RED, GREEN, BLUE };
struct pair { int a; double d; };

int weighted(int a, double x, int b) { return a + (int)(x * 4) + b; }
double product(double a, double b) { return a * b; }
long long mixed(long long l, int b, int u) { return (l >> 38) + b + u; }
int nothing() { return 9; }
enum color shifted(enum color c, int back) { return back ? c - 1 : c; }
struct pair scaled(struct pair p, int n) { p.a += n; p.d *= 2; return p; }
int first(struct pair p) { return p.a * 10; }
