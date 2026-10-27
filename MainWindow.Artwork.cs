using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using PodBridge.Services;

namespace PodBridge;

public partial class MainWindow
{
    private ImageSource? _deviceArtwork;
    public ImageSource? DeviceArtwork { get => _deviceArtwork; private set { _deviceArtwork = value; Changed(); } }
    private void LoadDeviceArtwork() => DeviceArtwork = !_qa && SelectedDevice is { BluetoothAddress: > 0 } d ? DeviceArtworkStore.Load(d.BluetoothAddress) : null;
    private void ChooseDeviceArtwork()
    {
        if (_qa || SelectedDevice is not { BluetoothAddress: > 0 } selected) return;
        var picker = new OpenFileDialog { Title = "选择耳机图片", Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp", CheckFileExists = true, Multiselect = false };
        if (picker.ShowDialog(this) != true) return;
        try { DeviceArtwork = DeviceArtworkStore.Import(selected.BluetoothAddress, picker.FileName); ActivityText = "耳机图片已保存；设置页和电量弹窗使用同一张图片。"; RefreshLabels(); }
        catch (Exception ex) { ActivityText = "图片未更改：" + ex.Message; }
    }
    private void ResetDeviceArtwork()
    {
        if (_qa || SelectedDevice is not { BluetoothAddress: > 0 } selected) return;
        try { DeviceArtworkStore.Reset(selected.BluetoothAddress); DeviceArtwork = null; ActivityText = "已恢复官方耳机动画与图片；原自定义图片已备份。"; RefreshLabels(); }
        catch (Exception ex) { ActivityText = "图片未更改：" + ex.Message; }
    }
}
