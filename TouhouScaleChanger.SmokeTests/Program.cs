using System.Diagnostics;
using TouhouScaleChanger.Models;
using TouhouScaleChanger.Services;
using TouhouScaleChanger.Settings;
using Forms = System.Windows.Forms;

namespace TouhouScaleChanger.SmokeTests;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--target", StringComparer.Ordinal)) return RunSmokeTarget();
        if (args.Contains("--retry-target", StringComparer.Ordinal)) return RunRetryTarget();
        if (args.Contains("--live-resize", StringComparer.Ordinal)) return VerifyLiveResize();

        try
        {
            if (new GameProfile().MaxFps != null) throw new Exception("FPS limit must default to off.");
            if (args.Contains("--fps", StringComparer.Ordinal))
            {
                using var driver = new Interop.NvidiaFrameLimiter();
                foreach (var exe in new[] { $"tsc-{Guid.NewGuid():N}.exe", "th14.exe" })
                {
                    var backup = driver.SetLimit(exe, 60, null, null);
                    if (backup is null || driver.SetLimit(exe, 120, 60, backup) != backup)
                        throw new Exception("FPS backup changed on edit.");
                    driver.SetLimit(exe, null, 120, backup);
                    Console.WriteLine($"{exe}: 60 -> 120 -> restore passed (uncommitted).");
                }
                var legacy = System.Text.Json.JsonSerializer.Deserialize<GameProfile>(
                    """{"ForceVSync":true,"PreviousVSync":{"ProfileName":"TouhouScaleChanger - th14.exe","UserValue":null,"CreatedProfile":true}}""")!;
                if (!legacy.LegacyVSync || legacy.PreviousVSync == null) throw new Exception("Legacy load failed.");
                driver.RestoreLegacyVSync("th14.exe", legacy.PreviousVSync);
                var migrated = driver.SetLimit("th14.exe", 60, null, null);
                driver.SetLimit("th14.exe", null, 60, migrated);
                Console.WriteLine("Legacy migration passed (uncommitted).");
                return 0;
            }
            VerifyDefaultPresets();
            VerifyStartupDefaultsAndCommand();
            VerifyResizeKeepsPositionWhenRequested();
            VerifyFailedResizeRetryPosition();
            VerifyEventDrivenResize();
            Console.WriteLine("TouhouScaleChanger smoke tests passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static int VerifyLiveResize()
    {
        var native = new TouhouScaleChanger.Interop.NativeWindowService();
        foreach (var name in new[] { "th06c", "th06nc" })
        {
            using var process = Process.GetProcessesByName(name).Single();
            Assert(native.TryFindMainWindow(process.Id, out var hwnd), "No game window.");
            Assert(native.TryGetClientSize(hwnd, out var originalWidth, out var originalHeight), "Cannot read size.");
            var compatibility = TouhouScaleChanger.Interop.ClassicResizeCompatibility.ForProcess(name);
            var height = name == "th06c" ? 1200 : 900;
            try
            {
                foreach (var size in new[] { (1600, height), (1280, name == "th06c" ? 960 : 720), (1600, height) })
                {
                    Assert(native.ResizeClientArea(hwnd, size.Item1, size.Item2, false, compatibility), $"{name}: resize rejected.");
                    Thread.Sleep(250);
                    Assert(native.TryGetClientSize(hwnd, out var width, out var actualHeight) && width == size.Item1 && actualHeight == size.Item2,
                        $"{name}: requested size did not persist.");
                    Console.WriteLine($"{name}: {width}x{actualHeight} verified");
                }
                ShowWindow(hwnd, 6);
                Thread.Sleep(150);
                ShowWindow(hwnd, 9);
                Thread.Sleep(150);
                Assert(native.ResizeClientArea(hwnd, 1600, height, false, compatibility), $"{name}: restore from minimized failed.");
                Console.WriteLine($"{name}: minimize/restore verified; visual inspection hold (20 seconds)");
                Thread.Sleep(20000);
            }
            finally
            {
                Assert(native.ResizeClientArea(hwnd, originalWidth, originalHeight, false, compatibility), $"{name}: restore failed.");
                Console.WriteLine($"{name}: restored {originalWidth}x{originalHeight}");
            }
        }
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    private static void VerifyDefaultPresets()
    {
        var settings = AppSettings.CreateDefault();
        Assert(settings.SizePresets.Any(item => item.Width == 1600 && item.Height == 1200 && item.AspectGroup == "4:3"),
            "1600x1200 preset is missing.");
        Assert(settings.SizePresets.Any(item => item.Width == 1400 && item.Height == 1050 && item.AspectGroup == "4:3"),
            "1400x1050 preset is missing.");
        Assert(settings.SizePresets.Count(item => item.AspectGroup == "4:3") >= 5,
            "Expected multiple 4:3 presets.");
        Assert(settings.SizePresets.Count(item => item.AspectGroup == "16:9") >= 4,
            "Expected multiple 16:9 presets.");
        Assert(settings.SizePresets.Select(item => item.Id).Distinct().Count() == settings.SizePresets.Count,
            "Preset IDs must be unique.");
    }

    private static void VerifyStartupDefaultsAndCommand()
    {
        var settings = AppSettings.CreateDefault();
        Assert(!settings.StartWithWindows, "Windows auto-start must be off by default.");
        Assert(!settings.StartMinimizedToTrayOnAutoStart, "Start-in-tray must be off by default.");
        Assert(StartupRegistrationService.BuildCommand(@"C:\Apps\TouhouScaleChanger.exe") ==
               "\"C:\\Apps\\TouhouScaleChanger.exe\" --autostart",
            "The Windows auto-start command was not quoted correctly.");
    }

    private static void VerifyResizeKeepsPositionWhenRequested()
    {
        using var form = new Forms.Form
        {
            ClientSize = new System.Drawing.Size(320, 240),
            FormBorderStyle = Forms.FormBorderStyle.FixedSingle,
            StartPosition = Forms.FormStartPosition.Manual,
            Location = new System.Drawing.Point(137, 163)
        };
        form.Show();
        var originalLocation = form.Location;
        var windows = new TouhouScaleChanger.Interop.NativeWindowService();
        Assert(windows.ResizeClientArea(form.Handle, 700, 500, centerWindow: false),
            "In-place resize failed.");
        Forms.Application.DoEvents();
        Assert(form.Location == originalLocation,
            $"In-place resize moved the window from {originalLocation} to {form.Location}.");
        Assert(form.ClientSize == new System.Drawing.Size(700, 500),
            "In-place resize did not apply the requested client size.");
        form.Close();
    }

    private static void VerifyFailedResizeRetryPosition()
    {
        var preset = new SizePreset { Width = 700, Height = 500 };
        var settings = new AppSettings
        {
            SizePresets = [preset],
            GameProfiles = [new GameProfile { ProcessName = Process.GetCurrentProcess().ProcessName,
                GameName = "Retry target", SizePresetId = preset.Id, IsEnabled = true, DpadMappingEnabled = false }]
        };
        using var coordinator = new RuntimeCoordinator(settings);
        int failed = 0;
        coordinator.StatusChanged += (_, status) =>
        {
            if (status.Message.Contains("変更できませんでした")) Interlocked.Increment(ref failed);
        };
        coordinator.Start();
        using var child = Process.Start(Environment.ProcessPath!, "--retry-target")!;
        var timeout = Stopwatch.StartNew();
        while (!child.HasExited && timeout.Elapsed < TimeSpan.FromSeconds(8))
        {
            Forms.Application.DoEvents();
            Thread.Sleep(10);
        }
        if (!child.HasExited) child.Kill();
        child.WaitForExit();
        Assert(child.ExitCode == 0 && failed >= 2, $"Resize retry moved the window or was not exercised ({child.ExitCode}, {failed} failures).");
    }

    private static int RunRetryTarget()
    {
        var manualPosition = new System.Drawing.Point(111, 123);
        using var form = new Forms.Form { StartPosition = Forms.FormStartPosition.Manual,
            Text = "Resize retry regression", MaximumSize = new System.Drawing.Size(360, 300) };
        using var timer = new Forms.Timer { Interval = 700 };
        int step = 0;
        bool preserved = false;
        timer.Tick += (_, _) =>
        {
            if (step++ == 0)
            {
                form.Hide();
                form.Location = manualPosition;
                form.Show();
                form.Activate();
            }
            else { preserved = form.Location == manualPosition; form.Close(); }
        };
        timer.Start();
        Forms.Application.Run(form);
        return preserved ? 0 : 1;
    }

    private static void VerifyEventDrivenResize()
    {
        const int targetWidth = 700;
        const int targetHeight = 500;
        var preset = new SizePreset
        {
            Name = "Smoke test",
            Width = targetWidth,
            Height = targetHeight,
            AspectGroup = "その他"
        };
        var settings = new AppSettings
        {
            SizePresets = [preset],
            GameProfiles =
            [
                new GameProfile
                {
                    GameName = "TouhouScaleChanger smoke target",
                    ProcessName = Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? "TouhouScaleChanger.SmokeTests",
                    SizePresetId = preset.Id,
                    DpadMappingEnabled = true,
                    IsEnabled = true
                }
            ]
        };

        using var coordinator = new RuntimeCoordinator(settings);
        coordinator.Start();

        using var target = Process.Start(new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            Arguments = "--target",
            UseShellExecute = false
        }) ?? throw new InvalidOperationException("Could not launch the smoke target.");

        var native = new TouhouScaleChanger.Interop.NativeWindowService();
        var timeout = Stopwatch.StartNew();
        var resized = false;
        while (timeout.Elapsed < TimeSpan.FromSeconds(5) && !target.HasExited)
        {
            target.Refresh();
            var window = target.MainWindowHandle;
            if (window != nint.Zero && native.TryGetClientSize(window, out var width, out var height) &&
                width == targetWidth && height == targetHeight)
            {
                resized = true;
                break;
            }
            Thread.Sleep(25);
        }

        Assert(resized, "The external fixed-window target was not resized by the launch event.");
        Assert(coordinator.IsMonitoring, "Coordinator stopped unexpectedly.");
        Assert(coordinator.IsMappingRunning, "D-pad mapping did not start for the running target.");

        var selectableWindow = native.GetSelectableWindows(Environment.ProcessId)
            .FirstOrDefault(item => item.ProcessId == target.Id);
        Assert(selectableWindow is not null, "The running target was not listed by the window picker.");
        Assert(selectableWindow!.CanSelect && File.Exists(selectableWindow.ExecutablePath),
            "The window picker did not resolve the target executable path.");
        Assert(selectableWindow.WindowTitle.Contains("TouhouScaleChanger fixed-window", StringComparison.Ordinal),
            "The window picker did not resolve the target window title.");

        timeout.Restart();
        TouhouScaleChanger.Interop.RunningWindowInfo? popupWindow = null;
        while (timeout.Elapsed < TimeSpan.FromSeconds(3) && popupWindow is null)
        {
            popupWindow = native.GetSelectableWindows(Environment.ProcessId)
                .FirstOrDefault(item => item.ProcessId == target.Id && item.WindowTitle == "TouhouScaleChanger popup regression target");
            Thread.Sleep(25);
        }
        Assert(popupWindow is not null, "The popup regression target was not created.");
        Assert(native.TryGetClientSize(popupWindow!.WindowHandle, out var popupWidth, out var popupHeight) &&
               popupWidth == 240 && popupHeight == 120,
            $"A transient popup was resized incorrectly: {popupWidth}x{popupHeight}");

        target.CloseMainWindow();
        if (!target.WaitForExit(2000)) target.Kill(true);
        timeout.Restart();
        while (timeout.Elapsed < TimeSpan.FromSeconds(2) && coordinator.IsMappingRunning) Thread.Sleep(10);
        Assert(!coordinator.IsMappingRunning, "D-pad mapping did not stop after the target exited.");
        coordinator.Stop();
        Assert(!coordinator.IsMonitoring, "Coordinator did not stop.");
    }

    private static int RunSmokeTarget()
    {
        Forms.Application.EnableVisualStyles();
        Forms.Application.SetCompatibleTextRenderingDefault(false);
        using var form = new Forms.Form
        {
            Text = "TouhouScaleChanger fixed-window smoke target",
            ClientSize = new System.Drawing.Size(320, 240),
            FormBorderStyle = Forms.FormBorderStyle.FixedSingle,
            StartPosition = Forms.FormStartPosition.Manual,
            Location = new System.Drawing.Point(20, 20)
        };
        Forms.Form? popup = null;
        using var popupTimer = new Forms.Timer { Interval = 500 };
        popupTimer.Tick += (_, _) =>
        {
            popupTimer.Stop();
            popup = new Forms.Form
            {
                Text = "TouhouScaleChanger popup regression target",
                ClientSize = new System.Drawing.Size(240, 120),
                FormBorderStyle = Forms.FormBorderStyle.FixedToolWindow,
                StartPosition = Forms.FormStartPosition.Manual,
                Location = new System.Drawing.Point(40, 40)
            };
            popup.Show();
        };
        popupTimer.Start();
        Forms.Application.Run(form);
        popup?.Close();
        popup?.Dispose();
        return 0;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
