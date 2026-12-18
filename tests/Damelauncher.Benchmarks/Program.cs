using System.Diagnostics;
using System.Text;
using Damelauncher.Plugins;
using Damelauncher.Plugins.Programs;
using Damelauncher.Plugins.WindowsSettings;
using Damelauncher.Search;
using Damelauncher.Serve;

namespace Damelauncher.Benchmarks;

/// <summary>
/// Times what one keystroke costs in the search path: each provider on its own, then the whole
/// search with ranking and merging, and that search served as text. Everything is left out, since
/// it waits on another process. Then times finding the icons of results served for the first time.
/// </summary>
/// <remarks>Run in Release: <c>dotnet run -c Release --project tests/Damelauncher.Benchmarks</c>.</remarks>
internal static class Program
{
    private const int WarmupIterations = 1_000;
    private const int Iterations = 5_000;

    // Each as typed one key at a time, since that's how they arrive.
    private static readonly string[] Words = ["visual", "notepad", "settings", "xyzq"];

    private static async Task Main()
    {
        // Watching for installed apps needs a context to report through, which it gets as the
        // providers start, before the first await leaves this one. Reports go to the thread pool.
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        var programs = new ProgramsProvider();
        var settings = new WindowsSettingsProvider();
        Task programsIndexed = programs.InitializeAsync(CancellationToken.None);

        // Results come out synchronously, since none of these providers waits on anything.
        IReadOnlyList<LaunchResult> latest = [];
        using var search = new ResultSearch(
            UsageHistory.Load(UsageHistory.DefaultPath),
            new ProgramsProvider(),
            new WindowsSettingsProvider(),
            new LauncherCommandsProvider(static () => { }, static () => { }));
        search.ResultsChanged += results => latest = results;

        await programsIndexed;
        Measure("Programs", query => Query(programs, query));
        Measure("Windows settings", query => Query(settings, query));

        await WaitUntilIndexedAsync(search, () => latest);

        Measure("Search (ranked and merged)", query =>
        {
            search.Search(query);
            return latest.Count;
        });

        // Icons as once they're saved, since saving them happens on workers, outside a keystroke.
        const string savedIcon = @"C:\Users\me\AppData\Local\Damelauncher\icons\0123456789abcdef.png";
        using var writer = new StreamWriter(Stream.Null, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        var output = new ServeOutput(writer, static () => { });
        Measure("Serve (command read, searched, results written)", query =>
        {
            // Built here as reading the line would, which allocates it too.
            var command = (QueryCommand)ServeCommand.Parse("query\t1\t" + query)!;
            search.Search(command.Text);
            output.Results(command.Sequence, latest, static icon => icon is GlyphIcon glyph ? "glyph:" + glyph.Glyph : savedIcon);
            return latest.Count;
        });

        ShellIcon[] programIcons = [.. (await programs.QueryAsync(string.Empty, 50, CancellationToken.None))
            .Select(match => match.Result.Icon)
            .OfType<ShellIcon>()
            .Take(50)];
        // A mix of folders, files with icons of their own, and files that show their type's, as
        // Everything finds them.
        ShellIcon[] fileIcons = [.. Directory.EnumerateFileSystemEntries(Environment.GetFolderPath(Environment.SpecialFolder.Windows))
            .Take(50)
            .Select(path => new ShellIcon(path))];
        // The same, as Everything sends them, saying which are folders.
        ShellIcon[] everythingIcons = [.. fileIcons.Select(icon => icon with { IsFolder = Directory.Exists(icon.Location) })];
        MeasureIcons(("Programs", programIcons), ("Files and folders", fileIcons), ("Everything", everythingIcons));
    }

    private static int Query(IResultProvider provider, string query)
    {
        ValueTask<IReadOnlyList<ScoredResult>> results = provider.QueryAsync(query, 50, CancellationToken.None);
        if (!results.IsCompleted)
        {
            throw new InvalidOperationException($"{provider.Name} didn't answer synchronously.");
        }

        return results.Result.Count;
    }

    // Searches wait for the programs to be indexed, and the other providers' answers can show up
    // first, after the search's deadline, so only program results say the index is ready.
    private static async Task WaitUntilIndexedAsync(ResultSearch search, Func<IReadOnlyList<LaunchResult>> latest)
    {
        while (!latest().Any(result => result.Provider is ProgramsProvider))
        {
            search.Search("a");
            await Task.Delay(50);
        }
    }

    // Serve mode looks up a result's PNG on the window thread the first time a run sends it, which
    // the first query does for every result, and Everything does for each file new to the run.
    // The PNGs are saved already, as they are after the first run, but empty, since only whether
    // they're there matters. Repeated runs hit the file system's cache, so the first run after a
    // restart is slower than this.
    private static void MeasureIcons(params (string Name, ShellIcon[] Icons)[] batches)
    {
        const int warmupRuns = 50;
        const int runs = 500;
        string directory = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"damelauncher-icons-{Guid.NewGuid():N}")).FullName;
        try
        {
            Console.WriteLine();
            Console.WriteLine("Serve icons (one batch of results, PNGs saved by an earlier run)");
            Console.WriteLine($"  {"results",-30} {"icons",6} {"µs",10} {"bytes",10}");
            foreach ((string name, ShellIcon[] icons) in batches)
            {
                foreach (ShellIcon icon in icons)
                {
                    File.WriteAllBytes(ServeIcons.GetPngPath(directory, ServeIcons.GetKey(icon.Location, Directory.Exists)), []);
                }

                double firstMicroseconds = 0;
                double againMicroseconds = 0;
                long firstBytes = 0;
                long againBytes = 0;
                for (int run = 0; run < warmupRuns + runs; run++)
                {
                    using var serveIcons = new ServeIcons(directory, static _ => { });
                    (double first, long firstAllocated) = TimeIcons(serveIcons, icons);
                    (double again, long againAllocated) = TimeIcons(serveIcons, icons);
                    if (run >= warmupRuns)
                    {
                        firstMicroseconds += first;
                        againMicroseconds += again;
                        firstBytes += firstAllocated;
                        againBytes += againAllocated;
                    }
                }

                Console.WriteLine($"  {name + ", first time",-30} {icons.Length,6} {firstMicroseconds / runs,10:F1} {firstBytes / runs,10:N0}");
                Console.WriteLine($"  {name + ", sent before",-30} {icons.Length,6} {againMicroseconds / runs,10:F1} {againBytes / runs,10:N0}");
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static (double Microseconds, long Bytes) TimeIcons(ServeIcons serveIcons, ShellIcon[] icons)
    {
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        foreach (ShellIcon icon in icons)
        {
            serveIcons.Get(icon);
        }

        return (Stopwatch.GetElapsedTime(started).TotalMicroseconds, GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);
    }

    private static void Measure(string name, Func<string, int> run)
    {
        Console.WriteLine();
        Console.WriteLine(name);
        Console.WriteLine($"  {"query",-10} {"results",8} {"µs",10} {"bytes",10}");
        foreach (string word in Words)
        {
            for (int length = 1; length <= word.Length; length++)
            {
                string query = word[..length];
                for (int iteration = 0; iteration < WarmupIterations; iteration++)
                {
                    run(query);
                }

                int results = 0;
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long started = Stopwatch.GetTimestamp();
                for (int iteration = 0; iteration < Iterations; iteration++)
                {
                    results = run(query);
                }

                double microseconds = Stopwatch.GetElapsedTime(started).TotalMicroseconds / Iterations;
                long bytes = (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / Iterations;
                Console.WriteLine($"  {query,-10} {results,8} {microseconds,10:F1} {bytes,10:N0}");
            }
        }
    }
}
