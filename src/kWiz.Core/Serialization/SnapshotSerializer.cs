using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using kWiz.Core.Models;

namespace kWiz.Core.Serialization;

public static class SnapshotSerializer
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false
    };

    public static async Task SaveSnapshotAsync(
        ScanResult scanResult,
        string outputGzPath,
        CancellationToken cancellationToken = default)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(outputGzPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var doc = new ScanSnapshotDocument
        {
            SchemaVersion = "1.0",
            Metadata = scanResult.Metadata,
            ExtensionBreakdown = scanResult.ExtensionStats.ToList(),
            Root = scanResult.Root
        };

        await using var fileStream = new FileStream(
            outputGzPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 65536,
            useAsync: true);
        await using var gzipStream = new GZipStream(fileStream, CompressionLevel.Optimal);
        await JsonSerializer.SerializeAsync(gzipStream, doc, SerializerOptions, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ScanResult> LoadSnapshotAsync(
        string inputGzPath,
        CancellationToken cancellationToken = default)
    {
        await using var fileStream = new FileStream(
            inputGzPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 65536,
            useAsync: true);
        await using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);

        ScanSnapshotDocument? doc = await JsonSerializer
            .DeserializeAsync<ScanSnapshotDocument>(gzipStream, SerializerOptions, cancellationToken)
            .ConfigureAwait(false);

        if (doc?.Root is null)
        {
            throw new InvalidDataException($"Snapshot file '{inputGzPath}' did not contain a valid root node.");
        }

        doc.Root.RestoreParentLinks();
        IReadOnlyList<ExtensionStat> stats = doc.ExtensionBreakdown.Count > 0
            ? doc.ExtensionBreakdown
            : TreeAggregator.AggregateAndSort(doc.Root);

        return new ScanResult
        {
            Root = doc.Root,
            ExtensionStats = stats,
            Metadata = doc.Metadata
        };
    }
}

public static class CsvExporter
{
    public static async Task ExportFlatInventoryAsync(
        FileNode root,
        string outputCsvPath,
        int maxRows = int.MaxValue,
        CancellationToken cancellationToken = default)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(outputCsvPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await using var stream = new FileStream(
            outputCsvPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 65536,
            useAsync: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        await writer.WriteLineAsync(
            "FullPath,Name,Type,SizeBytes,AllocatedBytes,PercentOfParent,FileCount,DirectoryCount,Extension,LastModifiedUtc")
            .ConfigureAwait(false);

        var stack = new Stack<FileNode>(256);
        stack.Push(root);
        int count = 0;

        while (stack.Count > 0 && count < maxRows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileNode node = stack.Pop();
            count++;

            string line = string.Join(",",
                EscapeCsv(node.FullPath),
                EscapeCsv(node.Name),
                node.IsDirectory ? "Directory" : "File",
                node.SizeBytes.ToString(CultureInfo.InvariantCulture),
                node.AllocatedBytes.ToString(CultureInfo.InvariantCulture),
                node.PercentOfParent.ToString("F2", CultureInfo.InvariantCulture),
                node.FileCount.ToString(CultureInfo.InvariantCulture),
                node.DirectoryCount.ToString(CultureInfo.InvariantCulture),
                EscapeCsv(node.Extension),
                node.LastModifiedUtc == default
                    ? string.Empty
                    : node.LastModifiedUtc.ToString("O", CultureInfo.InvariantCulture));

            await writer.WriteLineAsync(line).ConfigureAwait(false);

            for (int i = node.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(node.Children[i]);
            }
        }
    }

    public static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        return value;
    }
}
