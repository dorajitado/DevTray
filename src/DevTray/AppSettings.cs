using System.IO;
using System.Text.Json;
using DevTray.Core;
using Microsoft.Win32;

namespace DevTray;

public sealed class AppSettings
{
    public const string DefaultHidden = "5040, 5432";
    public string DevPorts { get; set; } = PortRanges.Default;
    /// <summary>개발용 목록과 트레이 메뉴에서 뺄 포트. 비워 두면 숨기지 않는다.</summary>
    public string HiddenPorts { get; set; } = DefaultHidden;
    public bool Hotkey { get; set; }
    public bool VramAlert { get; set; } = true;
    public int VramAlertPercent { get; set; } = 90;
    public bool Widget { get; set; }
    public int WidgetOpacityPercent { get; set; } = 70;
    public bool WidgetClickThrough { get; set; }
    public double? WidgetX { get; set; }
    public double? WidgetY { get; set; }
    public bool TrayHintShown { get; set; }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static string Folder { get; } = Environment.GetEnvironmentVariable("DEVTRAY_DATA_DIR") is { Length: > 0 } dir ? dir
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DevTray");
    static string FilePath => Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
    }

    public static bool RunAtStartup
    {
        get { using var key = Registry.CurrentUser.OpenSubKey(RunKey); return key?.GetValue("DevTray") is not null; }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("DevTray", $"\"{Environment.ProcessPath}\" --tray");
            else key.DeleteValue("DevTray", false);
        }
    }
}
