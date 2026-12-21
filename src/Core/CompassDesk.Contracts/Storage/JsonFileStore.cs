using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CompassDesk.Contracts.Storage;

/// <summary>
/// 原子化 UTF-8 JSON 文件存储工具，供内核、本体模块及第三方插件复用，
/// 防止写入中途中断导致配置文件损坏。
/// </summary>
public static class JsonFileStore
{
    public static readonly JsonSerializerOptions DefaultOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    public static async Task<T?> LoadAsync<T>(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path))
        {
            return default;
        }

        var json = await File.ReadAllTextAsync(path, Encoding.UTF8, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(json, DefaultOptions);
    }

    public static async Task SaveAsync<T>(string path, T data, CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(data, DefaultOptions);
        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";

        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await File.WriteAllTextAsync(tempPath, json, Encoding.UTF8, ct).ConfigureAwait(false);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* 忽略清理异常 */ }
            }
            WriteGate.Release();
        }
    }
}
