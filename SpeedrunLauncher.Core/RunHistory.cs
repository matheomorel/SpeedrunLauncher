namespace SpeedrunLauncher.Core;

public enum RunStatus
{
    Recording,
    Finished,
    Abandoned,
    Crashed,
    GameClosed,
    Interrupted,
    Converting,
    Converted,
    ConversionFailed,
    Stopped
}

public sealed class RunSplit
{
    public string Name { get; set; } = "";
    public long ElapsedMilliseconds { get; set; }
    public DateTimeOffset At { get; set; }
}

public sealed class RunRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Username { get; set; } = "";
    public string CategoryId { get; set; } = "any-set-seed";
    public string CategoryName { get; set; } = "Any% Set Seed";
    public string Seed { get; set; } = "";
    public string MinecraftVersion { get; set; } = "26.3";
    public string WorldName { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public long? FinalTimeMilliseconds { get; set; }
    public long? InGameTimerMilliseconds { get; set; }
    public RunStatus Status { get; set; } = RunStatus.Recording;
    public List<RunSplit> Splits { get; set; } = new();
    public string? OriginalRecording { get; set; }
    public string? ConvertedRecording { get; set; }
    /// <summary>
    /// Vrai quand l'enregistrement original non compressÃ© a Ã©tÃ© supprimÃ©
    /// aprÃ¨s une conversion 720p30 rÃ©ussie et vÃ©rifiÃ©e (voir
    /// <see cref="OriginalRecordingCleanup"/>). Dans ce cas
    /// <see cref="OriginalRecording"/> est vidÃ© pour qu'aucune interface ne
    /// tente d'ouvrir le fichier disparu.
    /// </summary>
    public bool OriginalRecordingDeleted { get; set; }
    public DateTimeOffset? OriginalRecordingDeletedAt { get; set; }
    public string? MetadataFile { get; set; }
    public string? Notes { get; set; }

    // Envoi automatique de l'enregistrement compressÃ© pour validation.
    public SubmissionStatus SubmissionStatus { get; set; } = SubmissionStatus.NotSubmitted;
    public string? SubmissionId { get; set; }
    public string? SubmissionUrl { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public string? SubmissionSha256 { get; set; }
    public long? SubmissionSizeBytes { get; set; }
    public string? SubmissionError { get; set; }
    public DiscordNotificationStatus DiscordNotificationStatus { get; set; } =
        DiscordNotificationStatus.NotSent;
    public string? DiscordMessageId { get; set; }
    public DateTimeOffset? DiscordNotificationSentAt { get; set; }
    public string? DiscordNotificationError { get; set; }

    public TimeSpan? FinalTime => FinalTimeMilliseconds is null
        ? null
        : TimeSpan.FromMilliseconds(FinalTimeMilliseconds.Value);
}

public sealed class RunHistoryStore
{
    private readonly string _file;
    private readonly object _lock = new();
    private List<RunRecord> _records;

    public RunHistoryStore(string file)
    {
        _file = file;
        _records = JsonStore.Load<List<RunRecord>>(file) ?? new List<RunRecord>();
    }

    public IReadOnlyList<RunRecord> Records
    {
        get { lock (_lock) return _records.OrderByDescending(r => r.StartedAt).ToList(); }
    }

    public RunRecord Add(RunRecord record)
    {
        lock (_lock)
        {
            _records.Add(record);
            SaveLocked();
            return record;
        }
    }

    public void Update(RunRecord record)
    {
        lock (_lock)
        {
            var index = _records.FindIndex(r => r.Id == record.Id);
            if (index >= 0) _records[index] = record;
            else _records.Add(record);
            SaveLocked();
        }
    }

    public RunRecord? PersonalBest(string categoryId, string seed)
    {
        lock (_lock)
        {
            return _records
                .Where(r => r.Status is RunStatus.Finished or RunStatus.Stopped or RunStatus.GameClosed &&
                            r.FinalTimeMilliseconds is not null &&
                            r.CategoryId.Equals(categoryId, StringComparison.OrdinalIgnoreCase) &&
                            r.Seed == seed)
                .OrderBy(r => r.FinalTimeMilliseconds)
                .FirstOrDefault();
        }
    }

    public int RecoverInterruptedRuns()
    {
        lock (_lock)
        {
            var changed = 0;
            foreach (var record in _records.Where(r => r.Status == RunStatus.Recording))
            {
                record.Status = RunStatus.Interrupted;
                record.EndedAt ??= DateTimeOffset.Now;
                record.Notes = string.IsNullOrWhiteSpace(record.Notes)
                    ? "Run retrouvÃ©e interrompue au redÃ©marrage du launcher."
                    : record.Notes;
                changed++;
            }
            if (changed > 0) SaveLocked();
            return changed;
        }
    }

    /// <summary>
    /// Balayage au dÃ©marrage : supprime l'original non compressÃ© des runs dÃ©jÃ 
    /// converties et vÃ©rifiÃ©es dont l'original traÃ®ne encore, met Ã  jour
    /// l'historique et le persiste si quelque chose a changÃ©. Passer les jobs
    /// de <see cref="ConversionQueue"/> pour ne jamais toucher une conversion
    /// queued/running/failed. Voir <see cref="OriginalRecordingCleanup"/>.
    /// </summary>
    public IReadOnlyList<OriginalCleanupResult> CleanupConvertedOriginals(
        IEnumerable<ConversionJob>? conversionJobs = null)
    {
        lock (_lock)
        {
            var results = OriginalRecordingCleanup.CleanupConvertedOriginals(_records, conversionJobs);
            if (results.Any(r => r.HistoryChanged)) SaveLocked();
            return results;
        }
    }

    private void SaveLocked() => JsonStore.Save(_file, _records);
}

public sealed class RunSession
{
    private readonly Func<DateTimeOffset> _clock;

    public RunSession(RunRecord record, Func<DateTimeOffset>? clock = null)
    {
        Record = record;
        _clock = clock ?? (() => DateTimeOffset.Now);
        Record.StartedAt = _clock();
        Record.Status = RunStatus.Recording;
    }

    public RunRecord Record { get; }
    public bool IsActive => Record.Status == RunStatus.Recording;
    public TimeSpan Elapsed => (Record.EndedAt ?? _clock()) - Record.StartedAt;

    /// <summary>Temps officiel rapportÃ© par le timer HUD en jeu.</summary>
    public void ReportInGameTimer(long? elapsedMilliseconds)
    {
        if (elapsedMilliseconds is null or < 0) return;
        Record.InGameTimerMilliseconds = Math.Max(
            Record.InGameTimerMilliseconds ?? 0, elapsedMilliseconds.Value);
        if (!IsActive && Record.InGameTimerMilliseconds > 0)
            Record.FinalTimeMilliseconds = Record.InGameTimerMilliseconds;
    }

    public RunRecord Finish(long? reportedElapsedMilliseconds = null) =>
        Complete(RunStatus.Finished, reportedElapsedMilliseconds);

    public RunRecord Abandon(long? reportedElapsedMilliseconds = null) =>
        Complete(RunStatus.Abandoned, reportedElapsedMilliseconds);

    public RunRecord ClassifyGameExit(int exitCode)
    {
        if (!IsActive) return Record;
        return Complete(exitCode == 0 ? RunStatus.GameClosed : RunStatus.Crashed,
            Record.InGameTimerMilliseconds);
    }

    public RunRecord Stop(long? reportedElapsedMilliseconds = null) =>
        Complete(RunStatus.Stopped, reportedElapsedMilliseconds);

    private RunRecord Complete(RunStatus status, long? reportedElapsedMilliseconds = null)
    {
        if (!IsActive) return Record;
        var now = _clock();
        Record.EndedAt = now;
        Record.Status = status;
        if (reportedElapsedMilliseconds is >= 0)
            ReportInGameTimer(reportedElapsedMilliseconds);
        // Le temps officiel est celui du timer en jeu, jamais la durÃ©e vidÃ©o
        // ni le temps mural du launcher quand le timer a rapportÃ© une valeur.
        Record.FinalTimeMilliseconds = Record.InGameTimerMilliseconds is > 0
            ? Record.InGameTimerMilliseconds
            : Math.Max(0, (long)(now - Record.StartedAt).TotalMilliseconds);
        return Record;
    }

    private void EnsureActive()
    {
        if (!IsActive) throw new InvalidOperationException("Aucune run active.");
    }

    public static string FormatTime(TimeSpan time) =>
        time.TotalHours >= 1
            ? time.ToString(@"h\:mm\:ss\.fff")
            : time.ToString(@"m\:ss\.fff");
}
