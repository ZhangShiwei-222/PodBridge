# 电量弹窗组件

`BatteryPopupWindow` 是不激活焦点的 WPF 浮层；普通路径不创建任何样例读数。`PopupSnapshot` 的文本由调用方按新鲜度与归属校验后传入。未知组件传“—”，历史组件传带“上次已知”的文字。

```csharp
var popup = new PodBridge.Views.BatteryPopupWindow(
    new PodBridge.Views.PopupSnapshot(DeviceName, BatterySourceText,
        LeftBatteryText, RightBatteryText, CaseBatteryText,
        CaseOpen: CurrentReading?.CaseOpen == true, IsPreview: preview),
    new PodBridge.Views.PopupOptions(
        Position: PodBridge.Views.PopupPosition.BottomRight,
        Theme: PodBridge.Views.PopupTheme.System,
        Size: PodBridge.Views.PopupSize.Medium,
        DurationSeconds: 6, Animate: true), this);
popup.Show();
```

同一窗口可 `Update(snapshot)`；`Dismiss()` 渐隐关闭，`Close()` 立即结束。主调用方应保留一个窗口引用，重复触发先关闭旧窗口或更新，防止叠加。Closed 自动停止定时器。DurationSeconds=0 关闭自动消失，适合固定桌面查看或 QA，不能让普通模式持续堆叠。支持七种屏幕位置、三种尺寸、系统/浅/深主题。低动画系统偏好自动取消入场和盒盖运动。NOACTIVATE + ShowActivated=false 避免打断媒体工作流。

`AirPodsArtwork` 可在主界面直接复用，设置 Width/Height，`SetOpen(bool,bool)` 驱动盒盖。所有几何图形由代码独立绘制，没有商业图片/动画资源。

功能依据： https://help.magicpods.app/fun-popup-animation/ （官方弹窗开盖、三尺寸、七位置、三主题说明）；本机静态报告 `../../magicpods_analysis_20261013/MagicPods分析报告.md`。本组件是独立视觉近似，尚不构成逐帧像素一致的证明。

独立 WPF 渲染 QA：`dotnet run --project qa/popup-preview/Preview.csproj`。`qa/popup-light-demo.png` / `popup-dark-demo.png` 均明确演示数据，已实际渲染检查；不是硬件电量截图。实际开盖触发及多显示器跨 DPI 仍需主程序运行验收。
