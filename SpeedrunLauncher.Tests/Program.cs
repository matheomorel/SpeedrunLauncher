using System.IO.Compression;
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
    var split = session.AddSplit("Nether");
    Check("split chronométré", split.ElapsedMilliseconds == 120000);
    now = now.AddMinutes(8);
    session.Finish();
    history.Update(record);
    Check("temps final", record.FinalTimeMilliseconds == 600000);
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
    var config = SignalProtocol.BuildModConfig("123", 9999, "tok", "r1", "any-set-seed", "Speedrun-test");
    Check("config mod v2", config.Contains("signal-version=2") && config.Contains("world-name=Speedrun-test"));

    // FFmpeg args / file de conversion
    var capture = FfmpegArguments.Capture(new RecordingSettings { Fps = 60 }, "out.mp4");
    Check("capture desktop 60fps", capture.Contains("desktop") && capture.Contains("60"));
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

    Console.WriteLine($"\n{passed} tests réussis, {failures.Count} échec(s).");
    return failures.Count == 0 ? 0 : 1;
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { }
}
