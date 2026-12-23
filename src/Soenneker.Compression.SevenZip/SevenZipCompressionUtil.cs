using Soenneker.Utils.MemoryStream;
using Soenneker.Utils.File.Abstract;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using SharpCompress.Archives;
using SharpCompress.Readers;
using SharpCompress.Archives.SevenZip;
using Soenneker.Compression.SevenZip.Abstract;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.Process.Abstract;
using Soenneker.Utils.Paths.Resources.Abstract;
using Soenneker.Utils.Runtime;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.String;
using System.Text;
using Soenneker.Utils.PooledStringBuilders;

namespace Soenneker.Compression.SevenZip;

/// <inheritdoc cref="ISevenZipCompressionUtil"/>
public sealed class SevenZipCompressionUtil : ISevenZipCompressionUtil
{
    private static readonly Action<ILogger, string, string, Exception?> _logExtracting =
        LoggerMessage.Define<string, string>(LogLevel.Information, default,
            "Extracting file ({file}) to temp dir ({dir})...");

    private static readonly Action<ILogger, string?, Exception?> _logNoMatches =
        LoggerMessage.Define<string?>(LogLevel.Warning, default,
            "No entries matched the specified filter '{filter}'.");

    private static readonly Action<ILogger, string, string, Exception?> _logExtracted =
        LoggerMessage.Define<string, string>(LogLevel.Information, default,
            "Finished extracting {fileName} to directory ({dir})");

    private static readonly Action<ILogger, string?, long, Exception?> _logEntry =
        LoggerMessage.Define<string?, long>(LogLevel.Debug, default,
            "Extracting {entry} ({size})...");

    private static readonly Action<ILogger, string, Exception?> _logRunning =
        LoggerMessage.Define<string>(LogLevel.Information, default,
            "Running bundled 7-Zip extraction with {exe}");

    private readonly ILogger<SevenZipCompressionUtil> _logger;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IProcessUtil _processUtil;
    private readonly IResourcesPathUtil _resourcesPathUtil;

    public SevenZipCompressionUtil(ILogger<SevenZipCompressionUtil> logger, IDirectoryUtil directoryUtil, IProcessUtil processUtil)
        : this(logger, directoryUtil, processUtil, new Soenneker.Utils.Paths.Resources.ResourcesPathUtil(directoryUtil))
    {
    }

    private readonly IFileUtil _fileUtil;

    public SevenZipCompressionUtil(ILogger<SevenZipCompressionUtil> logger, IDirectoryUtil directoryUtil, IProcessUtil processUtil,
        IResourcesPathUtil resourcesPathUtil)
        : this(logger, directoryUtil, processUtil, resourcesPathUtil,
            new Soenneker.Utils.File.FileUtil(NullLogger<Soenneker.Utils.File.FileUtil>.Instance, new MemoryStreamUtil()))
    {
    }

    public SevenZipCompressionUtil(ILogger<SevenZipCompressionUtil> logger, IDirectoryUtil directoryUtil, IProcessUtil processUtil,
        IResourcesPathUtil resourcesPathUtil, IFileUtil fileUtil)
    {
        _fileUtil = fileUtil;
        _logger = logger;
        _directoryUtil = directoryUtil;
        _processUtil = processUtil;
        _resourcesPathUtil = resourcesPathUtil;
    }

