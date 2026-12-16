using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VidFlow.Localization;
using VidFlow.Models;

namespace VidFlow.Services;

public static partial class YtDlpService
{
    /// <summary>What subtitles fall back to when a video has none: speech recognition telling the language itself.</summary>
    const string SpeechFallback = SubtitleFiles.SpeechPrefix + "auto";

    /// <summary>Any track the uploader provided, in whatever language (not danmaku, not YouTube's live chat).</summary>
    const string AnyTrack = "all,-danmaku,-live_chat";

    /// <summary>With no particular track chosen, a video without subtitles gets them from its sound, once speech
    /// recognition has been set up (installing it is the user saying they want that).</summary>
    static bool CanFallBackToSpeech(DownloadRequest req) => req.SubtitleLanguage.Length == 0 && SpeechRecognizer.CanRecognize;

    static async IAsyncEnumerable<string> FallbackSubtitleLanguagesAsync(string url,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        yield return SubtitleFiles.AutoOriginal;
        // Some extractors omit "-orig". Resolve those tracks explicitly; asking for all automatic captions would
        // also fetch hundreds of machine translations. This extra extraction runs only if the first try failed.
        VideoInfo? info = null;
        try { info = await GetInfoAsync(url, ct) as VideoInfo; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Info($"Automatic caption languages unavailable: {ex.Message}");
        }
        var automatic = info?.AutoSubtitleLanguages.Where(l => !l.EndsWith("-orig", StringComparison.Ordinal)).ToList();
        if (automatic is { Count: > 0 }) yield return SubtitleFiles.AutoPrefix + string.Join(',', automatic.Select(Regex.Escape));
        yield return AnyTrack;
    }

    /// <summary>
    /// After a video (or audio) download with subtitles. yt-dlp brought the ones in the languages chosen; when none
    /// came and none in particular was asked for, the automatic ones in the video's own language are tried, then any
    /// track at all, then speech recognition. Then they become the format chosen, or go inside the video.
    /// Returns why there are none, when there are none.
    /// </summary>
    static async Task<string?> CompleteSubtitlesAsync(DownloadRequest req, string file, Action<DownloadEvent> onEvent, CancellationToken ct)
    {
        var douyin = UrlTools.DetectPlatform(req.Url) == Platform.Douyin;
        // All sidecars are fetched after the media is safe, including Bilibili's optional danmaku.
        if (UrlTools.DetectPlatform(req.Url) == Platform.Bilibili && AppSettings.Current.SaveDanmaku)
            await FetchBesideAsync(req, file, "danmaku", ct);
        if (SubtitleFiles.IsSpeech(req.SubtitleLanguage))
        {
            if (!await RecognizeBesideAsync(file, req.SubtitleLanguage, onEvent, ct)) return L.Get("Sub_NoSpeech");
        }
        else if (!HasSubtitlesBeside(file))
        {
            var fetchError = !douyin ? await FetchBesideAsync(req, file, req.SubtitleLanguage, ct) : null;
            if (req.SubtitleLanguage.Length > 0)
            {
                if (!HasSubtitlesBeside(file)) return fetchError ?? L.Get("Sub_NotFound");
            }
            // Douyin's videos never have subtitles (and its downloads are not yt-dlp's to repeat).
            else if (!douyin && !HasSubtitlesBeside(file))
                await foreach (var langs in FallbackSubtitleLanguagesAsync(req.Url, ct))
                {
                    Log.Info($"No subtitles in the languages chosen, trying {langs}");
                    fetchError = await FetchBesideAsync(req, file, langs, ct) ?? fetchError;
                    if (!HasSubtitlesBeside(file)) continue;
                    KeepOne(SubtitlesBeside(file));
                    break;
                }
            if (!HasSubtitlesBeside(file))
            {
                if (!SpeechRecognizer.CanRecognize) return fetchError ?? L.Get("Sub_NotFound");
                Log.Info("No subtitles at all, making them by speech recognition");
                if (!await RecognizeBesideAsync(file, SpeechFallback, onEvent, ct)) return L.Get("Sub_NoSpeech");
            }
        }

        var subtitles = SubtitlesBeside(file);
        if (req.EmbedSubtitles)
            await EmbedAsync(file, subtitles, ct);
        else
            await ConvertBesideAsync(subtitles, SubtitleFiles.Normalize(req.SubtitleFormat), req.Url, ct);
        return null;
    }

