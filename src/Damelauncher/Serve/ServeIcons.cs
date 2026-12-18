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
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> OwnIconExtensionsBySpan =
        OwnIconExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

    internal static readonly string DefaultDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Damelauncher",
        "icons");

    private readonly string _directory;
    private readonly Action<string> _saved;
    private readonly ComWorkerQueue<object?> _worker = new("Serve icons", 2, static () => null);
    // Each shell icon's PNG, once worked out.
    private readonly Dictionary<string, Png> _files;
    // Every PNG saved by an earlier run or asked for in this one, by name hash.
    private readonly Dictionary<ulong, Png> _pngs = [];

    /// <param name="saved">Called with a PNG once it's saved.</param>
    internal ServeIcons(string directory, Action<string> saved)
    {
        _directory = directory;
        _saved = saved;
        // Before any icon is asked for, so it never deletes one about to be sent. Listing the
        // folder once here spares asking the file system about each icon as it's sent.
        LoadSaved(DateTime.UtcNow - UnusedLifetime);
        // Room for each saved icon to be sent once, so sending them rarely grows it.
        _files = new Dictionary<string, Png>(_pngs.Count);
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

    internal static string GetPngPath(string directory, string key) => GetPngPath(directory, Hash(key));

    public void Dispose() => _worker.Dispose();

    private static string GetPngPath(string directory, ulong hash) => Path.Combine(directory, $"{hash:x16}.png");

    // Keeps the PNGs, and deletes them and files left from saving them, last written before the cutoff.
    private void LoadSaved(DateTime cutoffUtc)
    {
        var folder = new DirectoryInfo(_directory);
        if (!folder.Exists)
        {
            return;
        }

        // The listing carries each file's last write and full path, so keeping them costs no call
        // or string of their own.
        foreach (FileInfo file in folder.EnumerateFiles())
        {
            if (file.LastWriteTimeUtc >= cutoffUtc)
            {
                if (TryParseName(file.Name, out ulong hash))
                {
                    _pngs[hash] = new Png(file.FullName, file.LastWriteTimeUtc) { Ready = true };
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
    }

    private static bool TryParseName(string name, out ulong hash)
    {
        hash = 0;
        return name.Length == 20
            && name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            && ulong.TryParse(name.AsSpan(0, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out hash);
    }

    private static bool HasOwnIcon(string location) =>
        !Path.IsPathFullyQualified(location)
        || Path.GetPathRoot(location.AsSpan()).Length == location.Length
        || OwnIconExtensionsBySpan.Contains(Path.GetExtension(location.AsSpan()));

    private static string GetSharedKey(string location, bool isFolder) =>
        isFolder ? FolderKey : "ext:" + Path.GetExtension(location).ToLowerInvariant();

    private string GetFile(ShellIcon icon)
    {
        string location = icon.Location;
        if (!_files.TryGetValue(location, out Png? png))
        {
            // Hashed as GetKey's key would be, without building it.
            bool ownIcon = HasOwnIcon(location);
            bool isFolder = !ownIcon && (icon.IsFolder ?? Directory.Exists(location));
            ulong hash = ownIcon ? Hash(location)
                : isFolder ? Hash(FolderKey)
                : HashExtension(Path.GetExtension(location.AsSpan()));
            if (_pngs.TryGetValue(hash, out png))
            {
                MarkUsed(png);
            }
            else
            {
                png = new Png(GetPngPath(_directory, hash), DateTime.UtcNow);
                _pngs.Add(hash, png);
                _ = SaveAsync(png, isFolder ? _directory : location);
            }

            _files.Add(location, png);
        }

        return png.Ready ? png.Path : string.Empty;
    }

    // So pruning keeps it in later runs.
    private void MarkUsed(Png png)
    {
        DateTime now = DateTime.UtcNow;
        if (!png.Ready || png.LastUsedUtc >= now - MarkInterval)
        {
            return;
        }

        png.LastUsedUtc = now;
        Mark(png.Path, now);
    }

    // Apart from MarkUsed, whose every call would otherwise allocate the closure.
    private void Mark(string file, DateTime utc) =>
        // Behind saves, which someone is waiting for.
        _ = _worker.Enqueue((_, _) => SetLastWriteTime(file, utc), priority: -1);

    private static void SetLastWriteTime(string file, DateTime utc)
    {
        try
        {
            File.SetLastWriteTimeUtc(file, utc);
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
    private static ulong Hash(ReadOnlySpan<char> text, ulong hash = 14695981039346656037)
    {
        foreach (char character in text)
        {
            hash = (hash ^ character) * 1099511628211;
        }

        return hash;
    }

    private static ulong HashExtension(ReadOnlySpan<char> extension)
    {
        Span<char> lower = extension.Length <= 32 ? stackalloc char[extension.Length] : new char[extension.Length];
        extension.ToLowerInvariant(lower);
        return Hash(lower, Hash("ext:"));
    }

    private sealed class Png(string path, DateTime lastUsedUtc)
    {
        internal string Path { get; } = path;

        // Whether it's there to send, rather than being saved or missing for good.
        internal bool Ready { get; set; }

        internal DateTime LastUsedUtc { get; set; } = lastUsedUtc;
    }
}
