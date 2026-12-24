using Jellyfin.Plugin.ShareLinks.Models;
using Jellyfin.Plugin.ShareLinks.Storage;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace ShareLinks.Tests;

public sealed class StoreSafetyTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sharelinks-store-tests", Guid.NewGuid().ToString("N"));
    private readonly ShareLinkStore _store;

    public StoreSafetyTests() => _store = new ShareLinkStore(
        Mock.Of<IApplicationPaths>(value => value.DataPath == _directory), NullLogger<ShareLinkStore>.Instance);

    private string FilePath => Path.Combine(_directory, "sharelinks", "sharelinks.json");

    [Fact]
    public async Task AnUnreadableFileIsNeverReplacedWithAnEmptyOne()
    {
        await _store.UpsertAsync(new ShareLinkRecord { Id = Guid.NewGuid() });
        await File.AppendAllTextAsync(FilePath, "garbage");
        var before = await File.ReadAllTextAsync(FilePath);

        await Assert.ThrowsAnyAsync<Exception>(() => _store.UpsertAsync(new ShareLinkRecord { Id = Guid.NewGuid() }));
        await Assert.ThrowsAnyAsync<Exception>(() => _store.ListAsync());

        Assert.Equal(before, await File.ReadAllTextAsync(FilePath));
    }

    [Fact]
    public async Task ARequestThatIsAbandonedStillSavesItsRecordNextToTheOthers()
    {
        await _store.UpsertAsync(new ShareLinkRecord { Id = Guid.NewGuid() });
        using var gone = new CancellationTokenSource();
        gone.Cancel();

        await _store.UpsertAsync(new ShareLinkRecord { Id = Guid.NewGuid() }, gone.Token);

        Assert.Equal(2, (await _store.ListAsync()).Count);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
