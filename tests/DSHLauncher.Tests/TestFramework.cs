using System.Diagnostics;
using System.Reflection;

namespace DSHLauncher.Tests;

[AttributeUsage(AttributeTargets.Method)] public sealed class TestAttribute : Attribute { }
[AttributeUsage(AttributeTargets.Method)] public sealed class WindowsOnlyAttribute : Attribute { }

public sealed class AssertionException(string message) : Exception(message);

public static class Assert
{
    public static void True(bool condition, string? message = null) { if (!condition) throw new AssertionException(message ?? "Expected true."); }
    public static void False(bool condition, string? message = null) { if (condition) throw new AssertionException(message ?? "Expected false."); }
    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertionException($"{message ?? "Values differ."} Expected: <{expected}> Actual: <{actual}>");
    }
    public static void Contains(string needle, string? haystack, string? message = null)
    {
        if (haystack == null || !haystack.Contains(needle, StringComparison.Ordinal))
            throw new AssertionException($"{message ?? "Substring missing."} Expected to find <{needle}> in <{haystack}>");
    }
    public static void DoesNotContain(string needle, string? haystack, string? message = null)
    {
        if (haystack != null && haystack.Contains(needle, StringComparison.Ordinal))
            throw new AssertionException($"{message ?? "Unexpected substring."} Did not expect <{needle}> in <{haystack}>");
    }
    public static T Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T ex) { return ex; } catch (Exception ex) { throw new AssertionException($"Expected {typeof(T).Name} but got {ex.GetType().Name}: {ex.Message}"); }
        throw new AssertionException($"Expected {typeof(T).Name} but nothing was thrown.");
    }
    public static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T ex) { return ex; } catch (Exception ex) { throw new AssertionException($"Expected {typeof(T).Name} but got {ex.GetType().Name}: {ex.Message}"); }
        throw new AssertionException($"Expected {typeof(T).Name} but nothing was thrown.");
    }
}

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dshtests-" + Guid.NewGuid().ToString("N")[..10]);
    public TempDir() { Directory.CreateDirectory(Path); }
    public string File(string name, string content = "") { var p = System.IO.Path.Combine(Path, name); Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!); System.IO.File.WriteAllText(p, content); return p; }
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

public static class Runner
{
    public static async Task<int> Main(string[] args)
    {
        var filter = args.FirstOrDefault();
        var tests = Assembly.GetExecutingAssembly().GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance).Where(m => m.GetCustomAttribute<TestAttribute>() != null))
            .Where(m => filter == null || (m.DeclaringType!.Name + "." + m.Name).Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.DeclaringType!.Name).ThenBy(m => m.Name).ToList();
        int passed = 0, failed = 0, skipped = 0;
        foreach (var test in tests)
        {
            var name = $"{test.DeclaringType!.Name}.{test.Name}";
            if (test.GetCustomAttribute<WindowsOnlyAttribute>() != null && !OperatingSystem.IsWindows()) { skipped++; Console.WriteLine($"  SKIP  {name} (Windows only)"); continue; }
            var sw = Stopwatch.StartNew();
            try
            {
                SecretRedactor.Clear(); LogService.ResetForTests(); ProcessPlanner.EnforceExtensionWhitelist = true; AppPaths.SetCurrentForTests(null);
                var instance = test.IsStatic ? null : Activator.CreateInstance(test.DeclaringType!);
                var result = test.Invoke(instance, null);
                if (result is Task task) await task;
                passed++; Console.WriteLine($"  PASS  {name} ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                failed++; var inner = ex is TargetInvocationException { InnerException: not null } t ? t.InnerException! : ex;
                Console.WriteLine($"  FAIL  {name}\n        {inner.GetType().Name}: {inner.Message.ReplaceLineEndings("\n        ")}");
            }
        }
        Console.WriteLine($"\n{passed} passed, {failed} failed, {skipped} skipped ({tests.Count} total)");
        return failed == 0 ? 0 : 1;
    }
}
