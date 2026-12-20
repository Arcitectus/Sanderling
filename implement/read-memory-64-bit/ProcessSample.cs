using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace read_memory_64_bit;


public class ProcessSample
{
    static public byte[] ZipArchiveFromProcessSample(
        IImmutableList<SampleMemoryRegion> memoryRegions,
        IImmutableList<string> logEntries,
        byte[] beginMainWindowClientAreaScreenshotBmp,
        byte[] endMainWindowClientAreaScreenshotBmp)
    {
        var screenshotEntriesCandidates =
            new[]
            {
                (name: "begin-main-window-client-area.bmp",
                content: beginMainWindowClientAreaScreenshotBmp),
                (name: "end-main-window-client-area.bmp",
                content: endMainWindowClientAreaScreenshotBmp),
            };

        var screenshotEntries =
            screenshotEntriesCandidates
            .Where(filePathAndContent => filePathAndContent.content is not null)
            .Select(entry => (entry.name, content: new ReadOnlyMemory<byte>(entry.content)));

        var zipArchiveEntries =
            memoryRegions
            .Select(region => (name: $"Process/Memory/0x{region.baseAddress:X}", content: region.content.Value))
            .Append(("copy-memory-log", System.Text.Encoding.UTF8.GetBytes(string.Join("\n", logEntries))))
            .Concat(screenshotEntries);

        return Pine.Core.Files.ZipArchive.ZipArchiveFromFiles(zipArchiveEntries);
    }

    static public (IImmutableList<SampleMemoryRegion> memoryRegions, IImmutableList<string> copyMemoryLog) ProcessSampleFromZipArchive(
        byte[] sampleFile)
    {
        var files = ReadZipEntries(sampleFile);

        IEnumerable<(IImmutableList<string> filePath, byte[] fileContent)> GetFilesInDirectory(
            IImmutableList<string> directory)
        {
            foreach (var fileFullPathAndContent in files)
            {
                var fullPath = fileFullPathAndContent.name.Split(['/', '\\']);

                if (!fullPath.Take(directory.Count).SequenceEqual(directory))
                    continue;

                yield return (fullPath.Skip(directory.Count).ToImmutableList(), fileFullPathAndContent.content);
            }
        }

        var memoryRegions =
            GetFilesInDirectory(ImmutableList.Create("Process", "Memory"))
            .Where(fileSubpathAndContent => fileSubpathAndContent.filePath.Count is 1)
            .Select(
                fileSubpathAndContent =>
                {
                    var baseAddressBase16 =
                        System.Text.RegularExpressions.Regex.Match(fileSubpathAndContent.filePath.Single(), @"0x(.+)").Groups[1]
                        .Value;

                    var baseAddress = ulong.Parse(baseAddressBase16, System.Globalization.NumberStyles.HexNumber);

                    return
                        new SampleMemoryRegion(
                            baseAddress,
                            length: (ulong)fileSubpathAndContent.fileContent.LongLength,
                            content: fileSubpathAndContent.fileContent);
                }).ToImmutableList();

        return (memoryRegions, null);
    }

    static IEnumerable<(string name, byte[] content)> ReadZipEntries(byte[] sampleFile)
    {
        // Read directly from the sample buffer rather than copying the whole ZIP.
        using var archive = new ZipArchive(new MemoryStream(sampleFile), ZipArchiveMode.Read);

        foreach (var entry in archive.Entries)
        {
            using var entryStream = entry.Open();
            using var memoryStream = new MemoryStream();
            entryStream.CopyTo(memoryStream);

            var content = memoryStream.ToArray();

            if (content.LongLength != entry.Length)
            {
                throw new InvalidDataException(
                    $"Error trying to read entry '{entry.FullName}': got {content.LongLength} bytes instead of {entry.Length}.");
            }

            yield return (entry.FullName, content);
        }
    }
}

public record SampleMemoryRegion(
    ulong baseAddress,
    ulong length,
    ReadOnlyMemory<byte>? content);

