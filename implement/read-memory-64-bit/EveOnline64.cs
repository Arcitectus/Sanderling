using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace read_memory_64_bit;


public partial class EveOnline64
{
    [SupportedOSPlatform("windows")]
    static public IImmutableList<ulong> EnumeratePossibleAddressesForUIRootObjectsFromProcessId(int processId)
    {
        using var memoryReader = new MemoryReaderFromLiveProcess(processId);

        var (committedMemoryRegions, _) = ReadCommittedMemoryRegionsWithoutContentFromProcessId(processId);

        return EnumeratePossibleAddressesForUIRootObjects(committedMemoryRegions, memoryReader);
    }

    [SupportedOSPlatform("windows")]
    static public (IImmutableList<SampleMemoryRegion> memoryRegions, IImmutableList<string> logEntries)
        ReadCommittedMemoryRegionsWithContentFromProcessId(int processId) =>
        ReadCommittedMemoryRegionsFromProcessId(processId, readContent: true);

    [SupportedOSPlatform("windows")]
    static public (IImmutableList<(ulong baseAddress, ulong length)> memoryRegions, IImmutableList<string> logEntries)
        ReadCommittedMemoryRegionsWithoutContentFromProcessId(int processId)
    {
        var genericResult = ReadCommittedMemoryRegionsFromProcessId(processId, readContent: false);

        var memoryRegions =
            genericResult.memoryRegions
            .Select(memoryRegion => (baseAddress: memoryRegion.baseAddress, length: memoryRegion.length))
            .ToImmutableList();

        return (memoryRegions, genericResult.logEntries);
    }

    [SupportedOSPlatform("windows")]
    static public (IImmutableList<SampleMemoryRegion> memoryRegions, IImmutableList<string> logEntries)
        ReadCommittedMemoryRegionsFromProcessId(
        int processId,
        bool readContent)
    {
        var (memoryRegions, logEntries, _) =
            ReadCommittedMemoryRegionsWithDiagnostics(processId, readContent);

        return (memoryRegions, logEntries);
    }

    [SupportedOSPlatform("windows")]
    internal static (IImmutableList<SampleMemoryRegion> memoryRegions, IImmutableList<string> logEntries, string firstError)
        ReadCommittedMemoryRegionsWithDiagnostics(int processId, bool readContent)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Capturing process memory requires Windows.");

        var logEntries = new List<string>();
        var committedRegions = new List<SampleMemoryRegion>();
        string firstError = null;

        void LogError(string message)
        {
            var entry = $"ERROR: PID {processId}: {message}";
            logEntries.Add(entry);
            firstError ??= entry;
        }

        const WinApi.ProcessAccessFlags access =
            WinApi.ProcessAccessFlags.QueryInformation | WinApi.ProcessAccessFlags.VirtualMemoryRead;

        logEntries.Add(
            $"Reading from process {processId} (capture architecture: {RuntimeInformation.ProcessArchitecture}).");

        var processHandle = WinApi.OpenProcess((int)access, false, dwProcessId: processId);

        if (processHandle == IntPtr.Zero)
        {
            var errorCode = Marshal.GetLastWin32Error();
            LogError($"OpenProcess failed (requested access: {access}): {WinApi.FormatError(errorCode)}");
            return ([], logEntries.ToImmutableList(), firstError);
        }

