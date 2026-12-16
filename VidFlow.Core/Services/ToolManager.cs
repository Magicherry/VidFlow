using System.Diagnostics;
using System.IO.Compression;
using VidFlow.Localization;

namespace VidFlow.Services;

/// <summary>Locates, installs and updates the external tools (yt-dlp, ffmpeg, Deno, aria2).</summary>
public static class ToolManager
{
    /// <summary>The unpacked build: the single-file yt-dlp.exe unpacks itself on every run, which takes over a second
    /// each time it starts (measured: 1.3 s against 0.56 s).</summary>
    public static string YtDlpZipName(string arch) => arch == "arm64" ? "yt-dlp_win_arm64.zip" : "yt-dlp_win.zip";
    const string FfmpegUrl = "https://github.com/yt-dlp/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";

    public static string BinDir => Path.Combine(AppSettings.DataDir, "bin");

    /// <summary>The app's own copy wins over one found on PATH.</summary>
    public static string? YtDlpPath => File.Exists(YtDlpUnpackedPath) ? YtDlpUnpackedPath : Find("yt-dlp.exe");
    public static string? FfmpegPath => Find("ffmpeg.exe");
    /// <summary>JavaScript runtime yt-dlp uses for YouTube.</summary>
    public static string? DenoPath => Find("deno.exe");

    const string DenoUrl = "https://github.com/denoland/deno/releases/latest/download/deno-x86_64-pc-windows-msvc.zip";

    /// <summary>The unpacked build keeps its files together in a folder of its own.</summary>
    static string YtDlpDir => Path.Combine(BinDir, "yt-dlp");
    static string YtDlpUnpackedPath => Path.Combine(YtDlpDir, "yt-dlp.exe");
    static string YtDlpSingleFilePath => Path.Combine(BinDir, "yt-dlp.exe");

    public static bool IsYtDlpManaged => File.Exists(YtDlpUnpackedPath) || File.Exists(YtDlpSingleFilePath);

    /// <summary>Still the single-file build from an older VidFlow: the next update replaces it.</summary>
    public static bool IsYtDlpSingleFile => !File.Exists(YtDlpUnpackedPath) && File.Exists(YtDlpSingleFilePath);
    public static bool IsManaged(string exe) => exe.StartsWith(BinDir, StringComparison.OrdinalIgnoreCase);

