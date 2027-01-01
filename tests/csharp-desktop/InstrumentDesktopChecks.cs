using RocoPlayer;
using RocoPlayer.Music;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

internal static partial class Program
{
    private static int CheckInstruments()
    {
        Environment.SetEnvironmentVariable("ROCOMUSIC_INSTRUMENT_PREVIEW", "false");
        var app = new Application();
        var directory = Directory.CreateTempSubdirectory("roco-profiles-");
        var library = new ScoreLibrary(directory.FullName);
        var score = new Score("单音定位 · 手碟练习", Enumerable.Range(0, 12)
            .Select(i => new Note(i * .5, .25, 45)).ToArray(), 6)
        { InstrumentRef = InstrumentCatalog.Default };
        library.Add(score, "check.json");
        var window = new MainWindow(library, directory.FullName) { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        int result = 1;
        window.Loaded += async (_, _) =>
        {
            try
            {
                await CheckPinnedFile();
                Check(window.TargetInstrument.Items.Count == 2 && window.InstrumentBar.IsVisible, "可切换乐器");
                window.TargetInstrument.SelectedIndex = 1;
                await Wait(() => window.InstrumentBar.IsEnabled && library.Settings.Instrument == InstrumentCatalog.TiandianRef, window);
                Check(window.Mappings.Items.Count == 15 && window.CalibrationButton.IsEnabled && window.CaptureButton.IsEnabled &&
                    !window.Hold.IsEnabled && window.PlayLabel.Text == "开始演奏", "天钿有十五键，按谱面时值演奏");
                Check(library.Settings.Conversion == "notation", "已知原谱优先保留简谱");
                Check(library.Items.Single().Score.Notes.All(n => n.Pitch == 57), "界面须完成换谱");
                if (Environment.GetEnvironmentVariable("ROCO_INSTRUMENT_PROOF") is string file) Snapshot(window, file);
                window.ArrangementMode.SelectedIndex = 0;
                await Wait(() => window.InstrumentBar.IsEnabled && window.MissingPitch.IsVisible, window);
                Check(!window.PlayButton.IsEnabled && !window.ExportButton.IsEnabled, "缺音时禁止演奏和导出编配");
                Click(window, "定位缺音 · 12");
                Click(window, "定位缺音 · 12");
                Check(window.Seek.Value == .5 && window.OriginalVersion.IsChecked == true, "定位下一个缺音");
                window.ArrangementMode.SelectedIndex = 2;
                await Wait(() => window.PlayButton.IsEnabled && !window.MissingPitch.IsVisible, window);
                window.SilentPreview.IsChecked = true;
                Check(window.PlayLabel.Text == "开始预览", "测试只允许无按键预览");
                Click(window, "开始预览");
                await Wait(() => window.PlayLabel.Text == "暂停", window);
                window.TargetInstrument.SelectedIndex = 0;
                await Wait(() => window.InstrumentBar.IsEnabled && window.PlayLabel.Text == "开始预览" && library.Settings.Profile == InstrumentCatalog.Handpan, window);
                window.SilentPreview.IsChecked = false;
                Check(window.Hold.IsEnabled && window.PlayLabel.Text == "开始演奏","手碟保留短按时长");
                Check(library.Settings.Mapping.Count == 9 && library.Items.Single().Original.Notes.SequenceEqual(score.Notes),
                    "停奏后切回九键且原稿不变");
                Console.WriteLine("PASS WPF instrument controls, gap location, no-input simulation, switch and pinned catalog");
                result = 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); }
            finally { window.Close(); }
        };
        try { app.Run(window); }
        finally { directory.Delete(true); }
        return result;
    }

    private static async Task CheckPinnedFile()
    {
        Guid id = Guid.NewGuid(), version = Guid.NewGuid();
        var site = new VersionSite(id, version);
        using var api = new OnlineCatalog(site);
        var results = await api.SearchAsync("测试", 1, default);
        Check(results.Songs.Single().VersionId == version, "搜索必须返回精确版本");
        string path = $"https://rocomusic.cn/scores/{id}?version={version}&instrument=tiandian%401&conversion=notation";
        var item = (await api.SearchAsync(path, 1, default)).Songs.Single();
        Check(item.Target == "tiandian@1" && item.Mode == "notation", "分享编配应透传");
        var implied = (await api.SearchAsync(path.Replace("&conversion=notation", ""), 1, default)).Songs.Single();
        Check(implied.Mode == "notation", "与主站一致的默认换谱判断");
        try
        {
            await api.SearchAsync(path + "&sourceInstrument=tiandian%401", 1, default);
            throw new Exception("不能用两件相同乐器伪造转换");
        }
        catch (InvalidDataException) { }
        var download = await api.DownloadAsync(item, default);
        Check(site.Downloads == 1 && download.VersionId == version && download.Instrument == InstrumentCatalog.Default, "版本化下载");
        site.Stale = true;
        try { await api.DownloadAsync(item, default); throw new Exception("不能回落到其他版本"); }
        catch (InvalidDataException) { Check(site.Downloads == 1, "错误的版本不应触发下载"); }
    }
    private sealed class VersionSite(Guid id, Guid version) : HttpMessageHandler
    {
        internal int Downloads;
        internal bool Stale;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (url.AbsolutePath == "/api/catalog")
            {
                var item = new
                {
                    id,
                    title = "版本测试",
                    author = "本机",
                    versionId = Stale ? Guid.NewGuid() : version,
                    version = "2",
                    format = "midi",
                    available = true,
                    recommendedInstrument = InstrumentCatalog.Default
                };
                response.Content = new StringContent(JsonSerializer.Serialize(new { ok = true, schema = 1, item, items = new[] { item }, hasNext = false }));
            }
            else if (url.PathAndQuery == $"/api/scores/{id}/file?download=1&version={version}")
            {
                Downloads++;
                response.Content = new ByteArrayContent("MThd"u8.ToArray());
            }
            else throw new InvalidDataException("不应请求其他端点");
            return Task.FromResult(response);
        }
    }
}
