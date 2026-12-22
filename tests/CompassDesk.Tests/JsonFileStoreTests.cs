using System.Text;
using CompassDesk.Contracts.Models;
using CompassDesk.Contracts.Storage;
using Xunit;

namespace CompassDesk.Tests;

public sealed class JsonFileStoreTests
{
    [Fact]
    public async Task RoundTrip_ReadsBomAndLargeMultilingualFiles()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "items.json");
        var items = Enumerable.Range(1, 500).Select(i => new WayfinderEntry
        {
            Id = i.ToString(), Kind = WayfinderEntryKind.Waypoint, Title = $"项目 {i}"
        }).ToList();
        await JsonFileStore.SaveAsync(path, items);
        var saved = await File.ReadAllBytesAsync(path);
        Assert.True(saved.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        var reloaded = await JsonFileStore.LoadAsync<List<WayfinderEntry>>(path);
        Assert.Equal(items.Select(i => (i.Id, i.Kind, i.Title)), reloaded!.Select(i => (i.Id, i.Kind, i.Title)));
        await File.WriteAllTextAsync(path, "  \n  ");
        Assert.Null(await JsonFileStore.LoadAsync<List<WayfinderEntry>>(path));
    }

    [Fact]
    public async Task FailedOrCancelledWrite_PreservesOldFileAndCleansTemporaryFile()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "config.json");
        await JsonFileStore.SaveAsync(path, "原有内容");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => JsonFileStore.SaveAsync(path, "取消", cts.Token));
        await Assert.ThrowsAsync<NotSupportedException>(() => JsonFileStore.SaveAsync(path, typeof(int)));
        Assert.Equal("原有内容", await JsonFileStore.LoadAsync<string>(path));
        Assert.Empty(Directory.GetFiles(tmp.Path, "*.tmp"));
    }

    [Fact]
    public async Task ConcurrentWritersAndReaders_SeeOnlyCompleteVersions()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "index.json");
        await JsonFileStore.SaveAsync(path, new string('a', 40_000));
        var writes = Enumerable.Range(0, 15)
            .Select(i => JsonFileStore.SaveAsync(path, new string((char)('b' + i), 40_000))).ToArray();
        for (int i = 0; i < 15; i++)
        {
            var text = await JsonFileStore.LoadAsync<string>(path);
            Assert.Equal(40_000, text!.Length);
            Assert.Equal(new string(text[0], text.Length), text);
        }
        await Task.WhenAll(writes);
        Assert.Empty(Directory.GetFiles(tmp.Path, "*.tmp"));
    }
}
