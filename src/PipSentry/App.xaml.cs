using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Input;
using PipSentry.Capture;
using PipSentry.Interop;
using PipSentry.Platform;
using PipSentry.Services;
using PipSentry.Views;

namespace PipSentry;

public partial class App : Application
{
    private static Mutex? _instanceMutex;
    private static EventWaitHandle? _activateSignal;
    private static DateTime _lastToastAt;
    private static string _lastToastText = string.Empty;
    private static bool _isExiting;
    private static readonly System.Collections.Generic.List<(int Id, string Action)> HotkeyIds = new();

    public static AppSettings Settings { get; private set; } = new();
    public static HotkeyHost? Hotkeys { get; private set; }
    public static TrayService? Tray { get; private set; }
    public static ShellWindow? Shell { get; private set; }
    public static MonitorWindow? Monitor { get; private set; }
    public static KeepAliveService KeepAlive { get; } = new();
    public static CaptureController? MonitorController => null;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => AppLog.Write("fatal: " + args.ExceptionObject);

        // Single frame dump: PipSentry.exe --grab <png> [--scale WxH] [--region x,y,w,h]
        var grabPath = GetArg(e.Args, "--grab");
        if (!string.IsNullOrWhiteSpace(grabPath))
        {
            Settings = SettingsStore.Load();
            Loc.Apply(Settings.Language);
            ThemeManager.Apply(Settings.Theme);
            GrabFrame(grabPath!, GetArg(e.Args, "--scale"), GetArg(e.Args, "--region"));
            Current.Shutdown();
            return;
        }

        // Capture benchmark: PipSentry.exe --bench <report.txt> [--fps 60] [--region x,y,w,h]
        var benchPath = GetArg(e.Args, "--bench");
        if (!string.IsNullOrWhiteSpace(benchPath))
        {
            Settings = SettingsStore.Load();
            Loc.Apply(Settings.Language);
            ThemeManager.Apply(Settings.Theme);
            RunBench(benchPath!, GetArg(e.Args, "--fps"), GetArg(e.Args, "--region"),
                GetArg(e.Args, "--scale"), e.Args.Contains("--paused"), GetArg(e.Args, "--seconds"),
                e.Args.Contains("--warmup"));
            Current.Shutdown();
            return;
        }

        // Live screenshot: PipSentry.exe --shot <png> [--monitor]
        if (GetArg(e.Args, "--shot") is { } shotPath)
        {
            try
            {
                if (GetArg(e.Args, "--lang") is { } shotLang && !string.IsNullOrWhiteSpace(shotLang))
                {
                    Settings.Language = Loc.Normalize(shotLang);
                    Loc.Apply(Settings.Language);
                }

                var wantMonitor = e.Args.Contains("--monitor");
                if (wantMonitor)
                {
                    var source = WindowCatalog.Enumerate().FirstOrDefault(w => !w.IsDisplay && !w.IsMinimized)
                                 ?? WindowCatalog.Enumerate().FirstOrDefault(w => w.IsDisplay);
                    if (source is not null) StartMonitoring(source);
                }
                else
                {
                    Shell = new ShellWindow();
                    Shell.Show();
                }

                var shotFrame = new DispatcherFrame();
                var shotTimer = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background,
                    (_, _) => shotFrame.Continue = false, Current.Dispatcher);
                shotTimer.Start();
                Dispatcher.PushFrame(shotFrame);

                var target = wantMonitor ? (Window?)Monitor : Shell;
                if (target is not null) SaveWindowShot(target, shotPath);
                AppLog.Write("shot: " + shotPath);
            }
            catch (Exception ex)
            {
                AppLog.Write("shot failed: " + ex);
            }

