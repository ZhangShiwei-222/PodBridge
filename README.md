# PodBridge

Windows 上的 AirPods 助手。当前版本 **1.4.1**，主要以 AirPods 2 完成本机验证。

## 下载与运行

从 [Releases](https://github.com/ZhangShiwei-222/PodBridge/releases) 下载 `PodBridge-1.4.1-win-x64.exe`，双击运行。单文件内置 .NET/WPF 运行库、动画与使用指南，适用于 Windows 10/11 x64。

主窗口左下角可直接切换“开机自启动”，与首选项中的同名开关同步。关闭主窗口后继续在托盘运行。同一时间只运行一个实例。

安装版请下载 [PodBridge-1.4.1-Setup-x64.exe](https://github.com/ZhangShiwei-222/PodBridge/releases/download/v1.4.1/PodBridge-1.4.1-Setup-x64.exe)。升级时先退出旧程序，选原安装目录。应用和安装包未做代码签名，可核对发布页提供的 SHA-256。更多改动见 [更新记录](CHANGELOG.md)。

## 已实现

- 新增「耳机省电」。已绑定身份的耳机保留开盖快连，归仓合盖或没有新广播时不反复重连。默认关闭静音保活，升级时保留此前主动开启保活的选择。另可勾选「双耳摘下 5 秒后暂停播放」，只在同一播放器、耳机输出和双耳摘下状态都确认时尝试暂停。实际续航变化尚未实测。
- 「电池与续航」显示近 3 小时、24 小时或 7 天的电量图，统计佩戴时间和每小时耗电，比较最近两周的满电续航估算。旧版记录缺少佩戴状态，只用于电量图。
- 充电完成、单耳充电异常和双耳耗电差异提醒可分别关闭。依赖已识别的精细电量，收到新数据时才判断。
- 稳定连接后使用 Windows 设备变化通知和定时复查，减少重复查询。

- 开盖预连接，取出后继续当前请求。分别记录音频端点可用、默认输出切换和播放信号时间。
- 托盘启动按需加载控制中心。右键可暂停自动连接 15 分钟或 1 小时，锁屏时暂停主动重连。
- 双耳入盒时可恢复原输出，单耳换边时保持播放。Windows 11 可针对仍在旧输出播放的浏览器和部分播放器尝试修复应用音频路由。保留手动指定的应用输出，实际效果取决于播放器与系统版本。

- 单击托盘查看电量、连接或断开耳机、切换入耳检测。点击外部或按 Esc 收起。右键菜单保留声音输出与音量工具。
- 每副耳机可独立选择电脑优先、智能连接或手动连接。智能模式连续失败三次后暂停后台请求。
- 低电量分级提醒、充电仓单独提醒和最近电量。预计续航需要连续放电样本。
- 支持与诊断页面可检查正式版本，下载并验证安装包，手动完成安装。

- 电量托盘、左右耳与充电盒电量、主题和弹窗设置。
- 开盖弹窗、自动尝试连接、音频输出切换及合盖收起；AirPods 2 已完成实机测试。
- 自动入耳检测与摘耳暂停/恢复、音量和音频输出相关设置。
- 热键、通知及设备行为设置。
- 麦克风模式与左右耳双击配置的 AAP 原型；实机验证过自动麦克风和双击下一首。

## 开机恢复

设置和受保护电量密钥统一位于 %USERPROFILE%\.podbridge，升级自动复制旧数据并保留原文件。已在脱离开发宿主的 Windows 普通登录环境验证数据一致、开盖弹窗和自动连接；尚未完成一次新的整机冷启动。详见 [验收记录](qa/BOOT-DATA-049.md)。

## 使用边界

- **1% 是耳机上报的电量分辨率，不是电芯容量测量精度。** 精细电量依赖对应耳机的广播密钥。发布包不含作者的配对记录、广播密钥或个人配置；其他电脑需要单独完成初始化，不能保证直接获得 1% 数据。
- 日常电量和自动连接不需要加载本项目的内核驱动。已验证环境保持 Secure Boot 开启。
- AAP 配置仍是本机实验工具路线：需要独立的本地工具、对应配对资料与管理员确认，操作会短暂中断蓝牙后恢复。单文件 EXE 不包含完整的通用 AAP 初始化工具。
- `driver-build` 是未部署的驱动原型，不是已签名的正式驱动。
- 这不是 MagicPods 官方产品，功能和界面尚未完全等价；其他机型、新机配对、通知及部分进阶交互仍有未完成的验收。详见 [功能进度](qa/PARITY-MATRIX.md)。

## 从源码构建

需要 Windows、.NET 8 SDK 与 Windows SDK 对应构建支持：

```powershell
dotnet publish PodBridge.csproj -p:PublishProfile=SingleFile -p:Platform=x64
```

产物位于 dist/single-file/PodBridge.exe。构建安装程序时，将其复制为 dist/PodBridge-1.4.1-win-x64.exe，再运行 Installer/Build.ps1。

策略与解码测试：

```powershell
dotnet build Tests/PodBridge.Tests.csproj -c Release -p:Platform=x64
& './Tests/bin/x64/Release/net8.0-windows10.0.19041.0/PodBridge.Tests.exe'
```

[使用指南](GUIDE.md) · [单文件验证](qa/SINGLE-FILE-045.md) · [开发记录](CHANGELOG.md)

## 许可与来源

项目代码按 GPL-3.0-or-later 提供，见 [LICENSE](LICENSE)。第三方代码与素材说明见 [THIRD_PARTY.md](THIRD_PARTY.md)。Apple 产品图和动画的版权属于 Apple，不在本项目 GPL 代码许可范围内。MagicPods、MagicAAP、AirPods 等名称属于各自权利人。