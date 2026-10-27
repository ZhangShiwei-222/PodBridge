using PodBridge.Protocol;

namespace PodBridge.Tests;

public static class AapCases
{
    public static void Run(Action<bool, string> check)
    {
        string container = "{cd285f52-a823-4675-9f28-c2e7d78b1189}";
        var now = DateTimeOffset.UtcNow;
        byte[] packet = Convert.FromHexString("04000400040003020149020104010001010801640401");
        bool Decode(byte[] p, out AapBatterySnapshot? reading) => AapDecoder.TryDecodeBattery(p, now, container, out reading);
        check(Decode(packet, out var parsed) && parsed?.Component02 == 73 && parsed.Component04 == 0 && parsed.CaseBattery == 100,
            "AAP 73/0/100 原始整数电量，无10%插值");
        check(parsed?.Status02 == 2 && parsed.Status04 == 1 && parsed.CaseStatus == 4 && parsed.ReceivedAt == now,
            "AAP 保留原始组件/状态/时间，无左右猜测");
        check(Decode(Convert.FromHexString("040004000400010201010001"), out var one) && one?.Component02 == 1 && one.Component04 is null,
            "AAP 单组件1%有效且其他组件缺失");
        check(Decode(Convert.FromHexString("0400040004000208013200010401630201"), out var two) && two?.CaseBattery == 50 && two.Component04 == 99,
            "AAP 二组件任意合法顺序");
        byte[] Mutate(int index, byte value) { byte[] p = (byte[])packet.Clone(); p[index] = value; return p; }
        check(!Decode(Mutate(9, 101), out var rejected) && rejected is null, "AAP 101%拒绝且输出原子清空");
        check(!Decode(Mutate(12, 2), out _), "AAP 重复组件拒绝整帧");
        check(!Decode(Mutate(7, 1), out _), "AAP 未知组件01拒绝");
        check(!Decode(Mutate(10, 3), out _), "AAP 未知状态03拒绝");
        check(!Decode(Mutate(8, 0), out _) && !Decode(Mutate(11, 0), out _), "AAP 两处固定01均严格校验");
        check(!Decode(Mutate(6, 0), out _) && !Decode(Mutate(6, 4), out _), "AAP count限1至3");
        check(!Decode(Mutate(4, 6), out _), "AAP 不将入耳包当电量");
        check(!Decode(packet[..^1], out _) && !Decode(packet.Concat(new byte[] { 0 }).ToArray(), out _), "AAP 截断与尾随垃圾拒绝");
        check(!AapDecoder.TryDecodeBattery(packet, now, "", out _) && !AapDecoder.TryDecodeBattery(packet, now, Guid.Empty.ToString(), out _),
            "AAP 缺失设备身份不发布读数");
        for (int length = 0; length < packet.Length; length++) check(!Decode(packet[..length], out _), "AAP 截断长度 " + length);
    }
}
