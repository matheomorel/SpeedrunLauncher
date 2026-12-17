# Bot Discord et serveur Chrono ISEN

Le serveur Chrono ISEN fait trois choses dans un seul processus .NET 8 :

1. il reçoit automatiquement les enregistrements envoyés par le launcher ;
2. il les stocke en privé et sert des liens vidéo signés et temporaires ;
3. son bot Discord publie chaque tentative dans le salon de validation, avec
   la personne, le temps, le lien vidéo et les boutons **Valider** / **Refuser**.

Le webhook Discord côté participant n'est plus nécessaire quand le bot est
configuré. Il reste seulement un secours optionnel dans le launcher.

## Ce que fait le bot

- Publication automatique après réception complète et vérification SHA-256.
- Embed avec personne, temps, catégorie, seed, statut, lien vidéo et ID.
- Boutons **Valider** et **Refuser** réservés aux validateurs.
- Refus avec raison via une fenêtre Discord.
- Mise à jour du message après validation ou refus.
- Classement automatique optionnel dans un salon dédié : meilleur temps validé
  par participant et par catégorie.
- Commandes slash :
  - `/classement [categorie]`
  - `/en-attente`
  - `/tentative id`
  - `/valider id`
  - `/refuser id [raison]`
- Reprise des publications Discord en échec au redémarrage et toutes les minutes.
- Aucun intent « Message Content » : le bot ne lit pas les messages du serveur.

## Architecture

```text
Launcher Chrono ISEN
  │  code participant + upload en parties reprenables
  ▼
Serveur Chrono ISEN (HTTPS)
  ├─ API /v1/submissions
  ├─ stockage privé des MP4
  ├─ liens /watch signés, lecture avec Range
  └─ bot Discord
       ├─ salon de validation : embed + boutons
       └─ salon classement : message mis à jour
```

Les codes participants ne sont jamais stockés en clair : le serveur conserve
uniquement leur SHA-256. Les liens d'upload et de visionnage sont signés par
HMAC avec un secret généré dans le dossier de données.

## 1. Créer l'application Discord

