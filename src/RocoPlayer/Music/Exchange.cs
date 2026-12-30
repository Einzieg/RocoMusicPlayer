using System.Globalization;
using System.Text;
using System.Text.Json;

namespace RocoPlayer.Music;

public static partial class ScoreIO
{
    private const int ExchangeSize = 16 * 1024 * 1024;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private static Score ReadExchangeScore(string title, List<Note> notes, Dictionary<int, string> tracks,
        InstrumentProfile profile, string mode)
    {
        InstrumentCatalog.ModeLabel(mode);
        if (title.Length > 250 || notes.Count is < 1 or > 100000 || tracks.Count > 256)
            throw new InvalidDataException("曲谱标题、音轨或音符数量超出范围。");
        var valid = profile.Keys.Select(k => k.Pitch).ToHashSet();
        if (notes.Any(n => !valid.Contains(n.Pitch))) throw new InvalidDataException("曲谱含推荐乐器没有的音符。");
        var score = new Score(title, notes.OrderBy(n => n.Start).ThenByDescending(n => n.Pitch).ToArray(),
            notes.Max(n => n.Start + n.Duration), tracks)
        { InstrumentRef = profile.Ref, Conversion = mode };
        score.Validate();
        return score;
    }

    private static Score LoadExchange(string path)
    {
        if (new FileInfo(path).Length > ExchangeSize) throw new InvalidDataException("交换文件不能超过 16 MB。");
        return ParseExchange(File.ReadAllText(path, new UTF8Encoding(false, true)));
    }

    public static Score ParseExchange(string text)
    {
        if (text.Length > ExchangeSize) throw new InvalidDataException("交换文件过大。");
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            var version = root.GetProperty("version").GetInt32();
            var format = root.GetProperty("format").GetString();
            var scale = root.GetProperty("timeUnit").GetString() switch
            {
                "milliseconds" => .001,
                "seconds" when version == 2 => 1d,
                _ => throw new InvalidDataException("曲谱时间单位无效。")
            };
            var profile = InstrumentCatalog.Handpan;
            string mode = "pitch";
            if (version == 2 && format == "rocomusic-score")
            {
                var edition = root.GetProperty("edition");
                profile = InstrumentCatalog.RequireAvailable(edition.GetProperty("instrumentId").GetString() + "@" +
                    edition.GetProperty("revision").GetString());
                mode = edition.GetProperty("mode").GetString() ?? "";
                if (edition.TryGetProperty("source", out var source) && source.ValueKind != JsonValueKind.Null)
                    InstrumentCatalog.Get(source.GetString() ?? "");
                else if (mode == "notation") throw new InvalidDataException("简谱换谱缺少来源。");
            }
            else if (version != 1 || format != "rocomusic-handpan")
                throw new InvalidDataException("不支持的曲谱文件版本。");

            // Key bindings and external resources in JSON are never used. Notes already hold
            // their final pitches. Applying the source conversion again would shift them twice.
            var tracks = new Dictionary<int, string>();
            var ids = new Dictionary<string, int>();
            if (root.TryGetProperty("tracks", out var list))
                foreach (var item in list.EnumerateArray())
                {
                    string id = item.GetProperty("id").GetString() ?? "";
                    if (!ids.TryAdd(id, ids.Count)) throw new InvalidDataException("声部 ID 重复。");
                    tracks[ids[id]] = item.GetProperty("name").GetString() ?? "";
                }
            var notes = new List<Note>();
            foreach (var row in root.GetProperty("notes").EnumerateArray())
            {
                int track = 0;
                if (row.TryGetProperty("trackId", out var trackId) && !ids.TryGetValue(trackId.GetString() ?? "", out track))
                    throw new InvalidDataException("曲谱引用了不存在的声部。");
                notes.Add(new(row.GetProperty("start").GetDouble() * scale, row.GetProperty("duration").GetDouble() * scale,
                    row.GetProperty("pitch").GetInt32(), track));
            }
            return ReadExchangeScore(root.GetProperty("title").GetString() ?? "", notes, tracks, profile, mode);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("无法读取洛克乐谱 JSON，请检查文件格式。", e);
        }
    }

    internal static Score ParseKeyText(string text)
    {
        using var reader = new StringReader(text.TrimStart('\uFEFF'));
        var title = reader.ReadLine() ?? "";
        var profile = InstrumentCatalog.Handpan;
        var mode = "pitch";
        var header = reader.ReadLine();
        if (header?.StartsWith("# RocoMusic v2\t", StringComparison.Ordinal) == true)
        {
            var info = header.Split('\t');
            if (info.Length != 4 || info[3] != "seconds") throw new InvalidDataException("键位表时间单位无效。");
            profile = InstrumentCatalog.RequireAvailable(info[1]);
            mode = info[2];
            header = reader.ReadLine();
        }
        if (header != "# 起始秒\t时长秒\t键位\t音高\t轨道" || !title.EndsWith(" · 洛克" + profile.Name, StringComparison.Ordinal))
            throw new InvalidDataException("键位表缺少有效的乐器声明。");
        var ids = new Dictionary<string, int>();
        var notes = new List<Note>();
        while (reader.ReadLine() is string line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var f = line.Split('\t', 5);
            if (f.Length != 5 || !double.TryParse(f[0], NumberStyles.Float, Invariant, out var start) ||
                !double.TryParse(f[1], NumberStyles.Float, Invariant, out var length) ||
                !int.TryParse(f[3], NumberStyles.None, Invariant, out var pitch) ||
                !profile.Keys.Any(k => k.Pitch == pitch && k.Key == f[2])) throw new InvalidDataException("键位表的时间、按键或音高不匹配。");
            ids.TryAdd(f[4], ids.Count);
            notes.Add(new(start, length, pitch, ids[f[4]]));
        }
        return ReadExchangeScore(title[2..title.LastIndexOf(" · 洛克", StringComparison.Ordinal)], notes,
            ids.ToDictionary(k => k.Value, k => k.Key), profile, mode);
    }
}
