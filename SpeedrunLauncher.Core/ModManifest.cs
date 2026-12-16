using System.Security.Cryptography;
using System.Text.Json;

namespace SpeedrunLauncher.Core;

public sealed class ModManifest
{
    public int Version { get; set; } = 2;
    public string MinecraftVersion { get; set; } = "26.3";
    public string FabricLoaderVersion { get; set; } = "0.20.1";
    public List<ModManifestEntry> Mods { get; set; } = new();
}

public sealed class ModManifestEntry
{
    public string File { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string? Sha1 { get; set; }
    /// <summary>Taille en octets si connue (manifestes récents / pack chiffré).</summary>
    public long? Size { get; set; }
}

public static class Hashing
{
    public static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static string Sha1(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA1.HashData(stream));
    }
}

public static class ModPack
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static ModManifest LoadManifest(string manifestFile)
    {
        if (!File.Exists(manifestFile))
            throw new FileNotFoundException("manifest.json du pack officiel introuvable.", manifestFile);
        var text = File.ReadAllText(manifestFile).TrimStart();
        ModManifest manifest;
        if (text.StartsWith("[", StringComparison.Ordinal))
        {
            var entries = JsonSerializer.Deserialize<List<ModManifestEntry>>(text, Options) ?? new();
            manifest = new ModManifest { Version = 1, Mods = entries };
        }
        else
        {
            manifest = JsonSerializer.Deserialize<ModManifest>(text, Options)
                ?? throw new InvalidDataException("Le manifeste officiel est illisible.");
        }
        ValidateManifest(manifest);
        return manifest;
    }

    public static void SaveManifest(string manifestFile, ModManifest manifest)
    {
        ValidateManifest(manifest);
        JsonStore.Save(manifestFile, manifest);
    }

    public static void ValidateManifest(ModManifest manifest)
    {
        if (manifest.Mods is null || manifest.Mods.Count == 0)
            throw new InvalidDataException("Le manifeste officiel ne contient aucun mod.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Mods)
        {
            if (string.IsNullOrWhiteSpace(entry.File) ||
                Path.GetFileName(entry.File) != entry.File ||
                !entry.File.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Nom de mod invalide dans le manifeste : {entry.File}");
            if (!seen.Add(entry.File))
                throw new InvalidDataException($"Mod en double dans le manifeste : {entry.File}");
            if (string.IsNullOrWhiteSpace(entry.Sha256) || entry.Sha256.Length != 64 ||
                entry.Sha256.Any(c => !Uri.IsHexDigit(c)))
                throw new InvalidDataException($"SHA-256 invalide pour {entry.File}.");
            if (!string.IsNullOrWhiteSpace(entry.Sha1) &&
                (entry.Sha1.Length != 40 || entry.Sha1.Any(c => !Uri.IsHexDigit(c))))
                throw new InvalidDataException($"SHA-1 invalide pour {entry.File}.");
        }
    }

    public static ModManifest CreateManifestFromPackDirectory(
        string packDirectory, string minecraftVersion, string fabricLoaderVersion, IEnumerable<string> fileNames)
    {
        var manifest = new ModManifest
        {
            Version = 2,
            MinecraftVersion = minecraftVersion,
            FabricLoaderVersion = fabricLoaderVersion,
            Mods = fileNames.Select(name =>
            {
                var path = Path.Combine(packDirectory, name);
                if (!File.Exists(path))
                    throw new FileNotFoundException($"Mod officiel manquant dans le pack : {name}", path);
                return new ModManifestEntry
                {
                    File = name,
                    Sha256 = Hashing.Sha256(path),
                    Sha1 = Hashing.Sha1(path),
                    Size = new FileInfo(path).Length
                };
            }).ToList()
        };
        ValidateManifest(manifest);
        return manifest;
    }

    /// <summary>
    /// Copie les mods du pack officiel vers l'instance isolée, puis vérifie strictement
    /// que l'instance ne contient que les jars du manifeste, avec les bons hash.
    /// </summary>
    public static void InstallAndVerifyStrict(string packDirectory, string manifestFile, string instanceModsDirectory)
    {
        var manifest = LoadManifest(manifestFile);
        Directory.CreateDirectory(instanceModsDirectory);

        foreach (var entry in manifest.Mods)
        {
            var source = Path.Combine(packDirectory, entry.File);
            if (!File.Exists(source))
                throw new FileNotFoundException($"Mod officiel manquant dans le pack : {entry.File}", source);
            VerifyFile(source, entry);

            var destination = Path.Combine(instanceModsDirectory, entry.File);
            if (!File.Exists(destination) || !HashMatches(destination, entry))
                File.Copy(source, destination, overwrite: true);
        }

        VerifyInstalledStrict(manifest, instanceModsDirectory);
    }

    public static void VerifyInstalledStrict(ModManifest manifest, string instanceModsDirectory)
    {
        ValidateManifest(manifest);
        if (!Directory.Exists(instanceModsDirectory))
            throw new DirectoryNotFoundException("Le dossier mods de l'instance est introuvable.");

        var expected = manifest.Mods.ToDictionary(m => m.File, StringComparer.OrdinalIgnoreCase);
        foreach (var jar in Directory.EnumerateFiles(instanceModsDirectory, "*.jar", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(instanceModsDirectory, jar);
            if (relative.Contains(Path.DirectorySeparatorChar) || relative.Contains(Path.AltDirectorySeparatorChar))
                throw new InvalidDataException($"Mod non autorisé détecté dans un sous-dossier : {relative}");
            var name = Path.GetFileName(jar);
            if (!expected.TryGetValue(name, out var entry))
                throw new InvalidDataException($"Mod non autorisé détecté : {name}");
            VerifyFile(jar, entry);
            expected.Remove(name);
        }
        if (expected.Count > 0)
            throw new InvalidDataException($"Mod officiel manquant : {expected.Keys.First()}");
    }

    private static bool HashMatches(string path, ModManifestEntry entry) =>
        Hashing.Sha256(path).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase) &&
        (string.IsNullOrWhiteSpace(entry.Sha1) ||
         Hashing.Sha1(path).Equals(entry.Sha1, StringComparison.OrdinalIgnoreCase));

    private static void VerifyFile(string path, ModManifestEntry entry)
    {
        if (!HashMatches(path, entry))
            throw new InvalidDataException($"Checksum invalide : {entry.File}");
    }
}