            Shutdown();
            return;
        }

        // Headless update apply: PipSentry.exe --applylatest
        if (e.Args.Contains("--applylatest"))
        {
            try
            {
                var release = UpdateService.CheckAsync().GetAwaiter().GetResult();
                var asset = release?.Portable ?? release?.Msi;
                if (release is not null && asset is not null && UpdateService.IsNewer(UpdateService.CurrentVersion, release.Version))
                {
                    var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PipSentry", "updates");
                    var target = System.IO.Path.Combine(folder, asset.Name);
                    UpdateService.DownloadAsync(asset, target, null).GetAwaiter().GetResult();
                    AppLog.Write($"applylatest: {release.Version} -> {target}");
                    UpdateService.LaunchInstaller(target, asset.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    AppLog.Write("applylatest: nothing newer");
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("applylatest failed: " + ex.Message);
            }

            Shutdown();
            return;
        }

        // Release check: PipSentry.exe --checkupdate
        if (e.Args.Contains("--checkupdate"))
        {
            try
            {
                var release = UpdateService.CheckAsync().GetAwaiter().GetResult();
                AppLog.Write(release is null
                    ? "checkupdate: no release"
                    : $"checkupdate: latest={release.Version} tag={release.Tag} assets={release.Msi?.Name ?? "-"}, {release.Portable?.Name ?? "-"}");
            }
            catch (Exception ex)
            {
                AppLog.Write("checkupdate failed: " + ex.Message);
            }

            Shutdown();
            return;
        }

        // DWM thumbnail probe: PipSentry.exe --thumbtest <png>
        var thumbPath = GetArg(e.Args, "--thumbtest");
        if (thumbPath is not null)
        {
            try
            {
                RunThumbTest(thumbPath);
            }
            catch (Exception ex)
            {
                AppLog.Write("thumbtest failed: " + ex);
            }

            Shutdown();
            return;
        }

        // Headless UI render: PipSentry.exe --render <png> [--lang zh-Hant|zh-Hans|en-US] [--theme Dark|Light]
        var renderPath = GetArg(e.Args, "--render");
        if (!string.IsNullOrWhiteSpace(renderPath))
        {
            Settings = SettingsStore.Load();
            Settings.Language = GetArg(e.Args, "--lang") ?? (string.IsNullOrWhiteSpace(Settings.Language) ? Loc.DetectSystem() : Settings.Language);
            Loc.Apply(Settings.Language);
            ThemeManager.Apply(GetArg(e.Args, "--theme") ?? Settings.Theme);
            try
            {
                RenderShell(renderPath!, GetArg(e.Args, "--window"));
            }
            catch (Exception ex)
            {
                AppLog.Write("render failed: " + ex);
            }
            Current.Shutdown();
            return;
        }

        _instanceMutex = new Mutex(true, @"Local\PipSentry.SingleInstance", out var created);
        if (!created)
        {
            try
            {
                using var signal = EventWaitHandle.OpenExisting(@"Local\PipSentry.Activate");
                signal.Set();
            }
            catch (Exception)
            {
            }

            Shutdown();
            return;
        }

        _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PipSentry.Activate");
        var activateThread = new Thread(() =>
        {
            while (true)
            {
                _activateSignal.WaitOne();
                Current.Dispatcher.BeginInvoke(new Action(ActivateExisting));
            }
        })
        {
            IsBackground = true,
            Name = "PipSentry activate listener",
        };
        activateThread.Start();

        Settings = SettingsStore.Load();
        if (string.IsNullOrWhiteSpace(Settings.Language)) Settings.Language = Loc.DetectSystem();
        Loc.Apply(Settings.Language);
        ThemeManager.Apply(Settings.Theme);
        KeepAliveService.OptOutOfPowerThrottling();
        AppLog.Write("startup");

        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Write("unhandled: " + args.Exception);
            if (Shell is null)
            {
                args.Handled = true;
                AppLog.Write("fatal startup failure");
                ShutdownApp();
                return;
            }

            Toast(L.Get("MsgUnexpected") + args.Exception.Message);
            args.Handled = true;
        };

        Shell = new ShellWindow();
        Shell.Show();

        Hotkeys = new HotkeyHost();
        Hotkeys.Pressed += OnHotkey;
        RegisterHotkeys();

        Tray = new TrayService();
        Tray.ShowShellRequested += ShowShell;
        Tray.ShowMonitorRequested += ToggleMonitorVisibility;
        Tray.PauseToggleRequested += () => Monitor?.TogglePause();
        Tray.AutostartToggled += enabled => AutostartService.SetEnabled(enabled);
        Tray.CheckUpdatesRequested += ShowSettingsWindow;
        Tray.ExitRequested += ShutdownApp;

        var lastCheck = Settings.LastUpdateCheckUtc;
        if (Settings.AutoCheckUpdates && (lastCheck is null || DateTime.UtcNow - lastCheck.Value > TimeSpan.FromHours(24)))
        {
            var updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            updateTimer.Tick += (_, _) =>
            {
                updateTimer.Stop();
                _ = CheckForUpdatesAsync(false);
            };
            updateTimer.Start();
        }
    }

    public static bool RegisterHotkeys()
    {
        if (Hotkeys is null) return false;

        foreach (var (id, _) in HotkeyIds) Hotkeys.Unregister(id);
        HotkeyIds.Clear();

        var failed = false;
        failed |= !AddHotkey("toggle", Settings.HotkeyToggle);
        failed |= !AddHotkey("pause", Settings.HotkeyPause);
        failed |= !AddHotkey("shot", Settings.HotkeyScreenshot);
        failed |= !AddHotkey("back", Settings.HotkeyBack);
        failed |= !AddHotkey("through", Settings.HotkeyThrough);
        failed |= !AddHotkey("next", Settings.HotkeyNextPreset);
        return !failed;
    }

    private static bool AddHotkey(string action, string combo)
    {
        if (!HotkeyBinding.TryParse(combo, out var modifiers, out var key)) return false;
        var id = Hotkeys!.Register(modifiers, key);
        if (id == 0)
        {
            AppLog.Write($"hotkey unavailable: {action} = {combo}");
            return false;
        }

        HotkeyIds.Add((id, action));
        return true;
    }

    private static void OnHotkey(int id)
    {
        var action = string.Empty;
        foreach (var entry in HotkeyIds)
        {
            if (entry.Id == id) { action = entry.Action; break; }
        }

        switch (action)
        {
            case "toggle": ToggleMonitorVisibility(); break;
            case "pause": Monitor?.TogglePause(); break;
            case "shot": Monitor?.SaveScreenshot(); break;
            case "back": ShowShell(); break;
            case "through": Monitor?.ToggleClickThrough(); break;
            case "next": Shell?.CycleProfile(); break;
        }
    }

    private static void ConfigureSource(WindowInfo source)
    {
        Settings.LastSourceKey = source.Key;
        Settings.LastSourceTitle = source.Title;
        SettingsStore.Save(Settings);

        if (Settings.OptimizeTargetApp && !string.IsNullOrWhiteSpace(source.ExecutablePath))
        {
            KeepAliveService.DisableWindowedGameOptimizations(source.ExecutablePath);
        }
    }

    public static void ApplyMonitoringPreset(WindowInfo source)
    {
        if (Monitor is null) return;
        ConfigureSource(source);
        Monitor.Apply(source, Settings, preserveWindow: true);
        KeepAlive.Update(Settings.PreventSleep, Settings.NudgeTarget, source.Handle);
    }

    public static void StartMonitoring(WindowInfo source)
    {
        ConfigureSource(source);
        if (Monitor is null)
        {
            Monitor = new MonitorWindow();
            Monitor.Closed += OnMonitorClosed;
        }

        Monitor.Apply(source, Settings);
        Monitor.Show();
        Monitor.Activate();

        Shell?.Hide();
        KeepAlive.Start(Settings.PreventSleep, Settings.NudgeTarget, source.Handle);
        AppLog.Write($"monitor start: {source.Title}");
    }

    private static void OnMonitorClosed(object? sender, EventArgs e)
    {
        KeepAlive.Stop();
        Monitor = null;
        if (_isExiting) return;
        ShowShell();
    }

    public static void ShowSettingsWindow()
    {
        foreach (Window open in Current.Windows)
        {
            if (open is SettingsWindow existing)
            {
                existing.Show();
                existing.Activate();
                return;
            }
        }

        var window = new SettingsWindow { Owner = Shell is { IsVisible: true } ? Shell : null };
        window.Show();
        window.Activate();
    }

    private static async Task CheckForUpdatesAsync(bool manual)
    {
        try
        {
            Settings.LastUpdateCheckUtc = DateTime.UtcNow;
            SettingsStore.Save(Settings);

            var release = await UpdateService.CheckAsync();
            if (release is null)
            {
                if (manual) Toast(L.Get("UpdateFailed").Replace("{0}", "HTTP"));
                return;
            }

            if (!UpdateService.IsNewer(UpdateService.CurrentVersion, release.Version))
            {
                if (manual) Toast(L.Get("UpdateLatest"));
                return;
            }

            if (manual)
            {
                ShowSettingsWindow();
                return;
            }

            // Never open a window on its own: notify once per version, the user decides.
            if (Settings.LastNotifiedUpdate == release.Tag) return;
            Settings.LastNotifiedUpdate = release.Tag;
            SettingsStore.Save(Settings);
            Toast(L.Format("UpdateAvailable",
                UpdateService.Normalize(UpdateService.CurrentVersion).ToString(3),
                release.Version.ToString(3)));
        }
        catch (Exception ex)
        {
            AppLog.Write("update check failed: " + ex.Message);
            if (manual) Toast(L.Format("UpdateFailed", ex.Message));
        }
    }

    public static void ShowShell()
    {
        if (Shell is null) return;
        Monitor?.Hide();
        KeepAlive.Stop();
        if (!Shell.IsVisible) Shell.Show();
        if (Shell.WindowState == WindowState.Minimized) Shell.WindowState = WindowState.Normal;
        Shell.Activate();
        Shell.RefreshFromSettings();
    }

    public static void ToggleMonitorVisibility()
    {
        if (Monitor is null)
        {
            ShowShell();
            return;
        }

        if (Monitor.IsVisible)
        {
            Monitor.Hide();
            Shell?.Show();
            Shell?.Activate();
        }
        else
        {
            Monitor.Show();
            Monitor.Activate();
            Shell?.Hide();
        }
    }

    public static void CloseMonitor()
    {
        if (Monitor is null) return;
        Monitor.Close();
    }

    public static void Toast(string message)
    {
        var now = DateTime.UtcNow;
        if (message == _lastToastText && (now - _lastToastAt).TotalSeconds < 3) return;
        _lastToastText = message;
        _lastToastAt = now;

        Shell?.ShowToast(message);
        if (Shell is not { IsVisible: true }) Tray?.Notify("PipSentry", message);
        AppLog.Write("toast: " + message);
    }

    private static void ActivateExisting()
    {
        if (Monitor is { IsVisible: true } monitor)
        {
            monitor.Show();
            WindowEffects.BringToFront(monitor);
            return;
        }

        ShowShell();
        if (Shell is not null) WindowEffects.BringToFront(Shell);
    }

    private static string? GetArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }

        return null;
    }

    private static void GrabFrame(string outputPath, string? scaleArg, string? regionArg)
    {
        var source = WindowCatalog.Enumerate().FirstOrDefault(w => w.IsDisplay);
        if (source is null) return;

        PixelRect? region = null;
        if (!string.IsNullOrWhiteSpace(regionArg))
        {
            var parts = regionArg.Split(',', 'x');
            if (parts.Length == 4 && int.TryParse(parts[0], out var rx) && int.TryParse(parts[1], out var ry) &&
                int.TryParse(parts[2], out var rw) && int.TryParse(parts[3], out var rh))
            {
                region = new PixelRect(rx, ry, rw, rh);
            }
        }

        int scaleW = 0, scaleH = 0;
        if (!string.IsNullOrWhiteSpace(scaleArg))
        {
            var parts = scaleArg.Split('x', 'X');
            if (parts.Length == 2) { int.TryParse(parts[0], out scaleW); int.TryParse(parts[1], out scaleH); }
        }

        BitmapSource? saved = null;
        var controller = new CaptureController(Current.Dispatcher);
        controller.FrameReady += frame =>
        {
            if (saved is not null) return;
            try { saved = FrameBitmap.Create(frame); } catch { }
        };

        controller.Start(source, region, 30);
        if (scaleW > 0 && scaleH > 0) controller.SetOutputSize(scaleW, scaleH);

        var pump = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background,
            (_, _) => pump.Continue = false, Current.Dispatcher);
        timer.Start();
        Dispatcher.PushFrame(pump);
        controller.Dispose();

        if (saved is null) return;
        var directory = System.IO.Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory)) System.IO.Directory.CreateDirectory(directory);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(saved));
        using var stream = System.IO.File.Create(outputPath);
        encoder.Save(stream);
    }

    private static void RunBench(string outputPath, string? fpsArg, string? regionArg, string? scaleArg, bool startPaused,
        string? secondsArg, bool warmupEnabled)
    {
        var seconds = double.TryParse(secondsArg, out var parsedSeconds) && parsedSeconds >= 2 ? parsedSeconds : 10;
        var targetFps = int.TryParse(fpsArg, out var parsedFps) ? parsedFps : 60;
        PixelRect? region = null;

        if (!string.IsNullOrWhiteSpace(regionArg))
        {
            var parts = regionArg.Split(',', 'x');
            if (parts.Length == 4 &&
                int.TryParse(parts[0], out var rx) &&
                int.TryParse(parts[1], out var ry) &&
                int.TryParse(parts[2], out var rw) &&
                int.TryParse(parts[3], out var rh))
            {
                region = new PixelRect(rx, ry, rw, rh);
            }
        }

        var source = WindowCatalog.Enumerate().FirstOrDefault(w => w.IsDisplay);
        if (source is null)
        {
            System.IO.File.WriteAllText(outputPath, "no display found");
            return;
        }

        var frames = 0;
        long bytes = 0;
        var controller = new CaptureController(Current.Dispatcher);
        controller.FrameReady += frame =>
        {
            frames++;
            bytes += (long)frame.Stride * frame.Height;
        };

        var report = new System.Text.StringBuilder();
        var process = System.Diagnostics.Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        var memoryBefore = process.WorkingSet64;
        var started = DateTime.UtcNow;

        controller.Start(source, region, targetFps);

        if (!string.IsNullOrWhiteSpace(scaleArg))
        {
            var parts = scaleArg.Split('x', 'X');
            if (parts.Length == 2 && int.TryParse(parts[0], out var sw) && int.TryParse(parts[1], out var sh))
            {
                controller.SetOutputSize(sw, sh);
            }
        }

        if (startPaused) controller.Pause();

        // Optional warm-up so D2D/WGC start-up cost does not land in the sample.
        if (warmupEnabled)
        {
            var warmup = new DispatcherFrame();
            var warmupTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
                (_, _) => warmup.Continue = false, Current.Dispatcher);
            warmupTimer.Start();
            Dispatcher.PushFrame(warmup);

            frames = 0;
            bytes = 0;
            process.Refresh();
            cpuBefore = process.TotalProcessorTime;
            memoryBefore = process.WorkingSet64;
            started = DateTime.UtcNow;
        }

        var pump = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromSeconds(seconds), DispatcherPriority.Background,
            (_, _) => pump.Continue = false, Current.Dispatcher);
        timer.Start();
        Dispatcher.PushFrame(pump);

        var elapsed = (DateTime.UtcNow - started).TotalSeconds;
        process.Refresh();
        var cpuUsed = process.TotalProcessorTime - cpuBefore;
        var memoryAfter = process.WorkingSet64;
        controller.Dispose();

        report.AppendLine($"source        : display {source.Width}x{source.Height}");
        report.AppendLine($"region        : {(region is { IsEmpty: false } r ? $"{r.X},{r.Y} {r.Width}x{r.Height}" : "full")}");
        report.AppendLine($"target fps    : {targetFps}");
        report.AppendLine($"elapsed       : {elapsed:0.0} s");
        report.AppendLine($"frames        : {frames} ({frames / elapsed:0.0} fps)");
        report.AppendLine($"pixel traffic : {bytes / 1024.0 / 1024.0 / elapsed:0.0} MB/s (frames copied to CPU)");
        report.AppendLine($"cpu           : {cpuUsed.TotalSeconds / elapsed * 100:0.0}% of one core, " +
                          $"{cpuUsed.TotalSeconds / elapsed * 100 / Environment.ProcessorCount:0.00}% of {Environment.ProcessorCount} cores");
        report.AppendLine($"output cap    : {scaleArg ?? "native"}");
        report.AppendLine($"paused        : {startPaused}");
        report.AppendLine($"working set   : {memoryBefore / 1024 / 1024} MB -> {memoryAfter / 1024 / 1024} MB");

        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outputPath) ?? ".");
        System.IO.File.WriteAllText(outputPath, report.ToString());
    }

    private static void SaveWindowShot(Window window, string path)
    {
        var content = (FrameworkElement)window.Content;
        content.UpdateLayout();

        var width = Math.Max(1, (int)Math.Ceiling(content.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(content.ActualHeight));
        const double dpi = 1.5;

        var bitmap = new RenderTargetBitmap((int)(width * dpi), (int)(height * dpi), 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
        bitmap.Render(content);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) System.IO.Directory.CreateDirectory(directory);
        using var stream = System.IO.File.Create(path);
        encoder.Save(stream);
    }

    private static void RunThumbTest(string path)
    {
        var source = WindowCatalog.Enumerate()
            .Where(w => !w.IsDisplay && !w.IsMinimized && w.ProcessId != (uint)Environment.ProcessId && w.Width > 400)
            .OrderByDescending(w => (long)w.Width * w.Height)
            .FirstOrDefault();

        if (source is null)
        {
            AppLog.Write("thumbtest: no source window");
            return;
        }

        var window = new ThumbTestWindow(source.Handle);
        window.Show();

        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromSeconds(1.5), DispatcherPriority.Background,
            (_, _) => frame.Continue = false, Current.Dispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);

        // Place it over the desktop with physical pixels so the capture rect is exact.
        PipSentry.Interop.Native.SetWindowPos(window.Handle, IntPtr.Zero, 2200, 1350, 780, 450, 0x0010);
        window.FillClient();

        PipSentry.Interop.Native.GetWindowRect(window.Handle, out var rect);
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        var left = rect.Left;
        var top = rect.Top;

        var pixels = ScreenGrab.Capture(left, top, width, height, out var stride);
        if (pixels.Length > 0)
        {
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            var directory = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) System.IO.Directory.CreateDirectory(directory);
            using var stream = System.IO.File.Create(path);
            encoder.Save(stream);
        }

        AppLog.Write($"thumbtest: registered={window.Registered} source={source.Title} {source.Width}x{source.Height}");
        window.Close();
    }

    private static void RenderShell(string path, string? windowKind)
    {
        Window window = windowKind?.ToLowerInvariant() switch
        {
            "hotkeys" => new HotkeyWindow(),
            "settings" => new SettingsWindow(),
            _ => new ShellWindow(),
        };
        if (window is SettingsWindow sample) sample.SeedSample();
        window.Width = windowKind?.ToLowerInvariant() switch { "hotkeys" => 560, "settings" => 660, _ => 1148 };
        window.Height = windowKind?.ToLowerInvariant() switch { "hotkeys" => 430, "settings" => 620, _ => 866 };

        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(window.Width, window.Height));
        content.Arrange(new Rect(0, 0, window.Width, window.Height));
        content.UpdateLayout();

        const double dpi = 1.5;
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)(window.Width * dpi), (int)(window.Height * dpi), 96 * dpi, 96 * dpi,
            System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(content);

        var directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) System.IO.Directory.CreateDirectory(directory);

        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = System.IO.File.Create(path);
        encoder.Save(stream);
        AppLog.Write("rendered shell: " + path);
    }

    public static void SetLanguage(string culture)
    {
        Settings.Language = culture;
        Loc.Apply(culture);
        SettingsStore.Save(Settings);
        Shell?.RefreshLanguageUi();
        Tray?.RefreshTexts();
    }

    public static void ToggleTheme()
    {
        var next = ThemeManager.IsDark ? "Light" : "Dark";
        Settings.Theme = next;

        void Apply()
        {
            ThemeManager.Apply(next);
            Shell?.RefreshThemeIcon();
            Shell?.ApplyChromeForTheme();
        }

        if (Shell is { IsVisible: true } shell) shell.RunThemeTransition(Apply);
        else Apply();

        SettingsStore.Save(Settings);
    }

    public static void ShutdownApp()
    {
        if (_isExiting) return;
        _isExiting = true;

        try { Monitor?.SaveBounds(); } catch { }
        try { KeepAlive.Dispose(); } catch { }
        try { Hotkeys?.Dispose(); } catch { }
        try { Tray?.Dispose(); } catch { }
        try { Monitor?.Close(); } catch { }
        try { Shell?.Close(); } catch { }

        Current.Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isExiting = true;
        try { KeepAlive.Dispose(); } catch { }
        try { Tray?.Dispose(); } catch { }
        try { Hotkeys?.Dispose(); } catch { }
        _instanceMutex?.Dispose();
        AppLog.Write("exit");
        base.OnExit(e);
    }
}
