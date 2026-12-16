using System.Globalization;
using System.Text;
using System.Security.Cryptography;
using VidFlow.Models;
using VidFlow.Services;

namespace VidFlow.Tests;

public class FormatSelectionTests
{
    static readonly YtDlpArgs.Environment Env = new(@"C:\ff", null, false);
    static string F(List<string> args) => args[args.IndexOf("-f") + 1];
    static string Arg(List<string> args, string name) => args[args.IndexOf(name) + 1];

    [Fact]
    public void WebmRestrictsToVp9Av1AndOpusAndFallsBackToMkv()
    {
        var req = new DownloadRequest("https://youtu.be/x", "video", 0, false, "o", Container: "webm");
        var args = YtDlpArgs.Download(req, new AppSettings(), Env);
        Assert.StartsWith("bv*[ext!=jpg][ext!=png][ext!=webp][vcodec~='^(vp0?9|av01)']+ba[acodec~='^(opus|vorbis)']", F(args));

        Assert.EndsWith("/bv*[ext!=jpg][ext!=png][ext!=webp]+ba/b[ext!=jpg][ext!=png][ext!=webp]/b", F(args));
        Assert.Equal("webm/mkv", Arg(args, "--merge-output-format"));
    }

    [Fact]
    public void MkvTakesAnyAudioAndRecodeIsOptIn()
    {
        var req = new DownloadRequest("https://youtu.be/x", "video", 0, false, "o", Container: "mkv");
        var args = YtDlpArgs.Download(req, new AppSettings(), Env);
        Assert.Equal("bv*[ext!=jpg][ext!=png][ext!=webp]+ba/b[ext!=jpg][ext!=png][ext!=webp]/b", F(args));
        Assert.Equal("mkv", Arg(args, "--merge-output-format"));
        Assert.DoesNotContain("--recode-video", args);

        var recode = YtDlpArgs.Download(req with { Container = "webm", Codec = "h264", Recode = true }, new AppSettings(), Env);
        Assert.Equal("webm", Arg(recode, "--recode-video"));
    }

    [Fact]
    public void AudioTrackLanguageIsPreferredThenRelaxed()
    {
        var req = new DownloadRequest("https://youtu.be/x", "video", 0, false, "o", AudioLanguage: "ja");
        var chain = F(YtDlpArgs.Download(req, new AppSettings(), Env)).Split('/');
        Assert.Equal("bv*[ext!=jpg][ext!=png][ext!=webp]+ba[acodec^=mp4a][language^=ja]", chain[0]);
        Assert.Contains("bv*[ext!=jpg][ext!=png][ext!=webp]+ba[language^=ja]", chain);
        Assert.Equal("b", chain[^1]);
    }

    [Fact]
    public void AudioQualityLimitsAudioBitrateInVideoMode()
    {
        var req = new DownloadRequest("https://youtu.be/x", "video", 720, false, "o", AudioQuality: 128);
        Assert.Equal("res:720,hdr:HDR10,fps,tbr,abr:128", Arg(YtDlpArgs.Download(req, new AppSettings(), Env), "-S"));
    }

    [Theory]
    [InlineData("mp3", 192, "192K", "ba/b")]
    [InlineData("m4a", 0, "0", "ba[acodec^=mp4a]/ba/b")]  // by codec: Bilibili's FLAC is ".m4a" too
    [InlineData("opus", 160, "160K", "ba[acodec=opus]/ba/b")]
    [InlineData("flac", 320, "0", "ba/b")] // lossless ignores a bitrate
    [InlineData("wav", 0, "0", "ba/b")]
    public void AudioOnlyFormats(string format, int quality, string expectedQuality, string expectedFormat)
    {
        var req = new DownloadRequest("https://youtu.be/x", "audio", 0, false, "o", AudioFormat: format, AudioQuality: quality);
        var args = YtDlpArgs.Download(req, new AppSettings(), Env);
        Assert.Equal(format, Arg(args, "--audio-format"));
        Assert.Equal(expectedQuality, Arg(args, "--audio-quality"));
        Assert.Equal(expectedFormat, F(args));
    }

    [Fact]
    public void LegacyAudioModesStillWork()
    {
        var legacy = new DownloadRequest("https://youtu.be/x", "m4a", 0, false, "o");
        Assert.True(legacy.IsAudio);
        Assert.Equal("m4a", Arg(YtDlpArgs.Download(legacy, new AppSettings(), Env), "--audio-format"));
    }

    [Fact]
    public void JsRuntimeIsPassedWhenDenoIsInstalled()
    {
        var args = YtDlpArgs.Common(new AppSettings(), Env with { DenoPath = @"C:\bin\deno.exe" });
        Assert.Equal(@"deno:C:\bin\deno.exe", Arg(args, "--js-runtimes"));
        Assert.DoesNotContain("--js-runtimes", YtDlpArgs.Common(new AppSettings(), Env));
        Assert.Equal("2.5.4", ToolManager.DenoVersion("deno 2.5.4 (stable, release, x86_64-pc-windows-msvc)"));
    }
}

public class NamingTemplateTests
{
    [Fact]
    public void TranslatesVariablesAndFolders()
    {
        var o = NamingTemplate.ToOutputTemplate("{date} {title}", "{platform}/{uploader}", "YouTube");
        Assert.Equal("YouTube/%(uploader,channel,creator|Unknown)s/%(upload_date>%Y-%m-%d|unknown)s %(title).150B.%(ext)s", o);
    }

    [Fact]
    public void DefaultKeepsTheOldFileName()
    {
        Assert.Equal("%(title).150B [%(id)s].%(ext)s", NamingTemplate.ToOutputTemplate(NamingTemplate.DefaultFileName, "", "YouTube"));
        Assert.Equal("%(title).150B [%(id)s].%(ext)s", NamingTemplate.ToOutputTemplate("   ", "", "YouTube"));
    }

    [Fact]
    public void CleansLiteralTextAndEscapesPercent()
    {
        // Slashes in a file name would create folders; forbidden characters and % are made safe.
        Assert.Equal("a_b_c 100%% %(id)s.%(ext)s", NamingTemplate.ToOutputTemplate("a/b:c 100% {id}", "", "YouTube"));
        Assert.Equal("{unknown}.%(ext)s", NamingTemplate.ToOutputTemplate("{unknown}", "", "YouTube"));
    }

    [Fact]
    public void PreviewShowsAnExample()
    {
        Assert.Equal(@"YouTube\Blender\2014-11-10 Big Buck Bunny.mp4", NamingTemplate.Preview("{date} {title}", "{platform}/{uploader}"));
        Assert.Equal("Big Buck Bunny [aqz-KE-bpKQ].mp3", NamingTemplate.Preview(NamingTemplate.DefaultFileName, "", "mp3"));
    }
}

public class CompatibilityTests
{
    [Fact]
    public void FlagsIncompatibleCombinationsWithASuggestion()
    {
        var webmH264 = FormatCompatibility.Check(new DownloadTemplate { Container = "webm", Codec = "h264" });
        Assert.Equal("mkv", webmH264?.SuggestedContainer);
        Assert.Equal("opus", FormatCompatibility.Check(new DownloadTemplate { Container = "webm", AudioFormat = "aac" })?.SuggestedAudioFormat);
        Assert.Equal("aac", FormatCompatibility.Check(new DownloadTemplate { Container = "mp4", AudioFormat = "opus" })?.SuggestedAudioFormat);
        Assert.NotNull(FormatCompatibility.Check(new DownloadTemplate { Mode = "audio", AudioFormat = "flac" }));
        Assert.Null(FormatCompatibility.Check(new DownloadTemplate { Container = "mkv", Codec = "h265", AudioFormat = "opus" }));
        Assert.Null(FormatCompatibility.Check(new DownloadTemplate()));
    }
}

[Collection("DataDir")]
public class TemplateStoreTests
{
    [Fact]
    public void PresetsCanBeDeletedAndRestored()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vidflow-test-" + Guid.NewGuid());
        var old = AppSettings.DataDir;
        var oldDefault = AppSettings.Current.DefaultTemplateId;
        AppSettings.DataDir = dir;
        AppSettings.Current.DefaultTemplateId = default;
        TemplateStore.ResetCache();
        try
        {
            var best = TemplateStore.BuiltIns[0];
            TemplateStore.SetDefault(best);
            Assert.False(TemplateStore.HasDeletedPresets);

            // Deleting the default moves it to the next one.
            TemplateStore.Delete(best);
            Assert.Null(TemplateStore.Find(best.Id));
            Assert.DoesNotContain(TemplateStore.All, t => t.Id == best.Id);
            Assert.Equal(TemplateStore.BuiltIns[1].Id, TemplateStore.Default.Id);
            Assert.True(TemplateStore.HasDeletedPresets);

            // The last template can't go.
            foreach (var t in TemplateStore.All.ToList()) TemplateStore.Delete(t);
            Assert.Single(TemplateStore.All);
            Assert.False(TemplateStore.CanDelete);

            // Restoring keeps the default.
            var remaining = TemplateStore.Default.Id;
            TemplateStore.RestorePresets();
            Assert.Equal(TemplateStore.BuiltIns.Select(t => t.Id), TemplateStore.All.Select(t => t.Id));
            Assert.Equal(remaining, TemplateStore.Default.Id);
            Assert.False(TemplateStore.HasDeletedPresets);
        }
        finally
        {
            AppSettings.Current.DeletedPresets.Clear();
            AppSettings.Current.DefaultTemplateId = oldDefault;
            AppSettings.DataDir = old;
            TemplateStore.ResetCache();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void CreateEditDuplicateRenameDeleteAndDefault()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vidflow-test-" + Guid.NewGuid());
        var old = AppSettings.DataDir;
        AppSettings.DataDir = dir;
        TemplateStore.ResetCache();
        try
        {
            Assert.Equal(TemplateStore.BuiltIns[0].Id, TemplateStore.Default.Id); // nothing chosen yet

            var mine = TemplateStore.Duplicate(TemplateStore.BuiltIns[2], "Mine");
            Assert.False(mine.IsBuiltIn);
            Assert.Equal("h264", mine.Codec);

            mine.Container = "mkv";
            TemplateStore.Save(mine);
            TemplateStore.Rename(mine, "Renamed");
            TemplateStore.SetDefault(mine);

            TemplateStore.ResetCache(); // reload from disk
            var loaded = TemplateStore.Find(mine.Id)!;
            Assert.Equal("Renamed", loaded.DisplayName);
            Assert.Equal("mkv", loaded.Container);
            Assert.Equal(mine.Id, TemplateStore.Default.Id);

            Assert.Equal("Renamed (2)", TemplateStore.UniqueName("Renamed"));
            Assert.Throws<InvalidOperationException>(() => TemplateStore.Save(TemplateStore.BuiltIns[0]));

            TemplateStore.Delete(loaded);
            Assert.Null(TemplateStore.Find(mine.Id));
            Assert.Equal(TemplateStore.BuiltIns[0].Id, TemplateStore.Default.Id); // default falls back
        }
        finally
        {
            AppSettings.DataDir = old;
            TemplateStore.ResetCache();
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TemplateCopyIsIndependentForPerTaskOverrides()
    {
        var t = TemplateStore.BuiltIns[1];
        var copy = t.Clone();
        copy.MaxHeight = 720;
        Assert.Equal(1080, t.MaxHeight); // the preset is untouched
        Assert.False(copy.SameOptionsAs(t));
        var req = copy.ToRequest("https://youtu.be/x", @"C:\out");
        Assert.Equal(720, req.MaxHeight);
        Assert.Equal("video", req.Mode);
    }
}

public class AudioLanguageTests
{
    [Fact]
    public void ListsTracksOriginalFirstOnlyWhenThereIsAChoice()
    {
        const string multi = """
        {"title":"t","webpage_url":"https://www.youtube.com/watch?v=x","formats":[
          {"format_id":"a1","vcodec":"none","acodec":"opus","language":"es","language_preference":-1},
          {"format_id":"a2","vcodec":"none","acodec":"opus","language":"en","language_preference":10},
          {"format_id":"a3","vcodec":"none","acodec":"mp4a","language":"ja","language_preference":-1},
          {"format_id":"v","vcodec":"avc1","acodec":"none","height":720,"language":"en"}]}
        """;
        var v = Assert.IsType<VideoInfo>(InfoParser.Parse(multi, "https://youtu.be/x"));
        Assert.Equal(["en", "es", "ja"], v.AudioLanguages);

        const string single = """{"title":"t","formats":[{"vcodec":"none","acodec":"opus","language":"en"}]}""";
        Assert.Empty(Assert.IsType<VideoInfo>(InfoParser.Parse(single, "https://youtu.be/x")).AudioLanguages);
    }
}

[Collection("DataDir")]
public class UpdateServiceTests
{
    [Fact]
    public void EachArchitectureHasItsOwnManifest()
    {
        // x64 keeps the name every earlier version reads.
        Assert.Equal("update.json", UpdateService.ManifestName("x64"));
        Assert.Equal("update-arm64.json", UpdateService.ManifestName("arm64"));
        Assert.Equal("x64", UpdateService.Arch); // the tests run as x64
    }

    [Fact]
    public async Task VerifiesSizeAndChecksum()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(file, [1, 2, 3, 4]);
            var hash = Convert.ToHexString(SHA256.HashData(new byte[] { 1, 2, 3, 4 }));
            var good = new UpdateManifest("9.9.9", "u", hash, 4, "", DateTime.Now);
            Assert.True(await UpdateService.VerifyAsync(file, good));
            Assert.False(await UpdateService.VerifyAsync(file, good with { Size = 5 }));
            Assert.False(await UpdateService.VerifyAsync(file, good with { Sha256 = new string('0', 64) }));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void ComparesVersions()
    {
        var m = new UpdateManifest("1.2.0", "u", "", 0, "", DateTime.Now);
        Assert.True(UpdateService.IsNewer(m, new Version(1, 1, 1)));
        Assert.False(UpdateService.IsNewer(m, new Version(1, 2, 0)));
        Assert.False(UpdateService.IsNewer(m with { Version = "garbage" }, new Version(1, 0)));
    }

    [Fact]
    public async Task DownloadsFromALocalManifestAndDetectsFailedInstalls()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vidflow-test-" + Guid.NewGuid());
        var old = AppSettings.DataDir;
        AppSettings.DataDir = dir;
        try
        {
            Directory.CreateDirectory(dir);
            var source = Path.Combine(dir, "setup.exe");
            await File.WriteAllBytesAsync(source, [9, 8, 7]);
            var m = new UpdateManifest("2.0.0", source, Convert.ToHexString(SHA256.HashData(new byte[] { 9, 8, 7 })), 3, "notes", DateTime.Now);

            var installer = await UpdateService.DownloadAsync(m, null, CancellationToken.None);
            Assert.True(await UpdateService.VerifyAsync(installer, m));

            // A corrupt package is rejected after the retries.
            await Assert.ThrowsAnyAsync<Exception>(() => UpdateService.DownloadAsync(m with { Version = "2.0.1", Sha256 = new string('0', 64) }, null, CancellationToken.None));

            // Pending marker: still on the old version at next start → the install failed (rolled back).
            Directory.CreateDirectory(Path.Combine(dir, "updates"));
            File.WriteAllText(Path.Combine(dir, "updates", "pending.json"), """{"Version":"2.0.0","StartedAt":"2026-10-25T00:00:00"}""");
            Assert.Equal((UpdateOutcome.Failed, "2.0.0"), UpdateService.CheckPendingResult(new Version(1, 9, 0)));
            Assert.Equal((UpdateOutcome.None, (string?)null), UpdateService.CheckPendingResult(new Version(1, 9, 0))); // reported once

            File.WriteAllText(Path.Combine(dir, "updates", "pending.json"), """{"Version":"2.0.0","StartedAt":"2026-10-25T00:00:00"}""");
            Assert.Equal((UpdateOutcome.Succeeded, "2.0.0"), UpdateService.CheckPendingResult(new Version(2, 0, 0)));
        }
        finally
        {
            AppSettings.DataDir = old;
            Directory.Delete(dir, true);
        }
    }
}

public class SubtitleLanguageTests
{
    [Fact]
    public void OldDefaultSettingReadsAsTicks()
    {
        var (chosen, other) = SubtitleLanguageSet.Split("zh-Hans,zh-Hant,zh-CN,zh-TW,zh,ai-zh,en");
        Assert.Equal(["en", "zh-Hans", "zh-Hant"], chosen.Order());
        Assert.Equal("", other);
    }

