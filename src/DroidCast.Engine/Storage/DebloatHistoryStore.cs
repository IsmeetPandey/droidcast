using System.Text.Json;
using DroidCast.Core.Contracts;

namespace DroidCast.Engine.Storage;

/// <summary>
/// Audit and restore-backup entry written before uninstalling a user-0 package.
/// </summary>
public sealed record DebloatHistoryEntry(string Serial, string PackageName, DateTimeOffset TimestampUtc);

/// <summary>
/// Atomic JSON persistence store for debloat uninstall history.
/// </summary>
public sealed class DebloatHistoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DebloatHistoryStore(string? filePath = null)
    {
        if (filePath is null)
        {
            _filePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DroidCast",
                "debloat_history.json");
            return;
        }

        Guard.Requires(!string.IsNullOrWhiteSpace(filePath), "Debloat history file path cannot be empty.");
        _filePath = filePath;
    }

    public string FilePath => _filePath;

    public async Task<IReadOnlyList<DebloatHistoryEntry>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await LoadUnlockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AppendAsync(DebloatHistoryEntry entry, CancellationToken cancellationToken = default)
    {
        Guard.AgainstNull(entry);
        Guard.Requires(!string.IsNullOrWhiteSpace(entry.Serial), "Device serial cannot be empty.");
        Guard.Requires(!string.IsNullOrWhiteSpace(entry.PackageName), "Package name cannot be empty.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<DebloatHistoryEntry> entries = await LoadUnlockedAsync(cancellationToken).ConfigureAwait(false);
            entries.Add(entry);
            await WriteAtomicUnlockedAsync(entries, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<DebloatHistoryEntry>> LoadUnlockedAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
        {
            return [];
        }

        await using FileStream stream = File.OpenRead(_filePath);
        List<DebloatHistoryEntry>? entries = await JsonSerializer.DeserializeAsync<List<DebloatHistoryEntry>>(
            stream,
            JsonOptions,
            cancellationToken).ConfigureAwait(false);

        return entries ?? [];
    }

    private async Task WriteAtomicUnlockedAsync(List<DebloatHistoryEntry> entries, CancellationToken cancellationToken)
    {
        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, entries, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }
}
