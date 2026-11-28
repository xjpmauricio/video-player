using System.IO;
using System.Text.Json;

namespace TvPlayer;

public sealed class AppSettings
{
    public int Volume { get; set; } = 80;
    public string? LastFolder { get; set; }
    /// <summary>Língua de legendas preferida (ex.: "pt-pt"); null = desligadas.</summary>
    public string? SubtitleLanguage { get; set; } = "pt";
    public string? AudioLanguage { get; set; }
    public VideoMode CastMode { get; set; } = VideoMode.Original;
    public bool BurnSubtitles { get; set; }
    public string? LastDeviceUdn { get; set; }
    /// <summary>Onde ficou cada filme (caminho → segundos), para continuar.</summary>
    public Dictionary<string, double> Resume { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Últimos ficheiros abertos (mais recente primeiro).</summary>
    public List<string> Recent { get; set; } = [];

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TvPlayer", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch { /* ficheiro corrompido → valores por omissão */ }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            // não deixar a lista de "continuar" crescer sem fim
            if (Resume.Count > 200) Resume = Resume.TakeLast(150).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
