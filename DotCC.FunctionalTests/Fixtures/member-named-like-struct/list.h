#include <stddef.h>

struct list { int value; struct list *list; };
struct buffer { char kind; char buffer[8]; };
struct point { int point; };
struct shape { struct point point, shape[2]; };
union word { int word; unsigned char bytes[4]; };
struct flags { unsigned low : 3; unsigned flags : 5; int rest; };
typedef struct { int size; } size;
struct op { const char *name; int (*op)(int); };

struct list *second(void);
extern struct shape corners;
