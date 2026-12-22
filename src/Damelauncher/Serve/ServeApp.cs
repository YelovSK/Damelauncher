using System.ComponentModel;
using Dame.Win32;
using Damelauncher.Plugins;
using Damelauncher.Search;
using Damelauncher.Settings;

namespace Damelauncher.Serve;

/// <summary>
/// Serve mode: the launcher's search without its window, for another program that shows the
/// results itself. Commands and results travel over an <see cref="IServeTransport"/>.
/// </summary>
/// <remarks>
/// It shares the settings and launch history with the launcher, but none of its window, tray
/// icon, or hotkey, so the two can run side by side.
/// </remarks>
internal sealed class ServeApp : IDisposable
{
    private readonly IServeTransport _transport;
    private readonly AppWindow _window;
    private readonly ServeOutput _output;
    private readonly ServeIcons _icons;
    private readonly ResultSearch _search;
    private readonly WindowsKeyTap? _windowsKeyTap;
    // The results last sent, which run commands pick from.
    private IReadOnlyList<LaunchResult> _results = [];
    // The actions last sent, which act commands pick from.
    private IReadOnlyList<LaunchResult> _actions = [];
    private long _sequence;

    internal ServeApp(SettingsService settings, IServeTransport transport)
    {
        _transport = transport;
        // Never shown, it runs the message loop the providers rely on. Its own title keeps the
        // launcher's installer, which closes the launcher's windows by title, from closing it.
        _window = new AppWindow($"{LauncherApp.AppName} Serve", 1, 1, frame: AppWindowFrame.Popup);
        SynchronizationContext.SetSynchronizationContext(new WindowSynchronizationContext(_window.Post));
        _output = new ServeOutput(transport.Output, () => _window.Post(_window.Close));
        _icons = new ServeIcons(ServeIcons.DefaultDirectory, SendIcon);
        // Without the launcher's own commands, which open its settings or quit it.
        IResultProvider[] plugins = LauncherApp.CreatePlugins();
        _search = new ResultSearch(UsageHistory.Load(UsageHistory.DefaultPath), plugins)
        {
            MaxResults = settings.Current.MaxResults,
        };
        foreach (IResultProvider plugin in plugins)
        {
            _search.SetRouting(plugin.Id, ProviderRouting.FromSettings(plugin, settings.Current.GetPlugin(plugin.Id)));
        }

        _search.ResultsChanged += SendResults;
        if (settings.Current.OpenWithWindowsKey)
        {
            // The tap arrives inside the keyboard hook, which mustn't keep the keyboard waiting.
            _windowsKeyTap = new WindowsKeyTap(() => _window.Post(SendToggle));
        }
    }

    internal void Run()
    {
        _ = AnnounceReadyAsync();
        new Thread(ReadCommands) { IsBackground = true, Name = "Serve input" }.Start();
        _window.Run();
    }

    public void Dispose()
    {
        _search.ResultsChanged -= SendResults;
        _windowsKeyTap?.Dispose();
        _search.Dispose();
        _icons.Dispose();
        _window.Dispose();
    }

    private async Task AnnounceReadyAsync()
    {
        // A provider that failed to initialize answers nothing, which needn't hold the others back.
        await _search.WhenInitialized().ConfigureAwait(
            ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        _output.Ready();
    }

    // On a thread of its own, since reading waits for the next line.
    private void ReadCommands()
    {
        while (_transport.ReadLine() is { } line)
        {
            if (ServeCommand.Parse(line) is { } command)
            {
                _window.Post(() => Handle(command));
            }
        }

        // The program it searches for has quit or died, so there's no one left to serve.
        _window.Post(_window.Close);
    }

    private void Handle(ServeCommand command)
    {
        switch (command)
        {
            case QueryCommand query:
                _sequence = query.Sequence;
                _search.Search(query.Text);
                break;
            case RunCommand run:
                if (FindResult(run.Provider, run.Id) is { } result && TryExecute(result))
                {
                    _search.RecordLaunch(result);
                }

                break;
            case ActionsCommand actions:
                if (FindResult(actions.Provider, actions.Id) is { } target)
                {
                    _actions = _search.GetActions(target);
                    _output.Actions(target, _actions);
                }

                break;
            case ActCommand act:
                if (_actions.FirstOrDefault(action => action.Id == act.Id) is { } chosen)
                {
                    TryExecute(chosen);
                }

                break;
            case QuitCommand:
                _window.Close();
                break;
        }
    }

    private LaunchResult? FindResult(string provider, string id) =>
        _results.FirstOrDefault(result => result.Provider.Id == provider && result.Id == id);

    private static bool TryExecute(LaunchResult result)
    {
        try
        {
            result.Execute();
            return true;
        }
        catch (Win32Exception)
        {
            // A program that isn't installed isn't worth taking the search down for.
            return false;
        }
    }

    private void SendToggle()
    {
        // Pass foreground permission to the host so it can activate its window.
        NativeMethods.AllowAnyForegroundWindow();
        _output.Toggle();
    }

    private void SendResults(IReadOnlyList<LaunchResult> results)
    {
        _results = results;
        _output.Results(_sequence, results, _icons.Get);
    }

    // Results that share the icon, such as files of one type, get it together.
    private void SendIcon(string path)
    {
        foreach (LaunchResult result in _results)
        {
            if (result.Icon is ShellIcon && _icons.Get(result.Icon) == path)
            {
                _output.Icon(result, path);
            }
        }
    }
}
