using Pine.Core.Elm;
using Pine.Core.Encodings;
using Pine.Core.PineLanguage;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace read_memory_64_bit;

public partial class EveOnline64
{
    /// <summary>
    /// Encodes a snapshot as an Elm <c>Json.Encode.Value</c>, without serializing it to JSON text.
    /// </summary>
    /// <param name="reading">The unprojected memory reading.</param>
    /// <param name="previous">An earlier encoding from the same reading sequence, for subtree reuse.</param>
    /// <param name="includeOtherDictEntriesKeys">
    /// When false, applies the same projection as <see cref="UITreeNode.WithOtherDictEntriesRemoved"/>.
    /// </param>
    public static EncodedMemoryReading EncodeMemoryReadingToPine(
        UITreeNode reading,
        EncodedMemoryReading previous = null,
        bool includeOtherDictEntriesKeys = true)
    {
        ArgumentNullException.ThrowIfNull(reading);
        return EncodedMemoryReading.Encode(reading, previous, includeOtherDictEntriesKeys);
    }

    /// <summary>The encoded Elm JSON tree and its reusable encoding state.</summary>
    public sealed class EncodedMemoryReading
    {
        readonly PineMemoryReadingEncoder encoder;

        EncodedMemoryReading(PineValue value, PineMemoryReadingEncoder encoder)
        {
            Value = value;
            this.encoder = encoder;
        }

        public PineValue Value { get; }

        internal static EncodedMemoryReading Encode(
            UITreeNode reading,
            EncodedMemoryReading previous,
            bool includeOtherDictEntriesKeys)
        {
            var negativeSign = CultureInfo.CurrentCulture.NumberFormat.NegativeSign;

            var encoder =
                previous?.encoder is { } existing && existing.NegativeSign == negativeSign
                ?
                existing
                :
                new PineMemoryReadingEncoder(negativeSign);

            var value = encoder.EncodeNode(reading, includeOtherDictEntriesKeys);
            return ReferenceEquals(value, previous?.Value) ? previous : new(value, encoder);
        }
    }

    sealed class PineMemoryReadingEncoder(string negativeSign)
    {
        // The two projections cannot share a node's encoding. Weak keys do not retain retired snapshots.
        readonly ConditionalWeakTable<UITreeNode, PineValue> fullNodes = new();

        readonly ConditionalWeakTable<UITreeNode, PineValue> projectedNodes = new();

        readonly ConditionalWeakTable<Dictionary<string, object>, PineValue> entryMaps = new();

        public string NegativeSign { get; } = negativeSign;

        static readonly PineValue boolTag = StringEncoding.ValueFromString("BoolValue");

        static readonly PineValue intTag = StringEncoding.ValueFromString("IntValue");

        static readonly PineValue stringTag = StringEncoding.ValueFromString("StringValue");

        static readonly PineValue floatTag = StringEncoding.ValueFromString("FloatValue");

        static readonly PineValue arrayTag = StringEncoding.ValueFromString("ArrayValue");

        static readonly PineValue objectTag = StringEncoding.ValueFromString("ObjectValue");

        static readonly PineValue jsonNull = ElmValueEncoding.TagAsPineValue("NullValue", []);

        static readonly PineValue jsonFalse = Tag(boolTag, PineKernelValues.FalseValue);

        static readonly PineValue jsonTrue = Tag(boolTag, PineKernelValues.TrueValue);

        static readonly PineValue emptyArray = Tag(arrayTag, PineValue.EmptyList);

        static readonly PineValue emptyObject = Tag(objectTag, PineValue.EmptyList);

        static readonly PineValue addressKey =
            ElmValueEncoding.StringAsPineValue(nameof(UITreeNode.pythonObjectAddress));

        static readonly PineValue typeNameKey =
            ElmValueEncoding.StringAsPineValue(nameof(UITreeNode.pythonObjectTypeName));

        static readonly PineValue entriesKey =
            ElmValueEncoding.StringAsPineValue(nameof(UITreeNode.dictEntriesOfInterest));

        static readonly PineValue otherKeysKey =
            ElmValueEncoding.StringAsPineValue(nameof(UITreeNode.otherDictEntriesKeys));

        static readonly PineValue childrenKey = ElmValueEncoding.StringAsPineValue(nameof(UITreeNode.children));

        static readonly PineValue omittedOtherKeys = Pair(otherKeysKey, jsonNull);

        static readonly FrozenDictionary<string, PineValue> knownEntryKeys =
            DictEntriesOfInterestKeys.ToFrozenDictionary(
                key => key,
                ElmValueEncoding.StringAsPineValue,
                StringComparer.Ordinal);

        public PineValue EncodeNode(UITreeNode node, bool includeOtherDictEntriesKeys)
        {
            if (node is null)
                return jsonNull;

            var cache = includeOtherDictEntriesKeys ? fullNodes : projectedNodes;

            if (cache.TryGetValue(node, out var reused))
                return reused;

            var encoded =
                Object(
                    [
                        Pair(addressKey, String(node.pythonObjectAddress.ToString())),
                        Pair(typeNameKey, String(node.pythonObjectTypeName)),
                        Pair(entriesKey, EncodeEntries(node.dictEntriesOfInterest)),
                        includeOtherDictEntriesKeys
                        ?
                        Pair(otherKeysKey, EncodeOtherKeys(node.otherDictEntriesKeys))
                        :
                        omittedOtherKeys,
                        Pair(childrenKey, EncodeChildren(node.children, includeOtherDictEntriesKeys))
                    ]);

            return cache.GetOrAdd(node, encoded);
        }

