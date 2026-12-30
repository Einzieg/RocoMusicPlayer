using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RocoPlayer.Music;

public sealed record StoredArrangement(Score Score, JsonElement? Summary, int[] Missing);

public sealed record LibraryItem
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public double Duration { get; init; }
    public int NoteCount { get; init; }
    public int OriginalCount { get; init; }
    public string Source { get; init; } = "";
    public string CreatedAt { get; init; } = "";
    [JsonPropertyName("summary")] public JsonElement? StoredSummary { get; init; }
    [JsonIgnore] public string Summary => StoredSummary is { ValueKind: JsonValueKind.String } value ? value.GetString()! : "";
    public IReadOnlyList<Binding> Mapping { get; init; } = [];
    public string Texture { get; init; } = "melody";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? MelodyTrack { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? SparseConfig { get; init; }
    public required Score Original { get; init; }
    public required Score Score { get; init; }
    public string? SourceInstrument { get; init; }
    public string? ArrangementKey { get; init; }
    public int[] Missing { get; init; } = [];
    public IReadOnlyDictionary<string, StoredArrangement> Arrangements { get; init; } =
        new Dictionary<string, StoredArrangement>();
    [JsonExtensionData] public Dictionary<string, JsonElement> Extra { get; init; } = [];
    public override string ToString() => Title;
}