        try
        {
            ulong address = 0;
            var infoSize = (nuint)Marshal.SizeOf<WinApi.MEMORY_BASIC_INFORMATION64>();

            while (true)
            {
                var result = WinApi.VirtualQueryEx(processHandle, (IntPtr)address, out var region, infoSize);

                if (result == 0)
                {
                    var errorCode = Marshal.GetLastWin32Error();

                    // Above the target's highest accessible address, VirtualQueryEx returns ERROR_INVALID_PARAMETER.
                    if (address != 0 && errorCode == WinApi.ErrorInvalidParameter)
                    {
                        if (!WinApi.GetExitCodeProcess(processHandle, out var exitCode))
                        {
                            var exitCodeError = Marshal.GetLastWin32Error();

                            LogError(
                                $"VirtualQueryEx failed at 0x{address:X} ({WinApi.FormatError(errorCode)}). " +
                                $"Could not check whether the process exited: GetExitCodeProcess failed: {WinApi.FormatError(exitCodeError)}");
                        }
                        else if (exitCode != WinApi.StillActive)
                        {
                            LogError(
                                $"VirtualQueryEx failed at 0x{address:X} ({WinApi.FormatError(errorCode)}). " +
                                $"The process exited with code {exitCode} (0x{exitCode:X}).");
                        }
                        else
                        {
                            logEntries.Add(
                                $"Reached the end of the address space at 0x{address:X} " +
                                $"(VirtualQueryEx: {WinApi.FormatError(errorCode)}).");
                        }
                    }
                    else
                    {
                        LogError($"VirtualQueryEx failed at 0x{address:X}: {WinApi.FormatError(errorCode)}");
                    }

                    break;
                }

                if (result != infoSize)
                {
                    LogError($"VirtualQueryEx at 0x{address:X} returned {result} bytes; expected {infoSize}.");
                    break;
                }

                if (region.BaseAddress > address ||
                    region.RegionSize > ulong.MaxValue - region.BaseAddress ||
                    region.BaseAddress + region.RegionSize <= address)
                {
                    LogError(
                        $"VirtualQueryEx at 0x{address:X} returned an invalid region: " +
                        $"base 0x{region.BaseAddress:X}, size {region.RegionSize} bytes.");

                    break;
                }

                address = region.BaseAddress + region.RegionSize;
                var regionProtection = (WinApi.MemoryInformationProtection)region.Protect;

                logEntries.Add(
                    $"0x{region.BaseAddress:X}-0x{address - 1:X} : {region.RegionSize}" +
                    $" bytes result={result}, state={(WinApi.MemoryInformationState)region.State}" +
                    $", type={(WinApi.MemoryInformationType)region.Type}, protection={regionProtection}");

                if (region.State != (int)WinApi.MemoryInformationState.MEM_COMMIT)
                    continue;

                var matchingFlagsToSkip =
                    regionProtection &
                    (WinApi.MemoryInformationProtection.PAGE_GUARD |
                    WinApi.MemoryInformationProtection.PAGE_NOACCESS);

                if (matchingFlagsToSkip != 0)
                {
                    logEntries.Add(
                        $"Skipping region beginning at 0x{region.BaseAddress:X} as it has flags {matchingFlagsToSkip}.");

                    continue;
                }

                if (!readContent)
                {
                    committedRegions.Add(new SampleMemoryRegion(region.BaseAddress, region.RegionSize, content: null));
                    continue;
                }

                if (region.RegionSize > (ulong)Array.MaxLength)
                {
                    LogError(
                        $"Cannot read region at 0x{region.BaseAddress:X}: {region.RegionSize} bytes " +
                        $"exceeds the capture buffer limit of {Array.MaxLength} bytes.");

                    continue;
                }

                var buffer = new byte[(int)region.RegionSize];
                UIntPtr bytesRead = UIntPtr.Zero;

                var success =
                    WinApi.ReadProcessMemory(
                        processHandle,
                        region.BaseAddress,
                        buffer,
                        (UIntPtr)buffer.Length,
                        ref bytesRead);

                var readError = success ? 0 : Marshal.GetLastWin32Error();
                var bytesCopied = bytesRead.ToUInt64();

                if (!success || bytesCopied != region.RegionSize)
                {
                    var resultDetails = success ? "returned an unexpected byte count" : "failed";
                    var nativeError = success ? "." : $": {WinApi.FormatError(readError)}";

                    LogError(
                        $"ReadProcessMemory at 0x{region.BaseAddress:X} {resultDetails} " +
                        $"(read {bytesCopied} of {region.RegionSize} bytes){nativeError}");
                }

                if (bytesCopied > 0 && bytesCopied <= region.RegionSize)
                {
                    committedRegions.Add(
                        new SampleMemoryRegion(region.BaseAddress, bytesCopied, buffer.AsMemory(0, (int)bytesCopied)));
                }
            }
        }
        finally
        {
            if (!WinApi.CloseHandle(processHandle))
            {
                var errorCode = Marshal.GetLastWin32Error();
                LogError($"CloseHandle failed for the process handle: {WinApi.FormatError(errorCode)}");
            }
        }

        if (readContent && committedRegions.Count == 0 && firstError is null)
            LogError("No readable committed memory was captured.");

        logEntries.Add(
            $"Found {committedRegions.Count} committed regions with a total size of " +
            $"{committedRegions.Select(region => (long)region.length).Sum()}.");

