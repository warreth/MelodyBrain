using System.Reflection;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MelodyBrain.JellyfinPlugin.Configuration;

namespace MelodyBrain.JellyfinPlugin;

public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public static readonly Guid PluginGuid = new("e6f4a8d2-5b1c-4f2d-9e1a-7c3b8f2014d9");

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "MelodyBrain";

    public override Guid Id => PluginGuid;

    public override string Description =>
        "Thin local discovery, event tracking, metadata sync, and playlist action bridge for MelodyBrain.";

    public Stream? GetThumbImage() =>
        Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("MelodyBrain.JellyfinPlugin.assets.melodybrain-icon.png");

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.configPage.html",
            },
        ];
    }
}
