namespace RocoPlayer.Music;

internal static partial class Arrangement
{
    // Strict conversions are all-or-nothing. The UI may inspect the unchanged source and locate
    // gaps, but can never export or play that inspection as if it were a complete arrangement.
    internal static Result ConvertInstrument(Score original, PlayerSettings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var target = settings.Profile;
        var keys = settings.Mapping.Select(b => b.Pitch).Order().ToArray();
        var name = $"{target.Label} · {InstrumentCatalog.ModeLabel(settings.Conversion)}";
        if (settings.Conversion == "smart") return FitEnsemble(original, keys, name, token);

        var source = original.InstrumentRef is null ? null : InstrumentCatalog.Get(original.InstrumentRef);
        var mapped = new List<Note>(original.Notes.Count);
        var missing = new List<int>();
        HashSet<int> shifts = [];
        var marks = target.Keys.OrderBy(k => k.Pitch).Zip(keys, (k, p) => (k, p))
            .ToDictionary(row => (row.k.Digit, row.k.Octave), row => row.p);
        var degrees = source?.Keys.ToDictionary(k => k.Pitch);
        for (int i = 0; i < original.Notes.Count; i++)
        {
            if (i % 256 == 0) token.ThrowIfCancellationRequested();
            var n = original.Notes[i];
            int pitch = n.Pitch;
            bool ok = settings.Conversion == "pitch" ? Array.BinarySearch(keys, pitch) >= 0 :
                degrees != null && degrees.TryGetValue(n.Pitch, out var degree) &&
                marks.TryGetValue((degree.Digit, degree.Octave), out pitch);
            if (!ok) { missing.Add(i); continue; }
            shifts.Add(pitch - n.Pitch);
            mapped.Add(n with { Pitch = pitch });
        }
        if (missing.Count > 0)
        {
            var first = original.Notes[missing[0]];
            string reason = settings.Conversion == "notation" && source == null
                ? "请先在谱库确认原谱乐器"
                : $"缺 {missing.Count} 音，首处 {first.Start:0.###} 秒 · {ScoreIO.PitchName(first.Pitch)}";
            return new(original, $"{name} · {reason}，保留原稿", null, missing.ToArray());
        }
        var shiftInfo = shifts.Count == 1 ? $"移调 {shifts.Single():+0;-0;0} 半音" : "按数字与八度点逐音映射";
        return new(original with { Notes = mapped }, $"{name} · {shiftInfo} · {mapped.Count} 音", null);
    }

    private static Result FitEnsemble(Score original, int[] keys, string name, CancellationToken token)
    {
        var all = original.Notes.ToList();
        int shift = all.All(n => Array.BinarySearch(keys, n.Pitch) >= 0)
            ? 0 : BestShifts(all, keys, 48).First();
        var result = new List<Note>(all.Count);
        int folded = 0, replaced = 0;
        foreach (var track in all.GroupBy(n => n.Track))
        {
            token.ThrowIfCancellationRequested();
            var notes = track.OrderBy(n => n.Start).ThenByDescending(n => n.Pitch).ToList();
            var pitches = shift == 0 && notes.All(n => Array.BinarySearch(keys, n.Pitch) >= 0)
                ? notes.Select(n => n.Pitch).ToArray() : FitPath(notes, keys, shift, null, token).Item2;
            var last = new Dictionary<int, int>();
            // Same-onset collisions are resolved in the same order as the web editor.
            foreach (var group in Enumerable.Range(0, notes.Count).GroupBy(i => notes[i].Start))
                foreach (int i in group.Reverse())
                {
                    var input = notes[i];
                    int pitch = pitches[i];
                    int delta = pitch - input.Pitch - shift;
                    if (delta % 12 != 0) replaced++;
                    else if (delta != 0) folded++;
                    if (last.TryGetValue(pitch, out int at))
                    {
                        var previous = result[at];
                        if (Math.Abs(previous.Start - input.Start) < .000001) continue;
                        if (previous.Start + previous.Duration > input.Start)
                            result[at] = previous with { Duration = input.Start - previous.Start };
                    }
                    last[pitch] = result.Count;
                    result.Add(input with { Pitch = pitch });
                }
        }
        var score = original with { Notes = result.OrderBy(n => n.Start).ThenByDescending(n => n.Pitch).ToArray() };
        return new(score, $"{name} · 移调 {shift:+0;-0;0} 半音 · 折八度 {folded} · 替音 {replaced} · 合并 {all.Count - result.Count}", null);
    }
}
