using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpeedrunLauncher.Core;

public enum SubmissionStatus
{
    NotSubmitted,
    Queued,
    Uploading,
    Submitted,
    Failed
}

public enum DiscordNotificationStatus
{
    NotSent,
    Pending,
    Sent,
    Failed
}

public sealed class SubmissionPartReceipt
{
    public int PartNumber { get; set; }
    public string ETag { get; set; } = "";
    public long SizeBytes { get; set; }
}

/// <summary>
/// Travail d'envoi persisté dans submission-queue.json. Les parties déjà
/// envoyées sont conservées : après un crash ou une fermeture du launcher,
/// l'envoi reprend au lieu de recommencer la vidéo depuis zéro.
/// </summary>
public sealed class SubmissionJob
{
    public string RunId { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string? Sha256 { get; set; }
    public long SizeBytes { get; set; }
    public string Status { get; set; } = "queued"; // queued | uploading | submitted | failed
    public string? SubmissionId { get; set; }
    public string? UploadId { get; set; }
    public long? PartSizeBytes { get; set; }
    public List<SubmissionPartReceipt> CompletedParts { get; set; } = new();
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? NextRetryAt { get; set; }
    public string? ViewUrl { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public string DiscordStatus { get; set; } = "not-sent"; // not-sent | pending | sent | failed
    public string? DiscordMessageId { get; set; }
    public DateTimeOffset? DiscordSentAt { get; set; }
    public string? DiscordError { get; set; }

    [JsonIgnore]
    public bool IsSubmitted =>
        Status.Equals("submitted", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(ViewUrl);

    [JsonIgnore]
    public bool DiscordDelivered =>
        DiscordStatus.Equals("sent", StringComparison.OrdinalIgnoreCase);
}

public sealed class SubmissionQueue
{
    private readonly string _file;
    private readonly object _lock = new();
    private List<SubmissionJob> _jobs;

    public SubmissionQueue(string file)
    {
        _file = file;
        _jobs = JsonStore.Load<List<SubmissionJob>>(file) ?? new List<SubmissionJob>();
        var changed = false;
        foreach (var job in _jobs)
        {
            job.CompletedParts ??= new List<SubmissionPartReceipt>();
            // Un envoi interrompu par la fermeture du launcher repart en file.
            if (job.Status.Equals("uploading", StringComparison.OrdinalIgnoreCase))
            {
                job.Status = "queued";
                job.NextRetryAt = null;
                changed = true;
            }
        }
        if (changed) SaveLocked();
    }

    public IReadOnlyList<SubmissionJob> Jobs
    {
        get { lock (_lock) return _jobs.ToList(); }
    }

    public SubmissionJob? Find(string runId)
    {
        lock (_lock) return _jobs.FirstOrDefault(j => j.RunId == runId);
    }

    public SubmissionJob Enqueue(RunRecord record, bool forceRetry = false)
    {
        ArgumentNullException.ThrowIfNull(record);
        var filePath = record.ConvertedRecording;
        if (!OriginalRecordingCleanup.IsVerifiedConvertedFile(filePath))
            throw new InvalidOperationException(
                "La vidéo compressée est absente ou vide : conversion pas terminée ou échouée.");
        var size = new FileInfo(filePath!).Length;

        lock (_lock)
        {
            var existing = _jobs.FirstOrDefault(j => j.RunId == record.Id);
            if (existing is not null)
            {
                if (!string.Equals(existing.FilePath, filePath, StringComparison.OrdinalIgnoreCase) ||
                    existing.SizeBytes != size)
                {
                    // La vidéo a changé : ancienne soumission inutilisable.
                    existing.FilePath = filePath!;
                    existing.SizeBytes = size;
                    existing.Sha256 = null;
                    existing.SubmissionId = null;
                    existing.UploadId = null;
                    existing.PartSizeBytes = null;
                    existing.CompletedParts.Clear();
                    existing.ViewUrl = null;
                    existing.SubmittedAt = null;
                    existing.DiscordStatus = "not-sent";
                    existing.DiscordMessageId = null;
                    existing.DiscordSentAt = null;
                    existing.DiscordError = null;
                    existing.Status = "queued";
                }
                else if (!existing.IsSubmitted &&
                         (forceRetry ||
                          existing.Status.Equals("failed", StringComparison.OrdinalIgnoreCase)))
                {
                    existing.Status = "queued";
                    existing.NextRetryAt = null;
                }
                else if (existing.IsSubmitted && !existing.DiscordDelivered && forceRetry)
                {
                    // Réessayer uniquement la notification Discord, sans réupload.
                    existing.Status = "submitted";
                    existing.NextRetryAt = null;
                }
                existing.UpdatedAt = DateTimeOffset.Now;
                SaveLocked();
                return existing;
            }

            var job = new SubmissionJob
            {
                RunId = record.Id,
                FilePath = filePath!,
                SizeBytes = size,
                Status = "queued"
            };
            _jobs.Add(job);
            SaveLocked();
            return job;
        }
    }

    public SubmissionJob? NextPending(DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.Now;
        lock (_lock)
        {
            return _jobs
                .Where(j =>
                    (j.Status.Equals("queued", StringComparison.OrdinalIgnoreCase) ||
                     (j.Status.Equals("failed", StringComparison.OrdinalIgnoreCase) &&
                      (j.NextRetryAt is null || j.NextRetryAt <= current)) ||
                     (j.IsSubmitted && !j.DiscordDelivered &&
                      (j.NextRetryAt is null || j.NextRetryAt <= current))) &&
                    (j.NextRetryAt is null || j.NextRetryAt <= current))
                .OrderBy(j => j.CreatedAt)
                .FirstOrDefault();
        }
    }

    public DateTimeOffset? NextRetryAt()
    {
        lock (_lock)
        {
            return _jobs
                .Where(j => j.NextRetryAt is not null &&
                            (!j.IsSubmitted || !j.DiscordDelivered))
                .Select(j => j.NextRetryAt)
                .OrderBy(v => v)
                .FirstOrDefault();
        }
    }

    public void Update(SubmissionJob job)
    {
        lock (_lock)
        {
            job.UpdatedAt = DateTimeOffset.Now;
            var index = _jobs.FindIndex(j => j.RunId == job.RunId);
            if (index >= 0) _jobs[index] = job;
            else _jobs.Add(job);
            SaveLocked();
        }
    }

    private void SaveLocked() => JsonStore.Save(_file, _jobs);
}

public sealed class SubmissionProgress
{
    public SubmissionProgress(string runId, long bytesUploaded, long totalBytes, string stage)
    {
        RunId = runId;
        BytesUploaded = bytesUploaded;
        TotalBytes = totalBytes;
        Stage = stage;
    }

    public string RunId { get; }
    public long BytesUploaded { get; }
    public long TotalBytes { get; }
    public string Stage { get; }
    public double Percent => TotalBytes <= 0
        ? 0
        : Math.Clamp(BytesUploaded * 100.0 / TotalBytes, 0, 100);
}


/// <summary>
/// Inscription automatique du participant : le launcher ne demande que le
/// pseudo, le serveur crée le compte et renvoie un code que le launcher
/// stocke protégé par Windows. Aucune configuration manuelle.
/// </summary>
public static class ParticipantRegistration
{
    public static async Task<string> RegisterAsync(
        HttpClient httpClient, string apiBaseUrl, string displayName,
        CancellationToken cancellationToken = default)
    {
        if (!Validation.IsValidSubmissionApiUrl(apiBaseUrl))
            throw new SubmissionException("API d'envoi invalide.");
        var name = (displayName ?? "").Trim();
        if (name.Length is < 2 or > 32)
            throw new SubmissionException("Choisis un pseudo de 2 à 32 caractères avant d'envoyer.");
        using var content = new StringContent(
            JsonSerializer.Serialize(new { displayName = name }),
            Encoding.UTF8, "application/json");
        using var response = await httpClient.PostAsync(
            apiBaseUrl.TrimEnd('/') + "/v1/register", content, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new SubmissionException(
                $"Inscription automatique refusée ({(int)response.StatusCode}).", response.StatusCode);
        using var document = JsonDocument.Parse(text);
        var code = document.RootElement.TryGetProperty("code", out var value)
            ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(code))
            throw new SubmissionException("Inscription automatique incomplète : code absent.");
        return code.Trim();
    }
}

public sealed class SubmissionException : Exception
{
    public SubmissionException(string message, HttpStatusCode? statusCode = null,
        bool isTransient = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        IsTransient = isTransient;
    }

    public HttpStatusCode? StatusCode { get; }
    public bool IsTransient { get; }
}

public sealed class SubmissionClientOptions
{
    public long PreferredPartSizeBytes { get; set; } = 16 * 1024 * 1024;
    public int MaxAttemptsPerRequest { get; set; } = 5;
    public Func<TimeSpan, CancellationToken, Task> DelayAsync { get; set; } =
        (delay, token) => Task.Delay(delay, token);
}

public sealed class SubmissionUploadResult
{
    public required string SubmissionId { get; init; }
    public required string ViewUrl { get; init; }
    public DateTimeOffset SubmittedAt { get; init; }
    public required string Sha256 { get; init; }
    public long SizeBytes { get; init; }
    public bool DiscordHandledByServer { get; init; }
    public string? DiscordStatus { get; init; }
    public string? DiscordMessageId { get; init; }
}

/// <summary>
/// Client d'envoi manuel d'un enregistrement compressé.
///
/// Protocole attendu côté serveur (voir SUBMISSION_API.md) :
/// POST /v1/submissions (idempotent) renvoie un uploadId, une taille de
/// partie et des URLs temporaires d'upload ; le launcher envoie chaque
/// partie en PUT direct vers le stockage, puis POST .../complete. Le code
/// participant n'est envoyé qu'à l'API, jamais aux URLs de stockage.
/// Aucun secret de stockage n'est présent dans le launcher.
/// </summary>
public sealed class RecordingSubmissionClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _httpClient;
    private readonly string _apiBaseUrl;
    private readonly string _participantCode;
    private readonly SubmissionClientOptions _options;

    public RecordingSubmissionClient(
        HttpClient httpClient,
        string apiBaseUrl,
        string participantCode,
        SubmissionClientOptions? options = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        if (!Validation.IsValidSubmissionApiUrl(apiBaseUrl))
            throw new SubmissionException(
                "URL de l'API d'envoi invalide : HTTPS obligatoire (HTTP seulement en local).");
        if (string.IsNullOrWhiteSpace(participantCode))
            throw new SubmissionException("Code participant manquant pour l'envoi de l'enregistrement.");
        _apiBaseUrl = apiBaseUrl.Trim().TrimEnd('/');
        _participantCode = participantCode.Trim();
        _options = options ?? new SubmissionClientOptions();
        _options.MaxAttemptsPerRequest = Math.Clamp(_options.MaxAttemptsPerRequest, 1, 10);
        _options.PreferredPartSizeBytes = Math.Clamp(
            _options.PreferredPartSizeBytes, 64 * 1024, 64 * 1024 * 1024);
    }

    public async Task<SubmissionUploadResult> UploadAsync(
        RunRecord record,
        SubmissionJob job,
        SubmissionQueue queue,
        IProgress<SubmissionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(queue);
        var officialTime = record.InGameTimerMilliseconds is > 0
            ? record.InGameTimerMilliseconds
            : record.FinalTimeMilliseconds;
        if (record.Status is RunStatus.Recording or RunStatus.Converting or
                RunStatus.ConversionFailed || officialTime is null or <= 0)
            throw new SubmissionException(
                "Cette tentative n'a pas encore de temps du timer en jeu à envoyer.");
        if (!OriginalRecordingCleanup.IsVerifiedConvertedFile(job.FilePath))
            throw new SubmissionException(
                "La vidéo compressée est absente ou vide : envoi impossible.");

        var fileInfo = new FileInfo(job.FilePath);
        job.SizeBytes = fileInfo.Length;
        job.Status = "uploading";
        job.LastError = null;
        job.NextRetryAt = null;
        queue.Update(job);
        progress?.Report(new SubmissionProgress(record.Id, UploadedBytes(job), job.SizeBytes,
            "Calcul de l'empreinte de la vidéo"));

        job.Sha256 = await ComputeSha256Async(job.FilePath, cancellationToken);
        queue.Update(job);

        var initiate = await InitiateAsync(record, job, cancellationToken);
        if (IsSubmittedStatus(initiate.Status))
        {
            return CompleteJobFromServer(record, job, queue, initiate.SubmissionId,
                initiate.ViewUrl, initiate.SubmittedAt, progress,
                initiate.DiscordHandledByServer, initiate.DiscordStatus,
                initiate.DiscordMessageId);
        }

        if (string.IsNullOrWhiteSpace(initiate.SubmissionId) ||
            string.IsNullOrWhiteSpace(initiate.UploadId) ||
            initiate.PartSizeBytes is null or <= 0)
        {
            throw new SubmissionException(
                "Réponse de l'API d'envoi incomplète : submissionId, uploadId ou taille de partie manquant.");
        }
        if (job.PartSizeBytes is not null && job.CompletedParts.Count > 0 &&
            job.PartSizeBytes != initiate.PartSizeBytes)
        {
            throw new SubmissionException(
                "L'API a changé la taille des parties pendant un envoi repris : envoi interrompu pour éviter un fichier corrompu.");
        }

        job.SubmissionId = initiate.SubmissionId;
        job.UploadId = initiate.UploadId;
        job.PartSizeBytes = initiate.PartSizeBytes;
        MergeCompletedParts(job, initiate.CompletedParts);
        queue.Update(job);

        var partSize = initiate.PartSizeBytes.Value;
        var partCount = checked((int)Math.Ceiling(job.SizeBytes / (double)partSize));
        if (partCount is <= 0 or > 10000)
            throw new SubmissionException("Nombre de parties d'upload invalide renvoyé par l'API.");

        var partUrls = new Dictionary<int, string>();
        foreach (var part in initiate.Parts ?? new List<InitiatePartDto>())
        {
            if (part.PartNumber >= 1 && part.PartNumber <= partCount &&
                !string.IsNullOrWhiteSpace(part.UploadUrl))
                partUrls[part.PartNumber] = part.UploadUrl;
        }

        progress?.Report(new SubmissionProgress(record.Id, UploadedBytes(job), job.SizeBytes,
            job.CompletedParts.Count > 0 ? "Reprise de l'envoi" : "Envoi de l'enregistrement"));

        for (var partNumber = 1; partNumber <= partCount; partNumber++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (job.CompletedParts.Any(p => p.PartNumber == partNumber))
                continue;
            if (!partUrls.TryGetValue(partNumber, out var uploadUrl))
            {
                throw new SubmissionException(
                    $"L'API n'a pas fourni d'URL temporaire pour la partie {partNumber}/{partCount}.");
            }

            var offset = (partNumber - 1L) * partSize;
            var length = Math.Min(partSize, job.SizeBytes - offset);
            var bytes = await ReadPartAsync(job.FilePath, offset, length, cancellationToken);
            var etag = await UploadPartAsync(uploadUrl, bytes, partNumber, partCount,
                cancellationToken);

            job.CompletedParts.RemoveAll(p => p.PartNumber == partNumber);
            job.CompletedParts.Add(new SubmissionPartReceipt
            {
                PartNumber = partNumber,
                ETag = etag,
                SizeBytes = length
            });
            job.CompletedParts.Sort((a, b) => a.PartNumber.CompareTo(b.PartNumber));
            queue.Update(job);
            progress?.Report(new SubmissionProgress(record.Id, UploadedBytes(job), job.SizeBytes,
                $"Envoi de l'enregistrement · partie {partNumber}/{partCount}"));
        }

        progress?.Report(new SubmissionProgress(record.Id, job.SizeBytes, job.SizeBytes,
            "Finalisation de l'envoi"));
        var complete = await CompleteAsync(job, cancellationToken);
        if (!IsSubmittedStatus(complete.Status))
        {
            throw new SubmissionException(
                "L'API n'a pas confirmé la réception complète de l'enregistrement.");
        }
        return CompleteJobFromServer(record, job, queue,
            string.IsNullOrWhiteSpace(complete.SubmissionId) ? job.SubmissionId : complete.SubmissionId,
            complete.ViewUrl, complete.SubmittedAt, progress,
            complete.DiscordHandledByServer, complete.DiscordStatus,
            complete.DiscordMessageId);
    }

    private SubmissionUploadResult CompleteJobFromServer(
        RunRecord record,
        SubmissionJob job,
        SubmissionQueue queue,
        string? submissionId,
        string? viewUrl,
        DateTimeOffset? submittedAt,
        IProgress<SubmissionProgress>? progress,
        bool discordHandledByServer = false,
        string? discordStatus = null,
        string? discordMessageId = null)
    {
        if (string.IsNullOrWhiteSpace(submissionId))
            throw new SubmissionException("L'API n'a pas renvoyé d'identifiant de soumission.");
        if (!IsValidViewUrl(viewUrl))
            throw new SubmissionException(
                "L'API n'a pas renvoyé de lien de visionnage HTTPS valide pour l'enregistrement.");

        job.SubmissionId = submissionId;
        job.ViewUrl = viewUrl!.Trim();
        job.SubmittedAt = submittedAt ?? DateTimeOffset.Now;
        job.Status = "submitted";
        job.LastError = null;
        job.NextRetryAt = null;
        if (!job.DiscordDelivered)
            job.DiscordStatus = "pending";
        queue.Update(job);
        progress?.Report(new SubmissionProgress(record.Id, job.SizeBytes, job.SizeBytes,
            "Enregistrement reçu par le serveur"));
        return new SubmissionUploadResult
        {
            SubmissionId = submissionId,
            ViewUrl = job.ViewUrl,
            SubmittedAt = job.SubmittedAt.Value,
            Sha256 = job.Sha256 ?? "",
            SizeBytes = job.SizeBytes,
            DiscordHandledByServer = discordHandledByServer,
            DiscordStatus = discordStatus,
            DiscordMessageId = discordMessageId
        };
    }

    private async Task<InitiateResponseDto> InitiateAsync(
        RunRecord record, SubmissionJob job, CancellationToken cancellationToken)
    {
        var payload = new
        {
            client = "ChronoISEN/2.4.1",
            preferredPartSizeBytes = _options.PreferredPartSizeBytes,
            run = new
            {
                id = record.Id,
                username = record.Username,
                categoryId = record.CategoryId,
                categoryName = record.CategoryName,
                seed = record.Seed,
                minecraftVersion = record.MinecraftVersion,
                worldName = record.WorldName,
                startedAt = record.StartedAt,
                endedAt = record.EndedAt,
                finalTimeMilliseconds = record.InGameTimerMilliseconds is > 0 ? record.InGameTimerMilliseconds : record.FinalTimeMilliseconds,
                status = record.Status.ToString(),
                splits = Array.Empty<object>()
            },
            file = new
            {
                name = Path.GetFileName(job.FilePath),
                sizeBytes = job.SizeBytes,
                sha256 = job.Sha256,
                contentType = "video/mp4"
            }
        };

        using var response = await SendWithRetryAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, _apiBaseUrl + "/v1/submissions");
            AddApiHeaders(request, job);
            request.Content = JsonContent(payload);
            return request;
        }, "création de la soumission", TimeSpan.FromSeconds(60), cancellationToken);
        return await ReadJsonAsync<InitiateResponseDto>(response, "création de la soumission",
            cancellationToken);
    }

    private async Task<CompleteResponseDto> CompleteAsync(
        SubmissionJob job, CancellationToken cancellationToken)
    {
        var payload = new
        {
            uploadId = job.UploadId,
            sha256 = job.Sha256,
            sizeBytes = job.SizeBytes,
            parts = job.CompletedParts
                .OrderBy(p => p.PartNumber)
                .Select(p => new { partNumber = p.PartNumber, etag = p.ETag })
                .ToArray()
        };
        var url = _apiBaseUrl + "/v1/submissions/" +
                  Uri.EscapeDataString(job.SubmissionId!) + "/complete";
        using var response = await SendWithRetryAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url);
            AddApiHeaders(request, job);
            request.Content = JsonContent(payload);
            return request;
        }, "finalisation de la soumission", TimeSpan.FromSeconds(60), cancellationToken);
        return await ReadJsonAsync<CompleteResponseDto>(response,
            "finalisation de la soumission", cancellationToken);
    }

    private async Task<string> UploadPartAsync(
        string uploadUrl, byte[] bytes, int partNumber, int partCount,
        CancellationToken cancellationToken)
    {
        if (!IsValidUploadUrl(uploadUrl))
            throw new SubmissionException(
                $"URL temporaire d'upload invalide pour la partie {partNumber}/{partCount}.");

        using var response = await SendWithRetryAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Put, uploadUrl);
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            request.Content.Headers.ContentLength = bytes.LongLength;
            return request;
        }, $"envoi de la partie {partNumber}/{partCount}", TimeSpan.FromMinutes(10),
            cancellationToken);

        var etag = response.Headers.ETag?.Tag;
        if (string.IsNullOrWhiteSpace(etag) &&
            response.Headers.TryGetValues("ETag", out var values))
            etag = values.FirstOrDefault();
        etag = etag?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(etag))
        {
            throw new SubmissionException(
                $"Le stockage n'a pas renvoyé d'ETag pour la partie {partNumber}/{partCount}.");
        }
        return etag;
    }

    private void AddApiHeaders(HttpRequestMessage request, SubmissionJob job)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _participantCode);
        request.Headers.TryAddWithoutValidation("X-Chrono-Client", "ChronoISEN/2.4.1");
        if (!string.IsNullOrWhiteSpace(job.Sha256))
        {
            request.Headers.TryAddWithoutValidation(
                "Idempotency-Key", job.RunId + ":" + job.Sha256);
        }
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        string operation,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 1; attempt <= _options.MaxAttemptsPerRequest; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            try
            {
                using var request = requestFactory();
                var response = await _httpClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token);
                if (response.IsSuccessStatusCode)
                    return response;

                var body = await SafeReadBodyAsync(response, cancellationToken);
                var transient = IsTransientStatus(response.StatusCode);
                var message = ExtractErrorMessage(body) ??
                              $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
                var retryAfter = GetRetryAfter(response);
                var statusCode = response.StatusCode;
                response.Dispose();
                var error = new SubmissionException(
                    $"Échec de {operation} : {message}", statusCode, transient);
                if (!transient || attempt == _options.MaxAttemptsPerRequest)
                    throw error;
                lastError = error;
                await DelayBeforeRetryAsync(attempt, retryAfter, cancellationToken);
            }
            catch (SubmissionException)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastError = new SubmissionException(
                    $"Délai dépassé pendant {operation}.", null, true, ex);
                if (attempt == _options.MaxAttemptsPerRequest)
                    throw lastError;
                await DelayBeforeRetryAsync(attempt, null, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                lastError = new SubmissionException(
                    $"Erreur réseau pendant {operation} : {ex.Message}", ex.StatusCode, true, ex);
                if (attempt == _options.MaxAttemptsPerRequest)
                    throw lastError;
                await DelayBeforeRetryAsync(attempt, null, cancellationToken);
            }
        }
        throw lastError ?? new SubmissionException($"Échec de {operation}.");
    }

    private async Task DelayBeforeRetryAsync(
        int attempt, TimeSpan? retryAfter, CancellationToken cancellationToken)
    {
        var delay = retryAfter ?? TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt - 1)));
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        if (delay > TimeSpan.FromMinutes(2)) delay = TimeSpan.FromMinutes(2);
        await _options.DelayAsync(delay, cancellationToken);
    }

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is not null) return retryAfter.Delta;
        if (retryAfter?.Date is not null)
            return retryAfter.Date.Value - DateTimeOffset.Now;
        return null;
    }

    private static bool IsTransientStatus(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or
            HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout ||
        (int)status == 425;

    private static async Task<string> SafeReadBodyAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch
        {
            return "";
        }
    }

    private static string? ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                    return error.GetString();
                if (error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("message", out var nested))
                    return nested.GetString();
            }
            if (root.TryGetProperty("message", out var message))
                return message.GetString();
        }
        catch
        {
            // Corps non JSON : on garde un extrait court.
        }
        var trimmed = body.Trim();
        return trimmed.Length <= 240 ? trimmed : trimmed[..240] + "…";
    }

    private static async Task<T> ReadJsonAsync<T>(
        HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions)
                   ?? throw new SubmissionException(
                       $"Réponse vide de l'API pendant {operation}.");
        }
        catch (JsonException ex)
        {
            throw new SubmissionException(
                $"Réponse illisible de l'API pendant {operation}.", response.StatusCode, false, ex);
        }
    }

    private static StringContent JsonContent(object payload) =>
        new(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");

    private static async Task<string> ComputeSha256Async(
        string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1024 * 1024, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task<byte[]> ReadPartAsync(
        string path, long offset, long length, CancellationToken cancellationToken)
    {
        var bytes = new byte[length];
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1024 * 1024, useAsync: true);
        stream.Seek(offset, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        return bytes;
    }

    private static long UploadedBytes(SubmissionJob job) =>
        Math.Min(job.SizeBytes, job.CompletedParts.Sum(p => p.SizeBytes));

    private static void MergeCompletedParts(
        SubmissionJob job, List<SubmissionPartReceipt>? serverParts)
    {
        if (serverParts is null) return;
        foreach (var part in serverParts)
        {
            if (part.PartNumber <= 0 || string.IsNullOrWhiteSpace(part.ETag)) continue;
            job.CompletedParts.RemoveAll(p => p.PartNumber == part.PartNumber);
            job.CompletedParts.Add(new SubmissionPartReceipt
            {
                PartNumber = part.PartNumber,
                ETag = part.ETag.Trim().Trim('"'),
                SizeBytes = part.SizeBytes
            });
        }
        job.CompletedParts.Sort((a, b) => a.PartNumber.CompareTo(b.PartNumber));
    }

    private static bool IsSubmittedStatus(string? status) =>
        status is not null &&
        (status.Equals("submitted", StringComparison.OrdinalIgnoreCase) ||
         status.Equals("complete", StringComparison.OrdinalIgnoreCase) ||
         status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
         status.Equals("received", StringComparison.OrdinalIgnoreCase));

    private static bool IsValidViewUrl(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttps ||
               (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
    }

    private static bool IsValidUploadUrl(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttps ||
               (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
    }

    private sealed class InitiateResponseDto
    {
        public string? SubmissionId { get; set; }
        public string? UploadId { get; set; }
        public string? Status { get; set; }
        public long? PartSizeBytes { get; set; }
        public List<InitiatePartDto>? Parts { get; set; }
        public List<SubmissionPartReceipt>? CompletedParts { get; set; }
        public string? ViewUrl { get; set; }
        public DateTimeOffset? SubmittedAt { get; set; }
        public bool DiscordHandledByServer { get; set; }
        public string? DiscordStatus { get; set; }
        public string? DiscordMessageId { get; set; }
    }

    private sealed class InitiatePartDto
    {
        public int PartNumber { get; set; }
        public string? UploadUrl { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
    }

    private sealed class CompleteResponseDto
    {
        public string? SubmissionId { get; set; }
        public string? Status { get; set; }
        public string? ViewUrl { get; set; }
        public DateTimeOffset? SubmittedAt { get; set; }
        public bool DiscordHandledByServer { get; set; }
        public string? DiscordStatus { get; set; }
        public string? DiscordMessageId { get; set; }
    }
}

/// <summary>
/// Notification Discord par webhook existant, envoyée uniquement après
/// réception complète de la vidéo. Ce n'est pas le bot Discord : le bot
/// pourra reprendre ce rôle plus tard côté serveur.
/// </summary>
public static class DiscordSubmissionNotifier
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static object BuildPayload(RunRecord record, SubmissionUploadResult result)
    {
        var username = string.IsNullOrWhiteSpace(record.Username) ? "Participant" : record.Username.Trim();
        var officialTime = record.InGameTimerMilliseconds is > 0
            ? TimeSpan.FromMilliseconds(record.InGameTimerMilliseconds.Value)
            : record.FinalTime;
        var time = officialTime is null
            ? "—"
            : RunSession.FormatTime(officialTime.Value);
        var category = string.IsNullOrWhiteSpace(record.CategoryName)
            ? record.CategoryId
            : record.CategoryName;
        return new
        {
            content =
                $"Nouvelle tentative à valider — **{EscapeMarkdown(username)}** · **{time}**\n{result.ViewUrl}",
            allowed_mentions = new { parse = Array.Empty<string>() },
            embeds = new[]
            {
                new
                {
                    title = "Tentative Chrono ISEN",
                    color = 0xF2F2F2,
                    fields = new[]
                    {
                        new { name = "Personne", value = EscapeMarkdown(username), inline = true },
                        new { name = "Temps", value = time, inline = true },
                        new { name = "Catégorie", value = EscapeMarkdown(category), inline = true },
                        new { name = "Seed", value = string.IsNullOrWhiteSpace(record.Seed) ? "—" : record.Seed, inline = true },
                        new { name = "Statut", value = "En attente de validation", inline = true },
                        new { name = "Enregistrement", value = $"[Ouvrir la vidéo]({result.ViewUrl})", inline = false },
                        new { name = "ID de soumission", value = result.SubmissionId, inline = false }
                    },
                    footer = new { text = "Chrono ISEN · envoi manuel depuis le launcher" },
                    timestamp = result.SubmittedAt.ToString("O")
                }
            }
        };
    }

    public static string SerializePayload(RunRecord record, SubmissionUploadResult result) =>
        JsonSerializer.Serialize(BuildPayload(record, result), JsonOptions);

    public static async Task<string?> SendAsync(
        HttpClient httpClient,
        string webhookUrl,
        RunRecord record,
        SubmissionUploadResult result,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        CancellationToken cancellationToken = default)
    {
        if (!Validation.IsDiscordWebhook(webhookUrl))
            throw new SubmissionException("Webhook Discord invalide ou non configuré.");
        delayAsync ??= (delay, token) => Task.Delay(delay, token);
        var url = webhookUrl.Trim() + (webhookUrl.Contains('?') ? "&wait=true" : "?wait=true");
        var payload = SerializePayload(record, result);

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var response = await httpClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    if (string.IsNullOrWhiteSpace(body)) return null;
                    try
                    {
                        using var document = JsonDocument.Parse(body);
                        return document.RootElement.TryGetProperty("id", out var id)
                            ? id.GetString()
                            : null;
                    }
                    catch
                    {
                        return null;
                    }
                }

                var transient = response.StatusCode is HttpStatusCode.TooManyRequests or
                    HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or
                    HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
                if (!transient || attempt == 5)
                {
                    throw new SubmissionException(
                        $"Discord a refusé la notification (HTTP {(int)response.StatusCode}).",
                        response.StatusCode, transient);
                }
                var delay = response.Headers.RetryAfter?.Delta ??
                            TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
                if (delay > TimeSpan.FromMinutes(2)) delay = TimeSpan.FromMinutes(2);
                await delayAsync(delay, cancellationToken);
            }
            catch (SubmissionException)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt == 5)
                    throw new SubmissionException(
                        "Délai dépassé pendant l'envoi de la notification Discord.", null, true, ex);
                await delayAsync(TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)), cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                if (attempt == 5)
                    throw new SubmissionException(
                        "Erreur réseau pendant l'envoi de la notification Discord : " + ex.Message,
                        ex.StatusCode, true, ex);
                await delayAsync(TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)), cancellationToken);
            }
        }
        throw new SubmissionException("Échec de la notification Discord.");
    }

    private static string EscapeMarkdown(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if ("\\`*_{}[]()#+-.!|~>".Contains(c))
                builder.Append('\\');
            builder.Append(c);
        }
        return builder.ToString();
    }
}

