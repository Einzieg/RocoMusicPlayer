using RocoPlayer.Music;
using System.Text;
using System.Text.Json;

internal static class InstrumentChecks
{
    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidDataException(description);
    }

    private static void Reject(Action read)
    {
        try { read(); }
        catch (InvalidDataException) { return; }
        throw new Exception("无效工程或配置不应被接受");
    }

    public static void Run(string directory)
    {
        string? old = Environment.GetEnvironmentVariable("ROCOMUSIC_INSTRUMENT_PREVIEW");
        try
        {
            Environment.SetEnvironmentVariable("ROCOMUSIC_INSTRUMENT_PREVIEW", "true");
            var fixture = Path.Combine(AppContext.BaseDirectory, "fixtures", "instrument-map.json");
            using var json = JsonDocument.Parse(File.ReadAllText(fixture, Encoding.UTF8));
            var test = json.RootElement;
            var source = InstrumentCatalog.Get(test.GetProperty("source").GetString()!);
            var target = InstrumentCatalog.Get(test.GetProperty("target").GetString()!);
            Check(target.Keys.Count(k => k.Evidence == "measured") == 15 && target.CanPerform &&
                target.Trigger == "sustain" && target.Name == "天钿", "正式天钿须通过键位和长音核对");
            Check(!InstrumentCatalog.Get("tiandian@preview-1").CanPerform, "旧预览定义不能直接向游戏输出");
            var input = test.GetProperty("keys").EnumerateArray().Select((k, i) =>
                new Note(i, .4, source.Keys.Single(n => n.Key == k.GetString()).Pitch, i % 2)).ToArray();
            var raw = new Score("校验音", input, 10) { InstrumentRef = source.Ref };
            var settings = new PlayerSettings().SwitchTo(target.Ref);
            var relative = settings with { Conversion = "notation" };
            var converted = Arrangement.ConvertInstrument(raw, relative, default);
            Check(converted.Score.Notes.Select(n => relative.KeyMap[n.Pitch]).SequenceEqual(
                test.GetProperty("notation").EnumerateArray().Select(v => v.GetString())), "9 个标记须全部保留");
            Check(converted.Score.Notes.Select((n, i) => n == input[i] with { Pitch = input[i].Pitch + 12 }).All(b => b), "轨道或时值发生变化");
            var strict = Arrangement.ConvertInstrument(raw, settings, default);
            Check(strict.Missing!.SequenceEqual([0, 1, 2]) && strict.Score == raw, "严格保留音高不得丢音");
            Check(input.Select(n => settings.KeyMap.GetValueOrDefault(n.Pitch)).SequenceEqual(
                test.GetProperty("pitch").EnumerateArray().Select(v => v.GetString())), "6 个绝对音重合");
            Check(Arrangement.ConvertInstrument(raw with { InstrumentRef = null }, relative, default).Missing?.Length == 9, "不能推断 MIDI 的来源");
            var smart = Arrangement.ConvertInstrument(new Score("多轨", [new(0, .5, 45, 0), new(0, .5, 57, 1)], 1),
                settings with { Conversion = "smart" }, default);
            Check(smart.Score.Notes.OrderBy(n => n.Track).Select(n => n.Pitch).SequenceEqual([55, 67]), "新乐器按整曲统一移调");
            var five = source with { Id = "fixture", Rows = ["JBG", "HF"], Keys = source.Keys.Take(5).Reverse().ToArray() };
            five.Validate();
            Check(five.DefaultMapping().Select(k => k.Key).SequenceEqual(["B", "F", "G", "H", "J"]), "显示顺序不应决定音高顺序");
            Reject(() => (five with { Rows = ["BBBBB"] }).Validate());

            var evt = test.GetProperty("event");
            var doc = JsonSerializer.Serialize(new
            {
                format = "rocomusic-score",
                version = 2,
                title = "测试",
                timeUnit = "milliseconds",
                tracks = new[] { new { id = "upper", name = "上声部" } },
                notes = new[] { evt },
                edition = new { instrumentId = target.Id, revision = target.Revision, mode = "pitch" }
            });
            var parsed = ScoreIO.ParseExchange(doc);
            Check(parsed.InstrumentRef == target.Ref && Math.Abs(parsed.Notes[0].Start - 1.234) < 1e-8 &&
                Math.Abs(parsed.Notes[0].Duration - .567) < 1e-8 && parsed.Notes[0].Pitch == 60, "音符时间单位和文件推荐乐器");
            Reject(() => ScoreIO.ParseExchange(doc.Replace("milliseconds", "samples")));
            Reject(() => ScoreIO.ParseExchange(doc.Replace("\"revision\":\"1\"", "\"revision\":\"wrong\"")));
            var txt = "# 校验 · 洛克天钿\n# RocoMusic v2\ttiandian@1\tpitch\tseconds\n# 起始秒\t时长秒\t键位\t音高\t轨道\n1.234\t0.567\tF\t60\t上声部";
            Check(ScoreIO.ParseText(txt).InstrumentRef == target.Ref, "网页按键文本与数字简谱应分别解析");
            Reject(() => ScoreIO.ParseText(txt.Replace("\tF\t", "\tR\t")));
            var legacyText = "# 校验 · 洛克手碟\n# 起始秒\t时长秒\t键位\t音高\t轨道\n1.234\t0.567\tT\t60\t上声部";
            Check(ScoreIO.ParseText(legacyText).InstrumentRef == source.Ref, "旧手碟键位表");

            if (Environment.GetEnvironmentVariable("ROCO_WEB_EXCHANGE") is string exports && exports.Length > 0)
            {
                var fromJson = ScoreIO.Load(Path.Combine(exports, "web-exchange.json"), settings);
                var fromTxt = ScoreIO.Load(Path.Combine(exports, "web-exchange.txt"), settings);
                foreach (var score in new[] { fromJson, fromTxt })
                {
                    Check(score.InstrumentRef == target.Ref && score.Conversion == "notation", "网页导出的编配标记");
                    Check(score.Notes.Count() == 2 && score.Notes.All(n => n.Pitch == 57), "不能对已换谱的音符再次移调");
                }
                foreach (var (a, b) in fromJson.Notes.Zip(fromTxt.Notes))
                    Check(Math.Abs(a.Start - b.Start) <= 0.000501 && Math.Abs(a.Duration - b.Duration) <= 0.000501 &&
                        a.Track == b.Track, "网页导出的 TXT 和 JSON 必须对齐，误差在半毫秒内");
                Console.WriteLine("PASS web exports loaded by ScoreIO: JSON and TXT have identical pitch, timing and track");
            }

            var path = Path.Combine(directory, "revision-check");
            Directory.CreateDirectory(path);
            var library = new ScoreLibrary(path);
            var item = library.Add(raw, "example.json");
            var file = Path.Combine(path, "library.json");
            var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file, Encoding.UTF8))!;
            legacy["version"] = 1;
            File.WriteAllText(file, legacy.ToJsonString(), Encoding.UTF8);
            var backup = File.ReadAllBytes(file);
            library = new ScoreLibrary(path);
            var custom = library.Settings with { Mapping = library.Settings.Mapping.Select(k => k.Key == "B" ? k with { Key = "Q" } : k).ToArray() };
            library.SetSettings(custom);
            Check(File.ReadAllBytes(file + ".v1.bak").SequenceEqual(backup), "升级前的备份必须逐字节一致");
            var before = library.Items[0].Score;
            Check(ReferenceEquals(library.Arranged(item.Id).Score, before), "纯改键不能重算音符");
            var switched = custom.SwitchTo(target.Ref) with { Conversion = "notation" };
            library.SetSettings(switched);
            Check(library.Arranged(item.Id).Score.Notes.SequenceEqual(converted.Score.Notes), "切换后的独立编配");
            library.SetSettings(switched with { Conversion = "pitch" });
            Check(library.Arranged(item.Id).Missing.Length == 3, "同一乐器的不同模式隔离");
            library = new ScoreLibrary(path);
            var restored = library.Settings.SwitchTo(source.Ref);
            Check(restored.KeyMap[45] == "Q" && switched.KeyMap[55] == "B", "改键独立保存");
            library.SetSettings(restored);
            Check(library.Arranged(item.Id).Score.Notes.SequenceEqual(input), "返回手碟后取回旧编配");
            Check(library.Items[0].Original.Notes.SequenceEqual(input), "原始文件保持不变");
            var reopened = library.ReopenDownload(item.Id, source.Ref, target.Ref, "notation", default);
            Check(library.Items.Count == 1 && reopened.Score.Notes.SequenceEqual(converted.Score.Notes), "复用已下载版本时跟随分享编配");
            Reject(() => library.ReopenDownload(item.Id, source.Ref, source.Ref, "notation", default));
            var anonymous = library.Add(raw with { InstrumentRef = null }, "untagged.mid");
            Check(library.Settings.Conversion == "pitch" && anonymous.Missing.Length == 3, "未知 MIDI 不继承上一首的简谱来源");
            Check(library.Items[0].Original.Notes.SequenceEqual(input), "切换另一首不得修改原始记录");
            Environment.SetEnvironmentVariable("ROCOMUSIC_INSTRUMENT_PREVIEW", "false");
            Check(ScoreIO.ParseExchange(doc).InstrumentRef == target.Ref && restored.SwitchTo(target.Ref).Profile.CanPerform,
                "正式配置不依赖实验开关");
            Reject(() => restored.SwitchTo("tiandian@preview-1"));
            Console.WriteLine("PASS catalog, 9/6/3 mapping, text & JSON exchange, v1 backup and independent arrangements");
        }
        finally { Environment.SetEnvironmentVariable("ROCOMUSIC_INSTRUMENT_PREVIEW", old); }
    }
}
