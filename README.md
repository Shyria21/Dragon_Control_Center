# Sentinel

Anciennement « Dragon Control Center » (jusqu'à la version 1.5). Une version installée sous cet ancien nom se déplace toute seule dans `C:\Program Files\Sentinel Control Center` à la mise à jour. Le dossier des réglages est renommé lui aussi au premier démarrage de la 1.6.5. Les versions avant la 1.6.1 ne se mettent plus à jour toutes seules : y télécharger `Sentinel.exe`, l'ouvrir et cliquer sur « Installer ».

Surveillance du PC (températures, charges, ventilateurs, disques, réseau) avec icône dans la barre des tâches et notifications Windows.

- `Sentinel.exe` (dans les « Releases ») : l'application, autonome (aucune installation requise).
- `app/` : le code source (C# .NET 10, LibreHardwareMonitor, WebView2).
- `maquette.html` : la maquette d'origine (données simulées).

## Utilisation
- Fermer la fenêtre la masque : l'appli continue de surveiller dans la barre des tâches.
- Clic gauche sur l'icône : ouvrir. Clic droit : alertes, démarrage avec Windows, quitter.
- L'icône change de couleur selon l'état : orange = normal, jaune = attention, rouge = critique.
- **Mini-fenêtre de jeu** : `Ctrl+Maj+D` (modifiable dans Paramètres) affiche/masque un petit panneau toujours au premier plan, qui ne prend pas le focus et laisse passer les clics.
- **Périphériques** : si Logitech G HUB est ouvert, ou pour les appareils Bluetooth de toutes marques qui donnent leur batterie à Windows, la carte « Périphériques » de la Vue d'ensemble montre les appareils, leur batterie et s'ils sont en charge. Les batteries sont aussi dans la mini-fenêtre, avec une alerte sous 15 % (modifiable dans Paramètres). La mini-fenêtre s'ouvre alors toute seule en version réduite, avec l'appareil à recharger, jusqu'à ce qu'il soit branché (le raccourci la ferme ; désactivable dans Paramètres). Lecture seule, sur ce PC uniquement.
- Réglages et historique : `%APPDATA%\Sentinel Control Center\`.

## Capteurs complets
Températures CPU / carte mère / disques : lancer en **administrateur** et installer le pilote PawnIO :

```powershell
winget install namazso.PawnIO
```

L'appli se lance **toujours en administrateur** :
- au démarrage de Windows et au double-clic, via la tâche planifiée « Dragon Control Center » (aucune fenêtre UAC) ;
- si la tâche n'existe pas encore, Windows demande une confirmation (UAC). « Lancer avec Windows » crée la tâche, seulement si le logiciel est installé dans Program Files.
- `Sentinel.exe --standard` force le mode standard (sans droits admin).

## Installation
Télécharger `Sentinel.exe` dans les « Releases » du projet, l'ouvrir et cliquer sur « Installer ». Le logiciel se copie dans `C:\Program Files\Sentinel Control Center` ; le fichier téléchargé peut être supprimé. Pour l'enlever : Paramètres Windows → Applications. Ensuite, le logiciel se met à jour tout seul (bouton « Mettre à jour »).

## Affichage sur téléphone Android
Page « Téléphone » → **Afficher le code**, puis scanner le code avec le téléphone (Android 8 ou plus récent, même box que le PC). Lecture seule, réseau local uniquement (port 47810, TCP et UDP). En administrateur, le logiciel crée lui-même la règle du pare-feu, limitée au réseau local, et la retire quand l'affichage est désactivé. L'icône de réseau en haut de l'appli permet de choisir un autre PC.

Le code de l'appli est dans `android/`. Après une modification : augmenter `versionCode` et `versionName` dans `android/AndroidManifest.xml`, lancer `powershell -ExecutionPolicy Bypass -File .\android\build-apk.ps1` (met à jour `app/telephone.apk`), puis publier une nouvelle version du logiciel. Le script utilise le dossier `PROJETS\_Outils\Outils_Android`, hors du projet, qui contient aussi la clé de signature : à garder et à ne jamais publier.

## Publier une nouvelle version
1. Augmenter `<Version>` dans `app/Sentinel.csproj` (par exemple 1.1.0 → 1.2.0).
2. Décrire les changements dans `NOUVEAUTES.md`.
3. Dans GitHub Desktop : **Commit**, puis **Push origin**.

GitHub fabrique l'exe et publie la version en quelques minutes (onglet « Actions »). Sans changement de numéro, rien n'est publié.

## Bibliothèques utilisées
LibreHardwareMonitorLib (MPL 2.0), Microsoft.Diagnostics.Tracing.TraceEvent (MIT), Microsoft WebView2, QRCoder (MIT).
## Recompiler
```powershell
cd app
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o ..\publish
```
