using System.Globalization;
using System.Runtime.InteropServices;
using Dame.Win32;
using Damelauncher.Plugins;

namespace Damelauncher.Serve;

/// <summary>
/// Result icons as files another program can load: shell icons saved as PNGs and kept across
/// runs, until they go unused for a while.
/// </summary>
/// <remarks>
/// Used on the window thread, where saves finish too. Most files show their type's icon, so
/// they share one PNG per extension, and folders share one, rather than one per path.
/// </remarks>
internal sealed class ServeIcons : IDisposable
{
    private const int PixelSize = 64;
    private const string FolderKey = "folder";
    // Long enough that icons in use aren't extracted again, short enough that an updated app's
    // old icon goes away.
    private static readonly TimeSpan UnusedLifetime = TimeSpan.FromDays(30);
    // Marking an icon again soon after gains nothing against the lifetime, and costs a write.
    private static readonly TimeSpan MarkInterval = TimeSpan.FromDays(1);
    private static readonly HashSet<string> OwnIconExtensions = new(
        [".exe", ".lnk", ".ico", ".url", ".dll", ".appref-ms", ".cpl", ".scr", ".msc", ".cur", ".ani", ".website"],
        StringComparer.OrdinalIgnoreCase);

    internal static readonly string DefaultDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Damelauncher",
        "icons");

    private readonly string _directory;
    private readonly Action<string> _saved;
    private readonly ComWorkerQueue<object?> _worker = new("Serve icons", 2, static () => null);
    // The PNGs the folder held at startup, by name hash, and when each was last used.
    private readonly Dictionary<ulong, DateTime> _onDisk;
    // Each shell icon's PNG, once worked out.
    private readonly Dictionary<string, Png> _files = [];
    // Every PNG asked for, by name hash.
    private readonly Dictionary<ulong, Png> _pngs = [];

    /// <param name="saved">Called with a PNG once it's saved.</param>
    internal ServeIcons(string directory, Action<string> saved)
    {
        _directory = directory;
        _saved = saved;
        // Before any icon is asked for, so it never deletes one about to be sent. Listing the
        // folder once here spares asking the file system about each icon as it's sent.
        _onDisk = Prune(_directory, DateTime.UtcNow - UnusedLifetime);
    }

    /// <returns>
    /// A shell icon's PNG file, or empty while it's saved; <c>glyph:</c> and the symbol for a
    /// glyph; empty for none.
    /// </returns>
    internal string Get(ResultIcon? icon) => icon switch
    {
        ShellIcon shellIcon => GetFile(shellIcon),
        GlyphIcon glyphIcon => "glyph:" + glyphIcon.Glyph,
        _ => string.Empty,
    };

    /// <summary>
    /// What a location's icon is cached by: its extension for a file whose icon comes from its
    /// type, one key for every folder, and the location itself for anything else.
    /// </summary>
    internal static string GetKey(string location, Func<string, bool> isFolder) =>
        HasOwnIcon(location) ? location : GetSharedKey(location, isFolder(location));

    /// <summary>Deletes the PNGs, and files left from saving them, last written before the cutoff.</summary>
    /// <returns>The PNGs kept, by name hash, and when each was last written.</returns>
    internal static Dictionary<ulong, DateTime> Prune(string directory, DateTime cutoffUtc)
    {
        var kept = new Dictionary<ulong, DateTime>();
        var folder = new DirectoryInfo(directory);
        if (!folder.Exists)
        {
            return kept;
        }

        // The listing carries each file's last write, so checking it costs no call of its own.
        foreach (FileInfo file in folder.EnumerateFiles())
        {
            if (file.LastWriteTimeUtc >= cutoffUtc)
            {
                if (TryParseName(file.Name, out ulong hash))
                {
                    kept[hash] = file.LastWriteTimeUtc;
                }

                continue;
            }

            try
            {
                file.Delete();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Tried again next run.
            }
        }

        return kept;
    }

    internal static string GetPngPath(string directory, string key) => GetPngPath(directory, Hash(key));

    public void Dispose() => _worker.Dispose();

    private static string GetPngPath(string directory, ulong hash) => Path.Combine(directory, $"{hash:x16}.png");

    private static bool TryParseName(string name, out ulong hash)
    {
        hash = 0;
        return name.Length == 20
            && name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            && ulong.TryParse(name.AsSpan(0, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out hash);
    }

    private static bool HasOwnIcon(string location) =>
        !Path.IsPathFullyQualified(location)
        || Path.GetPathRoot(location) == location
        || OwnIconExtensions.Contains(Path.GetExtension(location));

    private static string GetSharedKey(string location, bool isFolder) =>
        isFolder ? FolderKey : "ext:" + Path.GetExtension(location).ToLowerInvariant();

    private string GetFile(ShellIcon icon)
    {
        string location = icon.Location;
        if (!_files.TryGetValue(location, out Png? png))
        {
            string key = HasOwnIcon(location)
                ? location
                : GetSharedKey(location, icon.IsFolder ?? Directory.Exists(location));
            ulong hash = Hash(key);
            if (!_pngs.TryGetValue(hash, out png))
            {
                png = new Png(GetPngPath(_directory, hash));
                _pngs.Add(hash, png);
                Load(png, hash, key == FolderKey ? _directory : location);
            }

            _files.Add(location, png);
        }

        return png.Ready ? png.Path : string.Empty;
    }

    private void Load(Png png, ulong hash, string source)
    {
        if (!_onDisk.TryGetValue(hash, out DateTime lastUsedUtc))
        {
            _ = SaveAsync(png, source);
            return;
        }

        png.Ready = true;
        if (lastUsedUtc < DateTime.UtcNow - MarkInterval)
        {
            // Behind saves, which someone is waiting for.
            _ = _worker.Enqueue((_, _) => MarkUsed(png.Path), priority: -1);
        }
    }

    // So pruning keeps it in later runs.
    private static void MarkUsed(string file)
    {
        try
        {
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Saved again once a later run prunes it.
        }
    }

    private async Task SaveAsync(Png png, string source)
    {
        try
        {
            bool saved = await _worker.Enqueue((_, _) =>
            {
                // The folder icon comes from the cache's own folder, a plain one that exists.
                Directory.CreateDirectory(_directory);
                ShellIconImage? image = ShellIcons.Load(source, PixelSize);
                if (image is null)
                {
                    return false;
                }

                PngWriter.Save(png.Path, image.Width, image.Height, image.Pixels);
                return true;
            });
            if (saved)
            {
                png.Ready = true;
                _saved(png.Path);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or UnauthorizedAccessException or COMException)
        {
            // The result goes on without an icon.
        }
    }

    // FNV-1a, which names the same key the same file in every run, unlike string.GetHashCode.
    private static ulong Hash(string text)
    {
        ulong hash = 14695981039346656037;
        foreach (char character in text)
        {
            hash = (hash ^ character) * 1099511628211;
        }

        return hash;
    }

    private sealed class Png(string path)
    {
        internal string Path { get; } = path;

        // Whether it's there to send, rather than being saved or missing for good.
        internal bool Ready { get; set; }
    }
}
