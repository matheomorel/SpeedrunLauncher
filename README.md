# Speedrun Launcher V2

**Launcher officiel pour les événements Minecraft Speedrun**

Version du projet : V2
Jeu : Minecraft Java Edition 26.3
Catégorie : Any% Set Seed
Système : Windows 10 / Windows 11

---

## 1. Présentation du projet

Speedrun Launcher est un launcher personnalisé destiné à organiser des compétitions de speedrun sur Minecraft Java Edition. Il lance le jeu avec Fabric et le mod de chronomètre fourni, puis crée directement le monde de l'événement depuis le menu du jeu.

Il permet aux participants de lancer une partie avec une configuration identique, sans avoir à installer ou configurer manuellement les différents mods.

Le chronomètre est fourni par `timer-for-speedruns-v1.4.4.jar`. Le launcher démarre l'enregistrement de l'écran au clic sur « Lancer la run » dans Minecraft.

## Installation Windows

L'installeur `SpeedrunLauncherSetup.exe` installe le launcher pour l'utilisateur courant, sans droits administrateur. Il crée un raccourci dans le menu Démarrer; un raccourci sur le Bureau peut être sélectionné pendant l'installation. La désinstallation retire l'application, mais conserve les profils, les skins, FFmpeg et les vidéos dans `%LOCALAPPDATA%\SpeedrunLauncher`.

FFmpeg n'est pas inclus dans l'installeur. Pour l'enregistrement, `ffmpeg.exe` doit être disponible sous `%LOCALAPPDATA%\SpeedrunLauncher\ffmpeg.exe` ou dans le `PATH` Windows. Le premier lancement de Minecraft peut aussi nécessiter une connexion Internet pour télécharger les composants du jeu et de Fabric.

## 2. Configuration du jeu

| Paramètre                   | Configuration          |
| --------------------------- | ---------------------- |
| Jeu                         | Minecraft Java Edition |
| Version                     | 26.3                   |
| Catégorie                   | Any%                   |
| Type de seed                | Set Seed               |
| Système                     | Windows 10 / 11        |
| Résolution d'enregistrement | Résolution native      |
| Fréquence d'enregistrement  | 60 FPS                 |

La version du jeu et la seed sont définies par les organisateurs et identiques pour tous les participants. Le launcher utilise Fabric Loader 0.20.1 pour Minecraft 26.3 et configure automatiquement le monde en survie, difficulté normale, commandes désactivées et seed imposée.

### Lancement direct hors ligne

Le launcher s'appuie sur CmlLib.Core pour installer/vérifier Minecraft, installer les dépendances Fabric puis démarrer le profil Fabric dans `%APPDATA%\.minecraft` avec une session locale hors ligne. Aucune connexion ni authentification Microsoft n'est demandée. Ce mode est limité au jeu solo : le multijoueur, les services de compte et les profils/skins en ligne ne sont pas disponibles. Une connexion Internet peut rester nécessaire pour télécharger ou réparer les fichiers du jeu et les dépendances Fabric.

## 3. Gestion des mods

Le launcher possède un pack de mods officiel, préparé et contrôlé par les organisateurs.

### Règles

- Les mods officiels sont installés automatiquement.
- Les participants ne peuvent pas ajouter de mods depuis le launcher.
- Les fichiers du pack sont contrôlés avant le lancement.
- Les modifications non autorisées doivent entraîner un blocage du lancement.
- Les packs de ressources restent autorisés.

### Mods prévus

- `timer-for-speedruns-v1.4.4.jar`, fourni par l'organisateur.
- Mod Speedrun Launcher qui remplace les boutons Solo/Multijoueur/Realms et crée le monde de run.
- Sodium : optimisation graphique.
- Lithium : optimisation des performances.
- Full Bright : luminosité maximale.
- Outils internes de gestion de la compétition.

Le launcher vérifie le SHA-1 du mod de chronomètre attendu. FFmpeg doit être installé sous `%LOCALAPPDATA%\SpeedrunLauncher\ffmpeg.exe` ou accessible depuis le `PATH` Windows.

## 4. Interface du launcher

Le launcher possède une interface sombre inspirée de Minecraft, avec des accents verts.

Fonctionnalités prévues :

- Choix du pseudonyme.
- Importation d'un skin Minecraft au format PNG.
- Aperçu du skin en 3D.
- Bouton « Lancer la run » à la place du bouton Solo.
- Suppression des accès Multijoueur et Realms.
- Accès aux options habituelles.
- Accès aux packs de ressources.
- Affichage de la version et de la seed imposées.

