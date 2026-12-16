using Microsoft.Win32;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.ModLoaders.FabricMC;
using CmlLib.Core.ProcessBuilder;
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
    private const string EventSeed = "3970080857894574269";
    private const string MenuModFileName = "speedrunlauncher-menu-1.0.0.jar";
    private const string TimerModFileName = "timer-for-speedruns-v1.4.4.jar";
    private const string TimerModSha1 = "4480E8E8AF45C39645AE4EB6AB03F21D547FAF9F";
    private static readonly HttpClient FabricHttpClient = new();

    private readonly string _dataDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "SpeedrunLauncher");
    private readonly string _profileFile;
    private readonly string _eventFile;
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
        _profileFile = Path.Combine(_dataDirectory, "profile.json");
        _eventFile = Path.Combine(_dataDirectory, "event.json");
        LoadProfile();
        LoadEvent();
        CheckIntegrity();
        VersionValue.LostFocus += (_, _) => SaveEvent();
        SeedValue.LostFocus += (_, _) => SaveEvent();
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
            using var stream = File.OpenRead(dialog.FileName);
            if (stream.Length < 24)
                throw new InvalidDataException("Le fichier PNG est invalide.");

            Span<byte> header = stackalloc byte[24];
            stream.ReadExactly(header);
            byte[] signature = [137, 80, 78, 71, 13, 10, 26, 10];
            if (!header[..8].SequenceEqual(signature))
                throw new InvalidDataException("Le fichier sélectionné n'est pas un PNG valide.");

            int width = ReadBigEndianInt(header.Slice(16, 4));
            int height = ReadBigEndianInt(header.Slice(20, 4));
            if (!((width == 64 && height == 64) || (width == 64 && height == 32)))
                throw new InvalidDataException("Dimensions acceptées : 64×64 ou 64×32 pixels.");

            var destination = Path.Combine(_dataDirectory, "skin.png");
            File.Copy(dialog.FileName, destination, true);
            _skinPath = destination;
            ShowSkinPreview(destination);
            SkinStatus.Text = $"Skin importé : {Path.GetFileName(dialog.FileName)}";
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

    private static int ReadBigEndianInt(ReadOnlySpan<byte> bytes) =>
        (bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3];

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
        if (string.IsNullOrWhiteSpace(username) ||
            username.Length > 16 ||
            username.Any(c =>
                !((c >= 'A' && c <= 'Z') ||
                  (c >= 'a' && c <= 'z') ||
                  (c >= '0' && c <= '9') ||
                  c == '_')))
        {
            MessageBox.Show("Le pseudo doit contenir 1 à 16 lettres, chiffres ou underscores.",
                "Pseudo invalide", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var version = VersionValue.Text.Trim();
        var seed = SeedValue.Text.Trim();
        if (!string.Equals(version, MinecraftVersion, StringComparison.Ordinal))
        {
            MessageBox.Show($"Cet événement utilise Minecraft {MinecraftVersion}.",
                "Version non prise en charge", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!long.TryParse(seed, out _))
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

        var manifestFile = Path.Combine(_dataDirectory, "mods", "manifest.json");
        if (File.Exists(manifestFile))
        {
            var integrityError = VerifyMods();
            if (integrityError is not null)
            {
                MessageBox.Show(integrityError,
                    "Pack officiel non conforme", MessageBoxButton.OK, MessageBoxImage.Stop);
                StatusText.Text = "Lancement bloqué · intégrité des mods invalide";
                CheckIntegrity();
                return;
            }
        }

        _launchInProgress = true;
        LaunchButton.IsEnabled = false;
        try
        {
            SaveProfile();
            SaveEvent();

            StatusText.Text = $"Préparation de Minecraft {version}...";
            var minecraftDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
            var minecraftPath = new MinecraftPath(minecraftDirectory);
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
            EnsureRequiredMods(minecraftDirectory);

            PrepareRunSignal(minecraftDirectory, seed);
            StatusText.Text = "Démarrage de Minecraft...";
            var process = await minecraftLauncher.BuildProcessAsync(FabricProfileId, new MLaunchOption
            {
                Session = MSession.CreateOfflineSession(username),
                MaximumRamMb = 4096
            });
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
                $"Impossible de lancer Minecraft directement.\n\n{ex.Message}\n\nVérifiez que les fichiers Minecraft de la version sélectionnée peuvent être téléchargés ou réparés.",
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
        if (!_runActive) return;

        await CompleteRunAsync();
    }

    private void EnsureRequiredMods(string minecraftDirectory)
    {
        var modsDirectory = Path.Combine(minecraftDirectory, "mods");
        Directory.CreateDirectory(modsDirectory);

        var timerPath = Path.Combine(modsDirectory, TimerModFileName);
        var timerSource = FindModSource(TimerModFileName, includeDownloads: true);
        if (!File.Exists(timerPath) ||
            !Sha1(timerPath).Equals(TimerModSha1, StringComparison.OrdinalIgnoreCase))
        {
            if (timerSource is null)
                throw new FileNotFoundException(
                    $"Mod de chronomètre manquant ou invalide. Placez {TimerModFileName} dans Téléchargements.");
            if (!Sha1(timerSource).Equals(TimerModSha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Le fichier source {TimerModFileName} n'est pas la version 1.4.4 attendue.");
            File.Copy(timerSource, timerPath, true);
        }

        if (!Sha1(timerPath).Equals(TimerModSha1, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Le fichier {TimerModFileName} n'est pas la version 1.4.4 attendue.");

        var menuSource = FindModSource(MenuModFileName, includeDownloads: false)
            ?? throw new FileNotFoundException(
                "Le mod du launcher n'est pas inclus. Recompilez SpeedrunLauncherMod et publiez le launcher avec son dossier mods.");
        var menuPath = Path.Combine(modsDirectory, MenuModFileName);
        if (!File.Exists(menuPath) || !Sha256(menuPath).Equals(Sha256(menuSource), StringComparison.OrdinalIgnoreCase))
            File.Copy(menuSource, menuPath, true);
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

    private void PrepareRunSignal(string minecraftDirectory, string seed)
    {
        StopRunSignalListener();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var configDirectory = Path.Combine(minecraftDirectory, "config");
            Directory.CreateDirectory(configDirectory);
            File.WriteAllText(
                Path.Combine(configDirectory, "speedrunlauncher.properties"),
                $"seed={seed}{Environment.NewLine}signal-port={port}{Environment.NewLine}signal-token={token}{Environment.NewLine}",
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
        var listener = _runSignalListener
            ?? throw new InvalidOperationException("Le signal de run n'a pas été préparé.");
        var cancellation = _runSignalCancellation
            ?? throw new InvalidOperationException("Le signal de run n'a pas été préparé.");
        var token = cancellation.Token;
        var expectedToken = _runSignalToken
            ?? throw new InvalidOperationException("Le jeton de run n'a pas été préparé.");

        try
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, false, 128, true);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), 128, true)
                {
                    AutoFlush = true
                };
                var receivedToken = await reader.ReadLineAsync(token);
                if (!string.Equals(receivedToken, expectedToken, StringComparison.Ordinal))
                    continue;

                var beginOperation = await Dispatcher.InvokeAsync(BeginRunAsync);
                var recordingStarted = await beginOperation;
                await writer.WriteLineAsync(recordingStarted
                    ? "STARTED"
                    : "ERROR L'enregistrement de l'écran n'a pas démarré.");
                if (recordingStarted)
                {
                    StopRunSignalListener();
                    return;
                }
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
                MessageBox.Show(
                    ex.Message,
                    "Signal de run indisponible",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            });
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

    private async Task<bool> BeginRunAsync()
    {
        if (_runActive)
            return true;

        try
        {
            await StartRecordingAsync();
            _runActive = true;
            FinishButton.Visibility = Visibility.Visible;
            StatusText.Text = "Run lancée · enregistrement de l'écran actif";
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Run non démarrée · enregistrement indisponible";
            MessageBox.Show(
                $"La run n'a pas été démarrée, car l'enregistrement de l'écran n'a pas pu commencer.\n\n{ex.Message}",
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
        try
        {
            await Task.WhenAll(outputCaptureTasks);
        }
        catch (Exception ex)
        {
            captureError = ex;
        }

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
            if (_runActive)
                _ = CompleteRunAsync();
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
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite,
            4096,
            useAsync: true);
        await using var writer = new StreamWriter(stream);
        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
            await writer.WriteLineAsync(line);
    }

    private async Task CompleteRunAsync()
    {
        _runActive = false;
        FinishButton.Visibility = Visibility.Collapsed;
        StatusText.Text = "Run terminée · finalisation de la vidéo...";
        try
        {
            await StopRecordingAsync();
            await ConvertRecordingAsync();
            StatusText.Text = _originalRecording is null
                ? "Run terminée · aucune vidéo n'a été enregistrée"
                : "Run terminée · vidéo finalisée";
            await SendDiscordResultAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Run terminée · erreur de traitement vidéo";
            MessageBox.Show(
                $"La run est terminée, mais le traitement de la vidéo a échoué.\n\n{ex.Message}",
                "Traitement de la vidéo",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private async Task StartRecordingAsync()
    {
        var ffmpeg = FindExecutable("ffmpeg.exe")
            ?? throw new FileNotFoundException(
                "FFmpeg est introuvable. Installez ffmpeg.exe dans %LOCALAPPDATA%\\SpeedrunLauncher ou ajoutez-le au PATH.");

        var runsDirectory = Path.Combine(_dataDirectory, "runs");
        Directory.CreateDirectory(runsDirectory);
        var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + "_" + Guid.NewGuid().ToString("N")[..8];
        _originalRecording =
            Path.Combine(runsDirectory, $"{stamp}_{Sanitize(UsernameBox.Text)}_original.mp4");

        var info = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("-hide_banner");
        info.ArgumentList.Add("-loglevel");
        info.ArgumentList.Add("error");
        info.ArgumentList.Add("-y");
        info.ArgumentList.Add("-f");
        info.ArgumentList.Add("gdigrab");
        info.ArgumentList.Add("-framerate");
        info.ArgumentList.Add("60");
        info.ArgumentList.Add("-i");
        info.ArgumentList.Add("desktop");
        info.ArgumentList.Add("-progress");
        info.ArgumentList.Add("pipe:1");
        info.ArgumentList.Add("-stats_period");
        info.ArgumentList.Add("0.5");
        info.ArgumentList.Add("-c:v");
        info.ArgumentList.Add("libx264");
        info.ArgumentList.Add("-pix_fmt");
        info.ArgumentList.Add("yuv420p");
        info.ArgumentList.Add(_originalRecording);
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
                $"FFmpeg n'a pas commencé à capturer l'écran.{details}",
                ex);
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
                try
                {
                    await recorder.StandardInput.WriteLineAsync("q");
                }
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
                    if (progressTask is not null)
                        await progressTask;
                    if (errorTask is not null)
                        await errorTask;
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

    private async Task ConvertRecordingAsync()
    {
        if (_originalRecording is null || !File.Exists(_originalRecording))
            return;
        var ffmpeg = FindExecutable("ffmpeg.exe")
            ?? throw new FileNotFoundException("FFmpeg est introuvable pour la conversion de la vidéo.");

        var converted = Path.Combine(
            Path.GetDirectoryName(_originalRecording)!,
            Path.GetFileNameWithoutExtension(_originalRecording) + "_720p30.mp4");
        var info = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        info.ArgumentList.Add("-y");
        info.ArgumentList.Add("-i");
        info.ArgumentList.Add(_originalRecording);
        info.ArgumentList.Add("-vf");
        info.ArgumentList.Add("scale=1280:720,fps=30");
        info.ArgumentList.Add("-c:v");
        info.ArgumentList.Add("libx264");
        info.ArgumentList.Add("-b:v");
        info.ArgumentList.Add("3500k");
        info.ArgumentList.Add("-pix_fmt");
        info.ArgumentList.Add("yuv420p");
        info.ArgumentList.Add(converted);
        using var process = Process.Start(info);
        if (process is null)
            throw new InvalidOperationException("FFmpeg n'a pas pu démarrer la conversion.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"La conversion FFmpeg a échoué avec le code {process.ExitCode}.");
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

    private async Task SendDiscordResultAsync()
    {
        var config = LoadEventConfig();
        if (config is null || string.IsNullOrWhiteSpace(config.DiscordWebhook)) return;

        var payload = new
        {
            content = $"**Run terminée** — {UsernameBox.Text.Trim()}",
            embeds = new[]
            {
                new
                {
                    title = "Résultat Speedrun",
                    color = 5644958,
                    fields = new[]
                    {
                        new { name = "Pseudo", value = UsernameBox.Text.Trim(), inline = true },
                        new { name = "Seed", value = config.Seed, inline = true },
                        new { name = "Version", value = config.Version, inline = true },
                        new { name = "Statut", value = "En attente de validation", inline = false }
                    }
                }
            }
        };

        try
        {
            using var client = new HttpClient();
            await client.PostAsJsonAsync(config.DiscordWebhook, payload);
        }
        catch
        {
            StatusText.Text = "Run terminée · Discord indisponible";
        }
    }

    private string? VerifyMods()
    {
        var minecraftDirectory =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
        var modsDirectory = Path.Combine(minecraftDirectory, "mods");
        var manifestFile = Path.Combine(_dataDirectory, "mods", "manifest.json");

        if (!Directory.Exists(modsDirectory))
            return "Le dossier mods de Minecraft est introuvable.";
        if (!File.Exists(manifestFile))
            return "manifest.json du pack officiel introuvable.";

        ManifestEntry[] entries;
        try
        {
            entries = JsonSerializer.Deserialize<ManifestEntry[]>(File.ReadAllText(manifestFile)) ?? [];
        }
        catch
        {
            return "Le manifeste officiel est illisible.";
        }

        var officialNames = new HashSet<string>(
            entries.Select(entry => entry.File),
            StringComparer.OrdinalIgnoreCase);
        foreach (var jar in Directory.EnumerateFiles(modsDirectory, "*.jar", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(jar);
            var entry = entries.FirstOrDefault(item =>
                item.File.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                if (name.Equals(TimerModFileName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!Sha1(jar).Equals(TimerModSha1, StringComparison.OrdinalIgnoreCase))
                        return $"Version du chronomètre invalide : {name}";
                    officialNames.Remove(name);
                    continue;
                }

                if (name.Equals(MenuModFileName, StringComparison.OrdinalIgnoreCase))
                {
                    var source = FindModSource(MenuModFileName, includeDownloads: false);
                    if (source is null ||
                        !Sha256(jar).Equals(Sha256(source), StringComparison.OrdinalIgnoreCase))
                        return $"Mod du launcher manquant ou modifié : {name}";
                    officialNames.Remove(name);
                    continue;
                }

                return $"Mod non autorisé détecté : {name}";
            }
            if (!entry.Sha256.Equals(Sha256(jar), StringComparison.OrdinalIgnoreCase))
                return $"Checksum invalide : {name}";
            officialNames.Remove(name);
        }

        if (officialNames.Count > 0)
            return $"Mod officiel manquant : {officialNames.First()}";
        return null;
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string Sha1(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA1.HashData(stream));
    }

    private void CheckIntegrity()
    {
        var manifestFile = Path.Combine(_dataDirectory, "mods", "manifest.json");
        if (!File.Exists(manifestFile))
        {
            IntegrityText.Text = "Mode solo hors ligne";
            StatusText.Text = "Minecraft prêt · aucun compte Microsoft requis";
            return;
        }

        var error = VerifyMods();
        if (error is null)
        {
            IntegrityText.Text = "Pack officiel vérifié";
            IntegrityBanner.Background =
                (System.Windows.Media.Brush)FindResource("AccentBrush");
        }
        else
        {
            IntegrityText.Text = "Pack officiel à vérifier";
            StatusText.Text = "En attente du pack officiel";
        }
    }

    private void SaveProfile()
    {
        var profile = new PlayerProfile
        {
            Username = UsernameBox.Text.Trim(),
            SkinFile = _skinPath is null ? null : "skin.png"
        };
        File.WriteAllText(_profileFile,
            JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true }));
    }

    private void LoadProfile()
    {
        if (!File.Exists(_profileFile)) return;
        try
        {
            var profile = JsonSerializer.Deserialize<PlayerProfile>(File.ReadAllText(_profileFile));
            if (profile is null) return;
            if (!string.IsNullOrWhiteSpace(profile.Username))
                UsernameBox.Text = profile.Username;

            var savedSkin = Path.Combine(_dataDirectory, "skin.png");
            if (profile.SkinFile == "skin.png" && File.Exists(savedSkin))
            {
                _skinPath = savedSkin;
                ShowSkinPreview(savedSkin);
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
        var existing = LoadEventConfig();
        var config = new EventConfig
        {
            Version = VersionValue.Text.Trim(),
            Seed = SeedValue.Text.Trim(),
            DiscordWebhook = existing?.DiscordWebhook
        };
        File.WriteAllText(_eventFile,
            JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));
    }

    private void LoadEvent()
    {
        var config = LoadEventConfig();
        if (config is null)
        {
            if (File.Exists(_eventFile))
            {
                _eventConfigurationError = true;
                StatusText.Text = "Configuration d'événement illisible";
            }
            return;
        }

        VersionValue.Text = config.Version;
        SeedValue.Text = config.Seed;
    }

    private EventConfig? LoadEventConfig()
    {
        if (!File.Exists(_eventFile)) return null;
        try
        {
            return JsonSerializer.Deserialize<EventConfig>(File.ReadAllText(_eventFile));
        }
        catch
        {
            return null;
        }
    }

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Where(c => !invalid.Contains(c)).ToArray());
    }

    private sealed class PlayerProfile
    {
        public string Username { get; set; } = "SpeedRunner";
        public string? SkinFile { get; set; }
    }

    private sealed class EventConfig
    {
        public string Version { get; set; } = "26.3";
        public string Seed { get; set; } = EventSeed;
        public string? DiscordWebhook { get; set; }
    }

    private sealed class ManifestEntry
    {
        public string File { get; set; } = "";
        public string Sha256 { get; set; } = "";
    }
}
