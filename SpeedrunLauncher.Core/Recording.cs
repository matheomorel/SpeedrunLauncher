namespace SpeedrunLauncher.Core;

public static class FfmpegArguments
{
    /// <summary>
    /// Entrée gdigrab ciblant une fenêtre par son titre EXACT :
    /// <c>title=&lt;titre&gt;</c>. Aucun échappement shell n'est nécessaire ni
    /// appliqué : l'argument doit être passé tel quel via
    /// <c>ProcessStartInfo.ArgumentList</c> (jamais concaténé dans une ligne
    /// de commande). Après le préfixe <c>title=</c>, FFmpeg prend tout le
    /// reste de l'argument comme titre littéral (espaces, « = », guillemets
    /// compris) et cherche la fenêtre portant exactement ce titre.
    /// </summary>
    public static string GdigrabWindowInput(string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle))
            throw new WindowCaptureException(
                "Titre de la fenêtre Minecraft inconnu : l'enregistrement ne démarre pas. " +
                "Détectez d'abord la fenêtre du processus de jeu lancé. " +
                "Aucun enregistrement du bureau entier n'a été fait.");
        if (windowTitle.Any(c => c is '\0' or '\r' or '\n'))
            throw new WindowCaptureException(
                "Titre de fenêtre invalide (caractère de contrôle) : l'enregistrement ne démarre pas.");
        return "title=" + windowTitle;
    }

    /// <summary>
    /// Arguments FFmpeg pour enregistrer UNIQUEMENT la fenêtre portant le
    /// titre exact fourni (détecté par le WPF sur le processus Java lancé,
    /// voir <see cref="MinecraftWindowSelection"/>). Lève
    /// <see cref="WindowCaptureException"/> si le titre est absent : jamais
    /// de repli silencieux sur le bureau entier.
    /// </summary>
    public static IReadOnlyList<string> CaptureWindow(
        RecordingSettings settings, string? windowTitle, string outputFile)
    {
        var forced = settings.Normalized();
        forced.CaptureMode = "window";
        forced.WindowTitle = windowTitle;
        return Capture(forced, outputFile);
    }

    /// <summary>Surcharge prenant directement la fenêtre sélectionnée.</summary>
    public static IReadOnlyList<string> CaptureWindow(
        RecordingSettings settings, WindowCandidate window, string outputFile)
    {
        ArgumentNullException.ThrowIfNull(window);
        return CaptureWindow(settings, window.Title, outputFile);
    }

    /// <summary>
    /// Vrai si la sortie d'erreur FFmpeg indique que gdigrab n'a pas trouvé
    /// la fenêtre demandée (fenêtre fermée/renommée entre la détection et le
    /// démarrage). Le WPF peut alors afficher un message clair au lieu du
    /// journal FFmpeg brut.
    /// </summary>
    public static bool IsWindowNotFoundError(string? ffmpegStderr) =>
        !string.IsNullOrEmpty(ffmpegStderr) &&
        (ffmpegStderr.Contains("Can't find window", StringComparison.OrdinalIgnoreCase) ||
         ffmpegStderr.Contains("Cannot find window", StringComparison.OrdinalIgnoreCase) ||
         ffmpegStderr.Contains("window not found", StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<string> Capture(RecordingSettings settings, string outputFile)
    {
        settings = settings.Normalized();
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "gdigrab",
            "-framerate", settings.Fps.ToString()
        };
        if (settings.CaptureMode == "window")
            // Strict : pas de titre = erreur claire, jamais "desktop".
            args.AddRange(["-i", GdigrabWindowInput(settings.WindowTitle)]);
        else
            // Bureau entier uniquement si explicitement configuré.
            args.AddRange(["-i", "desktop"]);

        if (!string.IsNullOrWhiteSpace(settings.AudioDevice))
            args.AddRange(["-f", "dshow", "-i", $"audio={settings.AudioDevice}"]);

        args.AddRange(["-progress", "pipe:1", "-stats_period", "0.5"]);
        args.AddRange(["-c:v", "libx264", "-pix_fmt", "yuv420p"]);
        if (!string.IsNullOrWhiteSpace(settings.AudioDevice))
            args.AddRange(["-c:a", "aac", "-b:a", "160k"]);
        args.Add(outputFile);
        return args;
    }

    public static IReadOnlyList<string> Convert(RecordingSettings settings, string inputFile, string outputFile)
    {
        settings = settings.Normalized();
        return new[]
        {
            "-y", "-i", inputFile,
            "-vf", $"scale={settings.ConvertWidth}:{settings.ConvertHeight},fps={settings.ConvertFps}",
            "-c:v", "libx264",
            "-b:v", $"{settings.ConvertBitrateKbps}k",
            "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "160k",
            outputFile
        };
    }

    public static string ConvertedPathFor(string originalRecording) =>
        Path.Combine(
            Path.GetDirectoryName(originalRecording) ?? ".",
            Path.GetFileNameWithoutExtension(originalRecording) + "_720p30.mp4");
}

public sealed class ConversionJob
{
    public string RunId { get; set; } = "";
    public string InputFile { get; set; } = "";
    public string OutputFile { get; set; } = "";
    public RecordingSettings Settings { get; set; } = new();
    public DateTimeOffset QueuedAt { get; set; } = DateTimeOffset.Now;
    public string Status { get; set; } = "queued"; // queued | running | done | failed
    public string? Error { get; set; }
}

public sealed class ConversionQueue
{
    private readonly string _file;
    private readonly object _lock = new();
    private List<ConversionJob> _jobs;

    public ConversionQueue(string file)
    {
        _file = file;
        _jobs = JsonStore.Load<List<ConversionJob>>(file) ?? new List<ConversionJob>();
        // Reprise après crash : un job resté "running" repart en file.
        var changed = false;
        foreach (var job in _jobs.Where(j => j.Status == "running"))
        {
            job.Status = "queued";
            changed = true;
        }
        if (changed) SaveLocked();
    }

    public IReadOnlyList<ConversionJob> Jobs
    {
        get { lock (_lock) return _jobs.ToList(); }
    }

    public ConversionJob Enqueue(string runId, string inputFile, RecordingSettings settings)
    {
        lock (_lock)
        {
            var existing = _jobs.FirstOrDefault(j =>
                j.RunId == runId && j.Status is "queued" or "running");
            if (existing is not null) return existing;
            var job = new ConversionJob
            {
                RunId = runId,
                InputFile = inputFile,
                OutputFile = FfmpegArguments.ConvertedPathFor(inputFile),
                Settings = settings.Normalized()
            };
            _jobs.Add(job);
            SaveLocked();
            return job;
        }
    }

    public ConversionJob? NextQueued()
    {
        lock (_lock) return _jobs.FirstOrDefault(j => j.Status == "queued");
    }

    public void Mark(string runId, string status, string? error = null)
    {
        lock (_lock)
        {
            var job = _jobs.LastOrDefault(j => j.RunId == runId);
            if (job is null) return;
            job.Status = status;
            job.Error = error;
            SaveLocked();
        }
    }

    private void SaveLocked() => JsonStore.Save(_file, _jobs);
}
