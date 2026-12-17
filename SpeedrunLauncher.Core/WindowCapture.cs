namespace SpeedrunLauncher.Core;

/// <summary>
/// Erreur claire quand la fenêtre du jeu à enregistrer est introuvable ou
/// inutilisable. Le launcher ne doit jamais retomber silencieusement sur
/// l'enregistrement du bureau entier : soit la fenêtre Minecraft exacte est
/// capturée, soit l'enregistrement ne démarre pas et l'utilisateur sait pourquoi.
/// </summary>
public sealed class WindowCaptureException : InvalidOperationException
{
    public WindowCaptureException(string message) : base(message) { }
}

/// <summary>
/// Fenêtre candidate détectée par le WPF (EnumWindows / GetWindowText /
/// GetWindowThreadProcessId côté Windows). Le Core ne fait aucun P/Invoke :
/// le WPF énumère les fenêtres du processus Java lancé et passe la liste ici,
/// la sélection reste donc testable sans Windows ni Minecraft.
/// </summary>
public sealed record WindowCandidate(string Title, int ProcessId, long Handle = 0);

public static class MinecraftWindowSelection
{
    /// <summary>
    /// Titre plausible d'une fenêtre Minecraft Java : « Minecraft » seul ou
    /// suivi d'une version / d'un suffixe (ex. « Minecraft 26.3 »,
    /// « Minecraft* 1.21.4 »). Sert uniquement à départager plusieurs
    /// fenêtres du même processus, jamais à accepter une fenêtre d'un autre
    /// processus.
    /// </summary>
    public static bool LooksLikeMinecraftTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        var trimmed = title.Trim();
        if (trimmed.Equals("Minecraft", StringComparison.OrdinalIgnoreCase)) return true;
        return trimmed.StartsWith("Minecraft ", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Minecraft*", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Minecraft -", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Choisit la fenêtre du processus de jeu lancé. Seules les fenêtres dont
    /// le PID est exactement celui du processus Java lancé sont éligibles
    /// (jamais le launcher, jamais un autre Minecraft déjà ouvert). Parmi
    /// elles, un titre « Minecraft… » est préféré ; à égalité, l'ordre
    /// d'énumération du WPF est conservé. Retourne null si aucune fenêtre
    /// titrée n'existe encore pour ce processus (jeu encore en démarrage :
    /// au WPF de réessayer quelques secondes).
    /// </summary>
    public static WindowCandidate? TrySelect(IEnumerable<WindowCandidate> candidates, int gameProcessId)
    {
        if (gameProcessId <= 0)
            throw new ArgumentOutOfRangeException(nameof(gameProcessId), "PID du processus de jeu invalide.");
        ArgumentNullException.ThrowIfNull(candidates);

        var eligible = candidates
            .Where(c => c.ProcessId == gameProcessId && !string.IsNullOrWhiteSpace(c.Title))
            .ToList();
        return eligible.FirstOrDefault(c => LooksLikeMinecraftTitle(c.Title)) ?? eligible.FirstOrDefault();
    }

    /// <summary>Comme <see cref="TrySelect"/>, mais lève une erreur claire si la fenêtre est introuvable.</summary>
    public static WindowCandidate SelectOrThrow(IEnumerable<WindowCandidate> candidates, int gameProcessId) =>
        TrySelect(candidates, gameProcessId)
        ?? throw new WindowCaptureException(
            $"Fenêtre Minecraft introuvable pour le processus de jeu {gameProcessId}. " +
            "L'enregistrement ne démarre pas : attendez que la fenêtre du jeu soit affichée, puis relancez la run. " +
            "Aucun enregistrement du bureau entier n'a été fait.");
}