        PineValue EncodeEntries(UITreeNode.Entries entries)
        {
            if (entries.Storage is not { } storage)
                return jsonNull;

            if (storage.Count is 0)
                return emptyObject;

            return
                entryMaps.GetOrAdd(
                    storage,
                    static (map, encoder) =>
                    {
                        var fields = new PineValue[map.Count];
                        var index = 0;

                        foreach (var (key, value) in map)
                            fields[index++] = Pair(key, encoder.EncodeEntry(value));

                        return Object(fields);
                    },
                    this);
        }

        PineValue EncodeEntry(object value) =>
            value switch
            {
                null => jsonNull,
                string text => String(text),
                bool boolean => boolean ? jsonTrue : jsonFalse,
                int integer => Int(integer),
                double number => Number(number),

                LargeInteger integer =>
                Object(
                    [
                        Pair(nameof(LargeInteger.@int), String(integer.@int.ToString())),
                        Pair(nameof(LargeInteger.int_low32), Int(integer.int_low32))
                    ]),

                ColorPercent color =>
                Object(
                    [
                        Pair(nameof(ColorPercent.aPercent), OptionalInt(color.aPercent)),
                        Pair(nameof(ColorPercent.rPercent), OptionalInt(color.rPercent)),
                        Pair(nameof(ColorPercent.gPercent), OptionalInt(color.gPercent)),
                        Pair(nameof(ColorPercent.bPercent), OptionalInt(color.bPercent))
                    ]),

                UITreeNode.DictEntryValueGenericRepresentation generic =>
                Object(
                    [
                        Pair(nameof(generic.address), String(generic.address.ToString())),
                        Pair(nameof(generic.pythonObjectTypeName), String(generic.pythonObjectTypeName))
                    ]),

                UITreeNode.Bunch bunch =>
                Object(
                    [Pair(nameof(bunch.entriesOfInterest), EncodeJsonElement(bunch.entriesOfInterest))]),

                // WithOtherDictEntriesRemoved projects children, not nodes embedded as dictionary values.
                UITreeNode link => EncodeNode(link, includeOtherDictEntriesKeys: true),

                _ =>
                throw new NotSupportedException($"Cannot encode memory reading entry of type '{value.GetType()}'.")
            };

        PineValue EncodeChildren(ImmutableArray<UITreeNode> children, bool includeOtherDictEntriesKeys)
        {
            if (children.IsDefault)
                return jsonNull;

            if (children.IsEmpty)
                return emptyArray;

            var items = new PineValue[children.Length];

            for (var index = 0; index < items.Length; ++index)
                items[index] = EncodeNode(children[index], includeOtherDictEntriesKeys);

            return Array(items);
        }

        static PineValue EncodeOtherKeys(ImmutableArray<string> keys)
        {
            if (keys.IsDefault)
                return jsonNull;

            if (keys.IsEmpty)
                return emptyArray;

            var items = new PineValue[keys.Length];

            for (var index = 0; index < items.Length; ++index)
                items[index] = String(keys[index]);

            return Array(items);
        }

        static PineValue EncodeJsonElement(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null:
                    return jsonNull;

                case JsonValueKind.True:
                    return jsonTrue;

                case JsonValueKind.False:
                    return jsonFalse;

                case JsonValueKind.String:
                    return String(element.GetString());

                case JsonValueKind.Number:
                    return Number(element.GetRawText());

                case JsonValueKind.Array:
                    {
                        if (element.GetArrayLength() is 0)
                            return emptyArray;

                        var items = new PineValue[element.GetArrayLength()];
                        var index = 0;

                        foreach (var item in element.EnumerateArray())
                            items[index++] = EncodeJsonElement(item);

                        return Array(items);
                    }

                case JsonValueKind.Object:
                    {
                        if (element.GetPropertyCount() is 0)
                            return emptyObject;

                        var fields = new PineValue[element.GetPropertyCount()];
                        var index = 0;

                        foreach (var property in element.EnumerateObject())
                            fields[index++] = Pair(property.Name, EncodeJsonElement(property.Value));

                        return Object(fields);
                    }

                default:
                    throw new JsonException($"Cannot encode JSON value of kind '{element.ValueKind}'.");
            }
        }

        static PineValue Number(double number)
        {
            if (!double.IsFinite(number))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(number),
                    number,
                    "Non-finite numbers are not valid in memory reading JSON.");
            }

            return Number(number.ToString(CultureInfo.InvariantCulture));
        }

        static PineValue Number(string token) =>
            // IntValue cannot preserve the legacy writer's spelling of negative zero.
            token != "-0" &&
            BigInteger.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)
            ?
            Int(integer)
            :
            Tag(floatTag, ElmValueEncoding.StringAsPineValue(token));

        static PineValue OptionalInt(int? integer) => integer is int value ? Int(value) : jsonNull;

        static PineValue Int(BigInteger value) => Tag(intTag, IntegerEncoding.EncodeSignedInteger(value));

        static PineValue String(string value) =>
            value is null ? jsonNull : Tag(stringTag, ElmValueEncoding.StringAsPineValue(value));

        static PineValue Pair(string key, PineValue value) =>
            Pair(
                knownEntryKeys.TryGetValue(key, out var encodedKey)
                ?
                encodedKey
                :
                ElmValueEncoding.StringAsPineValue(key),
                value);

        static PineValue Pair(PineValue key, PineValue value) => PineValue.List([key, value]);

        static PineValue Array(PineValue[] items) => Tag(arrayTag, PineValue.List(items));

        static PineValue Object(PineValue[] fields) => Tag(objectTag, PineValue.List(fields));

        static PineValue Tag(PineValue tagName, PineValue arg) =>
            PineValue.List([ElmValue.ElmChoiceTypeTagNameAsValue, tagName, arg]);
    }
}
