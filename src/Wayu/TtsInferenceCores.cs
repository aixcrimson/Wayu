using System.Buffers.Binary;
using System.Numerics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Wayu;

// Only the two local CPU-EP inference threads share this set. Do not pin the app,
// the game, or any audio thread. Let Windows choose among every physical core.
internal readonly record struct TtsInferenceCores(nuint Mask)
{
    const int InsufficientBuffer = 122;
    internal static TtsInferenceCores Detect()
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8 || GetActiveProcessorGroupCount() != 1 ||
            !Unrestricted(out var system)) return default;
        uint size = 0;
        if (GetLogicalProcessorInformationEx(0, null, ref size) || Marshal.GetLastWin32Error() != InsufficientBuffer ||
            size is < 48 or > 65536) return default;
        byte[] data = new byte[size];
        return GetLogicalProcessorInformationEx(0, data, ref size) && size <= data.Length
            ? new(Parse(data.AsSpan(0, (int)size), system)) : default;
    }

    internal static nuint Parse(ReadOnlySpan<byte> data, nuint allowed)
    {
        nuint covered = 0, lanes = 0;
        int efficiency = -1;
        while (!data.IsEmpty)
        {
            // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX: core relationship, one x64 GROUP_AFFINITY.
            if (data.Length < 48 || BinaryPrimitives.ReadUInt32LittleEndian(data) != 0) return 0;
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            if (size < 48 || size > data.Length || BinaryPrimitives.ReadUInt16LittleEndian(data[30..]) != 1 ||
                BinaryPrimitives.ReadUInt16LittleEndian(data[40..]) != 0) return 0;
            int current = data[9];
            if (efficiency >= 0 && current != efficiency) return 0; // Leave hybrid scheduling to Windows.
            efficiency = current;
            nuint core = (nuint)BinaryPrimitives.ReadUInt64LittleEndian(data[32..]);
            if (core == 0 || (covered & core) != 0) return 0;
            covered |= core;
            lanes |= core & unchecked(0u - core);
            data = data[(int)size..];
        }
        return covered == allowed && lanes != allowed && BitOperations.PopCount((ulong)lanes) >= 2 ? lanes : 0;
    }

    internal string WorkerAffinities { get { ulong bits = (ulong)Mask; return string.Join(',', Enumerable.Range(0, IntPtr.Size * 8)
        .Where(i => (bits & (1UL << i)) != 0).Select(i => (i + 1).ToString(CultureInfo.InvariantCulture))); } } // ORT CPU IDs are one-based.

    internal Scope Enter()
    {
        if (Mask == 0 || !Unrestricted(out var system) || (Mask & system) != Mask) return default;
        return new(SetThreadAffinityMask(GetCurrentThread(), Mask));
    }

    internal readonly record struct Scope(nuint Previous) : IDisposable
    {
        public void Dispose()
        {
            if (Previous != 0 && SetThreadAffinityMask(GetCurrentThread(), Previous) == 0 &&
                GetProcessAffinityMask(GetCurrentProcess(), out var process, out _))
            {
                // The process mask may have been narrowed while Run was executing.
                nuint compatible = Previous & process;
                if (compatible != 0) SetThreadAffinityMask(GetCurrentThread(), compatible);
            }
        }
    }

    static bool Unrestricted(out nuint system)
    {
        system = 0;
        var proc = GetCurrentProcess(); var thread = GetCurrentThread();
        return GetProcessAffinityMask(proc, out var process, out system) && process == system &&
            GetThreadGroupAffinity(thread, out var t) && t.Group == 0 && t.Mask == system &&
            GetProcessDefaultCpuSets(proc, IntPtr.Zero, 0, out var pCount) && pCount == 0 &&
            GetThreadSelectedCpuSets(thread, IntPtr.Zero, 0, out var tCount) && tCount == 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GroupAffinity { internal nuint Mask; internal ushort Group, Reserved1, Reserved2, Reserved3; }
    [DllImport("kernel32")] static extern ushort GetActiveProcessorGroupCount();
    [DllImport("kernel32")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32")] static extern IntPtr GetCurrentThread();
    [DllImport("kernel32", SetLastError=true)] static extern bool GetLogicalProcessorInformationEx(
        int relationship, [Out] byte[]? buffer, ref uint size);
    [DllImport("kernel32")] static extern bool GetProcessAffinityMask(IntPtr process, out nuint mask, out nuint system);
    [DllImport("kernel32")] static extern bool GetThreadGroupAffinity(IntPtr thread, out GroupAffinity affinity);
    [DllImport("kernel32")] static extern bool GetProcessDefaultCpuSets(IntPtr process, IntPtr ids, uint size, out uint required);
    [DllImport("kernel32")] static extern bool GetThreadSelectedCpuSets(IntPtr thread, IntPtr ids, uint size, out uint required);
    [DllImport("kernel32")] static extern nuint SetThreadAffinityMask(IntPtr thread, nuint mask);
}
