using System.Security.Cryptography;
using System.Text.Json;
using ChronoIsen.Server;
using Microsoft.AspNetCore.Http.Features;

var options = ServerOptions.FromEnvironment();

if (args.Length > 0)
{
    return await Cli.RunAsync(args, options);
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(server =>
{
    server.Limits.MaxRequestBodySize = options.MaxFileBytes + 1024 * 1024;
});
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<DiscordBotService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DiscordBotService>());

var app = builder.Build();
var store = app.Services.GetRequiredService<Store>();
var bot = app.Services.GetRequiredService<DiscordBotService>();

app.MapGet("/", () => Results.Json(new
{
    service = "Chrono ISEN",
    status = "ok",
    discordBotConfigured = bot.Configured
}));

app.MapGet("/health", () => Results.Json(new
{
    status = "ok",
    discordBotConfigured = bot.Configured,
    time = DateTimeOffset.UtcNow
}));

var setupAttempts = 0;
app.MapGet("/setup/discord", () =>
{
    if (string.IsNullOrWhiteSpace(options.SetupCodeHashFile) ||
        !File.Exists(options.SetupCodeHashFile))
        return Results.NotFound();
    const string html = """
        <!doctype html><html lang="fr"><meta charset="utf-8">
        <title>Chrono ISEN — initialisation Discord</title>
        <style>body{font-family:system-ui;background:#111;color:#eee;max-width:560px;margin:40px auto;padding:20px}label{display:block;margin:18px 0 6px}input{width:100%;box-sizing:border-box;padding:12px;background:#222;color:#fff;border:1px solid #555}button{margin-top:22px;padding:12px 18px;background:#fff;color:#000;border:0;font-weight:700}</style>
        <h1>Chrono ISEN</h1><p>Colle le code d’initialisation temporaire et le token du bot. Le token est écrit uniquement sur le PC qui héberge le serveur, puis cette page est désactivée.</p>
        <form id="setupForm" method="post" action="/setup/discord">
        <label>Code d’initialisation<input id="setupCode" name="setupCode" type="password" autocomplete="one-time-code" required></label>
        <label>Token Discord du bot<input id="discordToken" name="discordToken" type="password" autocomplete="off" required></label>
        <button id="pasteToken" type="button">Coller le token depuis le presse-papiers</button>
        <p id="pasteStatus" role="status"></p>
        <button type="submit">Initialiser le bot</button></form>
        <script>
        document.getElementById('pasteToken').addEventListener('click', async () => {
          const status = document.getElementById('pasteStatus');
          try {
            const token = (await navigator.clipboard.readText()).trim();
            if (!token) { status.textContent = 'Presse-papiers vide.'; return; }
            document.getElementById('discordToken').value = token;
            status.textContent = 'Token collé (' + token.length + ' caractères).';
          } catch {
            status.textContent = 'Lecture du presse-papiers refusée par le navigateur.';
          }
        });
        </script></html>
        """;
    return Results.Content(html, "text/html; charset=utf-8");
});