public sealed class ScoreLibrary
{
    private sealed record LibraryData
    {
        public required int Version { get; init; }
        public required IReadOnlyList<LibraryItem> Items { get; init; }
        public required PlayerSettings Settings { get; init; }
        public string Mode { get; init; } = "order";
        public string? CurrentId { get; init; }
        [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly string[] Modes = ["order", "random", "repeat_all", "repeat_one"];
    private readonly string path;
    private readonly object gate = new();
    private volatile LibraryData data;
    private byte[]? lastHash;
    public IReadOnlyList<LibraryItem> Items => data.Items;
    public PlayerSettings Settings => data.Settings;
    public string Mode => data.Mode;
    public string? CurrentId => data.CurrentId;

    public ScoreLibrary(string directory, string? legacySettingsPath = null)
    {
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "library.json");
        if (File.Exists(path))
        {
            try
            {
                using var stream = File.OpenRead(path);
                lastHash = SHA256.HashData(stream);
                stream.Position = 0;
                data = JsonSerializer.Deserialize<LibraryData>(stream, JsonOptions) ?? throw new JsonException("空文件");
                if (data.Version is not (1 or 2)) throw new InvalidDataException("不支持的谱库版本");
                if (data.Settings is null || data.Items is null) throw new JsonException("缺少曲库数据");
                data.Settings.Validate();
                var ids = new HashSet<string>();
                foreach (var item in data.Items)
                {
                    if (item is null || string.IsNullOrEmpty(item.Id) || !ids.Add(item.Id) || item.Original is null || item.Score is null)
                        throw new InvalidDataException("谱库条目或 ID 无效");
                    item.Original.Validate();
                    item.Score.Validate();
                    if (item.SourceInstrument is not null) InstrumentCatalog.Get(item.SourceInstrument);
                    if (item.Arrangements is null || item.Arrangements.Count > 16 || item.Missing is null ||
                        item.Missing.Any(i => i < 0 || i >= item.Original.Notes.Count))
                        throw new InvalidDataException("谱库的编配记录损坏。");
                    foreach (var entry in item.Arrangements.Values)
                    {
                        if (entry?.Score is null || entry.Missing is null ||
                            entry.Missing.Any(i => i < 0 || i >= item.Original.Notes.Count))
                            throw new InvalidDataException("编配副本损坏。");
                        entry.Score.Validate();
                    }
                }
                if (!Modes.Contains(data.Mode)) data = data with { Mode = "order" };
                if (data.CurrentId is not null && !ids.Contains(data.CurrentId)) data = data with { CurrentId = null };
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or InvalidOperationException or FormatException)
            {
                throw new InvalidDataException($"谱库无法读取，原文件已保留：{path}。{ex.Message}", ex);
            }
            return;
        }
        var settings = new PlayerSettings();
        if (legacySettingsPath != null && File.Exists(legacySettingsPath))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(legacySettingsPath, System.Text.Encoding.UTF8));
            var mapping = json.RootElement.GetProperty("mapping").EnumerateArray().Select(row =>
                new Binding(ScoreIO.ParsePitch(row[0].GetString() ?? ""), row[1].GetString() ?? "")).ToArray();
            settings = settings with { Mapping = mapping };
            settings.Validate();
        }
        data = new() { Version = 2, Items = [], Settings = settings };
    }

    public LibraryItem Add(Score source, string sourcePath, string texture = Arrangement.ImportTexture, CancellationToken token = default,
        Dictionary<string, JsonElement>? metadata = null, int? melodyTrack = null, JsonElement? sparseConfig = null,
        string? targetInstrument = null, string? mode = null, string? sourceInstrument = null)
    {
        lock (gate)
        {
            // An explicitly tagged file is already an arrangement. Open its exact pitches,
            // without silently refitting them or reapplying the conversion from the exchange.
            var origin = sourceInstrument ?? source.InstrumentRef;
            var settings = data.Settings.ForImport(origin, targetInstrument, mode);
            var result = Arrangement.Create(source with { InstrumentRef = origin }, settings, texture, melodyTrack, sparseConfig, token);
            var item = new LibraryItem
            {
                Id = Guid.NewGuid().ToString("N"), Title = source.Title, Duration = result.Score.Duration,
                CreatedAt = DateTimeOffset.UtcNow.ToString("O"), Source = sourcePath, Original = source, Score = Bound(result.Score,settings),
                SourceInstrument = sourceInstrument, ArrangementKey = Signature(settings, origin), Missing = result.Missing ?? [],
                OriginalCount = source.Notes.Count, NoteCount = result.Score.Notes.Count, Texture = texture, SparseConfig = sparseConfig?.Clone(),
                MelodyTrack = texture is "melody_chords" or "melody_bass" ? result.LeadTrack : null,
                StoredSummary = JsonSerializer.SerializeToElement(result.Summary), Mapping = settings.Mapping.ToArray(),
                Extra = metadata == null ? [] : metadata.ToDictionary(kv => kv.Key, kv => kv.Value.Clone())
            };
            token.ThrowIfCancellationRequested();
            Commit(data with { Items = [..data.Items, item], CurrentId = item.Id, Settings = settings });
            return item;
        }
    }

    private static Score Bound(Score score, PlayerSettings settings) =>
        score with { InstrumentRef = settings.Instrument, Conversion = settings.Conversion };

    // Each item owns its immutable source. Key letters, speed and press times affect only
    // the playback plan. Local pitch calibrations must never reuse another tuning's score.
    private static string Signature(PlayerSettings settings, string? source) =>
        $"{settings.Instrument}:{settings.Conversion}:{(settings.Conversion == "notation" ? source : "")}:" +
        string.Join(",", settings.Mapping.Select(b => b.Pitch).Order());

    private static string CurrentKey(LibraryItem item)
    {
        if (item.ArrangementKey != null) return item.ArrangementKey;
        var legacy = item.Mapping is { Count: > 0 } ? item.Mapping : InstrumentCatalog.Handpan.DefaultMapping();
        return Signature(new PlayerSettings { Mapping = legacy }, null);
    }

    public bool IsCurrent(LibraryItem item) =>
        CurrentKey(item) == Signature(data.Settings, item.SourceInstrument ?? item.Original.InstrumentRef);

    public LibraryItem Arranged(string id, CancellationToken token = default)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            var item = Find(id);
            var settings = data.Settings;
            var source = item.SourceInstrument ?? item.Original.InstrumentRef;
            var desired = Signature(settings, source);
            var previous = CurrentKey(item);
            if (previous == desired)
                return item.Mapping is not null && item.Mapping.SequenceEqual(settings.Mapping)
                    ? item : item with { Mapping = settings.Mapping.ToArray() };

            var cache = item.Arrangements.ToDictionary(e => e.Key, e => e.Value);
            cache[previous] = new(item.Score, item.StoredSummary, item.Missing);
            int? melodyTrack = item.MelodyTrack;
            if (!cache.Remove(desired, out var arrangement))
            {
                var result = Arrangement.Create(item.Original with { InstrumentRef = source }, settings, item.Texture,
                    item.MelodyTrack, item.SparseConfig, token);
                if (settings.Conversion == "smart" && settings.Instrument == InstrumentCatalog.Default &&
                    item.Texture is "melody_chords" or "melody_bass") melodyTrack ??= result.LeadTrack;
                arrangement = new(Bound(result.Score, settings),
                    item.StoredSummary is { ValueKind: JsonValueKind.String } ? JsonSerializer.SerializeToElement(result.Summary) : item.StoredSummary,
                    result.Missing ?? []);
            }
            // Bound derived copies. Retain the oldest (pre-upgrade) entry on eviction.
            while (cache.Count > 16) cache.Remove(cache.Keys.Skip(1).First());
            var updated = item with
            {
                Score = arrangement.Score, NoteCount = arrangement.Score.Notes.Count, Duration = arrangement.Score.Duration,
                Mapping = settings.Mapping.ToArray(), StoredSummary = arrangement.Summary, MelodyTrack = melodyTrack,
                Missing = arrangement.Missing, Arrangements = cache, ArrangementKey = desired
            };
            token.ThrowIfCancellationRequested();
            Commit(data with { Items = data.Items.Select(i => i.Id == id ? updated : i).ToArray() });
            return updated;
        }
    }

    public void SetSourceInstrument(string id, string? reference)
    {
        if (reference is not null) InstrumentCatalog.RequireAvailable(reference);
        lock (gate)
        {
            var item = Find(id);
            if (item.SourceInstrument == reference) return;
            var updated = item with { SourceInstrument = reference };
            Commit(data with { Items = data.Items.Select(i => i.Id == id ? updated : i).ToArray() });
        }
    }

    private LibraryItem Find(string id) => data.Items.FirstOrDefault(i => i.Id == id) ?? throw new InvalidDataException("谱子已不存在，请重新选择");

    public void Remove(string id, IReadOnlyList<string>? displayedOrder = null)
    {
        lock (gate)
        {
            Find(id);
            var remaining = data.Items.Where(i => i.Id != id).ToArray();
            string? selected = data.CurrentId;
            if (selected == id)
            {
                var order = displayedOrder?.ToList() ?? data.Items.Select(i => i.Id).ToList();
                int index = order.IndexOf(id);
                if (index >= 0) order.RemoveAt(index);
                selected = order.Count == 0 ? null : order[Math.Clamp(index, 0, order.Count - 1)];
                if (selected != null && !remaining.Any(i => i.Id == selected))
                    throw new InvalidOperationException("曲谱列表已更改，请重新选择");
            }
            Commit(data with { Items = remaining, CurrentId = selected });
        }
    }

    // Reopening a pinned share must change the edition even on a download cache hit.
    // Keep the stored original and apply any explicit source only to this interpretation.
    public LibraryItem ReopenDownload(string id, string? origin, string? target, string? mode, CancellationToken token)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            var item = Find(id);
            var settings = data.Settings.ForImport(origin ?? item.Original.InstrumentRef, target, mode);
            var updated = item with { SourceInstrument = origin };
            Commit(data with { CurrentId = id, Settings = settings, Items = data.Items.Select(i => i.Id == id ? updated : i).ToArray() });
            return Arranged(id, token);
        }
    }

    public void Select(string id)
    {
        lock (gate)
        {
            Find(id);
            if (data.CurrentId != id) Commit(data with { CurrentId = id });
        }
    }

    public void SetMode(string mode)
    {
        if (!Modes.Contains(mode)) throw new ArgumentException("未知播放模式");
        lock (gate) if (mode != data.Mode) Commit(data with { Mode = mode });
    }

    public void SetSettings(PlayerSettings settings)
    {
        settings.Validate();
        lock (gate) Commit(data with { Settings = settings with { Mapping = settings.Mapping.ToArray() } });
    }

    private void Commit(LibraryData updated)
    {
        // Coordinate native app instances. Detect edits made since this library was opened.
        using var writeLock = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1,
            FileOptions.DeleteOnClose);
        byte[]? currentHash = null;
        if (File.Exists(path))
        {
            using var current = File.OpenRead(path);
            currentHash = SHA256.HashData(current);
        }
        if (!(lastHash ?? []).SequenceEqual(currentHash ?? [])) throw new IOException("谱库已被另一个程序修改，请重新打开后再试");
        if (data.Version == 1 && currentHash != null)
        {
            // The first write upgrades under the same exclusive lock. Failure to preserve
            // the complete settings, original scores and old arrangements aborts the write.
            var backup = path + ".v1.bak";
            if (File.Exists(backup))
            {
                using var prior = File.OpenRead(backup);
                if (!SHA256.HashData(prior).SequenceEqual(currentHash))
                    backup = path + "." + Guid.NewGuid().ToString("N") + ".v1.bak";
            }
            if (!File.Exists(backup)) File.Copy(path, backup, false);
        }
        updated = updated with { Version = 2 };
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] hash;
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                JsonSerializer.Serialize(stream, updated, JsonOptions);
                stream.Flush(true);
                stream.Position = 0;
                hash = SHA256.HashData(stream);
            }
            File.Move(temporary, path, overwrite: true);
            lastHash = hash;
            data = updated;
        }
        finally { File.Delete(temporary); }
    }
}

