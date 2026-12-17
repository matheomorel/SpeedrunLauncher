namespace ChronoIsen.Server;

public sealed class ServerOptions
{
    public string DataDirectory { get; init; } = "data";
    public string? PublicBaseUrl { get; init; }
    public long MaxFileBytes { get; init; } = 2L * 1024 * 1024 * 1024;
    public long DefaultPartSizeBytes { get; init; } = 16L * 1024 * 1024;
    public int ViewLinkDays { get; init; } = 30;
    public int UploadLinkMinutes { get; init; } = 120;
    public int MaxActiveUploadsPerParticipant { get; init; } = 3;
    public int MaxSubmissionsPerDay { get; init; } = 30;
    public string? DiscordToken { get; init; }
    public string? DiscordTokenFile { get; init; }
    public string? SetupCodeHashFile { get; init; }
    public string? DiscordApplicationId { get; init; }
    public string? DiscordGuildId { get; init; }
    public string? DiscordValidationChannelId { get; init; }
    public string? DiscordLeaderboardChannelId { get; init; }
    public HashSet<string> DiscordValidatorRoleIds { get; init; } = new(StringComparer.Ordinal);

    public bool DiscordConfigured =>
        !string.IsNullOrWhiteSpace(DiscordToken) &&
        !string.IsNullOrWhiteSpace(DiscordGuildId) &&
        !string.IsNullOrWhiteSpace(DiscordValidationChannelId);

    public static ServerOptions FromEnvironment()
    {
        static string? Env(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        static long LongEnv(string name, long fallback) =>
            long.TryParse(Env(name), out var value) && value > 0 ? value : fallback;

        static int IntEnv(string name, int fallback) =>
            int.TryParse(Env(name), out var value) && value > 0 ? value : fallback;

        var roles = (Env("CHRONO_DISCORD_VALIDATOR_ROLE_IDS") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(role => role.All(char.IsDigit))
            .ToHashSet(StringComparer.Ordinal);

        return new ServerOptions
        {
            DataDirectory = Env("CHRONO_DATA_DIR") ?? "data",
            PublicBaseUrl = Env("CHRONO_PUBLIC_BASE_URL")?.TrimEnd('/'),
            MaxFileBytes = LongEnv("CHRONO_MAX_FILE_BYTES", 2L * 1024 * 1024 * 1024),
            DefaultPartSizeBytes = Math.Clamp(
                LongEnv("CHRONO_PART_SIZE_BYTES", 16L * 1024 * 1024),
                64L * 1024, 64L * 1024 * 1024),
            ViewLinkDays = Math.Clamp(IntEnv("CHRONO_VIEW_LINK_DAYS", 30), 1, 365),
            UploadLinkMinutes = Math.Clamp(IntEnv("CHRONO_UPLOAD_LINK_MINUTES", 120), 5, 24 * 60),
            MaxActiveUploadsPerParticipant = Math.Clamp(
                IntEnv("CHRONO_MAX_ACTIVE_UPLOADS", 3), 1, 20),
            MaxSubmissionsPerDay = Math.Clamp(
                IntEnv("CHRONO_MAX_SUBMISSIONS_PER_DAY", 30), 1, 500),
            DiscordToken = Env("CHRONO_DISCORD_TOKEN"),
            DiscordTokenFile = Env("CHRONO_DISCORD_TOKEN_FILE"),
            SetupCodeHashFile = Env("CHRONO_SETUP_CODE_HASH_FILE"),
            DiscordApplicationId = Env("CHRONO_DISCORD_APPLICATION_ID"),
            DiscordGuildId = Env("CHRONO_DISCORD_GUILD_ID"),
            DiscordValidationChannelId = Env("CHRONO_DISCORD_VALIDATION_CHANNEL_ID"),
            DiscordLeaderboardChannelId = Env("CHRONO_DISCORD_LEADERBOARD_CHANNEL_ID"),
            DiscordValidatorRoleIds = roles
        };
    }
}

public sealed class Database
{
    public List<Participant> Participants { get; set; } = new();
    public List<Submission> Submissions { get; set; } = new();
    public string? LeaderboardMessageId { get; set; }
    public string? LeaderboardChannelId { get; set; }
}

public sealed class Participant
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? DiscordUserId { get; set; }
    public string CodeHash { get; set; } = "";
    public bool Revoked { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class Submission
{
    public string Id { get; set; } = "";
    public string ParticipantId { get; set; } = "";
    public string ParticipantName { get; set; } = "";
    public string? ParticipantDiscordUserId { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public string UploadId { get; set; } = "";
    public string Status { get; set; } = "uploading"; // uploading | submitted
    public string ValidationStatus { get; set; } = "pending"; // pending | validated | rejected
    public RunMetadata Run { get; set; } = new();
    public string FileName { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = "";
    public long PartSizeBytes { get; set; }
    public List<PartReceipt> Parts { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? SubmittedAt { get; set; }
    public int ViewTokenVersion { get; set; } = 1;
    public string? DiscordMessageId { get; set; }
    public string DiscordStatus { get; set; } = "pending"; // pending | published | failed | not-configured
    public string? DiscordError { get; set; }
    public DateTimeOffset? DiscordPublishedAt { get; set; }
    public string? ValidatorDiscordUserId { get; set; }
    public string? ValidatorName { get; set; }
    public string? ValidationReason { get; set; }
    public DateTimeOffset? ValidatedAt { get; set; }

    public int PartCount => PartSizeBytes <= 0
        ? 0
        : checked((int)Math.Ceiling(SizeBytes / (double)PartSizeBytes));

    public long ExpectedPartSize(int partNumber)
    {
        var offset = (partNumber - 1L) * PartSizeBytes;
        return Math.Min(PartSizeBytes, SizeBytes - offset);
    }
}

public sealed class PartReceipt
{
    public int PartNumber { get; set; }
    public string ETag { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class RunMetadata
{
    public string Id { get; set; } = "";
    public string Username { get; set; } = "";
    public string CategoryId { get; set; } = "";
    public string CategoryName { get; set; } = "";
    public string Seed { get; set; } = "";
    public string MinecraftVersion { get; set; } = "";
    public string WorldName { get; set; } = "";
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public long FinalTimeMilliseconds { get; set; }
    public string Status { get; set; } = "";
    public List<SplitMetadata> Splits { get; set; } = new();
}

public sealed class SplitMetadata
{
    public string Name { get; set; } = "";
    public long ElapsedMilliseconds { get; set; }
    public DateTimeOffset? At { get; set; }
}

public sealed class InitiateRequest
{
    public string? Client { get; set; }
    public long? PreferredPartSizeBytes { get; set; }
    public RunMetadata? Run { get; set; }
    public FileMetadata? File { get; set; }
}

public sealed class FileMetadata
{
    public string? Name { get; set; }
    public long SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? ContentType { get; set; }
}

public sealed class CompleteRequest
{
    public string? UploadId { get; set; }
    public string? Sha256 { get; set; }
    public long SizeBytes { get; set; }
    public List<CompletePart> Parts { get; set; } = new();
}

public sealed class CompletePart
{
    public int PartNumber { get; set; }
    public string? ETag { get; set; }
}

public sealed class RegisterRequest
{
    public string? DisplayName { get; set; }
}
