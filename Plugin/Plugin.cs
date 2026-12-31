using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace ModMender.Plugin;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/modmender";

    private readonly IDalamudPluginInterface _pi;
    private readonly ICommandManager         _commands;
    private readonly IPluginLog              _log;
    private readonly WindowSystem            _windows = new("ModMender");
    private readonly MenderService           _service;
    private readonly MainWindow              _window;
    private readonly PenumbraIpc             _penumbra;

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IDataManager data, IFramework framework, IPluginLog log)
    {
        _pi       = pi;
        _commands = commands;
        _log      = log;
        _service  = new MenderService(data, framework, log, Path.Combine(pi.ConfigDirectory.FullName, "backups"));
        _window   = new MainWindow(_service);
        _penumbra = new PenumbraIpc(pi, DrawInSettings, DrawInMod);
        _service.Penumbra = _penumbra;

        _windows.AddWindow(_window);
        _pi.UiBuilder.Draw       += _windows.Draw;
        _pi.UiBuilder.OpenMainUi += _window.Toggle;
        _commands.AddHandler(Command, new CommandInfo((_, _) => _window.Toggle())
        {
            HelpMessage = "Open the list of mods with old files.",
        });
    }

    public void Dispose()
    {
        _commands.RemoveHandler(Command);
        _pi.UiBuilder.OpenMainUi -= _window.Toggle;
        _pi.UiBuilder.Draw       -= _windows.Draw;
        _windows.RemoveAllWindows();
        _penumbra.Dispose();
        _service.Dispose();
    }

    // These run inside of Penumbra's own windows, so an error must not get out.
    private void DrawInMod(string directory)
    {
        try
        {
            _window.DrawInMod(directory);
        }
        catch (Exception e)
        {
            _log.Error(e, "Could not draw in the mod panel.");
        }
    }

    private void DrawInSettings()
    {
        try
        {
            _window.DrawInSettings();
        }
        catch (Exception e)
        {
            _log.Error(e, "Could not draw in the settings.");
        }
    }
}
