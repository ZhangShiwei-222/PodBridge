namespace PodBridge.Services;

public sealed record AapAudioPreparationResult(bool Success, bool PausedByTool, bool DisconnectRequested,
    bool AudioInactive, int MatchedEndpoints, string? Error, DateTimeOffset ObservedAt);

/// <summary>Releases only the reviewed AirPods audio connection through normal media/KS APIs.
/// No PnP device, driver binding, certificate, pairing, or security settings are changed.</summary>
public static class AapAudioPreparation
{
    public const string ReviewedContainer = "41666807-2dc0-50c4-88aa-7327596b4274";
    public static async Task<AapAudioPreparationResult> PrepareAsync()
    {
        bool paused = false, requested = false;
        int count = 0;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var bluetooth = new BluetoothMonitor();
            using var windows = new WindowsIntegration();
            var devices = await bluetooth.GetPairedDevicesAsync(timeout.Token);
            var target = devices.SingleOrDefault(d => d.BluetoothAddress == TransientAapRunner.ReviewedDeviceAddress);
            if (target?.ContainerId is null || !Guid.TryParse(target.ContainerId, out var container) || container != Guid.Parse(ReviewedContainer))
                return new(false, false, false, false, 0, "Reviewed paired device/container was not found.", DateTimeOffset.Now);
            var endpoints = await BluetoothAudioReconnect.EnumerateAsync(ReviewedContainer).WaitAsync(TimeSpan.FromSeconds(4));
            count = endpoints.Count;
            if (count == 0) return new(false, false, false, false, 0, "Reviewed audio endpoints are absent.", DateTimeOffset.Now);
            string? output = await windows.GetDefaultOutputContainerIdAsync().WaitAsync(TimeSpan.FromSeconds(4));
            if (Guid.TryParse(output, out var actual) && actual == container)
            {
                var media = await windows.GetMediaStateAsync().WaitAsync(TimeSpan.FromSeconds(4));
                if (media.IsPlaying && !string.IsNullOrEmpty(media.SessionId))
                {
                    var result = await windows.SendMediaForSessionAsync("pause", media.SessionId).WaitAsync(TimeSpan.FromSeconds(4));
                    paused = result.StartsWith("媒体控制成功", StringComparison.Ordinal);
                    if (!paused) return new(false, false, false, false, count, "Media pause was not accepted; preparation stopped.", DateTimeOffset.Now);
                }
            }
            if (endpoints.Any(e => e.Active))
            {
                var request = await BluetoothAudioReconnect.RequestAsync(ReviewedContainer, false, timeout.Token).WaitAsync(TimeSpan.FromSeconds(6));
                requested = request.AcceptedFilters > 0;
                if (!requested) return new(false, paused, false, false, count, "Audio disconnect was not accepted.", DateTimeOffset.Now);
            }
            for (int i = 0; i < 16; i++)
            {
                endpoints = await BluetoothAudioReconnect.EnumerateAsync(ReviewedContainer).WaitAsync(TimeSpan.FromSeconds(3));
                if (endpoints.Count > 0 && endpoints.All(e => !e.Active))
                    return new(true, paused, requested, true, count, null, DateTimeOffset.Now);
                await Task.Delay(250, timeout.Token);
            }
            return new(false, paused, requested, false, count, "Audio endpoint remained active.", DateTimeOffset.Now);
        }
        catch (Exception ex) { return new(false, paused, requested, false, count, ex.GetType().Name, DateTimeOffset.Now); }
    }
}
