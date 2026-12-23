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

    // 同一路径的读取与替换互斥，其他文件可并行。固定锁数量，避免按文件名永久缓存锁。
    private static readonly SemaphoreSlim[] FileGates =
        Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly byte[] Utf8Bom = Encoding.UTF8.GetPreamble();

    public static async Task<T?> LoadAsync<T>(string path, CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(path);
        var gate = GetGate(fullPath);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(fullPath)) return default;
            return await ReadFileAsync<T>(fullPath, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static SemaphoreSlim GetGate(string fullPath) =>
        FileGates[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(fullPath) % FileGates.Length];

    private static async Task<T?> ReadFileAsync<T>(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);

        // 小文件保留空白文件与 BOM 编码兼容性。大索引直接解析 UTF-8 流。
        if (stream.Length > 16 * 1024)
        {
            var first = stream.ReadByte();
            stream.Position = 0;
            if (first is not (0 or 0xFF or 0xFE))
            {
                return await JsonSerializer.DeserializeAsync<T>(stream, DefaultOptions, ct).ConfigureAwait(false);
            }
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var json = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, DefaultOptions);
    }

    public static async Task SaveAsync<T>(string path, T data, CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var gate = GetGate(fullPath);
        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        var created = false;

        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 16384, FileOptions.Asynchronous))
            {
                created = true;
                await stream.WriteAsync(Utf8Bom, ct).ConfigureAwait(false);
                await JsonSerializer.SerializeAsync(stream, data, DefaultOptions, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            await MoveFileWithRetryAsync(tempPath, fullPath, ct).ConfigureAwait(false);
            created = false;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(tempPath); } catch { /* 忽略清理异常 */ }
            }
            gate.Release();
        }
    }

    private static async Task MoveFileWithRetryAsync(string sourcePath, string destinationPath, CancellationToken ct)
    {
        const int maxAttempts = 5;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(15 * attempt, ct).ConfigureAwait(false);
            }
        }
    }
}
