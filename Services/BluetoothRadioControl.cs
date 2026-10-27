using Windows.Devices.Radios;

namespace PodBridge.Services;

public sealed record BluetoothRadioResult(bool Success, bool Changed, string State, string Message);

/// <summary>User-triggered radio power actions only; never changes pairing,
/// drivers, security settings or other radio kinds.</summary>
public static class BluetoothRadioControl
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    public static bool OperationPending => Gate.CurrentCount == 0;
    public static async Task<BluetoothRadioResult> QueryAsync()
    {
        try
        {
            var radios = (await Radio.GetRadiosAsync()).Where(r => r.Kind == RadioKind.Bluetooth).ToArray();
            return radios.Length == 1 ? new(true, false, radios[0].State.ToString(), Label(radios[0].State))
                : new(false, false, "Unknown", radios.Length == 0 ? "Windows 未返回可控制的蓝牙适配器。" : "存在多个蓝牙适配器，请使用 Windows 蓝牙设置。" );
        }
        catch (Exception ex) { return new(false, false, "Unknown", "蓝牙状态读取失败：" + ex.GetType().Name); }
    }
    public static async Task<BluetoothRadioResult> SetAsync(bool? enabled)
    {
        if (!Gate.Wait(0)) return new(false, false, "Pending", "上一项蓝牙电源请求尚未结束。");
        // Core retains the gate even if the caller's bounded wait expires.
        var operation = SetCoreAsync(enabled);
        try { return await operation.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException) { return new(false, false, "Pending", "等待已结束，系统仍可能执行原请求；请稍后查询。"); }
    }
    private static async Task<BluetoothRadioResult> SetCoreAsync(bool? enabled)
    {
        try
        {
            var radios = (await Radio.GetRadiosAsync()).Where(r => r.Kind == RadioKind.Bluetooth).ToArray();
            if (radios.Length != 1) return new(false, false, "Unknown", "需要一个明确的蓝牙适配器，请使用 Windows 蓝牙设置。");
            var radio = radios[0];
            if (radio.State is not (RadioState.On or RadioState.Off)) return new(false, false, radio.State.ToString(), "蓝牙被硬件或系统策略禁用。");
            RadioState target = (enabled ?? radio.State != RadioState.On) ? RadioState.On : RadioState.Off;
            if (radio.State == target) return new(true, false, target.ToString(), Label(target));
            var access = await Radio.RequestAccessAsync();
            if (access != RadioAccessStatus.Allowed) return new(false, false, radio.State.ToString(), "Windows 未允许蓝牙电源控制：" + access);
            var status = await radio.SetStateAsync(target);
            if (status != RadioAccessStatus.Allowed) return new(false, false, radio.State.ToString(), "蓝牙电源请求未获允许：" + status);
            for (int i = 0; i < 16; i++)
            {
                if (radio.State == target) return new(true, true, target.ToString(), Label(target));
                await Task.Delay(250);
            }
            return new(false, false, radio.State.ToString(), "请求已接受，但尚未观察到目标蓝牙状态。");
        }
        catch (Exception ex) { return new(false, false, "Unknown", "蓝牙电源操作未完成：" + ex.GetType().Name); }
        finally { Gate.Release(); }
    }
    private static string Label(RadioState state) => state switch { RadioState.On => "蓝牙已开启", RadioState.Off => "蓝牙已关闭", RadioState.Disabled => "蓝牙被系统或硬件禁用", _ => "蓝牙状态未知" };
}
