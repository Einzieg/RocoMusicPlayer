using System.Text.Json;
using NAudio.Wave;
using RocoPlayer.Music;

namespace RocoPlayer.Playback;

// Uses the same 24 kHz, mono recordings, phase-aligned sustain regions and
// release envelopes as the web player. Key remapping never retunes a recording.
internal sealed class TiandianPreview : ISampleProvider
{
    private const int Rate = 24000;
    private const int MaxVoices = 128;
    private sealed record Metadata(int Version, int SampleRate, double LeadSeconds, Dictionary<string, Sample> Notes);
    private sealed record Sample(int Pitch, double TapSeconds, double HoldSeconds, double Decay,
        int LoopStartFrame, int LoopEndFrame, double ReleaseSeconds, float[] Release);
    private sealed record Recording(Sample Info, float[] Tap, float[] Hold, int Lead);
    private readonly record struct Voice(long Start, long End, Recording Recording, double Step,
        double Held, bool Short, bool Loop);
    private static readonly Lazy<Recording[]> Bank = new(Load);
    private readonly Voice[] events;
    private readonly List<Voice> active = new(MaxVoices);
    private readonly HandpanCompressor compressor = new(Rate);
    private readonly CancellationToken cancellation;
    private readonly long frames;
    private long position;
    private int next;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
    public double EndPosition { get; }
    public double TotalDuration { get; }

    private static Stream Open(string name) =>
        typeof(TiandianPreview).Assembly.GetManifestResourceStream("RocoPlayer.Tiandian.v1." + name)
        ?? throw new InvalidDataException("缺少天钿音色文件 " + name);

    private static float[] ReadWave(string name, double seconds)
    {
        using var bytes = Open(name);
        using var wave = new WaveFileReader(bytes);
        var format = wave.WaveFormat;
        if (format.Encoding != WaveFormatEncoding.Pcm || format.BitsPerSample != 16 ||
            format.SampleRate != Rate || format.Channels != 1 || wave.SampleCount != Math.Round(seconds * Rate))
            throw new InvalidDataException("天钿录音格式或时长错误 " + name);
        var data = new float[checked((int)wave.SampleCount) + 1];
        var provider = wave.ToSampleProvider();
        for (int offset = 0; offset < data.Length - 1;)
        {
            var count = provider.Read(data, offset, data.Length - 1 - offset);
            if (count == 0) throw new EndOfStreamException("天钿录音不完整 " + name);
            offset += count;
        }
        return data;
    }

    private static Recording[] Load()
    {
        using var file = Open("json");
        var config = JsonSerializer.Deserialize<Metadata>(file, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (config is not { Version: 1, SampleRate: Rate } || config.Notes.Count != InstrumentCatalog.Tiandian.Keys.Length)
            throw new InvalidDataException("天钿音色版本不匹配");
        int lead = (int)Math.Round(config.LeadSeconds * Rate);
        return InstrumentCatalog.Tiandian.Keys.OrderBy(key => key.Pitch).Select(key =>
        {
            if (!config.Notes.TryGetValue(key.Key, out var sample) || sample.Pitch != key.Pitch ||
                sample.LoopStartFrame < lead || sample.LoopEndFrame <= sample.LoopStartFrame ||
                sample.LoopEndFrame >= sample.Decay * Rate || sample.Decay > sample.HoldSeconds ||
                sample.ReleaseSeconds <= 0 || sample.Release.Length < 2 || sample.Release[0] != 1 || sample.Release[^1] != 0)
                throw new InvalidDataException("天钿键位与音色不匹配 " + key.Key);
            return new Recording(sample, ReadWave($"tap.{key.Key}.wav", sample.TapSeconds),
                ReadWave($"hold.{key.Key}.wav", sample.HoldSeconds), lead);
        }).ToArray();
    }

    public TiandianPreview(Score score, double start, double? seconds, double speed, CancellationToken token = default)
    {
        if (!double.IsFinite(speed) || speed is < .25 or > 4) throw new ArgumentOutOfRangeException(nameof(speed));
        cancellation = token;
        token.ThrowIfCancellationRequested();
        score.Validate();
        var notes = new List<Voice>();
        double total = score.Duration;
        foreach (var note in score.Notes)
        {
            token.ThrowIfCancellationRequested();
            var rec = Bank.Value.MinBy(r => Math.Abs(r.Info.Pitch - note.Pitch))!;
            var info = rec.Info;
            double step = Math.Pow(2, (note.Pitch - info.Pitch) / 12d);
            double held = note.Duration / speed;
            bool tap = held <= .22;
            double length = tap ? Math.Min(8, (info.TapSeconds - (double)rec.Lead / Rate) / step) : held + info.ReleaseSeconds;
            bool loop = !tap && rec.Lead + length * step * Rate > (info.Decay - .1) * Rate;
            long onset = checked((long)Math.Round((note.Start - start) / speed * Rate));
            long end = onset + (long)Math.Ceiling(length * Rate);
            total = Math.Max(total, note.Start + length * speed);
            if (end > 0) notes.Add(new Voice(onset, end, rec, step, held * Rate, tap, loop));
        }
        TotalDuration = total;
        double time = AuditionPlayer.Clip(start / speed, seconds, total / speed);
        EndPosition = Math.Min(total, start + time * speed);
        frames = Math.Max(1, checked((long)Math.Round(time * Rate)));
        events = notes.Where(n => n.Start < frames).OrderBy(n => n.Start).ToArray();
    }

    public int Read(float[] buffer, int offset, int count)
    {
        cancellation.ThrowIfCancellationRequested();
        int size = (int)Math.Min(count / 2, frames - position);
        if (size == 0) return 0;
        Array.Clear(buffer, offset, size * 2);
        var end = position + size;
        active.RemoveAll(v => v.End <= position);
        foreach (var voice in active) Mix(voice, position, end, buffer, offset);
        while (next < events.Length && events[next].Start < end)
        {
            cancellation.ThrowIfCancellationRequested();
            var voice = events[next++];
            var begin = Math.Max(voice.Start, position);
            if (active.Count == MaxVoices) active.RemoveAll(v => v.End <= begin);
            if (active.Count == MaxVoices) continue;
            Mix(voice, begin, end, buffer, offset);
            active.Add(voice);
        }
        compressor.Process(buffer.AsSpan(offset, size * 2));
        position = end;
        return size * 2;
    }

    private void Mix(Voice voice, long begin, long end, float[] output, int offset)
    {
        var sample = voice.Recording;
        var info = sample.Info;
        var data = voice.Short ? sample.Tap : sample.Hold;
        int index = offset + (int)(begin - position) * 2;
        long stop = Math.Min(end, voice.End);
        for (long i = begin; i < stop; i++, index += 2)
        {
            long age = i - voice.Start;
            double phase = sample.Lead + age * voice.Step;
            if (voice.Loop && phase >= info.LoopEndFrame)
                phase = info.LoopStartFrame + (phase - info.LoopStartFrame) % (info.LoopEndFrame - info.LoopStartFrame);
            int frame = (int)phase;
            if (frame >= data.Length - 1) break;
            float value = data[frame] + (float)(phase - frame) * (data[frame + 1] - data[frame]);
            if (!voice.Short && age >= voice.Held)
            {
                var t = (age - voice.Held) * (info.Release.Length - 1) / (Rate * info.ReleaseSeconds);
                int j = (int)t;
                if (j >= info.Release.Length - 1) break;
                value *= info.Release[j] + (float)(t - j) * (info.Release[j + 1] - info.Release[j]);
            }
            output[index] += value;
            output[index+1] += value;
        }
    }
}
