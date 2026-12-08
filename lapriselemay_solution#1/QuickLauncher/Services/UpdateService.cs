using System.IO;
using Velopack;
using Velopack.Sources;

namespace QuickLauncher.Services;

/// <summary>
/// Gère les mises à jour automatiques via Velopack, en s'appuyant sur les
/// GitHub Releases du dépôt comme source de distribution.
///
/// L'app n'est « installée » que lorsqu'elle est lancée depuis le dossier
/// Velopack (%LocalAppData%\LapriseLemay.QuickLauncher), ou depuis une copie
/// portable. En développement (F5 dans Visual Studio),
/// <see cref="UpdateManager.IsInstalled"/> vaut false et toutes les opérations
/// sont ignorées silencieusement.
/// </summary>
public sealed class UpdateService
{
    private readonly ILogger _logger;
    private readonly UpdateManager _manager;
    private UpdateInfo? _pendingUpdate;

    public UpdateService(ILogger logger)
        : this(logger, new UpdateManager(new GithubSource(Constants.UpdateRepositoryUrl, null, prerelease: false)))
    {
    }

    /// <summary>
    /// Pour les tests : un UpdateManager branché sur une installation et une source
    /// simulées (TestVelopackLocator, IUpdateSource).
    /// </summary>
    internal UpdateService(ILogger logger, UpdateManager manager)
    {
        _logger = logger;
        _manager = manager;
    }

    /// <summary>Vrai si l'app tourne depuis une installation Velopack.</summary>
    public bool IsInstalled => _manager.IsInstalled;

    /// <summary>Version actuellement installée, ou null hors installation Velopack.</summary>
    public string? CurrentVersion => _manager.CurrentVersion?.ToString();

    /// <summary>Vrai si une mise à jour a été téléchargée et attend un redémarrage.</summary>
    public bool HasPendingUpdate => _pendingUpdate is not null;

    /// <summary>
    /// Vérifie la présence d'une mise à jour et la télécharge en arrière-plan.
    /// N'applique rien : l'installation se fait au redémarrage via
    /// <see cref="ApplyPendingUpdateAndRestart"/>.
    /// Un échec (réseau, dépôt introuvable) est rapporté comme tel : confondu avec
    /// « aucune mise à jour », il faisait afficher « à jour » alors que rien n'avait été vérifié.
    /// </summary>
    public async Task<UpdateCheckResult> CheckAndDownloadAsync()
    {
        if (!_manager.IsInstalled)
        {
            _logger.Debug("[Update] Ignoré : l'app ne tourne pas depuis une installation Velopack");
            return new UpdateCheckResult(UpdateCheckStatus.NotInstalled);
        }

        try
        {
            _logger.Info("[Update] Vérification des mises à jour...");
            var update = await _manager.CheckForUpdatesAsync();

            if (update is null)
            {
                _logger.Info($"[Update] Aucune mise à jour (version actuelle {CurrentVersion})");
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate);
            }

            var newVersion = update.TargetFullRelease.Version.ToString();
            _logger.Info($"[Update] Version {newVersion} disponible, téléchargement...");

            await _manager.DownloadUpdatesAsync(update);
            _pendingUpdate = update;

            _logger.Info($"[Update] Version {newVersion} prête, sera appliquée au prochain redémarrage");
            return new UpdateCheckResult(UpdateCheckStatus.Downloaded, NewVersion: newVersion);
        }
        catch (Exception ex)
        {
            // Une panne réseau ou un repo injoignable ne doit jamais empêcher
            // l'app de fonctionner : on log, et l'appelant décide s'il prévient l'utilisateur.
            _logger.Warning($"[Update] Échec de la vérification : {ex.Message}");
            return new UpdateCheckResult(UpdateCheckStatus.Failed, Error: ex.Message);
        }
    }

    /// <summary>
    /// Applique la mise à jour téléchargée et redémarre l'application.
    /// Sans effet si aucune mise à jour n'est en attente.
    /// </summary>
    public void ApplyPendingUpdateAndRestart()
    {
        if (_pendingUpdate is null) return;

        _logger.Info("[Update] Application de la mise à jour et redémarrage...");
        _manager.ApplyUpdatesAndRestart(_pendingUpdate);
    }

    /// <summary>
    /// Appelé une seule fois, juste après l'installation initiale.
    /// Purge un éventuel index SQLite laissé par une installation précédente
    /// afin que la première indexation reparte sur une base saine.
    /// </summary>
    public static void OnFirstRun()
    {
        try
        {
            // ApplicationData (Roaming) : c'est là qu'IndexingService place la base,
            // pas dans LocalApplicationData (réservé aux logs).
            var dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Constants.AppName);

            var staleIndex = Path.Combine(dataDir, Constants.DatabaseFileName);

            // La base est en mode WAL : supprimer aussi -wal et -shm, sinon un
            // journal orphelin resterait à côté de la base recréée.
            foreach (var file in new[] { staleIndex, staleIndex + "-wal", staleIndex + "-shm" })
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
        }
        catch
        {
            // Best-effort : un échec ici ne doit pas bloquer le premier lancement.
        }
    }
}

/// <summary>Issue d'une vérification de mise à jour (<see cref="UpdateService.CheckAndDownloadAsync"/>).</summary>
public enum UpdateCheckStatus
{
    /// <summary>L'app ne tourne pas depuis une installation Velopack (build de dev) : rien n'est vérifié.</summary>
    NotInstalled,

    /// <summary>Aucune version plus récente n'est publiée.</summary>
    UpToDate,

    /// <summary>Une nouvelle version a été téléchargée ; elle s'installe au redémarrage.</summary>
    Downloaded,

    /// <summary>La vérification ou le téléchargement a échoué (réseau, dépôt introuvable…).</summary>
    Failed
}

/// <summary>
/// Résultat de <see cref="UpdateService.CheckAndDownloadAsync"/> : <see cref="NewVersion"/>
/// est renseigné pour <see cref="UpdateCheckStatus.Downloaded"/>, <see cref="Error"/> pour
/// <see cref="UpdateCheckStatus.Failed"/>.
/// </summary>
public sealed record UpdateCheckResult(UpdateCheckStatus Status, string? NewVersion = null, string? Error = null);
