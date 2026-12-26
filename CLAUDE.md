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

- Never spell out a namespace inside the code. Add a `using` and write the short name: `IPAddress`, not `System.Net.IPAddress`. When a generic type is still too long, give it a short name with a `using` alias:

  ```csharp
  using TypesByName = System.Collections.Concurrent.ConcurrentDictionary<string, System.Type>;
  ```