    [Fact]
    public void RegionalCodesBelongToTheirLanguageAndUnknownCodesAreKept()
    {
        var (chosen, other) = SubtitleLanguageSet.Split("en-US, ja , fr，de;zh-HK");
        Assert.Equal(["en", "ja", "zh-Hant"], chosen.Order());
        Assert.Equal("fr, de", other);
    }

    [Fact]
    public void JoinWritesEveryCodeOfTickedLanguagesWithoutDuplicates()
    {
        Assert.Equal("zh-Hans,zh-CN,zh,ai-zh,en.*,fr", SubtitleLanguageSet.Join(["en", "zh-Hans"], "fr, en.*"));
        Assert.Equal("", SubtitleLanguageSet.Join([], " "));
        Assert.Equal("简体中文, English, fr", SubtitleLanguageSet.Describe("zh,en,fr"));
    }

    [Fact]
    public void EmptySettingFallsBackToChineseAndEnglish()
    {
        var req = new DownloadRequest("https://youtu.be/x", "video", 0, true, "o");
        var args = YtDlpArgs.Download(req, new AppSettings { SubtitleLanguages = "" }, new YtDlpArgs.Environment(@"C:\ff", null, false));
        Assert.Equal(SubtitleLanguageSet.Fallback, args[args.IndexOf("--sub-langs") + 1]);
    }
}

public class NamingPresetTests
{
    [Fact]
    public void PresetsUseOnlyKnownVariables()
    {
        Assert.Contains(NamingTemplate.DefaultFileName, NamingTemplate.FilePresets);
        Assert.All(NamingTemplate.FilePresets, p => Assert.Empty(NamingTemplate.UnknownVariables(p)));
    }

    [Fact]
    public void UnknownVariablesAreReported()
    {
        Assert.Equal(["author", "views"], NamingTemplate.UnknownVariables("{author} {title} {views} {author}"));
    }
}

public class BilibiliQrLoginTests
{
    [Theory]
    [InlineData(86101, QrLoginState.Waiting)]
    [InlineData(86090, QrLoginState.Scanned)]
    [InlineData(86038, QrLoginState.Expired)]
    [InlineData(0, QrLoginState.Success)]
    public void PollCodesMapToStates(int code, QrLoginState expected)
    {
        var json = """{"code":0,"message":"OK","data":{"url":"","refresh_token":"","timestamp":0,"code":""" + code + ""","message":""}}""";
        Assert.Equal(expected, BilibiliQrLogin.ParsePoll(json).State);
    }

    [Fact]
    public void SuccessUrlBecomesLoginCookies()
    {
        var url = "https://passport.biligame.com/x/passport-login/web/crossDomain?DedeUserID=123&DedeUserID__ckMd5=abc"
                  + "&Expires=1893456000&SESSDATA=s%2C1893456000%2Cxyz&bili_jct=jct&gourl=https%3A%2F%2Fwww.bilibili.com";
        var cookies = BilibiliQrLogin.CookiesFromUrl(url);
        Assert.Equal(["DedeUserID", "DedeUserID__ckMd5", "SESSDATA", "bili_jct"], cookies.Select(c => c.Name));
        var sess = cookies.Single(c => c.Name == "SESSDATA");
        Assert.Equal("s,1893456000,xyz", sess.Value);
        Assert.Equal(".bilibili.com", sess.Domain);
        Assert.True(sess.HttpOnly);
        Assert.Equal(1893456000, sess.Expires);

        // Written out, it counts as signed in to Bilibili.
        var line = AccountStore.ToNetscape(cookies).Split('\n').Single(l => l.Contains("SESSDATA"));
        Assert.StartsWith("#HttpOnly_.bilibili.com\tTRUE\t/\t", line);
    }

    [Fact]
    public void NonLoginUrlGivesNoCookies() => Assert.Empty(BilibiliQrLogin.CookiesFromUrl(""));
}

[Collection("DataDir")]
public class AccountStoreChangeTests
{
    [Fact]
    public async Task SavingCookiesNotifiesListeners()
    {
        var old = AppSettings.DataDir;
        var dir = Path.Combine(Path.GetTempPath(), "vidflow-acct-" + Guid.NewGuid().ToString("N"));
        AppSettings.DataDir = dir;
        var raised = 0;
        void OnChanged() => raised++;
        AccountStore.Changed += OnChanged;
        try
        {
            await AccountStore.WriteAsync(BilibiliQrLogin.CookiesFromUrl(
                "https://passport.biligame.com/x/passport-login/web/crossDomain?DedeUserID=1&SESSDATA=s&bili_jct=j&Expires=1893456000"));
            Assert.Equal(1, raised);
            Assert.True(AccountStore.IsLoggedIn(Platform.Bilibili));
        }
        finally
        {
            AccountStore.Changed -= OnChanged;
            AppSettings.DataDir = old;
            Directory.Delete(dir, true);
        }
    }
}

public class DouyinLinkTests
{
    [Theory]
    [InlineData("https://www.douyin.com/video/7412345678901234567", "https://www.douyin.com/video/7412345678901234567")]
    [InlineData("https://www.douyin.com/jingxuan?modal_id=7412345678901234567", "https://www.douyin.com/video/7412345678901234567")]
    [InlineData("https://www.douyin.com/user/MS4wLjAB?from_tab_name=main&modal_id=7412345678901234567", "https://www.douyin.com/video/7412345678901234567")]
    [InlineData("https://www.iesdouyin.com/share/video/7412345678901234567/?region=CN", "https://www.douyin.com/video/7412345678901234567")]
    public void LinksBecomeVideoLinks(string url, string expected) => Assert.Equal(expected, UrlTools.CanonicalDouyinUrl(url));

    [Fact]
    public void ShareTextYieldsTheShortLinkAndIsRecognised()
    {
        var share = "7.94 复制打开抖音，看看【某某的作品】今天的晚霞 # 风景 https://v.douyin.com/iABCdEf/ 12/31 Abc:/";
        var url = UrlTools.ExtractUrl(share);
        Assert.Equal("https://v.douyin.com/iABCdEf/", url);
        Assert.Equal(Platform.Douyin, UrlTools.DetectPlatform(url!));
        Assert.True(UrlTools.IsShortLink(url!));
        Assert.Null(UrlTools.CanonicalDouyinUrl(url!)); // resolved over the network by ShortLinks
    }

    [Fact]
    public void ProfilePagesAreNotVideos() => Assert.Null(UrlTools.CanonicalDouyinUrl("https://www.douyin.com/user/MS4wLjAB"));

    /// <summary>Shape of Douyin's web aweme/detail answer (trimmed to the fields VidFlow reads).</summary>
    const string Detail = """
        {"status_code":0,"aweme_detail":{
          "aweme_id":"7412345678901234567","desc":"晚霞 #风景\n第二行","create_time":1730000000,
          "author":{"nickname":"某某"},
          "images":null,
          "video":{"duration":15200,
            "cover":{"url_list":["https://p3.douyinpic.com/cover.jpeg"]},
            "play_addr":{"url_list":["https://www.douyin.com/aweme/v1/play/?video_id=v0"],"width":720,"height":1280},
            "bit_rate":[
              {"bit_rate":1200000,"is_h265":0,"play_addr":{"url_list":["https://www.douyin.com/aweme/v1/play/?x=1","https://v26-web.douyinvod.com/720.mp4"],"width":720,"height":1280,"data_size":2000000}},
              {"bit_rate":2600000,"is_h265":1,"play_addr":{"url_list":["https://v26-web.douyinvod.com/1080-h265.mp4"],"width":1080,"height":1920,"data_size":5000000}},
              {"bit_rate":3100000,"is_h265":0,"play_addr":{"url_list":["https://v26-web.douyinvod.com/1080-h264.mp4"],"width":1080,"height":1920,"data_size":6000000}}
            ]}}}
        """;

    [Fact]
    public void DetailBecomesVideoInfo()
    {
        var video = DouyinParser.Parse(Detail);
        Assert.Equal("7412345678901234567", video.Id);
        Assert.Equal("某某", video.Author);
        Assert.Equal(15.2, video.Duration);
        Assert.Equal("https://v26-web.douyinvod.com/720.mp4", video.Streams.Single(s => s.Resolution == 720).Url); // CDN over redirect

        var info = DouyinParser.ToVideoInfo(video);
        Assert.Equal("https://www.douyin.com/video/7412345678901234567", info.Url);
        Assert.Equal(Platform.Douyin, info.Platform);
        Assert.Equal([1080, 720], info.Qualities.Select(q => q.Height)); // portrait: the short side
        Assert.Equal(6000000, info.Qualities[0].EstimatedBytes);
        Assert.Equal(1080, info.Codecs["h265"]);
    }

    [Theory]
    [InlineData(0, "auto", "1080-h264.mp4")]     // best: highest resolution, then bitrate
    [InlineData(0, "h265", "1080-h265.mp4")]
    [InlineData(720, "auto", "720.mp4")]
    [InlineData(480, "auto", "720.mp4")]          // nothing that small: the smallest there is
    [InlineData(720, "h265", "720.mp4")]          // codec not offered at that size: fall back
    public void PicksTheStreamThatFits(int maxHeight, string codec, string expected) =>
        Assert.EndsWith(expected, DouyinParser.Pick(DouyinParser.Parse(Detail), maxHeight, codec).Url);

    [Fact]
    public void PhotoPostsAndMissingVideosAreRefused()
    {
        Assert.Throws<YtDlpException>(() => DouyinParser.Parse("""{"status_code":0,"aweme_detail":null}"""));
        Assert.Throws<YtDlpException>(() => DouyinParser.Parse(
            """{"aweme_detail":{"aweme_id":"1","desc":"","images":[{"url_list":["a"]}],"video":{}}}"""));
    }

    [Fact]
    public void KnownValuesNameTheFile()
    {
        var known = new Dictionary<string, string?> { ["title"] = "晚霞 #风景\n第二行", ["uploader"] = "某某", ["id"] = "7412" };
        var output = NamingTemplate.ToOutputTemplate("{uploader} - {title} [{id}]", "{platform}", "抖音", known);
        Assert.Equal("抖音/某某 - 晚霞 #风景 第二行 [7412].%(ext)s", output);
    }
}

public class PlatformLinkTests
{
    [Theory]
    [InlineData("https://weibo.com/tv/show/1034:5356122991951924", Platform.Weibo)]
    [InlineData("https://m.weibo.cn/status/5123456789012345", Platform.Weibo)]
    [InlineData("http://t.cn/AXlFHACG", Platform.Weibo)]
    [InlineData("https://www.xiaohongshu.com/explore/6411cf99000000001300b6d9?xsec_token=AB", Platform.Xiaohongshu)]
    [InlineData("http://xhslink.com/a/AbCdEf", Platform.Xiaohongshu)]
    [InlineData("https://x.com/NASA/status/2113776971603689874", Platform.X)]
    [InlineData("https://twitter.com/NASA/status/2113776971603689874", Platform.X)]
    [InlineData("https://mobile.twitter.com/NASA/status/2113776971603689874", Platform.X)]
    [InlineData("https://t.co/abc123", Platform.X)]
    [InlineData("https://www.iesdouyin.com/share/video/7412345678901234567/", Platform.Douyin)]
    [InlineData("https://www.netflix.com/title/1", Platform.Other)]   // not "x.com"
    [InlineData("https://notweibo.com.example.org/", Platform.Other)]
    [InlineData("not a link", Platform.Other)]
    public void PlatformComesFromTheHost(string url, Platform expected) => Assert.Equal(expected, UrlTools.DetectPlatform(url));

    [Theory]
    [InlineData("https://video.weibo.com/show?fid=1034:5356122991951924", "https://weibo.com/tv/show/1034:5356122991951924")]
    [InlineData("https://weibo.com/tv/show/1034:5356122991951924?from=old_pc_videoshow", "https://weibo.com/tv/show/1034:5356122991951924")]
    [InlineData("https://video.weibo.com/show?fid=1034%3A5356122991951924", "https://weibo.com/tv/show/1034:5356122991951924")]
    public void WeiboVideoLinksBecomeTvLinks(string url, string expected) => Assert.Equal(expected, UrlTools.CanonicalWeiboUrl(url));

    [Fact]
    public void WeiboPostLinksAreLeftForYtDlp() => Assert.Null(UrlTools.Canonical("https://m.weibo.cn/status/5123456789012345"));

    [Theory]
    [InlineData("http://t.cn/AXlFHACG", true)]
    [InlineData("http://xhslink.com/a/AbCdEf", true)]
    [InlineData("https://v.douyin.com/iABCdEf/", true)]
    [InlineData("https://t.co/abc123", false)]          // yt-dlp follows these itself
    [InlineData("https://weibo.com/tv/show/1034:1", false)]
    public void ShortLinksAreRecognised(string url, bool expected) => Assert.Equal(expected, UrlTools.IsShortLink(url));