## 5. Déroulement d'une run

1. Le joueur ouvre Speedrun Launcher.
2. Il renseigne son pseudonyme.
3. Le launcher vérifie les fichiers du jeu et les mods.
4. Le joueur clique sur « Lancer la run ».
5. Le launcher vérifie/télécharge Minecraft et Fabric, installe les mods requis, puis démarre directement Minecraft Java en mode solo hors ligne, sans compte Microsoft ni launcher officiel.
6. Dans le menu Minecraft, le joueur clique sur « Lancer la run ». Le monde prédéfini est créé automatiquement; l'enregistrement de l'écran démarre au même moment. Le mod fourni gère le chronomètre.
7. Le bouton « Terminer la run » dans le launcher arrête proprement l'enregistrement. Le chronomètre demeure géré par son mod.
8. La vidéo originale est conservée et une version 720p/30 FPS est créée automatiquement.
9. Si un webhook Discord est configuré, le launcher transmet les métadonnées de la run.

## 6. Enregistrement vidéo

L'enregistrement est effectué à partir du clic en jeu en :

- Capture : écran complet à la résolution native.
- Fréquence : 60 FPS.
- Format : MP4.
- Audio : non capturé.

Le bouton « Terminer la run » envoie la commande d'arrêt à FFmpeg afin de finaliser le MP4 avant la conversion. La vidéo originale est conservée dans `%LOCALAPPDATA%\SpeedrunLauncher\runs`.

### Conversion automatique

Après la run, la vidéo est convertie en :

- Résolution : 1280 × 720.
- Fréquence : 30 FPS.
- Codec vidéo : H.264.
- Audio : AAC.
- Conteneur : MP4.

Débit vidéo recommandé : 3 à 4 Mbps.

La durée maximale d'une run étant de 30 minutes, la vidéo convertie devrait peser environ 700 à 950 Mo selon le débit choisi.

## 7. Envoi automatique sur Discord

L'envoi est entièrement automatisé.

Le joueur n'a aucune manipulation à effectuer sur Discord.

### Fonctionnement

1. Le launcher termine la conversion vidéo.
2. Il transmet la vidéo au système de stockage prévu.
3. Le bot Discord récupère la vidéo ou son lien.
4. Le bot publie automatiquement un message dans le salon prévu.

### Informations publiées

- Pseudonyme du joueur.
- Seed utilisée.
- Version de Minecraft.
- Statut de validation de la run.

Le temps reste géré et affiché par le mod de chronomètre; le launcher ne lui substitue pas un chronomètre local.

## 8. Sécurité et intégrité des runs

Le launcher doit vérifier :

- La version de Minecraft.
- La seed imposée.
- Les fichiers des mods.
- L'intégrité des fichiers du jeu utilisés par la compétition.
- La configuration d'enregistrement.

Les contrôles locaux ne garantissent pas à eux seuls l'absence de triche. Une validation complémentaire par les organisateurs sera nécessaire.

## 9. Technologies envisagées

| Fonction         | Technologie                    |
| ---------------- | ------------------------------ |
| Launcher Windows | C# / WPF                       |
| Framework        | .NET 8                         |
| Lancement Java   | CmlLib.Core                    |
| Session de jeu   | CmlLib.Core (mode hors ligne)  |
| Jeu              | Minecraft Java 26.3            |
| Loader de mods   | Fabric Loader 0.20.1           |
| Enregistrement   | FFmpeg ou solution équivalente |
| Conversion vidéo | FFmpeg                         |
| Bot Discord      | API Discord                    |
| Stockage vidéo   | Stockage externe à définir     |

## 10. Éléments restant à développer

- [x] Lancement direct de Minecraft Java sans ouvrir le launcher officiel.
- [x] Lancement solo hors ligne sans authentification Microsoft.
- [x] Installation du profil Fabric et des mods requis.
- [x] Intégration du mod de chronomètre fourni.
- [ ] Aperçu 3D des skins.
- [ ] Verrouillage et vérification des mods.
- [x] Création automatique du monde avec la seed imposée.
- [ ] Détection de la fin de run.
- [x] Enregistrement de l'écran au clic sur « Lancer la run ».
- [x] Conversion automatique en 720p / 30 FPS.
- [ ] Création et connexion du bot Discord.
- [ ] Stockage et transmission automatiques des vidéos.
- [ ] Gestion des erreurs et des interruptions réseau.

---

**Speedrun Launcher V2**

*Une configuration identique pour tous. Une run enregistrée automatiquement. Un résultat transmis sans intervention du joueur.*