public sealed class SubmissionOutcome
{
    public required SubmissionJob Job { get; init; }
    public required SubmissionUploadResult Upload { get; init; }
    public string? DiscordMessageId { get; init; }
    public string? DiscordError { get; init; }
    public bool FullyDelivered => DiscordError is null && Job.DiscordDelivered;
}

/// <summary>
/// Orchestration complète côté launcher : upload reprenable, puis message
/// Discord avec lien, personne et temps. Si Discord échoue après l'upload,
/// seul le message est réessayé, jamais la vidéo entière.
/// </summary>
public sealed class RecordingSubmissionService
{
    private readonly HttpClient _httpClient;
    private readonly SubmissionQueue _queue;
    private readonly SubmissionClientOptions _options;

    public RecordingSubmissionService(
        HttpClient httpClient,
        SubmissionQueue queue,
        SubmissionClientOptions? options = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _options = options ?? new SubmissionClientOptions();
    }

    public async Task<SubmissionOutcome> ProcessAsync(
        RunRecord record,
        SubmissionJob job,
        string apiBaseUrl,
        string participantCode,
        string? discordWebhook,
        IProgress<SubmissionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(job);
        job.Attempts++;
        job.NextRetryAt = null;
        _queue.Update(job);
        record.SubmissionStatus = job.IsSubmitted
            ? SubmissionStatus.Submitted
            : SubmissionStatus.Uploading;
        record.SubmissionError = null;

        SubmissionUploadResult upload;
        try
        {
            if (job.IsSubmitted)
            {
                upload = new SubmissionUploadResult
                {
                    SubmissionId = job.SubmissionId ?? "",
                    ViewUrl = job.ViewUrl!,
                    SubmittedAt = job.SubmittedAt ?? DateTimeOffset.Now,
                    Sha256 = job.Sha256 ?? "",
                    SizeBytes = job.SizeBytes
                };
            }
            else
            {
                var client = new RecordingSubmissionClient(
                    _httpClient, apiBaseUrl, participantCode, _options);
                upload = await client.UploadAsync(record, job, _queue, progress, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            job.Status = "queued";
            job.LastError = "Envoi interrompu : reprise automatique au prochain lancement.";
            job.NextRetryAt = null;
            _queue.Update(job);
            record.SubmissionStatus = SubmissionStatus.Queued;
            record.SubmissionError = job.LastError;
            throw;
        }
        catch (Exception ex)
        {
            job.Status = "failed";
            job.LastError = ex.Message;
            job.NextRetryAt = DateTimeOffset.Now.AddMinutes(2);
            _queue.Update(job);
            record.SubmissionStatus = SubmissionStatus.Failed;
            record.SubmissionError = ex.Message;
            throw;
        }

        record.SubmissionStatus = SubmissionStatus.Submitted;
        record.SubmissionId = upload.SubmissionId;
        record.SubmissionUrl = upload.ViewUrl;
        record.SubmittedAt = upload.SubmittedAt;
        record.SubmissionSha256 = upload.Sha256;
        record.SubmissionSizeBytes = upload.SizeBytes;
        record.SubmissionError = null;

        if (job.DiscordDelivered)
        {
            record.DiscordNotificationStatus = DiscordNotificationStatus.Sent;
            record.DiscordMessageId = job.DiscordMessageId;
            record.DiscordNotificationSentAt = job.DiscordSentAt;
            record.DiscordNotificationError = null;
            return new SubmissionOutcome
            {
                Job = job,
                Upload = upload,
                DiscordMessageId = job.DiscordMessageId
            };
        }

        if (upload.DiscordHandledByServer)
        {
            job.DiscordStatus = "sent";
            job.DiscordMessageId = upload.DiscordMessageId;
            job.DiscordSentAt = DateTimeOffset.Now;
            job.DiscordError = null;
            job.NextRetryAt = null;
            _queue.Update(job);
            record.DiscordNotificationStatus = DiscordNotificationStatus.Sent;
            record.DiscordMessageId = upload.DiscordMessageId;
            record.DiscordNotificationSentAt = job.DiscordSentAt;
            record.DiscordNotificationError = null;
            progress?.Report(new SubmissionProgress(record.Id, job.SizeBytes, job.SizeBytes,
                "Lien transmis au bot Discord"));
            return new SubmissionOutcome
            {
                Job = job,
                Upload = upload,
                DiscordMessageId = upload.DiscordMessageId
            };
        }

        job.DiscordStatus = "pending";
        job.DiscordError = null;
        _queue.Update(job);
        record.DiscordNotificationStatus = DiscordNotificationStatus.Pending;
        progress?.Report(new SubmissionProgress(record.Id, job.SizeBytes, job.SizeBytes,
            "Publication du lien sur Discord"));

        try
        {
            var messageId = await DiscordSubmissionNotifier.SendAsync(
                _httpClient, discordWebhook ?? "", record, upload,
                _options.DelayAsync, cancellationToken);
            job.DiscordStatus = "sent";
            job.DiscordMessageId = messageId;
            job.DiscordSentAt = DateTimeOffset.Now;
            job.DiscordError = null;
            job.NextRetryAt = null;
            _queue.Update(job);

            record.DiscordNotificationStatus = DiscordNotificationStatus.Sent;
            record.DiscordMessageId = messageId;
            record.DiscordNotificationSentAt = job.DiscordSentAt;
            record.DiscordNotificationError = null;
            progress?.Report(new SubmissionProgress(record.Id, job.SizeBytes, job.SizeBytes,
                "Lien publié sur Discord"));
            return new SubmissionOutcome
            {
                Job = job,
                Upload = upload,
                DiscordMessageId = messageId
            };
        }
        catch (OperationCanceledException)
        {
            job.DiscordStatus = "pending";
            job.DiscordError = "Notification Discord interrompue : nouvel essai au prochain lancement.";
            job.NextRetryAt = null;
            _queue.Update(job);
            record.DiscordNotificationStatus = DiscordNotificationStatus.Pending;
            record.DiscordNotificationError = job.DiscordError;
            throw;
        }
        catch (Exception ex)
        {
            job.DiscordStatus = "failed";
            job.DiscordError = ex.Message;
            job.NextRetryAt = DateTimeOffset.Now.AddMinutes(2);
            _queue.Update(job);
            record.DiscordNotificationStatus = DiscordNotificationStatus.Failed;
            record.DiscordNotificationError = ex.Message;
            return new SubmissionOutcome
            {
                Job = job,
                Upload = upload,
                DiscordError = ex.Message
            };
        }
    }
}
