using Pine.Core.CodeAnalysis;
using Pine.Core.Elm;
using Pine.Core.Elm.ElmInElm;
using Pine.Core.Files;
using Pine.Core.IntermediateVM;
using Pine.Core.PineLanguage;
using Pine.Core.Runtime;
using Pine.Core.Runtime.IntermediateVM;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Xunit;

namespace read_memory_64_bit.Tests;

public partial class EveOnline64Tests
{
    const string EncodeModule =
        """
        module MemoryReadingEncode exposing (render)

        import Json.Encode

        render : Json.Encode.Value -> String
        render value =
            Json.Encode.encode 0 value
        """;

    const string ParseModule =
        """
        module MemoryReadingProfile exposing (parseText, parseValue)

        import EveOnline.MemoryReading as MemoryReading
        import EveOnline.ParseUserInterface as UI
        import Json.Decode
        import Json.Encode

        parseText : String -> Result Json.Decode.Error UI.UITreeNodeWithDisplayRegion
        parseText text =
            MemoryReading.decodeMemoryReadingFromString text
                |> Result.map UI.parseUITreeWithDisplayRegionFromUITree

        parseValue : Json.Encode.Value -> Result Json.Decode.Error UI.UITreeNodeWithDisplayRegion
        parseValue value =
            MemoryReading.decodeMemoryReadingFromValue value
                |> Result.map UI.parseUITreeWithDisplayRegionFromUITree
        """;

    static readonly Lazy<PineValue> RenderFunction =
        new(
            () => CompileElm(BundledFiles.ElmKernelModulesDefault.Value, "MemoryReadingEncode", EncodeModule)["render"]);

    [Fact]
    public void PineEncodingRendersTheSameJsonAsTheLegacySerializer()
    {
        var vm = CreateMemoryReadingVm();
        EveOnline64.EncodedMemoryReading? previous = null;
        UITreeNode? previousReading = null;

        for (var index = 1; index <= 5; ++index)
        {
            var (_, address, reader) = ReadOverviewFixture(index);
            var reading = EveOnline64.ReadUITreeFromAddress(address, reader, maxDepth: 99, previousReading);

            var full = EveOnline64.EncodeMemoryReadingToPine(reading, previous);
            var projected = EveOnline64.EncodeMemoryReadingToPine(reading, full, includeOtherDictEntriesKeys: false);

            Assert.Equal(EveOnline64.SerializeMemoryReadingNodeToJson(reading), RenderJson(vm, full.Value));

            Assert.Equal(
                EveOnline64.SerializeMemoryReadingNodeToJson(reading.WithOtherDictEntriesRemoved()),
                RenderJson(vm, projected.Value));

            previous = projected;
            previousReading = reading;
        }
    }

