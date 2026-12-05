namespace MelodyBrain.Api.Engine;

public sealed class ModelNotInstalledException : Exception
{
    public ModelNotInstalledException(string modelPath)
        : base($"No model is installed at '{modelPath}'. Open Settings, Model to install one.")
    {
        ModelPath = modelPath;
    }

    public string ModelPath { get; }
}
