using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using SpeedrunLauncher.Core;

var failures = new List<string>();
var passed = 0;

void Check(string name, bool condition)
{
    if (condition) { passed++; Console.WriteLine($"PASS {name}"); }
    else { failures.Add(name); Console.WriteLine($"FAIL {name}"); }
}

void Throws(string name, Action action)
{
    try { action(); Check(name, false); }
    catch { Check(name, true); }
}

var root = Path.Combine(Path.GetTempPath(), "speedrunlauncher-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    // Validation
    Check("username valide", Validation.IsValidUsername("Mathéo_83".Replace("é", "e")));
    Check("username trop long refusé", !Validation.IsValidUsername("12345678901234567"));
    Check("username espace refusé", !Validation.IsValidUsername("a b"));
    Check("seed valide", Validation.IsValidSeed("3970080857894574269"));
    Check("seed invalide", !Validation.IsValidSeed("abc"));
    Check("webhook discord valide", Validation.IsDiscordWebhook("https://discord.com/api/webhooks/123/abc"));
    Check("webhook autre domaine refusé", !Validation.IsDiscordWebhook("https://example.com/api/webhooks/123/abc"));

    // Settings / catégories
    var settings = new LauncherSettings { MaximumRamMb = 999999, MinimumRamMb = 999999, Recording = new RecordingSettings { Fps = 999 } }.Normalized();
    Check("RAM clampée", settings.MaximumRamMb == 32768 && settings.MinimumRamMb <= settings.MaximumRamMb);
    Check("FPS clampé", settings.Recording.Fps == 240);
    var evt = new EventConfig
    {
        Categories = new List<CategoryDefinition>
        {
            new() { Id = "any-set-seed", Name = "Any% Set Seed", Seed = "123" },
            new() { Id = "any-random", Name = "Any% Random Seed", Seed = "456" },
            new() { Id = "any-set-seed", Name = "Doublon", Seed = "789" }
        }
    }.Normalized();
    Check("catégories dédupliquées", evt.Categories.Count == 2);
    Check("sélection catégorie", evt.SelectCategory("any-random").Seed == "456");
    Check("catégorie inconnue = première", evt.SelectCategory("nope").Id == "any-set-seed");

    // Instance isolée
    var paths = new LauncherPaths(Path.Combine(root, "data"));
    Check("instance isolée par défaut", paths.InstanceDirectory.Contains(Path.Combine("instance", ".minecraft")));
    var customPaths = new LauncherPaths(Path.Combine(root, "data"), Path.Combine(root, "custom-instance"));
    Check("instance personnalisée", customPaths.InstanceDirectory.EndsWith("custom-instance"));

    // Manifeste strict
    var pack = Path.Combine(root, "pack");
    var instanceMods = Path.Combine(root, "instance", "mods");
    Directory.CreateDirectory(pack);
    File.WriteAllText(Path.Combine(pack, "a.jar"), "mod-a");
    File.WriteAllText(Path.Combine(pack, "b.jar"), "mod-b");
    var manifest = ModPack.CreateManifestFromPackDirectory(pack, "26.3", "0.20.1", ["a.jar", "b.jar"]);
    var manifestFile = Path.Combine(pack, "manifest.json");
    ModPack.SaveManifest(manifestFile, manifest);
    ModPack.InstallAndVerifyStrict(pack, manifestFile, instanceMods);
    Check("manifeste strict installe les mods", File.Exists(Path.Combine(instanceMods, "a.jar")));
    File.WriteAllText(Path.Combine(instanceMods, "evil.jar"), "evil");
    Throws("mod non autorisé bloqué", () => ModPack.InstallAndVerifyStrict(pack, manifestFile, instanceMods));
    File.Delete(Path.Combine(instanceMods, "evil.jar"));
    File.WriteAllText(Path.Combine(instanceMods, "a.jar"), "modifié");
    ModPack.InstallAndVerifyStrict(pack, manifestFile, instanceMods);
    Check("mod modifié réparé depuis le pack", File.ReadAllText(Path.Combine(instanceMods, "a.jar")) == "mod-a");
    Throws("manifeste traversal refusé", () => ModPack.ValidateManifest(new ModManifest
    {
        Mods = [new ModManifestEntry { File = "../evil.jar", Sha256 = new string('a', 64) }]
    }));

    // Historique / PB / splits / reprise
    var now = new DateTimeOffset(2026, 12, 16, 22, 0, 0, TimeSpan.Zero);
    var history = new RunHistoryStore(Path.Combine(root, "history.json"));
    var record = new RunRecord { Username = "Test", CategoryId = "any-set-seed", Seed = "123" };
    var session = new RunSession(record, () => now);
    history.Add(record);
    now = now.AddMinutes(2);
    session.ReportInGameTimer(110000);
    Check("timer en jeu rapporté", record.InGameTimerMilliseconds == 110000);
    now = now.AddMinutes(8);
    session.ReportInGameTimer(600000);
    session.Stop();
    history.Update(record);
    Check("temps final = timer en jeu, pas temps mural/vidéo", record.FinalTimeMilliseconds == 600000);
    Check("API d'envoi intégrée par défaut", new EventConfig().Normalized().SubmissionApiUrl == EventConfig.DefaultSubmissionApiUrl);
    Check("envoi manuel forcé dans les réglages", !new LauncherSettings { AutoSubmitFinishedRuns = true }.Normalized().AutoSubmitFinishedRuns);
    Check("PB retrouvé", history.PersonalBest("any-set-seed", "123")?.Id == record.Id);
    var interrupted = new RunRecord { Username = "Test", CategoryId = "any-set-seed", Seed = "123", Status = RunStatus.Recording };
    history.Add(interrupted);
    Check("reprise run interrompue", history.RecoverInterruptedRuns() == 1 && interrupted.Status == RunStatus.Interrupted);
    var crashRecord = new RunRecord();
    var crashSession = new RunSession(crashRecord, () => now);
    crashSession.ClassifyGameExit(1);
    Check("crash classifié", crashRecord.Status == RunStatus.Crashed);
    var closedRecord = new RunRecord();
    new RunSession(closedRecord, () => now).ClassifyGameExit(0);
    Check("fermeture propre classifiée", closedRecord.Status == RunStatus.GameClosed);

    // Signal v1/v2
    Check("signal v1 token seul",
        SignalProtocol.TryParse("tok", null, "tok", out var v1) && v1.Event == RunSignalEvent.Start);
    Check("signal mauvais token refusé",
        !SignalProtocol.TryParse("bad", "event=start", "tok", out _));
    Check("signal v2 finish",
        SignalProtocol.TryParse("tok", "event=finish;run-id=r1;category=any-set-seed;seed=123;elapsed-ms=4567", "tok", out var v2) &&
        v2.Event == RunSignalEvent.Finish && v2.ElapsedMilliseconds == 4567 && v2.RunId == "r1");
    Check("signal timer en jeu",
        SignalProtocol.TryParse("tok", "event=timer;elapsed-ms=123456", "tok", out var timerSignal) &&
        timerSignal.Event == RunSignalEvent.Timer && timerSignal.ElapsedMilliseconds == 123456);
    Check("signal stop timer en jeu",
        SignalProtocol.TryParse("tok", "event=stop;elapsed-ms=654321", "tok", out var stopSignal) &&
        stopSignal.Event == RunSignalEvent.Stop && stopSignal.ElapsedMilliseconds == 654321);
    var config = SignalProtocol.BuildModConfig("123", 9999, "tok", "r1", "any-set-seed", "Speedrun-test");
    Check("config mod v2", config.Contains("signal-version=2") && config.Contains("world-name=Speedrun-test"));

    // FFmpeg args / file de conversion
    var capture = FfmpegArguments.Capture(
        new RecordingSettings { Fps = 60, CaptureMode = "desktop" }, "out.mp4");
    Check("capture desktop explicite 60fps", capture.Contains("desktop") && capture.Contains("60"));
    Check("capture par défaut = fenêtre", new RecordingSettings().CaptureMode == "window");
    var windowCapture = FfmpegArguments.Capture(
        new RecordingSettings { CaptureMode = "window", WindowTitle = "Minecraft", AudioDevice = "Micro" }, "out.mp4");
    Check("capture fenêtre + audio", windowCapture.Contains("title=Minecraft") && windowCapture.Contains("audio=Micro"));
    var convert = FfmpegArguments.Convert(new RecordingSettings(), "in.mp4", "out.mp4");
    Check("conversion 720p30", convert.Any(a => a.Contains("scale=1280:720,fps=30")));
    var queueFile = Path.Combine(root, "conversion-queue.json");
    var queue = new ConversionQueue(queueFile);
    var job = queue.Enqueue("run1", Path.Combine(root, "run_original.mp4"), new RecordingSettings());
    Check("conversion en file", job.Status == "queued" && job.OutputFile.EndsWith("_720p30.mp4"));
    queue.Mark("run1", "running");
    var recoveredQueue = new ConversionQueue(queueFile);
    Check("conversion reprise après crash", recoveredQueue.NextQueued()?.RunId == "run1");

    // Skin resource pack
    var skin = Path.Combine(root, "skin.png");
    var png = new byte[64];
    byte[] signature = [137, 80, 78, 71, 13, 10, 26, 10];
    signature.CopyTo(png, 0);
    png[19] = 64; // width 64
    png[23] = 64; // height 64
    File.WriteAllBytes(skin, png);
    var instance = Path.Combine(root, "skin-instance");
    var packPath = SkinResourcePack.Install(skin, instance);
    Check("skin pack créé", File.Exists(packPath));
    using (var archive = ZipFile.OpenRead(packPath))
    {
        Check("skin pack contient la texture",
            archive.Entries.Any(e => e.FullName == "assets/minecraft/textures/entity/player/wide/steve.png"));
    }
    Check("skin pack activé dans options.txt",
        File.ReadAllText(Path.Combine(instance, "options.txt")).Contains("speedrunlauncher-skin.zip"));

    // Capture fenêtre Minecraft uniquement
    var exactTitle = "Minecraft 26.3 = \"run\" ";
    var exactCapture = FfmpegArguments.CaptureWindow(new RecordingSettings { Fps = 60 }, exactTitle, "out.mp4");
    Check("capture fenêtre titre exact conservé (espaces, =, guillemets)",
        exactCapture.Contains("title=" + exactTitle) && !exactCapture.Contains("desktop"));
    Throws("capture fenêtre sans titre = erreur, pas de bureau",
        () => FfmpegArguments.CaptureWindow(new RecordingSettings(), (string?)null, "out.mp4"));
    Throws("capture mode window sans titre = erreur, pas de bureau",
        () => FfmpegArguments.Capture(new RecordingSettings { CaptureMode = "window" }, "out.mp4"));
    Throws("titre avec caractère de contrôle refusé",
        () => FfmpegArguments.GdigrabWindowInput("Minecraft\n26.3"));
    var candidates = new List<WindowCandidate>
    {
        new("Chrono ISEN", 111),
        new("Minecraft 26.3", 222), // autre Minecraft déjà ouvert
        new("Fenêtre de démarrage", 333),
        new("Minecraft 26.3", 333)
    };
    Check("sélection fenêtre par PID du jeu lancé",
        MinecraftWindowSelection.SelectOrThrow(candidates, 333).Title == "Minecraft 26.3");
    Check("sélection sans fenêtre du PID = null",
        MinecraftWindowSelection.TrySelect(candidates, 999) is null);
    Throws("sélection introuvable = erreur claire",
        () => MinecraftWindowSelection.SelectOrThrow(candidates, 999));
    Check("erreur FFmpeg fenêtre introuvable détectée",
        FfmpegArguments.IsWindowNotFoundError("[gdigrab] Can't find window 'Minecraft 26.3', aborting."));
    Check("erreur FFmpeg autre non confondue",
        !FfmpegArguments.IsWindowNotFoundError("Conversion failed!"));

    // Suppression de l'original après conversion vérifiée
    var runsDir = Path.Combine(root, "runs-cleanup");
    Directory.CreateDirectory(runsDir);
    RunRecord MakeRecord(string name, bool withConverted, long convertedSize = 10)
    {
        var original = Path.Combine(runsDir, name + ".mp4");
        File.WriteAllText(original, "original-non-compresse");
        string? converted = null;
        if (withConverted)
        {
            converted = Path.Combine(runsDir, name + "_720p30.mp4");
            File.WriteAllBytes(converted, new byte[convertedSize]);
        }
        return new RunRecord
        {
            Username = "Test", Status = RunStatus.Finished,
            OriginalRecording = original, ConvertedRecording = converted
        };
    }

    var doneRecord = MakeRecord("done", withConverted: true);
    var doneOriginal = doneRecord.OriginalRecording!;
    var doneResult = OriginalRecordingCleanup.TryDeleteOriginalAfterConversion(doneRecord);
    Check("original supprimé après conversion vérifiée",
        doneResult.Outcome == OriginalCleanupOutcome.Deleted && !File.Exists(doneOriginal) &&
        File.Exists(doneRecord.ConvertedRecording));
    Check("historique marqué original supprimé",
        doneRecord.OriginalRecording is null && doneRecord.OriginalRecordingDeleted &&
        doneRecord.OriginalRecordingDeletedAt is not null);
    Check("seconde suppression = déjà supprimé",
        OriginalRecordingCleanup.TryDeleteOriginalAfterConversion(doneRecord).Outcome ==
        OriginalCleanupOutcome.AlreadyDeleted);

    var noConversion = MakeRecord("noconv", withConverted: false);
    Check("sans conversion, original conservé",
        OriginalRecordingCleanup.TryDeleteOriginalAfterConversion(noConversion).Outcome ==
        OriginalCleanupOutcome.NotConverted && File.Exists(noConversion.OriginalRecording));

    var emptyConverted = MakeRecord("empty", withConverted: true, convertedSize: 0);
    Check("converti vide, original conservé",
        OriginalRecordingCleanup.TryDeleteOriginalAfterConversion(emptyConverted).Outcome ==
        OriginalCleanupOutcome.ConvertedMissingOrEmpty && File.Exists(emptyConverted.OriginalRecording));

    var failedRecord = MakeRecord("failed", withConverted: true);
    failedRecord.Status = RunStatus.ConversionFailed;
    Check("conversion en échec, original conservé",
        OriginalRecordingCleanup.TryDeleteOriginalAfterConversion(failedRecord).Outcome ==
        OriginalCleanupOutcome.ConversionNotFinished && File.Exists(failedRecord.OriginalRecording));

    var sameFile = MakeRecord("same", withConverted: true);
    sameFile.ConvertedRecording = sameFile.OriginalRecording;
    Check("original = converti, suppression refusée",
        OriginalRecordingCleanup.TryDeleteOriginalAfterConversion(sameFile).Outcome ==
        OriginalCleanupOutcome.SameFileAsConverted && File.Exists(sameFile.OriginalRecording));

    // Balayage de l'existant : déjà converti + original encore présent,
    // bloqué si un job queued/failed existe pour la run.
    var sweepHistory = new RunHistoryStore(Path.Combine(root, "history-sweep.json"));
    var alreadyConverted = MakeRecord("already", withConverted: true);
    var blockedByJob = MakeRecord("blocked", withConverted: true);
    sweepHistory.Add(alreadyConverted);
    sweepHistory.Add(blockedByJob);
    var sweepResults = sweepHistory.CleanupConvertedOriginals(
    [
        new ConversionJob { RunId = alreadyConverted.Id, Status = "done" },
        new ConversionJob { RunId = blockedByJob.Id, Status = "failed" }
    ]);
    Check("balayage supprime l'original déjà converti",
        sweepResults.Any(r => r.RunId == alreadyConverted.Id && r.Outcome == OriginalCleanupOutcome.Deleted));
    Check("balayage bloqué par job en échec",
        File.Exists(blockedByJob.OriginalRecording) && !blockedByJob.OriginalRecordingDeleted);
    var reloadedHistory = new RunHistoryStore(Path.Combine(root, "history-sweep.json"));
    Check("balayage persisté dans history.json",
        reloadedHistory.Records.Single(r => r.Id == alreadyConverted.Id).OriginalRecordingDeleted);

    // Pack chiffré .pack
    var packSource = Path.Combine(root, "pack-source");
    Directory.CreateDirectory(packSource);
    File.WriteAllText(Path.Combine(packSource, "menu.jar"), "JAR-EN-CLAIR-MENU-0123456789");
    File.WriteAllText(Path.Combine(packSource, "timer.jar"), "JAR-EN-CLAIR-TIMER-0123456789");
    var packKey = PackKey.Generate();
    var packFile = Path.Combine(root, "mods.pack");
    var packManifest = EncryptedModPack.Create(
        packFile, packSource, ["menu.jar", "timer.jar"], "26.3", "0.20.1", packKey);
    Check("pack chiffré créé avec manifeste", File.Exists(packFile) && packManifest.Mods.Count == 2);
    var packBytes = File.ReadAllBytes(packFile);
    Check("aucun jar en clair dans le .pack",
        !System.Text.Encoding.ASCII.GetString(packBytes).Contains("JAR-EN-CLAIR"));
    Check("en-tête pack sans nom de jar",
        EncryptedModPack.InspectHeader(packFile).Cipher == "AES-256-GCM" &&
        !File.ReadAllText(packFile).Contains("menu.jar"));
    Check("vérification pack sans écriture",
        EncryptedModPack.Verify(packFile, packKey).Mods.Count == 2);

    var encryptedInstanceMods = Path.Combine(root, "encrypted-instance", "mods");
    Directory.CreateDirectory(encryptedInstanceMods);
    File.WriteAllText(Path.Combine(encryptedInstanceMods, "evil.jar"), "evil");
    var installedManifest = EncryptedModPack.InstallToInstance(packFile, packKey, encryptedInstanceMods);
    Check("dépaquetage vers instance + jar étranger retiré",
        File.ReadAllText(Path.Combine(encryptedInstanceMods, "menu.jar")).Contains("JAR-EN-CLAIR-MENU") &&
        !File.Exists(Path.Combine(encryptedInstanceMods, "evil.jar")));
    Check("nettoyage jars après session",
        EncryptedModPack.CleanupInstanceMods(encryptedInstanceMods, installedManifest) == 2 &&
        !Directory.EnumerateFiles(encryptedInstanceMods, "*.jar").Any());

    File.WriteAllText(Path.Combine(encryptedInstanceMods, "leftover.jar"), "reste de crash");
    Throws("mauvaise clé refusée", () =>
        EncryptedModPack.InstallToInstance(packFile, PackKey.Generate(), encryptedInstanceMods));
    Check("mauvaise clé : instance inchangée, aucun jar partiel",
        File.Exists(Path.Combine(encryptedInstanceMods, "leftover.jar")) &&
        !File.Exists(Path.Combine(encryptedInstanceMods, "menu.jar")));
    Check("nettoyage complet sans manifeste (reste de crash)",
        EncryptedModPack.CleanupInstanceMods(encryptedInstanceMods) == 1);

    var tamperedFile = Path.Combine(root, "tampered.pack");
    var tampered = File.ReadAllBytes(packFile);
    tampered[^1] ^= 0xFF;
    File.WriteAllBytes(tamperedFile, tampered);
    Throws("pack altéré refusé (GCM)", () => EncryptedModPack.Verify(tamperedFile, packKey));
    Throws("clé de mauvaise longueur refusée",
        () => EncryptedModPack.Verify(packFile, new byte[16]));

    var passphrasePack = Path.Combine(root, "passphrase.pack");
    EncryptedModPack.CreateWithPassphrase(
        passphrasePack, packSource, ["menu.jar", "timer.jar"], "26.3", "0.20.1",
        "phrase-evenement-test", iterations: 100_000);
    Check("pack phrase secrète : en-tête PBKDF2",
        EncryptedModPack.InspectHeader(passphrasePack).Kdf == "PBKDF2-SHA256");
    Check("pack phrase secrète : dépaquetage",
        EncryptedModPack.InstallToInstanceWithPassphrase(
            passphrasePack, "phrase-evenement-test", encryptedInstanceMods).Mods.Count == 2 &&
        File.Exists(Path.Combine(encryptedInstanceMods, "timer.jar")));
    Throws("mauvaise phrase secrète refusée", () =>
        EncryptedModPack.VerifyWithPassphrase(passphrasePack, "mauvaise-phrase"));
    EncryptedModPack.CleanupInstanceMods(encryptedInstanceMods);

    // Envoi automatique des enregistrements + notification Discord
    Check("API envoi HTTPS valide", Validation.IsValidSubmissionApiUrl("https://chrono.example.fr"));
    Check("API envoi HTTP localhost valide", Validation.IsValidSubmissionApiUrl("http://localhost:8787"));
    Check("API envoi HTTP distant refusée", !Validation.IsValidSubmissionApiUrl("http://chrono.example.fr"));
    Check("API envoi avec identifiants refusée",
        !Validation.IsValidSubmissionApiUrl("https://user:pass@chrono.example.fr"));

    var submissionVideo = Path.Combine(root, "submission_720p30.mp4");
    var submissionBytes = Encoding.ASCII.GetBytes("0123456789");
    File.WriteAllBytes(submissionVideo, submissionBytes);
    var submissionRecord = new RunRecord
    {
        Username = "Matheo_83",
        CategoryId = "any-set-seed",
        CategoryName = "Any% Set Seed",
        Seed = "3970080857894574269",
        MinecraftVersion = "26.3",
        StartedAt = now.AddMinutes(-10),
        EndedAt = now,
        FinalTimeMilliseconds = 999999,
        InGameTimerMilliseconds = 600000,
        Status = RunStatus.GameClosed,
        ConvertedRecording = submissionVideo
    };
    var submissionQueueFile = Path.Combine(root, "submission-queue.json");
    var submissionQueue = new SubmissionQueue(submissionQueueFile);
    var submissionJob = submissionQueue.Enqueue(submissionRecord);
    submissionJob.Status = "uploading";
    submissionQueue.Update(submissionJob);
    var recoveredSubmissionQueue = new SubmissionQueue(submissionQueueFile);
    Check("envoi interrompu remis en file au redémarrage",
        recoveredSubmissionQueue.Find(submissionRecord.Id)?.Status == "queued");
    submissionQueue = recoveredSubmissionQueue;
    submissionJob = submissionQueue.Find(submissionRecord.Id)!;

    var fakeHandler = new FakeSubmissionHandler { FailFirstPartOnce = true };
    using var submissionHttp = new HttpClient(fakeHandler) { Timeout = Timeout.InfiniteTimeSpan };
    var submissionService = new RecordingSubmissionService(
        submissionHttp,
        submissionQueue,
        new SubmissionClientOptions
        {
            MaxAttemptsPerRequest = 3,
            DelayAsync = (_, _) => Task.CompletedTask
        });
    var progressValues = new List<SubmissionProgress>();
    var outcome = await submissionService.ProcessAsync(
        submissionRecord,
        submissionJob,
        "https://api.example.test",
        "code-participant-test",
        "https://discord.com/api/webhooks/123/abc",
        new SyncProgress(progressValues.Add));
    Check("envoi manuel complet jusqu'à Discord", outcome.FullyDelivered);
    Check("vidéo envoyée en parties dans l'ordre",
        fakeHandler.StoredBytes().SequenceEqual(submissionBytes));
    Check("partie en échec temporaire réessayée", fakeHandler.PartAttempts[1] == 2);
    Check("code participant envoyé seulement à l'API",
        fakeHandler.ApiAuthorization == "Bearer code-participant-test" &&
        fakeHandler.StorageAuthorizationSeen == false);
    Check("clé d'idempotence run + hash",
        fakeHandler.IdempotencyKey is not null &&
        fakeHandler.IdempotencyKey.StartsWith(submissionRecord.Id + ":") &&
        fakeHandler.IdempotencyKey.Length == submissionRecord.Id.Length + 1 + 64);
    Check("historique marqué envoyé avec lien",
        submissionRecord.SubmissionStatus == SubmissionStatus.Submitted &&
        submissionRecord.SubmissionUrl == "https://videos.example.test/watch/sub-1" &&
        submissionRecord.DiscordNotificationStatus == DiscordNotificationStatus.Sent &&
        submissionRecord.DiscordMessageId == "discord-message-1");
    Check("message Discord contient lien, personne et temps",
        fakeHandler.DiscordPayload is not null &&
        fakeHandler.DiscordPayload.Contains("https://videos.example.test/watch/sub-1") &&
        fakeHandler.DiscordPayload.Contains("Matheo\\\\_83") &&
        fakeHandler.DiscordPayload.Contains("10:00.000") &&
        fakeHandler.DiscordPayload.Contains("allowed_mentions"));
    Check("progression d'envoi rapportée",
        progressValues.Count > 0 && progressValues.Last().Percent == 100);

    var partAttemptsAfterSuccess = fakeHandler.PartAttempts.Values.Sum();
    var discordAttemptsAfterSuccess = fakeHandler.DiscordAttempts;
    var secondOutcome = await submissionService.ProcessAsync(
        submissionRecord,
        submissionJob,
        "https://api.example.test",
        "code-participant-test",
        "https://discord.com/api/webhooks/123/abc");
    Check("second passage idempotent : aucun réupload, aucun doublon Discord",
        secondOutcome.FullyDelivered &&
        fakeHandler.PartAttempts.Values.Sum() == partAttemptsAfterSuccess &&
        fakeHandler.DiscordAttempts == discordAttemptsAfterSuccess);

    // Reprise : partie 1 déjà envoyée avant fermeture du launcher.
    var resumeRecord = new RunRecord
    {
        Username = "Resume",
        CategoryId = "any-set-seed",
        CategoryName = "Any% Set Seed",
        Seed = "123",
        StartedAt = now.AddMinutes(-10),
        EndedAt = now,
        FinalTimeMilliseconds = 600000,
        Status = RunStatus.Finished,
        ConvertedRecording = submissionVideo
    };
    var resumeQueue = new SubmissionQueue(Path.Combine(root, "submission-resume.json"));
    var resumeJob = resumeQueue.Enqueue(resumeRecord);
    resumeJob.CompletedParts.Add(new SubmissionPartReceipt
    {
        PartNumber = 1,
        ETag = "etag1",
        SizeBytes = 4
    });
    resumeQueue.Update(resumeJob);
    var resumeHandler = new FakeSubmissionHandler();
    using var resumeHttp = new HttpClient(resumeHandler) { Timeout = Timeout.InfiniteTimeSpan };
    var resumeService = new RecordingSubmissionService(
        resumeHttp, resumeQueue,
        new SubmissionClientOptions { DelayAsync = (_, _) => Task.CompletedTask });
    var resumeOutcome = await resumeService.ProcessAsync(
        resumeRecord, resumeJob, "https://api.example.test", "code-test",
        "https://discord.com/api/webhooks/123/abc");
    Check("reprise sans renvoyer les parties terminées",
        resumeOutcome.FullyDelivered && !resumeHandler.PartAttempts.ContainsKey(1) &&
        resumeHandler.PartAttempts.ContainsKey(2) && resumeHandler.PartAttempts.ContainsKey(3));

    // Discord échoue après upload : seul le message est réessayé.
    var discordRetryRecord = new RunRecord
    {
        Username = "DiscordRetry",
        CategoryId = "any-set-seed",
        CategoryName = "Any% Set Seed",
        Seed = "123",
        StartedAt = now.AddMinutes(-10),
        EndedAt = now,
        FinalTimeMilliseconds = 600000,
        Status = RunStatus.Finished,
        ConvertedRecording = submissionVideo
    };
    var discordRetryQueue = new SubmissionQueue(Path.Combine(root, "submission-discord-retry.json"));
    var discordRetryJob = discordRetryQueue.Enqueue(discordRetryRecord);
    var discordRetryHandler = new FakeSubmissionHandler { FailDiscord = true };
    using var discordRetryHttp = new HttpClient(discordRetryHandler)
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    var discordRetryService = new RecordingSubmissionService(
        discordRetryHttp, discordRetryQueue,
        new SubmissionClientOptions { DelayAsync = (_, _) => Task.CompletedTask });
    var discordFailedOutcome = await discordRetryService.ProcessAsync(
        discordRetryRecord, discordRetryJob, "https://api.example.test", "code-test",
        "https://discord.com/api/webhooks/123/abc");
    var uploadsBeforeDiscordRetry = discordRetryHandler.PartAttempts.Values.Sum();
    discordRetryHandler.FailDiscord = false;
    discordRetryJob.NextRetryAt = null;
    discordRetryQueue.Update(discordRetryJob);
    var discordRetriedOutcome = await discordRetryService.ProcessAsync(
        discordRetryRecord, discordRetryJob, "https://api.example.test", "code-test",
        "https://discord.com/api/webhooks/123/abc");
    Check("échec Discord après upload : message seul réessayé",
        discordFailedOutcome.DiscordError is not null &&
        discordRetriedOutcome.FullyDelivered &&
        discordRetryHandler.PartAttempts.Values.Sum() == uploadsBeforeDiscordRetry &&
        discordRetryHandler.DiscordAttempts == 2);

    // Bot Discord côté serveur : aucun webhook participant nécessaire.
    var botRecord = new RunRecord
    {
        Username = "BotServer",
        CategoryId = "any-set-seed",
        CategoryName = "Any% Set Seed",
        Seed = "123",
        StartedAt = now.AddMinutes(-10),
        EndedAt = now,
        FinalTimeMilliseconds = 600000,
        Status = RunStatus.Finished,
        ConvertedRecording = submissionVideo
    };
    var botQueue = new SubmissionQueue(Path.Combine(root, "submission-bot.json"));
    var botJob = botQueue.Enqueue(botRecord);
    var botHandler = new FakeSubmissionHandler { DiscordHandledByServer = true };
    using var botHttp = new HttpClient(botHandler) { Timeout = Timeout.InfiniteTimeSpan };
    var botService = new RecordingSubmissionService(
        botHttp, botQueue,
        new SubmissionClientOptions { DelayAsync = (_, _) => Task.CompletedTask });
    var botOutcome = await botService.ProcessAsync(
        botRecord, botJob, "https://api.example.test", "code-test", null);
    Check("bot Discord serveur : envoi sans webhook participant",
        botOutcome.FullyDelivered && botHandler.DiscordAttempts == 0 &&
        botRecord.DiscordNotificationStatus == DiscordNotificationStatus.Sent);

    Console.WriteLine($"\n{passed} tests réussis, {failures.Count} échec(s).");
    return failures.Count == 0 ? 0 : 1;
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { }
}