    [Fact]
    public void PineEncodingPreservesNestedEntryShapesNumbersAndEscapedText()
    {
        var memory = new PythonMemory();
        var strType = memory.Type("str");
        var textKey = memory.String(strType, "_text");
        var numberKey = memory.String(strType, "typeID");
        var big = memory.Words(0x18, 1, memory.Type("int"), unchecked((ulong)-4294967297L));
        var floatType = memory.Type("float");
        var negativeZero = memory.Words(0x20, 1, floatType, BitConverter.DoubleToUInt64Bits(-0d));
        var exponent = memory.Words(0x20, 1, floatType, BitConverter.DoubleToUInt64Bits(2.5e-100));
        var alpha = memory.Words(0x20, 1, floatType, BitConverter.DoubleToUInt64Bits(0.75));
        var color = memory.Words(0x18, 1, memory.Type("PyColor"), memory.Dict((memory.String(strType, "_a"), alpha)));
        var bunch = memory.DictWithType(memory.Type("Bunch"), (numberKey, big));
        var text = "Caf\u00e9 \U0001f600 <\"\\>\n";

        var unicode =
            memory.Words(
                0x20,
                1,
                memory.Type("unicode"),
                (ulong)text.Length,
                memory.Add(Encoding.Unicode.GetBytes(text)));

        var link =
            memory.Words(
                0x40,
                1,
                memory.Type("Link"),
                0,
                memory.DictWithType(memory.Type("dict"), (textKey, unicode), (numberKey, big)));

        var generic = memory.Words(0x20, 1, memory.Type("Other"));
        var display = memory.Words(0x18, 1, memory.Type("bool"), 1);

        var root =
            memory.Words(
                0x30,
                1,
                memory.Type("UIRoot"),
                memory.Dict(
                    (memory.String(strType, "_setText"), link),
                    (memory.String(strType, "_sr"), bunch),
                    (memory.String(strType, "_color"), color),
                    (memory.String(strType, "_lastValue"), exponent),
                    (memory.String(strType, "_displayX"), negativeZero),
                    (memory.String(strType, "_display"), display),
                    (memory.String(strType, "_hint"), generic),
                    (memory.String(strType, "unrelated"), big)));

        var reading = EveOnline64.ReadUITreeFromAddress(root, memory.Reader(), maxDepth: 99);
        var encoded = EveOnline64.EncodeMemoryReadingToPine(reading);
        var vm = CreateMemoryReadingVm();

        AssertJson(reading, encoded.Value);
        var projected = EveOnline64.EncodeMemoryReadingToPine(reading, encoded, includeOtherDictEntriesKeys: false);
        AssertJson(reading.WithOtherDictEntriesRemoved(), projected.Value);
        Assert.NotSame(encoded.Value, projected.Value);
        var entriesKey = ElmValueEncoding.StringAsPineValue("dictEntriesOfInterest");
        Assert.Same(ReadJsonField(encoded.Value, entriesKey), ReadJsonField(projected.Value, entriesKey));
        Assert.Same(encoded.Value, EveOnline64.EncodeMemoryReadingToPine(reading, projected).Value);

        void AssertJson(UITreeNode legacyReading, PineValue encodedValue)
        {
            using var expected = JsonDocument.Parse(EveOnline64.SerializeMemoryReadingNodeToJson(legacyReading));
            using var actual = JsonDocument.Parse(RenderJson(vm, encodedValue));
            // Elm and System.Text.Json escape non-ASCII and HTML characters differently.
            Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
            var entries = actual.RootElement.GetProperty("dictEntriesOfInterest");
            Assert.Equal("-0", entries.GetProperty("_displayX").GetRawText());

            Assert.Equal(
                text,
                entries.GetProperty("_setText").GetProperty("dictEntriesOfInterest").GetProperty("_text").GetString());
        }
    }

    [Fact]
    public void PineEncodingReusesUnchangedNodesAcrossReadings()
    {
        UITreeNode? previousReading = null;
        EveOnline64.EncodedMemoryReading? previousEncoding = null;
        Dictionary<ulong, (UITreeNode Source, PineValue Value)>? previousNodes = null;
        var childrenKey = ElmValueEncoding.StringAsPineValue("children");

        for (var index = 1; index <= 5; ++index)
        {
            var (_, address, reader) = ReadOverviewFixture(index);
            var reading = EveOnline64.ReadUITreeFromAddress(address, reader, maxDepth: 99, previousReading);

            var encoded =
                EveOnline64.EncodeMemoryReadingToPine(reading, previousEncoding, includeOtherDictEntriesKeys: false);

            Assert.Same(
                encoded,
                EveOnline64.EncodeMemoryReadingToPine(reading, encoded, includeOtherDictEntriesKeys: false));

            Assert.Equal(
                EveOnline64.EncodeMemoryReadingToPine(reading, includeOtherDictEntriesKeys: false).Value,
                encoded.Value);

            var nodes = IndexNodes(reading, encoded.Value).ToDictionary(item => item.Source.pythonObjectAddress);

            if (previousNodes is not null)
            {
                var hits = 0;

                foreach (var (nodeAddress, node) in nodes)
                {
                    if (previousNodes.TryGetValue(nodeAddress, out var prior) &&
                        ReferenceEquals(node.Source, prior.Source))
                    {
                        Assert.Same(prior.Value, node.Value);
                        ++hits;
                    }
                }

                Assert.True(hits > 100, $"Expected reuse on reading {index}, got {hits} unchanged nodes.");
                Assert.NotSame(previousEncoding!.Value, encoded.Value);
            }

            previousReading = reading;
            previousEncoding = encoded;
            previousNodes = nodes;
        }

        IEnumerable<(UITreeNode Source, PineValue Value)> IndexNodes(UITreeNode source, PineValue value)
        {
            yield return (source, value);

            if (source.children.IsDefaultOrEmpty)
                yield break;

            var (_, array) = ReadTag(ReadJsonField(value, childrenKey));
            var items = ((PineValue.ListValue)array.Span[0]).Items;
            Assert.Equal(source.children.Length, items.Length);

            for (var index = 0; index < items.Length; ++index)
            {
                foreach (var child in IndexNodes(source.children[index], items.Span[index]))
                    yield return child;
            }
        }
    }

