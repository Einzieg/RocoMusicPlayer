using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RocoPlayer.Music;

public sealed record InstrumentKey(string Id, int Pitch, string Key, int Digit, int Octave, string Evidence);
public sealed record InstrumentProfile(string Id, string Revision, string Name, int Tonic, bool Verified,
    string? Voice, string Trigger, int? Polyphony, string[] Rows, InstrumentKey[] Keys)
{
    [JsonIgnore] public string Ref => $"{Id}@{Revision}";
    [JsonIgnore] public string Label => Verified ? Name : $"{Name}（实验）";
    [JsonIgnore] public bool CanPerform => Verified && (Ref, Trigger, Voice) is
        (InstrumentCatalog.Default, "strike", "handpan-v2") or
        (InstrumentCatalog.TiandianRef, "sustain", "tiandian-v1");
    public override string ToString() => Label;

    internal Binding[] DefaultMapping() => Keys.OrderBy(k => k.Pitch).Select(k => new Binding(k.Pitch, k.Key)).ToArray();

    internal void Validate()
    {
        static bool ValidId(string value) => value is not null && Regex.IsMatch(value, "^[a-z0-9][a-z0-9-]{0,31}$");
        if (!ValidId(Id) || !ValidId(Revision) || string.IsNullOrWhiteSpace(Name) || Tonic is < 0 or > 127 ||
            Voice is not (null or "handpan-v2" or "tiandian-v1") || Trigger is not ("strike" or "sustain" or "unknown") ||
            Verified && Trigger == "unknown" || Keys is not { Length: > 0 } || Rows is not { Length: > 0 } ||
            Rows.Any(r => string.IsNullOrEmpty(r) || !Regex.IsMatch(r, "^[A-Z0-9]+$")) ||
            Polyphony is < 1 || Polyphony > Keys.Length ||
            Keys.Any(k => k is null || !ValidId(k.Id) || k.Pitch is < 0 or > 127 || k.Digit is < 1 or > 7 ||
                 k.Octave is < -1 or > 1 || k.Key is not { Length: 1 } ||
                 k.Evidence is not ("inferred" or "measured") || Verified && k.Evidence != "measured") ||
            Keys.Select(k => k.Key).Distinct().Count() != Keys.Length ||
            Keys.Select(k => k.Id).Distinct().Count() != Keys.Length ||
            Keys.Select(k => k.Pitch).Distinct().Count() != Keys.Length ||
            Keys.Select(k => (k.Digit, k.Octave)).Distinct().Count() != Keys.Length ||
            !string.Concat(Rows).Order().SequenceEqual(Keys.Select(k => k.Key[0]).Order()))
            throw new InvalidDataException("内置乐器定义无效，请检查资源版本。");
    }
}

public static class InstrumentCatalog
{
    private sealed record Catalog(int Schema, InstrumentProfile[] Profiles);
    public const string Default = "handpan@1";
    public const string TiandianRef = "tiandian@1";
    private static readonly IReadOnlyDictionary<string, InstrumentProfile> Registered = Read();
    public static bool PreviewEnabled => string.Equals(Environment.GetEnvironmentVariable("ROCOMUSIC_INSTRUMENT_PREVIEW"),
        "true", StringComparison.OrdinalIgnoreCase);
    public static InstrumentProfile Handpan => Get(Default);
    public static InstrumentProfile Tiandian => Get(TiandianRef);
    // Retain preview-1 for old documents, without listing it as another instrument.
    public static IEnumerable<InstrumentProfile> Available => [Handpan, Tiandian];

