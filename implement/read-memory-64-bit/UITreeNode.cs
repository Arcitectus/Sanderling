using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace read_memory_64_bit;

public sealed record UITreeNode
{
    // The parser transfers ownership; none of these backing collections may be mutated afterward.
    internal UITreeNode(
        ulong pythonObjectAddress,
        string pythonObjectTypeName,
        Dictionary<string, object> dictEntriesOfInterest,
        string[] otherDictEntriesKeys,
        UITreeNode[] children)
    {
        this.pythonObjectAddress = pythonObjectAddress;
        this.pythonObjectTypeName = pythonObjectTypeName;
        this.dictEntriesOfInterest = new(dictEntriesOfInterest);
        this.otherDictEntriesKeys = ImmutableCollectionsMarshal.AsImmutableArray(otherDictEntriesKeys);
        this.children = ImmutableCollectionsMarshal.AsImmutableArray(children);
    }

    public ulong pythonObjectAddress { get; }

    public string pythonObjectTypeName { get; }

    [JsonIgnore]
    public Entries dictEntriesOfInterest { get; }

    [JsonIgnore]
    public ImmutableArray<string> otherDictEntriesKeys { get; }

    [JsonIgnore]
    public ImmutableArray<UITreeNode> children { get; }

    [JsonInclude, JsonPropertyName(nameof(dictEntriesOfInterest))]
    Entries? DictEntriesForJson => dictEntriesOfInterest.Storage is null ? null : dictEntriesOfInterest;

    [JsonInclude, JsonPropertyName(nameof(otherDictEntriesKeys))]
    ImmutableArray<string>? OtherKeysForJson => otherDictEntriesKeys.IsDefault ? null : otherDictEntriesKeys;

    [JsonInclude, JsonPropertyName(nameof(children))]
    ImmutableArray<UITreeNode>? ChildrenForJson => children.IsDefault ? null : children;

    public record DictEntryValueGenericRepresentation(
        ulong address,
        string pythonObjectTypeName);

    public record DictEntry(
        string key,
        object value);

    public sealed record Bunch
    {
        internal static readonly Bunch Empty =
            new(JsonSerializer.SerializeToElement(ImmutableDictionary<string, object>.Empty));

        internal Bunch(JsonElement entriesOfInterest) =>
            this.entriesOfInterest = entriesOfInterest;

        public JsonElement entriesOfInterest { get; }

        public bool Equals(Bunch other) =>
            ReferenceEquals(this, other) ||
            (other is not null && EntriesEqual(entriesOfInterest, other.entriesOfInterest));

        public override int GetHashCode() => JsonHashCode(entriesOfInterest);

        internal static bool EntriesEqual(JsonElement left, JsonElement right)
        {
            if (left.ValueKind != right.ValueKind)
                return false;

            switch (left.ValueKind)
            {
                case JsonValueKind.Object:
                    if (left.GetPropertyCount() != right.GetPropertyCount())
                        return false;

                    foreach (var property in left.EnumerateObject())
                    {
                        if (!right.TryGetProperty(property.Name, out var value) || !EntriesEqual(property.Value, value))
                            return false;
                    }

                    return true;

                case JsonValueKind.Array:
                    if (left.GetArrayLength() != right.GetArrayLength())
                        return false;

                    var rightItems = right.EnumerateArray();

                    foreach (var item in left.EnumerateArray())
                    {
                        rightItems.MoveNext();

                        if (!EntriesEqual(item, rightItems.Current))
                            return false;
                    }

                    return true;

                case JsonValueKind.Number:

                    // JSON equality ignores the sign of zero, but our serializer preserves it.
                    return
                        BitConverter.DoubleToInt64Bits(left.GetDouble()) ==
                        BitConverter.DoubleToInt64Bits(right.GetDouble()) &&
                        JsonElement.DeepEquals(left, right);

                default:
                    return JsonElement.DeepEquals(left, right);
            }
        }

        static int JsonHashCode(JsonElement element)
        {
            var hash = new HashCode();
            hash.Add(element.ValueKind);

            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    int propertyHashes = 0;
                    int propertyCount = 0;

                    foreach (var property in element.EnumerateObject())
                    {
                        propertyHashes ^=
                            HashCode.Combine(
                                StringComparer.Ordinal.GetHashCode(property.Name),
                                JsonHashCode(property.Value));

                        ++propertyCount;
                    }

                    hash.Add(propertyCount);
                    hash.Add(propertyHashes);
                    break;

                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                        hash.Add(JsonHashCode(item));

                    break;

                case JsonValueKind.String:
                    hash.Add(element.GetString(), StringComparer.Ordinal);
                    break;

                case JsonValueKind.Number:

                    // JSON numbers can compare equal despite different spellings (for example 1 and 1.0).
                    hash.Add(BitConverter.DoubleToInt64Bits(element.GetDouble()));
                    break;
            }

