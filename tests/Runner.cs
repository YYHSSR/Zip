using System.Diagnostics;
using System.Reflection;

namespace QuickZip.Tests;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class TestAttribute : Attribute;

internal static class Check
{
    public static void Equal<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what} expected <{expected}> but was <{actual}>");
    }

    public static void Same(IEnumerable<string> expected, IEnumerable<string> actual, string what = "") =>
        Equal(string.Join("|", expected.Order(StringComparer.Ordinal)), string.Join("|", actual.Order(StringComparer.Ordinal)), what);

    public static void True(bool condition, string what)
    {
        if (!condition)
            throw new Exception(what);
    }

    public static async Task<T> Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T expected) { return expected; }
        throw new Exception($"expected {typeof(T).Name}");
    }
}

internal static class Runner
{
    /// <summary>Usage: ZIP.Tests.exe &lt;folder with 7z.exe&gt; [name filter]. Needs no test framework.</summary>
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Length == 0 || !File.Exists(Path.Combine(args[0], "7z.exe")))
        {
            Console.Error.WriteLine("Pass the folder that contains 7z.exe.");
            return 2;
        }
        ArchiveEngine.Executable = Path.GetFullPath(Path.Combine(args[0], "7z.exe"));
        using var scratch = new TempDirectory();
        // Never read or write the settings of the installed app.
        AppSettings.FilePath = Path.Combine(scratch.Path, "settings.json");

        var tests = typeof(Runner).Assembly.GetTypes().SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public))
            .Where(method => method.GetCustomAttribute<TestAttribute>() is not null)
            .Where(method => args.Length < 2 || method.Name.Contains(args[1], StringComparison.OrdinalIgnoreCase)).ToArray();
        int failed = 0;
        var clock = Stopwatch.StartNew();
        await Parallel.ForEachAsync(tests, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) },
            async (test, _) =>
            {
                try
                {
                    if (test.Invoke(null, null) is Task running)
                        await running;
                    Console.WriteLine($"pass  {test.Name}");
                }
                catch (Exception error)
                {
                    Interlocked.Increment(ref failed);
                    Console.WriteLine($"FAIL  {test.Name}: {(error as TargetInvocationException)?.InnerException ?? error}");
                }
            });
        Console.WriteLine($"{tests.Length - failed} passed, {failed} failed in {clock.Elapsed.TotalSeconds:0.0} s");
        return failed == 0 && tests.Length > 0 ? 0 : 1;
    }
}
