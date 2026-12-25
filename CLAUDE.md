# Code style

- Never put `try`, `catch` or `finally` on one line with its body. The braces and every statement get their own lines, also when the body is a single statement or empty:

  ```csharp
  try
  {
      owned = mutex.WaitOne(timeout);
  }
  catch (AbandonedMutexException)
  {
      owned = true;
  }
  ```

- An array or collection initializer that doesn't fit on one line gets one item per line.