app.MapPost("/setup/discord", async (HttpRequest request, IHostApplicationLifetime lifetime) =>
{
    if (string.IsNullOrWhiteSpace(options.SetupCodeHashFile) ||
        string.IsNullOrWhiteSpace(options.DiscordTokenFile) ||
        !File.Exists(options.SetupCodeHashFile))
        return Results.NotFound();
    if (Interlocked.Increment(ref setupAttempts) > 5)
        return Error(429, "setup_locked", "Initialisation verrouillée après trop de tentatives.");

    var form = await request.ReadFormAsync();
    var setupCode = form["setupCode"].ToString().Trim();
    var discordToken = form["discordToken"].ToString().Trim();
    if (discordToken.StartsWith("Bot ", StringComparison.OrdinalIgnoreCase))
        discordToken = discordToken[4..].Trim();
    var expectedHash = (await File.ReadAllTextAsync(options.SetupCodeHashFile)).Trim();
    var actualHash = Security.HashParticipantCode(setupCode);
    var hashMatches = expectedHash.Length == actualHash.Length &&
        CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(expectedHash.ToLowerInvariant()),
            System.Text.Encoding.ASCII.GetBytes(actualHash));
    if (!hashMatches)
        return Error(401, "setup_code_invalid", "Code d’initialisation invalide.");
    if (discordToken.Length is < 50 or > 200 || discordToken.Any(char.IsWhiteSpace))
        return Error(400, "discord_token_invalid", "Token Discord invalide.");

    var tokenDirectory = Path.GetDirectoryName(Path.GetFullPath(options.DiscordTokenFile))!;
    Directory.CreateDirectory(tokenDirectory);
    var tempTokenFile = options.DiscordTokenFile + ".tmp-" + Guid.NewGuid().ToString("N");
    await File.WriteAllTextAsync(tempTokenFile, discordToken);
    File.Move(tempTokenFile, options.DiscordTokenFile, overwrite: true);
    File.Delete(options.SetupCodeHashFile);
    _ = Task.Run(async () =>
    {
        await Task.Delay(750);
        lifetime.StopApplication();
    });
    return Results.Content(
        "<!doctype html><html lang=\"fr\"><meta charset=\"utf-8\"><title>Chrono ISEN</title>" +
        "<body style=\"font-family:system-ui;background:#111;color:#eee;max-width:560px;margin:40px auto;padding:20px\">" +
        "<h1>Bot initialisé</h1><p>Le serveur redémarre sur le PC et connecte le bot à Enfergame². Tu peux fermer cette page.</p></body></html>",
        "text/html; charset=utf-8");
});


var registrationAttempts = new System.Collections.Concurrent.ConcurrentDictionary<string, List<DateTimeOffset>>();
app.MapPost("/v1/register", async (HttpRequest request) =>
{
    var ip = request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    var now = DateTimeOffset.UtcNow;
    var attempts = registrationAttempts.GetOrAdd(ip, _ => new List<DateTimeOffset>());
    lock (attempts)
    {
        attempts.RemoveAll(t => t < now.AddHours(-1));
        if (attempts.Count >= 10)
            return Error(429, "registration_rate_limited", "Trop d'inscriptions depuis cette adresse. Réessaie plus tard.");
        attempts.Add(now);
    }
    RegisterRequest? body;
    try { body = await request.ReadFromJsonAsync<RegisterRequest>(); }
    catch { return Error(400, "invalid_json", "Corps de requête JSON invalide."); }
    var displayName = (body?.DisplayName ?? "").Trim();
    if (displayName.Length is < 2 or > 32 || displayName.Any(char.IsControl))
        return Error(400, "display_name_invalid", "Pseudo invalide.");
    var code = Security.NewParticipantCode();
    var participant = new Participant
    {
        Id = Security.NewId("participant"),
        DisplayName = displayName,
        CodeHash = Security.HashParticipantCode(code),
        CreatedAt = now
    };
    await store.UpdateAsync(db => db.Participants.Add(participant));
    return Results.Json(new
    {
        participantId = participant.Id,
        displayName = participant.DisplayName,
        code
    }, statusCode: 201);
});

