using System.Windows;
using System.Windows.Controls;
using RocoPlayer.Music;

namespace RocoPlayer;

public partial class MainWindow
{
    private static readonly string[] ConversionIds = ["pitch", "notation", "smart"];
    private bool selectingInstrument;
    private int nextMissing;

    private void SyncInstrument()
    {
        selectingInstrument = true;
        try
        {
            var s = library.Settings;
            var profile = s.Profile;
            bool enabled = InstrumentCatalog.PreviewEnabled;
            var list = InstrumentCatalog.Available.ToList();
            // With the flag off a previously saved preview remains visible, but inert.
            if (!list.Contains(profile)) list.Add(profile);
            InstrumentBar.Visibility = enabled || !profile.Verified ? Visibility.Visible : Visibility.Collapsed;
            TargetInstrument.ItemsSource = list;
            TargetInstrument.SelectedItem = profile;
            ArrangementMode.ItemsSource = ConversionIds.Select(InstrumentCatalog.ModeLabel).ToArray();
            ArrangementMode.SelectedIndex = Array.IndexOf(ConversionIds, s.Conversion);
            var known = detail?.SourceInstrument ?? detail?.Original.InstrumentRef;
            SourceInstrument.ItemsSource = new[] { "来源未指定" }.Concat(list.Select(p => "原谱 · " + p.Name)).ToArray();
            SourceInstrument.SelectedIndex = known == null ? 0 : list.FindIndex(p => p.Ref == known) + 1;
            SourceInstrument.IsEnabled = enabled && detail != null;
            ArrangementMode.IsEnabled = enabled;
            nextMissing = 0;
            MissingPitch.Visibility = detail?.Missing.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            MissingPitch.Content = $"定位缺音 · {detail?.Missing.Length}";
            var hint = profile.CanPerform ? "" : "仅离线预览 · 手碟音色参考，按音符时值模拟松键。";
            var description = detail?.Summary.Replace(profile.Label + " · " + InstrumentCatalog.ModeLabel(s.Conversion) + " · ", "");
            InstrumentNotice.Text = string.Join("  ", new[] { hint, description }.Where(t => !string.IsNullOrEmpty(t)));
            NoteRoll.MinHeight = profile.Keys.Length * 11;
            if (!enabled && !profile.Verified) InstrumentNotice.Text = "当前未开放实验乐器。可查看原稿或切换回手碟。";
            ArrangedVersion.Content = $"{profile.Keys.Length} 键谱";
            ExportButton.Content = !enabled && profile.CanPerform ? "导出九键 MIDI" : "导出编配 MIDI";
            MappingTitle.Text = $"{profile.Label} · {profile.Keys.Length} 键映射" + (s.LocalTuning ? " · 本地调音" : "");
            CalibrationButton.Content = $"实测{profile.Name}音高…";
            CalibrationButton.IsEnabled = profile.CanPerform;
            SilentPreview.IsEnabled = profile.CanPerform;
            SilentPreview.Content = profile.CanPerform ? "无按键预览" : "仅离线模拟（不发送按键）";
            Hold.IsEnabled = profile.CanPerform;
        }
        finally { selectingInstrument = false; }
    }

    private async void InstrumentChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || selectingInstrument || closing || job != null || switching) return;
        if (TargetInstrument.SelectedItem is not InstrumentProfile next || ArrangementMode.SelectedIndex < 0) return;
        var mode = ConversionIds[ArrangementMode.SelectedIndex];
        var origin = SourceInstrument.SelectedIndex - 1;
        var id = detail?.Id;
        string? source = origin >= 0 ? ((InstrumentProfile)TargetInstrument.Items[origin]).Ref : null;
        double at = Seek.Value;
        switching = true;
        UpdateTransport();
        try
        {
            await GuardAsync(async () =>
            {
                await StopAllAsync();
                if (closing) return;
                var settings = library.Settings;
                if (sender == SourceInstrument && id != null)
                {
                    library.SetSourceInstrument(id, source);
                    source ??= detail?.Original.InstrumentRef;
                    if (source is null && settings.Conversion == "notation") settings = settings with { Conversion = "pitch" };
                }
                if (next.Ref != settings.Instrument)
                {
                    settings = settings.SwitchTo(next.Ref);
                    // Unlabelled MIDI stays at its absolute pitches. For labelled works,
                    // prefer preserving notation only if every mark exists on the target.
                    var original = source is null ? null : InstrumentCatalog.Get(source);
                    bool covered = original is not null && original.Ref != next.Ref &&
                        original.Keys.All(k => next.Keys.Any(n => n.Digit == k.Digit && n.Octave == k.Octave));
                    settings = settings with { Conversion = covered ? "notation" : "pitch" };
                }
                else if (sender == ArrangementMode) settings = settings with { Conversion = mode };
                library.SetSettings(settings);
                LoadSettings();
                if (id != null)
                {
                    Status.Text = "正在检查编配…";
                    await Task.Run(() => library.Arranged(id));
                }
                ArrangedVersion.IsChecked = true;
                RefreshLibrary();
                SetCursor(Math.Min(at, Seek.Maximum));
                Status.Text = settings.Profile.CanPerform ? "已切换乐器和编配" : "仅预览，不会向游戏发送按键";
            });
        }
        finally
        {
            switching = false;
            SyncInstrument();
            UpdateTransport();
        }
    }

    private void LocateMissing(object sender, RoutedEventArgs e)
    {
        if (detail is null || detail.Missing.Length == 0 || Busy) return;
        StopAudition();
        int index = nextMissing++ % detail.Missing.Length;
        var note = detail.Original.Notes[detail.Missing[index]];
        OriginalVersion.IsChecked = true;
        SetCursor(note.Start);
        Status.Text = $"缺音 {index + 1}/{detail.Missing.Length} · {ScoreIO.PitchName(note.Pitch)} · {note.Start:0.###} 秒";
    }
}
