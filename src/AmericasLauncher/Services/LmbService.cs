// SPDX-License-Identifier: GPL-2.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace AmericasLauncher.Services;

/// <summary>
/// Larp More Better (LMB): lists the GitHub releases, downloads a release zip (SHA-256 checked) and unpacks it
/// into %LOCALAPPDATA%\larp-more-better. The installed version is kept in installed-version.txt in that folder.
/// </summary>
public static class LmbService
{
    public const string Repo = "larp-more-better/larp-more-better";
    public const string PageUrl = "https://github.com/larp-more-better/larp-more-better";
    public const string ReleasesUrl = PageUrl + "/releases";

    // Releases up to 0.6.x: larp-more-better-vX.Y.Z-universal.zip (series-*.cmd scripts, configure.cmd).
    private static readonly Regex ZipName = new(@"^larp-more-better-v(\d+\.\d+\.\d+)-universal\.zip$", RegexOptions.CultureInvariant);
    // Releases from 0.8.0: LarpMoreBetter-X.Y.Z.zip (larp-launcher.exe and lmb.toml, no .cmd scripts). The anchors keep
    // the -dropin zip, SHA256SUMS and hotfix/pre-release names out.
    private static readonly Regex ModernZipName = new(@"^LarpMoreBetter-(\d+\.\d+\.\d+)\.zip$", RegexOptions.CultureInvariant);

    private static string LocalApp => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>The folder of the old (.cmd script) layout. It is also the default when nothing newer was installed.</summary>
    public static string LegacyRoot => Path.Combine(LocalApp, "larp-more-better");

    /// <summary>The new layout never goes over an older install (its release notes say so): each version gets its own folder.</summary>
    public static string ModernRootFor(string version) => Path.Combine(LocalApp, "larp-more-better-v" + version);

    private static string RootFile => Path.Combine(LocalApp, "AmericasLauncher", "lmb-root.txt");

