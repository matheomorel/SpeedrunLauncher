# API d'envoi des enregistrements Chrono ISEN

Ce document décrit le contrat serveur attendu par le launcher pour envoyer
automatiquement l'enregistrement compressé d'une run terminée, puis publier
sur Discord un message contenant le lien de la vidéo, la personne et le temps.

Le launcher, le serveur, le stockage privé local et le bot Discord sont
implémentés dans ce dépôt. L'organisateur doit encore déployer le serveur en
HTTPS et renseigner ses secrets Discord côté serveur uniquement. Aucun secret
de stockage ou token Discord ne doit être intégré au launcher.

## Flux

1. Une run se termine.
2. FFmpeg convertit l'enregistrement en MP4 720p30.
3. Si l'envoi automatique est activé, le launcher met la tentative en file
   dans `submission-queue.json`.
4. Le launcher calcule le SHA-256 de la vidéo compressée.
5. Il appelle `POST /v1/submissions` avec le code participant.
6. Le serveur crée ou retrouve la soumission, démarre ou reprend un upload
   multipart dans le stockage privé et renvoie des URLs temporaires.
7. Le launcher envoie chaque partie directement au stockage en `PUT`.
8. Il appelle `POST /v1/submissions/{submissionId}/complete`.
9. Le serveur vérifie les parties, la taille et le SHA-256, finalise l'objet
   et renvoie un lien de visionnage.
10. Le bot Discord côté serveur publie le message de validation : lien,
    personne, temps, catégorie, seed, statut et boutons Valider/Refuser.

Si le launcher se ferme pendant l'upload, les parties terminées sont déjà
persistées localement. Au redémarrage, l'appel idempotent à
`POST /v1/submissions` doit renvoyer le même `submissionId`, le même
`uploadId`, la même taille de partie et des URLs fraîches pour les parties
manquantes.

Si Discord échoue après la réception de la vidéo, le serveur réessaie la
publication du message. La vidéo n'est jamais réuploadée.

## Configuration côté launcher

Dans l'onglet **Tentatives** :

- **API d'envoi** : base HTTPS du serveur, par exemple
  `https://chrono.example.fr`. HTTP n'est accepté que pour `localhost`.
- **Code participant** : code unique remis au participant. Il est stocké
  localement protégé par DPAPI CurrentUser dans `submission-code.dpapi`,
  jamais en clair dans `settings.json`.
- **Webhook Discord (optionnel)** : secours seulement si le bot serveur n'est
  pas configuré. Avec le bot, laisser ce champ vide.
- **Envoi auto** : activé par défaut. Quand il est désactivé, le bouton
  **ENVOYER** de chaque tentative reste disponible.

Tant qu'un élément manque, les tentatives restent en file. Elles partent dès
que la configuration est complétée.

> Le bot Discord côté serveur est la voie normale : aucun webhook ni token
> Discord n'est présent sur le PC des participants. Le webhook optionnel du
> launcher ne sert qu'en secours et peut être extrait par le participant.

## Authentification

Toutes les requêtes vers l'API portent :

```http
Authorization: Bearer <code-participant>
X-Chrono-Client: ChronoISEN/2.3.0
Idempotency-Key: <run-id>:<sha256-video>
```

Le code participant n'est jamais envoyé aux URLs temporaires de stockage.

Le serveur doit associer chaque code à un participant inscrit, appliquer des
quotas et refuser les codes inconnus, expirés ou révoqués. Il ne doit pas
faire confiance au pseudo seul pour identifier la personne.

## Créer ou reprendre une soumission

```http
POST /v1/submissions
Content-Type: application/json
```

Corps envoyé par le launcher :

```json
{
  "client": "ChronoISEN/2.3.0",
  "preferredPartSizeBytes": 16777216,
  "run": {
    "id": "identifiant-local-de-la-run",
    "username": "Matheo_83",
    "categoryId": "any-set-seed",
    "categoryName": "Any% Set Seed",
    "seed": "3970080857894574269",
    "minecraftVersion": "26.3",
    "worldName": "Speedrun-...",
    "startedAt": "2026-12-17T20:00:00+01:00",
    "endedAt": "2026-12-17T20:10:00+01:00",
    "finalTimeMilliseconds": 600000,
    "status": "Finished",
    "splits": [
      {
        "name": "Nether",
        "elapsedMilliseconds": 120000,
        "at": "2026-12-17T20:02:00+01:00"
      }
    ]
  },
  "file": {
    "name": "run_720p30.mp4",
    "sizeBytes": 275000000,
    "sha256": "empreinte-hexadecimale-en-minuscules",
    "contentType": "video/mp4"
  }
}
```

Réponse quand un upload est nécessaire :

