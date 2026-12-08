using QuickLauncher.Models;
using QuickLauncher.Services;
using Xunit;

namespace QuickLauncher.Tests;

/// <summary>
/// Identité des résultats : les fichiers homonymes ne sont plus fusionnés ; seules les
/// entrées d'application (raccourci, AppsFolder, paramètres) le sont par nom.
/// </summary>
public class DeduplicationHelperTests
{
    private static SearchResult Item(string name, string path, ResultType type)
        => new() { Name = name, Path = path, Type = type };

    private static string Key(SearchResult item) => DeduplicationHelper.GetIdentityKey(item);

    [Fact]
    public void Deux_fichiers_homonymes_de_dossiers_differents_restent_distincts()
    {
        var a = Item("budget", @"C:\Clients\Alpha\budget.xlsx", ResultType.File);
        var b = Item("budget", @"C:\Clients\Beta\budget.xlsx", ResultType.File);
        Assert.NotEqual(Key(a), Key(b));
    }

    [Fact]
    public void Meme_nom_extensions_differentes_restent_distincts()
    {
        var docx = Item("rapport", @"C:\Docs\rapport.docx", ResultType.File);
        var pdf = Item("rapport", @"C:\Docs\rapport.pdf", ResultType.File);
        Assert.NotEqual(Key(docx), Key(pdf));
    }

    [Fact]
    public void Meme_fichier_avec_une_casse_differente_est_fusionne()
    {
        var a = Item("budget", @"C:\Docs\Budget.xlsx", ResultType.File);
        var b = Item("budget", @"c:\docs\budget.xlsx", ResultType.File);
        Assert.Equal(Key(a), Key(b));
    }

    [Fact]
    public void Raccourci_et_app_AppsFolder_de_meme_nom_sont_fusionnes()
    {
        var shortcut = Item("Calculatrice", @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Calculatrice.lnk", ResultType.Application);
        var storeApp = Item("Calculatrice", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", ResultType.StoreApp);
        Assert.Equal(Key(shortcut), Key(storeApp));
    }

    [Fact]
    public void Executable_d_un_dossier_utilisateur_garde_son_chemin_comme_identite()
    {
        var a = Item("setup", @"C:\Users\x\Downloads\A\setup.exe", ResultType.Application);
        var b = Item("setup", @"C:\Users\x\Downloads\B\setup.exe", ResultType.Application);
        Assert.NotEqual(Key(a), Key(b));
    }

    [Theory]
    [InlineData("com.squirrel.GitHubDesktop.GitHubDesktop")]
    [InlineData(@"C:\Program Files\GitHub Desktop\GitHubDesktop.exe")]
    public void Raccourci_et_app_Win32_d_AppsFolder_sont_fusionnes(string appPath)
    {
        var shortcut = Item("GitHub Desktop", @"C:\Start Menu\GitHub Desktop.lnk", ResultType.Application);
        var shellApp = Item("GitHub Desktop", appPath, ResultType.Application);
        shellApp.IsFromAppsFolder = true;

        Assert.Equal(Key(shortcut), Key(shellApp));
        Assert.Equal(Key(shortcut), Key(shellApp.Clone()));
        Assert.Equal(ResultType.Application, shellApp.Clone().Type);
        Assert.Equal(appPath, shellApp.Clone().Path);
    }

    [Fact]
    public void App_installee_favori_et_executable_portable_homonymes_restent_distincts()
    {
        var installed = Item("GitHub Desktop", "com.squirrel.GitHubDesktop.GitHubDesktop", ResultType.Application);
        installed.IsFromAppsFolder = true;
        var portable = Item("GitHub Desktop", @"C:\Downloads\GitHub Desktop.exe", ResultType.Application);
        var bookmark = Item("GitHub Desktop", "https://desktop.github.com/", ResultType.Bookmark);

        Assert.NotEqual(Key(installed), Key(portable));
        Assert.NotEqual(Key(installed), Key(bookmark));
    }

    // === Vue d'accueil : l'historique ne répète pas les épingles ===

    private static SearchResult Pinned(string name, string path, ResultType type)
        => new PinnedItem { Name = name, Path = path, Type = type }.ToSearchResult();

    private static SearchResult Recent(string name, string path, ResultType type)
        => new HistoryItem { Name = name, Path = path, Type = type, LastUsed = DateTime.Now }.ToSearchResult();

    [Fact]
    public void Une_app_epinglee_puis_lancee_n_est_pas_repetee_dans_l_historique()
    {
        const string chrome = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Google Chrome.lnk";
        const string notepad = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Bloc-notes.lnk";
        SearchResult[] pinned = [Pinned("Google Chrome", chrome, ResultType.Application)];
        SearchResult[] history =
        [
            Recent("Google Chrome", chrome, ResultType.Application),
            Recent("Bloc-notes", notepad, ResultType.Application)
        ];

        var shown = DeduplicationHelper.ExcludeAlreadyShown(history, pinned);

        Assert.Equal(new[] { notepad }, shown.Select(r => r.Path));
    }

    [Fact]
    public void Une_app_epinglee_par_son_raccourci_et_lancee_via_AppsFolder_n_est_pas_repetee()
    {
        SearchResult[] pinned = [Pinned("Calculatrice", @"C:\Start Menu\Calculatrice.lnk", ResultType.Application)];
        SearchResult[] history = [Recent("Calculatrice", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", ResultType.StoreApp)];

        Assert.Empty(DeduplicationHelper.ExcludeAlreadyShown(history, pinned));
    }

    [Fact]
    public void Une_epingle_au_type_corrige_est_reconnue_par_son_chemin()
    {
        // PinnedItem.ToSearchResult corrige Application → StoreApp (chemin contenant « ! ») :
        // la clé d'identité de l'épingle change, mais son chemin reste celui de l'historique.
        const string aumid = "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify";
        SearchResult[] pinned = [Pinned("Spotify", aumid, ResultType.Application)];
        SearchResult[] history = [Recent("Spotify", aumid, ResultType.Application)];

        Assert.Equal(ResultType.StoreApp, pinned[0].Type);
        Assert.Empty(DeduplicationHelper.ExcludeAlreadyShown(history, pinned));
    }

    [Fact]
    public void Un_fichier_homonyme_d_un_autre_dossier_reste_dans_l_historique()
    {
        SearchResult[] pinned = [Pinned("budget.xlsx", @"C:\Clients\Alpha\budget.xlsx", ResultType.File)];
        SearchResult[] history = [Recent("budget.xlsx", @"C:\Clients\Beta\budget.xlsx", ResultType.File)];

        Assert.Single(DeduplicationHelper.ExcludeAlreadyShown(history, pinned));
    }

    [Fact]
    public void L_historique_garde_son_ordre_et_n_affiche_une_app_qu_une_fois()
    {
        SearchResult[] history =
        [
            Recent("Calculatrice", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", ResultType.StoreApp),
            Recent("Bloc-notes", @"C:\Start Menu\Bloc-notes.lnk", ResultType.Application),
            Recent("Calculatrice", @"C:\Start Menu\Calculatrice.lnk", ResultType.Application)
        ];

        var shown = DeduplicationHelper.ExcludeAlreadyShown(history, []);

        Assert.Equal(new[] { "Calculatrice", "Bloc-notes" }, shown.Select(r => r.Name));
    }
}