    /// <summary>One more yt-dlp run for subtitles alone, saved next to the video under its name.</summary>
    static async Task<string?> FetchBesideAsync(DownloadRequest req, string file, string languages, CancellationToken ct)
    {
        var sub = req with
        {
            Mode = DownloadRequest.SubtitlesMode, WriteSubtitles = false, OutputFolder = Path.GetDirectoryName(file)!,
            FolderTemplate = "", SubtitleLanguage = languages, SubtitleFormat = SubtitleFiles.DefaultFormat, EmbedSubtitles = false,
        };
        var (code, error) = await RunWithCookieFallbackAsync(sub.Url, env => SubtitleFetchArguments(sub, file, AppSettings.Current, env), _ => { }, ct);
        ct.ThrowIfCancellationRequested();
        if (code != 0) Log.Info($"Subtitles ({languages}) not fetched: {error.Split('\n').LastOrDefault()}");
        return code == 0 ? null : ErrorMapper.Friendly(error);
    }

    /// <summary>Repairs subtitles on an already saved video/audio file, preserving format and embedding choices.</summary>
    public static async Task<string?> RetrySubtitlesAsync(DownloadRequest req, string file, Action<DownloadEvent> onEvent, CancellationToken ct)
    {
        if (!File.Exists(file)) throw new FileNotFoundException(L.Get("LocalSub_MissingFile"), file);
        onEvent(new SubtitleStepEvent());
        return await CompleteSubtitlesAsync(req, file, onEvent, ct);
    }

    internal static List<string> SubtitleFetchArguments(DownloadRequest sub, string file, AppSettings settings, YtDlpArgs.Environment env)
    {
        var args = YtDlpArgs.Download(sub, settings, env);
        // Resolution / extension / title metadata may differ on this second extraction. Use the saved video's
        // exact stem, escaping literal percent signs so yt-dlp cannot interpret them as template variables.
        args[args.IndexOf("-o") + 1] = Path.GetFileNameWithoutExtension(file).Replace("%", "%%") + ".%(ext)s";
        return args;
    }

    static readonly string[] SubtitleExtensions = [".srt", ".vtt", ".ass", ".ssa", ".lrc"];

    /// <summary>The subtitle files yt-dlp (or recognition) saved next to a downloaded file: "Title [id].zh.srt" for
    /// "Title [id].mp4". Danmaku is not subtitles.</summary>
    internal static List<string> SubtitlesBeside(string file)
    {
        var folder = Path.GetDirectoryName(file);
        if (folder is null || !Directory.Exists(folder)) return [];
        var stem = Path.GetFileNameWithoutExtension(file) + ".";
        return Directory.EnumerateFiles(folder)
            .Where(f => Path.GetFileName(f).StartsWith(stem, StringComparison.OrdinalIgnoreCase)
                && SubtitleExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()) && SubtitleFiles.HasContent(f))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static bool HasSubtitlesBeside(string file) => SubtitlesBeside(file).Count > 0;

    /// <summary>"Any track" can bring dozens of translations: one is kept (English when there is one, the most widely
    /// read), the others removed. Returns the one kept.</summary>
    internal static string KeepOne(List<string> subtitles)
    {
        var kept = subtitles.FirstOrDefault(s => LanguageOf(s).StartsWith("en", StringComparison.OrdinalIgnoreCase)) ?? subtitles[0];
        foreach (var s in subtitles.Where(s => s != kept)) MediaConverter.TryDelete(s);
        return kept;
    }

    /// <summary>"Title [id].zh-CN.srt" → "zh-CN".</summary>
    internal static string LanguageOf(string subtitle) =>
        Path.GetExtension(Path.GetFileNameWithoutExtension(subtitle)).TrimStart('.') is { Length: > 0 } l ? l : "und";