    public async ValueTask<string> ExtractAdvanced(string fileNamePath, string? specificFileFilter = null, bool isParallel = false,
        CancellationToken cancellationToken = default)
    {
        string tempDir = await _directoryUtil.CreateTempDirectory(cancellationToken)
                                             .NoSync();
        _logExtracting(_logger, fileNamePath, tempDir, null);

        try
        {
            // Full, normalized root used for traversal protection
            string rootFullPath = EnsureTrailingSeparator(Path.GetFullPath(tempDir));

            var fsOptions = new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                Options = FileOptions.SequentialScan
            };

            await using var stream = new FileStream(fileNamePath, fsOptions);
            await using IAsyncArchive archive = await SevenZipArchive.OpenAsyncArchive(stream, cancellationToken: cancellationToken)
                                                              .NoSync();

            // Materialize matching entries once; SevenZipArchiveEntry is a reference type
            // and we need a stable snapshot before extracting.
            List<(IArchiveEntry Entry, string Destination)> entries = new(capacity: 32);
            var destinationPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            await foreach (IArchiveEntry archiveEntry in archive.EntriesAsync.WithCancellation(cancellationToken))
            {
                // Fast rejects
                if (archiveEntry.IsDirectory)
                    continue;

                string? key = archiveEntry.Key;
                if (key.IsNullOrEmpty())
                    continue;

                if (!archiveEntry.LinkTarget.IsNullOrEmpty())
                    throw new InvalidDataException($"Archive entry is a symbolic link and cannot be extracted safely: {key}");

                if (specificFileFilter != null && !key.EndsWith(specificFileFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                string destinationPath = GetSafeDestinationPath(rootFullPath, key);
                if (!destinationPaths.Add(destinationPath))
                    throw new InvalidDataException($"Multiple archive entries resolve to the same destination: {key}");

                entries.Add((archiveEntry, destinationPath));
            }

            if (entries.Count == 0)
            {
                _logNoMatches(_logger, specificFileFilter, null);
                return tempDir;
            }

            if (entries.Count > 1 && await archive.IsSolidAsync().NoSync())
            {
                // Solid entries share a compression dictionary. Decode each block just once in archive order.
                var destinations = new Dictionary<string, string>(entries.Count, StringComparer.Ordinal);
                foreach ((IArchiveEntry entry, string destination) in entries)
                    destinations.Add(entry.Key!, destination);

                await using IAsyncReader reader = await archive.ExtractAllEntriesAsync().NoSync();
                while (await reader.MoveToNextEntryAsync(cancellationToken).NoSync())
                {
                    if (reader.Entry.IsDirectory || reader.Entry.Key is not string key || !destinations.Remove(key, out string? destination))
                        continue;

                    await _directoryUtil.Create(Path.GetDirectoryName(destination)!, true, cancellationToken).NoSync();
                    await reader.WriteEntryToFileAsync(destination, null, cancellationToken).NoSync();
                    if (destinations.Count == 0)
                        break;
                }

                if (destinations.Count != 0)
                    throw new InvalidDataException("The archive ended before all selected entries were extracted.");
            }
            else if (isParallel && entries.Count > 1)
            {
                // Concurrent seeks on the same archive stream can corrupt reads. Give each worker its own cursor.
                int workers = Math.Min(entries.Count, Math.Clamp(Environment.ProcessorCount, 1, 8));
                var tasks = new Task[workers];
                for (int i = 0; i < workers; i++)
                    tasks[i] = ExtractPartition(fileNamePath, entries, i, workers, cancellationToken);

                await Task.WhenAll(tasks).NoSync();
            }
            else
            {
                foreach ((IArchiveEntry entry, string destination) in entries)
                    await ProcessEntryInline(entry, destination, cancellationToken).NoSync();
            }

            _logExtracted(_logger, fileNamePath, tempDir, null);
            return tempDir;
        }
        catch
        {
            try
            {
                await _directoryUtil.DeleteIfExists(tempDir, CancellationToken.None).NoSync();
            }
            catch (Exception cleanupException)
            {
                _logger.LogWarning(cleanupException, "Could not remove incomplete extraction directory {dir}", tempDir);
            }

            throw;
        }
    }

    private async Task ExtractPartition(string fileNamePath, List<(IArchiveEntry Entry, string Destination)> entries, int index, int stride,
        CancellationToken cancellationToken)
    {
        if (index == 0)
        {
            for (int i = 0; i < entries.Count; i += stride)
                await ProcessEntryInline(entries[i].Entry, entries[i].Destination, cancellationToken).NoSync();

            return;
        }

        await using FileStream stream = _fileUtil.OpenRead(fileNamePath);
        await using IAsyncArchive archive = await SevenZipArchive.OpenAsyncArchive(stream, cancellationToken: cancellationToken).NoSync();
        await foreach (IArchiveEntry entry in archive.EntriesAsync.WithCancellation(cancellationToken))
        {
            if (entry.IsDirectory || entry.Key != entries[index].Entry.Key)
                continue;

            if (!entry.LinkTarget.IsNullOrEmpty())
                throw new InvalidDataException($"Archive entry is a symbolic link and cannot be extracted safely: {entry.Key}");

            await ProcessEntryInline(entry, entries[index].Destination, cancellationToken).NoSync();
            index += stride;
            if (index >= entries.Count)
                return;
        }

        throw new InvalidDataException("The archive ended before all selected entries were extracted.");
    }

    private async ValueTask ProcessEntryInline(IArchiveEntry entry, string destinationPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Ensure containing directory exists (cheap if already exists)
        string dir = Path.GetDirectoryName(destinationPath)!;

        await _directoryUtil.Create(dir, true, cancellationToken)
                            .NoSync();

        // Per-entry info logs can be *very* noisy/slow on big archives.
        if (_logger.IsEnabled(LogLevel.Debug))
            _logEntry(_logger, entry.Key, entry.Size, null);

        await entry.WriteToFileAsync(destinationPath, null, cancellationToken)
                   .NoSync();
    }

    private static string GetSevenZipExecutable()
    {
        if (RuntimeUtil.IsLinux())
            return "7zzs";

        if (RuntimeUtil.IsWindows())
            return "7za.exe";

        throw new PlatformNotSupportedException("7-Zip not supported on this OS.");
    }

    public async ValueTask<string> Extract(string archivePath, CancellationToken cancellationToken = default)
    {
        string executable = GetSevenZipExecutable();

        string tempDir = await _directoryUtil.CreateTempDirectory(cancellationToken)
                                             .NoSync();
        _logExtracting(_logger, archivePath, tempDir, null);

        try
        {
            string args = $"x {QuoteProcessArgument(archivePath)} {QuoteProcessArgument($"-o{tempDir}")} -y -bso0 -bsp0";

            _logRunning(_logger, executable, null);

            string executablePath = await _resourcesPathUtil.GetResourceFilePath(executable, cancellationToken)
                                                                .NoSync();

            _ = await _processUtil.Start(executablePath, null, args, cancellationToken: cancellationToken)
                                  .NoSync();

            _logger.LogInformation("7-Zip extraction complete");
            return tempDir;
        }
        catch
        {
            try
            {
                await _directoryUtil.DeleteIfExists(tempDir, CancellationToken.None).NoSync();
            }
            catch (Exception cleanupException)
            {
                _logger.LogWarning(cleanupException, "Could not remove incomplete extraction directory {dir}", tempDir);
            }

            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string EnsureTrailingSeparator(string path)
    {
        if (path.Length == 0)
            return path;

        char last = path[^1];
        if (last == Path.DirectorySeparatorChar || last == Path.AltDirectorySeparatorChar)
            return path;

        return path + Path.DirectorySeparatorChar;
    }

    private static string GetSafeDestinationPath(string rootFullPath, string entryKey)
    {
        // The normalized root already ends in a separator. Keep Path.Combine semantics for rooted entries.
        char separator = '/';
        string combined;
        if (Path.IsPathRooted(entryKey) || entryKey.StartsWith(separator))
        {
            combined = Path.Combine(rootFullPath, entryKey.Replace(separator, Path.DirectorySeparatorChar));
        }
        else
        {
            combined = string.Create(rootFullPath.Length + entryKey.Length, (rootFullPath, entryKey, separator), static (buffer, state) =>
            {
                state.rootFullPath.AsSpan().CopyTo(buffer);
                state.entryKey.AsSpan().Replace(buffer[state.rootFullPath.Length..], state.separator, Path.DirectorySeparatorChar);
            });
        }

        string full = Path.GetFullPath(combined);

        // Root already has trailing separator; this becomes a cheap prefix test.
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(rootFullPath, comparison))
            throw new InvalidOperationException($"Archive entry path escapes destination directory: {entryKey}");

        return full;
    }

    private static string QuoteProcessArgument(string argument)
    {
        using var builder = new PooledStringBuilder(argument.Length + 2);
        builder.Append('"');

        var backslashCount = 0;
        foreach (char character in argument)
        {
            if (character == '\\')
            {
                backslashCount++;
                continue;
            }

            if (character == '"')
            {
                builder.Append('\\', (backslashCount * 2) + 1);
                builder.Append('"');
            }
            else
            {
                builder.Append('\\', backslashCount);
                builder.Append(character);
            }

            backslashCount = 0;
        }

        builder.Append('\\', backslashCount * 2);
        builder.Append('"');
        return builder.ToString();
    }
}
