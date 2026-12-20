// SPDX-License-Identifier: GPL-2.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AmericasLauncher.Controls;
using AmericasLauncher.Services;

namespace AmericasLauncher;

/// <summary>The Larp Based panel for Larp More Better (LMB): its actions, the Series switch and the log.</summary>
public partial class LmbPanel : UserControl
{
    private readonly Func<string> _gameFolder;
    private readonly HttpClient _http;
    private readonly Func<List<LmbService.Release>, LmbService.Release?> _pickVersion;
    private bool _busy;
    /// <summary>The selected console: "S", "X", "PS5P" or "HEPC" (the file lmb-series.txt).</summary>
    private string _selection = "S";

    /// <summary>Raised when the installed state or version changes, so the card can update.</summary>
    public event Action? StateChanged;

    public bool IsBusy => _busy;

    public LmbPanel(ImageSource? cover, Func<string> gameFolder, HttpClient http,
        Func<List<LmbService.Release>, LmbService.Release?> pickVersion)
    {
        InitializeComponent();
        _gameFolder = gameFolder;
        _http = http;
        _pickVersion = pickVersion;

        if (cover != null) MainWindow.AddKeyArt(Banner, BannerText, cover);

        _selection = LmbSelection();
        ThumbOffset.X = SlotOffset(_selection);

        ShowState();
        _ = RefreshLatestAsync();
        Say(LmbService.IsInstalled
            ? "Ready. Launch Game starts the selected console."
            : "Not installed yet. Press Install to download Larp More Better.");
    }

    private static string SeriesFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AmericasLauncher", "lmb-series.txt");

    internal static string LmbSelection()
    {
        try
        {
            var v = File.Exists(SeriesFile) ? File.ReadAllText(SeriesFile).Trim() : "";
            return v is "X" or "PS5P" or "HEPC" ? v : "S";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "S"; }
    }

    /// <summary>The thumb's position: four slots, 105 px each.</summary>
    private static double SlotOffset(string selection) => selection switch
    {
        "X" => 105,
        "PS5P" => 210,
        "HEPC" => 315,
        _ => 0
    };

    internal static string ScriptFor(string selection) => selection switch
    {
        "X" => "series-x.cmd",
        "PS5P" => "ps5-pro.cmd",
        "HEPC" => "high-end-pc.cmd",
        _ => "series-s.cmd"
    };

    /// <summary>The profile name larp-launcher.exe (the new package layout) takes in --profile for each console.</summary>
    internal static string ProfileFor(string selection) => selection switch
    {
        "X" => "Series X",
        "PS5P" => "PS5 Pro",
        "HEPC" => "High-End PC",
        _ => "Series S"
    };

    /// <summary>
    /// What starts the game for a console: the .cmd script of the old layout, or larp-launcher.exe --play --profile
    /// for the new one. Null when the file is missing (not installed).
    /// </summary>
    internal static (string Path, string Args)? LaunchCommand(string selection)
    {
        if (LmbService.IsModern)
            return (LmbService.LauncherExe, $"--play --profile \"{ProfileFor(selection)}\"");
        var script = Path.Combine(LmbService.Root, ScriptFor(selection));
        return File.Exists(script) ? (script, "") : null;
    }

    internal static string LabelFor(string selection) => selection switch
    {
        "X" => "Series X",
        "PS5P" => "PS5 Pro",
        "HEPC" => "High-End-PC",
        _ => "Series S"
    };

