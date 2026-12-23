using Microsoft.Maui.Networking;

namespace Honua.Mobile.Maui.Tests;

internal sealed class FakeConnectivity : IConnectivity
{
    public event EventHandler<ConnectivityChangedEventArgs>? ConnectivityChanged;

    public IEnumerable<ConnectionProfile> ConnectionProfiles => [];

    public NetworkAccess NetworkAccess { get; private set; } = NetworkAccess.Internet;

    public void Change(NetworkAccess access)
    {
        NetworkAccess = access;
        ConnectivityChanged?.Invoke(this, new ConnectivityChangedEventArgs(access, []));
    }
}
