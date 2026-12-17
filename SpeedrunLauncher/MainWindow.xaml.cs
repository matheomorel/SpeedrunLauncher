using Microsoft.Win32;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.ModLoaders.FabricMC;
using CmlLib.Core.ProcessBuilder;
using SpeedrunLauncher.Core;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SpeedrunLauncher;

public partial class MainWindow : Window
{
    private const string MinecraftVersion = "26.3";
    private const string FabricLoaderVersion = "0.20.1";
    private const string FabricProfileId = "fabric-loader-0.20.1-26.3";
    private const string MenuModFileName = "speedrunlauncher-menu-1.0.0.jar";
    private const string TimerModFileName = "timer-for-speedruns-v1.4.4.jar";
    private const string TimerModSha1 = "4480E8E8AF45C39645AE4EB6AB03F21D547FAF9F";
    private static readonly HttpClient FabricHttpClient = new();

    private readonly string _dataDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "SpeedrunLauncher");
    private LauncherPaths _paths;
    private LauncherSettings _settings = new();
    private EventConfig _eventConfig = new();
    private RunHistoryStore _history;
    private ConversionQueue _conversionQueue;
    private SubmissionQueue _submissionQueue;
    private readonly SemaphoreSlim _conversionLock = new(1, 1);
    private readonly SemaphoreSlim _submissionLock = new(1, 1);
    private readonly HttpClient _submissionHttpClient = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private readonly Dictionary<string, SubmissionProgress> _submissionProgress = new();
    private readonly CancellationTokenSource _submissionCancellation = new();
    private bool _submissionRetryScheduled;

    private Process? _recorder;
    private Task? _recorderProgressTask;
    private Task<string>? _recorderErrorTask;
    private Process? _minecraftProcess;
    private Task? _minecraftStandardOutputCapture;
    private Task? _minecraftStandardErrorCapture;
    private string? _minecraftStandardOutputPath;
    private string? _minecraftStandardErrorPath;
    private TcpListener? _runSignalListener;
    private CancellationTokenSource? _runSignalCancellation;
    private string? _runSignalToken;
    private string? _pendingRunId;
    private string? _pendingWorldName;
    private CategoryDefinition? _pendingCategory;
    private RunSession? _session;
    private string? _skinPath;
    private string? _originalRecording;
    private bool _runActive;
    private bool _gameSessionActive;
    private bool _launchInProgress;
    private bool _eventConfigurationError;
    private byte[]? _packKey;
    private ModManifest? _packManifest;
    private bool _instanceModsInstalled;
    // Entropie DPAPI (pas un secret) : lie le blob pack-key.dpapi à cet usage.
    private static readonly byte[] PackKeyEntropy = Encoding.UTF8.GetBytes("ChronoISEN.PackKey.v1");
    private static readonly byte[] SubmissionCodeEntropy =
        Encoding.UTF8.GetBytes("ChronoISEN.SubmissionCode.v1");

    public MainWindow()
    {
        InitializeComponent();
        Directory.CreateDirectory(_dataDirectory);
        _settings = LoadSettings();
        _paths = new LauncherPaths(_dataDirectory, _settings.InstanceDirectory);
        _paths.EnsureCreated();
        _history = new RunHistoryStore(_paths.HistoryFile);
        _conversionQueue = new ConversionQueue(Path.Combine(_dataDirectory, "conversion-queue.json"));
        _submissionQueue = new SubmissionQueue(_paths.SubmissionQueueFile);
        var recovered = _history.RecoverInterruptedRuns();
        // Balayages de démarrage : jars en clair restés dans l'instance après un
        // crash ou une fermeture brutale, et originaux déjà convertis dont la
        // suppression avait échoué (les jobs queued/running/failed protègent
        // leur original, voir OriginalRecordingCleanup).
        TryCleanupInstanceMods(allJars: true);
        try { _history.CleanupConvertedOriginals(_conversionQueue.Jobs); }
        catch { /* nouvel essai après le traitement de la file de conversion */ }
        LoadProfile();
        LoadEvent();
        ApplySettingsToUi();
        ApplySubmissionConfigToUi();
        RefreshHistoryText();
        RefreshAttempts();
        CheckIntegrity();
        if (recovered > 0)
            StatusText.Text = $"{recovered} run(s) interrompue(s) récupérée(s) dans l'historique";
        _ = ProcessConversionQueueAsync();
        _ = ProcessSubmissionQueueAsync();
    }

    private LauncherSettings LoadSettings()
    {
        try
        {
            return (JsonStore.Load<LauncherSettings>(Path.Combine(_dataDirectory, "settings.json"))
                    ?? new LauncherSettings()).Normalized();
        }
        catch
        {
            return new LauncherSettings().Normalized();
        }
    }

    private void ApplySettingsToUi()
    {
        RamBox.Text = _settings.MaximumRamMb.ToString(CultureInfo.InvariantCulture);
        ResolutionBox.Text = $"{_settings.ScreenWidth}x{_settings.ScreenHeight}";
        FpsBox.Text = _settings.Recording.Fps.ToString(CultureInfo.InvariantCulture);
    }

    private bool TryReadSettingsFromUi(out string error)
    {
        error = "";
        if (!int.TryParse(RamBox.Text.Trim(), out var ram) || ram < 1024)
        {
            error = "La RAM doit être un nombre de Mo supérieur ou égal à 1024.";
            return false;
        }
        var resolution = ResolutionBox.Text.Trim().ToLowerInvariant().Split('x');
        if (resolution.Length != 2 ||
            !int.TryParse(resolution[0], out var width) ||
            !int.TryParse(resolution[1], out var height) ||
            width < 640 || height < 360)
        {
            error = "La résolution doit être au format 1280x720.";
            return false;
        }
        if (!int.TryParse(FpsBox.Text.Trim(), out var fps) || fps is < 15 or > 240)
        {
            error = "Les FPS de capture doivent être entre 15 et 240.";
            return false;
        }
        _settings.MaximumRamMb = ram;
        _settings.MinimumRamMb = Math.Min(_settings.MinimumRamMb, ram);
        _settings.ScreenWidth = width;
        _settings.ScreenHeight = height;
        _settings.Recording.Fps = fps;
        _settings.AutoSubmitFinishedRuns = false;
        _settings.SelectedCategoryId = SelectedCategory().Id;
        _settings.Normalized();
        JsonStore.Save(_paths.SettingsFile, _settings);
        return true;
    }

    private CategoryDefinition SelectedCategory() =>
        CategoryBox.SelectedItem as CategoryDefinition ?? _eventConfig.SelectCategory(_settings.SelectedCategoryId);

    private void CategoryBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CategoryBox.SelectedItem is not CategoryDefinition category) return;
        VersionValue.Text = category.MinecraftVersion;
        SeedValue.Text = category.Seed;
        _settings.SelectedCategoryId = category.Id;
        RefreshHistoryText();
    }

    private void ImportSkin_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choisir un skin Minecraft",
            Filter = "Images PNG (*.png)|*.png",
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            Validation.ValidateSkinPng(dialog.FileName);
            File.Copy(dialog.FileName, _paths.SkinFile, true);
            _skinPath = _paths.SkinFile;
            SkinResourcePack.Install(_skinPath, _paths.InstanceDirectory);
            ShowSkinPreview(_skinPath);
            SkinStatus.Text = $"Skin importé et appliqué à l'instance : {Path.GetFileName(dialog.FileName)}";
            StatusText.Text = "Skin prêt · profil à enregistrer";
            SaveProfile();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Importation du skin",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void SyncSkin_Click(object sender, RoutedEventArgs e)
    {
        SyncSkinButton.IsEnabled = false;
        try
        {
            await SynchronizeSkinAsync(UsernameBox.Text.Trim(), showErrors: true);
        }
        finally
        {
            SyncSkinButton.IsEnabled = true;
        }
    }

    private async Task<bool> SynchronizeSkinAsync(string username, bool showErrors)
    {
        try
        {
            SkinStatus.Text = $"Synchronisation du skin de {username}...";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var png = await MinecraftSkinSync.DownloadSkinPngAsync(
                FabricHttpClient, username, timeout.Token);
            var temp = _paths.SkinFile + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllBytesAsync(temp, png, timeout.Token);
                Validation.ValidateSkinPng(temp);
                File.Move(temp, _paths.SkinFile, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
            _skinPath = _paths.SkinFile;
            SkinResourcePack.Install(_skinPath, _paths.InstanceDirectory);
            ShowSkinPreview(_skinPath);
            SkinStatus.Text = $"Skin synchronisé depuis le pseudo {username}";
            StatusText.Text = "Skin synchronisé et appliqué à l'instance";
            SaveProfile();
            return true;
        }
        catch (Exception ex)
        {
            SkinStatus.Text = _skinPath is not null && File.Exists(_skinPath)
                ? "Synchronisation impossible · skin local conservé"
                : "Synchronisation impossible · aucun skin local";
            StatusText.Text = "Skin non synchronisé : " + ex.Message;
            if (showErrors)
                MessageBox.Show(ex.Message, "Synchronisation du skin",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void ShowSkinPreview(string path)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri(path);
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();

        var source = new CroppedBitmap(image, new Int32Rect(8, 8, 8, 8));
        SkinPreview.Source = source;
        SkinPreview.Visibility = Visibility.Visible;
        SkinPlaceholder.Visibility = Visibility.Collapsed;
    }

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (_eventConfigurationError)
        {
            MessageBox.Show(
                "Le fichier de configuration de l'événement est illisible. Corrigez ou supprimez event.json avant de lancer.",
                "Configuration invalide",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        if (_runActive || _gameSessionActive || _launchInProgress)
        {
            MessageBox.Show("Une run ou une session Minecraft est déjà en cours.", "Lancement en cours",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var username = UsernameBox.Text.Trim();
        if (!Validation.IsValidUsername(username))
        {
            MessageBox.Show("Le pseudo doit contenir 1 à 16 lettres, chiffres ou underscores.",
                "Pseudo invalide", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!TryReadSettingsFromUi(out var settingsError))
        {
            MessageBox.Show(settingsError, "Réglages invalides",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var category = SelectedCategory();
        var version = category.MinecraftVersion;
        var seed = category.Seed;
        if (!string.Equals(version, MinecraftVersion, StringComparison.Ordinal))
        {
            MessageBox.Show($"Cet événement utilise Minecraft {MinecraftVersion}.",
                "Version non prise en charge", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!Validation.IsValidSeed(seed))
        {
            MessageBox.Show("La seed doit être un nombre entier valide.",
                "Seed invalide", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (FindExecutable("ffmpeg.exe") is null)
        {
            MessageBox.Show(
                "FFmpeg est requis pour enregistrer la run. Installez une version Windows contenant gdigrab et libx264, puis placez ffmpeg.exe dans %LOCALAPPDATA%\\SpeedrunLauncher ou ajoutez-le au PATH.",
                "FFmpeg requis",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        _launchInProgress = true;
        LaunchButton.IsEnabled = false;
        try
        {
            SaveProfile();
            SaveEvent();
            _paths.EnsureCreated();
            _packManifest = EnsureOfficialPack();
            CheckIntegrity();

            StatusText.Text = $"Préparation de Minecraft {version} dans l'instance isolée...";
            var minecraftPath = new MinecraftPath(_paths.InstanceDirectory);
            var minecraftLauncher = new MinecraftLauncher(minecraftPath);
            minecraftLauncher.FileProgressChanged += (_, progress) =>
                Dispatcher.BeginInvoke(() =>
                    StatusText.Text = $"Installation du jeu · {progress.ProgressedTasks}/{progress.TotalTasks}");

            await minecraftLauncher.InstallAsync(version);
            StatusText.Text = "Installation de Fabric et des mods de l'événement...";
            var fabricInstaller = new FabricInstaller(FabricHttpClient);
            var installedProfileId =
                await fabricInstaller.Install(version, FabricLoaderVersion, minecraftPath);
            if (!installedProfileId.Equals(FabricProfileId, StringComparison.Ordinal))
                throw new InvalidDataException($"Profil Fabric inattendu : {installedProfileId}");
            StatusText.Text = "Installation des dépendances Fabric...";
            await minecraftLauncher.InstallAsync(installedProfileId);

            // Jars déchiffrés uniquement dans l'instance, juste avant le lancement ;
            // retirés à la fin du processus Minecraft (voir MonitorMinecraftProcessAsync).
            _instanceModsInstalled = true; // avant : nettoyer aussi un échec partiel
            _packManifest = EncryptedModPack.InstallToInstance(
                _paths.EncryptedPackFile, LoadOrCreatePackKey(), _paths.InstanceModsDirectory);
            await SynchronizeSkinAsync(username, showErrors: false);
            if (_skinPath is not null && File.Exists(_skinPath))
                SkinResourcePack.Install(_skinPath, _paths.InstanceDirectory);

            _pendingRunId = Guid.NewGuid().ToString("N");
            _pendingWorldName = "Speedrun-" + _pendingRunId[..8];
            _pendingCategory = category;
            PrepareRunSignal(seed, category);

            StatusText.Text = "Démarrage de Minecraft...";
            var launchOption = new MLaunchOption
            {
                Session = MSession.CreateOfflineSession(username),
                MaximumRamMb = _settings.MaximumRamMb,
                MinimumRamMb = _settings.MinimumRamMb,
                ScreenWidth = _settings.ScreenWidth,
                ScreenHeight = _settings.ScreenHeight,
                FullScreen = _settings.FullScreen
            };
            if (!string.IsNullOrWhiteSpace(_settings.JavaPath))
                launchOption.JavaPath = _settings.JavaPath;

            var process = await minecraftLauncher.BuildProcessAsync(FabricProfileId, launchOption);
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            if (!process.Start())
                throw new InvalidOperationException("Le processus Minecraft n'a pas pu démarrer.");

            var logStamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            _minecraftStandardOutputPath =
                Path.Combine(_dataDirectory, $"minecraft-{logStamp}.stdout.log");
            _minecraftStandardErrorPath =
                Path.Combine(_dataDirectory, $"minecraft-{logStamp}.stderr.log");
            _minecraftStandardOutputCapture =
                CaptureProcessOutputAsync(process.StandardOutput, _minecraftStandardOutputPath);
            _minecraftStandardErrorCapture =
                CaptureProcessOutputAsync(process.StandardError, _minecraftStandardErrorPath);

            _minecraftProcess = process;
            _gameSessionActive = true;
            _ = MonitorMinecraftProcessAsync(process);
            _ = WaitForRunSignalAsync();
            StatusText.Text = $"Minecraft lancé hors ligne sous {username} · en attente du clic « Lancer la run » en jeu";
        }
        catch (Exception ex)
        {
            // Échec après installation des jars en clair : les retirer si le jeu
            // ne tourne pas (sinon ils partiront à la fin du processus).
            if (_instanceModsInstalled &&
                (_minecraftProcess is null || SafeHasExited(_minecraftProcess)))
                TryCleanupInstanceMods();
            StopRunSignalListener();
            StatusText.Text = "Échec du lancement de Minecraft";
            MessageBox.Show(
                $"Impossible de lancer Minecraft directement.\n\n{ex.Message}\n\nVérifiez le pack officiel, l'instance isolée et la connexion pour télécharger ou réparer les fichiers du jeu.",
                "Erreur de lancement",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _launchInProgress = false;
            LaunchButton.IsEnabled = !_gameSessionActive && !_runActive;
        }
    }

    private async void Abandon_Click(object sender, RoutedEventArgs e)
    {
        if (!_runActive || _session is null) return;
        _session.Abandon();
        await CompleteRunAsync();
    }


    /// <summary>
    /// Pack officiel chiffré : aucun jar en clair n'est livré ni conservé dans le
    /// dossier de données. Si mods.pack existe, il est vérifié intégralement avec
    /// la clé locale (générée une fois, protégée par DPAPI CurrentUser dans
    /// pack-key.dpapi). Sinon, au premier lancement, le pack est créé depuis les
    /// jars sources trouvés (ancien pack clair en migration, bundle mods/,
    /// build/libs du mod en dev, timer dans Téléchargements avec SHA-1 vérifié),
    /// puis les jars en clair du dossier pack et du dossier publié mods/ sont
    /// supprimés. Un mods.pack pré-généré livré à côté de l'exécutable n'est
    /// copié que s'il se déchiffre avec la clé locale : la clé DPAPI étant propre
    /// à l'utilisateur Windows qui l'a générée, un pack créé sur un autre poste
    /// ne s'ouvre pas ici (limite de distribution, message explicite).
    /// </summary>
    private ModManifest EnsureOfficialPack()
    {
        Directory.CreateDirectory(_paths.PackDirectory);
        string? bundledPackProblem = null;

        // Mise à jour installée : si l'installeur fournit une nouvelle version
        // du pack (mods/pack-version.txt + jars sources), régénérer le pack
        // chiffré local pour que le mod en jeu soit bien celui de cette version.
        var bundledVersionFile = Path.Combine(
            AppContext.BaseDirectory, "mods", "pack-version.txt");
        var localVersionFile = Path.Combine(_paths.PackDirectory, "pack-version.txt");
        if (File.Exists(bundledVersionFile) &&
            File.Exists(Path.Combine(AppContext.BaseDirectory, "mods", MenuModFileName)) &&
            File.Exists(Path.Combine(AppContext.BaseDirectory, "mods", TimerModFileName)))
        {
            var bundledVersion = File.ReadAllText(bundledVersionFile).Trim();
            var localVersion = File.Exists(localVersionFile)
                ? File.ReadAllText(localVersionFile).Trim()
                : "";
            if (!string.Equals(bundledVersion, localVersion, StringComparison.Ordinal) &&
                File.Exists(_paths.EncryptedPackFile))
            {
                var backup = _paths.EncryptedPackFile + ".bak-" +
                             DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Move(_paths.EncryptedPackFile, backup, overwrite: false);
            }
        }

        if (!File.Exists(_paths.EncryptedPackFile))
        {
            var bundled = FindBundledPack();
            if (bundled is not null)
            {
                var existingKey = TryLoadPackKey();
                if (existingKey is null)
                {
                    bundledPackProblem =
                        "un mods.pack pré-généré est livré avec le launcher, mais aucune clé locale " +
                        "n'existe sur ce poste pour le déchiffrer (la clé DPAPI est propre à " +
                        "l'utilisateur Windows qui l'a générée)";
                }
                else
                {
                    try
                    {
                        var bundledManifest = EncryptedModPack.Verify(bundled, existingKey);
                        File.Copy(bundled, _paths.EncryptedPackFile, overwrite: false);
                        _packManifest = bundledManifest;
                        DeleteClearPackJars(bundledManifest);
                        WritePackVersionMarker();
                        return bundledManifest;
                    }
                    catch (Exception ex) when (ex is EncryptedPackException or IOException)
                    {
                        bundledPackProblem =
                            $"le mods.pack livré avec le launcher est illisible avec la clé locale ({ex.Message})";
                    }
                }
            }
        }

        if (File.Exists(_paths.EncryptedPackFile))
        {
            var packKey = TryLoadPackKey()
                ?? throw new InvalidOperationException(
                    "Pack chiffré présent mais clé locale absente (pack-key.dpapi) : impossible de le " +
                    "déchiffrer sur ce poste. La clé est générée une fois puis protégée par DPAPI pour " +
                    "l'utilisateur Windows courant ; un pack pré-généré ailleurs exige la même clé (ou " +
                    "une phrase secrète d'événement). Supprimez mods.pack pour régénérer un pack local " +
                    "depuis les jars sources, si vous les avez.");
            ModManifest manifest;
            try
            {
                manifest = EncryptedModPack.Verify(_paths.EncryptedPackFile, packKey);
            }
            catch (EncryptedPackException ex)
            {
                throw new InvalidOperationException(
                    "Pack chiffré illisible avec la clé locale : pack altéré ou clé ne correspondant " +
                    "pas au pack (par exemple pack pré-généré sur un autre poste). " + ex.Message, ex);
            }
            _packManifest = manifest;
            DeleteClearPackJars(manifest);
            WritePackVersionMarker();
            return manifest;
        }

        // Premier lancement : créer le pack chiffré depuis les jars sources.
        var menuSource = ModSourceCandidates(MenuModFileName, includeDownloads: false).FirstOrDefault();
        var timerCandidates = ModSourceCandidates(TimerModFileName, includeDownloads: true);
        var timerSource = timerCandidates.FirstOrDefault(source =>
            Hashing.Sha1(source).Equals(TimerModSha1, StringComparison.OrdinalIgnoreCase));
        if (menuSource is null || timerSource is null)
        {
            var missing = new List<string>();
            if (menuSource is null)
                missing.Add($"{MenuModFileName} (mod du launcher : compilez SpeedrunLauncherMod, " +
                            "build/libs, ou déposez le jar dans le dossier mods du pack)");
            if (timerSource is null)
                missing.Add(timerCandidates.Count > 0
                    ? $"{TimerModFileName} présent mais SHA-1 différent de la version 1.4.4 attendue ({TimerModSha1})"
                    : $"{TimerModFileName} (placez la version 1.4.4 dans Téléchargements)");
            throw new FileNotFoundException(
                "Impossible de créer le pack chiffré au premier lancement, jar(s) source manquant(s) : " +
                string.Join(" ; ", missing) + "." +
                (bundledPackProblem is null ? "" : $" De plus, {bundledPackProblem}.") +
                " Aucun jar en clair n'est livré avec le launcher : sans pack déchiffrable ni jars " +
                "sources, le lancement est bloqué.");
        }

        // Migration d'un ancien pack clair : si un manifeste clair existe, les
        // jars sources doivent lui correspondre exactement avant d'être packés.
        ModManifest? clearManifest = null;
        if (File.Exists(_paths.ManifestFile))
        {
            try { clearManifest = ModPack.LoadManifest(_paths.ManifestFile); }
            catch { clearManifest = null; }
        }

        var key = LoadOrCreatePackKey();
        var staging = Path.Combine(_dataDirectory, "pack-staging-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
            File.Copy(menuSource, Path.Combine(staging, MenuModFileName));
            File.Copy(timerSource, Path.Combine(staging, TimerModFileName));
            if (!Hashing.Sha1(Path.Combine(staging, TimerModFileName))
                    .Equals(TimerModSha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Le fichier {TimerModFileName} n'est pas la version 1.4.4 attendue.");
            if (clearManifest is not null)
            {
                foreach (var entry in clearManifest.Mods.Where(entry =>
                             entry.File.Equals(MenuModFileName, StringComparison.OrdinalIgnoreCase) ||
                             entry.File.Equals(TimerModFileName, StringComparison.OrdinalIgnoreCase)))
                {
                    if (!Hashing.Sha256(Path.Combine(staging, entry.File))
                            .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(
                            $"Jar source différent du manifeste clair existant : {entry.File}. Pack non créé.");
                }
            }
            EncryptedModPack.Create(
                _paths.EncryptedPackFile, staging,
                new[] { MenuModFileName, TimerModFileName },
                MinecraftVersion, FabricLoaderVersion, key);
            var verified = EncryptedModPack.Verify(_paths.EncryptedPackFile, key);
            _packManifest = verified;
            DeleteClearPackJars(verified);
            WritePackVersionMarker();
            return verified;
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
            catch { /* dossier temporaire, best-effort */ }
        }
    }

    private void WritePackVersionMarker()
    {
        try
        {
            var bundledVersionFile = Path.Combine(
                AppContext.BaseDirectory, "mods", "pack-version.txt");
            if (!File.Exists(bundledVersionFile)) return;
            Directory.CreateDirectory(_paths.PackDirectory);
            File.WriteAllText(
                Path.Combine(_paths.PackDirectory, "pack-version.txt"),
                File.ReadAllText(bundledVersionFile).Trim());
        }
        catch { /* le pack chiffré reste utilisable sans marqueur */ }
    }

    private static string? FindBundledPack() => new[]
    {
        Path.Combine(AppContext.BaseDirectory, EncryptedModPack.PackFileName),
        Path.Combine(AppContext.BaseDirectory, "mods", EncryptedModPack.PackFileName)
    }.FirstOrDefault(File.Exists);

    /// <summary>
    /// Supprime les jars en clair du dossier pack et du dossier publié mods/
    /// (uniquement ceux présents dans le pack chiffré vérifié), ainsi que
    /// l'ancien manifeste clair : le manifeste vit désormais dans le pack.
    /// Best-effort : un dossier publié en lecture seule ne bloque pas le lancement.
    /// </summary>
    private void DeleteClearPackJars(ModManifest manifest)
    {
        foreach (var entry in manifest.Mods)
        {
            foreach (var path in new[]
                     {
                         Path.Combine(_paths.PackDirectory, entry.File),
                         Path.Combine(AppContext.BaseDirectory, "mods", entry.File)
                     })
            {
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                catch { /* lecture seule ou verrouillé : le pack chiffré fait foi */ }
            }
        }
        try
        {
            if (File.Exists(_paths.ManifestFile)) File.Delete(_paths.ManifestFile);
        }
        catch { /* best-effort */ }
    }

    /// <summary>Clé AES du pack déprotégée, ou null si elle n'a jamais été générée sur ce poste.</summary>
    private byte[]? TryLoadPackKey()
    {
        if (_packKey is not null) return _packKey;
        if (!File.Exists(_paths.ProtectedPackKeyFile)) return null;
        byte[] key;
        try
        {
            key = ProtectedData.Unprotect(
                File.ReadAllBytes(_paths.ProtectedPackKeyFile),
                PackKeyEntropy, DataProtectionScope.CurrentUser);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException)
        {
            throw new InvalidOperationException(
                "Clé du pack illisible : fichier pack-key.dpapi altéré ou créé par un autre " +
                "utilisateur Windows (DPAPI CurrentUser). Supprimez-le avec mods.pack pour " +
                "régénérer un pack local depuis les jars sources.", ex);
        }
        if (key.Length != PackKey.KeyLengthBytes)
            throw new InvalidOperationException(
                "Clé du pack invalide dans pack-key.dpapi. Supprimez-le avec mods.pack pour " +
                "régénérer un pack local depuis les jars sources.");
        _packKey = key;
        return key;
    }

    /// <summary>
    /// Clé AES du pack : générée une seule fois, stockée uniquement protégée par
    /// DPAPI CurrentUser dans pack-key.dpapi, jamais en clair sur disque.
    /// </summary>
    private byte[] LoadOrCreatePackKey()
    {
        if (TryLoadPackKey() is { } existing) return existing;
        var key = PackKey.Generate();
        var blob = ProtectedData.Protect(key, PackKeyEntropy, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.ProtectedPackKeyFile)!);
        var temp = _paths.ProtectedPackKeyFile + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, blob);
            File.Move(temp, _paths.ProtectedPackKeyFile, overwrite: false);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch { /* best-effort */ }
        }
        _packKey = key;
        return key;
    }

    /// <summary>
    /// Retire les jars en clair de l'instance (fin du processus Minecraft, échec
    /// de lancement après installation, fermeture du launcher, balayage au
    /// démarrage). Best-effort : un échec sera retenté au prochain démarrage.
    /// </summary>
    private void TryCleanupInstanceMods(bool allJars = false)
    {
        try
        {
            EncryptedModPack.CleanupInstanceMods(
                _paths.InstanceModsDirectory, allJars ? null : _packManifest);
            _instanceModsInstalled = false;
        }
        catch { /* jar verrouillé ou instance absente : balayage au démarrage */ }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // L'envoi en cours s'arrête proprement ; les parties déjà envoyées
        // sont persistées et l'upload reprendra au prochain lancement.
        _submissionCancellation.Cancel();
        // Fermeture du launcher : ne pas laisser de jars en clair dans l'instance,
        // sauf si le jeu tourne encore (ils partiront à la fin de son processus).
        if (!_gameSessionActive && _minecraftProcess is null)
            TryCleanupInstanceMods(allJars: _packManifest is null);
        base.OnClosing(e);
    }

    private List<string> ModSourceCandidates(string fileName, bool includeDownloads)
    {
        var candidates = new List<string>
        {
            // Migration : ancien pack clair déjà déposé dans le dossier de données.
            Path.Combine(_paths.PackDirectory, fileName),
            // Ancien bundle publié / jar déposé à côté de l'exécutable.
            Path.Combine(AppContext.BaseDirectory, "mods", fileName),
            Path.Combine(AppContext.BaseDirectory, fileName),
            // Dev : sortie Gradle du mod et jar déposé à côté du projet WPF.
            Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..",
                "SpeedrunLauncherMod", "build", "libs", fileName)),
            Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..",
                "SpeedrunLauncher", "mods", fileName))
        };
        if (includeDownloads)
        {
            candidates.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads", fileName));
        }
        return candidates.Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void PrepareRunSignal(string seed, CategoryDefinition category)
    {
        StopRunSignalListener();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Directory.CreateDirectory(_paths.InstanceConfigDirectory);
            File.WriteAllText(
                Path.Combine(_paths.InstanceConfigDirectory, "speedrunlauncher.properties"),
                SignalProtocol.BuildModConfig(
                    seed, port, token,
                    _pendingRunId ?? Guid.NewGuid().ToString("N"),
                    category.Id,
                    _pendingWorldName ?? "Speedrun"),
                Encoding.ASCII);
            _runSignalListener = listener;
            _runSignalCancellation = new CancellationTokenSource();
            _runSignalToken = token;
        }
        catch
        {
            listener.Stop();
            throw;
        }
    }

    private async Task WaitForRunSignalAsync()
    {
        var listener = _runSignalListener;
        var cancellation = _runSignalCancellation;
        var expectedToken = _runSignalToken;
        if (listener is null || cancellation is null || expectedToken is null) return;
        var token = cancellation.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, true)
                {
                    AutoFlush = true
                };
                var tokenLine = await reader.ReadLineAsync(token);
                string? eventLine = null;
                // Protocole v2 : une seconde ligne optionnelle. On ne bloque pas
                // indéfiniment un client v1 qui n'en enverra pas.
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                readTimeout.CancelAfter(TimeSpan.FromMilliseconds(300));
                try { eventLine = await reader.ReadLineAsync(readTimeout.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }

                if (!SignalProtocol.TryParse(tokenLine, eventLine, expectedToken, out var signal))
                    continue;

                var handled = await Dispatcher.InvokeAsync(() => HandleRunSignalAsync(signal));
                var ok = await handled;
                await writer.WriteLineAsync(ok ? "STARTED" : "ERROR Le signal de run n'a pas pu être traité.");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                StatusText.Text = "Impossible de recevoir le signal de démarrage de la run.";
                MessageBox.Show(ex.Message, "Signal de run indisponible",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            });
        }
    }

    private async Task<bool> HandleRunSignalAsync(RunSignal signal)
    {
        switch (signal.Event)
        {
            case RunSignalEvent.Start:
                return await BeginRunAsync(signal);
            case RunSignalEvent.Finish:
                if (_session is null) return false;
                _session.Finish(signal.ElapsedMilliseconds);
                await CompleteRunAsync();
                return true;
            case RunSignalEvent.Timer:
                if (_session is null) return false;
                _session.ReportInGameTimer(signal.ElapsedMilliseconds);
                _history.Update(_session.Record);
                return true;
            case RunSignalEvent.Stop:
                if (_session is null) return false;
                _session.Stop(signal.ElapsedMilliseconds);
                await CompleteRunAsync();
                return true;
            case RunSignalEvent.Abandon:
            case RunSignalEvent.Reset:
                if (_session is null) return false;
                _session.Abandon(signal.ElapsedMilliseconds);
                await CompleteRunAsync();
                return true;
            default:
                return false;
        }
    }

    private void StopRunSignalListener()
    {
        _runSignalCancellation?.Cancel();
        _runSignalCancellation?.Dispose();
        _runSignalCancellation = null;
        _runSignalListener?.Stop();
        _runSignalListener = null;
        _runSignalToken = null;
    }

    private async Task<bool> BeginRunAsync(RunSignal signal)
    {
        if (_runActive)
            return true;

        try
        {
            var category = _pendingCategory ?? SelectedCategory();
            var record = new RunRecord
            {
                Id = signal.RunId ?? _pendingRunId ?? Guid.NewGuid().ToString("N"),
                Username = UsernameBox.Text.Trim(),
                CategoryId = signal.CategoryId ?? category.Id,
                CategoryName = category.Name,
                Seed = signal.Seed ?? category.Seed,
                MinecraftVersion = category.MinecraftVersion,
                WorldName = signal.WorldName ?? _pendingWorldName ?? ""
            };
            _session = new RunSession(record);
            _history.Add(record);
            await StartRecordingAsync(record);
            record.OriginalRecording = _originalRecording;
            _history.Update(record);
            _runActive = true;
            AbandonButton.Visibility = Visibility.Visible;
            StatusText.Text = "Run lancée · enregistrement actif";
            RefreshAttempts();
            return true;
        }
        catch (Exception ex)
        {
            if (_session is not null)
            {
                _session.Abandon();
                _session.Record.Notes = "Enregistrement non démarré : " + ex.Message;
                _history.Update(_session.Record);
                _session = null;
            }
            RefreshAttempts();
            StatusText.Text = "Run non démarrée · enregistrement indisponible";
            MessageBox.Show(
                $"La run n'a pas été démarrée, car l'enregistrement n'a pas pu commencer.\n\n{ex.Message}",
                "Enregistrement indisponible",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }
    }

    private async Task MonitorMinecraftProcessAsync(Process process)
    {
        await process.WaitForExitAsync();
        var exitCode = process.ExitCode;
        var outputCaptureTasks = new[]
        {
            _minecraftStandardOutputCapture,
            _minecraftStandardErrorCapture
        }.Where(task => task is not null).Cast<Task>().ToArray();
        Exception? captureError = null;
        try { await Task.WhenAll(outputCaptureTasks); }
        catch (Exception ex) { captureError = ex; }

        await Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(_minecraftProcess, process))
                return;

            _minecraftProcess = null;
            _gameSessionActive = false;
            // Fin du processus Minecraft : les jars en clair quittent l'instance.
            TryCleanupInstanceMods();
            _minecraftStandardOutputCapture = null;
            _minecraftStandardErrorCapture = null;
            LaunchButton.IsEnabled = !_runActive && !_launchInProgress;
            StopRunSignalListener();
            if (_runActive && _session is not null)
            {
                _session.ClassifyGameExit(exitCode);
                _ = CompleteRunAsync();
            }
            else if (exitCode != 0)
            {
                StatusText.Text = $"Minecraft fermé avec une erreur (code {exitCode})";
                var details = captureError is null
                    ? $"Journal d'erreur : {_minecraftStandardErrorPath}\nJournal standard : {_minecraftStandardOutputPath}"
                    : $"Impossible d'enregistrer la sortie du jeu : {captureError.Message}";
                MessageBox.Show(
                    $"Minecraft s'est fermé au démarrage (code {exitCode}).\n\n{details}",
                    "Échec du démarrage de Minecraft",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            else
                StatusText.Text = "Minecraft fermé";
        });
    }

    private static async Task CaptureProcessOutputAsync(StreamReader reader, string path)
    {
        await using var stream = new FileStream(
            path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 4096, useAsync: true);
        await using var writer = new StreamWriter(stream);
        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
            await writer.WriteLineAsync(line);
    }

    private async Task CompleteRunAsync()
    {
        var record = _session?.Record;
        _runActive = false;
        AbandonButton.Visibility = Visibility.Collapsed;
        StatusText.Text = "Run terminée · finalisation de la vidéo...";
        try
        {
            await StopRecordingAsync();
            if (record is not null)
            {
                record.OriginalRecording = _originalRecording;
                if (_originalRecording is not null && File.Exists(_originalRecording))
                {
                    var job = _conversionQueue.Enqueue(record.Id, _originalRecording, _settings.Recording);
                    record.ConvertedRecording = job.OutputFile;
                    record.MetadataFile = WriteRunMetadata(record);
                }
                _history.Update(record);
            }
            StatusText.Text = _originalRecording is null
                ? "Run terminée · aucune vidéo n'a été enregistrée"
                : "Run terminée · conversion en file";
            RefreshHistoryText();
            RefreshAttempts();
            // Pas de message Discord sans lien : la notification part après
            // conversion + upload complet, avec lien, personne et temps.
            _ = ProcessConversionQueueAsync();
        }
        catch (Exception ex)
        {
            if (record is not null)
            {
                record.Notes = "Erreur de traitement vidéo : " + ex.Message;
                _history.Update(record);
            }
            StatusText.Text = "Run terminée · erreur de traitement vidéo";
            MessageBox.Show(
                $"La run est terminée, mais le traitement de la vidéo a échoué.\n\n{ex.Message}",
                "Traitement de la vidéo",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _session = null;
            LaunchButton.IsEnabled = !_gameSessionActive && !_launchInProgress;
            RefreshAttempts();
        }
    }

    private string WriteRunMetadata(RunRecord record)
    {
        var directory = Path.GetDirectoryName(record.OriginalRecording) ?? _paths.RunsDirectory;
        var path = Path.Combine(directory, Path.GetFileNameWithoutExtension(record.OriginalRecording) + ".json");
        JsonStore.Save(path, record);
        return path;
    }

    private async Task StartRecordingAsync(RunRecord record)
    {
        var ffmpeg = FindExecutable("ffmpeg.exe")
            ?? throw new FileNotFoundException(
                "FFmpeg est introuvable. Installez ffmpeg.exe dans %LOCALAPPDATA%\\SpeedrunLauncher ou ajoutez-le au PATH.");

        // Capture de la fenêtre Minecraft uniquement : fenêtre du processus de
        // jeu lancé, jamais le bureau entier. Introuvable = erreur claire.
        var minecraftProcess = _minecraftProcess
            ?? throw new WindowCaptureException(
                "Processus Minecraft introuvable : l'enregistrement ne démarre pas. " +
                "Aucun enregistrement du bureau entier n'a été fait.");
        var window = await WaitForMinecraftWindowAsync(minecraftProcess);

        Directory.CreateDirectory(_paths.RunsDirectory);
        var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + "_" + record.Id[..Math.Min(8, record.Id.Length)];
        _originalRecording = Path.Combine(
            _paths.RunsDirectory,
            $"{stamp}_{Validation.SanitizeFileName(record.Username)}_{record.CategoryId}_original.mp4");

        var info = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in FfmpegArguments.CaptureWindow(_settings.Recording, window, _originalRecording))
            info.ArgumentList.Add(arg);

        var recorder = Process.Start(info)
            ?? throw new InvalidOperationException("FFmpeg n'a pas pu démarrer.");
        var firstFrame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var progressTask = PumpRecorderProgressAsync(recorder.StandardOutput, firstFrame);
        var errorTask = recorder.StandardError.ReadToEndAsync();
        try
        {
            await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(15));
            _recorder = recorder;
            _recorderProgressTask = progressTask;
            _recorderErrorTask = errorTask;
        }
        catch (Exception ex)
        {
            if (!recorder.HasExited)
                recorder.Kill(entireProcessTree: true);
            await recorder.WaitForExitAsync();
            var error = await errorTask;
            await progressTask;
            recorder.Dispose();
            if (FfmpegArguments.IsWindowNotFoundError(error))
                throw new WindowCaptureException(
                    $"Fenêtre Minecraft « {window.Title} » introuvable par FFmpeg (fermée ou renommée " +
                    "entre la détection et le démarrage). Enregistrement non démarré, aucun repli sur " +
                    "le bureau entier : relancez la run avec la fenêtre du jeu affichée.");
            var details = string.IsNullOrWhiteSpace(error) ? "" : Environment.NewLine + error.Trim();
            throw new InvalidOperationException(
                $"FFmpeg n'a pas commencé à capturer la fenêtre Minecraft.{details}", ex);
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    /// <summary>
    /// Fenêtres visibles et titrées du processus de jeu lancé (EnumWindows +
    /// GetWindowThreadProcessId + GetWindowText). Le titre est conservé tel quel :
    /// gdigrab cherche le titre exact. La sélection est déléguée au Core.
    /// </summary>
    private static List<WindowCandidate> EnumerateProcessWindows(int processId)
    {
        var candidates = new List<WindowCandidate>();
        EnumWindowsProc callback = (hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out var ownerProcessId);
            if (ownerProcessId == (uint)processId && IsWindowVisible(hWnd))
            {
                var length = GetWindowTextLength(hWnd);
                if (length > 0)
                {
                    var text = new StringBuilder(length + 1);
                    if (GetWindowText(hWnd, text, text.Capacity) > 0 &&
                        !string.IsNullOrWhiteSpace(text.ToString()))
                        candidates.Add(new WindowCandidate(text.ToString(), processId, hWnd.ToInt64()));
                }
            }
            return true;
        };
        EnumWindows(callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return candidates;
    }

    /// <summary>
    /// Attend brièvement (retries) que la fenêtre du processus Minecraft lancé
    /// existe, puis la sélectionne via le Core. Aucun repli bureau entier :
    /// fenêtre introuvable ou jeu terminé = <see cref="WindowCaptureException"/>.
    /// </summary>
    private async Task<WindowCandidate> WaitForMinecraftWindowAsync(Process process)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            if (SafeHasExited(process))
                throw new WindowCaptureException(
                    "Le processus Minecraft s'est terminé avant l'enregistrement : aucune fenêtre " +
                    "à capturer, aucun enregistrement du bureau entier n'a été fait.");
            var candidates = EnumerateProcessWindows(process.Id);
            if (MinecraftWindowSelection.TrySelect(candidates, process.Id) is { } window)
                return window;
            if (DateTime.UtcNow >= deadline)
                return MinecraftWindowSelection.SelectOrThrow(candidates, process.Id);
            await Task.Delay(250);
        }
    }

    private static bool SafeHasExited(Process process)
    {
        try { return process.HasExited; }
        catch { return true; }
    }

    private static async Task PumpRecorderProgressAsync(
        StreamReader output,
        TaskCompletionSource<bool> firstFrame)
    {
        string? line;
        while ((line = await output.ReadLineAsync()) is not null)
        {
            if (line.StartsWith("frame=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan("frame=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var frames) &&
                frames > 0)
            {
                firstFrame.TrySetResult(true);
            }
        }
        if (!firstFrame.Task.IsCompleted)
            firstFrame.TrySetException(new InvalidOperationException("FFmpeg s'est arrêté avant la première image."));
    }

    private async Task StopRecordingAsync()
    {
        var recorder = _recorder;
        var progressTask = _recorderProgressTask;
        var errorTask = _recorderErrorTask;
        _recorder = null;
        _recorderProgressTask = null;
        _recorderErrorTask = null;
        if (recorder is null)
            return;

        try
        {
            if (!recorder.HasExited)
            {
                try { await recorder.StandardInput.WriteLineAsync("q"); }
                catch (IOException) when (!recorder.HasExited)
                {
                    recorder.Kill(entireProcessTree: true);
                }
                try
                {
                    await recorder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                }
                catch (TimeoutException)
                {
                    if (!recorder.HasExited)
                        recorder.Kill(entireProcessTree: true);
                    await recorder.WaitForExitAsync();
                    if (progressTask is not null) await progressTask;
                    if (errorTask is not null) await errorTask;
                    throw new InvalidOperationException("FFmpeg n'a pas finalisé la vidéo dans le délai prévu.");
                }
            }
            if (progressTask is not null)
                await progressTask;
            var error = errorTask is null ? "" : await errorTask;
            if (recorder.ExitCode != 0)
            {
                if (FfmpegArguments.IsWindowNotFoundError(error))
                    throw new WindowCaptureException(
                        "Fenêtre Minecraft introuvable par FFmpeg pendant l'enregistrement (fenêtre " +
                        "fermée ou renommée). Aucun enregistrement du bureau entier n'a été fait.");
                throw new InvalidOperationException(
                    $"FFmpeg s'est arrêté avec le code {recorder.ExitCode}.{Environment.NewLine}{error.Trim()}");
            }
        }
        finally
        {
            recorder.Dispose();
        }
    }

    private async Task ProcessConversionQueueAsync()
    {
        if (!await _conversionLock.WaitAsync(0))
            return;
        try
        {
            while (_conversionQueue.NextQueued() is { } job)
            {
                _conversionQueue.Mark(job.RunId, "running");
                await Dispatcher.InvokeAsync(RefreshAttempts);
                try
                {
                    var record = _history.Records.FirstOrDefault(r => r.Id == job.RunId);
                    if (!File.Exists(job.InputFile))
                    {
                        // Idempotence : original déjà supprimé mais vidéo compressée
                        // vérifiée sur disque = conversion terminée, on nettoie.
                        if (!OriginalRecordingCleanup.IsVerifiedConvertedFile(job.OutputFile))
                            throw new FileNotFoundException(
                                "Vidéo originale introuvable et aucune vidéo compressée vérifiée.",
                                job.InputFile);
                    }
                    else
                    {
                        var ffmpeg = FindExecutable("ffmpeg.exe")
                            ?? throw new FileNotFoundException("FFmpeg est introuvable pour la conversion.");
                        var info = new ProcessStartInfo
                        {
                            FileName = ffmpeg,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardError = true
                        };
                        foreach (var arg in FfmpegArguments.Convert(job.Settings, job.InputFile, job.OutputFile))
                            info.ArgumentList.Add(arg);
                        using var process = Process.Start(info)
                            ?? throw new InvalidOperationException("FFmpeg n'a pas pu démarrer la conversion.");
                        var errorTask = process.StandardError.ReadToEndAsync();
                        await process.WaitForExitAsync();
                        var error = await errorTask;
                        if (process.ExitCode != 0)
                            throw new InvalidOperationException(
                                $"La conversion FFmpeg a échoué avec le code {process.ExitCode}. {error.Trim()}");
                        if (!OriginalRecordingCleanup.IsVerifiedConvertedFile(job.OutputFile))
                            throw new InvalidOperationException(
                                "Conversion terminée mais fichier compressé absent ou vide : original conservé.");
                    }

                    _conversionQueue.Mark(job.RunId, "done");
                    var cleanup = CleanupOriginalAfterConversion(job, record);
                    var message = cleanup?.Outcome switch
                    {
                        OriginalCleanupOutcome.Deleted =>
                            $"Conversion terminée · original supprimé · {Path.GetFileName(job.OutputFile)}",
                        OriginalCleanupOutcome.Failed =>
                            "Conversion terminée · original conservé (suppression impossible, " +
                            "nouvel essai au prochain démarrage)",
                        null or OriginalCleanupOutcome.AlreadyDeleted =>
                            $"Conversion terminée · {Path.GetFileName(job.OutputFile)}",
                        _ => $"Conversion terminée · original conservé ({cleanup.Message})"
                    };
                    await Dispatcher.InvokeAsync(() =>
                    {
                        StatusText.Text = message;
                        RefreshHistoryText();
                        RefreshAttempts();
                        StatusText.Text = message + " · clique ENVOYER dans Tentatives pour l'envoyer";
                    });
                }
                catch (Exception ex)
                {
                    _conversionQueue.Mark(job.RunId, "failed", ex.Message);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        StatusText.Text = "Conversion en échec · original conservé · voir Tentatives";
                        RefreshAttempts();
                    });
                }
            }

            // Balayage après la file : originaux convertis restants (suppression
            // ayant échoué, anciennes runs). Idempotent et protégé par les jobs.
            try { _history.CleanupConvertedOriginals(_conversionQueue.Jobs); }
            catch { /* nouvel essai au prochain démarrage */ }
            await Dispatcher.InvokeAsync(() =>
            {
                RefreshHistoryText();
                RefreshAttempts();
            });
        }
        finally
        {
            _conversionLock.Release();
        }
    }

    /// <summary>
    /// Après une conversion réussie et vérifiée : supprime l'original non
    /// compressé du record correspondant et persiste l'historique. Un échec de
    /// suppression ne fait jamais échouer la conversion (job déjà « done ») :
    /// le balayage au démarrage réessaiera.
    /// </summary>
    private OriginalCleanupResult? CleanupOriginalAfterConversion(ConversionJob job, RunRecord? record)
    {
        if (record is null)
            return null; // pas d'historique correspondant : ne pas supprimer à l'aveugle
        try
        {
            record.ConvertedRecording = job.OutputFile;
            if (!record.OriginalRecordingDeleted &&
                string.IsNullOrWhiteSpace(record.OriginalRecording))
                record.OriginalRecording = job.InputFile;
            var result = OriginalRecordingCleanup.TryDeleteOriginalAfterConversion(record);
            _history.Update(record);
            if (result.HistoryChanged &&
                !string.IsNullOrWhiteSpace(record.MetadataFile) &&
                File.Exists(record.MetadataFile))
            {
                try { JsonStore.Save(record.MetadataFile, record); }
                catch { /* métadonnées secondaires, l'historique fait foi */ }
            }
            return result;
        }
        catch
        {
            try { _history.Update(record); }
            catch { /* persistance retentée au prochain balayage */ }
            return null;
        }
    }

    private static string? FindExecutable(string fileName)
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(bundled)) return bundled;
        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SpeedrunLauncher", fileName);
        if (File.Exists(local)) return local;

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim('"'), fileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    // ---------- Envoi manuel des enregistrements ----------

    private void ApplySubmissionConfigToUi()
    {
        SubmissionApiUrlBox.Text = _eventConfig.SubmissionApiUrl ?? "";
        DiscordWebhookBox.Password = _eventConfig.DiscordWebhook ?? "";
        SubmissionCodeBox.Password = "";
        RefreshSubmissionConfigStatus();
    }

    private void RefreshSubmissionConfigStatus()
    {
        var missing = new List<string>();
        if (!Validation.IsValidSubmissionApiUrl(_eventConfig.SubmissionApiUrl))
            missing.Add("API d'envoi");
        if (!File.Exists(_paths.ProtectedSubmissionCodeFile))
            missing.Add("code participant");

        SubmissionConfigStatusText.Text = missing.Count == 0
            ? "Envoi manuel prêt : aucune vidéo ne part automatiquement. Clique ENVOYER sur une tentative pour l'envoyer ; le bot Discord publiera ensuite le lien, la personne et le temps du timer en jeu. Code participant protégé par Windows (DPAPI) ; laisser le champ vide pour le conserver."
            : "Envoi en attente de configuration : " + string.Join(", ", missing) +
              ". Aucune vidéo ne partira sans clic ENVOYER.";
    }

    private void SaveSubmissionConfig_Click(object sender, RoutedEventArgs e)
    {
        if (_eventConfigurationError)
        {
            MessageBox.Show(
                "Le fichier event.json est illisible. Corrige-le ou supprime-le avant d'enregistrer la configuration d'envoi, pour ne pas écraser la configuration de l'événement.",
                "Configuration d'envoi", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var apiUrl = SubmissionApiUrlBox.Text.Trim();
        var webhook = DiscordWebhookBox.Password.Trim();
        var participantCode = SubmissionCodeBox.Password.Trim();

        if (apiUrl.Length > 0 && !Validation.IsValidSubmissionApiUrl(apiUrl))
        {
            MessageBox.Show(
                "L'API d'envoi doit être une URL HTTPS valide, sans identifiant ni paramètres. HTTP n'est accepté que pour localhost.",
                "Configuration d'envoi", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (webhook.Length > 0 && !Validation.IsDiscordWebhook(webhook))
        {
            MessageBox.Show(
                "Le webhook doit être une URL Discord valide du type https://discord.com/api/webhooks/…",
                "Configuration d'envoi", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            _eventConfig.SubmissionApiUrl = apiUrl.Length == 0 ? null : apiUrl.TrimEnd('/');
            _eventConfig.DiscordWebhook = webhook.Length == 0 ? null : webhook;
            _settings.AutoSubmitFinishedRuns = false;
            if (participantCode.Length > 0)
                SaveSubmissionCode(participantCode);
            SaveEvent();
            JsonStore.Save(_paths.SettingsFile, _settings);
            SubmissionCodeBox.Password = "";
            RefreshSubmissionConfigStatus();
            StatusText.Text = "Configuration d'envoi enregistrée";
            _ = ProcessSubmissionQueueAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "Impossible d'enregistrer la configuration d'envoi.\n\n" + ex.Message,
                "Configuration d'envoi", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveSubmissionCode(string participantCode)
    {
        var blob = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(participantCode),
            SubmissionCodeEntropy,
            DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.ProtectedSubmissionCodeFile)!);
        var temp = _paths.ProtectedSubmissionCodeFile + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, blob);
            File.Move(temp, _paths.ProtectedSubmissionCodeFile, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch { /* best-effort */ }
        }
    }

    private string? TryLoadSubmissionCode()
    {
        if (!File.Exists(_paths.ProtectedSubmissionCodeFile)) return null;
        try
        {
            var code = Encoding.UTF8.GetString(ProtectedData.Unprotect(
                File.ReadAllBytes(_paths.ProtectedSubmissionCodeFile),
                SubmissionCodeEntropy,
                DataProtectionScope.CurrentUser));
            return string.IsNullOrWhiteSpace(code) ? null : code.Trim();
        }
        catch (Exception ex) when (ex is CryptographicException or IOException)
        {
            throw new InvalidOperationException(
                "Code participant illisible : fichier submission-code.dpapi altéré ou créé par un autre utilisateur Windows. Ressaisis le code dans Tentatives.", ex);
        }
    }

    private SubmissionJob? EnqueueSubmission(RunRecord record, bool forceRetry)
    {
        if (record.Status is RunStatus.Recording or RunStatus.Converting or
                RunStatus.ConversionFailed ||
            !OriginalRecordingCleanup.IsVerifiedConvertedFile(record.ConvertedRecording))
            return null;
        var job = _submissionQueue.Enqueue(record, forceRetry);
        record.SubmissionStatus = job.IsSubmitted
            ? SubmissionStatus.Submitted
            : SubmissionStatus.Queued;
        if (job.IsSubmitted)
        {
            record.SubmissionId = job.SubmissionId;
            record.SubmissionUrl = job.ViewUrl;
            record.SubmittedAt = job.SubmittedAt;
            record.DiscordNotificationStatus = job.DiscordDelivered
                ? DiscordNotificationStatus.Sent
                : DiscordNotificationStatus.Pending;
        }
        _history.Update(record);
        RefreshAttempts();
        return job;
    }

    private void SubmitAttempt_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as System.Windows.Controls.Button)?.DataContext is not AttemptRow row)
            return;
        var record = _history.Records.FirstOrDefault(r => r.Id == row.Record.Id) ?? row.Record;
        if (record.Status is RunStatus.Recording or RunStatus.Converting or
                RunStatus.ConversionFailed)
        {
            StatusText.Text = "Attends la fin de la run et de la conversion avant d'envoyer.";
            return;
        }
        if (!OriginalRecordingCleanup.IsVerifiedConvertedFile(record.ConvertedRecording))
        {
            StatusText.Text = "Vidéo compressée indisponible : attends la fin de la conversion.";
            return;
        }
        EnqueueSubmission(record, forceRetry: true);
        StatusText.Text = "Tentative mise en file d'envoi";
        _ = ProcessSubmissionQueueAsync();
    }

    private async Task ProcessSubmissionQueueAsync()
    {
        if (!await _submissionLock.WaitAsync(0))
            return;
        try
        {
            while (!_submissionCancellation.IsCancellationRequested &&
                   _submissionQueue.NextPending() is { } job)
            {
                string? participantCode;
                try
                {
                    participantCode = TryLoadSubmissionCode();
                }
                catch (Exception ex)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        StatusText.Text = ex.Message;
                        RefreshSubmissionConfigStatus();
                    });
                    break;
                }

                if (!Validation.IsValidSubmissionApiUrl(_eventConfig.SubmissionApiUrl) ||
                    string.IsNullOrWhiteSpace(participantCode))
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        RefreshSubmissionConfigStatus();
                        StatusText.Text =
                            "Enregistrement en file · configuration d'envoi incomplète dans Tentatives";
                        RefreshAttempts();
                    });
                    break;
                }

                var record = _history.Records.FirstOrDefault(r => r.Id == job.RunId);
                if (record is null)
                {
                    job.Status = "failed";
                    job.LastError = "Tentative introuvable dans l'historique.";
                    job.NextRetryAt = null;
                    _submissionQueue.Update(job);
                    continue;
                }

                var progress = new Progress<SubmissionProgress>(value =>
                {
                    _submissionProgress[value.RunId] = value;
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        StatusText.Text =
                            $"{value.Stage} · {value.Percent.ToString("0", CultureInfo.CurrentCulture)} %";
                        RefreshAttempts();
                    });
                });

                try
                {
                    var service = new RecordingSubmissionService(
                        _submissionHttpClient, _submissionQueue);
                    var outcome = await service.ProcessAsync(
                        record,
                        job,
                        _eventConfig.SubmissionApiUrl!,
                        participantCode,
                        _eventConfig.DiscordWebhook,
                        progress,
                        _submissionCancellation.Token);
                    _history.Update(record);
                    SaveRecordMetadata(record);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        _submissionProgress.Remove(record.Id);
                        StatusText.Text = outcome.FullyDelivered
                            ? $"Tentative envoyée · lien, personne et temps publiés sur Discord · {record.Username}"
                            : $"Vidéo envoyée, mais Discord a échoué : {outcome.DiscordError}";
                        RefreshAttempts();
                    });
                }
                catch (OperationCanceledException)
                {
                    _history.Update(record);
                    break;
                }
                catch (Exception ex)
                {
                    _history.Update(record);
                    SaveRecordMetadata(record);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        _submissionProgress.Remove(record.Id);
                        StatusText.Text =
                            "Échec de l'envoi de l'enregistrement · nouvel essai automatique dans 2 minutes · " +
                            ex.Message;
                        RefreshAttempts();
                    });
                }
            }
        }
        finally
        {
            _submissionLock.Release();
            ScheduleSubmissionRetry();
        }
    }

    private void ScheduleSubmissionRetry()
    {
        if (_submissionRetryScheduled || _submissionCancellation.IsCancellationRequested)
            return;
        var next = _submissionQueue.NextRetryAt();
        if (next is null) return;
        var delay = next.Value - DateTimeOffset.Now;
        if (delay < TimeSpan.FromSeconds(5)) delay = TimeSpan.FromSeconds(5);
        _submissionRetryScheduled = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, _submissionCancellation.Token);
                await Dispatcher.InvokeAsync(() => _ = ProcessSubmissionQueueAsync());
            }
            catch (OperationCanceledException)
            {
                // Fermeture du launcher.
            }
            finally
            {
                _submissionRetryScheduled = false;
            }
        });
    }

    private void SaveRecordMetadata(RunRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.MetadataFile)) return;
        try { JsonStore.Save(record.MetadataFile, record); }
        catch { /* l'historique fait foi */ }
    }

    private void CheckIntegrity()
    {
        if (!File.Exists(_paths.EncryptedPackFile))
        {
            IntegrityText.Text = FindBundledPack() is not null
                ? "Pack chiffré fourni · à installer au premier lancement"
                : "Pack chiffré à initialiser au premier lancement";
            StatusText.Text = "Instance isolée prête";
            return;
        }
        try
        {
            var key = TryLoadPackKey()
                ?? throw new InvalidOperationException(
                    "clé locale absente (pack-key.dpapi) pour déchiffrer mods.pack sur ce poste");
            var manifest = EncryptedModPack.Verify(_paths.EncryptedPackFile, key);
            _packManifest = manifest;
            IntegrityText.Text = $"Pack chiffré strict · {manifest.Mods.Count} mod(s) · AES-256-GCM";
            StatusText.Text = "Instance isolée prête";
        }
        catch (Exception ex)
        {
            IntegrityText.Text = "Pack chiffré à vérifier";
            StatusText.Text = "Pack chiffré illisible : " + ex.Message;
        }
    }

    private void RefreshHistoryText()
    {
        if (_history is null) return;
        var category = _eventConfig.SelectCategory(_settings.SelectedCategoryId);
        var pb = _history.PersonalBest(category.Id, category.Seed);
        var count = _history.Records.Count;
        HistoryText.Text = pb?.FinalTime is null
            ? count == 0
                ? "Aucune run enregistrée"
                : $"{count} run(s) dans l'historique · aucun PB terminé"
            : $"{count} run(s) · PB {category.Name} : {RunSession.FormatTime(pb.FinalTime.Value)}";
    }

    private void SaveProfile()
    {
        var profile = new PlayerProfile
        {
            Username = UsernameBox.Text.Trim(),
            SkinFile = _skinPath is null ? null : "skin.png"
        };
        JsonStore.Save(_paths.ProfileFile, profile);
    }

    private void LoadProfile()
    {
        try
        {
            var profile = JsonStore.Load<PlayerProfile>(_paths.ProfileFile);
            if (profile is null) return;
            if (!string.IsNullOrWhiteSpace(profile.Username))
                UsernameBox.Text = profile.Username;
            if (profile.SkinFile == "skin.png" && File.Exists(_paths.SkinFile))
            {
                _skinPath = _paths.SkinFile;
                ShowSkinPreview(_skinPath);
                SkinStatus.Text = "Skin importé : skin.png";
            }
        }
        catch
        {
            StatusText.Text = "Profil illisible · un nouveau profil sera créé";
        }
    }

    private void SaveEvent()
    {
        _eventConfig.Normalized();
        JsonStore.Save(_paths.EventFile, _eventConfig);
    }

    private void LoadEvent()
    {
        try
        {
            var config = JsonStore.Load<EventConfig>(_paths.EventFile);
            if (config is null)
            {
                _eventConfig = new EventConfig().Normalized();
                if (File.Exists(_paths.EventFile))
                {
                    _eventConfigurationError = true;
                    StatusText.Text = "Configuration d'événement illisible";
                }
            }
            else
            {
                _eventConfig = config.Normalized();
            }
        }
        catch
        {
            _eventConfig = new EventConfig().Normalized();
            _eventConfigurationError = true;
            StatusText.Text = "Configuration d'événement illisible";
        }

        CategoryBox.ItemsSource = _eventConfig.Categories;
        CategoryBox.DisplayMemberPath = nameof(CategoryDefinition.Name);
        CategoryBox.SelectedItem = _eventConfig.SelectCategory(_settings.SelectedCategoryId);
        var category = SelectedCategory();
        VersionValue.Text = category.MinecraftVersion;
        SeedValue.Text = category.Seed;
    }

    // ---------- Vue Tentatives ----------

    private void NavRun_Click(object sender, RoutedEventArgs e) => ShowView(attempts: false);

    private void NavAttempts_Click(object sender, RoutedEventArgs e) => ShowView(attempts: true);

    private void ShowView(bool attempts)
    {
        RunView.Visibility = attempts ? Visibility.Collapsed : Visibility.Visible;
        AttemptsView.Visibility = attempts ? Visibility.Visible : Visibility.Collapsed;
        NavRunButton.Background = (Brush)FindResource(attempts ? "PanelAltBrush" : "AccentBrush");
        NavRunButton.Foreground = attempts
            ? (Brush)FindResource("TextBrush")
            : new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x11));
        NavRunButton.BorderThickness = new Thickness(attempts ? 1 : 0);
        NavAttemptsButton.Background = (Brush)FindResource(attempts ? "AccentBrush" : "PanelAltBrush");
        NavAttemptsButton.Foreground = attempts
            ? new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x11))
            : (Brush)FindResource("TextBrush");
        NavAttemptsButton.BorderThickness = new Thickness(attempts ? 0 : 1);
        if (attempts)
            RefreshAttempts();
    }

    /// <summary>
    /// Liste dense des tentatives, plus récente d'abord. Rafraîchie au
    /// constructeur, à l'ouverture de l'onglet, en fin de run et en fin de
    /// conversion. Doit être appelée sur le thread UI.
    /// </summary>
    private void RefreshAttempts()
    {
        if (_history is null || _conversionQueue is null || _submissionQueue is null ||
            AttemptsList is null) return;
        var conversionByRun = _conversionQueue.Jobs
            .GroupBy(job => job.RunId)
            .ToDictionary(group => group.Key, group => group.Last().Status, StringComparer.Ordinal);
        var submissionByRun = _submissionQueue.Jobs
            .GroupBy(job => job.RunId)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var rows = _history.Records
            .OrderByDescending(record => record.StartedAt)
            .Select(record => new AttemptRow(
                record,
                conversionByRun.TryGetValue(record.Id, out var status) ? status : null,
                submissionByRun.TryGetValue(record.Id, out var submission) ? submission : null,
                _submissionProgress.TryGetValue(record.Id, out var progress) ? progress : null))
            .ToList();
        AttemptsList.ItemsSource = rows;
        AttemptsEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AttemptsCountText.Text = rows.Count == 0
            ? ""
            : $"{rows.Count} tentative(s) · plus récente d'abord";
    }

    private void AttemptsList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // Le bouton OUVRIR gère son propre clic ; la ligne ouvre aussi la vidéo.
        if (FindAncestor<System.Windows.Controls.Button>(e.OriginalSource as DependencyObject) is not null) return;
        if (FindAncestor<System.Windows.Controls.ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is AttemptRow row)
            OpenAttempt(row);
    }

    private void OpenAttempt_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as System.Windows.Controls.Button)?.DataContext is AttemptRow row)
            OpenAttempt(row);
    }

    /// <summary>
    /// Ouvre la vidéo COMPRESSÉE avec le lecteur par défaut, uniquement si le
    /// fichier est présent et non vide. Jamais de repli sur l'original.
    /// </summary>
    private void OpenAttempt(AttemptRow row)
    {
        var path = row.Record.ConvertedRecording;
        if (!OriginalRecordingCleanup.IsVerifiedConvertedFile(path))
        {
            StatusText.Text =
                $"Vidéo compressée indisponible pour la tentative du {row.DateText} : " +
                "fichier absent ou vide (conversion pas terminée ou échouée). " +
                "L'enregistrement original n'est pas ouvert.";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path!,
                UseShellExecute = true
            });
            StatusText.Text = $"Ouverture de la vidéo compressée · {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Impossible d'ouvrir la vidéo compressée : " + ex.Message;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    /// <summary>Ligne de la vue Tentatives : formatage dense, aucune donnée inventée.</summary>
    private sealed class AttemptRow
    {
        public AttemptRow(
            RunRecord record,
            string? conversionStatus,
            SubmissionJob? submission,
            SubmissionProgress? submissionProgress)
        {
            Record = record;
            DateText = record.StartedAt == default
                ? "—"
                : record.StartedAt.ToLocalTime()
                    .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            CategoryText = string.IsNullOrWhiteSpace(record.CategoryName)
                ? record.CategoryId
                : record.CategoryName;
            SeedText = string.IsNullOrWhiteSpace(record.Seed) ? "—" : record.Seed;
            StatusText = record.Status switch
            {
                RunStatus.Recording => "En cours",
                RunStatus.Finished => "Terminée",
                RunStatus.Abandoned => "Abandonnée",
                RunStatus.Crashed => "Crash",
                RunStatus.GameClosed => "Jeu fermé",
                RunStatus.Interrupted => "Interrompue",
                RunStatus.Converting => "Conversion…",
                RunStatus.Converted => "Convertie",
                RunStatus.ConversionFailed => "Conversion échouée",
                RunStatus.Stopped => "Arrêtée",
                _ => record.Status.ToString()
            };
            var officialTime = record.InGameTimerMilliseconds is > 0
                ? TimeSpan.FromMilliseconds(record.InGameTimerMilliseconds.Value)
                : record.FinalTime;
            TimeText = officialTime is null
                ? "—"
                : RunSession.FormatTime(officialTime.Value);
            CanOpen = OriginalRecordingCleanup.IsVerifiedConvertedFile(record.ConvertedRecording);
            VideoText = CanOpen
                ? $"Prête · {FormatSize(SafeLength(record.ConvertedRecording!))}"
                : conversionStatus switch
                {
                    "queued" => "Conversion en file",
                    "running" => "Conversion en cours",
                    "failed" => "Conversion échouée",
                    _ => string.IsNullOrWhiteSpace(record.ConvertedRecording)
                        ? "Aucune vidéo"
                        : "Fichier absent"
                };

            var submitted = submission?.IsSubmitted == true ||
                            record.SubmissionStatus == SubmissionStatus.Submitted;
            var discordDelivered = submission?.DiscordDelivered == true ||
                                   record.DiscordNotificationStatus == DiscordNotificationStatus.Sent;
            var queued = submission?.Status.Equals("queued", StringComparison.OrdinalIgnoreCase) == true ||
                         record.SubmissionStatus == SubmissionStatus.Queued;
            var uploading = submission?.Status.Equals("uploading", StringComparison.OrdinalIgnoreCase) == true ||
                            record.SubmissionStatus == SubmissionStatus.Uploading;
            var failed = submission?.Status.Equals("failed", StringComparison.OrdinalIgnoreCase) == true ||
                         record.SubmissionStatus == SubmissionStatus.Failed;

            SubmissionText = submissionProgress is not null && uploading
                ? $"Envoi {submissionProgress.Percent.ToString("0", CultureInfo.CurrentCulture)} %"
                : submitted && discordDelivered
                    ? "Envoyée · Discord OK"
                    : submitted
                        ? "Vidéo envoyée · Discord à publier"
                        : uploading
                            ? "Envoi en cours"
                            : queued
                                ? "En file d'envoi"
                                : failed
                                    ? "Échec · nouvel essai auto"
                                    : CanOpen
                                        ? "À envoyer"
                                        : "—";
            CanSubmit = record.Status is not (RunStatus.Recording or RunStatus.Converting or
                            RunStatus.ConversionFailed) && CanOpen &&
                        !queued && !uploading && !(submitted && discordDelivered);
            SubmitButtonText = submitted && !discordDelivered
                ? "DISCORD"
                : failed
                    ? "RÉESSAYER"
                    : submitted
                        ? "ENVOYÉE"
                        : queued
                            ? "EN FILE"
                            : uploading
                                ? "ENVOI…"
                                : "ENVOYER";
        }

        public RunRecord Record { get; }
        public string DateText { get; }
        public string CategoryText { get; }
        public string SeedText { get; }
        public string StatusText { get; }
        public string TimeText { get; }
        public string VideoText { get; }
        public string SubmissionText { get; }
        public string SubmitButtonText { get; }
        public bool CanOpen { get; }
        public bool CanSubmit { get; }

        private static long SafeLength(string path)
        {
            try { return new FileInfo(path).Length; }
            catch { return 0; }
        }

        private static string FormatSize(long bytes) =>
            bytes >= 1024 * 1024
                ? $"{(bytes / 1048576.0).ToString("0.0", CultureInfo.CurrentCulture)} Mo"
                : $"{Math.Max(1, bytes / 1024)} Ko";
    }
}