    /// <summary>
    /// The install the launcher uses: the folder the last install chose (lmb-root.txt), else <see cref="LegacyRoot"/>.
    /// The old folder is never touched by a new-layout install, so deleting the newer folder (or installing an old
    /// release) goes back to it.
    /// </summary>
    public static string Root
    {
        get
        {
            try
            {
                if (File.Exists(RootFile))
                {
                    var chosen = File.ReadAllText(RootFile).Trim();
                    if (chosen.Length > 0 && Path.IsPathRooted(chosen) && Directory.Exists(chosen)) return chosen;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return LegacyRoot;
        }
    }

    /// <summary>True when the active install is the new layout (larp-launcher.exe, no .cmd scripts).</summary>
    public static bool IsModern => File.Exists(LauncherExe);
    public static string LauncherExe => Path.Combine(Root, "larp-launcher.exe");
    public static string BinDir => Path.Combine(Root, "bin");
    public static string ConfigureScript => Path.Combine(Root, "configure.cmd");
    public static string SeriesSScript => Path.Combine(Root, "series-s.cmd");
    public static string SeriesXScript => Path.Combine(Root, "series-x.cmd");
    private static string VersionFile => Path.Combine(Root, "installed-version.txt");

    /// <summary>True when the files of a release are in place (the launcher and the game exe in bin).</summary>
    public static bool IsInstalled => (File.Exists(SeriesSScript) || File.Exists(LauncherExe)) && File.Exists(Path.Combine(BinDir, "larp.exe"));

    /// <summary>The newest release seen by the last <see cref="ListAsync"/>, or null before any check.</summary>
    public static string? LatestVersion { get; private set; }

    public static string? InstalledVersion()
    {
        try { return File.Exists(VersionFile) ? File.ReadAllText(VersionFile).Trim() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>One release package: its version (vX.X.X without the v) and the zip download.</summary>
    public sealed record Release(string Version, string Url, string? Digest, bool Modern = false);

    /// <summary>Releases that have an install zip (either layout), newest first. Drafts and pre-releases are left out.</summary>
    public static async Task<List<Release>> ListAsync(HttpClient http)
    {
        using var resp = await http.GetAsync($"https://api.github.com/repos/{Repo}/releases");
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var list = new List<Release>();
        foreach (var rel in doc.RootElement.EnumerateArray())
        {
            if (rel.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            if (rel.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            if (!rel.TryGetProperty("assets", out var assets)) continue;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                var modern = false;
                var match = ZipName.Match(name);
                if (!match.Success) { match = ModernZipName.Match(name); modern = match.Success; }
                if (!match.Success) continue;
                var digest = asset.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String ? dg.GetString() : null;
                var url = asset.GetProperty("browser_download_url").GetString() ?? throw new InvalidOperationException("No download link.");
                list.Add(new Release(match.Groups[1].Value, url, digest, modern));
                break;
            }
        }
        list = list.OrderByDescending(r => Version.Parse(r.Version)).ToList();
        LatestVersion = list.Count > 0 ? list[0].Version : null;
        return list;
    }

    /// <summary>
    /// Downloads the release zip, checks its SHA-256 against GitHub's digest (the install is refused without one),
    /// and copies its files into Root. Replaces files of the same name; other files are left alone.
    /// </summary>
    public static async Task InstallAsync(HttpClient http, Release release, Action<string> log)
    {
        if (release.Digest is not { } digest || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("GitHub gave no SHA-256 for this file, so the install was stopped.");
        var expected = digest["sha256:".Length..].ToLowerInvariant();

        var work = Path.Combine(Path.GetTempPath(), "lmb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var zip = Path.Combine(work, "package.zip");
            log($"Downloading v{release.Version}...");
            using (var resp = await http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                await using var fs = File.Create(zip);
                await resp.Content.CopyToAsync(fs);
            }

            string actual;
            using (var sha = SHA256.Create())
            using (var read = File.OpenRead(zip))
                actual = Convert.ToHexString(sha.ComputeHash(read)).ToLowerInvariant();
            if (actual != expected) throw new InvalidOperationException("The download does not match its SHA-256. Nothing was installed.");

            var extract = Path.Combine(work, "files");
            ZipFile.ExtractToDirectory(zip, extract);
            var target = release.Modern ? ModernRootFor(release.Version) : LegacyRoot;
            var previous = Root;
            Directory.CreateDirectory(target);
            // The zip wraps everything in one folder (larp-more-better-vX-universal\): copy what is inside it, not the wrapper.
            var source = extract;
            while (Directory.GetFiles(source).Length == 0 && Directory.GetDirectories(source).Length == 1)
                source = Directory.GetDirectories(source)[0];
            log("Copying files...");
            CopyTree(source, target);
            File.WriteAllText(Path.Combine(target, "installed-version.txt"), release.Version);
            if (release.Modern && !SamePath(previous, target))
            {
                // Saves and settings come along (the release notes' "copy your data folder"); nothing already there is replaced.
                var oldData = Path.Combine(previous, "data");
                if (Directory.Exists(oldData))
                {
                    log("Copying saves and settings from the previous install...");
                    CopyTree(oldData, Path.Combine(target, "data"), overwrite: false);
                }
            }
            SetActiveRoot(target);
        }
        finally
        {
            try { Directory.Delete(work, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static void SetActiveRoot(string root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RootFile)!);
        File.WriteAllText(RootFile, root);
    }

    /// <summary>
    /// Writes game-dir.txt (the file the new larp-launcher.exe reads its game folder from when lmb.toml has none),
    /// the new-layout counterpart of "configure.cmd -GameDir".
    /// </summary>
    public static void WriteGameDir(string gameFolder) => File.WriteAllText(Path.Combine(Root, "game-dir.txt"), gameFolder);

    private static void CopyTree(string from, string to, bool overwrite = true)
    {
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(to, Path.GetRelativePath(from, file));
            if (!overwrite && File.Exists(dest)) continue;
            File.Copy(file, dest, overwrite);
        }
    }
}
