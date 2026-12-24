using System.Globalization;
using System.Runtime.CompilerServices;

namespace Honua.Mobile.Offline.Tests;

/// <summary>
/// Runs every test of this project in Swedish, which writes numbers with a decimal comma and its own minus sign. Text
/// for the database or the server that depends on the language of the device fails here.
/// </summary>
public sealed class TestCulture
{
    [ModuleInitializer]
    internal static void UseSwedish()
        => CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.GetCultureInfo("sv-SE");

    [Fact]
    public async Task Tests_RunInALanguageThatWritesNumbersInItsOwnWay()
        => Assert.Equal("\u22121,5", await Task.Run(() => $"{-1.5}"));
}