    [Fact]
    public void OnlySomePlatformsHaveSignIn()
    {
        Assert.True(AccountStore.HasSignIn(Platform.Bilibili));
        Assert.False(AccountStore.HasSignIn(Platform.Weibo));
        Assert.False(AccountStore.IsLoggedIn(Platform.X));
    }
}

public class ImageFormatTests
{
    [Fact]
    public void PreviewImagesAreNotQualitiesAndPortraitUsesTheShortSide()
    {
        // Weibo lists a 180x320 JPEG "scrubber" among its formats; its videos are portrait.
        const string json = """
            {"_type":"video","id":"5356127206245063","title":"t","webpage_url":"https://weibo.com/tv/show/1034:1","duration":132,
             "formats":[
               {"format_id":"scrubber_hd","ext":"jpg","width":180,"height":320,"vcodec":"unknown","acodec":"unknown"},
               {"format_id":"mp4_hd","ext":"mp4","width":540,"height":820,"vcodec":"avc1.64001f","acodec":"mp4a.40.5","filesize":16230000},
               {"format_id":"mp4_1080p","ext":"mp4","width":1080,"height":1644,"vcodec":"avc1.640032","acodec":"mp4a.40.5","filesize":43350000}]}
            """;
        var info = Assert.IsType<VideoInfo>(InfoParser.Parse(json, "https://weibo.com/tv/show/1034:1"));
        Assert.Equal([1080, 540], info.Qualities.Select(q => q.Height));
        Assert.Equal(1080, info.Codecs["h264"]);
    }

    [Fact]
    public void FormatSelectionNeverPicksAnImage()
    {
        var req = new DownloadRequest("https://weibo.com/tv/show/1034:1", "video", 320, false, "o");
        var args = YtDlpArgs.Download(req, new AppSettings(), new YtDlpArgs.Environment(@"C:\ff", null, false));
        var chain = args[args.IndexOf("-f") + 1].Split('/');
        Assert.All(chain[..^1], s => Assert.Contains("[ext!=jpg]", s));
        Assert.Equal("res:320,hdr:HDR10,fps,tbr", args[args.IndexOf("-S") + 1]);
    }
}

public class MediaFeatureTests
{
    static readonly YtDlpArgs.Environment Env = new(@"C:\ff", null, false);
    static string Arg(List<string> args, string name) => args[args.IndexOf(name) + 1];

    /// <summary>Trimmed from yt-dlp's answer for a Bilibili video with Dolby Vision, Dolby Atmos and Hi-Res.</summary>
    const string Bilibili = """
        {"_type":"video","id":"BV18bnN6nEC6","title":"t","webpage_url":"https://www.bilibili.com/video/BV18bnN6nEC6","duration":200,
         "formats":[
           {"format_id":"30250","ext":"m4a","vcodec":"none","acodec":"ec-3","tbr":1665},
           {"format_id":"30280","ext":"m4a","vcodec":"none","acodec":"mp4a.40.2","tbr":320},
           {"format_id":"30251","ext":"m4a","vcodec":"none","acodec":"flac","tbr":1690},
           {"format_id":"30120","ext":"mp4","width":3840,"height":2160,"vcodec":"avc1.640034","acodec":"none","dynamic_range":"SDR","tbr":21240},
           {"format_id":"30126","ext":"mp4","width":3840,"height":2160,"vcodec":"hvc1.2.4.L156.90","acodec":"none","dynamic_range":"DV","tbr":21003}]}
        """;

    [Fact]
    public void FeaturesAreDetected()
    {
        var info = Assert.IsType<VideoInfo>(InfoParser.Parse(Bilibili, "https://www.bilibili.com/video/BV18bnN6nEC6"));
        Assert.Equal(["DV"], info.HdrKinds);
        Assert.True(info.HasDolbyVision);
        Assert.False(info.HasHdr);
        Assert.True(info.HasHiRes);
        Assert.True(info.HasAtmos);
        Assert.Equal(["DV", MediaFeatures.HiRes, MediaFeatures.Atmos], info.Features);
    }

    [Theory]
    [InlineData(MediaFeatures.Auto, false, "res,hdr:HDR10,fps,tbr")]   // HDR10 / HLG yes, Dolby Vision only on request
    [InlineData(MediaFeatures.DolbyVision, false, "res,hdr,fps,tbr")]
    [InlineData(MediaFeatures.Sdr, false, "res,hdr:SDR,fps,tbr")]
    [InlineData(MediaFeatures.Auto, true, "res,hdr:SDR,vcodec:h264,acodec:m4a,fps,tbr")]  // compatibility mode
    public void PictureSteersTheSort(string picture, bool compatibility, string expected)
    {
        var req = new DownloadRequest("https://www.bilibili.com/video/BV1", "video", 0, false, "o", DynamicRange: picture);
        Assert.Equal(expected, Arg(YtDlpArgs.Download(req, new AppSettings { PreferH264 = compatibility }, Env), "-S"));
    }

    [Fact]
    public void DolbyVisionAndHiResGoToMkvWithoutReencoding()
    {
        var dv = new DownloadRequest("https://www.bilibili.com/video/BV1", "video", 0, false, "o", Recode: true, DynamicRange: MediaFeatures.DolbyVision);
        var args = YtDlpArgs.Download(dv, new AppSettings(), Env);
        Assert.Equal("mkv", Arg(args, "--merge-output-format"));
        Assert.DoesNotContain("--recode-video", args);

        var hiRes = new DownloadRequest("https://www.bilibili.com/video/BV1", "video", 0, false, "o", AudioFormat: MediaFeatures.HiRes);
        var hiResArgs = YtDlpArgs.Download(hiRes, new AppSettings(), Env);
        Assert.Equal("mkv", Arg(hiResArgs, "--merge-output-format"));
        Assert.Contains("+ba[acodec~='^(flac|alac)']", Arg(hiResArgs, "-f"));

        var atmos = new DownloadRequest("https://www.bilibili.com/video/BV1", "video", 0, false, "o", AudioFormat: MediaFeatures.Atmos);
        Assert.Contains("+ba[acodec~='^(ec-?3|eac3|ac-?4)']", Arg(YtDlpArgs.Download(atmos, new AppSettings(), Env), "-f"));
    }

    [Fact]
    public void Mp4AutoAudioIsAacByCodecNotExtension()
    {
        // Bilibili labels its FLAC track ".m4a": an extension filter would let it into MP4.
        var req = new DownloadRequest("https://www.bilibili.com/video/BV1", "video", 0, false, "o");
        Assert.StartsWith("bv*[ext!=jpg][ext!=png][ext!=webp]+ba[acodec^=mp4a]", Arg(YtDlpArgs.Download(req, new AppSettings(), Env), "-f"));
    }

    [Fact]
    public void OriginalAudioKeepsTheSource()
    {
        var req = new DownloadRequest("https://www.bilibili.com/video/BV1", "audio", 0, false, "o", AudioFormat: MediaFeatures.Original);
        var args = YtDlpArgs.Download(req, new AppSettings(), Env);
        Assert.Equal("best", Arg(args, "--audio-format"));
        Assert.Equal("0", Arg(args, "--audio-quality"));
    }

    [Fact]
    public void AdviceFollowsWhatTheVideoOffers()
    {
        var info = Assert.IsType<VideoInfo>(InfoParser.Parse(Bilibili, "https://www.bilibili.com/video/BV18bnN6nEC6"));

        var mp3 = new DownloadTemplate { Mode = "audio", AudioFormat = "mp3" };
        Assert.Equal("flac", FormatCompatibility.Check(mp3, info)!.SuggestedAudioFormat);
        Assert.Null(FormatCompatibility.Check(mp3));                                    // no Hi-Res known: nothing to say
        Assert.Null(FormatCompatibility.Check(new DownloadTemplate { Mode = "audio", AudioFormat = "flac" }, info));

        var dv = FormatCompatibility.Check(new DownloadTemplate { DynamicRange = MediaFeatures.DolbyVision }, info)!;
        Assert.True(dv.Info);
        Assert.Equal("mkv", dv.SuggestedContainer);
        Assert.Null(FormatCompatibility.Check(new DownloadTemplate { DynamicRange = MediaFeatures.DolbyVision, Container = "mkv" }, info));
    }

    [Fact]
    public void SummaryNamesEveryChoiceIncludingDefaults()
    {
        string T(string key) => VidFlow.Localization.L.Get(key);
        Assert.Equal($"{T("Mode_Video")} · MP4 · {T("Quality_Best")} · {T("Label_CodecAuto")} · {T("Label_NoSubtitles")}",
            DownloadLabels.Summary(new DownloadTemplate()));
        Assert.Equal($"{T("Mode_Video")} · MP4 · 1080p · H.264 · AAC · {T("Label_NoSubtitles")}",
            DownloadLabels.Summary(new DownloadTemplate { MaxHeight = 1080, Codec = "h264", AudioFormat = "aac" }));
        Assert.Equal($"{T("Mode_Audio")} · MP3 · {T("AudioQuality_Best")}", DownloadLabels.Summary(new DownloadTemplate { Mode = "audio", AudioFormat = "mp3" }));
        Assert.Equal($"{T("Mode_Audio")} · FLAC", DownloadLabels.Summary(new DownloadTemplate { Mode = "audio", AudioFormat = "flac" }));
        Assert.Equal(T("Mode_Cover"), DownloadLabels.Summary(new DownloadTemplate { Mode = "cover", Subtitles = true }));
    }

    [Fact]
    public void LabelsMentionTheChoices()
    {
        var t = new DownloadTemplate { DynamicRange = MediaFeatures.DolbyVision, AudioFormat = MediaFeatures.HiRes };
        var summary = DownloadLabels.Summary(t);
        Assert.Contains(MediaFeatures.Label("DV"), summary);
        Assert.Contains(MediaFeatures.Label(MediaFeatures.HiRes), summary);
        Assert.StartsWith("MKV", DownloadLabels.Label(t.ToRequest("https://www.bilibili.com/video/BV1", "o"), null).Split("·")[1].Trim());
    }
}

public class DouyinPhotoTests
{
    const string Post = """
        {"aweme_detail":{"aweme_id":"7433","desc":" 图文标题 ","create_time":1725812837,"author":{"nickname":"某某"},
          "music":{"play_url":{"url_list":["https://a/m.mp3"]}},
          "video":{"play_addr":{"url_list":["https://a/silent.mp4"]}},
          "images":[{"url_list":["https://a/1.webp","https://b/1.jpg"]},{"url_list":["https://a/2.webp"]},{"url_list":[]}]}}
        """;

    [Fact]
    public void ReadsAPhotoPost()
    {
        var post = DouyinParser.ParsePhotos(Post)!;
        Assert.Equal("图文标题", post.Title);
        Assert.Equal("某某", post.Author);
        Assert.Equal("https://a/m.mp3", post.MusicUrl);
        Assert.Equal("https://a/1.webp", post.Cover);
        Assert.Equal(2, post.Images.Count);
        Assert.Equal(["https://a/1.webp", "https://b/1.jpg"], post.Images[0].Urls);

        var info = DouyinParser.ToVideoInfo(post);
        Assert.Equal("https://www.douyin.com/note/7433", info.Url);
        Assert.True(info.IsPhotoPost);
        Assert.Equal(Platform.Douyin, info.Platform);
    }

    [Theory]
    [InlineData("""{"aweme_detail":{"aweme_id":"1","video":{}}}""")]
    [InlineData("""{"aweme_detail":{"aweme_id":"1","images":null,"video":{}}}""")]
    [InlineData("""{"aweme_detail":{"aweme_id":"1","images":[],"video":{}}}""")]
    [InlineData("""{"aweme_detail":null}""")]
    public void AVideoIsNotAPhotoPost(string json) => Assert.Null(DouyinParser.ParsePhotos(json));

    [Theory]
    [InlineData("https://www.douyin.com/note/7433523124836060417", "https://www.douyin.com/note/7433523124836060417")]
    [InlineData("https://www.iesdouyin.com/share/note/7433523124836060417/?x=1", "https://www.douyin.com/note/7433523124836060417")]
    [InlineData("https://www.iesdouyin.com/share/slides/7433523124836060417/", "https://www.douyin.com/note/7433523124836060417")]
    [InlineData("https://www.douyin.com/video/7433523124836060417", "https://www.douyin.com/video/7433523124836060417")]
    public void LinksKeepTheirKind(string url, string expected) => Assert.Equal(expected, UrlTools.CanonicalDouyinUrl(url));
}

[Collection("DataDir")]
public class TikTokPhotoTests
{
    static string Page(string item) =>
        """<html><script id="__UNIVERSAL_DATA_FOR_REHYDRATION__" type="application/json">{"__DEFAULT_SCOPE__":{"webapp.video-detail":{"statusCode":0,"itemInfo":{"itemStruct":"""
        + item + "}}}}</script></html>";

    const string Post = """
        {"id":"741","desc":" A title/with: bad?chars ","createTime":"1725812837","author":{"uniqueId":"me","nickname":"Dinky"},
         "music":{"playUrl":"https://a/m.mp3"},
         "imagePost":{"title":"t","cover":{"imageURL":{"urlList":["https://a/c.jpg"]}},
           "images":[{"imageURL":{"urlList":["https://a/1.jpg","https://b/1.jpg"]}},{"imageURL":{"urlList":["https://a/2.jpg"]}},{"imageURL":{"urlList":[]}}]}}
        """;

    [Fact]
    public void ReadsThePostFromThePage()
    {
        var post = TikTokPhotos.Parse(Page(Post))!;
        Assert.Equal("741", post.Id);
        Assert.Equal("A title/with: bad?chars", post.Title);
        Assert.Equal("Dinky", post.Author);
        Assert.Equal("https://a/c.jpg", post.Cover);
        Assert.Equal("https://a/m.mp3", post.MusicUrl);
        Assert.Equal(2, post.Images.Count); // one without addresses is left out
        Assert.Equal(["https://a/1.jpg", "https://b/1.jpg"], post.Images[0].Urls);
        Assert.Equal("A title_with_ bad_chars [741]", PhotoPosts.FolderName(post));
    }

    [Theory]
    [InlineData("<html>no data</html>")]
    [InlineData("<script id=\"__UNIVERSAL_DATA_FOR_REHYDRATION__\">not json</script>")]
    public void OtherPagesAreNotPhotoPosts(string html) => Assert.Null(TikTokPhotos.Parse(html));