app.MapPost("/v1/submissions", async (HttpRequest request) =>
{
    var participant = await AuthenticateAsync(request, store);
    if (participant is null)
        return Error(401, "participant_code_invalid", "Code participant invalide ou expiré.");

    var idempotencyKey = request.Headers["Idempotency-Key"].ToString().Trim();
    if (idempotencyKey.Length is 0 or > 240)
        return Error(400, "idempotency_key_missing", "Clé d'idempotence manquante ou invalide.");

    InitiateRequest? body;
    try
    {
        body = await request.ReadFromJsonAsync<InitiateRequest>();
    }
    catch
    {
        return Error(400, "invalid_json", "Corps de requête JSON invalide.");
    }
    if (body?.Run is null || body.File is null)
        return Error(400, "submission_incomplete", "Run ou fichier manquant.");

    var validationError = ValidateInitiate(body, options);
    if (validationError is not null)
        return validationError;

    var now = DateTimeOffset.UtcNow;
    var result = await store.UpdateAsync<(Submission? Submission, IResult? Error)>(db =>
    {
        // Le nom affiché suit toujours le pseudo du launcher.
        var runUsername = (body.Run.Username ?? "").Trim();
        if (runUsername.Length is >= 2 and <= 32 && !runUsername.Any(char.IsControl))
        {
            var stored = db.Participants.FirstOrDefault(p => p.Id == participant.Id);
            if (stored is not null) stored.DisplayName = runUsername;
            participant.DisplayName = runUsername;
        }
        var existing = db.Submissions.FirstOrDefault(s =>
            s.ParticipantId == participant.Id && s.IdempotencyKey == idempotencyKey);
        if (existing is not null)
        {
            if (!string.Equals(existing.Sha256, body.File.Sha256, StringComparison.OrdinalIgnoreCase) ||
                existing.SizeBytes != body.File.SizeBytes ||
                existing.Run.Id != body.Run.Id)
            {
                return (null, Error(409, "idempotency_conflict",
                    "Cette clé d'idempotence correspond déjà à un autre enregistrement."));
            }
            existing.ParticipantName = participant.DisplayName;
            existing.ParticipantDiscordUserId = participant.DiscordUserId;
            existing.UpdatedAt = now;
            return (Clone(existing), null);
        }

        var activeUploads = db.Submissions.Count(s =>
            s.ParticipantId == participant.Id && s.Status == "uploading");
        if (activeUploads >= options.MaxActiveUploadsPerParticipant)
        {
            return (null, Error(429, "too_many_active_uploads",
                "Trop d'envois en cours pour ce participant. Réessaie dans quelques minutes."));
        }

        var submissionsToday = db.Submissions.Count(s =>
            s.ParticipantId == participant.Id && s.CreatedAt.UtcDateTime.Date == now.UtcDateTime.Date);
        if (submissionsToday >= options.MaxSubmissionsPerDay)
        {
            return (null, Error(429, "daily_quota_reached",
                "Quota quotidien de soumissions atteint pour ce participant."));
        }

        var partSize = Math.Clamp(
            body.PreferredPartSizeBytes ?? options.DefaultPartSizeBytes,
            64L * 1024, 64L * 1024 * 1024);
        var submission = new Submission
        {
            Id = Security.NewId("sub"),
            ParticipantId = participant.Id,
            ParticipantName = participant.DisplayName,
            ParticipantDiscordUserId = participant.DiscordUserId,
            IdempotencyKey = idempotencyKey,
            UploadId = Security.NewId("upload"),
            Status = "uploading",
            ValidationStatus = "pending",
            Run = body.Run,
            FileName = Path.GetFileName(body.File.Name ?? "recording.mp4"),
            SizeBytes = body.File.SizeBytes,
            Sha256 = body.File.Sha256!.ToLowerInvariant(),
            PartSizeBytes = partSize,
            CreatedAt = now,
            UpdatedAt = now,
            DiscordStatus = bot.Configured ? "pending" : "not-configured"
        };
        db.Submissions.Add(submission);
        return (Clone(submission), null);
    });

    if (result.Error is not null)
        return result.Error;
    var submission = result.Submission!;
    Directory.CreateDirectory(store.UploadDirectory(submission.Id));

    if (submission.Status == "submitted")
        return Results.Json(SubmittedResponse(request, store, submission));

    var completed = submission.Parts
        .OrderBy(p => p.PartNumber)
        .Select(p => new
        {
            partNumber = p.PartNumber,
            etag = p.ETag,
            sizeBytes = p.SizeBytes
        })
        .ToArray();
    var completedNumbers = submission.Parts.Select(p => p.PartNumber).ToHashSet();
    var expiresAt = DateTimeOffset.UtcNow.AddMinutes(options.UploadLinkMinutes);
    var parts = Enumerable.Range(1, submission.PartCount)
        .Where(partNumber => !completedNumbers.Contains(partNumber))
        .Select(partNumber => new
        {
            partNumber,
            uploadUrl = $"{BaseUrl(request, options)}/v1/uploads/{submission.Id}/parts/{partNumber}" +
                        $"?token={Uri.EscapeDataString(Security.UploadToken(store, submission, partNumber))}",
            expiresAt
        })
        .ToArray();

    return Results.Json(new
    {
        submissionId = submission.Id,
        uploadId = submission.UploadId,
        status = "uploading",
        partSizeBytes = submission.PartSizeBytes,
        parts,
        completedParts = completed
    });
});

