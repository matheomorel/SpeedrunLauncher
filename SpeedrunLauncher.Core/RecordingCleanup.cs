namespace SpeedrunLauncher.Core;

public enum OriginalCleanupOutcome
{
    /// <summary>Original supprimé maintenant, historique mis à jour.</summary>
    Deleted,
    /// <summary>Original déjà supprimé/absent, conversion vérifiée : historique marqué.</summary>
    AlreadyDeleted,
    /// <summary>Pas de conversion renseignée : original conservé.</summary>
    NotConverted,
    /// <summary>Conversion absente du disque ou vide (0 octet) : original conservé.</summary>
    ConvertedMissingOrEmpty,
    /// <summary>Conversion en cours ou en échec : original conservé, réessayer plus tard.</summary>
    ConversionNotFinished,
    /// <summary>Original et converti pointent sur le même fichier : refus de supprimer.</summary>
    SameFileAsConverted,
    /// <summary>La suppression a échoué (fichier verrouillé…) : original et historique inchangés.</summary>
    Failed
}

public sealed record OriginalCleanupResult(
    OriginalCleanupOutcome Outcome,
    string RunId,
    string? OriginalPath,
    string? ConvertedPath,
    string Message)
{
    /// <summary>Vrai si l'historique a été modifié et doit être persisté.</summary>
    public bool HistoryChanged => Outcome is OriginalCleanupOutcome.Deleted or OriginalCleanupOutcome.AlreadyDeleted;
}

/// <summary>
/// Suppression de l'enregistrement original non compressé, uniquement après
/// une conversion compressée réussie ET vérifiée sur disque (fichier présent,
/// taille &gt; 0). Jamais de suppression si la conversion est absente, vide,
/// en cours ou en échec : l'original reste alors la seule copie de la run.
///
/// Point d'attention pour le WPF : <see cref="RunRecord.ConvertedRecording"/>
/// est renseigné dès la mise en file de conversion, donc la seule présence du
/// chemin ne prouve rien. Deux usages prévus :
/// 1. juste après le succès FFmpeg d'un job (exit code 0) :
///    <see cref="TryDeleteOriginalAfterConversion"/>, puis persister l'historique ;
/// 2. balayage au démarrage pour les runs déjà converties dont l'original
///    traîne encore : <see cref="CleanupConvertedOriginals"/> en passant les
///    jobs de la file (un job queued/running/failed bloque la suppression).
/// </summary>
public static class OriginalRecordingCleanup
{
    public static OriginalCleanupResult TryDeleteOriginalAfterConversion(
        RunRecord record,
        DateTimeOffset? now = null,
        Action<string>? deleteFile = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        var original = record.OriginalRecording;
        var converted = record.ConvertedRecording;

        if (record.OriginalRecordingDeleted && string.IsNullOrWhiteSpace(original))
            return Result(OriginalCleanupOutcome.AlreadyDeleted, record,
                "Original déjà supprimé après conversion.");

        if (record.Status is RunStatus.Recording or RunStatus.Converting or RunStatus.ConversionFailed)
            return Result(OriginalCleanupOutcome.ConversionNotFinished, record,
                $"Conversion non terminée ou en échec (statut {record.Status}) : original conservé.");

        if (string.IsNullOrWhiteSpace(converted))
            return Result(OriginalCleanupOutcome.NotConverted, record,
                "Aucune conversion renseignée : original conservé.");

        if (!IsVerifiedConvertedFile(converted))
            return Result(OriginalCleanupOutcome.ConvertedMissingOrEmpty, record,
                "Fichier converti absent ou vide : original conservé.");

        if (string.IsNullOrWhiteSpace(original))
        {
            MarkDeleted(record, now);
            return Result(OriginalCleanupOutcome.AlreadyDeleted, record,
                "Conversion vérifiée et aucun original renseigné : historique marqué supprimé.");
        }

        if (SamePath(original, converted))
            return Result(OriginalCleanupOutcome.SameFileAsConverted, record,
                "Original et converti sont le même fichier : suppression refusée.");

        if (!File.Exists(original))
        {
            MarkDeleted(record, now);
            return Result(OriginalCleanupOutcome.AlreadyDeleted, record,
                "Conversion vérifiée et original déjà absent du disque : historique marqué supprimé.");
        }

        try
        {
            (deleteFile ?? File.Delete)(original);
        }
        catch (Exception ex)
        {
            return Result(OriginalCleanupOutcome.Failed, record,
                $"Suppression de l'original impossible ({ex.Message}) : original conservé, nouvel essai possible.");
        }

        if (File.Exists(original))
            return Result(OriginalCleanupOutcome.Failed, record,
                "L'original existe toujours après la tentative de suppression : historique inchangé.");

        MarkDeleted(record, now);
        RewriteMetadataFile(record);
        return new OriginalCleanupResult(OriginalCleanupOutcome.Deleted, record.Id, original, converted,
            "Conversion vérifiée : enregistrement original non compressé supprimé.");
    }

    /// <summary>
    /// Balayage des runs existantes déjà converties dont l'original est encore
    /// là. Un job de conversion queued/running/failed pour la run bloque la
    /// suppression (le fichier converti peut être partiel ou absent) ; un job
    /// « done », ou aucun job connu (historique antérieur à la file), laisse
    /// la vérification du fichier converti décider. Retourne un résultat par
    /// run examinée ayant un original ou déjà marquée ; au WPF de persister
    /// l'historique si un résultat a <see cref="OriginalCleanupResult.HistoryChanged"/>.
    /// </summary>
    public static IReadOnlyList<OriginalCleanupResult> CleanupConvertedOriginals(
        IEnumerable<RunRecord> records,
        IEnumerable<ConversionJob>? conversionJobs = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        var jobsByRun = (conversionJobs ?? Enumerable.Empty<ConversionJob>())
            .GroupBy(j => j.RunId)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

        var results = new List<OriginalCleanupResult>();
        foreach (var record in records)
        {
            if (string.IsNullOrWhiteSpace(record.OriginalRecording) && !record.OriginalRecordingDeleted)
                continue;
            if (jobsByRun.TryGetValue(record.Id, out var job) &&
                job.Status is "queued" or "running" or "failed")
            {
                results.Add(Result(OriginalCleanupOutcome.ConversionNotFinished, record,
                    $"Job de conversion « {job.Status} » : original conservé."));
                continue;
            }
            results.Add(TryDeleteOriginalAfterConversion(record, now));
        }
        return results;
    }

    /// <summary>Fichier converti présent sur disque et non vide.</summary>
    public static bool IsVerifiedConvertedFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void MarkDeleted(RunRecord record, DateTimeOffset? now)
    {
        record.OriginalRecording = null;
        record.OriginalRecordingDeleted = true;
        record.OriginalRecordingDeletedAt ??= now ?? DateTimeOffset.Now;
    }

    // Le JSON de métadonnées écrit à côté de la vidéo contient les mêmes
    // champs : le réécrire évite qu'il référence encore l'original supprimé.
    // Best-effort : un échec ici ne doit pas faire échouer la suppression.
    private static void RewriteMetadataFile(RunRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.MetadataFile) || !File.Exists(record.MetadataFile))
            return;
        try { JsonStore.Save(record.MetadataFile, record); }
        catch { /* métadonnées secondaires, l'historique fait foi */ }
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static OriginalCleanupResult Result(
        OriginalCleanupOutcome outcome, RunRecord record, string message) =>
        new(outcome, record.Id, record.OriginalRecording, record.ConvertedRecording, message);
}