    [Fact]
    public void AVideoIsNotAPhotoPost() => Assert.Null(TikTokPhotos.Parse(Page("""{"id":"1","video":{}}""")));

    [Fact]
    public void AddressesAreTold()
    {
        const string photo = "https://www.tiktok.com/@me/photo/741?x=1";
        Assert.True(TikTokPhotos.IsPhotoUrl(photo));
        Assert.False(TikTokPhotos.IsPhotoUrl("https://www.tiktok.com/@me/video/741"));
        Assert.Equal("https://www.tiktok.com/@me/video/741", TikTokPhotos.DataPageUrl(photo));
        Assert.Null(TikTokPhotos.DataPageUrl("https://www.tiktok.com/@me"));

        Assert.True(UrlTools.IsShortLink("https://vm.tiktok.com/ZM1/"));
        Assert.True(UrlTools.IsShortLink("https://www.tiktok.com/t/ZT1/"));
        Assert.False(UrlTools.IsShortLink(photo));
    }

    [Fact]
    public void ARequestIsLabelledAndFilteredAsPhotos()
    {
        var request = PhotoPosts.Request("https://www.tiktok.com/@me/photo/741", "o");
        Assert.True(request.IsPhotos);
        Assert.False(request.IsAudio);
        Assert.Equal(DownloadKind.Photos, DownloadFilter.KindOf(request));
        Assert.Contains(VidFlow.Localization.L.Get("Mode_Photos"), DownloadLabels.Label(request, null));
    }

    [Theory]
    [InlineData("image/jpeg", ".x", ".jpg")]
    [InlineData("image/webp", ".x", ".webp")]
    [InlineData("audio/mpeg", ".x", ".mp3")]
    [InlineData("application/octet-stream", ".mp3", ".mp3")]
    [InlineData(null, ".jpg", ".jpg")]
    public void TheExtensionFollowsTheContentType(string? type, string fallback, string expected) =>
        Assert.Equal(expected, PhotoPosts.ExtensionFor(type, fallback));

