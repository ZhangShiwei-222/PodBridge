using Microsoft.Win32;

namespace PodBridge.Services;

public static class StartupRegistration
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "PodBridge";
    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.GetValue(Name) is string command && (command == Command() || command == Executable());
    }
    private static string Executable() => "\"" + (Environment.ProcessPath ?? throw new InvalidOperationException("无法确定程序路径。")) + "\"";
    private static string Command() => Executable() + " --startup";
    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        if (enabled) key.SetValue(Name, Command(), RegistryValueKind.String);
        else key.DeleteValue(Name, false);
    }
}