            return hash.ToHashCode();
        }
    }

    internal static void UseOwnedStorageForJson(JsonTypeInfo typeInfo)
    {
        // The built-in serializer can use the original collection converters without boxing the views.
        if (typeInfo.Type == typeof(UITreeNode))
        {
            UseStorage(
                typeInfo,
                nameof(dictEntriesOfInterest),
                static (UITreeNode node) => (IReadOnlyDictionary<string, object>)node.dictEntriesOfInterest.Storage);

            UseStorage(
                typeInfo,
                nameof(otherDictEntriesKeys),
                static (UITreeNode node) => ImmutableCollectionsMarshal.AsArray(node.otherDictEntriesKeys));

            UseStorage(
                typeInfo,
                nameof(children),
                static (UITreeNode node) => ImmutableCollectionsMarshal.AsArray(node.children));
        }

        static void UseStorage<TNode, TStorage>(JsonTypeInfo typeInfo, string name, Func<TNode, TStorage> getStorage)
            where TStorage : class
        {
            var properties = typeInfo.Properties;

            for (var index = 0; index < properties.Count; ++index)
            {
                if (properties[index].Name != name)
                    continue;

                var property = typeInfo.CreateJsonPropertyInfo(typeof(TStorage), name);
                property.Get = value => getStorage((TNode)value);
                properties[index] = property;
                return;
            }

            throw new InvalidOperationException($"Missing JSON property '{name}' on {typeInfo.Type.Name}.");
        }
    }

    public readonly struct Entries : IReadOnlyDictionary<string, object>, IEquatable<Entries>
    {
        static readonly Dictionary<string, object> Empty = [];

        readonly Dictionary<string, object> storage;

        internal Entries(Dictionary<string, object> ownedStorage) =>
            storage = ownedStorage;

        internal Dictionary<string, object> Storage => storage;

        Dictionary<string, object> PresentEntries => storage ?? Empty;

        public int Count => PresentEntries.Count;

        public IEnumerable<string> Keys => PresentEntries.Keys;

        public IEnumerable<object> Values => PresentEntries.Values;

        public object this[string key] => PresentEntries[key];

        public bool ContainsKey(string key) => PresentEntries.ContainsKey(key);

        public bool TryGetValue(string key, out object value) => PresentEntries.TryGetValue(key, out value);

        public Dictionary<string, object>.Enumerator GetEnumerator() => PresentEntries.GetEnumerator();

        IEnumerator<KeyValuePair<string, object>> IEnumerable<KeyValuePair<string, object>>.GetEnumerator() =>
            GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public bool Equals(Entries other)
        {
            if (ReferenceEquals(storage, other.storage))
                return true;

            if (storage is null || other.storage is null || storage.Count != other.storage.Count)
                return false;

            foreach (var (key, value) in storage)
            {
                if (!other.storage.TryGetValue(key, out var otherValue) || !EntryValuesEqual(value, otherValue))
                    return false;
            }

            return true;
        }

        public override bool Equals(object obj) => obj is Entries other && Equals(other);

        public override int GetHashCode()
        {
            if (storage is null)
                return -1;

            // Maps compare by key, independent of dictionary slot order.
            int entryHashes = 0;

            foreach (var (key, value) in storage)
                entryHashes ^= HashCode.Combine(StringComparer.Ordinal.GetHashCode(key), EntryValueHashCode(value));

            return HashCode.Combine(storage.Count, entryHashes);
        }

        internal static bool EntryValuesEqual(object left, object right) =>
            ReferenceEquals(left, right) ||
            (left is double a && right is double b
            ?
            BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b)
            :
            object.Equals(left, right));

        static int EntryValueHashCode(object value) =>
            value is double number
            ?
            BitConverter.DoubleToInt64Bits(number).GetHashCode()
            :
            value?.GetHashCode() ?? 0;
    }

    public bool Equals(UITreeNode other) =>
        ReferenceEquals(this, other) ||
        (other is not null &&
        ContentEquals(
            other.pythonObjectAddress,
            other.pythonObjectTypeName,
            other.dictEntriesOfInterest,
            other.otherDictEntriesKeys,
            other.children));

    public bool ContentEquals(
        ulong address,
        string typeName,
        Entries entries,
        ImmutableArray<string> otherKeys,
        ImmutableArray<UITreeNode> childNodes) =>
        pythonObjectAddress == address &&
        pythonObjectTypeName == typeName &&
        dictEntriesOfInterest.Equals(entries) &&
        SequenceEqual(otherDictEntriesKeys, otherKeys) &&
        SequenceEqual(children, childNodes);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(pythonObjectAddress);
        hash.Add(pythonObjectTypeName, StringComparer.Ordinal);
        hash.Add(dictEntriesOfInterest);
        AddSequenceHash(ref hash, otherDictEntriesKeys);
        AddSequenceHash(ref hash, children);
        return hash.ToHashCode();
    }

    static bool SequenceEqual<T>(ImmutableArray<T> left, ImmutableArray<T> right) where T : IEquatable<T> =>
        left == right || (!left.IsDefault && !right.IsDefault && left.AsSpan().SequenceEqual(right.AsSpan()));

    static void AddSequenceHash<T>(ref HashCode hash, ImmutableArray<T> sequence)
    {
        hash.Add(sequence.IsDefault ? -1 : sequence.Length);

        foreach (var item in sequence.AsSpan())
            hash.Add(item);
    }

    public IEnumerable<UITreeNode> EnumerateSelfAndDescendants()
    {
        yield return this;

        if (children.IsDefault)
            yield break;

        foreach (var child in children)
        {
            if (child is null)
                continue;

            foreach (var descendant in child.EnumerateSelfAndDescendants())
                yield return descendant;
        }
    }

    public UITreeNode WithOtherDictEntriesRemoved()
    {
        UITreeNode[] projectedChildren = null;

        if (!children.IsDefault)
        {
            projectedChildren = children.IsEmpty ? [] : new UITreeNode[children.Length];

            for (var index = 0; index < children.Length; ++index)
                projectedChildren[index] = children[index]?.WithOtherDictEntriesRemoved();
        }

        return
            new UITreeNode(
                pythonObjectAddress: pythonObjectAddress,
                pythonObjectTypeName: pythonObjectTypeName,
                dictEntriesOfInterest: dictEntriesOfInterest.Storage,
                otherDictEntriesKeys: null,
                children: projectedChildren);
    }
}
