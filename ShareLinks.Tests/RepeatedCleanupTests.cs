using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using Jellyfin.Plugin.ShareLinks.Models;
using Jellyfin.Plugin.ShareLinks.Services;
using Jellyfin.Plugin.ShareLinks.Storage;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace ShareLinks.Tests;

public sealed class RepeatedCleanupTests : IDisposable
{
    private const string Tag = "sharelinks-test";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sharelinks-cleanup-tests", Guid.NewGuid().ToString("N"));
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<IUserManager> _users = new();
    private readonly ShareLinkStore _store;
    private readonly ShareLinkCleanupService _cleanup;
    private readonly Movie _movie = new() { Id = Guid.NewGuid(), Name = "Film", Tags = ["drama", Tag] };

    public RepeatedCleanupTests()
    {
        _store = new ShareLinkStore(Mock.Of<IApplicationPaths>(value => value.DataPath == _directory), NullLogger<ShareLinkStore>.Instance);
        _library.Setup(x => x.GetItemById(_movie.Id)).Returns(_movie);
        var devices = new Mock<IDeviceManager>();
        devices.Setup(x => x.GetDevices(It.IsAny<DeviceQuery>())).Returns(new QueryResult<Device> { Items = Array.Empty<Device>() });
        var sessions = new Mock<ISessionManager>();
        sessions.SetupGet(x => x.Sessions).Returns(Array.Empty<SessionInfo>());
        _cleanup = new ShareLinkCleanupService(_store, _library.Object,
            new ItemTagService(_library.Object, NullLogger<ItemTagService>.Instance),
            new JellyfinGuestUserService(_users.Object, devices.Object, sessions.Object, NullLogger<JellyfinGuestUserService>.Instance),
            NullLogger<ShareLinkCleanupService>.Instance);
    }

    private async Task<ShareLinkRecord> Add(ShareLinkStatus status, int expiresInHours, Guid? guest = null)
    {
        var record = new ShareLinkRecord
        {
            TokenHash = Guid.NewGuid().ToString("N"), ItemId = _movie.Id.ToString("N"), AllowedTag = Tag, Status = status,
            GuestUserId = guest, ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(expiresInHours)
        };
        await _store.UpsertAsync(record);
        return record;
    }

    private async Task<ShareLinkRecord> Read(Guid id) => (await _store.GetByIdAsync(id))!;

    [Fact]
    public async Task AFinishedLinkIsCleanedOnceAndThenLeftAlone()
    {
        var record = await Add(ShareLinkStatus.Redeemed, -1);
        await _cleanup.CleanupAsync(default);
        var first = await Read(record.Id);
        Assert.Equal(ShareLinkStatus.Expired, first.Status);
        Assert.Equal(["drama"], _movie.Tags);
        _library.Invocations.Clear();

        await _cleanup.CleanupAsync(default);
        await _cleanup.CleanupAsync(default);

        Assert.Equal(1, (await Read(record.Id)).CleanupAttempts);
        _library.VerifyNoOtherCalls();
    }

    // A server restart between opening the party's new title and closing the old
    // one must not leave the old one open.
    [Theory]
    [InlineData(ShareLinkStatus.Redeemed, 1)]
    [InlineData(ShareLinkStatus.Redeemed, -1)]
    public async Task ATitleThePartyMovedOnFromIsClosedLater(ShareLinkStatus status, int expiresInHours)
    {
        var record = await Add(status, expiresInHours);
        var next = new Movie { Id = Guid.NewGuid(), Name = "Next film", Tags = [Tag] };
        _library.Setup(x => x.GetItemById(next.Id)).Returns(next);
        record.PreviousItemId = record.ItemId;
        record.ItemId = next.Id.ToString("D");
        await _store.UpsertAsync(record);

        await _cleanup.CleanupAsync(default);

        Assert.Equal(["drama"], _movie.Tags);
        Assert.Equal(expiresInHours > 0, next.Tags.Contains(Tag));
        Assert.Null((await Read(record.Id)).PreviousItemId);
    }

    [Fact]
    public async Task AFailedTeardownIsTriedAgain()
    {
        var guest = new User("share-test", "auth", "reset") { Id = Guid.NewGuid() };
        _users.Setup(x => x.GetUserById(guest.Id)).Returns(guest);
        _users.SetupSequence(x => x.DeleteUserAsync(guest.Id)).ThrowsAsync(new InvalidOperationException("busy")).Returns(Task.CompletedTask);
        var record = await Add(ShareLinkStatus.Redeemed, -1, guest.Id);

        await _cleanup.CleanupAsync(default);
        Assert.NotNull((await Read(record.Id)).CleanupError);
        await _cleanup.CleanupAsync(default);

        Assert.Null((await Read(record.Id)).CleanupError);
        _users.Verify(x => x.DeleteUserAsync(guest.Id), Times.Exactly(2));
    }

    [Fact]
    public async Task ATagAnotherLinkNeedsStaysUntilThatLinkIsFinished()
    {
        var finished = await Add(ShareLinkStatus.Redeemed, -1);
        var running = await Add(ShareLinkStatus.Redeemed, 1);
        await _cleanup.CleanupAsync(default);
        Assert.Contains(Tag, _movie.Tags);
        Assert.Null((await Read(finished.Id)).CleanedUpAtUtc);

        await _cleanup.RevokeAsync(running.Id, default);
        await _cleanup.CleanupAsync(default);
        Assert.DoesNotContain(Tag, _movie.Tags);
        Assert.NotNull((await Read(finished.Id)).CleanedUpAtUtc);
    }

    [Fact]
    public async Task AMetadataRefreshDoesNotLockAGuestOut()
    {
        await Add(ShareLinkStatus.Redeemed, 1);
        _movie.Tags = ["drama", "from the provider"];
        await _cleanup.CleanupAsync(default);
        Assert.Contains(Tag, _movie.Tags);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
