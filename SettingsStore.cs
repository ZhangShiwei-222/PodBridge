using System.IO;
using System.Text.Json;

namespace PodBridge;

public sealed class UserSettings
{
    public DateTimeOffset? PauseConnectUntil { get; set; }
    public bool CheckForUpdates { get; set; } = true;
    public bool FollowBrowserAudio { get; set; } = true;
    public bool RestorePreviousOutput { get; set; } = true;
    public bool SmartConnect { get; set; }
    public bool AutoConnectOnRemoval { get; set; } = true;
    public string Theme { get; set; } = "System";
    public string PopupPosition { get; set; } = "BottomRight";
    public string PopupSize { get; set; } = "Medium";
    public int PopupDuration { get; set; } = 6;
    public bool Animations { get; set; } = true;
    public bool ShowTrayBattery { get; set; } = true;
    public bool DimTrayWhenInactive { get; set; }
    public string TrayMode { get; set; } = "Average";
    public string TrayColor { get; set; } = "Auto";
    public int TrayFontSize { get; set; } = 30;
    public Dictionary<string, string> Hotkeys { get; set; } = new();
    public bool UseConnectionVolume { get; set; }
    public int ConnectionVolume { get; set; } = 30;
    public string EarDetectionMode { get; set; } = "Pause";
    public string EarRemovalTrigger { get; set; } = "EitherEar";
    public int LoweredVolume { get; set; } = 20;
    public bool EarbudSaver { get; set; } = true;
    public bool PauseWhileIdle { get; set; }
    public bool KeepAudioActive { get; set; }
    public bool DisableHandsFreeOnConnect { get; set; }
    public string AapMicrophoneMode { get; set; } = "auto";
    public string AapTapLeft { get; set; } = "next";
    public string AapTapRight { get; set; } = "next";
    public bool AapFirstTapIsRight { get; set; } = true;
    public bool SwitchOutputOnRemoval { get; set; }
    public string? AlternateOutputId { get; set; }
    public string? SpeechVoiceId { get; set; }
    public double SpeechRate { get; set; } = 1;
    public int SpeechVolume { get; set; } = 100;
    public List<string> DisabledNotificationApps { get; set; } = new();
    public Dictionary<string, HeadphonePreferences> DeviceProfiles { get; set; } = new();
    public bool ShowPopup { get; set; } = true;
    public bool CheckCharging { get; set; } = true;
    public bool NotifyCharged { get; set; } = true;
    public int ChargeTarget { get; set; } = 100;
    public bool NotifyDrainDifference { get; set; } = true;
    public bool LowBatteryNotification { get; set; } = true;
    public bool TieredAlerts { get; set; } = true;
    public bool SkipChargingAlerts { get; set; } = true;
    public bool CriticalSound { get; set; }
    public bool CaseBatteryNotification { get; set; } = true;
    public int CaseBatteryThreshold { get; set; } = 20;
    public bool MinimizeToTray { get; set; } = true;
    public bool StartMinimized { get; set; }
    public bool AutoEarDetection { get; set; }
    public bool AutoPlayOnConnect { get; set; }
    public bool AutoPauseOnDisconnect { get; set; }
    public bool VoiceOver { get; set; }
    public int RssiThreshold { get; set; } = -80;
    public int LowBatteryThreshold { get; set; } = 20;
    public string HotkeyText { get; set; } = "Ctrl+Alt+P";
    public string? SelectedDeviceId { get; set; }
}

public sealed class SettingsStore
{
    public static string DataDirectory => Services.UserDataLocation.DirectoryPath;
    private readonly bool _qa;
    public string? LoadWarning { get; private set; }
    public SettingsStore(bool qa = false) => _qa = qa;
    public UserSettings Load()
    {
        if (_qa) return new UserSettings();
        try
        {
            string path = Path.Combine(DataDirectory, "settings.json");
            if (!File.Exists(path)) return new UserSettings();
            var value = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(path)) ?? new UserSettings();
            value.RssiThreshold = Math.Clamp(value.RssiThreshold, -100, -35);
            value.ChargeTarget = Math.Clamp(value.ChargeTarget,80,100);
            value.LowBatteryThreshold = Math.Clamp(value.LowBatteryThreshold, 5, 50);
            value.CaseBatteryThreshold = Math.Clamp(value.CaseBatteryThreshold, 5, 50);
            value.HotkeyText = string.IsNullOrWhiteSpace(value.HotkeyText) ? "Ctrl+Alt+P" : value.HotkeyText;
            value.Theme = new[] { "System", "Light", "Dark" }.Contains(value.Theme) ? value.Theme : "System";
            value.PopupDuration = Math.Clamp(value.PopupDuration, 2, 30);
            value.ConnectionVolume = Math.Clamp(value.ConnectionVolume, 0, 100);
            value.Hotkeys ??= new();
            value.TrayFontSize = Math.Clamp(value.TrayFontSize, 12, 32);
            value.TrayColor = new[] { "Auto", "#FFFFFF", "#111111", "#3DBAD0", "#448AFF" }.Contains(value.TrayColor) ? value.TrayColor : "Auto";
            value.EarDetectionMode = new[] { "Pause", "Volume", "Both" }.Contains(value.EarDetectionMode) ? value.EarDetectionMode : "Pause";
            value.EarRemovalTrigger = value.EarRemovalTrigger == "BothEars" ? "BothEars" : "EitherEar";
            value.LoweredVolume = Math.Clamp(value.LoweredVolume, 0, 100);
            value.SpeechRate = double.IsFinite(value.SpeechRate) ? Math.Clamp(value.SpeechRate, .5, 6) : 1;
            value.SpeechVolume = Math.Clamp(value.SpeechVolume, 0, 100);
            value.DisabledNotificationApps ??= new();
            value.DeviceProfiles ??= new();
            // Preserve explicit keep-alive choices across upgrades.
            if (value.KeepAudioActive) value.EarbudSaver=false;
            value.AapMicrophoneMode = value.AapMicrophoneMode is "left" or "right" ? value.AapMicrophoneMode : "auto";
            value.AapTapLeft = Services.TapUserVerification.ValidAction(value.AapTapLeft) ? value.AapTapLeft : "next";
            value.AapTapRight = Services.TapUserVerification.ValidAction(value.AapTapRight) ? value.AapTapRight : "next";
            // Persist user choices. Runtime automation still requires a fresh, identified
            // reading or an explicit association; random BLE addresses are never saved.
            return value;
        }
        catch (Exception ex) { LoadWarning = "设置读取失败，已使用默认值：" + ex.Message; return new UserSettings(); }
    }
    public void Save(UserSettings settings)
    {
        if (_qa) return;
        Directory.CreateDirectory(DataDirectory);
        string path = Path.Combine(DataDirectory, "settings.json");
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, path, true);
    }
}
