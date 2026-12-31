enum color { RED, GREEN, BLUE };
struct triple { int a[3]; };
union both { int a[2]; char c[8]; };
typedef enum { OFF, ON } state;

int shade(void);
int triple(void);
extern int both;
