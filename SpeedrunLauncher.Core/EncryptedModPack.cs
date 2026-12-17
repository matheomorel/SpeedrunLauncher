using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SpeedrunLauncher.Core;

/// <summary>Pack chiffré illisible, altéré, ou clé/phrase secrète incorrecte.</summary>
public sealed class EncryptedPackException : IOException
{
    public EncryptedPackException(string message) : base(message) { }
    public EncryptedPackException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// En-tête en clair d'un fichier .pack : uniquement les paramètres de
/// déchiffrement. Ni noms de jars, ni manifeste, ni hash n'y figurent.
/// </summary>
public sealed class EncryptedPackHeader
{
    public int FormatVersion { get; set; } = 1;
    public string Cipher { get; set; } = "AES-256-GCM";
    /// <summary>"none" (clé brute fournie par l'appelant) ou "PBKDF2-SHA256".</summary>
    public string Kdf { get; set; } = "none";
    public int KdfIterations { get; set; }
    public string? KdfSalt { get; set; } // base64, mode phrase secrète uniquement
    public string Nonce { get; set; } = ""; // base64, 12 octets
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Clé du pack chiffré. Aucune clé n'est ni ne doit être committée dans le
/// dépôt : elle est générée par l'organisateur, ou dérivée d'une phrase
/// secrète d'événement communiquée aux participants le jour J, puis côté
/// participant stockée protégée par DPAPI (WPF/Windows) — jamais en clair.
/// </summary>
public static class PackKey
{
    public const int KeyLengthBytes = 32; // AES-256
    public const int DefaultPbkdf2Iterations = 600_000;

    public static byte[] Generate() => RandomNumberGenerator.GetBytes(KeyLengthBytes);

    public static string ToBase64(byte[] key)
    {
        Validate(key);
        return Convert.ToBase64String(key);
    }

    public static byte[] FromBase64(string base64)
    {
        byte[] key;
        try { key = Convert.FromBase64String((base64 ?? "").Trim()); }
        catch (FormatException ex)
        {
            throw new EncryptedPackException("Clé du pack illisible (base64 invalide).", ex);
        }
        Validate(key);
        return key;
    }

    /// <summary>Dérive la clé AES-256 d'une phrase secrète (PBKDF2-SHA256).</summary>
    public static byte[] DeriveFromPassphrase(string passphrase, byte[] salt, int iterations = DefaultPbkdf2Iterations)
    {
        if (string.IsNullOrEmpty(passphrase))
            throw new EncryptedPackException("Phrase secrète du pack vide.");
        ArgumentNullException.ThrowIfNull(salt);
        if (salt.Length < 16)
            throw new ArgumentException("Sel PBKDF2 trop court (16 octets minimum).", nameof(salt));
        if (iterations < 100_000)
            throw new ArgumentOutOfRangeException(nameof(iterations), "Itérations PBKDF2 insuffisantes.");
        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase), salt, iterations,
            HashAlgorithmName.SHA256, KeyLengthBytes);
    }

    internal static void Validate(byte[]? key)
    {
        if (key is null || key.Length != KeyLengthBytes)
            throw new EncryptedPackException(
                $"Clé du pack invalide : {KeyLengthBytes} octets (AES-256) attendus.");
    }
}

