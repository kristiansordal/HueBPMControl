using System.Text.Json;

namespace HueHapi;

public class AppSettings
{
    public string BridgeIp { get; set; } = "";
    public string AppKey { get; set; } = "";
    public string ClientKey { get; set; } = "";

    // Palette cycling settings
    public int PaletteSwitchIntervalSeconds { get; set; } = 60;  // Default: 60 seconds
    public int PaletteSwitchVarianceSeconds { get; set; } = 15;  // Default: ±15 seconds
    
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".hue-hapi-settings.json"
    );
    
    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json);
                return settings ?? new AppSettings();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Settings] Error loading settings: {ex.Message}");
        }
        
        return new AppSettings();
    }
    
    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
            Console.WriteLine($"[Settings] Saved settings to {SettingsPath}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Settings] Error saving settings: {ex.Message}");
        }
    }
}

