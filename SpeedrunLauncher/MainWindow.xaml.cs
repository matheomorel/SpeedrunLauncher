using Microsoft.Win32;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.ModLoaders.FabricMC;
using CmlLib.Core.ProcessBuilder;
using SpeedrunLauncher.Core;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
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
    private readonly SemaphoreSlim _conversionLock = new(1, 1);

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

    public MainWindow()
    {
        InitializeComponent();
        Directory.CreateDirectory(_dataDirectory);
        _settings = LoadSettings();
        _paths = new LauncherPaths(_dataDirectory, _settings.InstanceDirectory);
        _paths.EnsureCreated();
        _history = new RunHistoryStore(_paths.HistoryFile);
        _conversionQueue = new ConversionQueue(Path.Combine(_dataDirectory, "conversion-queue.json"));
        var recovered = _history.RecoverInterruptedRuns();
        LoadProfile();
        LoadEvent();
        ApplySettingsToUi();
        RefreshHistoryText();
        CheckIntegrity();
        if (recovered > 0)
            StatusText.Text = $"{recovered} run(s) interrompue(s) récupérée(s) dans l'historique";
        _ = ProcessConversionQueueAsync();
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
            EnsureOfficialPack();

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

            ModPack.InstallAndVerifyStrict(_paths.PackDirectory, _paths.ManifestFile, _paths.InstanceModsDirectory);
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

    private async void Finish_Click(object sender, RoutedEventArgs e)
    {
        if (!_runActive || _session is null) return;
        _session.Finish();
        await CompleteRunAsync();
    }

    private async void Abandon_Click(object sender, RoutedEventArgs e)
    {
        if (!_runActive || _session is null) return;
        _session.Abandon();
        await CompleteRunAsync();
    }

    private void Split_Click(object sender, RoutedEventArgs e)
    {
        if (!_runActive || _session is null) return;
        var split = _session.AddSplit($"Split {_session.Record.Splits.Count + 1}");
        _history.Update(_session.Record);
        StatusText.Text = $"{split.Name} · {RunSession.FormatTime(TimeSpan.FromMilliseconds(split.ElapsedMilliseconds))}";
    }

    /// <summary>
    /// Pack officiel strict : si aucun manifeste n'existe encore, il est créé une fois
    /// à partir des mods fournis avec le launcher. Ensuite, seul le manifeste fait foi :
    /// tout jar absent, modifié ou supplémentaire dans l'instance bloque le lancement.
    /// </summary>
    private void EnsureOfficialPack()
    {
        Directory.CreateDirectory(_paths.PackDirectory);
        if (!File.Exists(_paths.ManifestFile))
        {
            foreach (var fileName in new[] { MenuModFileName, TimerModFileName })
            {
                var destination = Path.Combine(_paths.PackDirectory, fileName);
                if (File.Exists(destination)) continue;
                var source = FindModSource(fileName, includeDownloads: fileName == TimerModFileName)
                    ?? throw new FileNotFoundException(
                        fileName == TimerModFileName
                            ? $"Mod de chronomètre manquant. Placez {TimerModFileName} dans Téléchargements ou dans le pack officiel."
                            : "Le mod du launcher n'est pas inclus. Recompilez SpeedrunLauncherMod et publiez le launcher avec son dossier mods.");
                File.Copy(source, destination, overwrite: false);
            }
            var timerPath = Path.Combine(_paths.PackDirectory, TimerModFileName);
            if (!Hashing.Sha1(timerPath).Equals(TimerModSha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Le fichier {TimerModFileName} n'est pas la version 1.4.4 attendue.");
            var manifest = ModPack.CreateManifestFromPackDirectory(
                _paths.PackDirectory, MinecraftVersion, FabricLoaderVersion,
                [MenuModFileName, TimerModFileName]);
            ModPack.SaveManifest(_paths.ManifestFile, manifest);
            return;
        }

        // Manifeste existant : on peut recopier un fichier du pack depuis le bundle
        // uniquement s'il correspond exactement au hash du manifeste.
        var existing = ModPack.LoadManifest(_paths.ManifestFile);
        foreach (var entry in existing.Mods)
        {
            var destination = Path.Combine(_paths.PackDirectory, entry.File);
            if (File.Exists(destination)) continue;
            var source = FindModSource(entry.File, includeDownloads: false);
            if (source is not null &&
                Hashing.Sha256(source).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                File.Copy(source, destination, overwrite: false);
        }
    }

    private static string? FindModSource(string fileName, bool includeDownloads)
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "mods", fileName),
            Path.Combine(AppContext.BaseDirectory, fileName),
            Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "SpeedrunLauncherMod", "build", "libs", fileName)),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SpeedrunLauncher", "mods", fileName)
        };
        if (includeDownloads)
        {
            candidates.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads", fileName));
        }
        return candidates.FirstOrDefault(File.Exists);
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
            FinishButton.Visibility = Visibility.Visible;
            AbandonButton.Visibility = Visibility.Visible;
            SplitButton.Visibility = Visibility.Visible;
            StatusText.Text = "Run lancée · enregistrement actif";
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
        FinishButton.Visibility = Visibility.Collapsed;
        AbandonButton.Visibility = Visibility.Collapsed;
        SplitButton.Visibility = Visibility.Collapsed;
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
            _ = ProcessConversionQueueAsync();
            await SendDiscordResultAsync(record);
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
        foreach (var arg in FfmpegArguments.Capture(_settings.Recording, _originalRecording))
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
            var details = string.IsNullOrWhiteSpace(error) ? "" : Environment.NewLine + error.Trim();
            throw new InvalidOperationException(
                $"FFmpeg n'a pas commencé à capturer l'écran.{details}", ex);
        }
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
                throw new InvalidOperationException(
                    $"FFmpeg s'est arrêté avec le code {recorder.ExitCode}.{Environment.NewLine}{error.Trim()}");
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
                try
                {
                    if (!File.Exists(job.InputFile))
                        throw new FileNotFoundException("Vidéo originale introuvable.", job.InputFile);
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
                    _conversionQueue.Mark(job.RunId, "done");
                    await Dispatcher.InvokeAsync(() =>
                        StatusText.Text = $"Conversion terminée · {Path.GetFileName(job.OutputFile)}");
                }
                catch (Exception ex)
                {
                    _conversionQueue.Mark(job.RunId, "failed", ex.Message);
                    await Dispatcher.InvokeAsync(() =>
                        StatusText.Text = "Conversion en échec · voir la file de conversion");
                }
            }
        }
        finally
        {
            _conversionLock.Release();
        }
    }

    private static string? FindExecutable(string fileName)
    {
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

    private async Task SendDiscordResultAsync(RunRecord? record)
    {
        // Webhook existant uniquement : aucun bot Discord n'est créé ou modifié ici.
        if (record is null || !Validation.IsDiscordWebhook(_eventConfig.DiscordWebhook)) return;

        var payload = new
        {
            content = $"**Run terminée** — {record.Username}",
            embeds = new[]
            {
                new
                {
                    title = "Résultat Speedrun",
                    color = 5644958,
                    fields = new[]
                    {
                        new { name = "Pseudo", value = record.Username, inline = true },
                        new { name = "Catégorie", value = record.CategoryName, inline = true },
                        new { name = "Seed", value = record.Seed, inline = true },
                        new { name = "Version", value = record.MinecraftVersion, inline = true },
                        new
                        {
                            name = "Temps launcher",
                            value = record.FinalTime is null ? "—" : RunSession.FormatTime(record.FinalTime.Value),
                            inline = true
                        },
                        new { name = "Statut", value = record.Status.ToString(), inline = false }
                    }
                }
            }
        };

        try
        {
            using var client = new HttpClient();
            await client.PostAsJsonAsync(_eventConfig.DiscordWebhook, payload);
        }
        catch
        {
            StatusText.Text = "Run terminée · Discord indisponible";
        }
    }

    private void CheckIntegrity()
    {
        if (!File.Exists(_paths.ManifestFile))
        {
            IntegrityText.Text = "Pack officiel à initialiser au premier lancement";
            StatusText.Text = "Instance isolée prête";
            return;
        }
        try
        {
            var manifest = ModPack.LoadManifest(_paths.ManifestFile);
            IntegrityText.Text = $"Pack officiel strict · {manifest.Mods.Count} mod(s)";
            StatusText.Text = "Instance isolée prête";
        }
        catch
        {
            IntegrityText.Text = "Pack officiel à vérifier";
            StatusText.Text = "Manifeste officiel illisible ou invalide";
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
}