    [Fact]
    public void ProfilePineElmMemoryReadingAndDisplayRegionParsing()
    {
        var source = LoadUiParserSources();
        var functions = CompileElm(source, "MemoryReadingProfile", ParseModule);
        var textVm = CreateMemoryReadingVm();
        var valueVm = CreateMemoryReadingVm();

        var (_, warmAddress, warmReader) = ReadOverviewFixture(1);
        var previousReading = EveOnline64.ReadUITreeFromAddress(warmAddress, warmReader, maxDepth: 99);

        var previousEncoding =
            EveOnline64.EncodeMemoryReadingToPine(previousReading, includeOtherDictEntriesKeys: false);

        AssertSameParsedTree(
            Apply(textVm, functions["parseText"], ToLegacyInput(previousReading)),
            Apply(valueVm, functions["parseValue"], previousEncoding.Value));

        for (var index = 2; index <= 5; ++index)
        {
            var (_, address, reader) = ReadOverviewFixture(index);

            var (reading, readTime, _) =
                Measure(
                    () => EveOnline64.ReadUITreeFromAddress(address, reader, maxDepth: 99, previousReading));

            var (legacyInput, textEncodeTime, textEncodeBytes) = Measure(() => ToLegacyInput(reading));

            var (directInput, valueEncodeTime, valueEncodeBytes) =
                Measure(
                    () =>
                    EveOnline64.EncodeMemoryReadingToPine(
                        reading,
                        previousEncoding,
                        includeOtherDictEntriesKeys: false));

            var (legacyParsed, textParseTime, _) = Measure(() => Apply(textVm, functions["parseText"], legacyInput));

            var (directParsed, valueParseTime, _) =
                Measure(() => Apply(valueVm, functions["parseValue"], directInput.Value));

            AssertSameParsedTree(legacyParsed, directParsed);

            TestContext.Current.TestOutputHelper!.WriteLine(
                $"Overview {index:00} ({reading.EnumerateSelfAndDescendants().Count()} nodes): read {readTime.TotalMilliseconds:F2} ms; " +
                $"JSON text encode {textEncodeTime.TotalMilliseconds:F2} ms ({textEncodeBytes:N0} B) + Elm parse {textParseTime.TotalMilliseconds:F2} ms " +
                $"= {(readTime + textEncodeTime + textParseTime).TotalMilliseconds:F2} ms total; " +
                $"Pine value encode {valueEncodeTime.TotalMilliseconds:F2} ms ({valueEncodeBytes:N0} B) + Elm parse {valueParseTime.TotalMilliseconds:F2} ms " +
                $"= {(readTime + valueEncodeTime + valueParseTime).TotalMilliseconds:F2} ms total.");

            previousReading = reading;
            previousEncoding = directInput;
        }

        static PineValue ToLegacyInput(UITreeNode reading) =>
            ElmValueEncoding.StringAsPineValue(
                EveOnline64.SerializeMemoryReadingNodeToJson(reading.WithOtherDictEntriesRemoved()));

        static void AssertSameParsedTree(PineValue legacy, PineValue direct)
        {
            Assert.Equal("Ok", ReadTag(direct).tagName);
            Assert.Equal(legacy, direct);
        }

        static (T value, TimeSpan elapsed, long allocatedBytes) Measure<T>(Func<T> run)
        {
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var started = Stopwatch.GetTimestamp();
            var value = run();
            return (value, Stopwatch.GetElapsedTime(started), GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);
        }
    }