sealed class FakeSubmissionHandler : HttpMessageHandler
{
    public bool FailFirstPartOnce { get; set; }
    public bool FailDiscord { get; set; }
    public bool DiscordHandledByServer { get; set; }
    public string? ApiAuthorization { get; private set; }
    public string? IdempotencyKey { get; private set; }
    public bool StorageAuthorizationSeen { get; private set; }
    public string? DiscordPayload { get; private set; }
    public int DiscordAttempts { get; private set; }
    public Dictionary<int, int> PartAttempts { get; } = new();
    private readonly Dictionary<int, byte[]> _parts = new();

    public byte[] StoredBytes() =>
        _parts.OrderBy(p => p.Key).SelectMany(p => p.Value).ToArray();

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (uri.Host == "api.example.test" && uri.AbsolutePath == "/v1/submissions")
        {
            ApiAuthorization = request.Headers.Authorization?.ToString();
            IdempotencyKey = request.Headers.TryGetValues("Idempotency-Key", out var values)
                ? values.FirstOrDefault()
                : null;
            return Json("""
                {
                  "submissionId": "sub-1",
                  "uploadId": "upload-1",
                  "status": "uploading",
                  "partSizeBytes": 4,
                  "parts": [
                    { "partNumber": 1, "uploadUrl": "https://storage.example.test/part1" },
                    { "partNumber": 2, "uploadUrl": "https://storage.example.test/part2" },
                    { "partNumber": 3, "uploadUrl": "https://storage.example.test/part3" }
                  ],
                  "completedParts": []
                }
                """);
        }
        if (uri.Host == "api.example.test" &&
            uri.AbsolutePath == "/v1/submissions/sub-1/complete")
        {
            return Json(
                "{\"submissionId\":\"sub-1\",\"status\":\"submitted\"," +
                "\"viewUrl\":\"https://videos.example.test/watch/sub-1\"," +
                "\"submittedAt\":\"2026-12-17T08:00:00+01:00\"," +
                "\"discordHandledByServer\":" +
                (DiscordHandledByServer ? "true" : "false") +
                ",\"discordStatus\":\"pending\",\"discordMessageId\":null}");
        }
        if (uri.Host == "storage.example.test")
        {
            StorageAuthorizationSeen |= request.Headers.Authorization is not null;
            var partNumber = int.Parse(uri.AbsolutePath.Replace("/part", ""));
            PartAttempts[partNumber] = PartAttempts.GetValueOrDefault(partNumber) + 1;
            if (FailFirstPartOnce && partNumber == 1 && PartAttempts[partNumber] == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            _parts[partNumber] = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.ETag = new EntityTagHeaderValue($"\"etag{partNumber}\"");
            return response;
        }
        if (uri.Host == "discord.com")
        {
            DiscordAttempts++;
            DiscordPayload = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (FailDiscord)
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            return Json("""{ "id": "discord-message-1" }""");
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };
}

sealed class SyncProgress(Action<SubmissionProgress> callback) : IProgress<SubmissionProgress>
{
    public void Report(SubmissionProgress value) => callback(value);
}