    /// <summary>Each subtitle file into the format chosen (TXT and Markdown written by VidFlow, the timed ones by ffmpeg).</summary>
    static async Task ConvertBesideAsync(List<string> subtitles, string format, string url, CancellationToken ct)
    {
        foreach (var path in subtitles)
        {
            if (Path.GetExtension(path).Equals("." + format, StringComparison.OrdinalIgnoreCase)) continue;
            if (SubtitleFiles.IsText(format))
            {
                // TXT and Markdown are read from SRT or WebVTT; others are put into SRT first.
                var source = Path.GetExtension(path).ToLowerInvariant() is ".srt" or ".vtt" ? path : await SpeechRecognizer.ConvertAsync(path, "srt", ct);
                SubtitleFiles.WriteText(new SavedSubtitle(LanguageOf(source), source), format, null, url);
            }
            else await SpeechRecognizer.ConvertAsync(path, format, ct);
        }
    }

    /// <summary>
    /// The subtitles into the video as tracks players can turn on (MP4's own text format, SRT in MKV, WebVTT in
    /// WebM), each named by its language; the files beside it then go. The picture and sound are copied as they are.
    /// </summary>
    internal static async Task EmbedAsync(string file, List<string> subtitles, CancellationToken ct)
    {
        if (subtitles.Count == 0) return;
        var ffmpeg = ToolManager.FfmpegPath ?? throw new YtDlpException(L.Get("Error_AudioNeedsFfmpeg"));
        var part = MediaConverter.PartPath(file);
        try
        {
            var (code, error) = await ProcessRunner.RunAsync(ffmpeg, EmbedArguments(file, subtitles, part), null, ct);
            if (code != 0 || !File.Exists(part)) throw new YtDlpException(L.Get("Error_EmbedSubtitles"), error);
            var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
            if (!File.Exists(ffprobe)) throw new YtDlpException(L.Get("Error_EmbedSubtitles"), "ffprobe is missing; kept the video and subtitle files");
            var probe = new StringBuilder();
            var (probeCode, probeError) = await ProcessRunner.RunAsync(ffprobe,
                ["-v", "error", "-select_streams", "s", "-count_packets", "-show_entries", "stream=nb_read_packets", "-of", "json", part],
                line => probe.AppendLine(line), ct, stdoutOnly: true);
            if (probeCode != 0 || !HasEmbeddedSubtitles(probe.ToString(), subtitles.Count))
                throw new YtDlpException(L.Get("Error_EmbedSubtitles"), probeError);
            File.Move(part, file, overwrite: true);
            foreach (var s in subtitles) MediaConverter.TryDelete(s);
        }
        finally
        {
            MediaConverter.TryDelete(part);
        }
    }

