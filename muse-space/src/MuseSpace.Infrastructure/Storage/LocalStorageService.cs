using Microsoft.Extensions.Options;
using MuseSpace.Application.Abstractions.Storage;
using MuseSpace.Infrastructure.Story;

namespace MuseSpace.Infrastructure.Storage;

/// <summary>
/// 基于本地文件系统的存储实现。开发阶段使用，后续可替换为 COS/MinIO。
/// 文件根目录：{DataOptions.BasePath}/files/
/// </summary>
public sealed class LocalStorageService : IStorageService
{
    private readonly string _basePath;
    private readonly Lazy<Guid> _storageId;

    public Guid StorageId => _storageId.Value;

    public LocalStorageService(IOptions<DataOptions> options)
    {
        _basePath = Path.GetFullPath(Path.Combine(options.Value.BasePath, "files"));
        Directory.CreateDirectory(Path.Combine(_basePath, "raw"));
        _storageId = new Lazy<Guid>(ReadOrCreateStorageId);
    }

    public async Task SaveAsync(string key, Stream content, CancellationToken ct = default)
    {
        var fullPath = GetFullPath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await using var fs = File.Create(fullPath);
        await content.CopyToAsync(fs, ct);
    }

    public Task<Stream> OpenReadAsync(string key, CancellationToken ct = default)
    {
        var fullPath = GetFullPath(key);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"File not found: {key}", fullPath);
        Stream stream = File.OpenRead(fullPath);
        return Task.FromResult(stream);
    }

    public Task<bool> ExistsAsync(string key, CancellationToken ct = default)
        => Task.FromResult(File.Exists(GetFullPath(key)));

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        var fullPath = GetFullPath(key);
        File.Delete(fullPath);
        return Task.CompletedTask;
    }

    private string GetFullPath(string key)
    {
        var fullPath = Path.GetFullPath(Path.Combine(_basePath, key));
        var relativePath = Path.GetRelativePath(_basePath, fullPath);
        if (relativePath is "." or ".." || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relativePath))
            throw new ArgumentException("Storage key must resolve to a file inside the storage directory.", nameof(key));
        return fullPath;
    }

    private Guid ReadOrCreateStorageId()
    {
        var marker = Path.Combine(_basePath, ".storage-id");
        if (File.Exists(marker))
            return Guid.Parse(File.ReadAllText(marker));

        var id = Guid.NewGuid();
        var temporaryMarker = marker + "." + id;
        try
        {
            File.WriteAllText(temporaryMarker, id.ToString());
            File.Move(temporaryMarker, marker);
            return id;
        }
        catch (IOException) when (File.Exists(marker))
        {
            return Guid.Parse(File.ReadAllText(marker));
        }
        finally
        {
            File.Delete(temporaryMarker);
        }
    }
}
