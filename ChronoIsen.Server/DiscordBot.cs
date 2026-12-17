using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChronoIsen.Server;

public sealed class DiscordBotService : BackgroundService
{
    private const string ApiBase = "https://discord.com/api/v10";
    private readonly Store _store;
    private readonly ILogger<DiscordBotService> _logger;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private string? _applicationId;

    public DiscordBotService(Store store, ILogger<DiscordBotService> logger)
    {
        _store = store;
        _logger = logger;
    }

    public bool Configured => _store.Options.DiscordConfigured;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Configured)
        {
            _logger.LogWarning(
                "Bot Discord non configuré : définir CHRONO_DISCORD_TOKEN, " +
                "CHRONO_DISCORD_GUILD_ID et CHRONO_DISCORD_VALIDATION_CHANNEL_ID.");
            await MarkUnconfiguredAsync();
            return;
        }

        try
        {
            _applicationId = _store.Options.DiscordApplicationId ?? await ResolveApplicationIdAsync(stoppingToken);
            await RegisterCommandsAsync(stoppingToken);
            await PublishPendingAsync(stoppingToken);
            await RefreshLeaderboardAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Initialisation du bot Discord impossible.");
        }

        var gateway = RunGatewayLoopAsync(stoppingToken);
        var publisher = RunPublisherLoopAsync(stoppingToken);
        await Task.WhenAll(gateway, publisher);
    }

    public async Task PublishPendingAsync(CancellationToken cancellationToken = default)
    {
        if (!Configured)
        {
            await MarkUnconfiguredAsync();
            return;
        }

        var ids = await _store.ReadAsync(db => db.Submissions
            .Where(s => s.Status == "submitted" &&
                        (s.DiscordStatus != "published" || s.DiscordMessageId is null))
            .OrderBy(s => s.SubmittedAt)
            .Select(s => s.Id)
            .ToList());

        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await PublishSubmissionAsync(id, cancellationToken);
        }
    }

    public async Task PublishSubmissionAsync(
        string submissionId, CancellationToken cancellationToken = default)
    {
        if (!Configured)
        {
            await MarkUnconfiguredAsync(submissionId);
            return;
        }

        var submission = await GetSubmissionAsync(submissionId);
        if (submission is null || submission.Status != "submitted")
            return;

        try
        {
            var payload = BuildSubmissionMessage(submission);
            string messageId;
            if (string.IsNullOrWhiteSpace(submission.DiscordMessageId))
            {
                var created = await DiscordRequestAsync(
                    HttpMethod.Post,
                    $"/channels/{_store.Options.DiscordValidationChannelId}/messages",
                    payload,
                    cancellationToken);
                messageId = created?["id"]?.GetValue<string>()
                            ?? throw new InvalidOperationException(
                                "Discord n'a pas renvoyé l'identifiant du message.");
            }
            else
            {
                messageId = submission.DiscordMessageId;
                await DiscordRequestAsync(
                    HttpMethod.Patch,
                    $"/channels/{_store.Options.DiscordValidationChannelId}/messages/{messageId}",
                    payload,
                    cancellationToken);
            }

            await _store.UpdateAsync(db =>
            {
                var current = db.Submissions.FirstOrDefault(s => s.Id == submissionId);
                if (current is null) return;
                current.DiscordMessageId = messageId;
                current.DiscordStatus = "published";
                current.DiscordError = null;
                current.DiscordPublishedAt ??= DateTimeOffset.UtcNow;
                current.UpdatedAt = DateTimeOffset.UtcNow;
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Publication Discord impossible pour {SubmissionId}.", submissionId);
            await _store.UpdateAsync(db =>
            {
                var current = db.Submissions.FirstOrDefault(s => s.Id == submissionId);
                if (current is null) return;
                current.DiscordStatus = "failed";
                current.DiscordError = Truncate(ex.Message, 500);
                current.UpdatedAt = DateTimeOffset.UtcNow;
            });
        }
    }

    public async Task RefreshLeaderboardAsync(CancellationToken cancellationToken = default)
    {
        if (!Configured || string.IsNullOrWhiteSpace(_store.Options.DiscordLeaderboardChannelId))
            return;

        try
        {
            var (text, messageId, storedChannelId) = await _store.ReadAsync(db =>
                (Leaderboard.Render(db.Submissions), db.LeaderboardMessageId, db.LeaderboardChannelId));
            var payload = new JsonObject
            {
                ["content"] = "Classement Chrono ISEN — tentatives validées",
                ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
                ["embeds"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["title"] = "Classement Chrono ISEN",
                        ["description"] = text,
                        ["color"] = 0xF2F2F2,
                        ["footer"] = new JsonObject
                        {
                            ["text"] = "Meilleur temps validé par participant et par catégorie"
                        },
                        ["timestamp"] = DateTimeOffset.UtcNow.ToString("O")
                    }
                }
            };

            var channelId = _store.Options.DiscordLeaderboardChannelId!;
            if (!string.IsNullOrWhiteSpace(messageId) && storedChannelId == channelId)
            {
                try
                {
                    await DiscordRequestAsync(
                        HttpMethod.Patch,
                        $"/channels/{channelId}/messages/{messageId}",
                        payload,
                        cancellationToken);
                    return;
                }
                catch (DiscordApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    // Message supprimé : on en recrée un ci-dessous.
                }
            }

            var created = await DiscordRequestAsync(
                HttpMethod.Post, $"/channels/{channelId}/messages", payload, cancellationToken);
            var newMessageId = created?["id"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(newMessageId))
            {
                await _store.UpdateAsync(db =>
                {
                    db.LeaderboardMessageId = newMessageId;
                    db.LeaderboardChannelId = channelId;
                });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Mise à jour du classement Discord impossible.");
        }
    }

    private async Task RunPublisherLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await PublishPendingAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Boucle de publication Discord en échec.");
            }
        }
    }

    private async Task MarkUnconfiguredAsync(string? submissionId = null)
    {
        await _store.UpdateAsync(db =>
        {
            foreach (var submission in db.Submissions.Where(s =>
                         s.Status == "submitted" &&
                         (submissionId is null || s.Id == submissionId) &&
                         s.DiscordStatus != "published"))
            {
                submission.DiscordStatus = "not-configured";
                submission.DiscordError =
                    "Bot Discord non configuré côté serveur.";
                submission.UpdatedAt = DateTimeOffset.UtcNow;
            }
        });
    }

    private async Task<Submission?> GetSubmissionAsync(string submissionId) =>
        await _store.ReadAsync(db =>
        {
            var submission = db.Submissions.FirstOrDefault(s => s.Id == submissionId);
            return submission is null ? null : Clone(submission);
        });

    private static Submission Clone(Submission submission) =>
        JsonSerializer.Deserialize<Submission>(
            JsonSerializer.Serialize(submission),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private string ViewUrl(Submission submission)
    {
        var baseUrl = _store.Options.PublicBaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException(
                "CHRONO_PUBLIC_BASE_URL doit être défini pour publier le lien vidéo sur Discord.");
        return $"{baseUrl}/watch/{Uri.EscapeDataString(submission.Id)}" +
               $"?token={Uri.EscapeDataString(Security.ViewToken(_store, submission))}";
    }

    private JsonObject BuildSubmissionMessage(Submission submission)
    {
        var viewUrl = ViewUrl(submission);
        var time = ChronoFormat.Time(submission.Run.FinalTimeMilliseconds);
        var status = submission.ValidationStatus switch
        {
            "validated" => "Validée",
            "rejected" => "Refusée",
            _ => "En attente de validation"
        };
        var color = submission.ValidationStatus switch
        {
            "validated" => 0x2ECC71,
            "rejected" => 0xE74C3C,
            _ => 0xF2F2F2
        };
        var fields = new JsonArray
        {
            Field("Personne", ChronoFormat.EscapeMarkdown(submission.ParticipantName), true),
            Field("Temps", time, true),
            Field("Catégorie", ChronoFormat.EscapeMarkdown(
                string.IsNullOrWhiteSpace(submission.Run.CategoryName)
                    ? submission.Run.CategoryId
                    : submission.Run.CategoryName), true),
            Field("Seed", string.IsNullOrWhiteSpace(submission.Run.Seed) ? "—" : submission.Run.Seed, true),
            Field("Statut", status, true),
            Field("Enregistrement", $"[Ouvrir la vidéo]({viewUrl})", false),
            Field("ID de soumission", $"`{submission.Id}`", false)
        };
        if (!string.IsNullOrWhiteSpace(submission.ValidatorName))
            fields.Add(Field("Validateur", ChronoFormat.EscapeMarkdown(submission.ValidatorName), true));
        if (!string.IsNullOrWhiteSpace(submission.ValidationReason))
            fields.Add(Field("Raison", ChronoFormat.EscapeMarkdown(submission.ValidationReason), false));

        var pending = submission.ValidationStatus == "pending";
        return new JsonObject
        {
            ["content"] =
                $"Nouvelle tentative à valider — **{ChronoFormat.EscapeMarkdown(submission.ParticipantName)}** · **{time}**\n{viewUrl}",
            ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
            ["embeds"] = new JsonArray
            {
                new JsonObject
                {
                    ["title"] = "Tentative Chrono ISEN",
                    ["color"] = color,
                    ["fields"] = fields,
                    ["footer"] = new JsonObject
                    {
                        ["text"] = "Chrono ISEN · envoi automatique depuis le launcher"
                    },
                    ["timestamp"] = (submission.SubmittedAt ?? submission.CreatedAt).ToString("O")
                }
            },
            ["components"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = 1,
                    ["components"] = new JsonArray
                    {
                        Button("Valider", $"chrono:validate:{submission.Id}", 3, !pending),
                        Button("Refuser", $"chrono:reject:{submission.Id}", 4, !pending)
                    }
                }
            }
        };
    }

    private static JsonObject Field(string name, string value, bool inline) => new()
    {
        ["name"] = name,
        ["value"] = Truncate(value, 1024),
        ["inline"] = inline
    };

    private static JsonObject Button(string label, string customId, int style, bool disabled) => new()
    {
        ["type"] = 2,
        ["style"] = style,
        ["label"] = label,
        ["custom_id"] = customId,
        ["disabled"] = disabled
    };

    private async Task<string> ResolveApplicationIdAsync(CancellationToken cancellationToken)
    {
        var me = await DiscordRequestAsync(HttpMethod.Get, "/users/@me", null, cancellationToken);
        return me?["id"]?.GetValue<string>()
               ?? throw new InvalidOperationException("Impossible de lire l'identité du bot Discord.");
    }

    private async Task RegisterCommandsAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_applicationId))
            return;
        var commands = new JsonArray
        {
            Command("classement", "Afficher le classement des tentatives validées",
                Option("categorie", "Catégorie à afficher", required: false)),
            Command("en-attente", "Lister les tentatives en attente de validation"),
            Command("tentative", "Afficher une tentative",
                Option("id", "Identifiant de soumission", required: true)),
            Command("valider", "Valider une tentative (validateurs)",
                Option("id", "Identifiant de soumission", required: true)),
            Command("refuser", "Refuser une tentative (validateurs)",
                Option("id", "Identifiant de soumission", required: true),
                Option("raison", "Raison du refus", required: false))
        };
        await DiscordRequestAsync(
            HttpMethod.Put,
            $"/applications/{_applicationId}/guilds/{_store.Options.DiscordGuildId}/commands",
            commands,
            cancellationToken);
    }

    private static JsonObject Command(string name, string description, params JsonObject[] options)
    {
        var command = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["type"] = 1
        };
        if (options.Length > 0)
        {
            var array = new JsonArray();
            foreach (var option in options) array.Add(option);
            command["options"] = array;
        }
        return command;
    }

    private static JsonObject Option(string name, string description, bool required) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["type"] = 3,
        ["required"] = required
    };

    private async Task<JsonNode?> DiscordRequestAsync(
        HttpMethod method,
        string path,
        JsonNode? payload,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            using var request = new HttpRequestMessage(method, ApiBase + path);
            request.Headers.Authorization =
                new AuthenticationHeaderValue("Bot", _store.Options.DiscordToken);
            request.Headers.UserAgent.ParseAdd("ChronoISENBot/1.0");
            if (payload is not null)
            {
                request.Content = new StringContent(
                    payload.ToJsonString(), Encoding.UTF8, "application/json");
            }

            using var response = await _http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode)
                return string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body);

            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 5)
            {
                var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(attempt);
                if (delay > TimeSpan.FromMinutes(1)) delay = TimeSpan.FromMinutes(1);
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            throw new DiscordApiException(
                response.StatusCode,
                $"Discord API {(int)response.StatusCode} sur {method} {path} : {Truncate(body, 300)}");
        }
        throw new InvalidOperationException("Discord API : trop de réessais.");
    }

    private sealed class DiscordApiException : Exception
    {
        public DiscordApiException(HttpStatusCode statusCode, string message) : base(message) =>
            StatusCode = statusCode;
        public HttpStatusCode StatusCode { get; }
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";

    // ---------------- Gateway ----------------

    private async Task RunGatewayLoopAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(2);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunGatewayOnceAsync(stoppingToken);
                delay = TimeSpan.FromSeconds(2);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Gateway Discord déconnectée, reconnexion dans {Delay}.", delay);
                try
                {
                    await Task.Delay(delay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
            }
        }
    }

    private async Task RunGatewayOnceAsync(CancellationToken stoppingToken)
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(
            new Uri("wss://gateway.discord.gg/?v=10&encoding=json"), stoppingToken);

        long? sequence = null;
        using var heartbeatCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task? heartbeat = null;

        try
        {
            while (!stoppingToken.IsCancellationRequested &&
                   socket.State == WebSocketState.Open)
            {
                var message = await ReceiveTextAsync(socket, stoppingToken);
                if (message is null)
                    break;
                var root = JsonNode.Parse(message)?.AsObject();
                if (root is null)
                    continue;
                if (root["s"] is not null)
                    sequence = root["s"]!.GetValue<long>();
                var op = root["op"]?.GetValue<int>() ?? -1;
                var type = root["t"]?.GetValue<string>();
                var data = root["d"];

                switch (op)
                {
                    case 10: // Hello
                        var interval = data?["heartbeat_interval"]?.GetValue<int>() ?? 41250;
                        heartbeat = HeartbeatLoopAsync(
                            socket, interval, () => sequence, heartbeatCancellation.Token);
                        await SendGatewayAsync(socket, new JsonObject
                        {
                            ["op"] = 2,
                            ["d"] = new JsonObject
                            {
                                ["token"] = _store.Options.DiscordToken,
                                ["intents"] = 1, // GUILDS uniquement
                                ["properties"] = new JsonObject
                                {
                                    ["os"] = "linux",
                                    ["browser"] = "chrono-isen",
                                    ["device"] = "chrono-isen"
                                },
                                ["presence"] = new JsonObject
                                {
                                    ["status"] = "online",
                                    ["activities"] = new JsonArray
                                    {
                                        new JsonObject
                                        {
                                            ["name"] = "les tentatives Chrono ISEN",
                                            ["type"] = 3
                                        }
                                    }
                                }
                            }
                        }, stoppingToken);
                        break;
                    case 0 when type == "READY":
                        _logger.LogInformation("Bot Discord connecté.");
                        await PublishPendingAsync(stoppingToken);
                        break;
                    case 0 when type == "INTERACTION_CREATE" && data is not null:
                        await HandleInteractionAsync(data.AsObject(), stoppingToken);
                        break;
                    case 1: // Heartbeat demandé
                        await SendHeartbeatAsync(socket, sequence, stoppingToken);
                        break;
                    case 7: // Reconnect
                    case 9: // Invalid session
                        return;
                }
            }
        }
        finally
        {
            heartbeatCancellation.Cancel();
            if (heartbeat is not null)
            {
                try { await heartbeat; }
                catch { /* fermeture normale */ }
            }
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    await socket.CloseAsync(
                        WebSocketCloseStatus.NormalClosure, "shutdown", CancellationToken.None);
                }
                catch
                {
                    // Socket déjà fermée par Discord.
                }
            }
        }
    }

    private async Task HeartbeatLoopAsync(
        ClientWebSocket socket,
        int intervalMilliseconds,
        Func<long?> sequence,
        CancellationToken cancellationToken)
    {
        // Premier heartbeat après un délai aléatoire, comme demandé par Discord.
        await Task.Delay(
            TimeSpan.FromMilliseconds(Random.Shared.Next(0, Math.Max(1, intervalMilliseconds))),
            cancellationToken);
        while (!cancellationToken.IsCancellationRequested &&
               socket.State == WebSocketState.Open)
        {
            await SendHeartbeatAsync(socket, sequence(), cancellationToken);
            await Task.Delay(intervalMilliseconds, cancellationToken);
        }
    }

    private static Task SendHeartbeatAsync(
        ClientWebSocket socket, long? sequence, CancellationToken cancellationToken) =>
        SendGatewayAsync(socket, new JsonObject
        {
            ["op"] = 1,
            ["d"] = sequence is null ? null : JsonValue.Create(sequence.Value)
        }, cancellationToken);

    private static async Task SendGatewayAsync(
        ClientWebSocket socket, JsonObject payload, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
    }

    private static async Task<string?> ReceiveTextAsync(
        ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var stream = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(stream.ToArray());
        }
    }

    // ---------------- Interactions ----------------

    private async Task HandleInteractionAsync(
        JsonObject interaction, CancellationToken cancellationToken)
    {
        try
        {
            var type = interaction["type"]?.GetValue<int>() ?? 0;
            var data = interaction["data"]?.AsObject();
            if (data is null)
                return;

            if (type == 2)
                await HandleCommandAsync(interaction, data, cancellationToken);
            else if (type == 3)
                await HandleComponentAsync(interaction, data, cancellationToken);
            else if (type == 5)
                await HandleModalAsync(interaction, data, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Interaction Discord en échec.");
            try
            {
                await RespondAsync(interaction, "Une erreur est survenue côté bot Chrono ISEN.",
                    ephemeral: true, cancellationToken);
            }
            catch
            {
                // L'interaction a peut-être déjà reçu une réponse.
            }
        }
    }

    private async Task HandleCommandAsync(
        JsonObject interaction, JsonObject data, CancellationToken cancellationToken)
    {
        var name = data["name"]?.GetValue<string>() ?? "";
        var options = ReadOptions(data);
        switch (name)
        {
            case "classement":
            {
                var category = options.GetValueOrDefault("categorie");
                var text = await _store.ReadAsync(db => Leaderboard.Render(db.Submissions, category));
                await RespondEmbedAsync(interaction, "Classement Chrono ISEN", text,
                    ephemeral: false, cancellationToken);
                break;
            }
            case "en-attente":
            {
                var pending = await _store.ReadAsync(db => db.Submissions
                    .Where(s => s.Status == "submitted" && s.ValidationStatus == "pending")
                    .OrderBy(s => s.SubmittedAt)
                    .Take(20)
                    .Select(s => Clone(s))
                    .ToList());
                var text = pending.Count == 0
                    ? "Aucune tentative en attente."
                    : string.Join("\n", pending.Select(s =>
                        $"• **{ChronoFormat.EscapeMarkdown(s.ParticipantName)}** · " +
                        $"{ChronoFormat.Time(s.Run.FinalTimeMilliseconds)} · `{s.Id}`"));
                await RespondEmbedAsync(interaction, "Tentatives en attente", text,
                    ephemeral: true, cancellationToken);
                break;
            }
            case "tentative":
            {
                var id = options.GetValueOrDefault("id") ?? "";
                var submission = await GetSubmissionAsync(id);
                if (submission is null)
                {
                    await RespondAsync(interaction, "Tentative introuvable.",
                        ephemeral: true, cancellationToken);
                    break;
                }
                await RespondSubmissionAsync(interaction, submission, cancellationToken);
                break;
            }
            case "valider":
            case "refuser":
            {
                if (!IsValidator(interaction))
                {
                    await RespondAsync(interaction,
                        "Seuls les validateurs peuvent valider ou refuser une tentative.",
                        ephemeral: true, cancellationToken);
                    break;
                }
                var id = options.GetValueOrDefault("id") ?? "";
                var validated = name == "valider";
                var reason = options.GetValueOrDefault("raison");
                var submission = await SetValidationAsync(
                    id, validated, reason, interaction, cancellationToken);
                if (submission is null)
                {
                    await RespondAsync(interaction, "Tentative introuvable ou pas encore reçue.",
                        ephemeral: true, cancellationToken);
                    break;
                }
                await RespondAsync(interaction,
                    validated
                        ? $"Tentative `{submission.Id}` validée."
                        : $"Tentative `{submission.Id}` refusée.",
                    ephemeral: true, cancellationToken);
                break;
            }
            default:
                await RespondAsync(interaction, "Commande inconnue.",
                    ephemeral: true, cancellationToken);
                break;
        }
    }

    private async Task HandleComponentAsync(
        JsonObject interaction, JsonObject data, CancellationToken cancellationToken)
    {
        var customId = data["custom_id"]?.GetValue<string>() ?? "";
        var pieces = customId.Split(':', 3);
        if (pieces.Length != 3 || pieces[0] != "chrono")
            return;
        if (!IsValidator(interaction))
        {
            await RespondAsync(interaction,
                "Seuls les validateurs peuvent valider ou refuser une tentative.",
                ephemeral: true, cancellationToken);
            return;
        }

        var action = pieces[1];
        var submissionId = pieces[2];
        if (action == "validate")
        {
            var submission = await SetValidationAsync(
                submissionId, true, null, interaction, cancellationToken);
            if (submission is null)
            {
                await RespondAsync(interaction, "Tentative introuvable ou pas encore reçue.",
                    ephemeral: true, cancellationToken);
                return;
            }
            await UpdateInteractionMessageAsync(interaction, submission, cancellationToken);
        }
        else if (action == "reject")
        {
            await InteractionCallbackAsync(interaction, new JsonObject
            {
                ["type"] = 9,
                ["data"] = new JsonObject
                {
                    ["custom_id"] = $"chrono:reject-modal:{submissionId}",
                    ["title"] = "Refuser la tentative",
                    ["components"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = 1,
                            ["components"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["type"] = 4,
                                    ["custom_id"] = "raison",
                                    ["label"] = "Raison du refus",
                                    ["style"] = 2,
                                    ["required"] = false,
                                    ["max_length"] = 500,
                                    ["placeholder"] = "Ex. enregistrement incomplet, seed incorrecte…"
                                }
                            }
                        }
                    }
                }
            }, cancellationToken);
        }
    }

    private async Task HandleModalAsync(
        JsonObject interaction, JsonObject data, CancellationToken cancellationToken)
    {
        var customId = data["custom_id"]?.GetValue<string>() ?? "";
        var pieces = customId.Split(':', 3);
        if (pieces.Length != 3 || pieces[0] != "chrono" || pieces[1] != "reject-modal")
            return;
        if (!IsValidator(interaction))
        {
            await RespondAsync(interaction,
                "Seuls les validateurs peuvent refuser une tentative.",
                ephemeral: true, cancellationToken);
            return;
        }

        string? reason = null;
        if (data["components"] is JsonArray rows)
        {
            foreach (var row in rows.OfType<JsonObject>())
            {
                if (row["components"] is not JsonArray components) continue;
                foreach (var component in components.OfType<JsonObject>())
                {
                    if (component["custom_id"]?.GetValue<string>() == "raison")
                        reason = component["value"]?.GetValue<string>();
                }
            }
        }

        var submission = await SetValidationAsync(
            pieces[2], false, reason, interaction, cancellationToken);
        if (submission is null)
        {
            await RespondAsync(interaction, "Tentative introuvable ou pas encore reçue.",
                ephemeral: true, cancellationToken);
            return;
        }
        await UpdateInteractionMessageAsync(interaction, submission, cancellationToken);
    }

    private async Task<Submission?> SetValidationAsync(
        string submissionId,
        bool validated,
        string? reason,
        JsonObject interaction,
        CancellationToken cancellationToken)
    {
        var user = InteractionUser(interaction);
        var validatorId = user?["id"]?.GetValue<string>();
        var validatorName = user?["global_name"]?.GetValue<string>()
                            ?? user?["username"]?.GetValue<string>()
                            ?? "Validateur";

        var submission = await _store.UpdateAsync(db =>
        {
            var current = db.Submissions.FirstOrDefault(s => s.Id == submissionId);
            if (current is null || current.Status != "submitted")
                return null;
            current.ValidationStatus = validated ? "validated" : "rejected";
            current.ValidatorDiscordUserId = validatorId;
            current.ValidatorName = validatorName;
            current.ValidationReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
            current.ValidatedAt = DateTimeOffset.UtcNow;
            current.UpdatedAt = DateTimeOffset.UtcNow;
            return Clone(current);
        });

        if (submission is not null)
        {
            await PublishSubmissionAsync(submission.Id, cancellationToken);
            await RefreshLeaderboardAsync(cancellationToken);
        }
        return submission;
    }

    private bool IsValidator(JsonObject interaction)
    {
        var member = interaction["member"]?.AsObject();
        if (member is null)
            return false;
        var permissionsText = member["permissions"]?.GetValue<string>();
        if (permissionsText is not null &&
            ulong.TryParse(permissionsText, out var permissions) &&
            ((permissions & 0x8UL) != 0 || // Administrator
             (permissions & 0x20UL) != 0)) // Manage Guild
            return true;

        if (_store.Options.DiscordValidatorRoleIds.Count == 0)
            return false;
        if (member["roles"] is not JsonArray roles)
            return false;
        return roles.OfType<JsonValue>()
            .Select(role => role.GetValue<string>())
            .Any(role => _store.Options.DiscordValidatorRoleIds.Contains(role));
    }

    private static JsonObject? InteractionUser(JsonObject interaction) =>
        interaction["member"]?["user"]?.AsObject() ??
        interaction["user"]?.AsObject();

    private static Dictionary<string, string> ReadOptions(JsonObject data)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (data["options"] is not JsonArray options)
            return result;
        foreach (var option in options.OfType<JsonObject>())
        {
            var name = option["name"]?.GetValue<string>();
            var value = option["value"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(name) && value is not null)
                result[name] = value;
        }
        return result;
    }

    private async Task RespondSubmissionAsync(
        JsonObject interaction, Submission submission, CancellationToken cancellationToken)
    {
        var message = BuildSubmissionMessage(submission);
        await InteractionCallbackAsync(interaction, new JsonObject
        {
            ["type"] = 4,
            ["data"] = new JsonObject
            {
                ["content"] = message["content"]?.DeepClone(),
                ["embeds"] = message["embeds"]?.DeepClone(),
                ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
                ["flags"] = 64
            }
        }, cancellationToken);
    }

    private Task RespondAsync(
        JsonObject interaction, string content, bool ephemeral,
        CancellationToken cancellationToken) =>
        InteractionCallbackAsync(interaction, new JsonObject
        {
            ["type"] = 4,
            ["data"] = new JsonObject
            {
                ["content"] = content,
                ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
                ["flags"] = ephemeral ? 64 : 0
            }
        }, cancellationToken);

    private Task RespondEmbedAsync(
        JsonObject interaction, string title, string description, bool ephemeral,
        CancellationToken cancellationToken) =>
        InteractionCallbackAsync(interaction, new JsonObject
        {
            ["type"] = 4,
            ["data"] = new JsonObject
            {
                ["embeds"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["title"] = title,
                        ["description"] = Truncate(description, 4096),
                        ["color"] = 0xF2F2F2
                    }
                },
                ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
                ["flags"] = ephemeral ? 64 : 0
            }
        }, cancellationToken);

    private async Task UpdateInteractionMessageAsync(
        JsonObject interaction, Submission submission, CancellationToken cancellationToken)
    {
        var message = BuildSubmissionMessage(submission);
        await InteractionCallbackAsync(interaction, new JsonObject
        {
            ["type"] = 7,
            ["data"] = message
        }, cancellationToken);
    }

    private async Task InteractionCallbackAsync(
        JsonObject interaction, JsonObject payload, CancellationToken cancellationToken)
    {
        var id = interaction["id"]?.GetValue<string>();
        var token = interaction["token"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(token))
            return;
        await DiscordRequestAsync(
            HttpMethod.Post, $"/interactions/{id}/{token}/callback", payload, cancellationToken);
    }
}
