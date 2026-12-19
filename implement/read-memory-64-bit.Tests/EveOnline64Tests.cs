using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Xunit;

namespace read_memory_64_bit.Tests;

public class EveOnline64Tests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsUiTreeFromRawMemory(bool wrapChildrenList)
    {
        var memory = new PythonMemory();
        var rootType = memory.Type("UIRoot");
        var labelType = memory.Type("Label");
        var strType = memory.Type("str");
        var intType = memory.Type("int");
        var boolType = memory.Type("bool");
        var noneType = memory.Type("NoneType");
        var listType = memory.Type("list");
        var wrapperType = memory.Type("PyChildrenList");
        var textKey = memory.String(strType, "_text");
        var childKey = memory.String(strType, "_childrenObjects");
        var displayKey = memory.String(strType, "_display");
        var hintKey = memory.String(strType, "_hint");

        var unicodeBytes = memory.Add(Encoding.Unicode.GetBytes("Caf\u00e9"));
        var unicode = memory.Words(0x20, 1, memory.Type("unicode"), 4, unicodeBytes);
        var specialText = new string('x', 640);
        var child = memory.Words(0x30, 1, labelType, memory.Dict((textKey, unicode)));
        var second = memory.Words(0x30, 1, labelType, memory.Dict((textKey, memory.String(strType, specialText))));
        var hidden = memory.Words(0x30, 1, labelType, memory.Dict((displayKey, memory.Words(0x18, 1, boolType, 0))));
        var truncated = memory.Words(0x10, 1, labelType);

        var items = memory.Words(0x20, child, hidden, truncated, second);
        var list = memory.Words(0x20, 1, listType, 4, items);
        var inner = wrapChildrenList ? memory.Words(0x18, 1, wrapperType, memory.Dict((childKey, list))) : list;
        var wrapper = memory.Words(0x18, 1, wrapperType, memory.Dict((childKey, inner)));
        var dimension = memory.Words(0x18, 1, intType, 720);

        var dict =
            memory.Dict(
                (memory.String(strType, "children"), wrapper),
                (memory.String(strType, "_height"), dimension),
                (hintKey, memory.Words(0x10, 1, noneType)),
                (memory.String(strType, "notAnAttribute"), dimension),
                (dimension, dimension));

        var root = memory.Words(0x30, 1, rootType, dict);
        var reader = new SpanReader(memory.Reader());

        var tree = Assert.IsType<UITreeNode>(EveOnline64.ReadUITreeFromAddress(root, reader, maxDepth: 99));

        Assert.Equal(root, tree.pythonObjectAddress);
        Assert.Equal("UIRoot", tree.pythonObjectTypeName);
        Assert.Equal(720, Assert.IsType<int>(tree.dictEntriesOfInterest["_height"]));
        Assert.False(tree.dictEntriesOfInterest.ContainsKey("_hint"));
        Assert.Equal(new[] { "notAnAttribute" }, tree.otherDictEntriesKeys);

        Assert.Collection(
            tree.children,
            firstChild =>
            {
                Assert.Equal(child, firstChild.pythonObjectAddress);
                Assert.Equal("Label", firstChild.pythonObjectTypeName);
                Assert.Equal("Caf\u00e9", firstChild.dictEntriesOfInterest["_text"]);
            },
            secondChild =>
            {
                Assert.Equal(second, secondChild.pythonObjectAddress);
                Assert.Equal(specialText, secondChild.dictEntriesOfInterest["_text"]);
            });

        Assert.Equal(1, reader.ReadCount(labelType));
        Assert.Null(EveOnline64.ReadUITreeFromAddress(root, reader, maxDepth: 0).children);
    }

    [Fact]
    public void SerializesNestedPythonValuesFromRawMemory()
    {
        var memory = new PythonMemory();
        var rootType = memory.Type("UIRoot");
        var strType = memory.Type("str");
        var intType = memory.Type("int");
        var dictType = memory.Type("dict");
        var number = memory.Words(0x18, 1, intType, 0x1_0000_0001);
        var numberKey = memory.String(strType, "typeID");
        var bunch = memory.DictWithType(memory.Type("Bunch"), (numberKey, number));
        var link = memory.Words(0x40, 1, memory.Type("Link"), 0, memory.DictWithType(dictType, (numberKey, number)));
        var fraction = memory.Words(0x20, 1, memory.Type("float"), (ulong)BitConverter.DoubleToInt64Bits(0.75));

        var color =
            memory.Words(0x18, 1, memory.Type("PyColor"), memory.Dict((memory.String(strType, "_a"), fraction)));

        var dict =
            memory.Dict(
                (memory.String(strType, "_sr"), bunch),
                (memory.String(strType, "_setText"), link),
                (memory.String(strType, "_color"), color));

        var root = memory.Words(0x30, 1, rootType, dict);

        var tree = EveOnline64.ReadUITreeFromAddress(root, new LegacyReader(memory.Reader()), maxDepth: 1);
        using var json = JsonDocument.Parse(EveOnline64.SerializeMemoryReadingNodeToJson(tree));
        var entries = json.RootElement.GetProperty("dictEntriesOfInterest");
        var bunchNumber = entries.GetProperty("_sr").GetProperty("entriesOfInterest").GetProperty("typeID");
        var linkNumber = entries.GetProperty("_setText").GetProperty("dictEntriesOfInterest").GetProperty("typeID");

        Assert.Equal("4294967297", bunchNumber.GetProperty("int").GetString());
        Assert.Equal(1, bunchNumber.GetProperty("int_low32").GetInt32());
        Assert.Equal("4294967297", linkNumber.GetProperty("int").GetString());
        Assert.Equal(75, entries.GetProperty("_color").GetProperty("aPercent").GetInt32());
    }

    [Theory]
    [InlineData(7UL, 24)]
    [InlineData(0x1_0000_0007UL, 192)]
    public void RejectsIncompleteOrInvalidDictionaryTables(ulong mask, int tableSize)
    {
        var memory = new PythonMemory();
        var rootType = memory.Type("UIRoot");
        var table = memory.Add(new byte[tableSize]);
        var dict = memory.Words(0x30, 1, 0, 0, 0, mask, table);
        var root = memory.Words(0x30, 1, rootType, dict);

        Assert.Null(EveOnline64.ReadUITreeFromAddress(root, memory.Reader(), maxDepth: 1));
    }

    [Fact]
    public void DiscoversUiRootAcrossScanChunksWithBoundedReads()
    {
        const ulong baseAddress = 0x1_1000_0000;
        const int maxScanRead = 1024 * 1024;
        const int metaOffset = maxScanRead - 16;
        const int rootTypeOffset = maxScanRead + 64;
        const int rootOffset = 2 * maxScanRead + 16;
        var bytes = new byte[3 * maxScanRead];

        const int metaName = 0x100;
        const int rootName = 0x200;
        "type\0"u8.CopyTo(bytes.AsSpan(metaName));
        "UIRoot\0"u8.CopyTo(bytes.AsSpan(rootName));

        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(metaOffset + 8), baseAddress + metaOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(metaOffset + 24), baseAddress + metaName);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(rootTypeOffset + 8), baseAddress + metaOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(rootTypeOffset + 24), baseAddress + rootName);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(rootOffset + 8), baseAddress + rootTypeOffset);

        var reader =
            new SpanReader(
                new MemoryReaderFromProcessSample(
                    [new SampleMemoryRegion(baseAddress, (ulong)bytes.Length, bytes)]));

        var roots =
            EveOnline64.EnumeratePossibleAddressesForUIRootObjects([(baseAddress, (ulong)bytes.Length)], reader);

        Assert.Equal(baseAddress + rootOffset, Assert.Single(roots));
        Assert.InRange(reader.MaxReadLength, 1, maxScanRead);
    }

    [Fact]
    public void SampleReaderCopiesOnlyAvailableBytesAndRejectsLargeGaps()
    {
        var reader =
            new MemoryReaderFromProcessSample(
                [
                    new SampleMemoryRegion(0x2000, 3, new byte[] { 4, 5, 6 }),
                    new SampleMemoryRegion(0x1000, 3, new byte[] { 1, 2, 3 })
                ]);

        byte[] destination = [9, 9, 9];

        Assert.Equal(2, reader.ReadBytes(0x1001, destination.AsSpan()));
        Assert.Equal(new byte[] { 2, 3, 9 }, destination);
        Assert.Equal(0, reader.ReadBytes(0x1_0000_2000, destination.AsSpan()));
    }

    sealed class LegacyReader(IMemoryReader memory) : IMemoryReader
    {
        public ReadOnlyMemory<byte>? ReadBytes(ulong startAddress, int length) =>
            memory.ReadBytes(startAddress, length);
    }

    sealed class SpanReader(IMemoryReader memory) : IMemoryReader
    {
        readonly Dictionary<ulong, int> reads = [];

        public int MaxReadLength { get; private set; }

        public int ReadCount(ulong address) => reads.GetValueOrDefault(address);

        public ReadOnlyMemory<byte>? ReadBytes(ulong startAddress, int length) =>
            throw new InvalidOperationException("Expected a caller-provided buffer.");

        public int ReadBytes(ulong startAddress, Span<byte> destination)
        {
            reads[startAddress] = ReadCount(startAddress) + 1;
            MaxReadLength = Math.Max(MaxReadLength, destination.Length);
            return memory.ReadBytes(startAddress, destination);
        }
    }

    sealed class PythonMemory
    {
        readonly ImmutableList<SampleMemoryRegion>.Builder regions = ImmutableList.CreateBuilder<SampleMemoryRegion>();

        ulong nextAddress = 0x1_0000_0000;

        public MemoryReaderFromProcessSample Reader() => new(regions.ToImmutable());

        public ulong Add(byte[] bytes)
        {
            var address = nextAddress;
            nextAddress += 0x1000;
            regions.Add(new SampleMemoryRegion(address, (ulong)bytes.Length, bytes));
            return address;
        }

        public ulong Words(int size, params ulong[] words)
        {
            var bytes = new byte[size];

            for (var index = 0; index < words.Length; ++index)
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(index * 8), words[index]);

            return Add(bytes);
        }

        public ulong Type(string name) => Words(0x20, 1, 0, 0, Add(Encoding.ASCII.GetBytes(name + '\0')));

        public ulong String(ulong type, string value)
        {
            var bytes = new byte[0x20 + value.Length];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, 1);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), type);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x10), (ulong)value.Length);
            Encoding.ASCII.GetBytes(value, bytes.AsSpan(0x20));
            return Add(bytes);
        }

        public ulong Dict(params (ulong key, ulong value)[] entries) => DictWithType(0, entries);

        public ulong DictWithType(ulong type, params (ulong key, ulong value)[] entries)
        {
            var slotCount = entries.Length <= 4 ? 8 : 32;
            var table = new byte[slotCount * 24];

            for (var index = 0; index < entries.Length; ++index)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(table.AsSpan(index * 24 + 8), entries[index].key);
                BinaryPrimitives.WriteUInt64LittleEndian(table.AsSpan(index * 24 + 16), entries[index].value);
            }

            return Words(0x30, 1, type, (ulong)entries.Length, (ulong)entries.Length, (ulong)slotCount - 1, Add(table));
        }
    }
}