public sealed class PlaylistNavigator
{
    readonly List<string> bag = [];
    readonly List<string> history = [];
    public void Reset() { bag.Clear(); history.Clear(); }

    public string? Next(IReadOnlyList<string> ids, string? current, string mode, bool automatic = true)
    {
        if (ids.Count == 0) return null;
        int index = IndexOf(ids,current);
        if (index < 0) return ids[0];
        if (automatic && mode == "repeat_one") return current;
        string? next;
        if (mode == "random")
        {
            bag.RemoveAll(id => id == current || !ids.Contains(id));
            if (bag.Count == 0)
            {
                var others = ids.Where(id => id != current).ToArray();
                Random.Shared.Shuffle(others);
                bag.AddRange(others);
            }
            next = bag.Count == 0 ? current : bag[^1];
            if (bag.Count > 0) bag.RemoveAt(bag.Count - 1);
        }
        else next = index + 1 < ids.Count ? ids[index + 1] : mode == "order" ? null : ids[0];
        if (next is not null)
        {
            if (history.Count == 1000) history.RemoveAt(0);
            history.Add(ids[index]);
        }
        return next;
    }

    public string? Previous(IReadOnlyList<string> ids, string? current, string mode)
    {
        if (ids.Count == 0) return null;
        while (mode == "random" && history.Count > 0)
        {
            var previous = history[^1];
            history.RemoveAt(history.Count - 1);
            if (ids.Contains(previous)) return previous;
        }
        var index = IndexOf(ids,current);
        return index > 0 ? ids[index - 1] : mode == "order" ? ids[0] : ids[^1];
    }

    static int IndexOf(IReadOnlyList<string> ids, string? id)
    {
        for (int i = 0; i < ids.Count; i++) if (ids[i] == id) return i;
        return -1;
    }
}
