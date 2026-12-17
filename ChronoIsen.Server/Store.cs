using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ChronoIsen.Server;

public sealed class Store
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly string _databaseFile;
    private Database _database;

    public Store(ServerOptions options)
    {
        Options = options;
        DataDirectory = Path.GetFullPath(options.DataDirectory);
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(UploadsDirectory);
        Directory.CreateDirectory(VideosDirectory);
        _databaseFile = Path.Combine(DataDirectory, "database.json");
        _database = LoadDatabase();
        Secret = LoadOrCreateSecret();
    }

    public ServerOptions Options { get; }
    public string DataDirectory { get; }
    public string UploadsDirectory => Path.Combine(DataDirectory, "uploads");
    public string VideosDirectory => Path.Combine(DataDirectory, "videos");
    public byte[] Secret { get; }

    public async Task<T> ReadAsync<T>(Func<Database, T> read)
    {
        await _lock.WaitAsync();
        try
        {
            return read(_database);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<T> UpdateAsync<T>(Func<Database, T> update)
    {
        await _lock.WaitAsync();
        try
        {
            var result = update(_database);
            SaveLocked();
            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task UpdateAsync(Action<Database> update)
    {
        await _lock.WaitAsync();
        try
        {
            update(_database);
            SaveLocked();
        }
        finally
        {
            _lock.Release();
        }
    }

    public string UploadDirectory(string submissionId) =>
        Path.Combine(UploadsDirectory, SafeId(submissionId));

    public string PartPath(string submissionId, int partNumber) =>
        Path.Combine(UploadDirectory(submissionId), $"part-{partNumber:D5}.bin");

    public string VideoPath(string submissionId) =>
        Path.Combine(VideosDirectory, SafeId(submissionId) + ".mp4");

    private static string SafeId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_')))
            throw new InvalidOperationException("Identifiant de soumission invalide.");
        return value;
    }

    private Database LoadDatabase()
    {
        if (!File.Exists(_databaseFile))
            return new Database();
        var json = File.ReadAllText(_databaseFile);
        return JsonSerializer.Deserialize<Database>(json, JsonOptions) ?? new Database();
    }

    private void SaveLocked()
    {
        var temp = _databaseFile + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(_database, JsonOptions));
            File.Move(temp, _databaseFile, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
                // Nettoyage best-effort.
            }
        }
    }

    private byte[] LoadOrCreateSecret()
    {
        var file = Path.Combine(DataDirectory, "server-secret.key");
        if (File.Exists(file))
        {
            var existing = File.ReadAllBytes(file);
            if (existing.Length >= 32)
                return existing;
        }

        var secret = RandomNumberGenerator.GetBytes(48);
        var temp = file + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, secret);
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
                // Nettoyage best-effort.
            }
        }
        return secret;
    }
}

public static class Security
{
    public static string HashParticipantCode(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code.Trim())))
            .ToLowerInvariant();

    public static string NewParticipantCode() =>
        "chrono_" + Base64Url(RandomNumberGenerator.GetBytes(24));

    public static string NewId(string prefix) =>
        prefix + "_" + Base64Url(RandomNumberGenerator.GetBytes(12));

    public static string Sign(Store store, string payload)
    {
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        using var hmac = new HMACSHA256(store.Secret);
        var signature = hmac.ComputeHash(payloadBytes);
        return Base64Url(payloadBytes) + "." + Base64Url(signature);
    }

    public static bool Verify(Store store, string? token, out string payload)
    {
        payload = "";
        if (string.IsNullOrWhiteSpace(token))
            return false;
        var pieces = token.Split('.', 2);
        if (pieces.Length != 2)
            return false;
        try
        {
            var payloadBytes = FromBase64Url(pieces[0]);
            var signature = FromBase64Url(pieces[1]);
            using var hmac = new HMACSHA256(store.Secret);
            var expected = hmac.ComputeHash(payloadBytes);
            if (!CryptographicOperations.FixedTimeEquals(signature, expected))
                return false;
            payload = Encoding.UTF8.GetString(payloadBytes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string UploadToken(Store store, Submission submission, int partNumber)
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(store.Options.UploadLinkMinutes)
            .ToUnixTimeSeconds();
        return Sign(store,
            $"upload|{submission.Id}|{submission.UploadId}|{partNumber}|{expires}");
    }

    public static bool VerifyUploadToken(
        Store store, string? token, string submissionId, string uploadId, int partNumber)
    {
        if (!Verify(store, token, out var payload))
            return false;
        var pieces = payload.Split('|');
        return pieces.Length == 5 &&
               pieces[0] == "upload" &&
               pieces[1] == submissionId &&
               pieces[2] == uploadId &&
               int.TryParse(pieces[3], out var tokenPart) &&
               tokenPart == partNumber &&
               long.TryParse(pieces[4], out var expires) &&
               expires >= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    public static string ViewToken(Store store, Submission submission)
    {
        var expires = DateTimeOffset.UtcNow.AddDays(store.Options.ViewLinkDays)
            .ToUnixTimeSeconds();
        return Sign(store,
            $"view|{submission.Id}|{submission.ViewTokenVersion}|{expires}");
    }

    public static bool VerifyViewToken(Store store, string? token, Submission submission)
    {
        if (!Verify(store, token, out var payload))
            return false;
        var pieces = payload.Split('|');
        return pieces.Length == 4 &&
               pieces[0] == "view" &&
               pieces[1] == submission.Id &&
               int.TryParse(pieces[2], out var version) &&
               version == submission.ViewTokenVersion &&
               long.TryParse(pieces[3], out var expires) &&
               expires >= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
        return Convert.FromBase64String(base64);
    }
}