    internal static bool HasEmbeddedSubtitles(string json, int expected)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array
                && streams.GetArrayLength() == expected && streams.EnumerateArray().All(stream =>
                    stream.TryGetProperty("nb_read_packets", out var packets) && packets.ValueKind == JsonValueKind.String
                    && long.TryParse(packets.GetString(), out var count) && count > 0);
        }
        catch (JsonException) { return false; }
    }

    /// <summary>ffmpeg's arguments for <see cref="EmbedAsync"/> (pure, for testing).</summary>
    internal static List<string> EmbedArguments(string file, List<string> subtitles, string dest)
    {
        var args = new List<string> { "-hide_banner", "-v", "error", "-y", "-i", file };
        foreach (var s in subtitles) args.AddRange(["-i", s]);
        // The video's own tracks, minus subtitles it already had (those would clash in MP4's format).
        args.AddRange(["-map", "0", "-map", "-0:s?"]);
        for (var i = 0; i < subtitles.Count; i++) args.AddRange(["-map", $"{i + 1}:0"]);
        var codec = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".mkv" => "srt",
            ".webm" => "webvtt",
            _ => "mov_text",
        };
        args.AddRange(["-c", "copy", "-c:s", codec]);
        for (var i = 0; i < subtitles.Count; i++)
        {
            var language = LanguageOf(subtitles[i]);
            args.AddRange([$"-metadata:s:s:{i}", $"title={language}"]);
            if (Iso639_2(language) is { } code) args.AddRange([$"-metadata:s:s:{i}", $"language={code}"]);
        }
        args.Add(dest);
        return args;
    }

    /// <summary>The three-letter code players show for a subtitle track ("zh-CN" and Bilibili's "ai-zh" → "chi").</summary>
    internal static string? Iso639_2(string language)
    {
        var code = language.StartsWith("ai-", StringComparison.OrdinalIgnoreCase) ? language[3..] : language;
        return code.Split('-', '_')[0].ToLowerInvariant() switch
        {
            "zh" => "chi",
            "en" => "eng",
            "ja" => "jpn",
            "ko" => "kor",
            "fr" => "fre",
            "de" => "ger",
            "es" => "spa",
            "ru" => "rus",
            "pt" => "por",
            "it" => "ita",
            _ => null,
        };
    }

    /// <summary>Speech recognition on a video or audio file just downloaded: "Title [id].zh.srt" goes next to it.
    /// False when nothing was said (music, silence): no empty file is left.</summary>
    static async Task<bool> RecognizeBesideAsync(string file, string choice, Action<DownloadEvent> onEvent, CancellationToken ct)
    {
        if (!SpeechRecognizer.CanRecognize) throw new YtDlpException(L.Get("Error_AsrNotReady"));
        var work = Path.Combine(SpeechRecognizer.WorkRoot, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(work);
            var (srt, language) = await SpeechRecognizer.RecognizeAsync(file, choice[SubtitleFiles.SpeechPrefix.Length..],
                Path.Combine(work, "speech"), p => onEvent(new RecognizingEvent(p)), ct);
            if (!(await File.ReadAllTextAsync(srt, ct)).Contains("-->", StringComparison.Ordinal))
            {
                Log.Info($"No speech found in {Path.GetFileName(file)}: no subtitles made");
                return false;
            }
            var dest = Path.ChangeExtension(file, null) + $".{language}.srt";
            File.Move(srt, dest, overwrite: true);
            Log.Info($"Subtitles made by speech recognition: {dest}");
            return true;
        }
        finally
        {
            try
            {
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            }
            catch (IOException ex)
            {
                Log.Info($"Speech work folder not removed: {ex.Message}");
            }
        }
    }

    /// <summary>A download with subtitles goes into a folder of its own (see <see cref="NamingTemplate"/>); when no
    /// subtitles came, the file alone needs none, so it moves up and the folder goes. Returns where the file is.</summary>
    internal static string LeaveLoneFolder(string file)
    {
        try
        {
            var folder = Path.GetDirectoryName(file);
            var parent = Path.GetDirectoryName(folder);
            // Only the folder named after the file, holding nothing else; never over a file already there.
            if (folder is null || parent is null || Path.GetFileName(folder) != Path.GetFileNameWithoutExtension(file)
                || Directory.EnumerateFileSystemEntries(folder).Skip(1).Any())
                return file;
            var dest = Path.Combine(parent, Path.GetFileName(file));
            if (File.Exists(dest)) return file;
            File.Move(file, dest);
            Directory.Delete(folder);
            return dest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Info($"Left in its own folder: {ex.Message}");
            return file;
        }
    }

    /// <summary>The subtitles alone. With no language chosen it is the uploader's own subtitles in the languages from
    /// Settings, failing those the automatic ones in the video's own language, then any track, then speech
    /// recognition (when set up). Returns the first file.</summary>
    static async Task<string> DownloadSubtitlesAsync(DownloadRequest req, Action<DownloadEvent> onEvent, CancellationToken ct)
    {
        if (SubtitleFiles.IsSpeech(req.SubtitleLanguage)) return await RecognizeSubtitlesAsync(req, onEvent, ct);
        // Douyin's own downloads don't go through yt-dlp, and its videos come without subtitles.
        if (UrlTools.DetectPlatform(req.Url) == Platform.Douyin)
            return CanFallBackToSpeech(req) ? await RecognizeSubtitlesAsync(req with { SubtitleLanguage = SpeechFallback }, onEvent, ct)
                : throw new YtDlpException(L.Get("Error_NoSubtitles"));
        var target = SubtitleFiles.IsText(req.SubtitleFormat) ? "srt" : req.SubtitleFormat;

        async Task<(List<SavedSubtitle> Files, string? Title, string? Url)> RunOnce(DownloadRequest r)
        {
            string? result = null;
            var (code, error) = await RunWithCookieFallbackAsync(r.Url, env => YtDlpArgs.Download(r, AppSettings.Current, env),
                line => { if (line.StartsWith("VFSUB|", StringComparison.Ordinal)) result = line[6..]; }, ct);
            ct.ThrowIfCancellationRequested();
            if (code != 0) throw new YtDlpException(ErrorMapper.Friendly(error), error);
            return SubtitleFiles.Saved(result, target, r.OutputFolder);
        }

        var saved = await RunOnce(req);
        if (saved.Files.Count == 0 && req.SubtitleLanguage.Length == 0)
        {
            await foreach (var languages in FallbackSubtitleLanguagesAsync(req.Url, ct))
            {
                Log.Info($"No subtitles in the chosen languages, trying {languages}");
                saved = await RunOnce(req with { SubtitleLanguage = languages });
                if (saved.Files.Count == 0) continue;
                if (saved.Files.Count > 1)
                {
                    var kept = KeepOne(saved.Files.Select(f => f.Path).ToList());
                    saved = (saved.Files.Where(f => f.Path == kept).ToList(), saved.Title, saved.Url);
                }
                break;
            }
        }
        if (saved.Files.Count == 0)
        {
            if (!CanFallBackToSpeech(req)) throw new YtDlpException(L.Get("Error_NoSubtitles"));
            Log.Info("No subtitles at all, making them by speech recognition");
            return await RecognizeSubtitlesAsync(req with { SubtitleLanguage = SpeechFallback }, onEvent, ct);
        }
        if (!SubtitleFiles.IsText(req.SubtitleFormat)) return saved.Files[0].Path;
        return saved.Files.Select(f => SubtitleFiles.WriteText(f, req.SubtitleFormat, saved.Title, saved.Url ?? req.Url)).ToList()[0];
    }

    /// <summary>Subtitles made from the sound: the audio is downloaded like any audio download (so Douyin and file
    /// naming work as usual) but into a folder of its own under Temp, so nothing already in the download folder (an
    /// audio download of the same video, say) is reused or removed. The subtitles get the name the audio had:
    /// "Title [id].zh.srt", or "Title [id].zh.asr.srt" when that is taken.</summary>
    static async Task<string> RecognizeSubtitlesAsync(DownloadRequest req, Action<DownloadEvent> onEvent, CancellationToken ct)
    {
        if (!SpeechRecognizer.CanRecognize) throw new YtDlpException(L.Get("Error_AsrNotReady"));
        var work = Path.Combine(SpeechRecognizer.WorkRoot, Guid.NewGuid().ToString("N"));
        try
        {
            string? title = null;
            // MaxHeight 1: where sound only comes with the picture (Douyin), the smallest picture will do.
            var audio = await DownloadAsync(req with
                {
                    Mode = "audio", AudioFormat = "wav", MaxHeight = 1, WriteSubtitles = false, SubtitleLanguage = "", OutputFolder = work,
                },
                e => { if (e is StartedEvent { Title: { } t }) title ??= t; onEvent(e); }, ct);
            if (audio is null || !File.Exists(audio)) throw new YtDlpException(L.Get("Error_AsrFailed"));

            var (srt, language) = await SpeechRecognizer.RecognizeAsync(audio, req.SubtitleLanguage[SubtitleFiles.SpeechPrefix.Length..],
                Path.Combine(work, "speech"), p => onEvent(new RecognizingEvent(p)), ct);
            if (!SubtitleFiles.HasContent(srt)) throw new YtDlpException(L.Get("LocalSub_NoSpeech"));
            // Where the audio would have gone (the same folders and name), with the language before the extension.
            var name = Path.Combine(req.OutputFolder, Path.ChangeExtension(Path.GetRelativePath(work, audio), null));
            var tag = File.Exists($"{name}.{language}.{req.SubtitleFormat}") ? $"{language}.asr" : language;
            var path = $"{name}.{tag}.srt";
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Move(srt, path, overwrite: true);
            return req.SubtitleFormat switch
            {
                "srt" => path,
                "txt" or "md" => SubtitleFiles.WriteText(new SavedSubtitle(language, path), req.SubtitleFormat, title, req.Url),
                _ => await SpeechRecognizer.ConvertAsync(path, req.SubtitleFormat, ct),
            };
        }
        finally
        {
            try
            {
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            }
            catch (IOException ex)
            {
                Log.Info($"Speech work folder not removed: {ex.Message}");
            }
        }
    }

}
