using Damelauncher.Plugins;
using Damelauncher.Serve;

namespace Damelauncher.Tests.Serve;

[TestClass]
public sealed class ServeIconsTests
{
    private string _directory = null!;

    [TestInitialize]
    public void CreateDirectory() =>
        _directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"damelauncher-icons-{Guid.NewGuid():N}")).FullName;

    [TestCleanup]
    public void DeleteDirectory() => Directory.Delete(_directory, recursive: true);

    [TestMethod]
    public void FilesOfOneTypeShareAKey()
    {
        Assert.AreEqual("ext:.txt", ServeIcons.GetKey(@"C:\notes\a.txt", NoFolders));
        Assert.AreEqual("ext:.txt", ServeIcons.GetKey(@"D:\b.TXT", NoFolders));
        Assert.AreEqual("ext:", ServeIcons.GetKey(@"C:\notes\README", NoFolders));
    }

    [TestMethod]
    [DataRow(@"C:\Apps\tool.exe")]
    [DataRow(@"C:\Start Menu\Tool.LNK")]
    [DataRow(@"C:\icons\app.ico")]
    [DataRow(@"C:\Users\me\site.url")]
    public void FilesWithTheirOwnIconKeepTheirPath(string location) =>
        Assert.AreEqual(location, ServeIcons.GetKey(location, NoFolders));

    [TestMethod]
    public void FoldersShareAKeyWhateverTheirName() =>
        Assert.AreEqual(
            ServeIcons.GetKey(@"C:\Packages\Microsoft.Notepad_8wekyb3d8bbwe", _ => true),
            ServeIcons.GetKey(@"C:\Users", _ => true));

    [TestMethod]
    [DataRow(@"shell:AppsFolder\Microsoft.WindowsNotepad_8wekyb3d8bbwe!App")]
    [DataRow(@"C:\")]
    public void ShellLocationsAndDrivesKeepTheirLocation(string location) =>
        Assert.AreEqual(location, ServeIcons.GetKey(location, _ => true));

    [TestMethod]
    public void StartingDeletesOnlyWhatWentUnusedForAMonth()
    {
        DateTime cutoff = DateTime.UtcNow - TimeSpan.FromDays(30);
        string stale = WriteFile("stale.png", cutoff - TimeSpan.FromDays(1));
        string leftover = WriteFile("leftover.png.4.tmp", cutoff - TimeSpan.FromDays(1));
        string recent = WriteFile("recent.png", cutoff + TimeSpan.FromDays(1));

        using var icons = new ServeIcons(_directory, static _ => { });

        Assert.IsFalse(File.Exists(stale));
        Assert.IsFalse(File.Exists(leftover));
        Assert.IsTrue(File.Exists(recent));
    }

    [TestMethod]
    public void AnIconSavedByAnEarlierRunIsSentAtOnce()
    {
        const string location = @"shell:AppsFolder\Tool";
        string png = WriteFile(Path.GetFileName(ServeIcons.GetPngPath(_directory, location)), DateTime.UtcNow);
        using var icons = new ServeIcons(_directory, static _ => { });

        Assert.AreEqual(png, icons.Get(new ShellIcon(location)));
    }

    [TestMethod]
    public void AnIconNotSavedYetIsSentEmpty()
    {
        using var icons = new ServeIcons(_directory, static _ => { });

        Assert.AreEqual(string.Empty, icons.Get(new ShellIcon(@"shell:AppsFolder\Missing")));
    }

    [TestMethod]
    public void AFolderTheProviderNamesSharesTheFolderIcon()
    {
        // Nothing is at this path, so only the provider can say it's a folder.
        const string location = @"C:\missing\Project.v2";
        string png = WriteFile(Path.GetFileName(ServeIcons.GetPngPath(_directory, ServeIcons.GetKey(location, _ => true))), DateTime.UtcNow);
        using var icons = new ServeIcons(_directory, static _ => { });

        Assert.AreEqual(png, icons.Get(new ShellIcon(location) { IsFolder = true }));
    }

    [TestMethod]
    public void FilesOfOneTypeShareTheIconSavedForThatType()
    {
        string png = WriteFile(Path.GetFileName(ServeIcons.GetPngPath(_directory, ServeIcons.GetKey(@"C:\notes\a.TXT", NoFolders))), DateTime.UtcNow);
        using var icons = new ServeIcons(_directory, static _ => { });

        Assert.AreEqual(png, icons.Get(new ShellIcon(@"D:\b.txt") { IsFolder = false }));
    }

    [TestMethod]
    public void UsingAnIconMarksItOnlyWhenItWasLastMarkedDaysAgo()
    {
        DateTime recently = DateTime.UtcNow - TimeSpan.FromHours(1);
        DateTime daysAgo = DateTime.UtcNow - TimeSpan.FromDays(3);
        string recent = WriteFile(Path.GetFileName(ServeIcons.GetPngPath(_directory, "recent")), recently);
        string old = WriteFile(Path.GetFileName(ServeIcons.GetPngPath(_directory, "old")), daysAgo);
        using var icons = new ServeIcons(_directory, static _ => { });

        icons.Get(new ShellIcon("recent"));
        icons.Get(new ShellIcon("old"));

        // Marked on a worker, behind any marks asked for before it.
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (File.GetLastWriteTimeUtc(old) == daysAgo && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }

        Assert.IsTrue(File.GetLastWriteTimeUtc(old) > recently);
        Assert.AreEqual(recently, File.GetLastWriteTimeUtc(recent));
    }

    [TestMethod]
    public void StartingWithoutAFolderDoesNothing()
    {
        using var icons = new ServeIcons(Path.Combine(_directory, "missing"), static _ => { });
    }

    private static bool NoFolders(string location) => false;

    private string WriteFile(string name, DateTime lastWriteUtc)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, []);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }
}
