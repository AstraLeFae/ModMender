using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using CollectionInfo = (bool ObjectValid, bool IndividualSet, (System.Guid Id, string Name) Effective);
using AllSettings = (int Error, System.Collections.Generic.Dictionary<string, (bool Enabled, int Priority, System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string>> Options, bool Inherited, bool Temporary)>? Mods);

namespace ModMender.Plugin;

/// <summary> The few parts of Penumbra's public API that this plugin needs, called by label. </summary>
public sealed class PenumbraIpc : IDisposable
{
    private readonly ICallGateSubscriber<string>                     _modDirectory;
    private readonly ICallGateSubscriber<Dictionary<string, string>> _modList;
    private readonly ICallGateSubscriber<string, string, int>        _reloadMod;
    private readonly ICallGateSubscriber<int, CollectionInfo>        _collection;
    private readonly ICallGateSubscriber<Guid, bool, bool, int, AllSettings> _settings;
    private readonly ICallGateSubscriber<int, int, object?>          _redraw;
    private readonly ICallGateSubscriber<Action, int>                _registerSection;
    private readonly ICallGateSubscriber<Action, int>                _unregisterSection;
    private readonly ICallGateSubscriber<string, object?>            _postEnabledDraw;
    private readonly ICallGateSubscriber<object?>                    _initialized;

    private readonly Action         _drawSection;
    private readonly Action<string> _drawMod;

    public PenumbraIpc(IDalamudPluginInterface pi, Action drawSection, Action<string> drawMod)
    {
        _modDirectory      = pi.GetIpcSubscriber<string>("Penumbra.GetModDirectory");
        _modList           = pi.GetIpcSubscriber<Dictionary<string, string>>("Penumbra.GetModList");
        _reloadMod         = pi.GetIpcSubscriber<string, string, int>("Penumbra.ReloadMod.V5");
        _collection        = pi.GetIpcSubscriber<int, CollectionInfo>("Penumbra.GetCollectionForObject.V5");
        _settings          = pi.GetIpcSubscriber<Guid, bool, bool, int, AllSettings>("Penumbra.GetAllModSettings");
        _redraw            = pi.GetIpcSubscriber<int, int, object?>("Penumbra.RedrawObject.V5");
        _registerSection   = pi.GetIpcSubscriber<Action, int>("Penumbra.RegisterSettingsSection");
        _unregisterSection = pi.GetIpcSubscriber<Action, int>("Penumbra.UnregisterSettingsSection");
        _postEnabledDraw   = pi.GetIpcSubscriber<string, object?>("Penumbra.PostEnabledDraw");
        _initialized       = pi.GetIpcSubscriber<object?>("Penumbra.Initialized");
        _drawSection       = drawSection;
        _drawMod           = drawMod;

        _postEnabledDraw.Subscribe(_drawMod);
        _initialized.Subscribe(Register);
        Register();
    }

    /// <summary> The root directory of all mods, or null while Penumbra is not available. </summary>
    public string? ModDirectory
        => Try(() => _modDirectory.InvokeFunc()) is { Length: > 0 } dir ? dir : null;

    /// <summary> Display names by directory name. </summary>
    public Dictionary<string, string> Mods
        => Try(() => _modList.InvokeFunc()) ?? [];

    /// <summary> Directory names of the mods enabled for the player, or null if that is unknown. Call on the framework thread. </summary>
    public IReadOnlySet<string>? EnabledMods()
        => Try(() =>
        {
            var collection = _collection.InvokeFunc(0).Effective.Id;
            return _settings.InvokeFunc(collection, false, false, 0).Mods?.Where(m => m.Value.Enabled).Select(m => m.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        });

    /// <summary> Reload a mod and redraw the player, so that changes show up at once. Call on the framework thread. </summary>
    public bool Reload(string directory)
    {
        var ok = Try(() => (int?)_reloadMod.InvokeFunc(directory, string.Empty)) is 0;
        Try(() =>
        {
            _redraw.InvokeAction(0, 0);
            return true;
        });
        return ok;
    }

    public void Dispose()
    {
        _postEnabledDraw.Unsubscribe(_drawMod);
        _initialized.Unsubscribe(Register);
        Try(() => _unregisterSection.InvokeFunc(_drawSection));
    }

    private void Register()
        => Try(() => _registerSection.InvokeFunc(_drawSection));

    // Every call fails while Penumbra is disabled or updating, which is fine.
    private static T? Try<T>(Func<T> call)
    {
        try
        {
            return call();
        }
        catch (Exception)
        {
            return default;
        }
    }
}