    [Fact]
    public void TikTokSignInIsTracked()
    {
        var old = AppSettings.DataDir;
        var dir = Path.Combine(Path.GetTempPath(), "vidflow-test-" + Guid.NewGuid());
        AppSettings.DataDir = dir;
        try
        {
            Assert.False(AccountStore.IsLoggedIn(Platform.TikTok));
            Assert.Null(AccountStore.CookieHeader(Platform.TikTok));
            Directory.CreateDirectory(dir);
            File.WriteAllText(AccountStore.CookieFile, ".tiktok.com\tTRUE\t/\tTRUE\t0\tsessionid\tabc\n.tiktok.com\tTRUE\t/\tTRUE\t0\ttt\t1\n.douyin.com\tTRUE\t/\tTRUE\t0\tother\tz\n");
            Assert.True(AccountStore.HasSignIn(Platform.TikTok));
            Assert.True(AccountStore.IsLoggedIn(Platform.TikTok));
            Assert.False(AccountStore.IsLoggedIn(Platform.Douyin));
            Assert.True(AccountStore.HasAnyLogin);
            Assert.Equal("sessionid=abc; tt=1", AccountStore.CookieHeader(Platform.TikTok));
        }
        finally
        {
            AppSettings.DataDir = old;
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}

public class CardLayoutTests
{
    [Theory]
    [InlineData(6, 3, new[] { 3, 3 })]
    [InlineData(7, 3, new[] { 3, 2, 2 })]
    [InlineData(7, 2, new[] { 2, 2, 2, 1 })]
    [InlineData(7, 1, new[] { 1, 1, 1, 1, 1, 1, 1 })]
    [InlineData(8, 3, new[] { 3, 3, 2 })]
    [InlineData(2, 3, new[] { 2 })]
    [InlineData(0, 3, new int[0])]
    public void SplitsEvenlyWithLongerRowsFirst(int count, int columns, int[] rows) =>
        Assert.Equal(rows, CardLayout.RowSizes(count, columns));
}

public class TikTokTests
{
    [Theory]
    [InlineData("https://www.tiktok.com/@scout2015/video/6718335390845095173")]
    [InlineData("https://vm.tiktok.com/ZMabc123/")]
    [InlineData("https://vt.tiktok.com/ZSabc123/")]
    [InlineData("https://www.tiktok.com/t/ZTabc123/")]
    public void LinksAreRecognized(string url)
    {
        Assert.Equal(Platform.TikTok, UrlTools.DetectPlatform(url));
        Assert.True(UrlTools.IsSupported(url));
        Assert.Equal(url, UrlTools.ExtractUrl($"看这个 {url} 很好看"));
    }

    [Fact]
    public void OnlyItsOwnDomainCounts() => Assert.Equal(Platform.Other, UrlTools.DetectPlatform("https://nottiktok.com/a"));

    [Fact]
    public void ListedAndNeedsAProxy()
    {
        Assert.Contains(Platform.TikTok, PlatformExtensions.Supported);
        Assert.Equal("TikTok", Platform.TikTok.DisplayName());
        Assert.True(Connectivity.NeedsProxy(Platform.TikTok));
        Assert.False(Connectivity.NeedsProxy(Platform.Douyin));
    }
}

public class BilibiliNumberTests
{
    const string Page = "https://www.bilibili.com/video/BV1GJ411x7h7";

    [Theory]
    [InlineData("BV1GJ411x7h7")]
    [InlineData("  BV1GJ411x7h7\n")]
    [InlineData("bv1GJ411x7h7")]
    [InlineData("看这个：BV1GJ411x7h7，很好看")]
    [InlineData("【标题】BV1GJ411x7h7")]
    public void ABareNumberBecomesItsPage(string text) => Assert.Equal([Page], UrlTools.ExtractUrls(text));

    [Fact]
    public void KeepsThePartAndWorksWithOtherLinks()
    {
        Assert.Equal([Page + "?p=3"], UrlTools.ExtractUrls("BV1GJ411x7h7?p=3"));
        Assert.Equal([Page, "https://youtu.be/a"], UrlTools.ExtractUrls("BV1GJ411x7h7 https://youtu.be/a"));
        Assert.Equal(Platform.Bilibili, UrlTools.DetectPlatform(UrlTools.ExtractUrl("BV1GJ411x7h7")!));
    }

    [Fact]
    public void ANumberInsideALinkIsNotSeenTwice()
    {
        Assert.Equal([Page + "?spm=1"], UrlTools.ExtractUrls(Page + "?spm=1"));
        Assert.Equal([Page], UrlTools.ExtractUrls($"{Page} BV1GJ411x7h7")); // the same video twice
    }

    [Theory]
    [InlineData("BV1GJ411x7")]         // too short
    [InlineData("BV1GJ411x7h7extra")]  // part of a longer word
    [InlineData("xBV1GJ411x7h7")]
    [InlineData("BV2GJ411x7h7")]       // they all start BV1
    [InlineData("av1 编码 av170001")]   // a codec name, and av numbers aren't read
    public void OtherTextIsLeftAlone(string text) => Assert.Empty(UrlTools.ExtractUrls(text));
}

[Collection("DataDir")]
public class YtDlpInstallTests
{
    [Fact]
    public void EachArchitectureGetsItsOwnDownload()
    {
        Assert.Equal("yt-dlp_win.zip", ToolManager.YtDlpZipName("x64"));
        Assert.Equal("yt-dlp_win_arm64.zip", ToolManager.YtDlpZipName("arm64"));
    }

    [Fact]
    public void TheUnpackedBuildWinsOverAnOlderSingleFile()
    {
        var old = AppSettings.DataDir;
        var dir = Path.Combine(Path.GetTempPath(), "vidflow-test-" + Guid.NewGuid());
        AppSettings.DataDir = dir;
        try
        {
            Directory.CreateDirectory(Path.Combine(ToolManager.BinDir, "yt-dlp"));
            var single = Path.Combine(ToolManager.BinDir, "yt-dlp.exe");
            var unpacked = Path.Combine(ToolManager.BinDir, "yt-dlp", "yt-dlp.exe");

            File.WriteAllText(single, "");
            Assert.Equal(single, ToolManager.YtDlpPath);
            Assert.True(ToolManager.IsYtDlpSingleFile);
            Assert.True(ToolManager.IsYtDlpManaged);

            File.WriteAllText(unpacked, "");
            Assert.Equal(unpacked, ToolManager.YtDlpPath);
            Assert.False(ToolManager.IsYtDlpSingleFile);
            Assert.True(ToolManager.IsManaged(unpacked));
        }
        finally
        {
            AppSettings.DataDir = old;
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}

public class MarkdownLiteTests
{
    [Fact]
    public void ReadsTheBlocksReleaseNotesUse()
    {
        var blocks = MarkdownLite.Parse("""
            ## 新功能

            - **封面模式**：保存图片
              - 嵌套项
            1. 第一步

            一段话
            继续这段
            ### 小标题
            """);
        Assert.Equal([MdBlockKind.Heading, MdBlockKind.Bullet, MdBlockKind.Bullet, MdBlockKind.Numbered, MdBlockKind.Paragraph, MdBlockKind.Heading],
            blocks.Select(b => b.Kind));
        Assert.Equal(2, blocks[0].Level);
        Assert.Equal("新功能", blocks[0].Inlines.Single().Text);
        Assert.Equal(0, blocks[1].Level);
        Assert.Equal(1, blocks[2].Level);
        Assert.Equal(1, blocks[3].Number);
        Assert.Equal("一段话 继续这段", blocks[4].Inlines.Single().Text);
        Assert.Equal(3, blocks[5].Level);
    }

    [Fact]
    public void ReadsBoldCodeAndLinks()
    {
        var i = MarkdownLite.Inlines("**粗体**：用 `-N 8` 和 [主页](https://github.com/a/b) 结束");
        Assert.Equal(new MdInline("粗体", Bold: true), i[0]);
        Assert.Equal(new MdInline("-N 8", Code: true), i[2]);
        Assert.Equal(new MdInline("主页", Url: "https://github.com/a/b"), i[4]);
        Assert.Equal("结束", i[^1].Text.Trim());
        Assert.Equal(new MdInline("链接", Bold: true, Url: "https://a.b/"), MarkdownLite.Inlines("**[链接](https://a.b/)**").Single());
    }

    [Theory]
    [InlineData("**没闭合")]
    [InlineData("[不安全](javascript:alert)")]
    [InlineData("2 * 3 * 4")]
    public void AnythingElseStaysAsPlainText(string text) => Assert.Equal(text, MarkdownLite.Inlines(text).Single().Text);

    [Fact]
    public void NothingToRead() => Assert.Empty(MarkdownLite.Parse(null));
}

public class SizeEstimatorTests
{
    // The real list for one YouTube video (sizes in MB): HLS streams state only a peak bitrate.
    static readonly List<MediaFormat> Rick =
    [
        new("270", 1080, 25, "avc1.640028", "none", "SDR", 4688, null, null, 0),
        new("137", 1080, 25, "avc1.640028", "none", "SDR", 3038, 80_900_000, null, 0),
        new("614", 1080, 25, "vp09.00.40.08", "none", "SDR", 1763, null, null, 0),
        new("248", 1080, 25, "vp9", "none", "SDR", 1158, 30_800_000, null, 0),
        new("399", 1080, 25, "av01.0.08M.08", "none", "SDR", 1142, 30_400_000, null, 0),
        new("18", 360, 25, "avc1.42001E", "mp4a.40.2", "SDR", 444, 11_800_000, "en", 0),
        new("140", 0, 0, "none", "mp4a.40.2", null, 129, 3_400_000, "en", 0),
        new("251", 0, 0, "none", "opus", null, 128, 3_300_000, "en", 0),
    ];

    static long? Size(DownloadTemplate o, int height = 1080, bool h264 = false) => SizeEstimator.Estimate(Rick, 213, height, o, h264);

    [Fact]
    public void TheHighestBitrateStreamIsPickedButItsSizeComesFromTheSameEncode()
    {
        Assert.Equal("270", SizeEstimator.PickVideo(Rick, 1080, new(), false)!.Id);
        Assert.Equal(80_900_000 + 3_400_000, Size(new()));
    }

    [Fact]
    public void OptionsChangeTheSize()
    {
        Assert.Equal(30_800_000 + 3_400_000, Size(new() { Codec = "vp9" }));   // 614 → the size of 248
        Assert.Equal(30_400_000 + 3_400_000, Size(new() { Codec = "av1" }));
        Assert.Equal(30_800_000 + 3_300_000, Size(new() { Container = "webm" })); // VP9 + Opus
        Assert.Equal(80_900_000 + 3_400_000, Size(new() { Codec = "h265" }));  // not offered: relaxed, as the download does
    }

    [Fact]
    public void ACodecMissingAtThisHeightMeansALowerResolutionNotAnotherCodec()
    {
        List<MediaFormat> formats = [.. Rick, new("625", 2160, 25, "vp09.00.51.08", "none", "SDR", 13000, 358_000_000, null, 0)];
        Assert.Equal("270", SizeEstimator.PickVideo(formats, 2160, new() { Codec = "h264" }, false)!.Id);
        Assert.Equal("625", SizeEstimator.PickVideo(formats, 2160, new(), false)!.Id);
    }

    [Fact]
    public void SoundBuiltInIsNotCountedTwice() => Assert.Equal(11_800_000, Size(new(), 360));

    [Fact]
    public void BitrateIsTheLastResort()
    {
        List<MediaFormat> formats = [new("x", 720, 30, "avc1", "none", null, 800, null, null, 0)];
        Assert.Equal(800 * 1000 / 8 * 100, SizeEstimator.Estimate(formats, 100, 720, new(), false));
        Assert.Null(SizeEstimator.Estimate(formats, null, 720, new(), false));
    }

    [Fact]
    public void AudioFollowsTheTrackAndBitrateChosen()
    {
        List<MediaFormat> formats =
        [
            new("a", 0, 0, "none", "mp4a.40.2", null, 128, 3_000_000, "en", 10),
            new("b", 0, 0, "none", "mp4a.40.2", null, 192, 9_000_000, "ja", -1),
            new("c", 0, 0, "none", "mp4a.40.5", null, 48, 1_000_000, "en", 10),
        ];
        Assert.Equal("a", SizeEstimator.PickAudio(formats, new())!.Id);         // the original track, not the largest
        Assert.Equal("b", SizeEstimator.PickAudio(formats, new() { AudioLanguage = "ja" })!.Id);
        Assert.Equal("c", SizeEstimator.PickAudio(formats, new() { AudioQuality = 96 })!.Id);
    }

    [Fact]
    public void TheTopAudioBitrateIsTheTrackTheDownloadWouldTake()
    {
        Assert.Equal(129, SizeEstimator.TopAudioKbps(Rick, new()));                                     // AAC for MP4
        Assert.Equal(128, SizeEstimator.TopAudioKbps(Rick, new() { Container = "webm" }));              // Opus
        Assert.Equal(128, SizeEstimator.TopAudioKbps(Rick, new() { Mode = "audio", AudioFormat = "opus" }));
        Assert.Equal(129, SizeEstimator.TopAudioKbps(Rick, new() { Mode = "audio", AudioFormat = "mp3" }));
        Assert.Equal(129, SizeEstimator.TopAudioKbps(Rick, new() { AudioQuality = 96 }));               // a limit doesn't change the top
        Assert.Null(SizeEstimator.TopAudioKbps([], new()));
    }

    [Fact]
    public void ReportedSizesDontMistakeTheDownloadsOwnForAStream()
    {
        // A merged download with an HLS video: the video's size is unknown, and is not the audio's.
        var merged = new YtDlpOutputParser();
        merged.Feed("VFS|270+140|NA,3400000,3400000|NA|T");
        var part = Assert.IsType<ProgressEvent>(merged.Feed("VFP|downloading|1000|NA|80000000|0|0|5|100"));
        Assert.Equal(80000000, part.Progress.Total);

        var single = new YtDlpOutputParser();
        single.Feed("VFS|18|NA,NA,11800000|NA|T");
        var one = Assert.IsType<ProgressEvent>(single.Feed("VFP|downloading|1000|NA|NA|0|0|NA|NA"));
        Assert.Equal(11800000, one.Progress.Total);
    }
}

public class MultiConnectionTests
{
    static readonly DownloadRequest Req = new("https://www.youtube.com/watch?v=abc", "video", 1080, false, "o");

    [Fact]
    public void Aria2DownloadsWholeFilesAndYtDlpKeepsFragments()
    {
        var env = new YtDlpArgs.Environment(@"C:\ff", null, false, Aria2Path: @"C:\bin\aria2c.exe", SystemProxy: "http://127.0.0.1:7897");
        var args = YtDlpArgs.Download(Req, new AppSettings(), env);
        Assert.Equal("8", args[args.IndexOf("-N") + 1]);
        Assert.Contains(@"C:\bin\aria2c.exe", args);
        Assert.Contains("m3u8:native", args);
        Assert.StartsWith("aria2c:-x16", args[args.IndexOf("--downloader-args") + 1]);
        // aria2c ignores Windows' proxy setting, so it is passed on explicitly.
        Assert.Equal("http://127.0.0.1:7897", args[args.IndexOf("--proxy") + 1]);
    }

    [Fact]
    public void OwnProxyWinsAndNoAria2MeansNoDownloader()
    {
        var env = new YtDlpArgs.Environment(@"C:\ff", null, false, Aria2Path: @"C:\bin\aria2c.exe", SystemProxy: "http://127.0.0.1:7897");
        var args = YtDlpArgs.Download(Req, new AppSettings { Proxy = "socks5://10.0.0.1:1080" }, env);
        Assert.Equal(["socks5://10.0.0.1:1080"], args.Select((a, i) => (a, i)).Where(x => x.a == "--proxy").Select(x => args[x.i + 1]));

        var plain = YtDlpArgs.Download(Req, new AppSettings(), new YtDlpArgs.Environment(@"C:\ff", null, false, SystemProxy: "http://127.0.0.1:7897"));
        Assert.DoesNotContain("--downloader", plain);
        Assert.DoesNotContain("--proxy", plain);
        Assert.Contains("-N", plain);
    }

    [Fact]
    public void Aria2ReadoutIsProgress()
    {
        var parser = new YtDlpOutputParser();
        parser.Feed("VFS|137+140|100000000,10000000|NA|Title");
        var e = Assert.IsType<ProgressEvent>(parser.Feed("[#86c7bd 50MiB/100MiB(50%) CN:16 DL:20MiB ETA:2s]"));
        Assert.Equal(50L << 20, e.Progress.Downloaded);
        Assert.Equal(100L << 20, e.Progress.Total);
        Assert.Equal(20 << 20, e.Progress.Speed);
        Assert.Equal(2, e.Progress.Eta);
        Assert.Equal(1, e.Progress.Part);
        Assert.Null(parser.Feed(@"FILE: C:\x.f137.mp4"));
    }

    [Fact]
    public void FinishedLineGluedAfterReadoutCounts()
    {
        var parser = new YtDlpOutputParser();
        parser.Feed("VFS|137+140|100|NA|Title");
        var e = Assert.IsType<ProgressEvent>(parser.Feed("[#86c7bd 82MiB/83MiB(99%) CN:1 DL:33MiB]VFP|finished|100|100|NA|NA|NA|NA|NA"));
        Assert.True(e.Progress.StreamFinished);
    }

    [Theory]
    [InlineData("0B", 0)]
    [InlineData("512KiB", 512 * 1024)]
    [InlineData("1.5GiB", 1610612736)]
    public void Aria2Sizes(string text, long bytes) => Assert.Equal(bytes, YtDlpOutputParser.Bytes(text));

    [Theory]
    [InlineData("45s", 45)]
    [InlineData("3m12s", 192)]
    [InlineData("1h2m", 3720)]
    public void Aria2Eta(string text, double seconds) => Assert.Equal(seconds, YtDlpOutputParser.Seconds(text));

    [Fact]
    public void YouTubeAudioSkipsAria2()
    {
        var env = new YtDlpArgs.Environment(@"C:f", null, false, Aria2Path: @"C:inria2c.exe");
        var args = YtDlpArgs.Download(Req, new AppSettings(), env);
        Assert.Equal("youtube:formats=duplicate", args[args.IndexOf("--extractor-args") + 1]);
        Assert.Contains("dash:native", args);
        var chain = args[args.IndexOf("-f") + 1].Split('/');
        // Each audio choice as a dash stream (yt-dlp downloads it), then as it is; the video side is untouched.
        Assert.Equal(chain[1] + "[protocol=http_dash_segments]", chain[0]);
        Assert.DoesNotContain("protocol", chain[0].Split('+')[0]);
        Assert.Equal("b", chain[^1]);

        var audio = YtDlpArgs.Download(new DownloadRequest(Req.Url, "audio", 0, false, "o"), new AppSettings(), env);
        Assert.StartsWith("ba[protocol=http_dash_segments]", audio[audio.IndexOf("-f") + 1].Split('/').First(f => !f.Contains("acodec")));
    }

    [Fact]
    public void OtherSitesAndNoAria2KeepOneFormatList()
    {
        var env = new YtDlpArgs.Environment(@"C:f", null, false, Aria2Path: @"C:inria2c.exe");
        var x = YtDlpArgs.Download(new DownloadRequest("https://x.com/a/status/1", "video", 0, false, "o"), new AppSettings(), env);
        Assert.DoesNotContain("--extractor-args", x);
        Assert.DoesNotContain("protocol", x[x.IndexOf("-f") + 1]);
        var plain = YtDlpArgs.Download(Req, new AppSettings(), new YtDlpArgs.Environment(@"C:f", null, false));
        Assert.DoesNotContain("--extractor-args", plain);
    }

    [Fact]
    public void Aria2VersionLine() => Assert.Equal("1.37.0", ToolManager.Aria2Version("aria2 version 1.37.0"));
}

public class CoverModeTests
{
    [Fact]
    public void CoverDownloadsOnlyTheThumbnail()
    {
        var req = new DownloadTemplate { Mode = "cover", MaxHeight = 1080, Subtitles = true }.ToRequest("https://www.youtube.com/watch?v=abc", "o");
        Assert.True(req.IsCover);
        Assert.False(req.WriteSubtitles);
        Assert.Equal(0, req.MaxHeight);
        Assert.False(req.NeedsMkv);

        var args = YtDlpArgs.Download(req, new AppSettings(), new YtDlpArgs.Environment(@"C:\ff", null, false, Aria2Path: @"C:\aria2c.exe"));
        Assert.Contains("--skip-download", args);
        Assert.Contains("--write-thumbnail", args);
        Assert.Equal("jpg", args[args.IndexOf("--convert-thumbnails") + 1]);
        Assert.DoesNotContain("-f", args);
        Assert.DoesNotContain("--downloader", args);
        // Nothing is downloaded, so the image's path is printed once the video is done.
        Assert.Contains("after_video:VFF|%(thumbnails.-1.filepath)s", args);

        // Without ffmpeg the image is kept as the site serves it.
        var plain = YtDlpArgs.Download(req, new AppSettings(), new YtDlpArgs.Environment(null, null, false));
        Assert.DoesNotContain("--convert-thumbnails", plain);
    }

    [Fact]
    public void CoverHasNoCompatibilityAdvice() =>
        Assert.Null(FormatCompatibility.Check(new DownloadTemplate { Mode = "cover", Container = "webm", AudioFormat = MediaFeatures.HiRes }));
}

public class SubtitleModeTests
{
    static readonly YtDlpArgs.Environment Env = new(@"C:\ff", null, false, Aria2Path: @"C:\aria2c.exe");
    static string Arg(List<string> args, string name) => args[args.IndexOf(name) + 1];

    [Fact]
    public void DownloadsOnlyTheSubtitles()
    {
        var req = new DownloadTemplate { Mode = "subtitles", SubtitleFormat = "ass", MaxHeight = 1080, Subtitles = true }
            .ToRequest("https://www.youtube.com/watch?v=abc", "o");
        Assert.True(req.IsSubtitles);
        Assert.False(req.WriteSubtitles);
        Assert.Equal(0, req.MaxHeight);
        Assert.False(req.NeedsMkv);
        Assert.Equal(DownloadKind.Subtitles, DownloadFilter.KindOf(req));

        var args = YtDlpArgs.Download(req, new AppSettings { SubtitleLanguages = "zh-Hans,en" }, Env);
        Assert.Contains("--skip-download", args);
        Assert.Equal("zh-Hans,en", Arg(args, "--sub-langs"));
        // The languages in Settings are the uploader's own subtitles: automatic ones there would be machine translations.
        Assert.DoesNotContain("--write-auto-subs", args);
        Assert.Equal("ass", Arg(args, "--convert-subs"));
        Assert.DoesNotContain("-f", args);
        Assert.DoesNotContain("--downloader", args);
        Assert.Contains("after_video:" + SubtitleFiles.ResultTemplate, args);
    }

    [Theory]
    [InlineData("txt", "srt")]
    [InlineData("md", "srt")]
    [InlineData("vtt", "vtt")]
    [InlineData("lrc", "lrc")]
    [InlineData("srt", "srt")]
    public void TextFormatsStartFromSrt(string format, string converted)
    {
        var req = new DownloadTemplate { Mode = "subtitles", SubtitleFormat = format }.ToRequest("https://www.youtube.com/watch?v=abc", "o");
        Assert.Equal(converted, Arg(YtDlpArgs.Download(req, new AppSettings(), Env), "--convert-subs"));
        // Without ffmpeg nothing converts: ask for the format, else what is there.
        var plain = YtDlpArgs.Download(req, new AppSettings(), new YtDlpArgs.Environment(null, null, false));
        Assert.DoesNotContain("--convert-subs", plain);
        Assert.StartsWith(converted, Arg(plain, "--sub-format"));
    }

    [Fact]
    public void AnAutomaticTrackIsAskedForAsOne()
    {
        var req = new DownloadTemplate { Mode = "subtitles", SubtitleLanguage = "auto:en-orig" }.ToRequest("https://www.youtube.com/watch?v=abc", "o");
        var args = YtDlpArgs.Download(req, new AppSettings(), Env);
        Assert.Equal("en-orig", Arg(args, "--sub-langs"));
        Assert.Contains("--write-auto-subs", args);
        Assert.Equal(("en", false), SubtitleFiles.Languages("en", new AppSettings()));
    }

    [Fact]
    public void AnUnknownFormatFallsBackToSrt() =>
        Assert.Equal("srt", new DownloadTemplate { Mode = "subtitles", SubtitleFormat = "docx" }.ToRequest("u", "o").SubtitleFormat);

    [Fact]
    public void LabelsSayTheFormat()
    {
        var req = new DownloadTemplate { Mode = "subtitles", SubtitleFormat = "md" }.ToRequest("https://www.youtube.com/watch?v=abc", "o");
        Assert.Contains(VidFlow.Localization.L.Format("Label_Subtitles", "Markdown"), DownloadLabels.Label(req, null));
        Assert.Contains("Markdown", DownloadLabels.Summary(new DownloadTemplate { Mode = "subtitles", SubtitleFormat = "md" }));
        Assert.Null(FormatCompatibility.Check(new DownloadTemplate { Mode = "subtitles", Container = "webm", AudioFormat = MediaFeatures.HiRes }));
    }

    [Fact]
    public void ListsTheVideosTracks()
    {
        var v = Assert.IsType<VideoInfo>(InfoParser.Parse("""
            {"id":"a","title":"T","webpage_url":"https://www.youtube.com/watch?v=a",
             "subtitles":{"en":[{"ext":"vtt"}],"live_chat":[{"ext":"json"}],"de":[]},
             "automatic_captions":{"en-orig":[{"ext":"vtt"}],"fr-en":[{"ext":"vtt"}]}}
            """, "https://www.youtube.com/watch?v=a"));
        Assert.Equal(["en"], v.SubtitleLanguages);
        Assert.Equal(["en-orig"], v.AutoSubtitleLanguages);
        Assert.True(v.HasSubtitles);
    }

    const string Rolling = "WEBVTT\nKind: captions\nLanguage: en\n\n"
        + "00:00:01.000 --> 00:00:03.000 align:start position:0%\nhello <00:00:01.500><c>world</c>\n\n"
        + "00:00:03.000 --> 00:00:03.010\nhello world\n\n"
        + "00:00:03.010 --> 00:00:05.000\nhello world\nthis is &amp; that.\n\n"
        + "00:00:09.000 --> 00:00:10.000\nNew part\n";

    [Fact]
    public void ReadsRollingCaptionsOnce()
    {
        var cues = SubtitleFiles.Parse(Rolling);
        Assert.Equal(["hello world", "this is & that.", "New part"], cues.Select(c => c.Text));
        Assert.Equal(TimeSpan.FromSeconds(1), cues[0].Start);
        Assert.Equal(TimeSpan.FromSeconds(9), cues[2].Start);
    }

    [Fact]
    public void ReadsSrt()
    {
        var cues = SubtitleFiles.Parse("1\r\n00:01:02,500 --> 00:01:04,000\r\n<i>第一句</i>\r\n第二句\r\n\r\n2\r\n01:00:00,000 --> 01:00:01,000\r\n{\\an8}最后\r\n");
        Assert.Equal(["第一句\n第二句", "最后"], cues.Select(c => c.Text));
        Assert.Equal(new TimeSpan(0, 0, 1, 2, 500), cues[0].Start);
        Assert.Equal("01:00:00", SubtitleFiles.Stamp(cues[1].Start));
        Assert.Equal("01:02", SubtitleFiles.Stamp(cues[0].Start));
    }

    [Fact]
    public void TextIsParagraphsBrokenAtPauses()
    {
        var cues = SubtitleFiles.Parse(Rolling);
        Assert.Equal("hello world this is & that.\n\nNew part\n", SubtitleFiles.ToText(cues));
        // Chinese lines run on without a space; where there is no punctuation, a comma and a full stop are added.
        Assert.Equal("第一句，第二句。\n", SubtitleFiles.ToText([new(TimeSpan.Zero, TimeSpan.FromSeconds(1), "第一句\n第二句")]));
        Assert.Equal("你好！再见。\n", SubtitleFiles.ToText([new(TimeSpan.Zero, TimeSpan.FromSeconds(1), "你好！\n再见。")]));
        Assert.Equal("用 AI 生成。\n", SubtitleFiles.ToText([new(TimeSpan.Zero, TimeSpan.FromSeconds(1), "用\nAI\n生成")]));
    }

    [Fact]
    public void MarkdownHasATitleSourceAndTimes()
    {
        var md = SubtitleFiles.ToMarkdown(SubtitleFiles.Parse(Rolling), "My video", "https://youtu.be/a", "en-orig");
        Assert.StartsWith("# My video\n\n", md);
        Assert.Contains("<https://youtu.be/a>", md);
        Assert.Contains("**00:01** hello world this is & that.", md);
        Assert.Contains("**00:09** New part", md);
        // A paragraph that would read as a heading or list is escaped.
        var escaped = SubtitleFiles.ToMarkdown([new(TimeSpan.Zero, TimeSpan.FromSeconds(1), "# 1 rule")], "t", null, "en");
        Assert.Contains("**00:00** \\# 1 rule", escaped);
    }

    [Fact]
    public void ReportsOnlyFilesThatExist()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var srt = Path.Combine(dir, "v.en.srt");
            File.WriteAllText(srt, "1\n00:00:00,000 --> 00:00:01,000\nhi\n");
            // Printed with the path before converting (.vtt): found under the converted one.
            var json = "{\"title\":\"T\",\"webpage_url\":\"https://x\",\"requested_subtitles\":{\"en\":{\"ext\":\"vtt\",\"filepath\":"
                       + System.Text.Json.JsonSerializer.Serialize(Path.ChangeExtension(srt, "vtt")) + "},\"de\":{\"filepath\":\"C:\\\\none.srt\"}}}";
            var (files, title, url) = SubtitleFiles.Saved(json, "srt");
            Assert.Equal([new SavedSubtitle("en", srt)], files);
            Assert.Equal(("T", "https://x"), (title, url));
            Assert.Empty(SubtitleFiles.Saved("NA", "srt").Files);

            var md = SubtitleFiles.WriteText(files[0], "md", title, url);
            Assert.Equal(Path.Combine(dir, "v.en.md"), md);
            Assert.False(File.Exists(srt));
            Assert.Contains("**00:00** hi", File.ReadAllText(md));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

public class SpeechRecognitionTests
{
    [Fact]
    public void ChineseIsSteeredToSimplified()
    {
        var zh = SpeechRecognizer.Arguments("m.bin", "vad.bin", "a.wav", "zh", @"C:\o\v", 8);
        Assert.Equal("zh", zh[zh.IndexOf("-l") + 1]);
        Assert.Equal("8", zh[zh.IndexOf("-t") + 1]);
        Assert.Contains("--vad", zh);
        Assert.Equal("vad.bin", zh[zh.IndexOf("-vm") + 1]);
        Assert.Contains("-osrt", zh);
        Assert.Equal(@"C:\o\v", zh[zh.IndexOf("-of") + 1]);
        Assert.Contains("--prompt", zh);
        Assert.DoesNotContain("--prompt", SpeechRecognizer.Arguments("m", "v", "a", "auto", "o", 4));
    }

    [Theory]
    [InlineData("[00:01:30.000 --> 00:01:30.000]  你好", 180, 50.0)]
    [InlineData("[00:00:00.230 --> 00:00:02.750]  朋友们", 0, null)]
    [InlineData("whisper_print_progress_callback: progress =  74%", 180, null)]
    [InlineData("[01:00:00.000 --> 01:00:05.000]  over the end", 60, 100.0)]
    public void ProgressComesFromTheSegments(string line, double seconds, double? expected) =>
        Assert.Equal(expected, SpeechRecognizer.ProgressOf(line, seconds));

    [Fact]
    public void ReadsTheDetectedLanguage()
    {
        Assert.Equal("zh", SpeechRecognizer.DetectedLanguage("whisper_full_with_state: auto-detected language: zh (p = 0.998314)"));
        Assert.Null(SpeechRecognizer.DetectedLanguage("read_audio_data: trying to decode with miniaudio"));
    }

    [Fact]
    public void TheMostAccurateModelIsTheDefault()
    {
        Assert.Equal("accurate", new AppSettings().SpeechModel);
        Assert.Equal("accurate", SpeechRecognizer.Model("nonsense").Id);
        Assert.Equal("ggml-small-q5_1.bin", SpeechRecognizer.Model("fast").File);
        Assert.Equal("whisper-bin-win-cpu-arm64.zip", SpeechRecognizer.EngineZip("arm64"));
    }

    [Fact]
    public void RecognizedSubtitlesSaySo()
    {
        var req = new DownloadTemplate { Mode = "subtitles", SubtitleFormat = "md", SubtitleLanguage = "asr:zh" }.ToRequest("https://www.bilibili.com/video/BV1x", "o");
        Assert.True(SubtitleFiles.IsSpeech(req.SubtitleLanguage));
        Assert.Contains(VidFlow.Localization.L.Get("Label_Speech"), DownloadLabels.Label(req, null));
        Assert.False(SubtitleFiles.IsSpeech("auto:en-orig"));
    }
}

public class OwnFolderTests
{
    static string Output(List<string> args) => args[args.IndexOf("-o") + 1];

    [Fact]
    public void AVideoWithSubtitlesGetsAFolderOfItsOwn()
    {
        var env = new YtDlpArgs.Environment(@"C:f", null, false);
        var withSubs = new DownloadTemplate { Subtitles = true, FolderTemplate = "{platform}" }.ToRequest("https://www.youtube.com/watch?v=abc", "o");
        Assert.Equal("YouTube/%(title).150B [%(id)s]/%(title).150B [%(id)s].%(ext)s", Output(YtDlpArgs.Download(withSubs, new AppSettings(), env)));

        var without = new DownloadTemplate { Subtitles = false }.ToRequest("https://www.youtube.com/watch?v=abc", "o");
        Assert.Equal("%(title).150B [%(id)s].%(ext)s", Output(YtDlpArgs.Download(without, new AppSettings(), env)));

        // Subtitles alone are one file each: no folder.
        var subsOnly = new DownloadTemplate { Mode = "subtitles", Subtitles = true }.ToRequest("https://www.youtube.com/watch?v=abc", "o");
        Assert.DoesNotContain("/", Output(YtDlpArgs.Download(subsOnly, new AppSettings(), env)));
    }

    [Fact]
    public void AVideoWithoutSubtitlesLeavesItsFolder()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string Make(string name, params string[] extra)
            {
                var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
                var file = Path.Combine(folder, name + ".mp4");
                File.WriteAllText(file, "v");
                foreach (var e in extra) File.WriteAllText(Path.Combine(folder, e), "1\n00:00:00,000 --> 00:00:01,000\nhello\n");
                return file;
            }

            // Alone: it moves up and the folder goes.
            var lone = Make("A [1]");
            Assert.Equal(Path.Combine(root, "A [1].mp4"), YtDlpService.LeaveLoneFolder(lone));
            Assert.False(Directory.Exists(Path.Combine(root, "A [1]")));

            // With its subtitles: it stays.
            var withSubs = Make("B [2]", "B [2].zh.srt");
            Assert.True(YtDlpService.HasSubtitlesBeside(withSubs));
            Assert.Equal(withSubs, YtDlpService.LeaveLoneFolder(withSubs));

            // Danmaku alone is no subtitles: speech recognition would make them.
            Assert.False(YtDlpService.HasSubtitlesBeside(Make("E [5]", "E [5].danmaku.xml")));

            // A file of that name already above: nothing is overwritten.
            File.WriteAllText(Path.Combine(root, "C [3].mp4"), "old");
            var taken = Make("C [3]");
            Assert.Equal(taken, YtDlpService.LeaveLoneFolder(taken));
            Assert.Equal("old", File.ReadAllText(Path.Combine(root, "C [3].mp4")));

            // A folder named otherwise is the user's, not ours.
            var other = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "Mine")).FullName, "D [4].mp4");
            File.WriteAllText(other, "v");
            Assert.Equal(other, YtDlpService.LeaveLoneFolder(other));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ThePreviewShowsTheFolder() =>
        Assert.Equal(@"Big Buck Bunny [aqz-KE-bpKQ]\Big Buck Bunny [aqz-KE-bpKQ].mp4",
            NamingTemplate.Preview(NamingTemplate.DefaultFileName, "", "mp4", ownFolder: true));
}

public class ConvertTests
{
    static MediaProbe Probe(string[] video, string[] audio, double seconds = 60) => new(video, audio, seconds);
    static string Codec(List<string> args, string flag) => args[args.IndexOf(flag) + 1];

    [Theory]
    [InlineData("a.MP4", MediaKind.Video)]
    [InlineData("a.flac", MediaKind.Audio)]
    [InlineData("a.jpeg", MediaKind.Image)]
    [InlineData("a.ass", MediaKind.Subtitle)]
    public void KnowsWhatAFileIs(string path, MediaKind kind) => Assert.Equal(kind, MediaConverter.KindOf(path));

    [Fact]
    public void OffersOtherFormatsOfItsKind()
    {
        Assert.Null(MediaConverter.KindOf("a.exe"));
        var video = MediaConverter.TargetsFor("a.mp4");
        Assert.DoesNotContain("mp4", video);
        Assert.Contains("mkv", video);
        Assert.Contains("mp3", video); // a video's sound alone
        Assert.DoesNotContain("jpg", MediaConverter.TargetsFor("a.jpeg"));
        Assert.Contains("md", MediaConverter.TargetsFor("a.srt"));
        Assert.Equal("mkv", MediaConverter.DefaultTarget("a.mp4"));
        Assert.Equal("mp4", MediaConverter.DefaultTarget("a.mkv"));
        Assert.Equal("m4a", MediaConverter.DefaultTarget("a.mp3"));
    }

    [Fact]
    public void CopiesWhatTheTargetHolds()
    {
        var h264Aac = Probe(["h264"], ["aac"]);
        var rewrap = MediaConverter.Arguments("in.mp4", "out.mkv", "mkv", h264Aac);
        Assert.Equal("copy", Codec(rewrap, "-c:v"));
        Assert.Equal("copy", Codec(rewrap, "-c:a"));
        Assert.True(MediaConverter.IsRewrap("mkv", h264Aac));

        // H.264 with Opus into MP4: the picture is copied, only the sound is encoded.
        var opus = MediaConverter.Arguments("in.mkv", "out.mp4", "mp4", Probe(["h264"], ["opus"]));
        Assert.Equal("copy", Codec(opus, "-c:v"));
        Assert.Equal("aac", Codec(opus, "-c:a"));
        Assert.Contains("0:V?", opus); // not cover pictures

        // WebM takes only VP8/VP9/AV1 and Opus/Vorbis.
        var webm = MediaConverter.Arguments("in.mp4", "out.webm", "webm", h264Aac);
        Assert.Equal("libvpx-vp9", Codec(webm, "-c:v"));
        Assert.Equal("libopus", Codec(webm, "-c:a"));
        Assert.False(MediaConverter.IsRewrap("webm", h264Aac));
    }

    [Fact]
    public void AudioAloneTakesTheFirstTrack()
    {
        var mp3 = MediaConverter.Arguments("in.mp4", "out.mp3", "mp3", Probe(["h264"], ["aac", "aac"]));
        Assert.Contains("-vn", mp3);
        Assert.Equal("0:a:0", Codec(mp3, "-map"));
        Assert.Equal("libmp3lame", Codec(mp3, "-c:a"));
        Assert.Equal("copy", Codec(MediaConverter.Arguments("in.mp4", "out.m4a", "m4a", Probe(["h264"], ["aac"])), "-c:a"));
    }

    [Fact]
    public void ReadsProgressAndProbe()
    {
        Assert.Equal(50, MediaConverter.ProgressOf("out_time_us=30000000", 60));
        Assert.Null(MediaConverter.ProgressOf("frame=120", 60));
        Assert.Null(MediaConverter.ProgressOf("out_time_us=N/A", 60));

        var probe = MediaConverter.ParseProbe("""
            {"streams":[{"codec_name":"h264","codec_type":"video","disposition":{"attached_pic":0}},
                        {"codec_name":"mjpeg","codec_type":"video","disposition":{"attached_pic":1}},
                        {"codec_name":"opus","codec_type":"audio","disposition":{"attached_pic":0}}],
             "format":{"duration":"12.5"}}
            """);
        Assert.Equal(["h264"], probe.VideoCodecs);
        Assert.Equal(["opus"], probe.AudioCodecs);
        Assert.Equal(12.5, probe.Duration);
    }

    [Fact]
    public void NeverOverwrites()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var source = Path.Combine(dir, "clip.mp4");
            File.WriteAllText(source, "");
            Assert.Equal(Path.Combine(dir, "clip.mkv"), MediaConverter.OutputPath(source, "mkv"));
            File.WriteAllText(Path.Combine(dir, "clip.mkv"), "");
            Assert.Equal(Path.Combine(dir, "clip (2).mkv"), MediaConverter.OutputPath(source, "mkv"));
            Assert.Equal(Path.Combine(dir, "out", "clip.mkv"), MediaConverter.OutputPath(source, "mkv", Path.Combine(dir, "out")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void MkvLeavesOutWhatItCannotHold()
    {
        // MP4 text subtitles become SRT, closed captions are left out, SRT is copied; data tracks (timecode) go.
        var args = MediaConverter.Arguments("in.mp4", "out.mkv", "mkv",
            new(["h264"], ["aac"], 60, ["mov_text", "eia_608", "subrip"]));
        Assert.Contains("-0:d?", args);
        Assert.Equal("srt", Codec(args, "-c:s:0"));
        Assert.Contains("-0:s:1", args);
        Assert.Equal("copy", Codec(args, "-c:s:1"));
        Assert.DoesNotContain("-c:s:2", args);
    }

    [Fact]
    public void EncodersGetWhatTheyCanTake()
    {
        // x264 wants even sizes; libopus wants a layout it knows.
        var mp4 = MediaConverter.Arguments("in.wmv", "out.mp4", "mp4", Probe(["wmv3"], ["wmav2"]));
        Assert.StartsWith("scale=", Codec(mp4, "-vf"));
        var opus = MediaConverter.Arguments("in.mkv", "out.opus", "opus", Probe(["h264"], ["ac3"]));
        Assert.StartsWith("aformat=", Codec(opus, "-af"));
        // HEVC copied into MP4 is tagged for Apple's players.
        Assert.Equal("hvc1", Codec(MediaConverter.Arguments("in.mkv", "out.mp4", "mp4", Probe(["hevc"], ["aac"])), "-tag:v"));
    }

    [Fact]
    public void PicturesAreSingleAndJpgHasABackground()
    {
        var jpg = MediaConverter.ImageArguments("100% a.png", "out.jpg", "jpg");
        Assert.Equal("1", Codec(jpg, "-update"));
        Assert.Contains("-filter_complex", jpg);
        Assert.DoesNotContain("-filter_complex", MediaConverter.ImageArguments("a.png", "out.webp", "webp"));
    }

    [Fact]
    public void ReadsSubtitlesInOtherEncodings()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("zh-CN");
            Assert.Null(MediaConverter.DecodeLegacy(Encoding.UTF8.GetBytes("你好")));
            Assert.Equal("你好", MediaConverter.DecodeLegacy([0xC4, 0xE3, 0xBA, 0xC3]));
            Assert.Equal("你好", MediaConverter.DecodeLegacy(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("你好")).ToArray()));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void MarkdownWithoutSourceOrLanguageHasNoList()
    {
        var md = SubtitleFiles.ToMarkdown([new(TimeSpan.Zero, TimeSpan.FromSeconds(1), "hi")], "clip", null, "");
        Assert.Equal("# clip\n\n**00:00** hi\n", md);
    }
}

public class ChapterTests
{
    static readonly YtDlpArgs.Environment WithFfmpeg = new(@"C:\ff", null, false);

    static List<string> Args(string url, AppSettings s, YtDlpArgs.Environment? env = null) =>
        YtDlpArgs.Download(new DownloadTemplate().ToRequest(url, "o"), s, env ?? WithFfmpeg);

    [Fact]
    public void ProgressIsReportedFourTimesASecond()
    {
        var args = Args("https://www.youtube.com/watch?v=abc", new AppSettings());
        Assert.Equal("0.25", args[args.IndexOf("--progress-delta") + 1]);
    }

    [Theory]
    [InlineData("video", "mp4", null, true)]
    [InlineData("video", "mkv", null, true)]
    [InlineData("video", "webm", null, false)]
    [InlineData("audio", "mp4", "mp3", true)]
    [InlineData("audio", "mp4", "flac", true)]
    [InlineData("audio", "mp4", "wav", false)]
    public void CoverIsOnlyEmbeddedWhereSupported(string mode, string container, string? audio, bool embeds)
    {
        var req = new DownloadTemplate { Mode = mode, Container = container, AudioFormat = audio ?? "auto" }
            .ToRequest("https://www.youtube.com/watch?v=abc", "o");
        var args = YtDlpArgs.Download(req, new AppSettings(), WithFfmpeg);
        Assert.Contains("--embed-metadata", args);
        Assert.Equal(embeds, args.Contains("--embed-thumbnail"));
    }

    [Fact]
    public void ChaptersAreEmbeddedByDefault()
    {
        var args = Args("https://www.youtube.com/watch?v=abc", new AppSettings());
        Assert.Contains("--embed-chapters", args);
        Assert.DoesNotContain(args, a => a.StartsWith("--sponsorblock"));
    }

    [Fact]
    public void TurningChaptersOffOverridesEmbedMetadata()
    {
        // --embed-metadata embeds chapters too unless told not to.
        var args = Args("https://www.youtube.com/watch?v=abc", new AppSettings { EmbedChapters = false });
        Assert.Contains("--embed-metadata", args);
        Assert.Contains("--no-embed-chapters", args);
    }

    [Fact]
    public void SponsorBlockMarkAddsChapters()
    {
        var args = Args("https://youtu.be/abc", new AppSettings { EmbedChapters = false, SponsorBlock = SponsorBlockModes.Mark });
        Assert.Equal("all", args[args.IndexOf("--sponsorblock-mark") + 1]);
        Assert.Contains("--embed-chapters", args);
    }

    [Fact]
    public void SponsorBlockRemoveCutsTheChosenCategories()
    {
        var args = Args("https://www.youtube.com/watch?v=abc", new AppSettings { SponsorBlock = SponsorBlockModes.Remove });
        Assert.Equal(SponsorBlockModes.RemovedCategories, args[args.IndexOf("--sponsorblock-remove") + 1]);
    }

    [Fact]
    public void SponsorBlockOnlyAppliesToYouTubeWithFfmpeg()
    {
        var s = new AppSettings { SponsorBlock = SponsorBlockModes.Remove };
        Assert.DoesNotContain("--sponsorblock-remove", Args("https://www.bilibili.com/video/BV1GJ411x7h7", s));
        var plain = Args("https://www.youtube.com/watch?v=abc", s, WithFfmpeg with { FfmpegDir = null });
        Assert.DoesNotContain("--sponsorblock-remove", plain);
        Assert.DoesNotContain("--embed-chapters", plain);
    }

    [Fact]
    public void CoverModeHasNoChapters()
    {
        var req = new DownloadTemplate { Mode = "cover" }.ToRequest("https://www.youtube.com/watch?v=abc", "o");
        var args = YtDlpArgs.Download(req, new AppSettings { SponsorBlock = SponsorBlockModes.Mark }, WithFfmpeg);
        Assert.DoesNotContain("--embed-chapters", args);
        Assert.DoesNotContain("--sponsorblock-mark", args);
    }
}

public class FileDownloaderTests
{
    /// <summary>A local server for one file: answers range requests (or ignores them), and can cut the first few
    /// responses short to test retries.</summary>
    sealed class FileServer : IDisposable
    {
        readonly System.Net.HttpListener _listener = new();
        public readonly byte[] Data;
        public int Requests;
        public int RangeRequests;
        public int CutFirst;

        public FileServer(int size, bool ranges)
        {
            Data = new byte[size];
            new Random(42).NextBytes(Data);
            var port = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Max(e => e.Port) % 20000 + 30000;
            for (; ; port++)
            {
                try
                {
                    _listener.Prefixes.Clear();
                    _listener.Prefixes.Add($"http://localhost:{port}/");
                    _listener.Start();
                    Url = $"http://localhost:{port}/file";
                    break;
                }
                catch (System.Net.HttpListenerException) { }
            }
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    System.Net.HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); } catch { return; }
                    _ = Task.Run(() => Serve(ctx, ranges));
                }
            });
        }