/// <summary>
/// Pack de mods chiffré « .pack » : aucun jar en clair n'est livré dans le
/// dossier publié ni déposé dans le dossier de données. Les jars ne sont
/// déchiffrés qu'au lancement, dans le dossier mods de l'instance isolée, et
/// <see cref="CleanupInstanceMods"/> les retire après la session / à la
/// fermeture.
///
/// Format v1 (binaire) :
///   magic "SLPACK01" (8 octets) | version (1 octet) |
///   longueur d'en-tête (int32 little-endian) | en-tête JSON UTF-8
///   (<see cref="EncryptedPackHeader"/>) | tag GCM (16 octets) | chiffré.
/// Le chiffré est AES-256-GCM (nonce aléatoire 12 octets, données associées =
/// magic+version+longueur+en-tête, donc l'en-tête est authentifié) d'une
/// archive ZIP en mémoire contenant manifest.json + les jars. Le déchiffrement
/// et la vérification des hash se font entièrement en mémoire avant toute
/// écriture : une mauvaise clé ou un pack altéré ne laisse aucun jar partiel.
///
/// LIMITE HONNÊTE : ce n'est pas un DRM. Minecraft/Fabric doit lire les jars
/// en clair pendant la partie, et le launcher doit pouvoir déchiffrer sur le
/// PC du participant : un participant déterminé peut donc copier les jars
/// pendant une session ou extraire la clé de la mémoire. Le pack chiffré
/// empêche la copie triviale du dossier publié / du pack déposé, et — en mode
/// phrase secrète communiquée le jour de l'événement — l'ouverture du pack
/// avant l'événement. Il ne remplace ni la vérification stricte du manifeste,
/// ni la validation par les organisateurs.
/// </summary>
public static class EncryptedModPack
{
    public const string PackFileName = "mods.pack";
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("SLPACK01");
    private const byte FormatVersion = 1;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const long MaxPayloadBytes = 512L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    // ---------- Création (organisateur) ----------

    /// <summary>
    /// Emballe les jars sources (lus dans <paramref name="sourceDirectory"/>)
    /// en un .pack chiffré avec la clé brute fournie. Le manifeste (SHA-256,
    /// SHA-1, taille) est calculé depuis les sources et chiffré dans le pack.
    /// Écriture atomique (fichier temporaire puis déplacement).
    /// </summary>
    public static ModManifest Create(
        string packFile, string sourceDirectory, IEnumerable<string> fileNames,
        string minecraftVersion, string fabricLoaderVersion, byte[] key)
    {
        PackKey.Validate(key);
        var manifest = ModPack.CreateManifestFromPackDirectory(
            sourceDirectory, minecraftVersion, fabricLoaderVersion, fileNames);
        var payload = BuildPayload(sourceDirectory, manifest);
        WritePack(packFile, payload, key,
            new EncryptedPackHeader { Kdf = "none", CreatedAt = DateTimeOffset.Now });
        return manifest;
    }

