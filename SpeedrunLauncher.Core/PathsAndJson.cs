using System.Text.Json;

namespace SpeedrunLauncher.Core;

public sealed class LauncherPaths
{
    public LauncherPaths(string dataDirectory, string? instanceDirectoryOverride = null)
    {
        DataDirectory = Path.GetFullPath(dataDirectory);
        InstanceDirectory = string.IsNullOrWhiteSpace(instanceDirectoryOverride)
            ? Path.Combine(DataDirectory, "instance", ".minecraft")
            : Path.GetFullPath(instanceDirectoryOverride);
    }

    public string DataDirectory { get; }
    public string InstanceDirectory { get; }
    public string ProfileFile => Path.Combine(DataDirectory, "profile.json");
    public string EventFile => Path.Combine(DataDirectory, "event.json");
    public string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public string HistoryFile => Path.Combine(DataDirectory, "history.json");
    public string SubmissionQueueFile => Path.Combine(DataDirectory, "submission-queue.json");
    /// <summary>Code participant protégé par DPAPI côté WPF, jamais en clair.</summary>
    public string ProtectedSubmissionCodeFile => Path.Combine(DataDirectory, "submission-code.dpapi");
    public string SkinFile => Path.Combine(DataDirectory, "skin.png");
    public string PackDirectory => Path.Combine(DataDirectory, "mods");
    public string ManifestFile => Path.Combine(PackDirectory, "manifest.json");
    /// <summary>Pack de mods chiffré (aucun jar en clair livré). Voir EncryptedModPack.</summary>
    public string EncryptedPackFile => Path.Combine(PackDirectory, "mods.pack");
    /// <summary>
    /// Emplacement prévu pour la clé du pack protégée par DPAPI (blob écrit
    /// par le WPF sous Windows, jamais la clé en clair). Le Core ne lit ni
    /// n'écrit ce fichier : il reçoit la clé déprotégée de l'appelant.
    /// </summary>
    public string ProtectedPackKeyFile => Path.Combine(DataDirectory, "pack-key.dpapi");
    public string RunsDirectory => Path.Combine(DataDirectory, "runs");
    public string InstanceModsDirectory => Path.Combine(InstanceDirectory, "mods");
    public string InstanceConfigDirectory => Path.Combine(InstanceDirectory, "config");
    public string InstanceResourcePacksDirectory => Path.Combine(InstanceDirectory, "resourcepacks");

    public void EnsureCreated()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(InstanceDirectory);
        Directory.CreateDirectory(PackDirectory);
        Directory.CreateDirectory(RunsDirectory);
        Directory.CreateDirectory(InstanceModsDirectory);
        Directory.CreateDirectory(InstanceConfigDirectory);
        Directory.CreateDirectory(InstanceResourcePacksDirectory);
    }
}

public static class JsonStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static T? Load<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options);
    }

    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Options));
        File.Move(temp, path, overwrite: true);
    }
}

public static class Validation
{
    public static bool IsValidUsername(string? username) =>
        !string.IsNullOrWhiteSpace(username) &&
        username.Trim().Length is >= 1 and <= 16 &&
        username.Trim().All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public static bool IsValidSeed(string? seed) => long.TryParse(seed?.Trim(), out _);

    public static bool IsDiscordWebhook(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Equals("discord.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("discordapp.com", StringComparison.OrdinalIgnoreCase)) &&
        uri.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.Ordinal);

    /// <summary>
    /// API de soumission : HTTPS obligatoire, sauf HTTP loopback pour le
    /// développement local. Aucun identifiant dans l'URL.
    /// </summary>
    public static bool IsValidSubmissionApiUrl(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
            return false;
        if (uri.Scheme == Uri.UriSchemeHttps) return true;
        return uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;
    }

    public static (int Width, int Height) ReadPngSize(ReadOnlySpan<byte> header)
    {
        if (header.Length < 24) throw new InvalidDataException("Le fichier PNG est invalide.");
        byte[] signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!header[..8].SequenceEqual(signature))
            throw new InvalidDataException("Le fichier sélectionné n'est pas un PNG valide.");
        int width = (header[16] << 24) | (header[17] << 16) | (header[18] << 8) | header[19];
        int height = (header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23];
        return (width, height);
    }

    public static void ValidateSkinPng(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[24];
        stream.ReadExactly(header);
        var (width, height) = ReadPngSize(header);
        if (!((width == 64 && height == 64) || (width == 64 && height == 32)))
            throw new InvalidDataException("Dimensions acceptées : 64×64 ou 64×32 pixels.");
    }

    public static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((value ?? "").Where(c => !invalid.Contains(c)).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "SpeedRunner" : cleaned;
    }
}
