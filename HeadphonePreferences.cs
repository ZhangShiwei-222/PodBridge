namespace PodBridge;

/// <summary>Device-specific preferences, keyed by paired classic address, never an ephemeral BLE address.</summary>
public sealed class HeadphonePreferences
{
    public bool RestorePreviousOutput { get; set; } = true;
    public bool SmartConnect { get; set; }
    public bool AutoConnect { get; set; } = true;
    public bool EarDetection { get; set; }
    public bool PlayOnConnect { get; set; }
    public bool PauseOnDisconnect { get; set; }
    public bool UseConnectionVolume { get; set; }
    public int ConnectionVolume { get; set; } = 30;
    public string EarMode { get; set; } = "Pause";
    public string RemovalTrigger { get; set; } = "EitherEar";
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
    public static HeadphonePreferences Capture(UserSettings settings) => new()
    {
        EarbudSaver=settings.EarbudSaver, PauseWhileIdle=settings.PauseWhileIdle,
        RestorePreviousOutput = settings.RestorePreviousOutput,
        SmartConnect = settings.SmartConnect, AutoConnect = settings.AutoConnectOnRemoval, EarDetection = settings.AutoEarDetection,
        PlayOnConnect = settings.AutoPlayOnConnect, PauseOnDisconnect = settings.AutoPauseOnDisconnect,
        UseConnectionVolume = settings.UseConnectionVolume, ConnectionVolume = settings.ConnectionVolume,
        EarMode = settings.EarDetectionMode, RemovalTrigger = settings.EarRemovalTrigger,
        LoweredVolume = settings.LoweredVolume, KeepAudioActive = settings.KeepAudioActive,
        DisableHandsFreeOnConnect = settings.DisableHandsFreeOnConnect,
        AapMicrophoneMode = settings.AapMicrophoneMode, AapTapLeft = settings.AapTapLeft,
        AapTapRight = settings.AapTapRight, AapFirstTapIsRight = settings.AapFirstTapIsRight,
        SwitchOutputOnRemoval = settings.SwitchOutputOnRemoval, AlternateOutputId = settings.AlternateOutputId
    };
    public void Apply(UserSettings settings)
    {
        settings.EarbudSaver=EarbudSaver && !KeepAudioActive; settings.PauseWhileIdle=PauseWhileIdle;
        settings.RestorePreviousOutput = RestorePreviousOutput;
        settings.SmartConnect = SmartConnect; settings.AutoConnectOnRemoval = AutoConnect; settings.AutoEarDetection = EarDetection;
        settings.AutoPlayOnConnect = PlayOnConnect; settings.AutoPauseOnDisconnect = PauseOnDisconnect;
        settings.UseConnectionVolume = UseConnectionVolume; settings.ConnectionVolume = Math.Clamp(ConnectionVolume, 0, 100);
        settings.EarDetectionMode = new[] { "Pause", "Volume", "Both" }.Contains(EarMode) ? EarMode : "Pause";
        settings.EarRemovalTrigger = RemovalTrigger == "BothEars" ? "BothEars" : "EitherEar";
        settings.LoweredVolume = Math.Clamp(LoweredVolume, 0, 100); settings.KeepAudioActive = KeepAudioActive;
        settings.DisableHandsFreeOnConnect = DisableHandsFreeOnConnect;
        settings.AapMicrophoneMode = AapMicrophoneMode is "left" or "right" ? AapMicrophoneMode : "auto";
        settings.AapTapLeft = Services.TapUserVerification.ValidAction(AapTapLeft) ? AapTapLeft : "next";
        settings.AapTapRight = Services.TapUserVerification.ValidAction(AapTapRight) ? AapTapRight : "next";
        settings.AapFirstTapIsRight = AapFirstTapIsRight;
        settings.SwitchOutputOnRemoval = SwitchOutputOnRemoval; settings.AlternateOutputId = AlternateOutputId;
    }
}
