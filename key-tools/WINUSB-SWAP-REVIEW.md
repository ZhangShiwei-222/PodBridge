# 临时 WinUSB HCI 传输切换：审阅记录

2026-10-24。当前子任务只创建 INF/脚本、读取主机状态、验证 INF 与编译 P/Invoke；没有签名、导入证书、安装驱动、变更过滤器或重启。

## 已核对的主机状态

- 唯一允许实例：`USB\VID_8087&PID_0026\5&1AD26142&0&14`。
- 硬件 ID 包含 `USB\VID_8087&PID_0026&REV_0002` 与 `USB\VID_8087&PID_0026`。
- 原服务 `BTHUSB`，原 INF `oem111.inf`，设备局部 LowerFilters 仅 `ibtusb`，Status OK、ProblemCode 0。
- 本机 `C:/Windows/INF/oem111.inf` 为 Intel 22.00.0.2，Include `bth.inf` / Needs BTHUSB，HW段追加 `ibtusb`；没有在此脚本复制/替换 Intel SYS。
- 本机 WinUSB.SYS 的 Authenticode 为 Valid，签名者 Microsoft Windows。

## 文件与验证

`winusb-package/PodBridgeKeyUsb.inf` 使用系统 USBDevice 类，仅匹配 8087:0026，Include/Needs 系统 WinUSB 的 NT、NT.HW、NT.Services 三段，添加应用接口 GUID `{B9235EF6-1A43-4777-BC60-60F637E365FD}`。没有自定义 SYS、AddService、CopyFiles 或类过滤器。

WDK InfVerif `/w` 实际 exit 0。INF SHA-256 `1B02290A49467C18714DA41477F563170F19660884571D5C2CFF409E7B9F851A`。CAT 生成与签名由主代理处理；如果后续修改 INF，必须重建 CAT。

`Swap-BluetoothTransport.ps1` 的 PowerShell AST 解析通过，嵌入 C# Add-Type 实际编译通过；仅运行了 `-Mode Preflight`，没有调用 native Update/SetExactLowerFilters。只读结果另存 `driver-research/alternatives/winusb-readonly-preflight.json`。

## Install / Restore 边界

1. Install 需原服务/INF/过滤器完全匹配、唯一精确实例、提权 x64、INF窄化/系统Include/无自定义内核指令、CAT受信任且 `/pa /c CAT INF` 验证通过。
2. 先 `pnputil /export-driver oem111.inf`，保存唯一导出 INF、hash、完整原设备状态；不覆盖已有恢复记录。
3. 经 SetupAPI 只清除这一实例的 LowerFilters（不改全局/class），再 `UpdateDriverForPlugAndPlayDevicesW(..., INSTALLFLAG_FORCE, out reboot)`。
4. 驱动更新若报告需重启，不重启；拒绝这次免重启实验并自动尝试恢复。只有原生更新成功、无需重启、WinUSB健康且OEM包来源核验通过才报告成功。
5. Restore 先恢复该设备原 LowerFilters，强制绑定导出的原 Intel INF（遵循微软 FullInfPath 不应在系统INF目录的要求），确认 BTHUSB/oem111.inf/ProblemCode0，再保证过滤器逐项恢复。
6. 原绑定恢复成功后，核对临时 OEM INF 中本项目 Provider、型号和接口 GUID，再删除这个未使用的 metadata 包；从不使用 `/force` 删除驱动。
7. 无论 Install/Restore 都不修改 Secure Boot、HVCI、BCD、class/global filters，不读取或输出任何 Bluetooth LinkKey，也不执行重启。

WinUSB 内核镜像受微软信任，并不自动保证本地签名 metadata 包安装成功；PnP 安装签名验证与内核镜像签名是不同检查。本文件不作“必然免重启可用”的承诺。

## Intel 固件和 libusb 的未决项

Intel radio 在 cold boot 通常需厂商下载固件。当前 Windows ibtusb 已初始化设备，但换驱动时固件是否保留尚未实测，不能仅由 WinUSB service=OK 推断可用。Google Bumble 有 Intel 驱动/固件加载支持，适配具体固件仍需 HCI version/启动结果验证。

libusb 官方 Windows 文档明确建议为自定义 WinUSB 接口添加 DeviceInterfaceGUIDs；此 INF 已添加。WinUSB 同一设备不能由多个应用同时占有；窗口/诊断扫描程序不应与 Bumble 同时打开它。切换时 Windows 蓝牙会短暂不可用，需在受控的有线/非蓝牙输入条件下进行；实验后立即 Restore。

## 一手来源

- [Microsoft WinUSB installation](https://learn.microsoft.com/en-us/windows-hardware/drivers/usbcon/winusb-installation)：INF模板、Include/Needs、接口GUID。
- [Microsoft UpdateDriverForPlugAndPlayDevicesW](https://learn.microsoft.com/en-us/windows/win32/api/newdev/nf-newdev-updatedriverforplugandplaydevicesw)：强制更新、硬件ID匹配、多设备语义、reboot输出及FullInfPath位置。
- [libusb Windows backend官方文档](https://github.com/libusb/libusb/wiki/Windows)：WinUSB支持、DeviceInterfaceGUIDs、并发限制。
- [Google Bumble Intel固件讨论](https://github.com/google/bumble/discussions/652)：Intel cold boot固件及由Bumble负责固件的边界。
