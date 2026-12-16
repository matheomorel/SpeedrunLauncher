# SpeedrunLauncherMod

Mod Fabric client (Java 21, Minecraft 26.3, Fabric Loader 0.20.1) : remplace le menu titre par « Lancer la run », signale le launcher, puis crée le monde de run (survie, normal, commandes désactivées, seed imposée).

## Configuration

Le launcher écrit `config/speedrunlauncher.properties` dans l'instance isolée :

```properties
seed=3970080857894574269
signal-port=12345
signal-token=<jeton éphémère, ne jamais committer>
signal-version=2
run-id=<id de run>
category=any-set-seed
world-name=Speedrun-xxxxxxxx
```

Rétrocompatible v1 : `seed`, `signal-port`, `signal-token` suffisent (démarrage seul).

## Signal local

TCP loopback vers le launcher. Ligne 1 : token. Ligne 2 (v2) : `event=start|finish|abandon|reset;run-id=...;category=...;seed=...;world=...`. Le launcher répond `STARTED` ou `ERROR ...`. Le token n'est jamais journalisé.

La détection automatique de fin/abandon en jeu n'est pas branchée tant que les événements Minecraft 26.3 ne sont pas vérifiés en compilation ; le protocole transporte déjà ces événements.

## Build

```powershell
.\gradlew.bat verifyPureTests
.\gradlew.bat build
```

Gradle Wrapper 8.14.3, checksum de distribution épinglé dans `gradle/wrapper/gradle-wrapper.properties`. Les mixins sont sensibles aux changements de mappings : version Minecraft exacte requise.