    private static Dictionary<string, InstrumentProfile> Read()
    {
        using var stream = typeof(InstrumentCatalog).Assembly.GetManifestResourceStream("RocoPlayer.Instruments.json")
            ?? throw new InvalidDataException("缺少乐器定义。");
        var raw = JsonSerializer.Deserialize<Catalog>(stream, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        });
        if (raw is not { Schema: 1 } || raw.Profiles is not { Length: > 0 })
            throw new InvalidDataException("乐器目录版本不兼容。");
        foreach (var profile in raw.Profiles) profile.Validate();
        var profiles = raw.Profiles.ToDictionary(p => p.Ref, StringComparer.Ordinal);
        if (!profiles.TryGetValue(Default, out var standard) || !standard.CanPerform)
            throw new InvalidDataException("缺少标准手碟配置。");
        return profiles;
    }

    // External documents identify a bundled revision. They cannot supply bindings or output policies.
    public static InstrumentProfile Get(string reference) =>
        !string.IsNullOrEmpty(reference) && Registered.TryGetValue(reference, out var p) ? p :
        throw new InvalidDataException("无法识别乐器版本，请更新软件后再打开。");

    public static InstrumentProfile RequireAvailable(string reference)
    {
        var p = Get(reference);
        if (!p.Verified && !PreviewEnabled) throw new InvalidDataException("此乐器还在校准中。原谱已保留。");
        return p;
    }

    public static void RequireOutput(string reference)
    {
        if (!Get(reference).CanPerform)
            throw new InvalidOperationException("此乐器尚未校准，仅支持离线预览，不能向游戏发送按键。");
    }

    public static string ModeLabel(string mode) => mode switch
    {
        "pitch" => "保留音高",
        "notation" => "保留简谱",
        "smart" => "智能适配",
        _ => throw new InvalidDataException("无法识别乐器编配方案。")
    };
}

public sealed record InstrumentPreset(IReadOnlyList<Binding> Mapping, double Hold, int Octave, string Conversion);
public sealed partial record PlayerSettings
{
    public string Instrument { get; init; } = InstrumentCatalog.Default;
    public string Conversion { get; init; } = "smart";
    public IReadOnlyDictionary<string, InstrumentPreset> Presets { get; init; } = new Dictionary<string, InstrumentPreset>();
    [JsonIgnore] public InstrumentProfile Profile => InstrumentCatalog.Get(Instrument);
    [JsonIgnore] public bool LocalTuning => !Mapping.Select(b => b.Pitch).Order().SequenceEqual(Profile.Keys.Select(k => k.Pitch).Order());

    public PlayerSettings SwitchTo(string reference)
    {
        var next = InstrumentCatalog.RequireAvailable(reference);
        if (reference == Instrument) return this;
        var store = Presets.ToDictionary(p => p.Key, p => p.Value);
        store[Instrument] = new(Mapping.ToArray(), Hold, Octave, Conversion);
        var saved = store.GetValueOrDefault(reference) ?? new(next.DefaultMapping(), 60, next.Tonic / 12 - 1,
            next.Ref == InstrumentCatalog.Default ? "smart" : "pitch");
        store.Remove(reference);
        var result = this with
        {
            Instrument = reference,
            Mapping = saved.Mapping.ToArray(),
            Hold = saved.Hold,
            Octave = saved.Octave,
            Conversion = saved.Conversion,
            Presets = store
        };
        result.Validate();
        return result;
    }

    // A tagged exchange file has already been converted. Untagged imports have
    // no known source even if the last song used a relative interpretation.
    internal PlayerSettings ForImport(string? source, string? target, string? conversion)
    {
        if (source is not null) InstrumentCatalog.RequireAvailable(source);
        var next = (target ?? source) is string selected ? SwitchTo(selected) : this;
        InstrumentCatalog.RequireAvailable(next.Instrument);
        if (conversion is null && (target is not null || source is not null || next.Instrument != InstrumentCatalog.Default ||
                                   next.Conversion == "notation"))
            conversion = "pitch";
        if (conversion is null) return next;
        InstrumentCatalog.ModeLabel(conversion);
        if (conversion == "notation" && (source is null || source == next.Instrument))
            throw new InvalidDataException("保留简谱需要明确的原谱乐器和另一件目标乐器。");
        return next with { Conversion = conversion };
    }

    internal static void ValidatePreset(InstrumentProfile profile, InstrumentPreset preset)
    {
        if (preset is null || !double.IsFinite(preset.Hold) || preset.Hold is < 10 or > 150 || preset.Octave is < 0 or > 8)
            throw new InvalidDataException("乐器设置超出范围。");
        InstrumentCatalog.ModeLabel(preset.Conversion);
        var n = profile.Keys.Length;
        if (preset.Mapping is null || preset.Mapping.Count != n || preset.Mapping.Any(b => b is null || b.Pitch is < 0 or > 127 ||
                b.Key is null || !Regex.IsMatch(b.Key.Trim(), "^[a-zA-Z0-9]$")) ||
            preset.Mapping.Select(b => b.Pitch).Distinct().Count() != n ||
            preset.Mapping.Select(b => b.Key.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != n)
            throw new InvalidDataException($"请为{profile.Name}配置 {n} 个互不重复的音高及字母或数字键");
    }
}
