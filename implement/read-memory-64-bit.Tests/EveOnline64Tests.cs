using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace read_memory_64_bit.Tests;

public partial class EveOnline64Tests
{
    [Fact]
    public void ReadsOverviewSequenceFromRawMemoryAndReusesExactlyTheUnchangedNodes()
    {
        UITreeNode? previous = null;
        var counts = new[] { 328, 328, 326, 333, 325 };

        for (var index = 0; index < counts.Length; ++index)
        {
            var (expected, address, reader) = ReadOverviewFixture(index + 1);
            var fresh = Read(address, reader);
            var actual = Read(address, reader, previous);

            Assert.Equal(counts[index], actual.EnumerateSelfAndDescendants().Count());
            Assert.Equal(fresh, actual);
            AssertOverviewJson(expected, actual);

            if (previous is not null)
            {
                var previousNodes =
                    previous.EnumerateSelfAndDescendants().ToDictionary(node => node.pythonObjectAddress);

                var actualNodes = actual.EnumerateSelfAndDescendants().ToDictionary(node => node.pythonObjectAddress);
                var freshNodes = fresh.EnumerateSelfAndDescendants().ToDictionary(node => node.pythonObjectAddress);
                var reused = 0;
                var rebuilt = 0;

                foreach (var (nodeAddress, node) in actualNodes)
                {
                    if (!previousNodes.TryGetValue(nodeAddress, out var existing))
                        continue;

                    if (freshNodes[nodeAddress].Equals(existing))
                    {
                        Assert.Same(existing, node);
                        ++reused;
                    }
                    else
                    {
                        Assert.NotSame(existing, node);
                        ++rebuilt;
                    }
                }

                Assert.True(reused > 100);
                Assert.True(rebuilt > 0);
            }

            Assert.Same(actual, Read(address, reader, actual));
            previous = actual;
        }

        static UITreeNode Read(ulong address, IMemoryReader reader, UITreeNode? existing = null) =>
            Assert.IsType<UITreeNode>(EveOnline64.ReadUITreeFromAddress(address, reader, maxDepth: 99, existing));
    }

    [Fact]
    public void ReuseReducesManagedAllocationsOnOverviewReads()
    {
        var (_, address, reader) = ReadOverviewFixture(1);
        var (_, _, nextReader) = ReadOverviewFixture(2);
        var previous = EveOnline64.ReadUITreeFromAddress(address, reader, maxDepth: 99);

        var freshBytes = Measure(existing: null);
        var reusedBytes = Measure(previous);

        TestContext.Current.SendDiagnosticMessage(
            $"Overview allocation per read: {freshBytes:N0} bytes fresh, {reusedBytes:N0} bytes with reuse.");

        Assert.True(
            reusedBytes < freshBytes * 0.75,
            $"Expected reuse to save at least 25% of allocations; fresh: {freshBytes}, reuse: {reusedBytes} bytes.");

        long Measure(UITreeNode? existing)
        {
            for (var i = 0; i < 5; ++i)
                GC.KeepAlive(EveOnline64.ReadUITreeFromAddress(address, nextReader, maxDepth: 99, existing));

            var start = GC.GetAllocatedBytesForCurrentThread();

            for (var i = 0; i < 10; ++i)
                GC.KeepAlive(EveOnline64.ReadUITreeFromAddress(address, nextReader, maxDepth: 99, existing));

            return (GC.GetAllocatedBytesForCurrentThread() - start) / 10;
        }
    }

