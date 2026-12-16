using System.IO.Compression;
using System.Text;

namespace SpeedrunLauncher.Core;

public enum RunSignalEvent
{
    Start,
    Finish,
    Abandon,
    Reset
}

public sealed record RunSignal(
    RunSignalEvent Event,
    string? RunId,
    string? CategoryId,
    string? Seed,
    string? WorldName,
    long? ElapsedMilliseconds);

public static class SignalProtocol
{
    /// <summary>
    /// Protocole v1 : une ligne contenant uniquement le token (démarrage).
    /// Protocole v2 : ligne 1 = token, ligne 2 = event=start|finish|abandon|reset
    /// avec champs optionnels run-id, category, seed, world, elapsed-ms séparés par ';'.
    /// </summary>
    public static bool TryParse(
        string? tokenLine,
        string? eventLine,
        string expectedToken,
        out RunSignal signal)
    {
        signal = new RunSignal(RunSignalEvent.Start, null, null, null, null, null);
        if (string.IsNullOrWhiteSpace(expectedToken) ||
            !string.Equals(tokenLine?.Trim(), expectedToken, StringComparison.Ordinal))
            return false;
        if (string.IsNullOrWhiteSpace(eventLine))
            return true;

        string? runId = null, category = null, seed = null, world = null;
        long? elapsed = null;
        var evt = RunSignalEvent.Start;
        foreach (var part in eventLine.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2) continue;
            var key = pair[0].Trim().ToLowerInvariant();
            var value = pair[1].Trim();
            switch (key)
            {
                case "event":
                    evt = value.ToLowerInvariant() switch
                    {
                        "finish" or "finished" => RunSignalEvent.Finish,
                        "abandon" or "abandoned" => RunSignalEvent.Abandon,
                        "reset" => RunSignalEvent.Reset,
                        _ => RunSignalEvent.Start
                    };
                    break;
                case "run-id": runId = value; break;
                case "category": category = value; break;
                case "seed": seed = value; break;
                case "world": world = value; break;
                case "elapsed-ms":
                    if (long.TryParse(value, out var parsed) && parsed >= 0) elapsed = parsed;
                    break;
            }
        }
        signal = new RunSignal(evt, runId, category, seed, world, elapsed);
        return true;
    }

    public static string BuildModConfig(
        string seed, int port, string token, string runId, string categoryId, string worldName)
    {
        static string Clean(string value) =>
            value.Replace("\r", "").Replace("\n", "").Trim();
        var builder = new StringBuilder();
        builder.AppendLine($"seed={Clean(seed)}");
        builder.AppendLine($"signal-port={port}");
        builder.AppendLine($"signal-token={Clean(token)}");
        builder.AppendLine("signal-version=2");
        builder.AppendLine($"run-id={Clean(runId)}");
        builder.AppendLine($"category={Clean(categoryId)}");
        builder.AppendLine($"world-name={Clean(worldName)}");
        return builder.ToString();
    }
}

public static class SkinResourcePack
{
    public const string PackFileName = "speedrunlauncher-skin.zip";

    /// <summary>
    /// Applique le skin localement via un resource pack de l'instance isolée.
    /// Aucun service de compte n'est utilisé : le pack remplace la texture joueur
    /// par défaut dans cette instance uniquement.
    /// </summary>
    public static string Install(string skinPngPath, string instanceDirectory, int packFormat = 34)
    {
        Validation.ValidateSkinPng(skinPngPath);
        var packsDirectory = Path.Combine(instanceDirectory, "resourcepacks");
        Directory.CreateDirectory(packsDirectory);
        var packPath = Path.Combine(packsDirectory, PackFileName);
        var tempPath = packPath + ".tmp-" + Guid.NewGuid().ToString("N");
        using (var archive = ZipFile.Open(tempPath, ZipArchiveMode.Create))
        {
            var meta = archive.CreateEntry("pack.mcmeta");
            using (var writer = new StreamWriter(meta.Open(), new UTF8Encoding(false)))
            {
                writer.Write(
                    "{\"pack\":{\"pack_format\":" + packFormat +
                    ",\"description\":\"SpeedrunLauncher local skin\"}}");
            }
            foreach (var texture in new[]
                     {
                         "assets/minecraft/textures/entity/player/wide/steve.png",
                         "assets/minecraft/textures/entity/player/slim/alex.png",
                         "assets/minecraft/textures/entity/steve.png",
                         "assets/minecraft/textures/entity/alex.png"
                     })
            {
                archive.CreateEntryFromFile(skinPngPath, texture, CompressionLevel.Optimal);
            }
        }
        File.Move(tempPath, packPath, overwrite: true);
        EnableInOptions(instanceDirectory);
        return packPath;
    }

    public static void EnableInOptions(string instanceDirectory)
    {
        Directory.CreateDirectory(instanceDirectory);
        var optionsFile = Path.Combine(instanceDirectory, "options.txt");
        var lines = File.Exists(optionsFile)
            ? File.ReadAllLines(optionsFile).ToList()
            : new List<string>();
        var entry = $"file/{PackFileName}";
        var index = lines.FindIndex(l => l.StartsWith("resourcePacks:", StringComparison.Ordinal));
        if (index < 0)
        {
            lines.Add($"resourcePacks:[\"vanilla\",\"{entry}\"]");
        }
        else if (!lines[index].Contains(entry, StringComparison.Ordinal))
        {
            var current = lines[index]["resourcePacks:".Length..].Trim();
            lines[index] = current is "[]" or ""
                ? $"resourcePacks:[\"vanilla\",\"{entry}\"]"
                : $"resourcePacks:{current[..^1]},\"{entry}\"]";
        }
        File.WriteAllLines(optionsFile, lines);
    }
}
