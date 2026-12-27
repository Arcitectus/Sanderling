# Read Memory From the 64-Bit EVE Online Client

For a guide on the functionality not specific to EVE Online, see <https://github.com/Viir/bots/blob/main/guide/how-to-collect-samples-for-64-bit-memory-reading-development.md>

## read-memory-64-bit.exe

This software helps you read from 64-bit game client processes.

To download the latest version of `read-memory-64-bit.exe`, see the list of releases at <https://github.com/Arcitectus/Sanderling/releases>

### Interactive Guide

To see a guide on available (sub)commands, run the following command:

```
./read-memory-64-bit.exe  --help
```

### `--pid` option

The `--pid` option exists on several commands and lets us select a process to read from.
It specifies the ID of the game client process assigned by the Windows operating system. You can find this ID in the Windows Task Manager in the `PID` column in the `Processes` tab.

### save-process-sample

The `save-process-sample` command saves readable committed memory regions and before/after screenshots of the process's main window to a ZIP file. If memory capture or a screenshot fails, the command saves the data it collected, reports the problem and ZIP path, and exits with a nonzero status. See `copy-memory-log` in the ZIP for details.

Below is an example of a full command to use the tool:
```cmd
read-memory-64-bit.exe  save-process-sample  --pid=12345
```

### read-memory-eve-online

The `read-memory-eve-online` command produces an EVE Online memory reading of the given process. Supports saving to a JSON file using the `--output-file` option.

The JSON file format here is the same one you get when exporting the memory reading using the development tools in the BotLab client.

If you find the timing too tricky with the command-line interface or want to export from specific events of a larger session recording, exporting from the session timeline in BotLab is easier. After selecting an event in the bot session or play session, use the button labeled 'Export reading as JSON file' to get the memory reading in a separate file:

![Button to export EVE Online memory reading from event in a bot session](./../../guide/image/2022-10-25-eve-online-botlab-devtools-export-memory-reading-from-event-button.png)

## Memory reading tests

From the repository root, run the .NET 10 regression suite on Linux or Windows:

```sh
dotnet test --solution implement/read-memory-64-bit/Sanderling.slnx --configuration Release
```

The tests feed byte-array memory regions into the same parser used for live reads. They do not need EVE Online, a recorded process sample, or Windows APIs. Live process reads and screenshot capture still require Windows; `read-memory-eve-online --source-file` can read an existing sample on Linux.

The UI-root search scans each region in bounded, overlapping chunks using one reusable buffer. The parser reads directly into scratch buffers and caches decoded type names for the duration of a single tree read.

Parsed `UITreeNode` instances own their backing storage without copying it. The C# API exposes read-only attribute views, immutable child and key sequences (`IsDefault` means missing), and immutable JSON for `Bunch` values. The JSON format is unchanged. Equality and hashing are structural and computed only when requested: attributes are compared by key, children and other keys retain their order, and missing sequences differ from empty ones. Hash codes are for in-process use, not persistent IDs.

Call `EveOnline64.ReadUITreeFromAddress(address, reader, maxDepth, existingTree)` to offer a previously parsed tree for reuse. The reader still reads current memory: a node is reused only when its address, type, attributes, and ordered children match. If a node changes, its unchanged descendants and attribute storage can still be shared. The parser does not cache trees between calls. Use the unprojected tree returned by the parser, not the result of `WithOtherDictEntriesRemoved()`, to get the most reuse.

`EveOnline64.EncodeMemoryReadingToPine(reading, previousEncoding, includeOtherDictEntriesKeys: false)` encodes the unprojected snapshot as a Pine value representing Elm's `Json.Encode.Value`. `EncodedMemoryReading.Value` is the input to `Json.Decode.decodeValue`; retain the encoding alongside the original reading to reuse unchanged nodes on the next call. The `false` option applies the legacy `WithOtherDictEntriesRemoved()` projection without copying the snapshot. Omit it for the full reading. The text serializer remains available for exports and text-only transports.

To print the warmed latency of reading, encoding, and parsing the overview fixtures through `parseUITreeWithDisplayRegionFromUITree`, along with managed allocations during encoding, run:

```sh
dotnet test --solution implement/read-memory-64-bit/Sanderling.slnx --configuration Release --output Detailed \
  -- --filter-method '*ProfilePineElmMemoryReadingAndDisplayRegionParsing' --show-stdout All
```

Both paths run the checked-in alternate UI parser on PineVM: the comparison measures JSON text versus a direct Pine value, excluding Elm compilation, live process I/O, and BotLab transport.

## Sources

+ Discussion of the approach to read the UI Tree from the EVE Online client process. (Artifacts for 32-bit back then):
https://forum.botlab.org/t/advanced-do-it-yourself-memory-reading-in-eve-online/68

I found some articles that might help understand CPython in general:

+ Your Guide to the CPython Source Code: [https://realpython.com/cpython-source-code-guide/#memory-management-in-cpython](https://realpython.com/cpython-source-code-guide/#memory-management-in-cpython)
+ Python consumes a lot of memory or how to reduce the size of objects? [https://habr.com/en/post/458518/](https://habr.com/en/post/458518/)