    static (JsonObject expected, ulong address, IMemoryReader reader) ReadOverviewFixture(int index)
    {
        var file =
            Path.Combine(AppContext.BaseDirectory, "TestData", "2026-12-19-overview", $"reading-{index:00}.json");

        using var source = JsonDocument.Parse(File.ReadAllBytes(file));
        var memory = new PythonMemory();
        var types = new Dictionary<string, ulong>();
        var keys = new Dictionary<string, ulong>();
        var rootAddress = EncodeNode(source.RootElement);
        return (JsonNode.Parse(source.RootElement.GetRawText())!.AsObject(), rootAddress, memory.Reader());

        ulong Type(string name)
        {
            if (!types.TryGetValue(name, out var address))
                types[name] = address = memory.Type(name);

            return address;
        }

        ulong Key(string name)
        {
            if (!keys.TryGetValue(name, out var address))
                keys[name] = address = memory.String(Type("str"), name);

            return address;
        }

        ulong EncodeNode(JsonElement node)
        {
            var address =
                ulong.Parse(node.GetProperty("pythonObjectAddress").GetString()!, CultureInfo.InvariantCulture);

            var properties = new List<(ulong, ulong)>();

            foreach (var item in node.GetProperty("dictEntriesOfInterest").EnumerateObject())
                properties.Add((Key(item.Name), EncodeValue(item)));

            var children = node.GetProperty("children");

            if (children.ValueKind == JsonValueKind.Array)
            {
                var childrenAddresses = children.EnumerateArray().Select(EncodeNode).ToArray();
                var items = memory.Words(childrenAddresses.Length * 8, childrenAddresses);
                var list = memory.Words(0x20, 1, Type("list"), (ulong)childrenAddresses.Length, items);
                var wrapper = new byte[0x18];
                WriteWords(wrapper, 1, Type("PyChildrenList"), memory.Dict((Key("_childrenObjects"), list)));
                memory.AddAt(OverviewWrapperAddress(address), wrapper);
                properties.Add((Key("children"), OverviewWrapperAddress(address)));
            }

            var header = new byte[0x30];

            WriteWords(
                header,
                1,
                Type(node.GetProperty("pythonObjectTypeName").GetString()!),
                memory.Dict([.. properties]));

            memory.AddAt(address, header);
            return address;
        }

        ulong EncodeValue(JsonProperty property)
        {
            var value = property.Value;

            if (value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString()!;
                Assert.All(text, character => Assert.True(char.IsAscii(character)));
                return memory.String(Type("str"), text);
            }

            if (value.ValueKind == JsonValueKind.Number)
            {
                return
                    value.TryGetInt32(out var number)
                    ?
                    memory.Words(0x18, 1, Type("int"), unchecked((ulong)number))
                    :
                    EncodeFloat(value.GetDouble());
            }

            if (value.ValueKind == JsonValueKind.Object && property.Name == "_color")
            {
                var channels = new[] { ("aPercent", "_a"), ("rPercent", "_r"), ("gPercent", "_g"), ("bPercent", "_b") };

                var entries =
                    channels.Select(
                        channel =>
                        (Key(channel.Item2), EncodeFloat((value.GetProperty(channel.Item1).GetInt32() + 0.25) / 100)));

                return memory.Words(0x18, 1, Type("PyColor"), memory.Dict([.. entries]));
            }

            throw new InvalidDataException($"Unsupported fixture property '{property.Name}': {value.ValueKind}.");
        }

        ulong EncodeFloat(double value) => memory.Words(0x20, 1, Type("float"), BitConverter.DoubleToUInt64Bits(value));
    }

    static ulong OverviewWrapperAddress(ulong nodeAddress) => 0x80_0000_0000 + nodeAddress * 0x20;

    static void AssertOverviewJson(JsonObject expected, UITreeNode actual)
    {
        // The sanitized export omits the raw list pointer and unrelated dictionary keys.
        // Add the deterministic metadata from the synthetic bytes for a full JSON comparison.
        AddMemoryMetadata(expected);
        using var expectedJson = JsonDocument.Parse(expected.ToJsonString());
        using var actualJson = JsonDocument.Parse(EveOnline64.SerializeMemoryReadingNodeToJson(actual));
        Assert.True(JsonElement.DeepEquals(expectedJson.RootElement, actualJson.RootElement));

        static void AddMemoryMetadata(JsonObject node)
        {
            node["otherDictEntriesKeys"] = new JsonArray();

            if (node["children"] is not JsonArray children)
                return;

            var address = ulong.Parse(node["pythonObjectAddress"]!.GetValue<string>(), CultureInfo.InvariantCulture);

            node["dictEntriesOfInterest"]!["children"] =
                new JsonObject
                {
                    ["address"] = OverviewWrapperAddress(address).ToString(CultureInfo.InvariantCulture),
                    ["pythonObjectTypeName"] = "PyChildrenList"
                };

            foreach (var child in children)
                AddMemoryMetadata(child!.AsObject());
        }
    }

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
        Assert.Same(tree, EveOnline64.ReadUITreeFromAddress(root, reader, maxDepth: 99, tree));
        Assert.True(EveOnline64.ReadUITreeFromAddress(root, reader, maxDepth: 0).children.IsDefault);

