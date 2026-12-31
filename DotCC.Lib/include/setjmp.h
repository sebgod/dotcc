#ifndef _SETJMP_H
#define _SETJMP_H

/* dotcc's <setjmp.h> (C99 7.13). `longjmp(env, value)` throws an exception,
   and what can run after a `setjmp(env)` is in a `try` that starts over with
   the value when one comes for it, as long as the function runs.

   A setjmp may stand where C11 7.13.1.1p4 allows it: as the controlling
   expression of an `if`, a `switch` or a loop, alone, under `!` or compared
   with a constant, or as a statement of its own. Its value may be kept, too:

     if (setjmp(env)) { ...; return; }
     if (setjmp(env) == 0) { ... } else { ... }
     switch (setjmp(env)) { case 0: ...; case N: ...; }
     int r = setjmp(env);

   Anywhere else more is under way when it returns the second time
   (`f(x, setjmp(env))`), which C leaves undefined: a compile error.

   Bonus over real C: `finally` blocks DO run during the unwind
   (.NET exception semantics) — strictly better than real longjmp's
   silent-skip-through-cleanup behaviour. */

/* An array, as C11 7.13p2 has it: a function that is given a jmp_buf is given its
   address, so the setjmp in it fills the caller's. It holds which call of which
   function the setjmp was in, and which one of that function's it is. */
typedef long long jmp_buf[2];

int setjmp(jmp_buf env);
void longjmp(jmp_buf env, int value);

/* POSIX's variants differ from setjmp/longjmp only in whether the signal mask
   is saved and restored. dotcc has no signal mask (sigprocmask changes
   nothing), so each is the plain form.
   _setjmp/_longjmp never touch the mask; sigsetjmp saves it when its second
   argument is non-zero, which here leaves nothing to restore. */
#define _setjmp(env) setjmp(env)
#define _longjmp longjmp
typedef jmp_buf sigjmp_buf;
#define sigsetjmp(env, savemask) setjmp(env)
#define siglongjmp longjmp

#endif