    /// <summary>
    /// Variante phrase secrète : sel aléatoire + PBKDF2-SHA256, paramètres
    /// stockés dans l'en-tête. Recommandée pour la distribution : le pack peut
    /// circuler avant l'événement, la phrase n'est donnée que le jour J.
    /// </summary>
    public static ModManifest CreateWithPassphrase(
        string packFile, string sourceDirectory, IEnumerable<string> fileNames,
        string minecraftVersion, string fabricLoaderVersion, string passphrase,
        int iterations = PackKey.DefaultPbkdf2Iterations)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = PackKey.DeriveFromPassphrase(passphrase, salt, iterations);
        try
        {
            var manifest = ModPack.CreateManifestFromPackDirectory(
                sourceDirectory, minecraftVersion, fabricLoaderVersion, fileNames);
            var payload = BuildPayload(sourceDirectory, manifest);
            WritePack(packFile, payload, key, new EncryptedPackHeader
            {
                Kdf = "PBKDF2-SHA256",
                KdfIterations = iterations,
                KdfSalt = Convert.ToBase64String(salt),
                CreatedAt = DateTimeOffset.Now
            });
            return manifest;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    // ---------- Lecture / vérification ----------

    /// <summary>Lit l'en-tête en clair sans clé (paramètres de déchiffrement uniquement).</summary>
    public static EncryptedPackHeader InspectHeader(string packFile) => ReadPack(packFile).Header;

    /// <summary>
    /// Déchiffre et vérifie intégralement le pack en mémoire (authenticité
    /// GCM, manifeste, hash de chaque jar) sans rien écrire sur disque.
    /// Retourne le manifeste vérifié.
    /// </summary>
    public static ModManifest Verify(string packFile, byte[] key) => DecryptAndVerify(packFile, key).Manifest;

    public static ModManifest VerifyWithPassphrase(string packFile, string passphrase)
    {
        var key = DeriveKeyForPack(packFile, passphrase);
        try { return Verify(packFile, key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    // ---------- Installation dans l'instance / nettoyage ----------

    /// <summary>
    /// Déchiffre le pack (en mémoire, hash vérifiés avant toute écriture),
    /// retire les jars déjà présents dans l'instance (restes d'une session
    /// précédente, jar étranger), écrit les jars officiels dans
    /// <paramref name="instanceModsDirectory"/>, puis vérifie strictement
    /// l'instance contre le manifeste. À appeler juste avant le lancement du
    /// jeu ; appeler <see cref="CleanupInstanceMods"/> après la sortie du jeu.
    /// </summary>
    public static ModManifest InstallToInstance(string packFile, byte[] key, string instanceModsDirectory)
    {
        var (manifest, jars) = DecryptAndVerify(packFile, key);
        Directory.CreateDirectory(instanceModsDirectory);
        RemoveAllJars(instanceModsDirectory, overwrite: true);
        foreach (var entry in manifest.Mods)
            File.WriteAllBytes(Path.Combine(instanceModsDirectory, entry.File), jars[entry.File]);
        ModPack.VerifyInstalledStrict(manifest, instanceModsDirectory);
        return manifest;
    }

    public static ModManifest InstallToInstanceWithPassphrase(
        string packFile, string passphrase, string instanceModsDirectory)
    {
        var key = DeriveKeyForPack(packFile, passphrase);
        try { return InstallToInstance(packFile, key, instanceModsDirectory); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>
    /// Retire les jars en clair de l'instance après la session / à la
    /// fermeture du launcher. Avec un manifeste, seuls les jars officiels sont
    /// retirés ; sans manifeste, tous les jars (récursif) — à utiliser aussi
    /// au démarrage pour nettoyer les restes d'un crash. L'écrasement par des
    /// zéros avant suppression est best-effort (un SSD peut conserver des
    /// copies physiques) : il évite surtout la récupération triviale.
    /// Retourne le nombre de jars supprimés.
    /// </summary>
    public static int CleanupInstanceMods(
        string instanceModsDirectory, ModManifest? manifest = null, bool overwrite = true)
    {
        if (!Directory.Exists(instanceModsDirectory)) return 0;
        if (manifest is null) return RemoveAllJars(instanceModsDirectory, overwrite);

        var removed = 0;
        foreach (var entry in manifest.Mods)
        {
            var path = Path.Combine(instanceModsDirectory, entry.File);
            if (!File.Exists(path)) continue;
            DeleteJar(path, overwrite);
            removed++;
        }
        return removed;
    }

    // ---------- Interne ----------

    private static byte[] DeriveKeyForPack(string packFile, string passphrase)
    {
        var header = InspectHeader(packFile);
        if (!string.Equals(header.Kdf, "PBKDF2-SHA256", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(header.KdfSalt))
            throw new EncryptedPackException(
                "Ce pack n'a pas été créé avec une phrase secrète : la clé brute est requise.");
        byte[] salt;
        try { salt = Convert.FromBase64String(header.KdfSalt); }
        catch (FormatException ex) { throw new EncryptedPackException("En-tête du pack illisible.", ex); }
        return PackKey.DeriveFromPassphrase(passphrase, salt, header.KdfIterations);
    }

    private static byte[] BuildPayload(string sourceDirectory, ModManifest manifest)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
            using (var writer = new StreamWriter(manifestEntry.Open(), Encoding.UTF8))
                writer.Write(JsonSerializer.Serialize(manifest, JsonOptions));

            foreach (var entry in manifest.Mods)
            {
                var zipEntry = zip.CreateEntry(entry.File, CompressionLevel.Optimal);
                using var target = zipEntry.Open();
                using var source = File.OpenRead(Path.Combine(sourceDirectory, entry.File));
                source.CopyTo(target);
            }
        }
        if (stream.Length > MaxPayloadBytes)
            throw new EncryptedPackException("Pack trop volumineux.");
        return stream.ToArray();
    }

    private static void WritePack(string packFile, byte[] payload, byte[] key, EncryptedPackHeader header)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        header.FormatVersion = FormatVersion;
        header.Cipher = "AES-256-GCM";
        header.Nonce = Convert.ToBase64String(nonce);
        var headerBytes = JsonSerializer.SerializeToUtf8Bytes(header, JsonOptions);
        var prefix = BuildPrefix(headerBytes);

        var ciphertext = new byte[payload.Length];
        var tag = new byte[TagLength];
        using (var aes = new AesGcm(key, TagLength))
            aes.Encrypt(nonce, payload, ciphertext, tag, prefix);

        var directory = Path.GetDirectoryName(Path.GetFullPath(packFile))!;
        Directory.CreateDirectory(directory);
        var temp = packFile + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = File.Create(temp))
            {
                output.Write(prefix);
                output.Write(tag);
                output.Write(ciphertext);
            }
            File.Move(temp, packFile, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static byte[] BuildPrefix(byte[] headerBytes)
    {
        using var stream = new MemoryStream();
        stream.Write(Magic);
        stream.WriteByte(FormatVersion);
        Span<byte> length = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(length, headerBytes.Length);
        stream.Write(length);
        stream.Write(headerBytes);
        return stream.ToArray();
    }

    private sealed record RawPack(EncryptedPackHeader Header, byte[] Prefix, byte[] Tag, byte[] Ciphertext);

    private static RawPack ReadPack(string packFile)
    {
        if (!File.Exists(packFile))
            throw new FileNotFoundException(
                "Pack de mods chiffré introuvable (mods.pack). Réinstallez le launcher ou redéposez le pack officiel.",
                packFile);
        var bytes = File.ReadAllBytes(packFile);
        const int fixedLength = 8 + 1 + 4;
        if (bytes.Length < fixedLength + TagLength || !bytes.AsSpan(0, 8).SequenceEqual(Magic))
            throw new EncryptedPackException("Fichier pack invalide : ce n'est pas un pack Chrono ISEN.");
        if (bytes[8] != FormatVersion)
            throw new EncryptedPackException($"Version de pack non supportée : {bytes[8]}.");
        var headerLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(9, 4));
        if (headerLength <= 0 || headerLength > 64 * 1024 ||
            bytes.Length < fixedLength + headerLength + TagLength)
            throw new EncryptedPackException("En-tête du pack illisible.");

        EncryptedPackHeader header;
        try
        {
            header = JsonSerializer.Deserialize<EncryptedPackHeader>(
                         bytes.AsSpan(fixedLength, headerLength), JsonOptions)
                     ?? throw new EncryptedPackException("En-tête du pack illisible.");
        }
        catch (JsonException ex)
        {
            throw new EncryptedPackException("En-tête du pack illisible.", ex);
        }
        if (!string.Equals(header.Cipher, "AES-256-GCM", StringComparison.OrdinalIgnoreCase))
            throw new EncryptedPackException($"Chiffrement de pack non supporté : {header.Cipher}.");

        var prefix = bytes[..(fixedLength + headerLength)];
        var tag = bytes[(fixedLength + headerLength)..(fixedLength + headerLength + TagLength)];
        var ciphertext = bytes[(fixedLength + headerLength + TagLength)..];
        if (ciphertext.Length == 0 || ciphertext.Length > MaxPayloadBytes)
            throw new EncryptedPackException("Contenu du pack invalide.");
        return new RawPack(header, prefix, tag, ciphertext);
    }

    private static (ModManifest Manifest, Dictionary<string, byte[]> Jars) DecryptAndVerify(
        string packFile, byte[] key)
    {
        PackKey.Validate(key);
        var raw = ReadPack(packFile);
        byte[] nonce;
        try { nonce = Convert.FromBase64String(raw.Header.Nonce); }
        catch (FormatException ex) { throw new EncryptedPackException("En-tête du pack illisible.", ex); }
        if (nonce.Length != NonceLength)
            throw new EncryptedPackException("En-tête du pack illisible.");

        var payload = new byte[raw.Ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(nonce, raw.Ciphertext, raw.Tag, payload, raw.Prefix);
        }
        catch (CryptographicException ex)
        {
            throw new EncryptedPackException(
                "Pack illisible : clé ou phrase secrète incorrecte, ou pack altéré. " +
                "Vérifiez la clé/phrase de l'événement ou redéposez le pack officiel.", ex);
        }

        try
        {
            return ReadPayload(payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private static (ModManifest, Dictionary<string, byte[]>) ReadPayload(byte[] payload)
    {
        using var stream = new MemoryStream(payload, writable: false);
        ZipArchive zip;
        try { zip = new ZipArchive(stream, ZipArchiveMode.Read); }
        catch (InvalidDataException ex)
        {
            throw new EncryptedPackException("Contenu du pack illisible.", ex);
        }

        using (zip)
        {
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                // Aucun chemin : noms plats uniquement, pas de doublon.
                if (entry.FullName != entry.Name || string.IsNullOrWhiteSpace(entry.Name) ||
                    !entries.TryAdd(entry.Name, entry))
                    throw new EncryptedPackException($"Entrée de pack invalide : {entry.FullName}");
            }

            if (!entries.TryGetValue("manifest.json", out var manifestEntry))
                throw new EncryptedPackException("Manifeste absent du pack.");
            ModManifest manifest;
            using (var reader = new StreamReader(manifestEntry.Open(), Encoding.UTF8))
            {
                try
                {
                    manifest = JsonSerializer.Deserialize<ModManifest>(reader.ReadToEnd(), JsonOptions)
                               ?? throw new EncryptedPackException("Manifeste du pack illisible.");
                }
                catch (JsonException ex)
                {
                    throw new EncryptedPackException("Manifeste du pack illisible.", ex);
                }
            }
            ModPack.ValidateManifest(manifest);

            var expected = manifest.Mods.Select(m => m.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var name in entries.Keys)
            {
                if (name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (!expected.Contains(name))
                    throw new EncryptedPackException($"Jar non prévu au manifeste dans le pack : {name}");
            }

            var jars = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in manifest.Mods)
            {
                if (!entries.TryGetValue(entry.File, out var zipEntry))
                    throw new EncryptedPackException($"Jar absent du pack : {entry.File}");
                if (zipEntry.Length > MaxPayloadBytes)
                    throw new EncryptedPackException($"Jar trop volumineux dans le pack : {entry.File}");
                using var entryStream = zipEntry.Open();
                using var buffer = new MemoryStream();
                entryStream.CopyTo(buffer);
                var bytes = buffer.ToArray();
                VerifyJarBytes(entry, bytes);
                jars[entry.File] = bytes;
            }
            return (manifest, jars);
        }
    }

    private static void VerifyJarBytes(ModManifestEntry entry, byte[] bytes)
    {
        if (entry.Size is not null && entry.Size.Value != bytes.Length)
            throw new EncryptedPackException($"Taille invalide dans le pack : {entry.File}");
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes));
        if (!sha256.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new EncryptedPackException($"Checksum SHA-256 invalide dans le pack : {entry.File}");
        if (!string.IsNullOrWhiteSpace(entry.Sha1))
        {
            var sha1 = Convert.ToHexString(SHA1.HashData(bytes));
            if (!sha1.Equals(entry.Sha1, StringComparison.OrdinalIgnoreCase))
                throw new EncryptedPackException($"Checksum SHA-1 invalide dans le pack : {entry.File}");
        }
    }

    private static int RemoveAllJars(string instanceModsDirectory, bool overwrite)
    {
        var removed = 0;
        foreach (var jar in Directory.EnumerateFiles(
                     instanceModsDirectory, "*.jar", SearchOption.AllDirectories).ToList())
        {
            DeleteJar(jar, overwrite);
            removed++;
        }
        return removed;
    }

    private static void DeleteJar(string path, bool overwrite)
    {
        if (overwrite)
        {
            try
            {
                var length = new FileInfo(path).Length;
                if (length > 0)
                {
                    using var stream = new FileStream(
                        path, FileMode.Open, FileAccess.Write, FileShare.None);
                    var zeros = new byte[81920];
                    var remaining = length;
                    while (remaining > 0)
                    {
                        var chunk = (int)Math.Min(zeros.Length, remaining);
                        stream.Write(zeros, 0, chunk);
                        remaining -= chunk;
                    }
                    stream.Flush(flushToDisk: true);
                }
            }
            catch
            {
                // Best-effort : la suppression ci-dessous reste l'objectif.
            }
        }
        File.Delete(path);
    }
}
