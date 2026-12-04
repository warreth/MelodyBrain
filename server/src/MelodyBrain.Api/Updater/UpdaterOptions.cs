namespace MelodyBrain.Api.Updater;

public sealed class UpdaterOptions
{
    public string ManifestUrl { get; set; } = string.Empty;
    public string ModelsRoot { get; set; } = "models";
    public string Tier { get; set; } = "lite";
    public string Channel { get; set; } = "stable";
}
