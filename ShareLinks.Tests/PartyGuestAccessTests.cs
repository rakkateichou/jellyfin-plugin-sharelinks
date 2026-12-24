using Jellyfin.Plugin.ShareLinks.Configuration;
using Jellyfin.Plugin.ShareLinks.Security;
using Jellyfin.Plugin.ShareLinks.Services;
using Xunit;

namespace ShareLinks.Tests;

public sealed class PartyGuestAccessTests
{
    private static readonly string Party = GuestPluginApiGuard.WatchPartyPluginId.ToString();

    // Jellyfin tells sessions apart by app name and device id. Signed in under
    // any other name than the web client's, a guest can't be told to play the
    // next episode or to switch the audio track.
    [Fact]
    public void GuestsAreSignedInAsTheWebClientAndStillRecognisedAsGuestDevices()
    {
        Assert.Equal("Jellyfin Web", JellyfinGuestUserService.WebClientAppName);
        Assert.True(JellyfinGuestUserService.IsGuestDevice("Jellyfin Web", JellyfinGuestUserService.GuestDevicePrefix + "abc"));
        Assert.True(JellyfinGuestUserService.IsGuestDevice("ShareLinks", "from-an-older-version"));
        Assert.False(JellyfinGuestUserService.IsGuestDevice("Jellyfin Web", "TW96aWxsYS81"));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void PartyLinksNeedTheWatchPartyPluginOpenToGuests(bool guard, bool ticked, bool refused)
    {
        var config = new PluginConfiguration
        {
            GuestPluginApiGuardEnabled = guard,
            GuestAllowedPluginIds = ticked ? [Party] : ["11111111-1111-1111-1111-111111111111"]
        };
        Assert.Equal(refused, GuestPluginApiGuard.Refuses(config, GuestPluginApiGuard.WatchPartyPluginId));
    }
}
