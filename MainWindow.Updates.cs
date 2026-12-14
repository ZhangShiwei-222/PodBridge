using PodBridge.Services;

namespace PodBridge;

public partial class MainWindow
{
    private ReleaseUpdate? _available;
    private bool _updateBusy;
    public string UpdateText { get; private set; } = "可从 GitHub 检查正式版本。";
    public string UpdateButton => _available == null ? "检查更新" : $"下载安装包 {_available.Version}";
    public bool CheckForUpdates
    {
        get => _settings.CheckForUpdates;
        set => SetOption(CheckForUpdates,value,()=>_settings.CheckForUpdates=value,nameof(CheckForUpdates));
    }
    private async Task CheckReleaseAsync(bool manual)
    {
        if (_exit || _qa || _updateBusy) return;
        if(!manual)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30),_lifetime.Token); }
            catch(OperationCanceledException) { return; }
            if(!CheckForUpdates || _exit || _updateBusy || _available!=null) return;
        }
        _updateBusy=true;
        try
        {
            if(_available==null)
            {
                UpdateText="正在检查 GitHub 正式版本…"; Changed(nameof(UpdateText));
                _available=await ReleaseUpdate.LatestAsync(_lifetime.Token);
                UpdateText=_available==null ? "当前已是最新版本。" : $"发现 {_available.Version}，下载后可自行选择安装时间。";
                LogExperience(_available==null ? "update-current" : "update-available");
                if (_available!=null && !_exit) BannerText="发现 PodBridge 新版本，可在支持与诊断中安装。";
                return;
            }
            if(!manual || _aapConfigurationBusy || _profileBusy) return;
            UpdateText="正在下载安装包并核对 SHA-256…"; Changed(nameof(UpdateText));
            var file=await _available.FetchAsync(_lifetime.Token);
            if(_exit || _aapConfigurationBusy || _profileBusy) { UpdateText="忙碌中，稍后再安装。"; return; }
            UpdateText="安装包已校验。退出 PodBridge 后，双击文件夹中的安装包完成更新。";
            Open(System.IO.Path.GetDirectoryName(file)!);
        }
        catch(Exception ex)
        {
            UpdateText="检查或下载未完成，稍后可重试。";
            if(!_exit) LogExperience("update-error "+ex.GetType().Name);
        }
        finally { _updateBusy=false; Changed(nameof(UpdateText));Changed(nameof(UpdateButton)); }
    }
}