        return (committedRegions.ToImmutableList(), logEntries.ToImmutableList(), firstError);
    }

    static public IImmutableList<ulong> EnumeratePossibleAddressesForUIRootObjects(
        IEnumerable<(ulong baseAddress, ulong length)> memoryRegions,
        IMemoryReader memoryReader)
    {
        var memoryRegionsOrderedByAddress =
            memoryRegions
            .OrderBy(memoryRegion => memoryRegion.baseAddress)
            .ToArray();

        const int bufferSize = 1024 * 1024;
        // Keep enough lookahead to check a candidate whose header straddles two reads.
        const int lookahead = 4 * sizeof(ulong);
        const int stride = bufferSize - lookahead;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);

        try
        {
            var metatypes = Scan(candidateTypes: null, "type"u8).ToHashSet();
            var rootTypes = Scan(metatypes, "UIRoot"u8).ToHashSet();
            return Scan(rootTypes, []).ToImmutableList();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        List<ulong> Scan(HashSet<ulong> candidateTypes, ReadOnlySpan<byte> typeName)
        {
            var candidates = new List<ulong>();

            if (candidateTypes?.Count is 0)
                return candidates;

            var minType = candidateTypes?.Min() ?? 0;
            var maxType = candidateTypes?.Max() ?? 0;
            Span<byte> nameBuffer = stackalloc byte[typeName.Length + 1];

            foreach (var (baseAddress, length) in memoryRegionsOrderedByAddress)
            {
                if (length <= lookahead || length - 1 > ulong.MaxValue - baseAddress)
                    continue;

                for (ulong offset = 0; offset < length - lookahead;)
                {
                    var startAddress = baseAddress + offset;
                    var requested = (int)Math.Min((ulong)bufferSize, length - offset);
                    var bytesRead = memoryReader.ReadBytes(startAddress, buffer.AsSpan(0, requested));
                    var chunk = buffer.AsSpan(0, bytesRead);
                    var candidateBytes = bytesRead / sizeof(ulong) * sizeof(ulong) - lookahead;

                    for (int index = 0; index < candidateBytes; index += sizeof(ulong))
                    {
                        var typeAddress = BinaryPrimitives.ReadUInt64LittleEndian(chunk[(index + 8)..]);
                        var candidateAddress = startAddress + (ulong)index;

                        if (candidateTypes is null
                        ?
                        typeAddress != candidateAddress
                        :
                        typeAddress < minType || maxType < typeAddress || !candidateTypes.Contains(typeAddress))
                        {
                            continue;
                        }

                        if (!typeName.IsEmpty)
                        {
                            var nameAddress = BinaryPrimitives.ReadUInt64LittleEndian(chunk[(index + 24)..]);
                            var nameLength = memoryReader.ReadBytes(nameAddress, nameBuffer);

                            if (nameLength != nameBuffer.Length || nameBuffer[typeName.Length] != 0 ||
                                !nameBuffer[..typeName.Length].SequenceEqual(typeName))
                            {
                                continue;
                            }
                        }

                        candidates.Add(candidateAddress);
                    }

                    offset += (ulong)Math.Min(stride, requested);
                }
            }

            return candidates;
        }
    }

    static readonly ImmutableHashSet<string> DictEntriesOfInterestKeys =
        ImmutableHashSet.Create(
            "_top",
            "_left",
            "_width",
            "_height",
            "_displayX",
            "_displayY",
            "_displayHeight",
            "_displayWidth",
            "_name",
            "_text",
            "_setText",
            "children",
            "texturePath",
            "_bgTexturePath",
            "_hint",
            "_display",

            //  HPGauges
            "lastShield",
            "lastArmor",
            "lastStructure",

            //  Found in "ShipHudSpriteGauge"
            "_lastValue",

            //  Found in "ModuleButton"
            "ramp_active",
            "end",
            "endTime",

            //  Found in the Transforms contained in "ShipModuleButtonRamps"
            "_rotation",

            //  Found under OverviewEntry in Sprite named "iconSprite"
            "_color",

            //  Found in "SE_TextlineCore"
            "_sr",

            //  Found in "_sr" Bunch
            "htmlstr",

            // Module button info
            "autoreload", // int
            "activationTimer", // ???
            "moduleButtonHint", // ???
            "isDeactivating", // bool
            "autorepeat", // long
            "online", // bool
            "quantity", // int
            "moduleinfo",
            "_pickRadius",

            // in Icon, might be useful for ButtonModule
            "itemID",
            "typeID",

            // 2023-01-03 Sample with PhotonUI: process-sample-ebdfff96e7.zip
            "_texturePath",
            "_opacity",
            "_bgColor",
            "isExpanded",

            // Planetary Industry
            "isSelected",

            // Industry
            "_isSelected",
            "isDisabled",

            // chat channels
            "displayName",
            "charid",

            // overview entry things
            "flagStateOwnerHint",
            "flagStateHint",

            // Overview Tabs
            "_selected",

            // Market Orders
            "_direction",

            // Autopilot
            "lawless",
            "solarSystemID",
            "destinationID",
            "markerType",
            "numJumps"
            );

    static object ReadingFromPythonType_unicode(ulong address, IMemoryReader memoryReader, string existing)
    {
        Span<byte> header = stackalloc byte[0x20];

        if (memoryReader.ReadBytes(address, header) != header.Length)
            return "Failed to read python object memory.";

        var unicode_string_length = BinaryPrimitives.ReadUInt64LittleEndian(header[0x10..]);

        if (0x1000 < unicode_string_length)
            return "String too long.";

        return
            ReadStringBytes(
                memoryReader,
                BinaryPrimitives.ReadUInt64LittleEndian(header[0x18..]),
                (int)unicode_string_length * 2,
                System.Text.Encoding.Unicode,
                existing);
    }

    sealed record LargeInteger(long @int, int int_low32);

    static object ReadingFromPythonType_int(ulong address, IMemoryReader memoryReader, object existing)
    {
        Span<byte> header = stackalloc byte[0x18];

        if (memoryReader.ReadBytes(address, header) != header.Length)
            return "Failed to read int object memory.";

        var value = BinaryPrimitives.ReadInt64LittleEndian(header[0x10..]);

        var asInt32 = (int)value;

        if (asInt32 == value)
            return existing is int previous && previous == asInt32 ? existing : asInt32;

        return existing is LargeInteger large && large.@int == value ? large : new LargeInteger(value, asInt32);
    }

    static object ReadingFromPythonType_bool(ulong address, IMemoryReader memoryReader, object existing)
    {
        Span<byte> header = stackalloc byte[0x18];

        if (memoryReader.ReadBytes(address, header) != header.Length)
            return "Failed to read python object memory.";

        var value = BinaryPrimitives.ReadInt64LittleEndian(header[0x10..]) != 0;
        return existing is bool previous && previous == value ? existing : value;
    }

    sealed record ColorPercent(int? aPercent, int? rPercent, int? gPercent, int? bPercent);

    static object ReadingFromPythonType_PyColor(ulong address, TreeReader reader, ColorPercent existing)
    {
        Span<byte> header = stackalloc byte[0x18];

        if (reader.MemoryReader.ReadBytes(address, header) != header.Length)
            return "Failed to read pyColorObjectMemory.";

        var dictionaryAddress = BinaryPrimitives.ReadUInt64LittleEndian(header[0x10..]);

        var dictionaryEntries = reader.GetDictionaryEntriesWithStringKeys(dictionaryAddress);

        if (dictionaryEntries is null)
            return "Failed to read dictionary entries.";

        int? readValuePercentFromDictEntryKey(string dictEntryKey)
        {
            if (!dictionaryEntries.TryGetValue(dictEntryKey, out var valueAddress))
                return null;

            var valueAsFloat = ReadPythonFloatObjectValue(valueAddress, reader.MemoryReader);

            if (!valueAsFloat.HasValue)
                return null;

            return (int)(valueAsFloat.Value * 100);
        }

        var a = readValuePercentFromDictEntryKey("_a");
        var r = readValuePercentFromDictEntryKey("_r");
        var g = readValuePercentFromDictEntryKey("_g");
        var b = readValuePercentFromDictEntryKey("_b");

        return
            existing is not null && existing.aPercent == a && existing.rPercent == r &&
            existing.gPercent == g && existing.bPercent == b
            ?
            existing
            :
            new ColorPercent(a, r, g, b);
    }

    static object ReadingFromPythonType_Bunch(ulong address, TreeReader reader, UITreeNode.Bunch existing)
    {
        var dictionaryEntries = reader.GetDictionaryEntriesWithStringKeys(address);

        if (dictionaryEntries is null)
            return "Failed to read dictionary entries.";

        Dictionary<string, object> entriesOfInterest = null;

        foreach (var entry in dictionaryEntries)
        {
            if (!DictEntriesOfInterestKeys.Contains(entry.Key))
            {
                continue;
            }

            (entriesOfInterest ??= new()).Add(entry.Key, reader.GetDictEntryValueRepresentation(entry.Value));
        }

        if (entriesOfInterest is null)
            return UITreeNode.Bunch.Empty;

        var element =
            System.Text.Json.JsonSerializer.SerializeToElement(entriesOfInterest, MemoryReadingSerialization.Options);

        return
            existing is not null && UITreeNode.Bunch.EntriesEqual(existing.entriesOfInterest, element)
            ?
            existing
            :
            new UITreeNode.Bunch(element);
    }

    static object ReadingFromPythonType_Link(ulong address, TreeReader reader, UITreeNode existing)
    {
        Span<byte> link = stackalloc byte[0x40];
        var bytesRead = reader.MemoryReader.ReadBytes(address, link);
        ulong firstDictReference = 0;

        for (var offset = 0; offset <= bytesRead - sizeof(ulong); offset += sizeof(ulong))
        {
            var reference = BinaryPrimitives.ReadUInt64LittleEndian(link[offset..]);

            if (reference is not 0 && reader.GetPythonTypeNameFromPythonObjectAddress(reference) is "dict")
            {
                firstDictReference = reference;
                break;
            }
        }

        if (firstDictReference is 0)
            return null;

        if (existing?.pythonObjectAddress != address || existing.pythonObjectTypeName is not "Link")
            existing = null;

        var dictionaryEntries = reader.GetDictionaryEntriesWithStringKeys(firstDictReference);
        Dictionary<string, object> values = null;

        if (dictionaryEntries is not null)
        {
            values = new Dictionary<string, object>(dictionaryEntries.Count, StringComparer.Ordinal);

            foreach (var (key, valueAddress) in dictionaryEntries)
            {
                object previousValue = null;

                if (existing is not null)
                    existing.dictEntriesOfInterest.TryGetValue(key, out previousValue);

                values.Add(key, reader.GetDictEntryValueRepresentation(valueAddress, previousValue));
            }
        }

        return
            existing is not null &&
            existing.ContentEquals(address, "Link", new UITreeNode.Entries(values), default, default)
            ?
            existing
            :
            new UITreeNode(address, "Link", values, otherDictEntriesKeys: null, children: null);
    }


    static public UITreeNode ReadUITreeFromAddress(ulong nodeAddress, IMemoryReader memoryReader, int maxDepth) =>
        ReadUITreeFromAddress(nodeAddress, memoryReader, maxDepth, existingTree: null);

    /// <summary>Reads current memory, reusing equal nodes from <paramref name="existingTree"/> when supplied.</summary>
    static public UITreeNode ReadUITreeFromAddress(
        ulong nodeAddress,
        IMemoryReader memoryReader,
        int maxDepth,
        UITreeNode existingTree) =>
        new TreeReader(memoryReader, existingTree).ReadNode(nodeAddress, maxDepth, existingTree);

    sealed class TreeReader(IMemoryReader memoryReader, UITreeNode existingTree)
    {
        readonly Dictionary<ulong, string> typeNamesByTypeAddress = [];

        readonly Dictionary<ulong, string> typeNamesByObjectAddress = [];

        readonly Dictionary<ulong, string> keyStrings = [];

        readonly Dictionary<ulong, object> values = [];

        Dictionary<ulong, UITreeNode> existingNodesByAddress;

        Dictionary<string, object> scratchEntries;

        List<string> scratchOtherKeys;

        public IMemoryReader MemoryReader => memoryReader;

        string GetPythonTypeNameFromTypeAddress(ulong typeAddress)
        {
            if (typeNamesByTypeAddress.TryGetValue(typeAddress, out var name))
                return name;

            Span<byte> header = stackalloc byte[0x20];

            if (memoryReader.ReadBytes(typeAddress, header) == header.Length)
            {
                var nameAddress = BinaryPrimitives.ReadUInt64LittleEndian(header[0x18..]);
                Span<byte> nameBuffer = stackalloc byte[100];
                var nameLength = memoryReader.ReadBytes(nameAddress, nameBuffer);
                var terminator = nameBuffer[..nameLength].IndexOf((byte)0);

                if (terminator >= 0)
                    name = System.Text.Encoding.ASCII.GetString(nameBuffer[..terminator]);
            }

            typeNamesByTypeAddress[typeAddress] = name;
            return name;
        }

        public string GetPythonTypeNameFromPythonObjectAddress(ulong address)
        {
            if (typeNamesByObjectAddress.TryGetValue(address, out var name))
                return name;

            Span<byte> header = stackalloc byte[0x10];

            if (memoryReader.ReadBytes(address, header) == header.Length)
                name = GetPythonTypeNameFromTypeAddress(BinaryPrimitives.ReadUInt64LittleEndian(header[8..]));

            typeNamesByObjectAddress[address] = name;
            return name;
        }

        string ReadKeyString(ulong address)
        {
            if (!keyStrings.TryGetValue(address, out var key))
            {
                key = ReadPythonStringValue(address, memoryReader, 4000);
                keyStrings[address] = key;
            }

            return key;
        }

        bool TryReadDictionaryTableInfo(ulong address, out ulong tableAddress, out int tableSize)
        {
            // CPython 2 dictobject.h: ma_mask is the slot count minus one; each slot is (hash, key, value).
            Span<byte> header = stackalloc byte[0x30];

            tableAddress = 0;
            tableSize = 0;

            if (memoryReader.ReadBytes(address, header) != header.Length)
                return false;

            var mask = BinaryPrimitives.ReadUInt64LittleEndian(header[0x20..]);

            if (mask >= 10_000)
                return false;

            tableAddress = BinaryPrimitives.ReadUInt64LittleEndian(header[0x28..]);
            tableSize = ((int)mask + 1) * DictionarySlotSize;
            return true;
        }

        const int DictionarySlotSize = 3 * sizeof(ulong);

        List<(ulong key, ulong value)> ReadDictionaryEntries(ulong address)
        {
            if (!TryReadDictionaryTableInfo(address, out var tableAddress, out var tableSize))
                return null;

            byte[] rented = null;

            Span<byte> table =
                tableSize <= 512
                ?
                stackalloc byte[tableSize]
                :
                (rented = ArrayPool<byte>.Shared.Rent(tableSize)).AsSpan(0, tableSize);

            try
            {
                if (memoryReader.ReadBytes(tableAddress, table) != tableSize)
                    return null;

                var entries = new List<(ulong key, ulong value)>();

                for (var offset = 0; offset < tableSize; offset += DictionarySlotSize)
                {
                    var key = BinaryPrimitives.ReadUInt64LittleEndian(table[(offset + 8)..]);
                    var value = BinaryPrimitives.ReadUInt64LittleEndian(table[(offset + 16)..]);

                    if (key != 0 && value != 0)
                        entries.Add((key, value));
                }

                return entries;
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public IImmutableDictionary<string, ulong> GetDictionaryEntriesWithStringKeys(ulong address)
        {
            var entries = ReadDictionaryEntries(address);

            if (entries is null)
                return null;

            var result = ImmutableDictionary.CreateBuilder<string, ulong>();

            foreach (var (key, value) in entries)
                result[ReadKeyString(key)] = value;

            return result.ToImmutable();
        }

        public object GetDictEntryValueRepresentation(ulong address, object existing = null)
        {
            if (values.TryGetValue(address, out var value))
                return existing is not null && UITreeNode.Entries.EntryValuesEqual(value, existing) ? existing : value;

            var typeName = GetPythonTypeNameFromPythonObjectAddress(address);

            value =
                typeName switch
                {
                    "str" => ReadPythonStringValue(address, memoryReader, 0x1000, existing as string),
                    "unicode" => ReadingFromPythonType_unicode(address, memoryReader, existing as string),
                    "int" => ReadingFromPythonType_int(address, memoryReader, existing),
                    "bool" => ReadingFromPythonType_bool(address, memoryReader, existing),
                    "float" => ReadFloat(address, existing),
                    "PyColor" => ReadingFromPythonType_PyColor(address, this, existing as ColorPercent),
                    "Bunch" => ReadingFromPythonType_Bunch(address, this, existing as UITreeNode.Bunch),
                    "Link" => ReadingFromPythonType_Link(address, this, existing as UITreeNode),

                    _ =>
                    existing is UITreeNode.DictEntryValueGenericRepresentation prior &&
                    prior.address == address && prior.pythonObjectTypeName == typeName
                    ?
                    prior
                    :
                    new UITreeNode.DictEntryValueGenericRepresentation(address, typeName)
                };

            values[address] = value;
            return value;
        }

        object ReadFloat(ulong address, object existing)
        {
            var value = ReadPythonFloatObjectValue(address, memoryReader);

            return
                value is double number && existing is double previous &&
                BitConverter.DoubleToInt64Bits(number) == BitConverter.DoubleToInt64Bits(previous)
                ?
                existing
                :
                value;
        }

        UITreeNode FindExisting(ulong address)
        {
            if (existingTree is null)
                return null;

            if (existingNodesByAddress is null)
            {
                // Build an index only after a positional match fails.
                existingNodesByAddress = [];
                IndexExisting(existingTree, existingNodesByAddress);
            }

            return existingNodesByAddress.GetValueOrDefault(address);

            static void IndexExisting(UITreeNode node, Dictionary<ulong, UITreeNode> index)
            {
                // Multiple projections of an address can occur at different depths.
                if (!index.TryGetValue(node.pythonObjectAddress, out var prior) ||
                    node.children.AsSpan().Length > prior.children.AsSpan().Length)
                {
                    index[node.pythonObjectAddress] = node;
                }

                foreach (var child in node.children.AsSpan())
                    IndexExisting(child, index);
            }
        }

        public UITreeNode ReadNode(ulong nodeAddress, int maxDepth, UITreeNode existing)
        {
            Span<byte> header = stackalloc byte[0x30];

            if (memoryReader.ReadBytes(nodeAddress, header) != header.Length)
                return null;

            var typeName = GetPythonTypeNameFromTypeAddress(BinaryPrimitives.ReadUInt64LittleEndian(header[8..]));

            if (string.IsNullOrEmpty(typeName))
                return null;

            if (!TryReadDictionaryTableInfo(
                BinaryPrimitives.ReadUInt64LittleEndian(header[0x10..]),
                out var tableAddress,
                out var tableSize))
            {
                return null;
            }

            if (existingTree is not null && existing?.pythonObjectAddress != nodeAddress)
                existing = FindExisting(nodeAddress);

            if (existing?.pythonObjectTypeName != typeName)
                existing = null;

            if (!TryReadNodeEntries(
                tableAddress,
                tableSize,
                existing,
                out var entriesOfInterest,
                out var otherKeys,
                out var childrenAddress))
            {
                return null;
            }

            var previousChildren = ImmutableCollectionsMarshal.AsArray(existing?.children ?? default);

            var children =
                maxDepth > 0 && childrenAddress != 0
                ?
                ReadChildren(childrenAddress, maxDepth - 1, previousChildren)
                :
                null;

            if (existing is not null &&
                ReferenceEquals(entriesOfInterest, existing.dictEntriesOfInterest.Storage) &&
                ReferenceEquals(otherKeys, ImmutableCollectionsMarshal.AsArray(existing.otherDictEntriesKeys)) &&
                ReferenceEquals(children, previousChildren))
            {
                return existing;
            }

            return new UITreeNode(nodeAddress, typeName, entriesOfInterest, otherKeys, children);
        }

        bool TryReadNodeEntries(
            ulong tableAddress,
            int tableSize,
            UITreeNode existing,
            out Dictionary<string, object> entriesOfInterest,
            out string[] otherKeys,
            out ulong childrenAddress)
        {
            entriesOfInterest = null;
            otherKeys = null;
            childrenAddress = 0;
            byte[] rented = null;

            Span<byte> table =
                tableSize <= 512
                ?
                stackalloc byte[tableSize]
                :
                (rented = ArrayPool<byte>.Shared.Rent(tableSize)).AsSpan(0, tableSize);

            try
            {
                if (memoryReader.ReadBytes(tableAddress, table) != tableSize)
                    return false;

                var previousEntries = existing?.dictEntriesOfInterest ?? default;
                // Compare using per-read scratch, then copy only a changed map into snapshot storage.
                var entries = existing is null ? new Dictionary<string, object>() : (scratchEntries ??= []);
                var unknownKeys = scratchOtherKeys;

                for (var offset = 0; offset < tableSize; offset += DictionarySlotSize)
                {
                    var key = BinaryPrimitives.ReadUInt64LittleEndian(table[(offset + 8)..]);
                    var value = BinaryPrimitives.ReadUInt64LittleEndian(table[(offset + 16)..]);

                    if (key == 0 || value == 0 || GetPythonTypeNameFromPythonObjectAddress(key) is not "str")
                        continue;

                    var keyString = ReadKeyString(key);

                    if (!DictEntriesOfInterestKeys.Contains(keyString))
                    {
                        (unknownKeys ??= scratchOtherKeys = []).Add(keyString);
                        continue;
                    }

                    object previousValue = null;

                    if (existing is not null)
                        previousEntries.TryGetValue(keyString, out previousValue);

                    var representation = GetDictEntryValueRepresentation(value, previousValue);

                    if (representation is
                        UITreeNode.DictEntryValueGenericRepresentation { pythonObjectTypeName: "NoneType" })
                    {
                        continue;
                    }

                    if (keyString is "children")
                        childrenAddress = value;

                    entries[keyString] = representation;
                }

                if (entries.TryGetValue("_display", out var display) && display is false)
                    return false;

                entriesOfInterest =
                    existing is null
                    ?
                    entries
                    :
                    previousEntries.Equals(new UITreeNode.Entries(entries))
                    ?
                    previousEntries.Storage
                    :
                    new Dictionary<string, object>(entries);

                otherKeys =
                    existing is not null && !existing.otherDictEntriesKeys.IsDefault &&
                    existing.otherDictEntriesKeys.AsSpan().SequenceEqual(CollectionsMarshal.AsSpan(unknownKeys))
                    ?
                    ImmutableCollectionsMarshal.AsArray(existing.otherDictEntriesKeys)
                    :
                    unknownKeys?.ToArray() ?? [];

                return true;
            }
            finally
            {
                scratchEntries?.Clear();
                scratchOtherKeys?.Clear();

                if (rented is not null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }

        ulong ReadChildrenObjectsAddress(ulong wrapperAddress)
        {
            Span<byte> header = stackalloc byte[0x18];

            if (memoryReader.ReadBytes(wrapperAddress, header) != header.Length)
                return 0;

            if (!TryReadDictionaryTableInfo(
                BinaryPrimitives.ReadUInt64LittleEndian(header[0x10..]),
                out var tableAddress,
                out var tableSize))
            {
                return 0;
            }

            byte[] rented = null;

            Span<byte> table =
                tableSize <= 512
                ?
                stackalloc byte[tableSize]
                :
                (rented = ArrayPool<byte>.Shared.Rent(tableSize)).AsSpan(0, tableSize);

            try
            {
                if (memoryReader.ReadBytes(tableAddress, table) != tableSize)
                    return 0;

                for (var offset = 0; offset < tableSize; offset += DictionarySlotSize)
                {
                    var key = BinaryPrimitives.ReadUInt64LittleEndian(table[(offset + 8)..]);
                    var value = BinaryPrimitives.ReadUInt64LittleEndian(table[(offset + 16)..]);

                    if (key != 0 && value != 0 && GetPythonTypeNameFromPythonObjectAddress(key) is "str" &&
                        ReadKeyString(key) is "_childrenObjects")
                    {
                        return value;
                    }
                }

                return 0;
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }

        UITreeNode[] ReadChildren(ulong wrapperAddress, int childDepth, UITreeNode[] existing)
        {
            var listAddress = ReadChildrenObjectsAddress(wrapperAddress);

            if (listAddress != 0 && GetPythonTypeNameFromPythonObjectAddress(listAddress) is "PyChildrenList")
                listAddress = ReadChildrenObjectsAddress(listAddress);

            Span<byte> header = stackalloc byte[0x20];

            if (listAddress == 0 || memoryReader.ReadBytes(listAddress, header) != header.Length)
                return null;

            // CPython 2 listobject.h: ob_size and ob_item.
            var count = BinaryPrimitives.ReadUInt64LittleEndian(header[0x10..]);

            if (count > 4000)
                return null;

            if (count == 0)
                return existing is { Length: 0 } ? existing : [];

            var itemsAddress = BinaryPrimitives.ReadUInt64LittleEndian(header[0x18..]);
            var itemsSize = (int)count * sizeof(ulong);
            byte[] rented = null;

            Span<byte> items =
                itemsSize <= 512
                ?
                stackalloc byte[itemsSize]
                :
                (rented = ArrayPool<byte>.Shared.Rent(itemsSize)).AsSpan(0, itemsSize);

            try
            {
                if (memoryReader.ReadBytes(itemsAddress, items) != itemsSize)
                    return null;

                UITreeNode[] children = existing is null ? new UITreeNode[(int)count] : null;
                var childrenRead = 0;

                for (var offset = 0; offset < itemsSize; offset += sizeof(ulong))
                {
                    var childAddress = BinaryPrimitives.ReadUInt64LittleEndian(items[offset..]);

                    var previous =
                        existing is not null && childrenRead < existing.Length ? existing[childrenRead] : null;

                    var child = ReadNode(childAddress, childDepth, previous);

                    if (child is null)
                        continue;

                    if (children is null && !ReferenceEquals(child, previous))
                    {
                        children = new UITreeNode[(int)count];
                        existing.AsSpan(0, childrenRead).CopyTo(children);
                    }

                    if (children is not null)
                        children[childrenRead] = child;

                    ++childrenRead;
                }

                if (children is null)
                    return childrenRead == existing.Length ? existing : existing.AsSpan(0, childrenRead).ToArray();

                if (childrenRead != children.Length)
                    Array.Resize(ref children, childrenRead);

                return children;
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    static string ReadPythonStringValue(
        ulong stringObjectAddress,
        IMemoryReader memoryReader,
        int maxLength,
        string existing = null)
    {
        //  https://github.com/python/cpython/blob/362ede2232107fc54d406bb9de7711ff7574e1d4/Include/stringobject.h

        Span<byte> header = stackalloc byte[0x20];

        if (memoryReader.ReadBytes(stringObjectAddress, header) != header.Length)
            return "Failed to read string object memory.";

        var size = BinaryPrimitives.ReadUInt64LittleEndian(header[0x10..]);

        if (size > (ulong)maxLength)
            return "String too long.";

        return
            ReadStringBytes(
                memoryReader,
                stringObjectAddress + 0x20,
                (int)size,
                System.Text.Encoding.ASCII,
                existing);
    }

    static string ReadStringBytes(
        IMemoryReader memoryReader,
        ulong address,
        int size,
        System.Text.Encoding encoding,
        string existing)
    {
        if (size == 0)
            return string.Empty;

        byte[] rented = null;

        Span<byte> bytes =
            size <= 512
            ?
            stackalloc byte[size]
            :
            (rented = ArrayPool<byte>.Shared.Rent(size)).AsSpan(0, size);

        try
        {
            if (memoryReader.ReadBytes(address, bytes) != size)
                return "Failed to read string bytes.";

            if (existing is not null && MatchesString(bytes, encoding, existing))
                return existing;

            return encoding.GetString(bytes);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    static bool MatchesString(ReadOnlySpan<byte> bytes, System.Text.Encoding encoding, string existing)
    {
        var charCount = encoding == System.Text.Encoding.ASCII ? bytes.Length : bytes.Length / 2;

        if (existing.Length != charCount)
            return false;

        char[] rented = null;

        Span<char> decoded =
            charCount <= 256
            ?
            stackalloc char[charCount]
            :
            (rented = ArrayPool<char>.Shared.Rent(charCount)).AsSpan(0, charCount);

        try
        {
            return decoded[..encoding.GetChars(bytes, decoded)].SequenceEqual(existing);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    static double? ReadPythonFloatObjectValue(ulong floatObjectAddress, IMemoryReader memoryReader)
    {
        //  https://github.com/python/cpython/blob/362ede2232107fc54d406bb9de7711ff7574e1d4/Include/floatobject.h

        Span<byte> header = stackalloc byte[0x20];

        if (memoryReader.ReadBytes(floatObjectAddress, header) != header.Length)
            return null;

        return BinaryPrimitives.ReadDoubleLittleEndian(header[0x10..]);
    }

    static public string SerializeMemoryReadingNodeToJson(object obj) =>
        System.Text.Json.JsonSerializer.Serialize(obj, MemoryReadingSerialization.Options);

    static class MemoryReadingSerialization
    {
        internal static readonly System.Text.Json.JsonSerializerOptions Options = CreateOptions();

        static System.Text.Json.JsonSerializerOptions CreateOptions()
        {
            var options = MemoryReadingJsonSerializerOptions;

            options.TypeInfoResolver =
                new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver
                {
                    Modifiers = { UITreeNode.UseOwnedStorageForJson }
                };

            return options;
        }
    }

    static public System.Text.Json.JsonSerializerOptions MemoryReadingJsonSerializerOptions =>
        new()
        {
            Converters =
            {
                //  Support common JSON parsers: Wrap large integers in a string to work around limitations there. (https://discourse.elm-lang.org/t/how-to-parse-a-json-object/4977)
                new JavaScript.Int64JsonConverter(),
                new JavaScript.UInt64JsonConverter()
            }
        };
}
