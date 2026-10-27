# 仅复用已有配对的 proximity key 读取器

`extract_proximity_keys.py` 独立实现了 LibrePods 的公开握手/key-read 协议，Bumble 负责 USB HCI / Classic L2CAP；没有复制其自动配对 KeyStore。固定依赖：Python 3.12、bumble 0.0.236。文件及 API 已离线验证，AirPods 2 实机取 key 仍待验证。

来源：[LibrePods 原始工具，固定提交](https://github.com/librepods-org/librepods/blob/89356c08cea3db0b6b54792d9329d09a87cc85fa/extras/proximity_keys.py)、[Bumble Windows 文档](https://google.github.io/bumble/platforms/windows.html)、[Bumble Apache-2.0 项目](https://github.com/google/bumble)。本脚本为独立重写；随 PodBridge 按 GPL-3.0-or-later 提供。仅使用协议事实和公开 API，无上游程序源码整段复制。

## 前置条件

指定 USB 蓝牙适配器必须已按主代理的备份/恢复方案临时关联到 WinUSB。脚本本身不改驱动、不改安全策略，不自动发现或选择任意适配器。使用期间 Windows 无法通过该适配器播放蓝牙音频。`power_on()` 会进行 HCI reset 并关闭扫描/可发现；这些是临时控制器状态，恢复原 Windows 驱动时重新初始化。不会写 controller 公共地址。

必须先安全导出现有 Windows Classic LinkKey 到私有 JSON，禁止在日志/聊天中打印内容：

```json
{
  "adapterAddress": "AA:BB:CC:DD:EE:FF",
  "deviceAddress": "11:22:33:44:55:66",
  "linkKey": "00000000000000000000000000000000"
}
```

示例值不是可用密钥。`linkKeyType` 为可选整数0..8；注册表没有该元数据时可省略。HCI LinkKey Request Reply 只包含地址和16-byte key，不携带 keyType；Bumble 取key路径同样不需要它。`authenticated=False` 只表示未知元数据，没有发起新的配对。`linkKey` 按导出的原16-byte顺序，不自行倒序。

```powershell
& .\key-tools\.venv\Scripts\python.exe .\key-tools\extract_proximity_keys.py `
  --transport usb:8087:0026 `
  --device-address 11:22:33:44:55:66 `
  --link-key-file "$env:LOCALAPPDATA\PodBridgePrivate\classic-bond.json" `
  --output "$env:LOCALAPPDATA\PodBridgePrivate\proximity-keys.json" `
  --validate-only
```

VID/PID 和设备地址必须换成本机已核验的目标。`--validate-only` 不打开USB。正式执行移除此参数；不能照抄示例值。输出必须尚不存在，读取器不会覆盖旧keys。输出严格只有七字段：`version`、`deviceAddress`、`adapterAddress`、`identityKey`、`encryptionKey`、`source`、`receivedAt`；两个key均为32位hex，source固定为`authenticated-aap`。来源说明仅留本文：Bumble 0.0.236 / existing Windows Classic bond / AAP 0x31。来源标签用于追溯这次已认证Classic链路上的AAP读取，不是BLE消息具备认证标签的证明。不打印key或原始0x31响应。输出空文件先限制为当前用户和SYSTEM，再写入内容。

## 行为限制与失败语义

- 读取实际 controller BD_ADDR，必须与输入 adapterAddress 完全一致，之后才连接唯一目标地址。
- 复用且只复用现有 LinkKey，authenticate + encrypt，然后L2CAP0x1001。
- 发送16-byte固定握手，等待ack，再发送8-byte `0400040030000500`；没有云/owner key更新、重命名、ANC或其他设置命令。
- 覆盖 Classic SSP IO capability/confirmation/passkey/PIN 请求为negative reply。仅 delegate.accept=false 不足以阻止Classic SSP，故显式覆盖底层handler。拒绝收到新的LinkKey与任何KeyStore更新/删除。
- `existing-bond-rejected` 表示现有bond不被接受；`pairing-required-not-permitted` 表示控制器/耳机要求新配对，脚本已拒绝。二者均不会自动配对、清空bond或重试。无线认证失败不可凭单个错误码推定必须重配对。
- 每一步仅记录协议阶段；HCI异常只允许输出numeric code与Bumble内置canonical名称，例如`classic-connect-failed [HCI 0x04 PAGE_TIMEOUT_ERROR]`表示分页阶段失败，尚未进入LinkKey认证；`existing-bond-rejected [HCI 0x06 PIN_OR_KEY_MISSING_ERROR]`发生于已有配对认证阶段。无论何种情况均不打印exception.details、peer_address、自定义error_name或SDU。没有已知协议code的异常仍只输出类名和本地固定阶段。
- L2CAP协商默认`--mtu 672 --l2cap-mode auto`。672是本地接收MTU，不要求对端也声明相同MTU；降低它主要避免无必要的大帧配置，不能单凭MTU推定失败原因。auto先使用BASIC，仅当实际收到对端`mode=3`且固定异常`Abort on configuration - mode mismatch`时，在确认旧channel的Disconnect ack/CLOSED之后，以同一加密ACL重建ERTM一次。不会重新认证/配对或扩大AAP指令范围。`--l2cap-mode basic`和`--l2cap-mode ertm`可固定模式。
- 此协商阶段最多记录48条仅含数字/枚举的L2CAP signaling元数据：连接/configuration result/status、CID、MTU、重传模式/FCS等。错误输出允许Bumble固定的三条abort文本和已知Result枚举名，其他自定义error_name仍不输出。实现保留失败channel直到断开确认，避免Bumble原factory立即移除channel导致旧Disconnect ack无法路由。不能确认关闭则不fallback。
- 2026-10-24 第四次实机日志已确认：现有LinkKey认证及链路加密成功；PSM0x1001 Connection Response为SUCCESSFUL；本地接收MTU672获接受，对端声明接收MTU1017；对端明确要求BASIC mode0，故本次根因不是模式不匹配。其Configure Request含`FLUSH_TIMEOUT`(type0x02,len2)，Bumble0.0.236原实现将它当作UNKNOWN_OPTIONS，导致对端重复配置后断开。那次metadata尚未记录选项值，不能据此断言实机值FFFF；最新版会记录uint16以供下一次核验。
- 第五次实机读取到`FLUSH_TIMEOUT=0x001E`，对端坚持30ms。此前“仅接受FFFF”的补丁对参数方向理解错误：SIG5.2规定该参数是**请求发送方出站TX使用的非对称刷新时限**，接收它不要求本机配置相同HCI刷新时限。已纠正为接受合法`1..0xFFFF`，从传给base parser的克隆请求中剥除，并在SUCCESS响应echo原值、保存`self.peer_flush_timeout`元数据。只对非法0反提议FFFF；错误长度/重复选项拒绝。没有新增HCI flush命令。规范：[Bluetooth SIG Core 6.1 L2CAP，第5.2节](https://www.bluetooth.com/wp-content/uploads/Files/Specification/HTML/Core-61/out/en/host/logical-link-control-and-adaptation-protocol-specification.html)。完整SDU解析与key-read超时仍保护后续提取；接收方允许对方有限刷新不意味着可以接受缺失或截断key响应。离线测试覆盖真实001E（以及合法边界1、FFFE）+MTU+Basic0直接OPEN与原值echo，仍不代替实机成功。
- 输入和输出都不在仓库保存真实钥匙；API不匹配、地址不符、无效/重复/截断key字段均拒绝。只接受同一完整SDU中两个16-byte key，额外未知类型需格式正确且bounded。
- 协议操作95秒预算，清理每项最多3秒、输出ACL操作最多10秒；这些异步限制不保证能中断OS/原生库内部阻塞，主代理应再用外层120秒进程watchdog收口，超时仅终止本脚本进程，随后恢复驱动。CLI退出后主代理必须验证USB句柄已关闭并恢复原Intel驱动。

是否AirPods2/H1当前固件能返回0x31需实机验证。当前代码通过已有配对执行受限key读取，不冒充“已经读取到1%”。
