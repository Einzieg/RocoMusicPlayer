using System.Text.Json;
using System.Web;
using RocoPlayer.Music;

namespace RocoPlayer;

internal sealed partial class OnlineCatalog
{
    private sealed record VersionEntry(Guid Id, string Title, string Author, Guid VersionId, string Version,
        string Format, string? RecommendedInstrument, bool Available);
    private sealed record CatalogResponse(int Schema, bool Ok, VersionEntry[]? Items, VersionEntry? Item, bool HasNext);
    private static readonly JsonSerializerOptions CatalogJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private async Task<CatalogResponse> ReadCatalog(string parameters, CancellationToken token)
    {
        var bytes = await Fetch(new Uri(Site, "/api/catalog?" + parameters), false, 512 * 1024, token);
        try
        {
            var response = JsonSerializer.Deserialize<CatalogResponse>(bytes, CatalogJson);
            return response is { Schema: 1, Ok: true } ? response : throw new InvalidDataException("不兼容的在线谱库接口。");
        }
        catch (JsonException ex) { throw new InvalidDataException("无法读取主站返回的曲谱版本。", ex); }
    }

    private static OnlineSong Row(VersionEntry entry)
    {
        if (entry is null || entry.Id == Guid.Empty || entry.VersionId == Guid.Empty || entry.Format != "midi" ||
            string.IsNullOrWhiteSpace(entry.Title)) throw new InvalidDataException("在线 MIDI 的版本信息缺失。");
        var profile = entry.RecommendedInstrument is null ? null :
            InstrumentCatalog.Available.FirstOrDefault(p => p.Ref == entry.RecommendedInstrument);
        var label = !entry.Available ? "乐器未开放" : entry.RecommendedInstrument is null ? "原始 MIDI" : profile?.Label ?? "乐器未开放";
        return new(entry.Id, entry.Title, entry.Author, "MIDI", $"v{entry.Version} · {label}",
            entry.VersionId, entry.RecommendedInstrument);
    }

    private async Task<OnlineSong> Resolve(Guid score, Guid? version, CancellationToken token)
    {
        var response = await ReadCatalog($"id={score}" + (version is null ? "" : $"&version={version}"), token);
        var file = response.Item;
        if (file is null || file.Id != score || (version.HasValue && file.VersionId != version.Value))
            throw new InvalidDataException("主站返回的版本与所选曲谱不符。");
        if (!file.Available) throw new InvalidDataException("该版本使用的乐器尚未开放。");
        if (file.RecommendedInstrument is not null) InstrumentCatalog.RequireAvailable(file.RecommendedInstrument);
        return Row(file);
    }

    private async Task<SearchPage> SearchVersions(string query, int page, CancellationToken token)
    {
        if (Uri.TryCreate(query, UriKind.Absolute, out var link))
        {
            var parts = link.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (link.GetLeftPart(UriPartial.Authority) != Site.GetLeftPart(UriPartial.Authority) || link.UserInfo.Length > 0 ||
                parts.Length is not (2 or 3) || parts[0] != "scores" || parts.Length == 3 && parts[2] != "practice" ||
                !Guid.TryParseExact(parts[1], "D", out var id))
                throw new InvalidDataException("请粘贴洛克乐谱的曲谱详情或练习链接。");
            var fields = HttpUtility.ParseQueryString(link.Query);
            Guid? version = null;
            if (fields["version"] is string value)
                version = Guid.TryParseExact(value, "D", out var parsed) ? parsed : throw new InvalidDataException("无效曲谱版本。");
            string? instrument = fields["instrument"], source = fields["sourceInstrument"];
            if (instrument != null) InstrumentCatalog.RequireAvailable(instrument);
            if (source != null) InstrumentCatalog.RequireAvailable(source);
            var mode = fields["conversion"] ?? (fields["adapt"] == "1" ? "smart" : null);
            if (mode is not null) InstrumentCatalog.ModeLabel(mode);
            var song = await Resolve(id, version, token);
            var origin = source ?? song.Instrument;
            var target = instrument ?? song.Instrument ?? InstrumentCatalog.Default;
            if (mode is null && origin is not null && origin != target)
            {
                var next = InstrumentCatalog.RequireAvailable(target);
                if (InstrumentCatalog.RequireAvailable(origin).Keys.All(k =>
                    next.Keys.Any(n => n.Digit == k.Digit && n.Octave == k.Octave))) mode = "notation";
            }
            if (mode == "notation" && (origin is null || origin == target))
                throw new InvalidDataException("链接没有提供有效的简谱来源和目标乐器。");
            return new([song with { Target = target, Mode = mode ?? "pitch", SourceOverride = source }], false);
        }
        if (query.Length > 100 || page is < 1 or > 1000) throw new ArgumentException("搜索词或页码无效");
        var data = await ReadCatalog($"q={Uri.EscapeDataString(query)}&page={page}", token);
        if (data.Items is null || data.Items.Length > 24) throw new InvalidDataException("无效的曲谱列表。");
        return new(data.Items.Select(Row).ToList(), data.HasNext);
    }

    internal async Task<DownloadedMidi> DownloadAsync(OnlineSong song, CancellationToken token)
    {
        if (!song.VersionId.HasValue) return await DownloadAsync(song.Id, token);
        // Only a typed id reaches the download route. A changed or removed version never
        // falls back to the new default. Permission and counting stay with the file endpoint.
        var file = await Resolve(song.Id, song.VersionId, token);
        var url = new Uri(Site, $"/api/scores/{file.Id}/file?download=1&version={file.VersionId}");
        var bytes = await Fetch(url, true, 8 * 1024 * 1024, token);
        if (!bytes.AsSpan().StartsWith("MThd"u8)) throw new InvalidDataException("下载内容不是 MIDI");
        return new(bytes, file.Title, url, file.VersionId, file.Instrument);
    }
}
