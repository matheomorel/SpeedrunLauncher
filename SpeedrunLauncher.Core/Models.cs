namespace SpeedrunLauncher.Core;

public sealed class LauncherSettings
{
    public int MaximumRamMb { get; set; } = 4096;
    public int MinimumRamMb { get; set; } = 1024;
    public string? JavaPath { get; set; }
    public int ScreenWidth { get; set; } = 1280;
    public int ScreenHeight { get; set; } = 720;
    public bool FullScreen { get; set; }
    public string? InstanceDirectory { get; set; }
    public string SelectedCategoryId { get; set; } = "any-set-seed";
    /// <summary>
    /// Envoi automatique de l'enregistrement compressé dès qu'une run
    /// terminée est convertie. L'envoi reste en file tant que l'API, le code
    /// participant ne sont pas configurés. Le bot Discord côté serveur
    /// publie ensuite le lien ; le webhook n'est qu'un secours optionnel.
    /// </summary>
    public bool AutoSubmitFinishedRuns { get; set; } = false;
    public RecordingSettings Recording { get; set; } = new();

    public LauncherSettings Normalized()
    {
        MaximumRamMb = Math.Clamp(MaximumRamMb, 1024, 32768);
        MinimumRamMb = Math.Clamp(MinimumRamMb, 256, MaximumRamMb);
        ScreenWidth = Math.Clamp(ScreenWidth, 640, 7680);
        ScreenHeight = Math.Clamp(ScreenHeight, 360, 4320);
        JavaPath = string.IsNullOrWhiteSpace(JavaPath) ? null : JavaPath.Trim();
        InstanceDirectory = string.IsNullOrWhiteSpace(InstanceDirectory) ? null : InstanceDirectory.Trim();
        SelectedCategoryId = string.IsNullOrWhiteSpace(SelectedCategoryId) ? "any-set-seed" : SelectedCategoryId.Trim();
        // Envoi strictement manuel : jamais d'upload sans clic ENVOYER.
        AutoSubmitFinishedRuns = false;
        Recording = (Recording ?? new RecordingSettings()).Normalized();
        return this;
    }
}

public sealed class RecordingSettings
{
    public int Fps { get; set; } = 60;
    // Défaut "window" : on n'enregistre que la fenêtre Minecraft. "desktop"
    // n'existe plus que comme choix explicite (ancien settings.json / debug) ;
    // le WPF doit forcer "window" avec le titre détecté du processus lancé.
    public string CaptureMode { get; set; } = "window"; // window | desktop (explicite uniquement)
    public string? WindowTitle { get; set; }
    public string? AudioDevice { get; set; }
    public int ConvertWidth { get; set; } = 1280;
    public int ConvertHeight { get; set; } = 720;
    public int ConvertFps { get; set; } = 30;
    public int ConvertBitrateKbps { get; set; } = 3500;

    public RecordingSettings Normalized()
    {
        Fps = Math.Clamp(Fps, 15, 240);
        CaptureMode = string.Equals(CaptureMode, "window", StringComparison.OrdinalIgnoreCase) ? "window" : "desktop";
        // Titre conservé tel quel (pas de Trim) : gdigrab cherche le titre
        // exact de la fenêtre, espaces de début/fin compris.
        WindowTitle = string.IsNullOrWhiteSpace(WindowTitle) ? null : WindowTitle;
        AudioDevice = string.IsNullOrWhiteSpace(AudioDevice) ? null : AudioDevice.Trim();
        ConvertWidth = Math.Clamp(ConvertWidth, 320, 3840);
        ConvertHeight = Math.Clamp(ConvertHeight, 180, 2160);
        ConvertFps = Math.Clamp(ConvertFps, 10, 120);
        ConvertBitrateKbps = Math.Clamp(ConvertBitrateKbps, 500, 30000);
        return this;
    }
}

public sealed class CategoryDefinition
{
    public string Id { get; set; } = "any-set-seed";
    public string Name { get; set; } = "Any% Set Seed";
    public string Seed { get; set; } = "3970080857894574269";
    public string MinecraftVersion { get; set; } = "26.3";
}

public sealed class EventConfig
{
    public const string DefaultSubmissionApiUrl = "https://matho-m.tailc1c76e.ts.net:8443";
    public string Version { get; set; } = "26.3";
    public string Seed { get; set; } = "3970080857894574269";
    public string? DiscordWebhook { get; set; }
    /// <summary>
    /// Base HTTPS de l'API de soumission des enregistrements, par exemple
    /// https://chrono.example.fr. Le launcher y demande des URLs d'upload
    /// temporaires ; aucun secret de stockage n'est intégré au launcher.
    /// </summary>
    public string? SubmissionApiUrl { get; set; }
    public List<CategoryDefinition> Categories { get; set; } = new();

    public EventConfig Normalized()
    {
        Categories ??= new List<CategoryDefinition>();
        Categories = Categories
            .Where(c => !string.IsNullOrWhiteSpace(c.Id) && long.TryParse(c.Seed, out _))
            .GroupBy(c => c.Id.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        if (Categories.Count == 0)
        {
            Categories.Add(new CategoryDefinition
            {
                Id = "any-set-seed",
                Name = "Any% Set Seed",
                Seed = string.IsNullOrWhiteSpace(Seed) ? "3970080857894574269" : Seed.Trim(),
                MinecraftVersion = string.IsNullOrWhiteSpace(Version) ? "26.3" : Version.Trim()
            });
        }
        var first = Categories[0];
        Version = first.MinecraftVersion;
        Seed = first.Seed;
        DiscordWebhook = string.IsNullOrWhiteSpace(DiscordWebhook) ? null : DiscordWebhook.Trim();
        // Zéro configuration participant : l'API de l'événement est intégrée.
        SubmissionApiUrl = string.IsNullOrWhiteSpace(SubmissionApiUrl)
            ? DefaultSubmissionApiUrl
            : SubmissionApiUrl.Trim().TrimEnd('/');
        return this;
    }

    public CategoryDefinition SelectCategory(string? id) =>
        Normalized().Categories.FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? Categories[0];
}

public sealed class PlayerProfile
{
    public string Username { get; set; } = "SpeedRunner";
    public string? SkinFile { get; set; }
}
