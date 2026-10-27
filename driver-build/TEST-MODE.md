# 本机 AirPods 2 驱动测试：重启后接续

> 2026-10-24 用户最新约束：Secure Boot 在 BIOS 中为灰色，用户已返回 Windows，不愿再关机或重进 BIOS。停止要求用户重启/拍 BIOS 照片；当前保持 Secure Boot 开启。下文保留为历史测试准备说明，不构成继续执行 EnableBoot、安装或重启的授权。本次 Windows 只读检查仍无 AAP 绑定驱动，也无 AirPods PnP 电量属性；尚未找到可用的免重启 1% 电量路线。测试证书仍保留，未改变其信任状态。

用户已明确授权在这台电脑配置测试模式并验证，授权来自当前会话的部署路线选择。无需再次询问相同权限；固件界面的操作仍需用户完成。

## 已完成

- 本机为 TIMI / Redmi G，Windows 11 x64；UEFI Secure Boot 当前开启。
- 管理员只读检查：C: FullyDecrypted，ProtectionStatus Off，EncryptionPercentage 0。未更改磁盘加密。
- 运行时 Code Integrity options=57345，testSigningActive=false，hvciEnabled=false。
- 独立驱动通过 WDK 编译和静态分析；未签名样本与测试签名包分别保留，不混用。
- 测试包：`D:/AI/codex/PodBridge/driver-build/test-signed`，SYS/CAT 均已测试签名并验证。
- 公共证书 thumbprint `370619054DA4350ECA65913EA1D0C7E7791691CE`，仅此证书已导入 LocalMachine/Root 与 LocalMachine/TrustedPublisher。该阶段已由管理员运行成功，备份原状态在 `qa/test-mode-state.json`。没有导出私钥；签名后的临时 CurrentUser/My 私钥与证书已删除。
- SignTool `/pa` 已验证 SYS 嵌入签名、SYS/INF 的目录签名。它表示这个测试包的身份和完整性有效，不表示生产微软签名。
- 还未配置 BCD TESTSIGNING；未重启、未安装、未加载驱动；没有真实 AAP 1% 电量证据。

## 用户需完成的固件操作

保存正在编辑的文件。在 Windows 设置 → 系统 → 恢复 → 高级启动，选择“立即重新启动”。进入“疑难解答 → 高级选项 → UEFI 固件设置”，在固件中将 Secure Boot 设为 Disabled，保存并进入 Windows。不要切换启动模式、清除安全启动密钥、修改 TPM 或其他 BIOS 参数。

固件各版本菜单不同，不能仅凭机器名称猜确切位置。若看到不确定的菜单，保留原状态并把该页面拍照发回。管理员预检已确认目前系统盘未加密，但返回后仍应复核状态是否变化。

## 返回 Windows 后继续

先确认 Secure Boot=false，再在管理员 PowerShell 执行（或双击 `Enable-TestMode.cmd`，它会请求 UAC）：

```powershell
& 'D:\AI\codex\PodBridge\driver-build\Prepare-TestMode.ps1' -Mode EnableBoot
```

脚本验证精确证书与文件 hash，拒绝 Secure Boot 仍开启或磁盘加密状态变化；只设置当前 Windows 启动项 TESTSIGNING，不自动重启或安装驱动。成功后需再重启 Windows 一次。

第二次重启后，主代理应先通过 `Get-CodeIntegrityState.ps1` 的 NtQuerySystemInformation 查询证实 **运行时** testSigningActive=true。只检查 bcdedit 配置不足以证明生效。然后管理员运行：

```powershell
& 'D:\AI\codex\PodBridge\driver-build\Deploy-Driver.ps1' -Mode Preflight -SigningMode Test -PackagePath 'D:\AI\codex\PodBridge\driver-build\test-signed'
& 'D:\AI\codex\PodBridge\driver-build\Deploy-Driver.ps1' -Mode Install -SigningMode Test -PackagePath 'D:\AI\codex\PodBridge\driver-build\test-signed'
```

Test 分支使用微软测试签名文档要求的 SignTool `/pa`，并额外要求运行时 TESTSIGNING、Secure Boot=false、SYS 嵌入签名匹配本次证书、精确型号 INF、管理员 ACL、唯一且未绑定其他驱动的 AAP 服务和三文件 hash 一致。生产分支仍使用 `/kp`。Install 从未在当前会话执行。

安装只允许这副 AirPods 2 的 AAP 服务；PnP 返回值与实际 INF/Service 都须确认。成功后用管理员权限启动 PodBridge（硬件测试 ACL 要求），选择这副耳机并点“启动精确监听”。保留真实 SDU 及时间/容器证据；左右组件需要实物校准。验收包括持续整数电量、停止/取消、重连和睡眠恢复。若发生安装或加载错误，先读 SetupAPI/CodeIntegrity 日志，不盲目修改内核签名策略。

## 恢复

若安装过驱动，先退出 PodBridge，再按 `driver-deployment.json` 精确回滚：

```powershell
& 'D:\AI\codex\PodBridge\driver-build\Deploy-Driver.ps1' -Mode Rollback
& 'D:\AI\codex\PodBridge\driver-build\Prepare-TestMode.ps1' -Mode Restore
```

未安装驱动时可直接 Restore。它仅恢复记录中的 TESTSIGNING 配置，并移除本次新增的精确测试证书，保留之前就存在的证书。之后重启，手动在 UEFI 恢复 Secure Boot=Enabled。脚本不会修改 BIOS、关闭 HVCI 或移除其他安全策略。

参考：[测试签名校验](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/verifying-the-test-signature)、[测试模式与 Secure Boot](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/the-testsigning-boot-configuration-option)。内核运行时结构和选项位已与本机 Microsoft SDK `winternl.h` 核对。
