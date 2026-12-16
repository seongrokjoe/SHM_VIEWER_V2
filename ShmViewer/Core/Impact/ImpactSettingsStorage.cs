using System.IO;
using System.Text.Json;

namespace ShmViewer.Core.Impact;

public sealed record ImpactSettings(bool UseSctc, List<string> Headers, List<string> Targets);

public interface IImpactSettingsStore
{
    ImpactSettings Load();
    void Save(ImpactSettings settings);
}

public sealed class ImpactSettingsStorage : IImpactSettingsStore
{
    private const string FileName = "impact_settings.json";
    private readonly string _directory;
    public ImpactSettingsStorage(string? directory = null) => _directory = directory ?? AppContext.BaseDirectory;

    public ImpactSettings Load()
    {
        var path = Path.Combine(_directory, FileName);
        if (!File.Exists(path)) return new(false, new(), new());
        return JsonSerializer.Deserialize<ImpactSettings>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Change Impact 설정 파일이 비어 있습니다.");
    }

    public void Save(ImpactSettings settings)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, FileName);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
