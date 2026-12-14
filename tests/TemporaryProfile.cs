namespace Fukumieki.Tests;

internal sealed class TemporaryProfile : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("fukumieki-tests-");

    public string Root => _directory.FullName;
    public string SettingsPath => Path.Combine(Root, "settings.json");

    public void Dispose() => _directory.Delete(recursive: true);
}
