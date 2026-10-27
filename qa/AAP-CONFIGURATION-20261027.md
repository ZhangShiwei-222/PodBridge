# AAP 配置：一次性用户态事务

**0.4.3 当前结果：**麦克风经用户独立核验自动→左耳→自动，左右双击下一首经用户在 Windows 实测通过。该型号仍无配置回报；原始未确认状态保留，人工核验另存结果哈希凭据。现支持按需 ApplyMicrophone 和 ApplyDoubleTap。下文属于早期探索记录，当前状态以 ACCEPTANCE-043.md 为准。

**0.4.2 后续结果：**停止旧管理程序并增加正常音频释放准备后，两次只读 AAP 会话成功，收到电量和入耳通知；用户选择 Auto 后已发送麦克风报文，但未收到匹配确认。三次均恢复原驱动并清理临时证书，无重启请求，Secure Boot=1。配置生效及双击映射仍未确认。见 ACCEPTANCE-042.md。下文的早期失败说明保留作过程证据。

日期：2026-10-27。初始阶段为只读研究、编写和离线测试；随后实际执行了一次 Read 验收，Windows 在音频释放阶段拒绝操作，未进入 AAP，也没有配置写入。原驱动、音频及 BLE 已确认正常，临时证书已清理，未重启；硬件操作已停用。详见 ACCEPTANCE-040.md，以下初始协议研究不代表实机成功。

## 当前签名路径核验

- MagicPods [官方当前页面](https://magicpods.app/magicaap/)仍列官方无正常发布签名版本及社区版本；页面说明前者需 Test Mode，后者适用范围限于 2026 年 4 月更新之前的 Windows。这不是本机内核加载实测。
- 对现有三个 SYS 文件重新调用 `Get-AuthenticodeSignature`：官方 MagicAAP 的签名人为 WDKTestCert；社区文件为 Hubei Dadi，两个结果为 UnknownError；OpenAapTransport 硬件测试包为 NotSigned。此前社区 SignTool /kp 失败及伪时间戳的证据仍见 driver-research/alternatives/signed-transport-findings.md。没有把“存在一个签名”当作可在本机 Secure Boot 加载。
- 未找到可直接替换、同时满足当前 AirPods 2／Secure Boot／无重启条件的持续 AAP 传输。这个否定结论有上述限定范围，不代表所有未来驱动均不可用。

## 可落地的另一条路线

现有 key-tools 已曾实机完成：临时将精确 Intel 蓝牙实例交给 Microsoft WinUSB，由 Bumble 复用已存在的 Windows Classic bond，完成 AAP 操作，再恢复原 Intel INF／音频子设备。该已验证传输机制可以用于**用户按需读配置或应用配置**，无需持续自编 AAP 内核驱动；但每次事务会暂时中断整台电脑该适配器上的蓝牙及耳机音频。

新增 `configure_aap.py` 复用已审阅的 `read_bond`、`guarded_types`、`open_aap_channel`：精确核对适配器与对端地址，拒绝任何新配对或 LinkKey 更新，确认加密链路、L2CAP BASIC 与握手回报；只发送固定通知订阅。它不读取／更新 proximity keys，不输出 bond 或原始 SDU。

默认只读；只有 `--microphone auto|left|right --apply` 才发送麦克风配置。执行前清空旧回报，只有发送后的匹配 11-byte AACP 回报才令 confirmed=true。单纯 send 成功、旧值碰巧相同或本地保存设置都不算确认。清理按通道、Classic 链路、USB transport 顺序有限等待，记录是否成功；包装器另负责等子进程退出、恢复 Intel 驱动和确认 Secure Boot 状态不变。

**重要边界：本机已执行 Read 尝试，但在进入 AAP 之前失败。配置读写尚未实机成功。** 即使未来 AAP 回报确认，也只能证明该会话的耳机回报值；切回 Windows 后的持久性及实际麦克风效果仍需复测。

## 协议事实与未知项

- [LibrePods 控制命令](https://github.com/librepods-org/librepods/blob/main/docs/control_commands.md)和[pabloaul 的 AACP 枚举](https://github.com/pabloaul/apple-wireshark/blob/2e9822247195fad2f79c729010308c33a29546ea/plugins/aacp/aacp_enums.lua)一致标识 Mic Mode 为控制 ID `0x01`，Automatic=`0x00`、Right=`0x01`、Left=`0x02`。
- 严格控制帧为 `04 00 04 00 09 00 [ID] [四个数据字节]`。麦克风其余三字节必须为零。
- 同一 dissector 列 Basic Double Tap=`0x04`、Double Tap Mode=`0x0C`；动作值 Siri=`1`、播放暂停=`2`、下一首=`3`、上一首=`4`、关闭=`127`。目前没有充分证据确认 `0x0C` 两槽左右顺序及本机 AirPods 2 的写入要求，因此本轮只观察 FirstTapSlot／SecondTapSlot，**不生成左右双击写入**，也不把未验证的槽显示成左／右。
- 原始较早的[协议研究](https://github.com/tyalie/AAP-Protocol-Defintion)本地只读克隆包含麦克风 Auto 的发送样例，与上述帧一致；其样例设备为 AirPods Pro，不能当作 AirPods 2 实测。

## 软件接口

- `Protocol/AapConfiguration.cs`：麦克风编码、严格公共配置帧解码、已知动作枚举；没有通用任意配置写接口。
- `Services/AapConfigurationService.cs`：解析一次性包装器结果，Read 成功不要求写确认；Apply 必须同时满足驱动恢复、complete 阶段、协议成功、匹配的请求／回报和双方 confirmed。未知或格式不对的数据不当成默认设置。
- `key-tools/configure_aap.py`：只负责已切到 WinUSB 后的协议；driver ownership／证书／恢复由独立包装器负责。
- `key-tools/Invoke-AapConfiguration.ps1`：默认 Plan。Read／ApplyMicrophone 需要明确蓝牙中断选项和管理员运行；后续执行过一次 Read，失败细节见 ACCEPTANCE-040.md，未执行 ApplyMicrophone。

## 验证

- Python 6 项离线测试：格式边界、默认只读、发送后回报确认、旧回报不算确认、上下文失效拒写等；无真实 USB／蓝牙动作。
- `Tests/AapConfigurationCases.cs` 18 项：独立固定帧、非法值／保留字节、读取值、事务结果误报防护、未恢复／未确认不成功、Read 与写确认分开。
- 主项目 Release 编译通过，0 警告，0 错误。整体测试入口由主代理接入并最终核验。