        Assert.IsNotAssignableFrom<IDictionary<string, object>>(tree.dictEntriesOfInterest);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)tree.otherDictEntriesKeys)[0] = "changed");
        Assert.Throws<NotSupportedException>(() => ((IList<UITreeNode>)tree.children)[0] = tree);

        using var fullJson = JsonDocument.Parse(EveOnline64.SerializeMemoryReadingNodeToJson(tree));

        using var strippedJson =
            JsonDocument.Parse(EveOnline64.SerializeMemoryReadingNodeToJson(tree.WithOtherDictEntriesRemoved()));

        Assert.Equal("notAnAttribute", fullJson.RootElement.GetProperty("otherDictEntriesKeys")[0].GetString());
        Assert.Equal(JsonValueKind.Null, strippedJson.RootElement.GetProperty("otherDictEntriesKeys").ValueKind);

        Assert.Equal(
            JsonValueKind.Null,
            strippedJson.RootElement.GetProperty("children")[0].GetProperty("children").ValueKind);
    }

    [Fact]
    public void SerializesNestedPythonValuesFromRawMemory()
    {
        var memory = new PythonMemory();
        var rootType = memory.Type("UIRoot");
        var strType = memory.Type("str");
        var intType = memory.Type("int");
        var dictType = memory.Type("dict");
        var numberBytes = new byte[0x18];
        WriteWords(numberBytes, 1, intType, 0x1_0000_0001);
        var number = memory.Add(numberBytes);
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

        var reader = new LegacyReader(memory.Reader());

        UITreeNode Read(UITreeNode? existing = null) =>
            EveOnline64.ReadUITreeFromAddress(root, reader, maxDepth: 1, existing);

        var tree = Read();
        var sameTree = Read();
        var hash = tree.GetHashCode();

        Assert.NotSame(tree, sameTree);
        Assert.Equal(tree, sameTree);
        Assert.Equal(hash, sameTree.GetHashCode());

        var originalBunch = Assert.IsType<UITreeNode.Bunch>(tree.dictEntriesOfInterest["_sr"]);
        var sameBunch = Assert.IsType<UITreeNode.Bunch>(sameTree.dictEntriesOfInterest["_sr"]);
        Assert.Equal(originalBunch, sameBunch);
        Assert.Equal(originalBunch.GetHashCode(), sameBunch.GetHashCode());
        Assert.Same(tree, Read(tree));

        BinaryPrimitives.WriteUInt64LittleEndian(numberBytes.AsSpan(0x10), 0x1_0000_0002);
        var changed = Read(tree);
        Assert.Equal(Read(), changed);
        Assert.NotSame(tree, changed);
        Assert.NotEqual(originalBunch, Assert.IsType<UITreeNode.Bunch>(changed.dictEntriesOfInterest["_sr"]));
        Assert.NotSame(tree.dictEntriesOfInterest["_setText"], changed.dictEntriesOfInterest["_setText"]);
        Assert.Same(tree.dictEntriesOfInterest["_color"], changed.dictEntriesOfInterest["_color"]);
        Assert.NotEqual(tree, changed);
        Assert.Equal(hash, tree.GetHashCode());

        using var json = JsonDocument.Parse(EveOnline64.SerializeMemoryReadingNodeToJson(tree));

        using var withPublicOptions =
            JsonSerializer.SerializeToDocument(tree, EveOnline64.MemoryReadingJsonSerializerOptions);

        Assert.True(JsonElement.DeepEquals(json.RootElement, withPublicOptions.RootElement));

        var entries = json.RootElement.GetProperty("dictEntriesOfInterest");
        var bunchNumber = entries.GetProperty("_sr").GetProperty("entriesOfInterest").GetProperty("typeID");
        var linkNumber = entries.GetProperty("_setText").GetProperty("dictEntriesOfInterest").GetProperty("typeID");

        Assert.Equal("4294967297", bunchNumber.GetProperty("int").GetString());
        Assert.Equal(1, bunchNumber.GetProperty("int_low32").GetInt32());
        Assert.Equal("4294967297", linkNumber.GetProperty("int").GetString());
        Assert.Equal(75, entries.GetProperty("_color").GetProperty("aPercent").GetInt32());
    }

    [Fact]
    public void ComparesMapsByKeyAndChildrenByOrder()
    {
        var memory = new PythonMemory();
        var nodeType = memory.Type("Container");
        var strType = memory.Type("str");
        var intType = memory.Type("int");
        var value = memory.Words(0x18, 1, intType, 25);
        var heightKey = memory.String(strType, "_height");
        var widthKey = memory.String(strType, "_width");
        var firstOtherKey = memory.String(strType, "firstOtherKey");
        var secondOtherKey = memory.String(strType, "secondOtherKey");
        var childrenKey = memory.String(strType, "children");
        var objectsKey = memory.String(strType, "_childrenObjects");
        var firstChild = memory.Words(0x30, 1, nodeType, memory.Dict());
        var secondChild = memory.Words(0x30, 1, nodeType, memory.Dict());
        var items = new byte[0x10];
        WriteWords(items, firstChild, secondChild);
        var listHeader = new byte[0x20];
        WriteWords(listHeader, 1, memory.Type("list"), 2, memory.Add(items));

        var wrapper =
            memory.Words(0x18, 1, memory.Type("PyChildrenList"), memory.Dict((objectsKey, memory.Add(listHeader))));

        var firstDict =
            memory.Dict(
                (childrenKey, wrapper),
                (heightKey, value),
                (firstOtherKey, value),
                (secondOtherKey, value),
                (widthKey, value));

        var reorderedDict =
            memory.Dict(
                (widthKey, value),
                (heightKey, value),
                (firstOtherKey, value),
                (secondOtherKey, value),
                (childrenKey, wrapper));

        var reorderedKeys =
            memory.Dict(
                (widthKey, value),
                (heightKey, value),
                (secondOtherKey, value),
                (firstOtherKey, value),
                (childrenKey, wrapper));

        var rootHeader = new byte[0x30];
        WriteWords(rootHeader, 1, nodeType, firstDict);
        var root = memory.Add(rootHeader);
        var reader = memory.Reader();

        UITreeNode Read(int depth = 1, UITreeNode? existing = null) =>
            EveOnline64.ReadUITreeFromAddress(root, reader, depth, existing);

        var original = Read();
        BinaryPrimitives.WriteUInt64LittleEndian(rootHeader.AsSpan(0x10), reorderedDict);
        var reordered = Read();

        Assert.Equal(original, reordered);
        Assert.Equal(original.GetHashCode(), reordered.GetHashCode());

        Assert.True(
            original.ContentEquals(
                root,
                reordered.pythonObjectTypeName,
                reordered.dictEntriesOfInterest,
                reordered.otherDictEntriesKeys,
                reordered.children));

        Assert.Same(original, Read(existing: original));

        BinaryPrimitives.WriteUInt64LittleEndian(rootHeader.AsSpan(0x10), reorderedKeys);
        var changedKeys = Read(existing: original);
        Assert.NotSame(original, changedKeys);
        Assert.Equal(new[] { "secondOtherKey", "firstOtherKey" }, changedKeys.otherDictEntriesKeys);
        Assert.True(original.children == changedKeys.children);
        BinaryPrimitives.WriteUInt64LittleEndian(rootHeader.AsSpan(0x10), reorderedDict);

        WriteWords(items, secondChild, firstChild);
        var moved = Read(existing: original);
        Assert.NotSame(original, moved);
        Assert.Same(original.children[1], moved.children[0]);
        Assert.Same(original.children[0], moved.children[1]);

        BinaryPrimitives.WriteUInt64LittleEndian(listHeader.AsSpan(0x10), 0);
        var empty = Read(existing: original);
        Assert.NotSame(original, empty);
        Assert.Empty(empty.children);
        Assert.Same(empty, Read(existing: empty));
        var truncatedByDepth = Read(depth: 0, existing: empty);
        Assert.NotSame(empty, truncatedByDepth);
        Assert.True(truncatedByDepth.children.IsDefault);
        Assert.NotEqual(empty, truncatedByDepth);
        Assert.Same(truncatedByDepth, Read(depth: 0, existing: truncatedByDepth));
        Assert.Empty(Read(existing: truncatedByDepth).children);
        using var emptyJson = JsonDocument.Parse(EveOnline64.SerializeMemoryReadingNodeToJson(empty));
        Assert.Equal(0, emptyJson.RootElement.GetProperty("children").GetArrayLength());
    }

    [Fact]
    public void ReusesAcrossParentsAndWhenTheCallerSuppliesAnOlderAncestor()
    {
        var memory = new PythonMemory();
        var parentType = memory.Type("Container");
        var leafType = memory.Type("Label");
        var strType = memory.Type("str");
        var childKey = memory.String(strType, "children");
        var childObjects = memory.String(strType, "_childrenObjects");
        var listType = memory.Type("list");
        var wrapperType = memory.Type("PyChildrenList");
        var leaf = memory.Words(0x30, 1, leafType, memory.Dict());
        var sibling = memory.Words(0x30, 1, leafType, memory.Dict());
        var (left, leftList, _) = MakeParent(leaf);
        var (right, rightList, rightItems) = MakeParent(sibling, leaf);
        WriteWords(rightList, 1, listType, 1);
        var (root, _, _) = MakeParent(left, right);
        var reader = memory.Reader();
        var before = EveOnline64.ReadUITreeFromAddress(root, reader, maxDepth: 3);

        Assert.Same(before.children[0], EveOnline64.ReadUITreeFromAddress(left, reader, maxDepth: 2, before));

        Assert.Same(
            before.children[0].children[0],
            EveOnline64.ReadUITreeFromAddress(leaf, reader, maxDepth: 1, before));

        Assert.Null(EveOnline64.ReadUITreeFromAddress(ulong.MaxValue, reader, maxDepth: 3, before));

        WriteWords(leftList, 1, listType, 0);
        WriteWords(rightList, 1, listType, 2);
        var after = EveOnline64.ReadUITreeFromAddress(root, reader, maxDepth: 3, before);
        Assert.NotSame(before, after);
        Assert.NotSame(before.children[0], after.children[0]);
        Assert.NotSame(before.children[1], after.children[1]);
        Assert.Empty(after.children[0].children);
        Assert.Same(before.children[1].children[0], after.children[1].children[0]);
        Assert.Same(before.children[0].children[0], after.children[1].children[1]);

        WriteWords(rightItems, sibling, ulong.MaxValue);
        var missing = EveOnline64.ReadUITreeFromAddress(root, reader, maxDepth: 3, after);
        Assert.NotSame(after.children[1], missing.children[1]);
        Assert.Same(after.children[0], missing.children[0]);
        Assert.Same(after.children[1].children[0], Assert.Single(missing.children[1].children));

        WriteWords(rightList, 1, listType, 3);
        var unreadableList = EveOnline64.ReadUITreeFromAddress(root, reader, maxDepth: 3, after);
        Assert.NotSame(after.children[1], unreadableList.children[1]);
        Assert.True(unreadableList.children[1].children.IsDefault);

        (ulong address, byte[] listHeader, byte[] items) MakeParent(params ulong[] children)
        {
            var items = new byte[children.Length * 8];
            WriteWords(items, children);
            var listHeader = new byte[0x20];
            WriteWords(listHeader, 1, listType, (ulong)children.Length, memory.Add(items));
            var wrapper = memory.Words(0x18, 1, wrapperType, memory.Dict((childObjects, memory.Add(listHeader))));
            return (memory.Words(0x30, 1, parentType, memory.Dict((childKey, wrapper))), listHeader, items);
        }
    }

    [Fact]
    public void RejectsStaleInstancesWhenAnAddressIsReusedOrBecomesUnreadable()
    {
        var memory = new PythonMemory();
        var rootType = memory.Type("UIRoot");
        var newType = memory.Type("Container");
        var strType = memory.Type("str");
        var boolType = memory.Type("bool");
        var floatType = memory.Type("float");
        var visible = new byte[0x18];
        WriteWords(visible, 1, boolType, 1);
        var opacity = new byte[0x20];
        WriteWords(opacity, 1, floatType, BitConverter.DoubleToUInt64Bits(0.0));

        var dict =
            memory.Dict(
                (memory.String(strType, "_display"), memory.Add(visible)),
                (memory.String(strType, "_opacity"), memory.Add(opacity)));

        var header = new byte[0x30];
        WriteWords(header, 1, rootType, dict);
        var address = memory.Add(header);
        var unrelatedAddress = memory.Words(0x30, 1, rootType, dict);
        var reader = memory.Reader();
        var before = Read();

        var unrelated = EveOnline64.ReadUITreeFromAddress(unrelatedAddress, reader, maxDepth: 0, before);
        Assert.NotSame(before, unrelated);
        Assert.Equal(unrelatedAddress, unrelated.pythonObjectAddress);

        BinaryPrimitives.WriteUInt64LittleEndian(opacity.AsSpan(0x10), BitConverter.DoubleToUInt64Bits(-0.0));
        var changedFloat = Read(before);
        Assert.NotSame(before, changedFloat);

        Assert.Equal(
            long.MinValue,
            BitConverter.DoubleToInt64Bits(Assert.IsType<double>(changedFloat.dictEntriesOfInterest["_opacity"])));

        Assert.Same(before.dictEntriesOfInterest["_display"], changedFloat.dictEntriesOfInterest["_display"]);

        WriteWords(header, 1, newType, dict);
        var changedType = Read(changedFloat);
        Assert.NotSame(changedFloat, changedType);
        Assert.Equal("Container", changedType.pythonObjectTypeName);
        Assert.Same(changedType, Read(changedType));

        WriteWords(visible, 1, boolType, 0);
        Assert.Null(Read(changedType));

        WriteWords(header, 1, newType, ulong.MaxValue);
        Assert.Null(Read(changedType));

        WriteWords(header, 1, ulong.MaxValue, dict);
        Assert.Null(Read(changedType));

        UITreeNode Read(UITreeNode? existing = null) =>
            EveOnline64.ReadUITreeFromAddress(address, reader, maxDepth: 0, existing);
    }

    [Fact]
    public void RebuildsWhenAnAttributeDisappearsEvenIfAnotherSlotDuplicatesAnExistingKey()
    {
        var memory = new PythonMemory();
        var type = memory.Type("Container");
        var str = memory.Type("str");
        var integer = memory.Type("int");
        var heightKey = memory.String(str, "_height");
        var widthKey = memory.String(str, "_width");
        var value = memory.Words(0x18, 1, integer, 25);
        var originalDict = memory.Dict((heightKey, value), (widthKey, value));
        var changedDict = memory.Dict((heightKey, value), (heightKey, value));
        var header = new byte[0x30];
        WriteWords(header, 1, type, originalDict);
        var address = memory.Add(header);
        var reader = memory.Reader();
        var original = EveOnline64.ReadUITreeFromAddress(address, reader, maxDepth: 0);

        WriteWords(header, 1, type, changedDict);
        var changed = EveOnline64.ReadUITreeFromAddress(address, reader, maxDepth: 0, original);

        Assert.NotSame(original, changed);
        Assert.Single(changed.dictEntriesOfInterest);
        Assert.Same(original.dictEntriesOfInterest["_height"], changed.dictEntriesOfInterest["_height"]);
        Assert.False(changed.dictEntriesOfInterest.ContainsKey("_width"));
    }

    [Fact]
    public void DoesNotReuseBunchWhenNestedSignedZeroChanges()
    {
        var memory = new PythonMemory();
        var str = memory.Type("str");
        var floatType = memory.Type("float");
        var number = new byte[0x20];
        WriteWords(number, 1, floatType, BitConverter.DoubleToUInt64Bits(0.0));
        var bunch = memory.DictWithType(memory.Type("Bunch"), (memory.String(str, "_opacity"), memory.Add(number)));
        var root = memory.Words(0x30, 1, memory.Type("UIRoot"), memory.Dict((memory.String(str, "_sr"), bunch)));
        var reader = memory.Reader();
        var before = EveOnline64.ReadUITreeFromAddress(root, reader, maxDepth: 0);

        WriteWords(number, 1, floatType, BitConverter.DoubleToUInt64Bits(-0.0));
        var after = EveOnline64.ReadUITreeFromAddress(root, reader, maxDepth: 0, before);
        var newBunch = Assert.IsType<UITreeNode.Bunch>(after.dictEntriesOfInterest["_sr"]);

        Assert.NotSame(before, after);
        Assert.NotSame(before.dictEntriesOfInterest["_sr"], newBunch);
        Assert.Equal("-0", newBunch.entriesOfInterest.GetProperty("_opacity").GetRawText());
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

    static void WriteWords(Span<byte> destination, params ulong[] words)
    {
        for (var index = 0; index < words.Length; ++index)
            BinaryPrimitives.WriteUInt64LittleEndian(destination[(index * 8)..], words[index]);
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
            AddAt(address, bytes);
            return address;
        }

        public void AddAt(ulong address, byte[] bytes) =>
            regions.Add(new SampleMemoryRegion(address, (ulong)bytes.Length, bytes));

        public ulong Words(int size, params ulong[] words)
        {
            var bytes = new byte[size];
            WriteWords(bytes, words);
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
