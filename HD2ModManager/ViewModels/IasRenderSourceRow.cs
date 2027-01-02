using HD2ModCore.Ias;
using HD2ModCore.Localization;
using HD2ModManager.Services.Ias;

namespace HD2ModManager.ViewModels;

/// <summary>“适用来源”里的一项。</summary>
public sealed class IasRenderSourceRow(string key, IIasModuleService service, Action changed) : BaseViewModel
{
    public string Key => key;
    public string Label => key switch
    {
        "pmx" => "PMX (MMD)",
        "blender" => "Blender (.blend)",
        "l4d2" => L.T("求生之路 2 VPK"),
        "gmod" => "GMod",
        "vrchat" => L.T("VRChat / Unity 包"),
        "hd2" => L.T("普通 HD2 Mod"),
        "ias" => L.T("IAS 原包"),
        _ => key.ToUpperInvariant()
    };

    public bool Enabled
    {
        get => IasRenderSources.IsEnabled(service.RenderSources, key);
        set
        {
            if (value == Enabled) return;
            service.RenderSources = new Dictionary<string, bool>(service.RenderSources) { [key] = value };
            OnPropertyChanged();
            changed();
        }
    }
}
