# Chrono ISEN

![Logo Chrono ISEN](assets/logo.png)

Launcher Windows de l'événement ISEN Engineering (Minecraft speedrun) : instance isolée, pack de mods officiel strict, enregistrement FFmpeg, historique des runs et PB.

Ancien nom du projet : SpeedrunLauncher. Le nom du dépôt, l'exécutable et le dossier de données `%LOCALAPPDATA%\SpeedrunLauncher` sont inchangés pour garder la continuité des installations existantes.

- Jeu : Minecraft Java Edition 26.3, Fabric Loader 0.20.1
- Catégorie par défaut : Any% Set Seed, seed `3970080857894574269`
- Système : Windows 10 / 11, .NET 8, CmlLib.Core 4.1.0
- Mod menu : Java 21, Fabric (mixins), signal local v2

## Ce que fait le launcher

1. Prépare une **instance Minecraft isolée** dans `%LOCALAPPDATA%\SpeedrunLauncher\instance\.minecraft` (le vrai `%APPDATA%\.minecraft` n'est plus utilisé). Un dossier d'instance personnalisé peut être défini dans `settings.json` (`instanceDirectory`).
2. Vérifie le **pack officiel strict** : au premier lancement, le manifeste `mods\manifest.json` est créé à partir des mods fournis (mod menu + `timer-for-speedruns-v1.4.4.jar`, SHA-1 vérifié). Ensuite, tout jar absent, modifié ou supplémentaire dans l'instance bloque ou est réparé depuis le pack avant le lancement.
3. Installe/vérifie Minecraft et Fabric via CmlLib, puis démarre le jeu en session solo hors ligne (mode existant du projet, inchangé : pas de multijoueur ni de services de compte).
4. En jeu, le bouton « Lancer la run » signale le launcher (TCP loopback, jeton éphémère, protocole v2 : `start`/`finish`/`abandon`/`reset` avec run-id, catégorie, seed, nom de monde), crée le monde survie/normal/commandes désactivées/seed imposée, et l'enregistrement démarre.
5. Boutons launcher pendant la run : **Split**, **Abandonner**, **Terminer**. Si Minecraft se ferme pendant une run, elle est classée `GameClosed` (code 0) ou `Crashed` (code non nul). Une run retrouvée en cours au redémarrage du launcher devient `Interrupted`.
6. Historique complet dans `history.json` (temps final, splits, statut, vidéos, métadonnées) et **PB** par catégorie/seed affiché dans l'interface.
7. Enregistrement FFmpeg de la **fenêtre Minecraft uniquement** (`gdigrab title=<titre exact>` de la fenêtre du processus de jeu lancé, jamais le bureau entier en repli silencieux : fenêtre introuvable = erreur claire, pas d'enregistrement). FPS et périphérique audio DirectShow optionnel configurables (`settings.json`). Conversion 720p/30 FPS H.264 + AAC en **file d'attente persistante** (`conversion-queue.json`) : une conversion interrompue par un crash repart au prochain démarrage. **Après conversion réussie et vérifiée** (fichier présent, taille > 0), l'enregistrement original non compressé est supprimé et l'historique est marqué (`originalRecordingDeleted`) ; jamais de suppression si la conversion est absente, vide, en cours ou en échec. Métadonnées JSON écrites à côté de chaque vidéo.
8. Skin PNG 64×64 ou 64×32 importé, prévisualisé et **appliqué localement** via un resource pack de l'instance isolée (`resourcepacks\speedrunlauncher-skin.zip`), sans aucun service de compte.
9. Catégories/seeds multiples dans `event.json` (voir ci-dessous), sélection dans l'interface.
10. Webhook Discord optionnel existant : envoi des métadonnées (pseudo, catégorie, seed, version, temps launcher, statut). Aucun bot Discord n'est créé ou modifié par ce projet.

## Configuration

Fichiers dans `%LOCALAPPDATA%\SpeedrunLauncher` :

| Fichier | Rôle |
|---|---|
| `profile.json` | pseudo, skin |
| `settings.json` | RAM, Java, résolution, plein écran, dossier d'instance, enregistrement |
| `event.json` | catégories, seeds, webhook Discord optionnel |
| `history.json` | historique des runs |
| `conversion-queue.json` | file de conversion vidéo |
| `mods\` | pack officiel chiffré `mods.pack` (aucun jar en clair déposé) |
| `pack-key.dpapi` | clé du pack protégée par DPAPI (Windows), jamais en clair |
| `instance\.minecraft\` | instance isolée du jeu |
| `runs\` | vidéos originales, conversions, métadonnées JSON |

Exemple `event.json` :

```json
{
  "version": "26.3",
  "categories": [
    { "id": "any-set-seed", "name": "Any% Set Seed", "seed": "3970080857894574269", "minecraftVersion": "26.3" },
    { "id": "any-set-seed-alt", "name": "Any% Set Seed (alt)", "seed": "12345", "minecraftVersion": "26.3" }
  ],
  "discordWebhook": ""
}
```

Ne commitez jamais `event.json` avec un vrai webhook : il est dans `.gitignore`.

## Prérequis

- Windows 10/11 x64.
- `ffmpeg.exe` (avec `gdigrab` et `libx264`) dans `%LOCALAPPDATA%\SpeedrunLauncher` ou dans le `PATH`. FFmpeg n'est pas inclus dans l'installeur.
- Connexion Internet au premier lancement pour télécharger Minecraft/Fabric.
- `timer-for-speedruns-v1.4.4.jar` fourni par l'organisateur : placé dans le dossier `mods` à côté du launcher publié, ou dans Téléchargements au premier lancement (SHA-1 vérifié avant création du manifeste).

## Build et tests (développeurs)

```powershell
# Mod Fabric (JVM 25 requise par Fabric Loom 1.20.2 pour builder, compilation en release 21)
cd SpeedrunLauncherMod
.\gradlew.bat verifyPureTests
.\gradlew.bat build
# -> build\libs\speedrunlauncher-menu-1.0.0.jar

# Tests Core (sans Minecraft ni WPF)
cd ..
dotnet run --project SpeedrunLauncher.Tests

# Launcher
dotnet build SpeedrunLauncher.sln -c Release
dotnet publish SpeedrunLauncher -c Release -r win-x64 --self-contained false `
  -o SpeedrunLauncher\bin\Release\net8.0-windows\win-x64\publish-fixed
```

Le mod compilé et le timer doivent se trouver dans `mods\` du dossier publié pour être embarqués (`SpeedrunLauncher.csproj` les copie s'ils existent : `SpeedrunLauncherMod\build\libs\speedrunlauncher-menu-1.0.0.jar` et `SpeedrunLauncher\mods\timer-for-speedruns-v1.4.4.jar`).

Installeur Inno Setup : compiler `SpeedrunLauncherSetup.iss` après le publish (installation utilisateur, sans admin).

## Structure

- `SpeedrunLauncher` : interface WPF (fenêtre, lancement, enregistrement, signaux).
- `SpeedrunLauncher.Core` : logique testable sans WPF/Minecraft (réglages, catégories, manifeste strict, historique/PB/splits, machine à états de run, arguments FFmpeg, file de conversion, protocole signal v2, skin resource pack).
- `SpeedrunLauncher.Tests` : tests console autonomes du Core (aucune dépendance de test à télécharger).
- `SpeedrunLauncherMod` : mod Fabric menu + création de monde + signal v2, Gradle Wrapper 9.9.0 (checksum de distribution épinglé).

## Limites connues

- La détection automatique de fin en jeu (mort du dragon, crédits…) n'est pas branchée : les API Minecraft 26.3 correspondantes n'ont pas été vérifiées, donc fin/abandon se font depuis le launcher ou par fermeture du jeu. Le protocole v2 et le mod savent déjà transporter `finish`/`abandon`/`reset`.
- Sodium, Lithium et Full Bright ne sont pas inclus : ajoutez-les au pack officiel puis régénérez le manifeste si vous les validez pour 26.3.
- Le skin est appliqué localement dans l'instance isolée uniquement ; ce n'est pas un skin de compte.
- L'audio n'est capturé que si un périphérique DirectShow est renseigné dans `settings.json`.
- Les contrôles locaux ne garantissent pas à eux seuls l'absence de triche ; validation par les organisateurs toujours nécessaire.
- Le bot Discord et le stockage/transmission des vidéos restent hors périmètre de ce dépôt.

## Pack de mods chiffré (.pack)

Aucun jar en clair n'est livré dans le dossier publié : le pack officiel est un
fichier `mods.pack` chiffré en **AES-256-GCM** (manifeste SHA-256/SHA-1 et jars
chiffrés ensemble, en-tête authentifié). Les jars ne sont déchiffrés qu'au
lancement, dans le dossier `mods` de l'instance isolée, après vérification des
hash en mémoire ; ils sont retirés après la session / à la fermeture, et au
démarrage suivant en cas de crash. Aucune clé n'est dans le dépôt : soit une clé
générée par l'organisateur et stockée côté participant protégée par DPAPI, soit
(recommandé) une phrase secrète d'événement dérivée en PBKDF2-SHA256 et
communiquée le jour J, ce qui empêche aussi d'ouvrir le pack avant l'événement.

Limite honnête : ce n'est pas un DRM. Minecraft doit lire les jars en clair
pendant la partie et le launcher doit pouvoir déchiffrer sur le PC du
participant ; un participant déterminé peut donc copier les jars pendant une
session. Le pack chiffré empêche la copie triviale du dossier publié, pas
l'extraction par quelqu'un qui contrôle sa machine. La vérification stricte du
manifeste et la validation par les organisateurs restent nécessaires.