        public string Url { get; private set; } = "";

        void Serve(System.Net.HttpListenerContext ctx, bool ranges)
        {
            Interlocked.Increment(ref Requests);
            var range = ctx.Request.Headers["Range"];
            long from = 0, to = Data.Length - 1;
            if (ranges && range is not null)
            {
                Interlocked.Increment(ref RangeRequests);
                var parts = range["bytes=".Length..].Split('-');
                from = long.Parse(parts[0]);
                if (parts[1].Length > 0) to = Math.Min(long.Parse(parts[1]), Data.Length - 1);
                ctx.Response.StatusCode = 206;
                ctx.Response.AddHeader("Content-Range", $"bytes {from}-{to}/{Data.Length}");
            }
            var length = (int)(to - from + 1);
            ctx.Response.ContentLength64 = length;
            try
            {
                // Cut short: send half, then drop the connection.
                if (from > 0 && Interlocked.Decrement(ref CutFirst) >= 0)
                {
                    ctx.Response.OutputStream.Write(Data, (int)from, length / 2);
                    ctx.Response.Abort();
                    return;
                }
                ctx.Response.OutputStream.Write(Data, (int)from, length);
                ctx.Response.Close();
            }
            catch { }
        }

        public void Dispose() => _listener.Close();
    }

    static string TempFile() => Path.Combine(Path.GetTempPath(), $"vf-dl-{Guid.NewGuid():N}");

    [Fact]
    public async Task SplitsALargeFileOverSeveralConnections()
    {
        using var server = new FileServer(21 << 20, ranges: true);
        var dest = TempFile();
        var reports = new List<double>();
        try
        {
            await FileDownloader.DownloadAsync(server.Url, dest, new SyncProgress(reports.Add), default, client: new HttpClient());
            Assert.Equal(server.Data, await File.ReadAllBytesAsync(dest));
            // 21 MB in 1 MB chunks, plus the first request that finds out the size.
            Assert.Equal(1 + 21, server.RangeRequests);
            Assert.Equal(100, reports[^1]);
        }
        finally { File.Delete(dest); }
    }

    [Fact]
    public async Task RetriesAChunkWhoseConnectionDrops()
    {
        using var server = new FileServer(12 << 20, ranges: true) { CutFirst = 2 };
        var dest = TempFile();
        try
        {
            await FileDownloader.DownloadAsync(server.Url, dest, null, default, client: new HttpClient());
            Assert.Equal(server.Data, await File.ReadAllBytesAsync(dest));
        }
        finally { File.Delete(dest); }
    }

    [Fact]
    public async Task KeepsRetryingWhileDataArrives()
    {
        // More drops than attempts allowed in a row, but each one brings in part of a chunk.
        using var server = new FileServer(5 << 20, ranges: true) { CutFirst = 10 };
        var dest = TempFile();
        try
        {
            await FileDownloader.DownloadAsync(server.Url, dest, null, default, connections: 2, client: new HttpClient());
            Assert.Equal(server.Data, await File.ReadAllBytesAsync(dest));
        }
        finally { File.Delete(dest); }
    }

    [Theory]
    [InlineData(false, 12 << 20)] // no range support
    [InlineData(true, 3 << 20)]   // too small to be worth splitting
    public async Task FallsBackToOneConnection(bool ranges, int size)
    {
        using var server = new FileServer(size, ranges);
        var dest = TempFile();
        try
        {
            await FileDownloader.DownloadAsync(server.Url, dest, null, default, client: new HttpClient());
            Assert.Equal(server.Data, await File.ReadAllBytesAsync(dest));
            Assert.Equal(1, server.Requests);
        }
        finally { File.Delete(dest); }
    }

    /// <summary>Progress&lt;T&gt; posts to the thread pool; this reports straight away so the test sees every value.</summary>
    sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) { lock (this) report(value); }
    }
}

