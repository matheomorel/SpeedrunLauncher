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
2. Vérifie le **pack officiel chiffré strict** : aucun jar en clair n'est livré dans le dossier publié. Au premier lancement sur un poste, le pack `mods.pack` est créé depuis les jars sources fournis à l'organisateur (mod menu + `timer-for-speedruns-v1.4.4.jar`, SHA-1 vérifié), puis les jars en clair du dossier publié sont supprimés. Ensuite, tout jar absent, modifié ou supplémentaire dans l'instance est retiré ou réparé depuis le pack avant le lancement, et les jars déchiffrés sont retirés après la session.
3. Installe/vérifie Minecraft et Fabric via CmlLib, puis démarre le jeu en session solo hors ligne (mode existant du projet, inchangé : pas de multijoueur ni de services de compte).
4. En jeu, le bouton « Lancer la run » signale le launcher (TCP loopback, jeton éphémère, protocole v2 : `start`/`finish`/`abandon`/`reset` avec run-id, catégorie, seed, nom de monde), crée le monde survie/normal/commandes désactivées/seed imposée, et l'enregistrement démarre.
5. Boutons launcher pendant la run : **Split**, **Abandonner**, **Terminer**. Si Minecraft se ferme pendant une run, elle est classée `GameClosed` (code 0) ou `Crashed` (code non nul). Une run retrouvée en cours au redémarrage du launcher devient `Interrupted`.
6. Historique complet dans `history.json` (temps final, splits, statut, vidéos, métadonnées), **PB** par catégorie/seed, et menu **Tentatives** dans le launcher : liste des tentatives de la plus récente à la plus ancienne, état de conversion, taille de la vidéo compressée, état d'envoi, clic sur la ligne ou bouton **Ouvrir** pour lancer l'enregistrement compressé dans le lecteur par défaut, bouton **Envoyer** pour soumettre manuellement. Aucun repli sur l'original non compressé.
7. **Timer en jeu intégré** au mod Fabric (`RunTimer` + `HudTimerMixin`) : le datapack du mod tiers `timer-for-speedruns` ne se chargeait pas sans Fabric API / Resource Loader, donc rien ne s'affichait. Le chronomètre HUD Chrono ISEN est armé au clic « Lancer la run », démarre à la première frame dans le monde, continue pendant la pause et se réinitialise au retour au menu titre.
8. Pendant une run, le bouton **World Options...** du menu pause Échap est retiré pour empêcher de changer difficulté, mode de jeu ou commandes en pleine run. Hors run, le menu pause reste celui de vanilla.
9. Enregistrement FFmpeg de la **fenêtre Minecraft uniquement** (`gdigrab title=<titre exact>` de la fenêtre du processus de jeu lancé, jamais le bureau entier en repli silencieux : fenêtre introuvable = erreur claire, pas d'enregistrement). FPS et périphérique audio DirectShow optionnel configurables (`settings.json`). Conversion 720p/30 FPS H.264 + AAC en **file d'attente persistante** (`conversion-queue.json`) : une conversion interrompue par un crash repart au prochain démarrage. **Après conversion réussie et vérifiée** (fichier présent, taille > 0), l'enregistrement original non compressé est supprimé et l'historique est marqué (`originalRecordingDeleted`) ; jamais de suppression si la conversion est absente, vide, en cours ou en échec. Métadonnées JSON écrites à côté de chaque vidéo.
10. Skin synchronisé automatiquement au lancement depuis le profil Minecraft public du pseudo (bouton **SYNCHRONISER LE SKIN DU PSEUDO** aussi disponible), ou importé en PNG 64×64 / 64×32 ; appliqué localement via un resource pack de l'instance isolée.
11. Catégories/seeds multiples dans `event.json` (voir ci-dessous), sélection dans l'interface.
12. **Envoi manuel des enregistrements** : dès qu'une run terminée est convertie, le launcher met la vidéo compressée en file, calcule son SHA-256 et l'envoie en parties reprenables au serveur Chrono ISEN. Le serveur vérifie le fichier, le stocke en privé, puis son **bot Discord** publie le lien, la personne et le temps dans le salon de validation avec les boutons Valider/Refuser. Fermeture ou coupure pendant l'upload : reprise des parties manquantes au prochain lancement. Configuration dans l'onglet Tentatives (API HTTPS, code participant protégé par DPAPI, envoi auto activé par défaut ; webhook seulement en secours optionnel). Voir `DISCORD_BOT.md` et `SUBMISSION_API.md`.

## Configuration

Fichiers dans `%LOCALAPPDATA%\SpeedrunLauncher` :

| Fichier | Rôle |
|---|---|
| `profile.json` | pseudo, skin |
| `settings.json` | RAM, Java, résolution, plein écran, dossier d'instance, enregistrement, envoi manuel |
| `event.json` | catégories, seeds, API d'envoi, webhook Discord |
| `submission-queue.json` | file d'envoi des vidéos, parties déjà envoyées, reprise |
| `submission-code.dpapi` | code participant protégé par DPAPI (Windows), jamais en clair |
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
  "submissionApiUrl": "https://chrono.example.fr",
  "discordWebhook": ""
}
```

Ne commitez jamais `event.json` avec un vrai webhook : il est dans `.gitignore`. Le code participant ne va pas dans `event.json` : il est saisi dans l'onglet Tentatives et protégé localement par DPAPI. Avec le bot Discord côté serveur, `discordWebhook` peut rester vide.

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

# Serveur + bot Discord
dotnet run --project ChronoIsen.Server -c Release -- self-test
docker compose up -d --build

# Launcher
dotnet build SpeedrunLauncher.sln -c Release
dotnet publish SpeedrunLauncher -c Release -r win-x64 --self-contained false `
  -o SpeedrunLauncher\bin\Release\net8.0-windows\win-x64\publish-fixed
