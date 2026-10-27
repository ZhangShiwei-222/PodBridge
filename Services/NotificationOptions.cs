namespace PodBridge.Services;

/// <summary>VoiceId null uses a Chinese installed voice, or the Windows default voice.</summary>
public sealed record NotificationSpeechOptions(string? VoiceId = null, double SpeakingRate = 1, double Volume = 1);
public sealed record InstalledSpeechVoice(string Id, string DisplayName, string Language, string Gender);
public sealed record NotificationSourceApp(string Id, string DisplayName, bool Enabled);
public sealed record NotificationAccessInfo(bool HasPackageIdentity, bool Allowed, string Status);
