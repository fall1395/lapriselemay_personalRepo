using System.IO;
using System.Net.Http;
using QuickLauncher.Services;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.Sources;
using Xunit;

namespace QuickLauncher.Tests;

/// <summary>
/// Vérification des mises à jour : un échec (réseau, dépôt introuvable) est rapporté comme
/// tel. Confondu avec « aucune mise à jour », il faisait afficher « QuickLauncher est à jour »
/// alors que rien n'avait été vérifié.
/// </summary>
public sealed class UpdateServiceTests : IDisposable
{
    // Dossier des paquets de l'installation simulée (vide : aucune version téléchargée).
    private readonly string _packagesDir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "QuickLauncher.Tests", Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public async Task Un_depot_injoignable_est_un_echec_et_non_une_appli_a_jour()
    {
        var service = InstalledService(new FakeSource(() =>
            throw new HttpRequestException("Response status code does not indicate success: 404 (Not Found).")));

        var result = await service.CheckAndDownloadAsync();

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains("404", result.Error);
        Assert.False(service.HasPendingUpdate);
    }

    [Fact]
    public async Task Sans_version_plus_recente_l_appli_est_a_jour()
    {
        var service = InstalledService(new FakeSource(() => new VelopackAssetFeed()));

        var result = await service.CheckAndDownloadAsync();

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
        Assert.Null(result.Error);
    }

    /// <summary>Copie installée par le Setup (TestVelopackLocator), branchée sur une source simulée.</summary>
    private UpdateService InstalledService(IUpdateSource source)
    {
        // Id propre aux tests, comme dans StartupRegistrationTests : ne pas mêler ces
        // essais au journal Velopack de l'app réellement installée.
        var locator = new TestVelopackLocator("QuickLauncher.Tests.UpdateProbe", "1.3.3", _packagesDir);
        var service = new UpdateService(new NullLogger(), new UpdateManager(source, null, locator));
        Assert.True(service.IsInstalled);
        return service;
    }

    public void Dispose()
    {
        try { Directory.Delete(_packagesDir, recursive: true); }
        catch (IOException) { /* best-effort : le dossier temporaire sera purgé par Windows */ }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Source GitHub simulée : renvoie le flux fourni, ou lève l'exception voulue.</summary>
    private sealed class FakeSource(Func<VelopackAssetFeed> feed) : IUpdateSource
    {
        public async Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger? logger, string? appId, string? channel,
            Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
        {
            await Task.Yield();
            return feed();
        }

        public Task DownloadReleaseEntry(IVelopackLogger? logger, VelopackAsset? releaseEntry, string? localFile,
            Action<int>? progress, CancellationToken cancelToken = default) =>
            throw new NotSupportedException("Aucun téléchargement attendu dans ces tests");
    }

    private sealed class NullLogger : ILogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