```

Aucun jar en clair n'est copié au publish. Pour préparer un poste, déposer temporairement le mod compilé et le timer dans `mods\` à côté de l'exécutable : au premier lancement d'une run, le launcher crée le pack chiffré local puis supprime ces jars en clair du dossier publié. Un `mods.pack` pré-généré ne s'ouvre que sur le poste/utilisateur Windows dont la clé DPAPI l'a créé ; pour distribuer un pack fermé à plusieurs participants, il faut brancher le mode phrase secrète d'événement du Core dans l'interface.

Installeur Inno Setup : publier en self-contained win-x64, préparer le payload (launcher, FFmpeg, jars du pack + `mods/pack-version.txt`), puis compiler `SpeedrunLauncherSetup.iss` pour obtenir `ChronoISEN-Setup-2.4.1.exe` (installation utilisateur, sans admin).

## Structure

- `SpeedrunLauncher` : interface WPF (fenêtre, lancement, enregistrement, signaux).
- `SpeedrunLauncher.Core` : logique testable sans WPF/Minecraft (réglages, catégories, manifeste strict, historique/PB/splits, machine à états de run, arguments FFmpeg, file de conversion, envoi reprenable des enregistrements, notification Discord, protocole signal v2, skin resource pack).
- `SpeedrunLauncher.Tests` : tests console autonomes du Core (aucune dépendance de test à télécharger).
- `SpeedrunLauncherMod` : mod Fabric menu + création de monde + signal v2, Gradle Wrapper 9.9.0 (checksum de distribution épinglé).
- `ChronoIsen.Server` : API de soumission, stockage privé des MP4, liens signés et bot Discord de validation/classement. Déploiement dans `DISCORD_BOT.md`.

## Limites connues

- La détection automatique de fin en jeu (mort du dragon, crédits…) n'est pas branchée : les API Minecraft 26.3 correspondantes n'ont pas été vérifiées, donc fin/abandon se font depuis le launcher ou par fermeture du jeu. Le protocole v2 et le mod savent déjà transporter `finish`/`abandon`/`reset`.
- Sodium, Lithium et Full Bright ne sont pas inclus : ajoutez-les au pack officiel puis régénérez le manifeste si vous les validez pour 26.3.
- Le skin est appliqué localement dans l'instance isolée uniquement ; ce n'est pas un skin de compte.
- L'audio n'est capturé que si un périphérique DirectShow est renseigné dans `settings.json`.
- Les contrôles locaux ne garantissent pas à eux seuls l'absence de triche ; validation par les organisateurs toujours nécessaire.
- Le serveur et le bot Discord sont implémentés, mais ils doivent encore être déployés par l'organisateur avec un nom de domaine HTTPS, un token de bot, les IDs des salons/rôles et les codes participants (voir `DISCORD_BOT.md`). Aucun secret Discord n'est dans le dépôt ni dans le launcher.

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
