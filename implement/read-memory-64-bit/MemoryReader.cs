using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace read_memory_64_bit;


public interface IMemoryReader
{
    ReadOnlyMemory<byte>? ReadBytes(ulong startAddress, int length);

    /// <summary>Copies consecutive readable bytes and returns the number copied, or zero if none were read.</summary>
    int ReadBytes(ulong startAddress, Span<byte> destination)
    {
        if (destination.IsEmpty || ReadBytes(startAddress, destination.Length) is not { } bytes)
            return 0;

        bytes.Span.CopyTo(destination);
        return bytes.Length;
    }
}

public class MemoryReaderFromProcessSample(
    IImmutableList<SampleMemoryRegion> memoryRegions)
    : IMemoryReader
{
    readonly ImmutableArray<SampleMemoryRegion> memoryRegionsOrderedByAddress =
        [.. memoryRegions.OrderBy(memoryRegion => memoryRegion.baseAddress)];

    public ReadOnlyMemory<byte>? ReadBytes(ulong startAddress, int length)
    {
        if (length < 0)
            return null;

        if (length is 0)
            return ReadOnlyMemory<byte>.Empty;

        var low = 0;
        var high = memoryRegionsOrderedByAddress.Length;

        while (low < high)
        {
            var middle = low + (high - low) / 2;

            if (memoryRegionsOrderedByAddress[middle].baseAddress <= startAddress)
                low = middle + 1;

            else
                high = middle;
        }

        if (low is 0 || memoryRegionsOrderedByAddress[low - 1].content is not { } content)
            return null;

        var offset = startAddress - memoryRegionsOrderedByAddress[low - 1].baseAddress;

        return
            offset < (ulong)content.Length
            ?
            content.Slice((int)offset, Math.Min(length, content.Length - (int)offset))
            :
            null;
    }

    public int ReadBytes(ulong startAddress, Span<byte> destination)
    {
        if (ReadBytes(startAddress, destination.Length) is not { } bytes)
            return 0;

        bytes.Span.CopyTo(destination);
        return bytes.Length;
    }
}

[SupportedOSPlatform("windows")]
public class MemoryReaderFromLiveProcess(int processId) : IMemoryReader, IDisposable
{
    readonly SafeProcessHandle processHandle = OpenProcess(processId);

    static SafeProcessHandle OpenProcess(int processId)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Reading memory from a live process requires Windows.");

        var handle =
            WinApi.OpenProcess(
                (int)(WinApi.ProcessAccessFlags.QueryInformation | WinApi.ProcessAccessFlags.VirtualMemoryRead),
                false,
                dwProcessId: processId);

        if (handle == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, $"OpenProcess failed for PID {processId}: {WinApi.FormatError(error)}");
        }

        return new SafeProcessHandle(handle, ownsHandle: true);
    }

    public void Dispose() => processHandle.Dispose();

    public ReadOnlyMemory<byte>? ReadBytes(ulong startAddress, int length)
    {
        if (length < 0)
            return null;

        if (length is 0)
            return ReadOnlyMemory<byte>.Empty;

        var buffer = new byte[length];
        var bytesRead = ReadBytes(startAddress, buffer.AsSpan());

        return bytesRead is 0 ? null : buffer.AsMemory(0, bytesRead);
    }

    public unsafe int ReadBytes(ulong startAddress, Span<byte> destination)
    {
        if (destination.IsEmpty)
            return 0;

        fixed (byte* buffer = destination)
        {
            var success =
                WinApi.ReadProcessMemoryIntoBuffer(
                    processHandle,
                    startAddress,
                    buffer,
                    (nuint)destination.Length,
                    out var bytesRead);

            if (!success && Marshal.GetLastWin32Error() != WinApi.ErrorPartialCopy)
                return 0;

            return bytesRead <= (nuint)destination.Length ? (int)bytesRead : 0;
        }
    }
}