app.MapPut("/v1/uploads/{submissionId}/parts/{partNumber:int}",
    async (HttpRequest request, string submissionId, int partNumber) =>
    {
        var submission = await GetSubmissionAsync(store, submissionId);
        if (submission is null)
            return Error(404, "submission_not_found", "Soumission introuvable.");
        if (submission.Status == "submitted")
            return Error(409, "already_submitted", "Cette soumission est déjà finalisée.");
        if (partNumber < 1 || partNumber > submission.PartCount)
            return Error(400, "invalid_part", "Numéro de partie invalide.");
        if (!Security.VerifyUploadToken(
                store, request.Query["token"], submission.Id, submission.UploadId, partNumber))
            return Error(401, "upload_link_invalid", "Lien d'upload invalide ou expiré.");

        var expectedSize = submission.ExpectedPartSize(partNumber);
        if (request.ContentLength is not null && request.ContentLength != expectedSize)
            return Error(400, "invalid_part_size", "Taille de partie incorrecte.");

        Directory.CreateDirectory(store.UploadDirectory(submission.Id));
        var finalPath = store.PartPath(submission.Id, partNumber);
        var tempPath = finalPath + ".tmp-" + Guid.NewGuid().ToString("N");
        long written = 0;
        string etag;
        try
        {
            using var sha = SHA256.Create();
            await using (var output = new FileStream(
                             tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             1024 * 1024, useAsync: true))
            {
                var buffer = new byte[1024 * 1024];
                int read;
                while ((read = await request.Body.ReadAsync(buffer)) > 0)
                {
                    written += read;
                    if (written > expectedSize)
                        return Error(400, "invalid_part_size", "Taille de partie incorrecte.");
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    await output.WriteAsync(buffer.AsMemory(0, read));
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                etag = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
            }

            if (written != expectedSize)
                return Error(400, "invalid_part_size", "Taille de partie incorrecte.");

            File.Move(tempPath, finalPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // Nettoyage best-effort.
            }
        }

        await store.UpdateAsync(db =>
        {
            var current = db.Submissions.FirstOrDefault(s => s.Id == submissionId);
            if (current is null) return;
            current.Parts.RemoveAll(p => p.PartNumber == partNumber);
            current.Parts.Add(new PartReceipt
            {
                PartNumber = partNumber,
                ETag = etag,
                SizeBytes = written,
                ReceivedAt = DateTimeOffset.UtcNow
            });
            current.Parts.Sort((a, b) => a.PartNumber.CompareTo(b.PartNumber));
            current.UpdatedAt = DateTimeOffset.UtcNow;
        });

        request.HttpContext.Response.Headers.ETag = $"\"{etag}\"";
        return Results.Json(new { partNumber, etag, sizeBytes = written });
    });

app.MapPost("/v1/submissions/{submissionId}/complete",
    async (HttpRequest request, string submissionId) =>
    {
        var participant = await AuthenticateAsync(request, store);
        if (participant is null)
            return Error(401, "participant_code_invalid", "Code participant invalide ou expiré.");

        var submission = await GetSubmissionAsync(store, submissionId);
        if (submission is null || submission.ParticipantId != participant.Id)
            return Error(404, "submission_not_found", "Soumission introuvable.");
        if (submission.Status == "submitted")
            return Results.Json(SubmittedResponse(request, store, submission));

        CompleteRequest? body;
        try
        {
            body = await request.ReadFromJsonAsync<CompleteRequest>();
        }
        catch
        {
            return Error(400, "invalid_json", "Corps de requête JSON invalide.");
        }
        if (body is null ||
            body.UploadId != submission.UploadId ||
            !string.Equals(body.Sha256, submission.Sha256, StringComparison.OrdinalIgnoreCase) ||
            body.SizeBytes != submission.SizeBytes)
        {
            return Error(400, "complete_mismatch",
                "Les informations de finalisation ne correspondent pas à la soumission.");
        }

        var announcedParts = body.Parts
            .GroupBy(p => p.PartNumber)
            .ToDictionary(g => g.Key, g => g.Last().ETag?.Trim().Trim('"'));
        if (announcedParts.Count != submission.PartCount ||
            Enumerable.Range(1, submission.PartCount).Any(n => !announcedParts.ContainsKey(n)))
        {
            return Error(400, "parts_incomplete", "Toutes les parties n'ont pas été annoncées.");
        }

        foreach (var partNumber in Enumerable.Range(1, submission.PartCount))
        {
            var receipt = submission.Parts.FirstOrDefault(p => p.PartNumber == partNumber);
            var path = store.PartPath(submission.Id, partNumber);
            if (receipt is null ||
                !string.Equals(receipt.ETag, announcedParts[partNumber], StringComparison.OrdinalIgnoreCase) ||
                receipt.SizeBytes != submission.ExpectedPartSize(partNumber) ||
                !File.Exists(path) ||
                new FileInfo(path).Length != submission.ExpectedPartSize(partNumber))
            {
                return Error(409, "parts_missing",
                    $"La partie {partNumber}/{submission.PartCount} est absente ou incohérente.");
            }
        }

        Directory.CreateDirectory(store.VideosDirectory);
        var finalPath = store.VideoPath(submission.Id);
        var tempPath = finalPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using var sha = SHA256.Create();
            long total = 0;
            await using (var output = new FileStream(
                             tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             1024 * 1024, useAsync: true))
            {
                var buffer = new byte[1024 * 1024];
                foreach (var partNumber in Enumerable.Range(1, submission.PartCount))
                {
                    await using var input = new FileStream(
                        store.PartPath(submission.Id, partNumber),
                        FileMode.Open, FileAccess.Read, FileShare.Read,
                        1024 * 1024, useAsync: true);
                    int read;
                    while ((read = await input.ReadAsync(buffer)) > 0)
                    {
                        total += read;
                        sha.TransformBlock(buffer, 0, read, null, 0);
                        await output.WriteAsync(buffer.AsMemory(0, read));
                    }
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            }

            var actualHash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
            if (total != submission.SizeBytes ||
                !string.Equals(actualHash, submission.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return Error(422, "hash_mismatch",
                    "L'enregistrement reçu ne correspond pas à l'empreinte annoncée.");
            }

            File.Move(tempPath, finalPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // Nettoyage best-effort.
            }
        }

        var submitted = await store.UpdateAsync(db =>
        {
            var current = db.Submissions.First(s => s.Id == submissionId);
            if (current.Status != "submitted")
            {
                current.Status = "submitted";
                current.SubmittedAt = DateTimeOffset.UtcNow;
                current.DiscordStatus = bot.Configured ? "pending" : "not-configured";
                current.DiscordError = bot.Configured
                    ? null
                    : "Bot Discord non configuré côté serveur.";
                current.UpdatedAt = DateTimeOffset.UtcNow;
            }
            return Clone(current);
        });

        try
        {
            var uploadDirectory = store.UploadDirectory(submission.Id);
            if (Directory.Exists(uploadDirectory))
                Directory.Delete(uploadDirectory, recursive: true);
        }
        catch
        {
            // Les parties peuvent être nettoyées plus tard.
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await bot.PublishSubmissionAsync(submitted.Id);
            }
            catch
            {
                // Le statut d'erreur est déjà enregistré par le bot.
            }
        });

        return Results.Json(SubmittedResponse(request, store, submitted));
    });

