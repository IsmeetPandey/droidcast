using System.Text.Json;
using DroidCast.Core.Contracts;

namespace DroidCast.Engine.Storage;

/// <summary>
/// Persisted device metadata for wireless reconnection.
/// </summary>
public sealed record SavedDeviceRecord(string Serial, string Model, string LastIp, int Port);

/// <summary>
/// Atomic JSON persistence store for saved Android devices.
/// </summary>
public sealed class DeviceStore : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DeviceStore(string? filePath = null)
    {
        if (filePath is null)
        {
            _filePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DroidCast",
                "devices.json");
            return;
        }

        Guard.Requires(!string.IsNullOrWhiteSpace(filePath), "Device store file path cannot be empty.");
        _filePath = filePath;
    }

    public string FilePath => _filePath;

    public void Dispose() => _gate.Dispose();

    public async Task<IReadOnlyList<SavedDeviceRecord>> LoadAsync(CancellationToken cancellationToken = default)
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

    public async Task UpsertAsync(SavedDeviceRecord record, CancellationToken cancellationToken = default)
    {
        Guard.AgainstNull(record);
        Guard.Requires(!string.IsNullOrWhiteSpace(record.Serial), "Device serial cannot be empty.");
        Guard.InRange(record.Port, 1, 65535);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<SavedDeviceRecord> records = await LoadUnlockedAsync(cancellationToken).ConfigureAwait(false);
            int existingIndex = records.FindIndex(d => string.Equals(d.Serial, record.Serial, StringComparison.Ordinal));
            if (existingIndex >= 0)
            {
                records[existingIndex] = record;
            }
            else
            {
                records.Add(record);
            }

            await WriteAtomicUnlockedAsync(records, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<SavedDeviceRecord>> LoadUnlockedAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
        {
            return [];
        }

        if (new FileInfo(_filePath).Length == 0)
        {
            QuarantineCorruptFile();
            return [];
        }

        try
        {
            List<SavedDeviceRecord?>? records;
            await using (FileStream stream = File.OpenRead(_filePath))
            {
                records = await JsonSerializer.DeserializeAsync<List<SavedDeviceRecord?>>(
                    stream,
                    JsonOptions,
                    cancellationToken).ConfigureAwait(false);
            }

            return records?
                .Where(r => r is not null)
                .Select(r => r!)
                .ToList() ?? [];
        }
        catch (JsonException)
        {
            QuarantineCorruptFile();
            return [];
        }
    }

    private void QuarantineCorruptFile()
    {
        string corruptPath = $"{_filePath}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
        File.Move(_filePath, corruptPath, overwrite: true);
    }

    private async Task WriteAtomicUnlockedAsync(List<SavedDeviceRecord> records, CancellationToken cancellationToken)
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
                await JsonSerializer.SerializeAsync(stream, records, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp file.
            }
        }
    }
}
