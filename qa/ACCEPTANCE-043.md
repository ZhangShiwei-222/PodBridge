# PodBridge 0.4.3 本机验收

日期：2026-10-27。Secure Boot 保持开启，不重启电脑。目标设备为本机已配对的 AirPods 2；其他机型和其他电脑不能套用本机通过结论。

## 已验证的硬件结果

1. 用户先在 iPhone 读取麦克风为“自动切换 AirPods”。Windows 发送固定左耳后，用户读取为“始终使用左耳”；Windows 再发送自动后，用户读取恢复为“自动切换 AirPods”。最终保持自动模式。
2. Windows 发送双击 NEXT/NEXT 后，用户在 Windows Apple Music 环境分别双击两耳，明确反馈“左右双击都能下一首”。该相同动作组合不依赖左右线协议槽位顺序；不同动作的左右映射仍待实物校准。
3. 两种配置事务均未收到设置的直接 AAP 回报。保留原始 success=false、confirmed=false，不将人工核验改写成设备回报。原始作业及独立用户观察、带结果哈希的核验凭据分别保存。
4. 本轮事务恢复原 Intel BTHUSB / oem111.inf / ibtusb，ProblemCode=0，临时证书和包已清理，Secure Boot=1，没有重启请求。正常程序恢复后日志记录 16:07:45 自动连接并切换默认输出，端点确认耗时 41ms；这只是该次已可用端点的确认耗时，不是通用连接时间保证。

公开证据：

- `aap-microphone-left-verification-20261027-140540734.json` 与 `microphone-left-user-observation.json`。
- `aap-microphone-restore-auto-20261027-140901185.json` 与 `microphone-auto-user-observation.json`；`microphone-verification-current.json` 的 restorePending=false。
- `aap-double-tap-next-20261027-160237290.json` 与 `tap-next-user-observation.json`。
- 当前用户数据目录中 `aap-mic-physical-check.json`、`aap-tap-physical-check.json` 指向对应原始结果 SHA256；不可据此声称设备每次连接都会主动回报配置。

## 功能和界面

- AAP 麦克风、左右双击、状态分为三个原生设置卡；每副耳机独立保存选择。
- 区分设备回报、已发送待实测、经 iPhone 核验及实际双击测试。核验需明确人工反馈，必须匹配原始作业、目标、动作和结果哈希。
- 左右不同动作可交换槽位后重试，重新写入后必须重新核验；相同动作的测试不证明槽位左右顺序。
- AirPods 2 无独立三击配置。没有加入无法真实触发的“三击上一首”开关。
- 通用设置增加切换其他默认输出时淡化托盘的可选项，默认关闭。使用实际默认输出容器，不按设备名猜测；状态未知时保持清晰。图标合成后统一应用透明度，充电和低电标记不会因图形重叠变得更亮。

## 验证

- C# 548 项断言；解码器另覆盖 131072 组合及畸形／fuzz 载荷。包括双击确认的发送标志、严格回报值和保留字节、不把原始两槽回报当成左右校准、每设备设置、核验错目标／过期拒绝，以及实际托盘像素透明度。
- Python 10 项离线会话测试；PowerShell 6 项恢复守卫和只读原驱动核验。测试本身不控制系统。
- x64 Release / win-x64 发布，编译零警告零错误。实际 WPF 100 张页面截图，覆盖五页、浅深两主题、800/1000 宽、五个滚动位置；人工读图检查新增设置及窄窗口。普通启动实际窗口显示麦克风 iPhone 核验记录及活动音频连接。
- UI 检查后关闭检查器，不将其 UI Automation 轮询造成的 CPU 开销计入产品常驻表现。

## 尚未完成

不同双击动作的左右槽位实物校准、Windows Widgets/Live Tiles、多语言、多副耳机同时控制、其余型号完整支持、全部原版界面细节、串流扬声器自动静音细节和独立更新服务。其他已接入功能的实物覆盖见 PARITY-MATRIX.md。本版不能称完整复刻。
