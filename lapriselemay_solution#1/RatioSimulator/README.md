# RatioSimulator

Application Windows WPF en C# ciblant .NET 8.

## Compiler et lancer

Depuis la racine du projet, avec un SDK .NET compatible installé sous Windows :

```powershell
dotnet build RatioSimulator.sln -c Release
dotnet run --project RatioSimulator/RatioSimulator.csproj -c Release
```

## Vérifier les régressions

Le projet de vérification est un exécutable sans bibliothèque de test ni paquet NuGet supplémentaire. Il renvoie un code de sortie non nul dès qu'une vérification échoue :

```powershell
dotnet run --project RatioSimulator.Tests/RatioSimulator.Tests.csproj -c Release
```

Les vérifications couvrent le bencode et les métadonnées torrent, le hash exact du dictionnaire `info`, les délais HTTP/UDP, l'annulation, les nouvelles tentatives, les arrêts concurrents, les compteurs de transfert et les commandes WPF. Les tests réseau utilisent uniquement la boucle locale. Les tests de temps du moteur utilisent une horloge contrôlable ; ils n'attendent pas les intervalles réels des trackers.

## Comportements corrigés

- Un délai réseau expiré produit un échec qui permet une nouvelle tentative ; une annulation utilisateur interrompt la requête.
- L'arrêt annule et attend la boucle avant l'envoi final `stopped`, borné à cinq secondes. Le nettoyage est garanti même si cet envoi échoue. La fermeture de fenêtre attend ce nettoyage.
- Les événements publient des instantanés de session. Les états du moteur déterminent les contrôles disponibles dans l'interface.
- L'identité générée dans les réglages est conservée pour la session suivante. Les modifications du port ou de la version invalident cette identité.
- Le parseur extrait les octets du véritable champ `info` à la racine et rejette les entrées tronquées, les champs incohérents et les dépassements de limites.
- Le journal conserve au maximum 1 000 entrées et 262 144 caractères ; les anciennes entrées sont retirées automatiquement.

Le parseur prend en charge les métadonnées v1 et les torrents hybrides possédant les champs v1. Les torrents exclusivement v2 ne sont pas pris en charge. Les réponses HTTP sont limitées à 4 Mio et les fichiers bencode à 64 Mio.
