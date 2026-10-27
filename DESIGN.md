# PodBridge 视觉约定

用户在正常室内光线下，通过 Windows 桌面快速检查电量与调整设置。以 MagicPods 的原生设置布局为参照，采用浅色界面、230px 侧栏、8px 细边设置卡和常规按钮。

字体：Segoe UI / Microsoft YaHei UI。正文 14px，说明 12–13px，页标题 24px。设置左右布局：左标题+说明，右开关或动作；窗口低于 800px 不再收窄。

色板以 impeccable palette 的 200° 为锚：primary 约 `oklch(0.55 0.09 200)`，原生 XAML 采用 `#087E8B`；background 约 `oklch(0.97 0.006 220)`，XAML `#F3F6F8`；surface `#FFFFFF`；text `#24323D`；muted `#53636F`。状态色只用于选择、按钮与真实状态。

所有模拟排版样例在 `--qa` 显式演示模式，横幅说明非硬件读数。普通启动不注入样例。
