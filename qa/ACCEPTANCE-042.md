# PodBridge 0.4.2 本机验收

日期：2026-10-27。保持 Secure Boot 开启，不重启电脑。未宣称与 MagicPods 完全等价。

## 本轮实现

- AAP 事务先正常释放精确 AirPods 音频，并要求 180 秒内的成功凭据、旧管理程序已退出；不带着活动音频直接卸载。
- 对 10:42 那次 WinUSB 从未安装的特定旧失败，核对两个完整文件 SHA256、当前 BTHUSB/oem111.inf/ibtusb/ProblemCode0、原 INF 与备份哈希、A2DP 子设备健康、临时证书不存在及 Secure Boot=1，才允许调整准备流程后的测试。旧 RebootRequired 标志原样保留；其他、损坏或新增的未恢复事务仍阻塞。
- 释放音频失败且没有修改驱动／过滤器时，仅核验原始健康状态，不强制重绑已在用的 Intel INF。
- 主机能力初始化、通知订阅及整段合法合并控制帧解析；不扫描未知载荷中的伪控制头。日志只保留公开配置及报文类型／长度计数。
- AAP 界面保存作业、请求值、设备回报、确认和恢复情况；旧成功不能解除较新的故障。旧 UI 阻塞记录归档保留，另有解决凭据。
- Windows 免提查询、启用／禁用及按耳机保存的“连接后自动禁用”。默认关闭，操作后回读；不以服务启用推断音频已连接。与 AAP 操作互斥。
- 蓝牙电源查询、开启／关闭及三个可选热键，默认不绑定。仅操作唯一 Bluetooth radio；观察实际终态。关闭后暂停本程序重连及监听，开启后恢复。
- 每副耳机自定义图片：本地选择、像素副本、独立存储、设置／弹窗共用、恢复时备份。默认继续使用 Apple 官方素材。
- 冷启动暴露的 Core Audio COM coclass 转换异常：统一通过 COM 运行时对象创建后查询接口，避免同一 MTA COM 身份被不同托管 coclass 强制转换。160 次只读并发调用，旧构建 40 次 InvalidCastException，修复后 160 次均成功；两份结果包含各自程序集哈希。
- 旧 AirPodsDesktop 保持退出，HKCU Run 精确旧启动项已备份并移除；未改源码或卸载。CIM StartupCommand 有旧快照，直接注册表确认旧值不存在、PodBridge 自启存在。

## 实机证据

| 操作 | 结果 |
|---|---|
| aap-reviewed-read-20261027-120344672.json | AAP 会话及恢复、清理成功，无重启请求；没有配置回报 |
| aap-features-read-20261027-120701813.json | 收到电量、入耳等通知；未收到麦克风／双击配置；恢复及清理成功 |
| aap-microphone-auto-20261027-120824771.json | 用户选择 Auto 后发送；writeSent=true、confirmed=false；stopped-restored，无重启请求；不能认定生效 |
| handsfree-042-read.json | 原生查询成功，HFP 已启用、WindowsConnected=true；没有翻转服务 |
| radio-042-read.json | 查询成功，State=On、Changed=false；未开关电源 |
| aap-history-review-042.json | 旧阻塞归档、恢复状态进入历史；configurationConfirmed=false 没有改为 true |

AAP 为按需短暂接管，不是常驻自签内核驱动，不更改 Secure Boot/HVCI/BCD。通道恢复不代表麦克风设置已确认。

## 验证与边界

- C# 503 项断言，含 131072 组合和 fuzz、恢复记录类型／完整性、免提按设备保存；这些测试不改变系统控制。
- Python 7 项离线测试；PowerShell 6 项恢复守卫及只读原驱动核验。
- x64 Release 编译通过。使用 MSBuild 返回的 bin/x64/Release 路径；bin/Release 是较早构建，不作这版验收依据。
- 五页、双主题、两宽度、五个滚动位置进行 WPF 渲染；演示截图与真实硬件观察分开。
- 已完成 100 张渲染；真实主界面收到 IRK 匹配的整数电量，短时只读 probe 有 6 次精确解码、0 次拒绝、errors=[]。真实 AAP 卡显示 Auto 请求与“设备尚未回报”，读取／发送入口恢复可用。
- 界面自动化检查曾触发约 12% 整机 CPU；两次调用栈热点为 WPF Automation ElementUtil/ElementProxy.Navigate。重置检查器后，保持同一可见进程的 8.05 秒采样为 0.364%（8 逻辑处理器），收起窗口的另一次 6.04 秒采样为 0.420%。这是短时观察，不是长期功耗或严格 A/B 测试。工具目录可用性检查另加缓存，执行 AAP 前仍重新核验，未据此声称 CPU 大幅下降。
- 免提实际启用／禁用及自动行为、蓝牙电源切换、自选图片全流程仍需相应验收；本轮没有为测试关闭蓝牙或禁用麦克风。
- 未完成：双击左右映射及可靠配置确认、麦克风效果与持久性、Widgets、多语言、其他型号／多设备完整支持、原版全部界面细节。

参考：[MagicPodsCore 初始化](https://github.com/steam3d/MagicPodsCore/blob/master/src/device/AapDevice.cpp)、[AAP 合并报文记录](https://github.com/BorgoGustavo/airpods-ctl/blob/master/docs/aap-protocol-notes.md)、[Windows profile 服务](https://learn.microsoft.com/en-us/windows/win32/api/bluetoothapis/nf-bluetoothapis-bluetoothsetservicestate)、[Windows radio 终态](https://learn.microsoft.com/en-us/uwp/api/windows.devices.radios.radio.setstateasync)。参考项目实测不替代本机 AirPods 2 验收。