public class DownloadFilterTests
{
    static DownloadRecord Record(string title, string url, DownloadState state) =>
        new() { Request = new(url, "video", 0, false, "o"), Title = title, State = state };

    static readonly DownloadRecord YtDone = Record("Big Buck Bunny", "https://www.youtube.com/watch?v=aqz-KE-bpKQ", DownloadState.Completed);
    static readonly DownloadRecord BiliPaused = Record("【官方 MV】Never Gonna Give You Up", "https://www.bilibili.com/video/BV1GJ411x7h7", DownloadState.Paused);
    static readonly DownloadRecord XCanceled = Record("A post", "https://x.com/user/status/1", DownloadState.Canceled);
    static readonly DownloadRecord[] All = [YtDone, BiliPaused, XCanceled];

    static DownloadRecord[] Shown(DownloadFilter f) => All.Where(f.Matches).ToArray();

    [Fact]
    public void GroupsByStatus()
    {
        Assert.Equal(All, Shown(new()));
        Assert.Equal([BiliPaused], Shown(new(DownloadStatusFilter.Active)));
        Assert.Equal([YtDone], Shown(new(DownloadStatusFilter.Completed)));
        Assert.Equal([XCanceled], Shown(new(DownloadStatusFilter.Failed)));
    }

    [Fact]
    public void FiltersByPlatformAndText()
    {
        Assert.Equal([BiliPaused], Shown(new(Platform: Platform.Bilibili)));
        Assert.Equal([YtDone], Shown(new(Query: "  bunny ")));
        Assert.Equal([BiliPaused], Shown(new(Query: "官方")));
        Assert.Equal([BiliPaused], Shown(new(Query: "BV1GJ411")));
        Assert.Empty(Shown(new(DownloadStatusFilter.Completed, Query: "never")));
        // The counts on the status choices follow the platform and text, not the status.
        Assert.True(new DownloadFilter(DownloadStatusFilter.Completed, Platform.Bilibili).MatchesExceptStatus(BiliPaused));
    }

    [Fact]
    public void FiltersByKind()
    {
        DownloadRecord With(string mode) => new() { Request = new("https://youtu.be/a", mode, 0, false, "o"), Title = mode };
        DownloadRecord video = With("video"), audio = With("audio"), oldMp3 = With("mp3"), cover = With("cover");
        DownloadRecord[] all = [video, audio, oldMp3, cover];
        DownloadRecord[] Of(DownloadKind? k) => all.Where(new DownloadFilter(Kind: k).Matches).ToArray();

        Assert.Equal(all, Of(null));
        Assert.Equal([video], Of(DownloadKind.Video));
        Assert.Equal([audio, oldMp3], Of(DownloadKind.Audio)); // older lists store the format as the mode
        Assert.Equal([cover], Of(DownloadKind.Cover));
    }

    [Fact]
    public void SyncKeepsRowsThatStay()
    {
        object a = new(), b = new(), c = new(), d = new();
        var shown = new System.Collections.ObjectModel.ObservableCollection<object> { a, b, c };
        var changes = 0;
        shown.CollectionChanged += (_, _) => changes++;
        DownloadFilter.Sync(shown, [d, a, c]);
        Assert.Equal([d, a, c], shown);
        Assert.Equal(2, changes); // b removed, d inserted; a and c untouched
        DownloadFilter.Sync(shown, [c, a]);
        Assert.Equal([c, a], shown);
    }
}

