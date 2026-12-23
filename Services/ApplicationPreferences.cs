using System.Text.Json;

namespace DotNetBundleStudio;

internal sealed record ApplicationPreferences(bool SkipConfirmationDialogs = false, bool HideCompletionReports = false, bool CreateBackup = true, string RepackAfterSave = "manual", string Language = "en", bool ShowGuardian = true, bool GuardianSmoke = true)
{
    private static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DotNetBundleStudio", "settings.json");

    public static ApplicationPreferences Load() => LoadFrom(SettingsPath);

    internal static ApplicationPreferences LoadFrom(string path)
    {
        try
        {
            if (!File.Exists(path)) return new();
            using var stream = File.OpenRead(path);
            if (stream.Length > 65536) throw new InvalidDataException("Settings file too large.");
            var loaded = JsonSerializer.Deserialize<ApplicationPreferences>(stream) ?? new();
            return loaded with { RepackAfterSave = loaded.RepackAfterSave is "manual" or "ask" or "auto" ? loaded.RepackAfterSave : "manual", Language = loaded.Language is "en" or "pt-BR" or "es" ? loaded.Language : "en" };
        }
        catch (Exception ex) { Diagnostics.Write("Settings load: " + ex); return new(); }
    }

    public void Save() => SaveTo(SettingsPath);

    internal void SaveTo(string path)
    {
        if (RepackAfterSave is not ("manual" or "ask" or "auto")) throw new InvalidDataException("Invalid repack preference.");
        if (Language is not ("en" or "pt-BR" or "es")) throw new InvalidDataException("Invalid interface language.");
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, this, new JsonSerializerOptions { WriteIndented = true });
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
