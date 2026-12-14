using PodBridge.Services;
namespace PodBridge.Protocol;

public sealed class HandoffPolicy
{
    private readonly Dictionary<BrowserOutput.Browser,int> _samples = new();
    private readonly HashSet<BrowserOutput.Browser> _attempts = new();
    public BrowserOutput.Browser[] Observe(IEnumerable<BrowserOutput.Browser> previous,
        IEnumerable<BrowserOutput.Browser> current)
    {
        var stranded = previous.Except(current).ToHashSet();
        foreach(var old in _samples.Keys.Where(b=>!stranded.Contains(b)).ToArray()) _samples.Remove(old);
        var result=new List<BrowserOutput.Browser>();
        foreach(var player in stranded)
        {
            if (_attempts.Contains(player) || !BrowserOutput.Supported(player.Name)) continue;
            int samples=_samples[player]=_samples.GetValueOrDefault(player)+1;
            if (samples>=3 && _attempts.Count<4 && _attempts.Add(player)) result.Add(player);
        }
        return result.ToArray();
    }
}