app.MapGet("/watch/{submissionId}", async (HttpRequest request, string submissionId) =>
{
    var submission = await GetSubmissionAsync(store, submissionId);
    if (submission is null || submission.Status != "submitted")
        return Results.NotFound();
    if (!Security.VerifyViewToken(store, request.Query["token"], submission))
        return Error(401, "view_link_invalid", "Lien vidéo invalide ou expiré.");

    var path = store.VideoPath(submission.Id);
    if (!File.Exists(path))
        return Results.NotFound();

    return Results.File(
        path,
        contentType: "video/mp4",
        fileDownloadName: submission.FileName,
        enableRangeProcessing: true);
});

app.Run();
return 0;

static async Task<Participant?> AuthenticateAsync(HttpRequest request, Store store)
{
    var authorization = request.Headers.Authorization.ToString();
    const string prefix = "Bearer ";
    if (!authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        return null;
    var code = authorization[prefix.Length..].Trim();
    if (code.Length is 0 or > 200)
        return null;
    var hash = Security.HashParticipantCode(code);
    return await store.ReadAsync(db =>
    {
        var participant = db.Participants.FirstOrDefault(p =>
            !p.Revoked && string.Equals(p.CodeHash, hash, StringComparison.Ordinal));
        return participant is null ? null : Clone(participant);
    });
}

static async Task<Submission?> GetSubmissionAsync(Store store, string submissionId) =>
    await store.ReadAsync(db =>
    {
        var submission = db.Submissions.FirstOrDefault(s => s.Id == submissionId);
        return submission is null ? null : Clone(submission);
    });

static T Clone<T>(T value) =>
    JsonSerializer.Deserialize<T>(
        JsonSerializer.Serialize(value),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

static string BaseUrl(HttpRequest request, ServerOptions options) =>
    !string.IsNullOrWhiteSpace(options.PublicBaseUrl)
        ? options.PublicBaseUrl.TrimEnd('/')
        : $"{request.Scheme}://{request.Host}";

static object SubmittedResponse(HttpRequest request, Store store, Submission submission) => new
{
    submissionId = submission.Id,
    status = "submitted",
    validationStatus = submission.ValidationStatus,
    viewUrl = $"{BaseUrl(request, store.Options)}/watch/{submission.Id}" +
              $"?token={Uri.EscapeDataString(Security.ViewToken(store, submission))}",
    submittedAt = submission.SubmittedAt,
    discordHandledByServer = store.Options.DiscordConfigured,
    discordStatus = submission.DiscordStatus,
    discordMessageId = submission.DiscordMessageId
};

static IResult? ValidateInitiate(InitiateRequest body, ServerOptions options)
{
    var run = body.Run!;
    var file = body.File!;
    if (string.IsNullOrWhiteSpace(run.Id) || run.Id.Length > 200 ||
        string.IsNullOrWhiteSpace(run.Username) || run.Username.Length > 100 ||
        string.IsNullOrWhiteSpace(run.CategoryId) || run.CategoryId.Length > 100 ||
        (run.CategoryName?.Length ?? 0) > 200 ||
        (run.Seed?.Length ?? 0) > 100 ||
        (run.WorldName?.Length ?? 0) > 300)
    {
        return Error(400, "run_invalid", "Métadonnées de run invalides.");
    }
    var acceptedStatuses = new[]
    {
        "Finished", "Stopped", "GameClosed", "Abandoned", "Crashed", "Interrupted"
    };
    if (!acceptedStatuses.Contains(run.Status, StringComparer.OrdinalIgnoreCase) ||
        run.FinalTimeMilliseconds <= 0 ||
        run.FinalTimeMilliseconds > 24L * 60 * 60 * 1000)
    {
        return Error(400, "run_not_finished",
            "Cette tentative n'a pas de temps du timer en jeu cohérent à soumettre.");
    }
    if (file.SizeBytes <= 0 || file.SizeBytes > options.MaxFileBytes)
        return Error(413, "file_too_large", "Enregistrement absent ou trop volumineux.");
    if (string.IsNullOrWhiteSpace(file.Name) ||
        !file.Name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
        (!string.IsNullOrWhiteSpace(file.ContentType) &&
         !string.Equals(file.ContentType, "video/mp4", StringComparison.OrdinalIgnoreCase) &&
         !string.Equals(file.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase)))
    {
        return Error(400, "file_not_mp4", "Seuls les enregistrements MP4 sont acceptés.");
    }
    if (string.IsNullOrWhiteSpace(file.Sha256) ||
        file.Sha256.Length != 64 ||
        file.Sha256.Any(c => !Uri.IsHexDigit(c)))
    {
        return Error(400, "hash_invalid", "Empreinte SHA-256 invalide.");
    }
    if (run.Splits is { Count: > 100 })
        return Error(400, "splits_invalid", "Trop de splits dans la run.");
    return null;
}

static IResult Error(int statusCode, string code, string message) =>
    Results.Json(new { error = new { code, message } }, statusCode: statusCode);
