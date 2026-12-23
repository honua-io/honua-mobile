// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Sdk.Security;

namespace Honua.Mobile.Sdk.Tests;

public sealed class ServerAddressRequirementTests
{
    [Fact]
    public void CreatingAClient_WithoutBaseUri_NamesTheSetting()
        => AssertNamesBaseUri(() => new HonuaMobileClient(OptionsWithoutServerAddress()));

    [Fact]
    public void CreatingAClientOverATransport_WithoutBaseUri_NamesTheSetting()
    {
        using var transport = new HttpClientHandler();
        AssertNamesBaseUri(() => new HonuaMobileClient(transport, OptionsWithoutServerAddress()));
    }

    [Theory]
    [InlineData("/features")]
    [InlineData("ftp://honua.example.com")]
    public void CreatingAClient_WithAnUnusableBaseUri_NamesTheSetting(string address)
        => AssertNamesBaseUri(() => new HonuaMobileClient(new HonuaMobileClientOptions
        {
            BaseUri = new Uri(address, UriKind.RelativeOrAbsolute),
        }));

    [Fact]
    public void PinningATransport_WithoutBaseUri_NamesTheSetting()
        => AssertNamesBaseUri(() => HonuaCertificatePinning.CreatePinnedSocketsHttpHandler(OptionsWithoutServerAddress()));

    private static HonuaMobileClientOptions OptionsWithoutServerAddress()
        => Activator.CreateInstance<HonuaMobileClientOptions>();

    private static void AssertNamesBaseUri(Func<IDisposable> create)
    {
        var exception = Assert.Throws<ArgumentException>(() => create().Dispose());
        Assert.Contains("HonuaMobileClientOptions.BaseUri", exception.Message, StringComparison.Ordinal);
    }
}
