#ifndef _STDIO_H
#define _STDIO_H

/* dotcc's <stdio.h> — declares the standard I/O surface so the parser
   knows the signatures. The actual implementations live in
   DotCC.Libc.Libc (printf, fprintf, fopen, fread, puts, putchar, …),
   and are inlined into every emitted program by Compiler.BuildShell
   until DotCC.Libc ships as a NuGet package.

   FILE model: dotcc keeps `FILE` an opaque struct (Libc.FILE) and lets
   `FILE*` stay a genuine pointer — so NULL, ==, and `if (fp)` all work
   through the normal pointer machinery, no special-casing. The `FILE`
   name is pre-registered (Compiler.PredefinedTypeNames) so it needs no
   typedef here. stdin/stdout/stderr are FILE* and resolve through
   `using static DotCC.Libc.Libc;`; their text routes through Console.In/Out/Error
   (so redirection is honored), while fopen'd streams wrap a real file. */

#ifndef NULL
#define NULL ((void *)0)
#endif

/* size_t (C11 7.21.1), the same typedef as <stddef.h>'s (C11 6.7p3 allows the repeat). */
typedef unsigned long size_t;

/* off_t — POSIX (<sys/types.h>), but glibc's <stdio.h> exposes it and
   portable code (chibi-scheme's gc_heap.h) relies on that. LP64: long. */
#ifndef _OFF_T_DEFINED
#define _OFF_T_DEFINED
typedef long off_t;
#endif

#define EOF (-1)

/* fseek origins. */
#define SEEK_SET 0
#define SEEK_CUR 1
#define SEEK_END 2

/* Implementation-defined limits (C99 7.21.1). The exact values are
   impl-defined — portable code must treat them as opaque constants —
   so dotcc just picks reasonable ones that satisfy the standard's
   minima (BUFSIZ >= 256, FOPEN_MAX >= 8, TMP_MAX >= 25). BUFSIZ is the
   default stream buffer size; code like Lua's `char buff[BUFSIZ]` only
   needs it to fold to a constant array bound. */
#define BUFSIZ 8192
#define FILENAME_MAX 4096
#define FOPEN_MAX 16
#define TMP_MAX 238328
/* Large enough to hold an OS temp-directory path + a random component (dotcc's
   tmpnam returns a full path); keep in sync with LTmpnam in FileLib.cs. */
#define L_tmpnam 260

/* setvbuf buffering modes (C99 7.21.5.6). */
#define _IOFBF 0
#define _IOLBF 1
#define _IONBF 2

/* The standard streams, declared on every target so a use binds to a declared symbol. On the
   wat target (__wasm__) they are the objects its libc defines; the C# build prints the bare
   name, which `using static DotCC.Libc.Libc;` binds to Libc's properties. */
extern FILE *const stdin;
extern FILE *const stdout;
extern FILE *const stderr;

/* Formatted output (to stdout / a buffer). */
int printf(const char* fmt, ...);
int fprintf(FILE* stream, const char* fmt, ...);
int sprintf(char* dst, const char* fmt, ...);
int snprintf(char* dst, size_t n, const char* fmt, ...);

/* The same with the arguments in a va_list (C99 7.21.6.8-13). __builtin_va_list is
   the predefined type name <stdarg.h>'s va_list aliases, so these need no include. */
int vprintf(const char* fmt, __builtin_va_list ap);
int vfprintf(FILE* stream, const char* fmt, __builtin_va_list ap);
int vsprintf(char* dst, const char* fmt, __builtin_va_list ap);
int vsnprintf(char* dst, size_t n, const char* fmt, __builtin_va_list ap);

/* Formatted input (from stdin / a buffer / a stream). */
int scanf(const char* restrict fmt, ...);
int sscanf(const char* restrict src, const char* restrict fmt, ...);
int fscanf(FILE* restrict stream, const char* restrict fmt, ...);

/* Whole-string output. */
int puts(const char* s);
int fputs(const char* s, FILE* stream);

/* Character I/O. Declared so dotcc knows the `int`/`FILE*` parameter types and
   coerces arguments (e.g. a `size_t` sizeof passed to fgets's `int n`). */
int putchar(int c);
int getchar(void);
int fputc(int c, FILE* stream);
int putc(int c, FILE* stream);
int fgetc(FILE* stream);
int getc(FILE* stream);

/* POSIX stream locking: flockfile takes a stream's lock, recursively, so a
   thread's run of calls on it is not interleaved with another thread's
   flockfile'd run; funlockfile releases one level, ftrylockfile is 0 when it
   took the lock. The *_unlocked forms are the plain calls (each dotcc stdio
   call is whole on its own). */
void flockfile(FILE* stream);
int ftrylockfile(FILE* stream);
void funlockfile(FILE* stream);
int getc_unlocked(FILE* stream);
int getchar_unlocked(void);
int putc_unlocked(int c, FILE* stream);
int putchar_unlocked(int c);
char* fgets(char* s, int n, FILE* stream);

/* File streams (FILE* is a real pointer to the opaque Libc.FILE). */
FILE* fopen(const char* path, const char* mode);
FILE* freopen(const char* path, const char* mode, FILE* stream);
FILE* tmpfile(void);
int fclose(FILE* stream);
int fflush(FILE* stream);
size_t fread(void* ptr, size_t size, size_t nmemb, FILE* stream);
size_t fwrite(const void* ptr, size_t size, size_t nmemb, FILE* stream);
int fseek(FILE* stream, long offset, int whence);
long ftell(FILE* stream);
void rewind(FILE* stream);
int feof(FILE* stream);
int ferror(FILE* stream);
void clearerr(FILE* stream);
int ungetc(int c, FILE* stream);
int setvbuf(FILE* stream, char* buf, int mode, size_t size);
char* tmpnam(char* s);
int remove(const char* path);
int rename(const char* oldp, const char* newp);

/* Error reporting (uses errno; see <errno.h>). */
void perror(const char* s);

/* POSIX: the fd behind a stream (dotcc FILE slots ARE the fds — 0/1/2 are
   stdin/stdout/stderr, fopen'd streams take the next free slot). */
int fileno(FILE* stream);
/* POSIX: a stream over an open fd (the same slot, so fclose closes the fd). */
FILE* fdopen(int fd, const char* mode);

#endif