```json
{
  "submissionId": "sub_123",
  "uploadId": "upload_123",
  "status": "uploading",
  "partSizeBytes": 16777216,
  "parts": [
    {
      "partNumber": 1,
      "uploadUrl": "https://stockage.example/...signature...",
      "expiresAt": "2026-12-17T21:00:00+01:00"
    }
  ],
  "completedParts": [
    {
      "partNumber": 2,
      "etag": "etag-de-la-partie-2",
      "sizeBytes": 16777216
    }
  ]
}
```

Règles serveur :

- L'opération est idempotente pour le couple participant +
  `Idempotency-Key`.
- En reprise, renvoyer le même `submissionId`, le même `uploadId` et la même
  `partSizeBytes`.
- Fournir une URL temporaire pour chaque partie manquante.
- `completedParts` peut contenir les parties déjà reçues par le stockage.
- Pour un stockage S3/R2, respecter ses contraintes multipart : parties
  d'au moins 5 Mio sauf la dernière, maximum 10 000 parties.
- Refuser les fichiers non MP4, les tailles absurdes et les durées/temps
  incohérents selon les règles de l'événement.
- Limiter le nombre de soumissions actives par participant et par catégorie.

Réponse si la même vidéo a déjà été reçue complètement :

```json
{
  "submissionId": "sub_123",
  "status": "submitted",
  "viewUrl": "https://videos.example/watch/sub_123",
  "submittedAt": "2026-12-17T20:12:00+01:00"
}
```

Dans ce cas, le launcher ne réupload rien.

## Envoyer les parties

Pour chaque partie manquante :

```http
PUT <uploadUrl>
Content-Type: video/mp4
Content-Length: <taille-exacte-de-la-partie>

<octets de la partie>
```

Le stockage doit renvoyer un en-tête `ETag`. Le launcher conserve
`partNumber`, `etag` et la taille après chaque partie réussie.

Les erreurs réseau et HTTP `408`, `425`, `429`, `500`, `502`, `503`, `504`
sont réessayées automatiquement avec attente progressive. `Retry-After` est
respecté, avec un plafond de deux minutes par attente.

## Finaliser

```http
POST /v1/submissions/{submissionId}/complete
Content-Type: application/json
```

```json
{
  "uploadId": "upload_123",
  "sha256": "empreinte-hexadecimale-en-minuscules",
  "sizeBytes": 275000000,
  "parts": [
    { "partNumber": 1, "etag": "etag-1" },
    { "partNumber": 2, "etag": "etag-2" }
  ]
}
```

Le serveur doit :

1. vérifier que la soumission appartient au participant authentifié ;
2. vérifier que toutes les parties attendues sont présentes ;
3. finaliser l'upload multipart ;
4. vérifier la taille finale ;
5. vérifier le SHA-256 final, ou au minimum le comparer à l'empreinte
   annoncée et signaler toute incohérence aux organisateurs ;
6. marquer la soumission comme reçue, en attente de validation ;
7. renvoyer un lien de visionnage HTTPS.

Réponse :

```json
{
  "submissionId": "sub_123",
  "status": "submitted",
  "viewUrl": "https://videos.example/watch/sub_123",
  "submittedAt": "2026-12-17T20:12:00+01:00"
}
```

`complete` doit aussi être idempotent : un second appel pour une soumission
déjà finalisée renvoie le même statut et le même lien.

## Erreurs

Format recommandé :

```json
{
  "error": {
    "code": "participant_code_invalid",
    "message": "Code participant invalide ou expiré."
  }
}
```

Le launcher affiche `message` au participant. Ne jamais renvoyer de secret,
d'URL signée complète ou de détail interne dans les erreurs.

## Lien de visionnage

Le lien renvoyé dans `viewUrl` est publié dans le salon Discord de
validation. Il doit donc être :

- en HTTPS ;
- difficile à deviner ;
- limité dans le temps ou révocable ;
- en lecture seule ;
- incapable de supprimer ou remplacer la vidéo.

Le stockage lui-même doit rester privé. Ne pas rendre le bucket public.

## Conservation

Prévoir dès le départ :

- suppression des uploads multipart abandonnés ;
- suppression ou archivage des vidéos après validation et fin de l'événement ;
- journal des soumissions : participant, run, temps annoncé, hash, taille,
  dates, statut de validation ;
- procédure pour remplacer une soumission avant la date limite ;
- quotas par participant pour éviter qu'un code divulgué remplisse le
  stockage.

## Déploiement

Le serveur fourni dans `ChronoIsen.Server` implémente ce contrat avec un
stockage local privé. Le bot Discord publie les validations et le classement.
Procédure complète : `DISCORD_BOT.md`.