1. Aller sur le [Discord Developer Portal](https://discord.com/developers/applications).
2. Créer une application **Chrono ISEN**.
3. Dans **Bot**, créer le bot et copier son token.
4. Ne pas activer **Message Content Intent** : il n'est pas nécessaire.
5. Dans **OAuth2 → URL Generator**, cocher `bot` et `applications.commands`.
6. Permissions du bot :
   - View Channel
   - Send Messages
   - Embed Links
   - Read Message History
   - Use Application Commands
7. Ouvrir l'URL générée et inviter le bot sur le serveur de l'événement.

Lien d'invitation équivalent, en remplaçant `APPLICATION_ID` :

```text
https://discord.com/oauth2/authorize?client_id=APPLICATION_ID&permissions=2147568640&scope=bot%20applications.commands
```

Ne jamais mettre le token du bot dans le dépôt, dans le launcher ou dans un
message Discord. Il va uniquement dans les variables d'environnement du serveur.

## 2. Préparer les salons et rôles

Créer, par exemple :

- `#validation-runs` : salon privé réservé aux organisateurs/validateurs ;
- `#classement` : salon public ou semi-public, optionnel ;
- rôle `Validateur Chrono` : personnes autorisées à valider/refuser.

Les administrateurs du serveur et les personnes avec **Manage Guild** peuvent
aussi valider. Pour les autres, renseigner les IDs des rôles validateurs.

Pour copier les IDs : Discord → Paramètres → Avancés → Mode développeur, puis
clic droit sur le serveur, le salon ou le rôle → **Copier l'identifiant**.

## 3. Configurer le serveur

Copier `.env.example` vers `.env` sur la machine de déploiement et remplir :

```env
CHRONO_PUBLIC_BASE_URL=https://chrono.example.fr
CHRONO_DISCORD_TOKEN=
CHRONO_DISCORD_GUILD_ID=...
CHRONO_DISCORD_VALIDATION_CHANNEL_ID=...
CHRONO_DISCORD_LEADERBOARD_CHANNEL_ID=...
CHRONO_DISCORD_VALIDATOR_ROLE_IDS=...
```

`CHRONO_PUBLIC_BASE_URL` doit être l'adresse HTTPS publique réelle du serveur.
C'est elle qui sert à construire les liens d'upload et les liens vidéo publiés
sur Discord.

Variables optionnelles :

| Variable | Défaut | Rôle |
|---|---:|---|
| `CHRONO_DATA_DIR` | `data` | Base JSON, secret serveur, uploads et vidéos |
| `CHRONO_MAX_FILE_BYTES` | 2 Gio | Taille maximale d'un MP4 |
| `CHRONO_PART_SIZE_BYTES` | 16 Mio | Taille de partie proposée |
| `CHRONO_VIEW_LINK_DAYS` | 30 | Durée des liens vidéo Discord |
| `CHRONO_UPLOAD_LINK_MINUTES` | 120 | Durée des liens d'upload |
| `CHRONO_MAX_ACTIVE_UPLOADS` | 3 | Uploads simultanés par participant |
| `CHRONO_MAX_SUBMISSIONS_PER_DAY` | 30 | Soumissions par participant et par jour |
| `CHRONO_DISCORD_APPLICATION_ID` | auto | ID d'application si la détection automatique ne convient pas |

## 4. Lancer avec Docker

```bash
docker compose up -d --build
docker compose logs -f chrono-isen
```

Le compose écoute sur `127.0.0.1:8787`. Il faut placer un reverse proxy HTTPS
devant, par exemple Caddy, Traefik ou nginx, avec un vrai certificat. Le
launcher refuse l'API en HTTP sauf sur `localhost`.

Exemple Caddy :

```caddyfile
chrono.example.fr {
    reverse_proxy 127.0.0.1:8787
    request_body {
        max_size 2100MB
    }
}
```

Penser aussi à augmenter les limites d'upload et les timeouts du reverse proxy :
une run de 20 minutes fait environ 550 Mo après conversion.

## 5. Lancer sans Docker

Prérequis : .NET 8.

```bash
dotnet run --project ChronoIsen.Server -c Release
```

Par défaut ASP.NET écoute selon `ASPNETCORE_URLS`. Exemple local :

```bash
ASPNETCORE_URLS=http://127.0.0.1:8787 \
CHRONO_PUBLIC_BASE_URL=http://localhost:8787 \
dotnet run --project ChronoIsen.Server -c Release
```

## 6. Créer les codes participants

Avec Docker :

```bash
docker compose exec chrono-isen \
  dotnet ChronoIsen.Server.dll participant add "Prénom Nom" --discord-id 123456789
```

Sans Docker :

```bash
dotnet run --project ChronoIsen.Server -c Release -- \
  participant add "Prénom Nom" --discord-id 123456789
```

Le code est affiché une seule fois. Le participant le colle dans le launcher,
onglet **Tentatives**, avec l'URL de l'API. Le champ webhook peut rester vide.

Autres commandes :

```bash
participant list
participant revoke <id-ou-nom>
self-test
```

## 7. Vérifier

```bash
curl https://chrono.example.fr/health
```

Réponse attendue :

```json
{
  "status": "ok",
  "discordBotConfigured": true
}
```

Puis faire une run de test : après conversion, la vidéo part automatiquement,
le serveur vérifie son SHA-256 et le bot publie le message de validation.

## Données et sauvegarde

Tout est dans `CHRONO_DATA_DIR` :

```text
data/
  database.json        participants, soumissions, validations, classement
  server-secret.key    secret HMAC des liens signés
  uploads/             parties en cours
  videos/              MP4 reçus et vérifiés
```

Sauvegarder ce dossier. Si `server-secret.key` change, les anciens liens
d'upload et de visionnage deviennent invalides.

## Limites actuelles

- Stockage local au serveur, pas encore S3/R2. Pour un événement ISEN avec un
  nombre raisonnable de participants, un VPS avec assez de disque suffit.
- Base JSON locale : simple et suffisante pour l'événement, pas pensée pour
  des milliers de soumissions simultanées.
- Le lien vidéo expire après `CHRONO_VIEW_LINK_DAYS` jours.
- La validation reste humaine : le bot publie et classe, il ne détecte pas la
  triche à la place des organisateurs.