public class ConnectivityTests
{
    [Fact]
    public async Task AnyAnswerCountsAsReachable()
    {
        using var listener = new System.Net.HttpListener();
        var port = 0;
        for (port = 31000; ; port++)
        {
            try
            {
                listener.Prefixes.Clear();
                listener.Prefixes.Add($"http://localhost:{port}/");
                listener.Start();
                break;
            }
            catch (System.Net.HttpListenerException) { }
        }
        _ = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            ctx.Response.StatusCode = 204;
            ctx.Response.Close();
        });
        var result = await Connectivity.CheckAsync(new Uri($"http://localhost:{port}/generate_204"), new HttpClient(), TimeSpan.FromSeconds(5));
        Assert.True(result.Reachable);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task NoConnectionIsUnreachable()
    {
        // Nothing listens on port 9 (discard) locally: the connection is refused straight away.
        var result = await Connectivity.CheckAsync(new Uri("http://127.0.0.1:9/"), new HttpClient(), TimeSpan.FromSeconds(5));
        Assert.False(result.Reachable);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task NoAnswerInTimeIsUnreachable()
    {
        // Accepts the connection but never answers.
        var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        tcp.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
            var result = await Connectivity.CheckAsync(new Uri($"http://127.0.0.1:{port}/"), new HttpClient(), TimeSpan.FromMilliseconds(300));
            Assert.False(result.Reachable);
            Assert.Contains("no answer", result.Error);
        }
        finally { tcp.Stop(); }
    }
}

public class VideoSubtitleTests
{
    static readonly YtDlpArgs.Environment WithFfmpeg = new(@"C:\ff", null, false);

    static List<string> Args(string url, DownloadTemplate t, AppSettings? s = null) =>
        YtDlpArgs.Download(t.ToRequest(url, "o"), s ?? new AppSettings(), WithFfmpeg);

    [Fact]
    public void AVideoTakesTheTrackChosen()
    {
        const string url = "https://www.youtube.com/watch?v=abc";
        var settings = Args(url, new DownloadTemplate { Subtitles = true });
        Assert.Contains("--write-subs", settings);

        var auto = Args(url, new DownloadTemplate { Subtitles = true, SubtitleLanguage = "auto:en-orig" });
        Assert.Equal("en-orig", auto[auto.IndexOf("--sub-langs") + 1]);
        Assert.Contains("--write-auto-subs", auto);

        // Made from the sound afterwards: yt-dlp is not asked for any (no doubled subtitles).
        Assert.DoesNotContain("--write-subs", Args(url, new DownloadTemplate { Subtitles = true, SubtitleLanguage = "asr:zh" }));
        // Bilibili's danmaku still comes.
        var bili = Args("https://www.bilibili.com/video/BV1xx411c7mD", new DownloadTemplate { Subtitles = true, SubtitleLanguage = "asr:zh" },
            new AppSettings { SaveDanmaku = true });
        Assert.Equal("danmaku", bili[bili.IndexOf("--sub-langs") + 1]);
    }

    [Fact]
    public void OnlyAVideoEmbeds()
    {
        Assert.True(new DownloadTemplate { Subtitles = true, EmbedSubtitles = true }.ToRequest("u", "o").EmbedSubtitles);
        Assert.False(new DownloadTemplate { Mode = "audio", Subtitles = true, EmbedSubtitles = true }.ToRequest("u", "o").EmbedSubtitles);
        Assert.False(new DownloadTemplate { Mode = "subtitles", EmbedSubtitles = true }.ToRequest("u", "o").EmbedSubtitles);
        Assert.False(new DownloadTemplate { Subtitles = false, EmbedSubtitles = true }.ToRequest("u", "o").EmbedSubtitles);
    }

    [Fact]
    public void EmbeddingNamesEachTrack()
    {
        var mp4 = YtDlpService.EmbedArguments("A [1].mp4", ["A [1].ai-zh.srt", "A [1].en.srt"], "out.mp4");
        Assert.Equal("mov_text", mp4[mp4.IndexOf("-c:s") + 1]);
        Assert.Contains("language=chi", mp4);
        Assert.Contains("language=eng", mp4);
        Assert.Contains("title=ai-zh", mp4);
        Assert.Contains("2:0", mp4);
        var mkv = YtDlpService.EmbedArguments("A [1].mkv", ["A [1].und.srt"], "out.mkv");
        Assert.Equal("srt", mkv[mkv.IndexOf("-c:s") + 1]);
        Assert.DoesNotContain(mkv, a => a.StartsWith("language=", StringComparison.Ordinal));
    }

    [Fact]
    public void FindsTheSubtitlesBesideAVideo()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var video = Path.Combine(dir, "A [1].mp4");
            foreach (var f in new[] { "A [1].mp4", "A [1].zh-CN.srt", "A [1].danmaku.xml", "A [1].en.vtt", "B [2].zh.srt" })
                File.WriteAllText(Path.Combine(dir, f), "1\n00:00:00,000 --> 00:00:01,000\nhello\n");
            File.WriteAllText(Path.Combine(dir, "A [1].empty.srt"), "");
            File.WriteAllText(Path.Combine(dir, "A [1].blank.vtt"), "WEBVTT\n\n00:00:00.000 --> 00:00:01.000\n<c> </c>\n");
            Assert.Equal(["A [1].en.vtt", "A [1].zh-CN.srt"], YtDlpService.SubtitlesBeside(video).Select(Path.GetFileName));
            Assert.Equal("zh-CN", YtDlpService.LanguageOf(Path.Combine(dir, "A [1].zh-CN.srt")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

public class SubtitleRegressionTests
{
    [Theory]
    [InlineData("{\"streams\":[{\"nb_read_packets\":\"10\"}]}", 1, true)]
    [InlineData("{\"streams\":[{\"nb_read_packets\":\"0\"}]}", 1, false)]
    [InlineData("{\"streams\":[{\"nb_read_packets\":\"N/A\"}]}", 1, false)]
    [InlineData("{\"streams\":[{\"nb_read_packets\":\"10\"}]}", 2, false)]
    [InlineData("{\"streams\":[]}", 1, false)]
    [InlineData("not JSON", 1, false)]
    public void EmbeddedSubtitlesMustContainPackets(string probe, int expectedTracks, bool expected) =>
        Assert.Equal(expected, YtDlpService.HasEmbeddedSubtitles(probe, expectedTracks));

    [Theory]
    [InlineData("srt", "", false)]
    [InlineData("srt", "1\n00:00:00,000 --> 00:00:01,000\n<i> </i>\n", false)]
    [InlineData("vtt", "WEBVTT\nKind: captions\nLanguage: en\n", false)]
    [InlineData("vtt", "<html>Service unavailable</html>", false)]
    [InlineData("srt", "1\n00:00:00,000 --> 00:00:01,000\nhello\n", true)]
    [InlineData("vtt", "WEBVTT\n\n00:00:00.000 --> 00:00:01.000\n<c>hello</c>\n", true)]
    [InlineData("ass", "[Script Info]\nTitle: empty\n[Events]\n", false)]
    [InlineData("ass", "Dialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,{\\an8}\\N", false)]
    [InlineData("ass", "Dialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,hello", true)]
    [InlineData("lrc", "[ti:title]\n[00:01.00]   \n", false)]
    [InlineData("lrc", "[00:01.00]hello\n", true)]
    public void OnlyCaptionsWithWordsCount(string extension, string content, bool expected)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(dir, "caption." + extension);
            File.WriteAllText(path, content);
            Assert.Equal(expected, SubtitleFiles.HasContent(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void EmptyDownloadsAreNotSuccessfulAndCannotEraseTheSource()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(dir, "video.en.srt");
            File.WriteAllText(path, "");
            var json = System.Text.Json.JsonSerializer.Serialize(new
            {
                requested_subtitles = new { en = new { filepath = path } },
            });
            Assert.Empty(SubtitleFiles.Saved(json, "srt").Files);
            Assert.Throws<YtDlpException>(() => SubtitleFiles.WriteText(new("en", path), "txt", null, null));
            Assert.False(File.Exists(Path.ChangeExtension(path, "txt")));
            Assert.True(File.Exists(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AutomaticCaptionsDoNotRequireAnOrigSuffix()
    {
        var info = Assert.IsType<VideoInfo>(InfoParser.Parse("""
            {"title":"T","automatic_captions":{
              "en":[{"url":"https://www.youtube.com/api/timedtext?lang=en&kind=asr"}],
              "fr":[{"url":"https://www.youtube.com/api/timedtext?lang=en&tlang=fr"}],
              "de":[]}}
            """, "https://www.youtube.com/watch?v=a"));
        Assert.Equal(["en"], info.AutoSubtitleLanguages);
        Assert.True(info.HasSubtitles);
    }

    [Fact]
    public void AutomaticFallbackTargetsOriginalsAndOverwritesFailedFiles()
    {
        var req = new DownloadTemplate { Mode = "subtitles", SubtitleLanguage = SubtitleFiles.AutoOriginal }.ToRequest("https://www.youtube.com/watch?v=a", "o");
        var args = YtDlpArgs.Download(req, new AppSettings(), new(@"C:\ff", null, false));
        Assert.Contains("--write-auto-subs", args);
        Assert.Contains("--no-write-subs", args);
        Assert.Contains("--force-overwrites", args);
        Assert.Equal(".*-orig", args[args.IndexOf("--sub-langs") + 1]);
        Assert.Equal("vtt/srt/best", args[args.IndexOf("--sub-format") + 1]);
    }

    [Fact]
    public void RetrySubtitlesUsesTheSavedVideosExactName()
    {
        var req = new DownloadTemplate { Mode = "subtitles", FileNameTemplate = "{title}-{resolution}" }.ToRequest("https://www.youtube.com/watch?v=a", "o");
        var args = YtDlpService.SubtitleFetchArguments(req, @"C:\downloads\100% title-1080p.mkv", new AppSettings(), new(@"C:\ff", null, false));
        Assert.Equal("100%% title-1080p.%(ext)s", args[args.IndexOf("-o") + 1]);
    }
}

public class GifDownloadTests
{
    static readonly YtDlpArgs.Environment WithFfmpeg = new(@"C:\ff", null, false);

    [Fact]
    public void PhotoPostRecognizesGifContentType()
    {
        Assert.Equal(".gif", PhotoPosts.ExtensionFor("image/gif", ".jpg"));
        Assert.Equal(".gif", PhotoPosts.ExtensionFor("IMAGE/GIF", ".jpg"));
    }

    [Fact]
    public void TemplateToRequestPreservesGifModeAndMaxHeightWithoutSubtitles()
    {
        var t = new DownloadTemplate
        {
            Mode = DownloadRequest.GifMode,
            MaxHeight = 480,
            Subtitles = true,
            EmbedSubtitles = true,
            DynamicRange = MediaFeatures.DolbyVision,
        };
        var req = t.ToRequest("https://x.com/user/status/123", @"C:\dl");
        Assert.True(req.IsGif);
        Assert.Equal(480, req.MaxHeight);
        Assert.False(req.WriteSubtitles);
        Assert.False(req.EmbedSubtitles);
        Assert.False(req.NeedsMkv);
        Assert.Null(FormatCompatibility.Check(t));
    }

    [Fact]
    public void YtDlpArgsForGifRequestsVideoOnlySdrStream()
    {
        var req = new DownloadTemplate { Mode = DownloadRequest.GifMode, MaxHeight = 480 }
            .ToRequest("https://x.com/user/status/123", @"C:\dl");
        var args = YtDlpArgs.Download(req, new AppSettings { EmbedMetadata = true }, WithFfmpeg, includeSubtitles: false);
        var fmt = args[args.IndexOf("-f") + 1];
        Assert.DoesNotContain("+ba", fmt);
        Assert.StartsWith("bv*", fmt);
        var sort = args[args.IndexOf("-S") + 1];
        Assert.Contains("res:480", sort);
        Assert.Contains("hdr:SDR", sort);
        Assert.DoesNotContain("--embed-metadata", args);
        Assert.DoesNotContain("--embed-thumbnail", args);
        Assert.DoesNotContain("--merge-output-format", args);
    }

    [Fact]
    public void YtDlpArgsForDirectGifSkipsAudioAndRemux()
    {
        var req = new DownloadTemplate { Mode = DownloadRequest.GifMode, Container = "mkv" }
            .ToRequest("https://www.douyin.com/video/123", @"C:\dl");
        var direct = new YtDlpArgs.DirectMedia("https://cdn.example/v.mp4", "https://www.douyin.com/", new Dictionary<string, string?>());
        var args = YtDlpArgs.Download(req, new AppSettings(), WithFfmpeg, direct);
        Assert.DoesNotContain("-x", args);
        Assert.DoesNotContain("--remux-video", args);
        Assert.DoesNotContain("--recode-video", args);
    }

    [Fact]
    public void GifArgumentsUsePaletteAndRespectMaxHeight()
    {
        var best = MediaConverter.GifArguments("in.mp4", "out.gif");
        Assert.Contains("-an", best);
        Assert.Contains("-loop", best);
        var bestFilter = best[best.IndexOf("-vf") + 1];
        Assert.Contains("palettegen", bestFilter);
        Assert.Contains("paletteuse", bestFilter);
        Assert.Contains("min(720,", bestFilter);

        var capped = MediaConverter.GifArguments("in.mp4", "out.gif", 480);
        var cappedFilter = capped[capped.IndexOf("-vf") + 1];
        Assert.Contains("min(480,", cappedFilter);
    }

    [Fact]
    public void GifOutputPathPreservesTemplateSubfolders()
    {
        var work = @"C:\temp\vidflow-gif-123";
        var downloaded = @"C:\temp\vidflow-gif-123\X\alice\clip [1].mp4";
        Assert.Equal(@"C:\Downloads\X\alice\clip [1].gif", YtDlpService.GifOutputPath(@"C:\Downloads", work, downloaded));
    }

    [Fact]
    public void FilterAndLabelsRecognizeGifDownloads()
    {
        var t = new DownloadTemplate { Mode = DownloadRequest.GifMode, MaxHeight = 480 };
        var req = t.ToRequest("https://x.com/user/status/123", @"C:\dl");
        Assert.Equal(DownloadKind.Gif, DownloadFilter.KindOf(req));
        Assert.Contains("GIF · 480p", DownloadLabels.Label(req, null));
        Assert.Contains("480p", DownloadLabels.Summary(t));
    }

    [Fact]
    public void MediaConverterSupportsVideoToGifWithProgress()
    {
        Assert.Contains("gif", MediaConverter.TargetsFor("clip.mp4"));
        var probe = new MediaProbe(["h264"], ["aac"], 5.0);
        Assert.False(MediaConverter.IsRewrap("gif", probe));
        var args = MediaConverter.Arguments("clip.mp4", "clip.gif", "gif", probe);
        Assert.Contains("-progress", args);
        Assert.Contains("pipe:1", args);
        Assert.Contains("palettegen", args[args.IndexOf("-vf") + 1]);
    }
}
