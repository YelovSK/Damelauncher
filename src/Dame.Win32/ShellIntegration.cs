using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.Shell.Common;
using Windows.Win32.UI.WindowsAndMessaging;
using static Windows.Win32.PInvoke;

namespace Dame.Win32;

internal static class ShellIntegration
{
    private static readonly Guid ShellLinkClassId = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid ShellWindowsClassId = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid TopLevelBrowserService = new("4C96BE40-915C-11CF-99D3-00AA004AE837");

    /// <summary>Opens a file, folder, link, or app the way double-clicking it on the desktop would.</summary>
    /// <remarks>
    /// Explorer does the launching, so the launched program is Explorer's child rather than this
    /// process's, and doesn't share its fate: whatever starts this one can run it in a job object
    /// that ends every process in it at once.
    /// </remarks>
    internal static void Open(string file, string? arguments = null, string? verb = null)
    {
        string? directory = Path.IsPathFullyQualified(file) ? Path.GetDirectoryName(file) : null;
        if (GetDesktopShell() is { } shell)
        {
            ShellExecute(shell, file, arguments, directory, verb);
            return;
        }

        using var process = Process.Start(new ProcessStartInfo(file, arguments ?? "")
        {
            UseShellExecute = true,
            Verb = verb,
            WorkingDirectory = directory ?? "",
        });
    }

    /// <returns>The scripting object of Explorer's desktop, or <see langword="null"/> when no Explorer shows one.</returns>
    private static IShellDispatch2? GetDesktopShell()
    {
        if (CoCreateInstance(ShellWindowsClassId, null, CLSCTX.CLSCTX_LOCAL_SERVER, out IShellWindows windows).Failed)
        {
            return null;
        }

        using var location = ComVariant.Create((int)CSIDL_DESKTOP);
        using var root = default(ComVariant);
        try
        {
            if (windows.FindWindowSW(location, root, ShellWindowTypeConstants.SWC_DESKTOP, out _,
                    ShellWindowFindWindowOptions.SWFO_NEEDDISPATCH) is not Windows.Win32.System.Com.IServiceProvider desktop)
            {
                return null;
            }

            desktop.QueryService(TopLevelBrowserService, out IShellBrowser browser);
            browser.QueryActiveShellView(out IShellView view);
            // The view only hands its background out as IDispatch.
            view.GetItemObject(_SVGIO.SVGIO_BACKGROUND, out IDispatch background);
            return (IShellDispatch2)((IShellFolderViewDual)background).get_Application();
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static void ShellExecute(IShellDispatch2 shell, string file, string? arguments, string? directory, string? verb)
    {
        using SafeHandle fileString = SysAllocString(file);
        using ComVariant argumentsValue = StringVariant(arguments);
        using ComVariant directoryValue = StringVariant(directory);
        using ComVariant verbValue = StringVariant(verb);
        using var show = ComVariant.Create((int)SHOW_WINDOW_CMD.SW_SHOWNORMAL);
        shell.ShellExecute(fileString, argumentsValue, directoryValue, verbValue, show);
    }

    // An empty variant leaves the shell's default, as a null string would.
    private static ComVariant StringVariant(string? value) => value is null ? default : ComVariant.Create(value);

    internal static unsafe void CreateShortcut(
        string shortcutPath, string targetPath, string workingDirectory,
        string description, string iconPath)
    {
        HRESULT result = CoCreateInstance(ShellLinkClassId, null, CLSCTX.CLSCTX_INPROC_SERVER, out IShellLinkW shellLink);
        result.ThrowOnFailure();
        shellLink.SetPath(targetPath);
        shellLink.SetWorkingDirectory(workingDirectory);
        shellLink.SetDescription(description);
        shellLink.SetIconLocation(iconPath, 0);
        ((IPersistFile)shellLink).Save(shortcutPath, true);
    }

    // Unlike starting explorer.exe, this reaches a replacement file manager set as the default.
    // The shell call waits on that file manager, which may never answer (File Pilot doesn't),
    // so it gets its own thread that cannot hold up the UI or process exit.
    internal static void ShowInFolder(string path)
    {
        var thread = new Thread(() => ShowInFolderBlocking(path))
        {
            IsBackground = true,
            Name = "Show in folder",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static unsafe void ShowInFolderBlocking(string path)
    {
        ITEMIDLIST* item = ILCreateFromPath(path);
        if (item is null)
        {
            return;
        }

        try
        {
            _ = SHOpenFolderAndSelectItems(item, 0, null, 0);
        }
        finally
        {
            ILFree(item);
        }
    }

    // Blocks until an app is picked or the dialog is dismissed, which is not a failure.
    internal static unsafe bool TryShowOpenWith(nint owner, string path)
    {
        fixed (char* file = path)
        {
            var info = new OPENASINFO { pcszFile = file, oaifInFlags = OPEN_AS_INFO_FLAGS.OAIF_EXEC };
            HRESULT result = SHOpenWithDialog((HWND)owner, &info);
            return result.Succeeded || result == HRESULT_FROM_WIN32(WIN32_ERROR.ERROR_CANCELLED);
        }
    }

    internal static bool TryShowProperties(nint owner, string path) =>
        SHObjectProperties((HWND)owner, SHOP_TYPE.SHOP_FILEPATH, path, null);

    // The shell shows its own errors, and still asks first when the file cannot be recycled.
    internal static unsafe bool TryMoveToRecycleBin(nint owner, string path)
    {
        // The shell expects a list terminated by an extra null.
        fixed (char* from = path + '\0')
        {
            var operation = new SHFILEOPSTRUCTW
            {
                hwnd = (HWND)owner,
                wFunc = FO_DELETE,
                pFrom = from,
                fFlags = (ushort)(FILEOPERATION_FLAGS.FOF_ALLOWUNDO
                    | FILEOPERATION_FLAGS.FOF_NOCONFIRMATION
                    | FILEOPERATION_FLAGS.FOF_SILENT
                    | FILEOPERATION_FLAGS.FOF_WANTNUKEWARNING),
            };
            return SHFileOperation(ref operation) == 0 && !operation.fAnyOperationsAborted;
        }
    }

    internal static unsafe void NotifyAssociationChanged()
    {
        SHChangeNotify(SHCNE_ID.SHCNE_ASSOCCHANGED, SHCNF_FLAGS.SHCNF_IDLIST, null, null);
    }
}
