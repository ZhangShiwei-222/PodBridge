using System.Buffers.Binary;
using PodBridge.Services;

namespace PodBridge.Tests;

public static class OpenAapAbiCases
{
    public static void Run(Action<bool, string> check)
    {
        void U32(byte[] bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), value);
        void U64(byte[] bytes, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset, 8), value);
        byte[] Header(int size) { byte[] bytes = new byte[size]; U32(bytes, 0, (uint)size); bytes[4] = 1; bytes[6] = 2; return bytes; }
        byte[] caps = Header(60); U32(caps, 8, 4096); U32(caps, 12, 1); U32(caps, 16, 1); U32(caps, 20, 16384); U32(caps, 24, 3);
        check(OpenAapAbi.TryParseCaps(caps, out int maximum) && maximum == 4096, "C ABI CAPS 60 byte fixture admitted");
        caps[28] = 1; check(!OpenAapAbi.TryParseCaps(caps, out _), "CAPS reserved rejected"); caps[28] = 0;
        caps[6] = 1; check(!OpenAapAbi.TryParseCaps(caps, out _), "Legacy generation-less ABI rejected"); caps[6] = 2;
        U32(caps, 8, 4097); check(!OpenAapAbi.TryParseCaps(caps, out _), "CAPS unbounded SDU rejected");
        byte[] state = Header(104); U32(state, 8, 3); U64(state, 16, 7); U64(state, 24, 0x001122334455); U32(state, 32, 672); U32(state, 36, 672);
        check(OpenAapAbi.TryParseConnectedState(state, 4096, out var generation, out var input, out var output) && generation == 7 && input == 672 && output == 672, "Native pack8 state offsets");
        U64(state, 16, 0); check(!OpenAapAbi.TryParseConnectedState(state, 4096, out _, out _, out _), "Zero generation rejected"); U64(state, 16, 7);
        state[72] = 1; check(!OpenAapAbi.TryParseConnectedState(state, 4096, out _, out _, out _), "State reserved rejected"); state[72] = 0;
        U32(state, 8, 4); check(!OpenAapAbi.TryParseConnectedState(state, 4096, out _, out _, out _), "Stopping state not treated connected");
        byte[] sdu = Convert.FromHexString("040004000400010201490201");
        byte[] frame = OpenAapAbi.BuildWriteFrame(sdu, 7, 9);
        check(frame.Length == 60 && BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(16, 8)) == 9 && BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(24, 8)) == 7, "Write frame request/generation not swapped");
        check(OpenAapAbi.TryUnwrapReadFrame(frame, 7, 9, 672, out var payload) && payload!.SequenceEqual(sdu), "SDU round-trip public V2 layout");
        check(!OpenAapAbi.TryUnwrapReadFrame(frame, 8, 9, 672, out _), "Old generation rejected");
        check(!OpenAapAbi.TryUnwrapReadFrame(frame, 7, 10, 672, out _), "Wrong request ID rejected");
        check(!OpenAapAbi.TryUnwrapReadFrame(frame, 7, 9, 10, out _), "MTU-bound output enforced");
        frame[32] = 1; check(!OpenAapAbi.TryUnwrapReadFrame(frame, 7, 9, 672, out _), "Frame reserved rejected"); frame[32] = 0;
        foreach (int length in new[] { 0, 1, 4, 8, 16, 32, 47, 48, 59 }) check(!OpenAapAbi.TryUnwrapReadFrame(frame.AsSpan(0, length), 7, 9, 672, out _), "Truncated V2 frame " + length);
        var request = OpenAapAbi.BuildReadRequest(7, 9);
        check(request.Length == 48 && BinaryPrimitives.ReadUInt64LittleEndian(request.AsSpan(16, 8)) == 7 && BinaryPrimitives.ReadUInt64LittleEndian(request.AsSpan(24, 8)) == 9, "Read request uses distinct field order");
    }
}
