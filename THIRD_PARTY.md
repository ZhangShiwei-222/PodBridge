# 来源与许可证

- `driver-build/OpenAapTransport` 与 `driver-build/include`：从本机 `D:/AI/codex/AirPodsDesktop` 的 OpenAAP 原型复制；仓库基准 HEAD `f0b16a65f0df42fc7acea83cc154a965bfb5b04e`，工作树有既有修改，不能把副本称为该提交的原样源码。本轮再作独立 WDK 修复。保留 `driver-build/LICENSE` 与根目录 `LICENSE`（GNU GPL version 3）。源代码包包括全部对应驱动 C/头文件与构建配置。
- C# BLE/AAP 解码器与 IOCTL 客户端为本轮实现；公开协议事实参考 [LibrePods AAP Definitions，固定提交](https://github.com/librepods-org/librepods/blob/b5a3eaee8fbe5a0c83c360bb0fdcd6705a59cc25/docs/AAP%20Definitions.md) 和已有 AirPodsDesktop 的公开协议头。未复制 MagicPods 商业源码。
- Microsoft .NET、Windows SDK/WDK、MSVC：采用各自微软许可。项目本地工具恢复目录为构建依赖，不纳入源代码/桌面发布 ZIP。WPF/WinRT 系统组件需要对应 Windows 与 .NET Runtime。
- MagicPods、MagicAAP 为原产品名称，仅用于识别分析目标。官方网站下载样本保留 hash 和 REA 证据，不纳入复刻发布，不对授权检查进行修改。

新实现与随附派生驱动按 GPL-3.0-or-later 交付；完整许可证见 `LICENSE`。精确的硬件兼容性尚未完成实测。

## 加密广播与用户态取钥路线（2026-10-25）

- Google Bumble 0.0.236（Apache-2.0）：用于本机用户态 Bluetooth HCI/L2CAP 取钥，环境独立于发布程序，不打包虚拟环境。
- 协议事实参考 LibrePods 的 extras/proximity_keys.py（commit 89356c08cea3db0b6b54792d9329d09a87cc85fa）、CAPod 的 AirPodsGen2/private payload 实现与 https://github.com/stuffz/airpods/blob/main/docs/ble-research.md 。独立实现的 C# 解码器以测试向量核验，另在本机 AirPods 2 取得真实 23% 盒电量。
- 当前本机 AirPods 2 已实测；其他型号及所有硬件行为仍不作兼容性保证。

## Apple 官方动画（本机使用）

`Assets/AirPods2` 的开盒与循环动画来自 Apple SharingDeviceAssets 官方清单：https://mesu.apple.com/assets/com_apple_MobileAsset_SharingDeviceAssets/com_apple_MobileAsset_SharingDeviceAssets.xml 。下载包的 SHA-1 与清单一致，详见该目录 SOURCE.json。原素材为 ProxCard_connect-engage.mov / ProxCard_connect-loop.mov，转换为无声 H.264 以便 Windows 播放，只调整画幅和编码，不重绘产品。PNG 同样来自该官方包。Apple 素材版权属于 Apple，不属于本项目 GPL 代码许可；本地使用不代表获得 Apple 的再授权。商业程序素材不在此来源中。

`Assets/PodBridge.ico` 与 `Assets/PodBridge.png` 的应用图标使用同一官方包的产品 PNG，添加本项目底色并打包多个尺寸；生成入口为 `qa/app-icon`。素材来源和权利边界同上。

`Services/Interop/BluetoothKs.cs` 的 COM 声明参考 chrispoulter/bluetooth-audio-switch，固定提交0e1407c265ceb4379768d7b67c861385e957a85f（MIT）；通知保留在 Services/Interop/BluetoothAudioSwitch-LICENSE.txt。

## Windows 应用音频路由

浏览器跟随默认输出使用 Windows 内部音频策略接口。接口布局参照 [EarTrumpet 的 Windows 11 定义](https://github.com/File-New-Project/EarTrumpet/blob/master/EarTrumpet/Interop/MMDeviceAPI/IAudioPolicyConfigFactoryVariantFor21H2.cs) 和 [设备标识格式](https://github.com/File-New-Project/EarTrumpet/blob/master/EarTrumpet/DataModel/WindowsAudio/Internal/AudioPolicyConfigService.cs)。未打包 EarTrumpet 二进制文件。系统不支持时跳过该功能。