    static string? Find(string exe)
    {
        var local = Path.Combine(BinDir, exe);
        if (File.Exists(local)) return local;

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), exe);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
                // Malformed PATH entry.
            }
        }
        return null;
    }

    public static async Task<string?> GetVersionAsync(string? exe, string arg)
    {
        if (exe is null) return null;
        var output = await RunAsync(exe, [arg]);
        var line = output?.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (line is null) return null;
        // "ffmpeg version N-12345-g... Copyright ..." -> "N-12345-g..."
        if (line.StartsWith("ffmpeg version ", StringComparison.Ordinal))
            line = line["ffmpeg version ".Length..].Split(' ')[0];
        return line;
    }

    static (string Version, DateTime At)? _latestYtDlp;

    /// <summary>Latest yt-dlp release tag from GitHub (e.g. "2026.10.21"), cached for 10 minutes; null if unreachable.</summary>
    public static async Task<string?> GetLatestYtDlpVersionAsync(bool refresh = false)
    {
        if (!refresh && _latestYtDlp is { } c && DateTime.Now - c.At < TimeSpan.FromMinutes(10)) return c.Version;
        try
        {
            // github.com/.../releases/latest redirects to .../releases/tag/<version>. Unlike the REST API this is
            // not limited to 60 requests/hour per IP, which shared proxy exit IPs exhaust quickly.
            using var resp = await Http.Client.GetAsync("https://github.com/yt-dlp/yt-dlp/releases/latest",
                HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            var tag = TagFromReleaseUrl(resp.RequestMessage?.RequestUri);
            if (tag is null) return null;
            _latestYtDlp = (tag, DateTime.Now);
            return tag;
        }
        catch (Exception ex)
        {
            Log.Info($"Latest yt-dlp version check failed: {ex.Message}");
            return null;
        }
    }

    static (DateOnly Date, DateTime At)? _latestFfmpeg;

    /// <summary>Build date of the latest ffmpeg (the date the release asset was uploaded), cached for 10 minutes;
    /// null if unreachable. The builds are nightly, so the date is what identifies a version.</summary>
    public static async Task<DateOnly?> GetLatestFfmpegDateAsync(bool refresh = false)
    {
        if (!refresh && _latestFfmpeg is { } c && DateTime.Now - c.At < TimeSpan.FromMinutes(10)) return c.Date;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, FfmpegUrl);
            using var resp = await Http.Client.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            if (resp.Content.Headers.LastModified is not { } modified) return null;
            var date = DateOnly.FromDateTime(modified.UtcDateTime);
            _latestFfmpeg = (date, DateTime.Now);
            return date;
        }
        catch (Exception ex)
        {
            Log.Info($"Latest ffmpeg check failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>"N-128018-ga881f0a9ad-20261024" → 2026-10-24.</summary>
    public static DateOnly? FfmpegBuildDate(string? version)
    {
        var m = System.Text.RegularExpressions.Regex.Match(version ?? "", @"-(\d{8})$");
        return m.Success && DateOnly.TryParseExact(m.Groups[1].Value, "yyyyMMdd", out var d) ? d : null;
    }

    public static bool IsFfmpegUpToDate(string? installedVersion, DateOnly? latest) =>
        FfmpegBuildDate(installedVersion) is { } installed && latest is { } l && installed >= l;

    /// <summary>".../releases/tag/2026.10.21" → "2026.10.21".</summary>
    public static string? TagFromReleaseUrl(Uri? url)
    {
        var path = url?.AbsolutePath ?? "";
        var i = path.IndexOf("/releases/tag/", StringComparison.Ordinal);
        return i < 0 ? null : Uri.UnescapeDataString(path[(i + "/releases/tag/".Length)..].Trim('/'));
    }

    /// <summary>True when <paramref name="installed"/> is the same as or newer than <paramref name="latest"/>
    /// (yt-dlp versions are dates like 2026.10.21, nightlies add a fourth part).</summary>
    public static bool IsUpToDate(string? installed, string? latest)
    {
        if (installed is null || latest is null) return false;
        return Version.TryParse(installed.Trim(), out var a) && Version.TryParse(latest.Trim(), out var b)
            ? a >= b
            : string.Equals(installed.Trim(), latest.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    static (string Version, DateTime At)? _latestDeno;

    /// <summary>Latest deno release version ("2.5.4"), cached for 10 minutes; null if unreachable.</summary>
    public static async Task<string?> GetLatestDenoVersionAsync(bool refresh = false)
    {
        if (!refresh && _latestDeno is { } c && DateTime.Now - c.At < TimeSpan.FromMinutes(10)) return c.Version;
        try
        {
            using var resp = await Http.Client.GetAsync("https://github.com/denoland/deno/releases/latest",
                HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            var tag = TagFromReleaseUrl(resp.RequestMessage?.RequestUri)?.TrimStart('v');
            if (tag is null) return null;
            _latestDeno = (tag, DateTime.Now);
            return tag;
        }
        catch (Exception ex)
        {
            Log.Info($"Latest deno check failed: {ex.Message}");
            return null;
        }
    }

    // ---- aria2: splits each download over several connections ---------------------------------------------------

    /// <summary>aria2c, used by yt-dlp to fetch one file over several connections at once. YouTube (and many proxies)
    /// cap each connection at well under 1 MB/s, so a single connection is what makes downloads slow.</summary>
    public static string? Aria2Path => Find("aria2c.exe");

    static (string Version, DateTime At)? _latestAria2;

    /// <summary>Latest aria2 release ("1.37.0", from the tag "release-1.37.0"), cached for 10 minutes; null if unreachable.</summary>
    public static async Task<string?> GetLatestAria2VersionAsync(bool refresh = false)
    {
        if (!refresh && _latestAria2 is { } c && DateTime.Now - c.At < TimeSpan.FromMinutes(10)) return c.Version;
        try
        {
            using var resp = await Http.Client.GetAsync("https://github.com/aria2/aria2/releases/latest",
                HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            var tag = TagFromReleaseUrl(resp.RequestMessage?.RequestUri);
            if (tag is null) return null;
            var version = tag.Replace("release-", "");
            _latestAria2 = (version, DateTime.Now);
            return version;
        }
        catch (Exception ex)
        {
            Log.Info($"Latest aria2 check failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>"aria2 version 1.37.0" → "1.37.0".</summary>
    public static string? Aria2Version(string? versionLine) =>
        versionLine?.StartsWith("aria2 version ", StringComparison.Ordinal) == true ? versionLine["aria2 version ".Length..].Trim() : versionLine;

    public static async Task InstallAria2Async(IProgress<double>? progress, CancellationToken ct)
    {
        // The asset name carries the version and a build number (aria2-1.37.0-win-64bit-build1.zip): read it from the
        // release's asset list rather than the rate-limited API.
        var version = await GetLatestAria2VersionAsync(refresh: true)
            ?? throw new InvalidOperationException(L.Get("Error_Network"));
        var list = await Http.Client.GetStringAsync($"https://github.com/aria2/aria2/releases/expanded_assets/release-{version}", ct);
        var href = System.Text.RegularExpressions.Regex.Match(list, @"href=""(/aria2/aria2/releases/download/[^""]+-win-64bit[^""]*\.zip)""");
        if (!href.Success) throw new InvalidDataException(L.Format("Error_ZipMissing", "aria2c.exe"));

        Directory.CreateDirectory(BinDir);
        var zipPath = Path.Combine(BinDir, "aria2.zip.download");
        await FileDownloader.DownloadAsync("https://github.com" + href.Groups[1].Value, zipPath, progress, ct);
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var entry = zip.Entries.FirstOrDefault(e => e.Name.Equals("aria2c.exe", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException(L.Format("Error_ZipMissing", "aria2c.exe"));
            entry.ExtractToFile(Path.Combine(BinDir, "aria2c.exe"), overwrite: true);
        }
        finally
        {
            File.Delete(zipPath);
        }
    }

    /// <summary>"deno 2.5.4 (stable, release, x86_64-pc-windows-msvc)" → "2.5.4".</summary>
    public static string? DenoVersion(string? versionLine) =>
        versionLine?.StartsWith("deno ", StringComparison.Ordinal) == true ? versionLine.Split(' ')[1] : versionLine;

    public static async Task InstallDenoAsync(IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(BinDir);
        var zipPath = Path.Combine(BinDir, "deno.zip.download");
        await FileDownloader.DownloadAsync(DenoUrl, zipPath, progress, ct);
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var entry = zip.Entries.FirstOrDefault(e => e.Name.Equals("deno.exe", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException(L.Format("Error_ZipMissing", "deno.exe"));
            entry.ExtractToFile(Path.Combine(BinDir, "deno.exe"), overwrite: true);
        }
        finally
        {
            File.Delete(zipPath);
        }
    }

    public static async Task InstallYtDlpAsync(IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(BinDir);
        var zipPath = Path.Combine(BinDir, "yt-dlp.zip.download");
        var fresh = YtDlpDir + ".new";
        var old = YtDlpDir + ".old";
        try
        {
            await FileDownloader.DownloadAsync(
                $"https://github.com/yt-dlp/yt-dlp/releases/latest/download/{YtDlpZipName(UpdateService.Arch)}", zipPath, progress, ct);
            DeleteDirectory(fresh);
            ZipFile.ExtractToDirectory(zipPath, fresh);
            if (!File.Exists(Path.Combine(fresh, "yt-dlp.exe"))) throw new InvalidDataException("yt-dlp.exe not found in the download");

            // Swap the whole folder, so a failure (yt-dlp is running) leaves the old copy working.
            DeleteDirectory(old);
            if (Directory.Exists(YtDlpDir)) Directory.Move(YtDlpDir, old);
            try
            {
                Directory.Move(fresh, YtDlpDir);
            }
            catch
            {
                if (Directory.Exists(old) && !Directory.Exists(YtDlpDir)) Directory.Move(old, YtDlpDir);
                throw;
            }
            DeleteDirectory(old);
            // The single-file build this replaces; still running means it goes next time.
            try { File.Delete(YtDlpSingleFilePath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        finally
        {
            try
            {
                File.Delete(zipPath);
                DeleteDirectory(fresh);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Info($"yt-dlp install left files behind: {ex.Message}");
            }
        }
    }

    static void DeleteDirectory(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    public static async Task InstallFfmpegAsync(IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(BinDir);
        var zipPath = Path.Combine(BinDir, "ffmpeg.zip.download");
        await FileDownloader.DownloadAsync(FfmpegUrl, zipPath, progress, ct);
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var name in new[] { "ffmpeg.exe", "ffprobe.exe" })
            {
                var entry = zip.Entries.FirstOrDefault(e =>
                    e.FullName.EndsWith("/bin/" + name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException(L.Format("Error_ZipMissing", name));
                entry.ExtractToFile(Path.Combine(BinDir, name), overwrite: true);
            }
        }
        finally
        {
            File.Delete(zipPath);
        }
    }

    static Task<string?> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct = default) => Task.Run(async () =>
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            ProcessJob.Add(p);
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            return await stdout + await stderr;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn($"Running {Path.GetFileName(exe)} failed: {ex.Message}");
            return null;
        }
    }, ct);
}