    static FileTree LoadUiParserSources()
    {
        var sourceDirectory = Path.Combine(AppContext.BaseDirectory, "TestData", "Elm");
        var tree = BundledFiles.ElmKernelModulesDefault.Value;

        foreach (var module in new[] { "MemoryReading.elm", "ParseUserInterface.elm" })
        {
            tree =
                tree.SetNodeAtPathSorted(
                    [
                    module
                    ],
                    FileTree.File(File.ReadAllBytes(Path.Combine(sourceDirectory, module))));
        }

        return tree;
    }

    static IReadOnlyDictionary<string, PineValue> CompileElm(FileTree tree, string moduleName, string moduleSource)
    {
        string[] modulePath = [moduleName + ".elm"];
        var sources = tree.SetNodeAtPathSorted(modulePath, FileTree.File(Encoding.UTF8.GetBytes(moduleSource)));

        var compilation =
            ElmSourceCompilation.CompileInteractiveEnvironmentFromFiles(sources, [modulePath])
            .Extract(error => throw new InvalidOperationException(error));

        var evaluated =
            ElmSourceCompilation.EvaluateZeroParameterRoots(
                compilation.compiledEnvValue,
                DirectInterpreter.WithLocalEvalCache(new PineVMParseCache()))
            .Extract(error => throw new InvalidOperationException(error));

        return
            ElmInteractiveEnvironment.ParseInteractiveEnvironment(evaluated)
            .Extract(error => throw new InvalidOperationException(error)).Modules.Single(
                module => module.moduleName == moduleName)
            .moduleContent.FunctionDeclarations;
    }

    static PineVM CreateMemoryReadingVm() =>
        PineVM.CreateCustom(
            evalCache: null,
            evaluationConfigDefault: null,
            reportFunctionApplication: null,
            compilationEnvClasses: null,
            disableReductionInCompilation: false,
            selectPrecompiled: null,
            skipInlineForExpression: null,
            enableTailRecursionOptimization: true,
            parseCache: null,
            precompiledLeaves: SetupVM.DefaultPrecompiledLeaves,
            reportEnterPrecompiledLeaf: null,
            reportExitPrecompiledLeaf: null,
            optimizationParametersSerial: null,
            cacheFileStore: null);

    static readonly PineVM.EvaluationConfig MemoryReadingEvalConfig =
        new(InvocationCountLimit: 80_000_000, LoopIterationCountLimit: 80_000_000, StackDepthLimit: 100_000);

    static PineValue Apply(PineVM vm, PineValue function, PineValue argument) =>
        vm.EvaluateExpressionOnCustomStack(
            new Expression.Eval(Expression.LitralInst(function), Expression.LitralInst(argument)),
            PineValue.EmptyBlob,
            MemoryReadingEvalConfig)
        .Extract(error => throw new InvalidOperationException(error.ToString())).ReturnValue.Evaluate();

    static (string tagName, ReadOnlyMemory<PineValue> args) ReadTag(PineValue tagged) =>
        ElmValueEncoding.ParseAsTag(tagged).Extract(error => throw new InvalidOperationException(error));

    static PineValue ReadJsonField(PineValue jsonObject, PineValue key)
    {
        var (tag, args) = ReadTag(jsonObject);
        Assert.Equal("ObjectValue", tag);

        foreach (var field in ((PineValue.ListValue)args.Span[0]).Items.Span)
        {
            var pair = ((PineValue.ListValue)field).Items.Span;

            if (pair[0].Equals(key))
                return pair[1];
        }

        throw new InvalidOperationException("The expected field was not found in the encoded JSON object.");
    }

    static string RenderJson(PineVM vm, PineValue value) =>
        ElmValueEncoding.PineValueAsElmValue(Apply(vm, RenderFunction.Value, value), null, null)
        .Extract(error => throw new InvalidOperationException(error)) is ElmValue.ElmString text
        ?
        text.Value
        :
        throw new InvalidOperationException("Elm JSON encoder did not return a string.");
}