    private static void LmbSaveSelection(string selection)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SeriesFile)!);
            File.WriteAllText(SeriesFile, selection);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Say(string line) => Dispatcher.BeginInvoke(new Action(() => LogBox.AppendLines(new[] { line })));

    /// <summary>Raised when the Export (copy or save the log) button is pressed; the window owns that dialog.</summary>
    public event Action? ExportRequested;

    /// <summary>The log box, for the export dialog.</summary>
    public AnsiLogBox Output => LogBox;

    private void ShowState()
    {
        var installed = LmbService.InstalledVersion();
        var latest = LmbService.LatestVersion;
        string text, key;
        if (installed == null) { text = "Not installed"; key = "Text.Heading"; }
        else if (latest == null) { text = $"Installed: v{installed}"; key = "Text.Heading"; }
        else if (latest == installed) { text = $"Up to date (v{installed})"; key = "Status.Success"; }
        else { text = $"Update available: v{latest}"; key = "Status.Warning"; }
        StatusText.Text = text;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, key);
        StatusDot.Visibility = installed == null ? Visibility.Collapsed : Visibility.Visible;
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, key);

        VersionText.Text = installed == null ? "Version: -" : $"Version: v{installed}";
        PathText.Text = LmbService.Root;
        PathText.ToolTip = LmbService.Root;
        StateChanged?.Invoke();
    }

    /// <summary>Looks up the newest release once so the status line and the card can show an update.</summary>
    public async Task RefreshLatestAsync()
    {
        try { await LmbService.ListAsync(_http); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return;
        }
        ShowState();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        LaunchButton.IsEnabled = RuntimeButton.IsEnabled = CheckButton.IsEnabled = InstallButton.IsEnabled = !busy;
        InstallLastButton.IsEnabled = InstallPickButton.IsEnabled = !busy;
    }

    private async Task Run(Func<Task> work)
    {
        if (_busy) return;
        SetBusy(true);
        try { await work(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Say("Failed: " + ex.Message);
            LocBox.Show(ex.Message, "Larp More Better", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            ShowState();
        }
    }

    /// <summary>Installs one release, then opens the LMB configure script with the Game Folder.</summary>
    private async Task Install(LmbService.Release release)
    {
        Say($"Installing v{release.Version}...");
        await LmbService.InstallAsync(_http, release, Say);
        var game = _gameFolder();
        if (release.Modern)
        {
            // The new package has no configure.cmd: larp-launcher.exe finds its game folder itself, game-dir.txt is the hint.
            Say($"Installed v{release.Version} in {LmbService.Root}.");
            if (!string.IsNullOrWhiteSpace(game) && Directory.Exists(game))
                LmbService.WriteGameDir(game);
            Say("The first launch rebuilds the shaders once and takes a long time. NVIDIA cards ask for administrator rights once.");
            return;
        }
        Say($"Installed v{release.Version}. Configure opens now.");
        if (string.IsNullOrWhiteSpace(game) || !Directory.Exists(game))
        {
            LocBox.Show("Set your Game Folder in the launcher settings first.", "Larp More Better", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Say("Configuring with the Game Folder...");
        var code = await LmbProcess.RunAsync(LmbService.ConfigureScript, $"-GameDir \"{game}\"", LmbService.Root, Say,
            "Configure is done. You can start the game now with Launch Game.");
        Say(code == 0 ? "Configure finished." : $"Configure ended with exit code {code}.");
    }

    private void SeriesS_Click(object sender, RoutedEventArgs e) => SetSelection("S");

    private void SeriesX_Click(object sender, RoutedEventArgs e) => SetSelection("X");

    private void Ps5Pro_Click(object sender, RoutedEventArgs e) => SetSelection("PS5P");

    private void HighEndPc_Click(object sender, RoutedEventArgs e) => SetSelection("HEPC");

    private void SetSelection(string selection)
    {
        _selection = selection;
        ThumbOffset.X = SlotOffset(selection);
        LmbSaveSelection(selection);
    }

    private void Launch_Click(object sender, RoutedEventArgs e) => _ = Run(async () =>
    {
        if (LaunchCommand(_selection) is not { } cmd)
        {
            LocBox.Show("Install Larp More Better first.", "Larp More Better", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Say("Launching " + LabelFor(_selection) + "...");
        var code = await LmbProcess.RunAsync(cmd.Path, cmd.Args, LmbService.Root, Say, "The game has closed.");
        Say(code == 0 ? "Launch finished." : $"Launch ended with exit code {code}.");
    });

    /// <summary>Raised when Shortcut is pressed, with the console the panel shows; the window creates the shortcut.</summary>
    public event Action<string>? ShortcutRequested;

    private void Shortcut_Click(object sender, RoutedEventArgs e) => ShortcutRequested?.Invoke(_selection);

    /// <summary>Raised when Runtime is pressed; the window shows the runtime files dialog.</summary>
    public event Action? RuntimeRequested;

    private void Runtime_Click(object sender, RoutedEventArgs e) => RuntimeRequested?.Invoke();

    private void Install_Click(object sender, RoutedEventArgs e)
    {
        InstallMenu.PlacementTarget = InstallButton;
        InstallMenu.IsOpen = true;
    }

    private void InstallLast_Click(object sender, RoutedEventArgs e)
    {
        InstallMenu.IsOpen = false;
        _ = Run(async () =>
        {
            var releases = await LmbService.ListAsync(_http);
            if (releases.Count == 0) throw new InvalidOperationException("No release was found.");
            await Install(releases[0]);
        });
    }

    private void InstallPick_Click(object sender, RoutedEventArgs e)
    {
        InstallMenu.IsOpen = false;
        _ = Run(async () =>
        {
            var releases = await LmbService.ListAsync(_http);
            if (releases.Count == 0) throw new InvalidOperationException("No release was found.");
            var picked = _pickVersion(releases);
            if (picked != null) await Install(picked);
        });
    }

    private void Check_Click(object sender, RoutedEventArgs e) => _ = Run(async () =>
    {
        var releases = await LmbService.ListAsync(_http);
        if (releases.Count == 0) throw new InvalidOperationException("No release was found.");
        var latest = releases[0];
        var installed = LmbService.InstalledVersion();
        if (installed == latest.Version)
        {
            Say($"Up to date (v{installed}).");
            return;
        }
        var question = installed == null
            ? $"Larp More Better is not installed. Install v{latest.Version} now?"
            : $"A newer version is available: v{latest.Version} (installed: v{installed}). Install it now?";
        if (LocBox.Show(question, "Larp More Better", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            await Install(latest);
        else Say($"Latest is v{latest.Version}.");
    });

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(LmbService.Root);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{LmbService.Root}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            Say("Could not open the folder: " + ex.Message);
        }
    }

    private void Github_Click(object sender, RoutedEventArgs e) => ExternalLink.Open(LmbService.PageUrl);

    private void LogInputBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        SendLogInput();
    }

    private void LogInputSend_Click(object sender, RoutedEventArgs e) => SendLogInput();

    private void SendLogInput()
    {
        var text = LogInputBox.Text;
        LogInputBox.Clear();
        if (string.IsNullOrWhiteSpace(text)) return;
        Say("> " + text);
        if (!LmbProcess.SendLine(text)) Say("(Nothing is running that can receive this.)");
    }

    private void LogExport_Click(object sender, RoutedEventArgs e) => ExportRequested?.Invoke();

    /// <summary>Raised when Game Settings is pressed; the window owns the settings dialog.</summary>
    public event Action? GameSettingsRequested;

    private void GameSettings_Click(object sender, RoutedEventArgs e) => GameSettingsRequested?.Invoke();
}
