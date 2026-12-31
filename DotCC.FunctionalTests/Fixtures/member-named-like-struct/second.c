#include "list.h"

static struct list nodes[2] = { { 20, &nodes[1] }, { 30, 0 } };

struct shape corners = { { 1 }, { { 2 }, { 9 } } };

struct list *second(void) { return nodes[0].list; }
