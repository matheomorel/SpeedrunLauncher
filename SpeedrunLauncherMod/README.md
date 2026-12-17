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

## Timer en jeu et menu pause

Le mod tiers `timer-for-speedruns-v1.4.4.jar` est un datapack de fonctions
scoreboard/title : sans Fabric API (il recommande `fabric-api-base`, absent du
pack), le Resource Loader qui enregistre les datapacks groupés des mods n'est
pas là, donc ses fonctions ne sont jamais chargées et rien ne s'affiche. Le
jar reste dans le pack, mais l'affichage est assuré par un chronomètre HUD
intégré à ce mod (`RunTimer` + `HudTimerMixin`) : monochrome, coin supérieur
gauche, format `HH:MM:SS`, armé au clic « Lancer la run », démarré à la
première frame dans le monde (la génération ne compte pas), temps mural
(continue pendant la pause), arrêté et réinitialisé au retour au menu titre.

Pendant une run, le bouton « World Options... » du menu pause Échap
(`PauseScreen.createPauseMenu`, champ `WORLD_OPTIONS`) est retiré
(`PauseScreenMixin`) pour empêcher de changer difficulté, mode de jeu ou
commandes en pleine run ; les autres boutons sont inchangés, et hors run le
menu pause est celui de vanilla.

## Build

```powershell
.\gradlew.bat verifyPureTests
.\gradlew.bat build
```

Gradle Wrapper 9.9.0, checksum de distribution épinglé dans `gradle/wrapper/gradle-wrapper.properties`. JVM 25 requise pour builder (Loom 1.20.2), compilation en release 21. Les mixins sont sensibles aux changements de mappings : version Minecraft exacte requise.
