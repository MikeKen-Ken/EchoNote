using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Flora.Localization;

namespace Flora.Mac;

/// One transcript line as the windows show it.
public sealed class LineVM : INotifyPropertyChanged
{
    public string Id { get; }
    public double T { get; }
    private readonly string clockTime;
    private readonly string audioTime;
    /// Shows relative audio offset (mm:ss) when local audio replay is available so clicking a line
    /// matches the bottom player clock; otherwise shows the wall-clock time (HH:mm) it was said.
    public string Time => canReplay ? audioTime : clockTime;
    private bool isMe;
    public bool IsMe
    {
        get => isMe;
        private set
        {
            Set(ref isMe, value);
            OnPropertyChanged(nameof(Renamable));
        }
    }
    private string src = "";
    private string? dst;
    private string who = L.T("发言人");
    private IBrush whoBrush = Palette.Grey2;
    private string whoBadge = "?";
    private IBrush whoBadgeForeground = Palette.SpeakerBadgeForeground;

    /// The voice behind the line and its speaker number, once it has one: then the name can be changed.
    public int? Voice { get; private set; }
    private int? number;
    public int? Number
    {
        get => number;
        private set
        {
            Set(ref number, value);
            OnPropertyChanged(nameof(Renamable));
        }
    }
    public bool Renamable => !IsMe && Voice != null && number != null;
    public bool HasName { get; private set; }
    /// The underlying speaker name (without any "(发言人 N)" decoration), for pre-filling rename dialogs.
    public string? RawName { get; private set; }

    public string Src { get => src; set => Set(ref src, value); }
    private IReadOnlyList<LineFix>? fixes;
    /// Words the glossary corrected in Src.
    public IReadOnlyList<LineFix>? Fixes { get => fixes; set => Set(ref fixes, value); }
    private bool starred;
    public bool Starred
    {
        get => starred;
        set
        {
            if (starred == value) return;
            starred = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StarGlyph));
            OnPropertyChanged(nameof(StarBrush));
            OnPropertyChanged(nameof(StarBrushNight));
            OnPropertyChanged(nameof(StarOpacity));
        }
    }
    public string StarGlyph => starred ? "★" : "☆";
    public IBrush StarBrush => starred ? Palette.StarGold : Palette.ControlBorder;
    public IBrush StarBrushNight => starred ? Palette.StarGold : Palette.NightFaint;
    public double StarOpacity => 1.0;
    public string Who { get => who; set => Set(ref who, value); }
    public IBrush WhoBrush { get => whoBrush; set => Set(ref whoBrush, value); }
    public string WhoBadge { get => whoBadge; private set => Set(ref whoBadge, value); }
    public IBrush WhoBadgeForeground { get => whoBadgeForeground; private set => Set(ref whoBadgeForeground, value); }
    public string? Dst
    {
        get => dst;
        set
        {
            Set(ref dst, value);
            OnPropertyChanged(nameof(HasDst));
        }
    }
    public bool HasDst => !string.IsNullOrEmpty(dst);

    private bool isEditing;
    private string editSrc = "";
    private string editDst = "";

    public bool IsEditing
    {
        get => isEditing;
        set
        {
            if (isEditing == value) return;
            isEditing = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNotEditing));
        }
    }
    public bool IsNotEditing => !isEditing;
    public string EditSrc { get => editSrc; set => Set(ref editSrc, value); }
    public string EditDst { get => editDst; set => Set(ref editDst, value); }

    private bool canReplay;
    public bool CanReplay
    {
        get => canReplay;
        set
        {
            if (canReplay == value) return;
            canReplay = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Time));
            OnPropertyChanged(nameof(ReplayTip));
        }
    }
    public string ReplayTip => canReplay ? L.T("点击从此句原声回听") : L.T("点此从该句原声回听（开启本机录音留存后可用）");

    /// `start`: the meeting's start, so the line shows the real time it was said.
    public LineVM(TranscriptLine l, DateTime start)
    {
        Id = l.Id;
        T = l.T;
        clockTime = NotesPrompt.ClockAt(start.ToLocalTime(), l.T);
        audioTime = TranscriptExport.Clock(l.T);
        isMe = l.Speaker == "me";
        src = l.Src;
        dst = l.Dst;
        fixes = l.Fixes?.ToList();
        starred = l.Starred == true;
    }

    public void Update(TranscriptLine l, string? rawName, int? number, bool showDst = true,
        SpeakerDisplayMode displayMode = SpeakerDisplayMode.Name, string? shownDst = null, bool canReplay = false)
    {
        Src = l.Src;
        if (!SameFixes(fixes, l.Fixes)) Fixes = l.Fixes?.ToList();
        Starred = l.Starred == true;
        Dst = showDst ? shownDst ?? l.Dst : null;
        IsMe = l.Speaker == "me";
        // Speaker names and transcript text are user content. Only generated labels follow the UI.
        RawName = !string.IsNullOrWhiteSpace(rawName) ? rawName : null;
        HasName = RawName != null;
        Who = IsMe ? L.T("我") : number is { } speaker
            ? SpeakerLabels.Format(speaker, RawName, displayMode, num => L.F("发言人 {0}", num))
            : L.T("发言人");
        Voice = l.Voice;
        Number = number;
        WhoBrush = IsMe ? Palette.Primary : number is { } n ? Palette.Speaker(n) : Voice is >= 0 and < int.MaxValue ? Palette.Speaker(Voice.Value + 1) : Palette.Grey2;
        WhoBadge = IsMe ? L.T("我")[..1] : number is { } spk ? spk.ToString() : Voice is >= 0 and < int.MaxValue ? ClusterCode(Voice.Value) : "?";
        WhoBadgeForeground = Palette.SpeakerBadgeForeground;
        CanReplay = canReplay;
    }

    private static string ClusterCode(int voice)
    {
        string code = "";
        do
        {
            code = (char)('A' + voice % 26) + code;
            voice = voice / 26 - 1;
        } while (voice >= 0);
        return code;
    }

    private static bool SameFixes(IReadOnlyList<LineFix>? a, IReadOnlyList<LineFix>? b) =>
        (a?.Count ?? 0) == (b?.Count ?? 0) && (a == null || a.Zip(b!).All(p => p.First.From == p.Second.From && p.First.To == p.Second.To));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
    }

    /// Brings `list` in step with a meeting (adds new lines, updates changed ones and every speaker
    /// label: a voice gets its number only after a few lines, and then its earlier lines show it too).
    /// `showDst`: false hides translations (the live panel with translation switched off).
    /// `shown`: the live panel's translations as on screen (see MeetingController.Shown).
    public static void Sync(ObservableCollection<LineVM> list, Session s, bool showDst = true,
        Func<string, string?>? shown = null, SpeakerDisplayMode displayMode = SpeakerDisplayMode.Name,
        bool canReplay = false)
    {
        var numbers = SpeakerLabels.Numbers(s);
        var names = SpeakerLabels.Names(s);
        var present = s.Lines.Select(l => l.Id).ToHashSet();
        for (var i = list.Count - 1; i >= 0; i--)
            if (!present.Contains(list[i].Id)) list.RemoveAt(i);
        var known = list.ToDictionary(v => v.Id);
        foreach (var l in s.Lines)
        {
            if (!known.TryGetValue(l.Id, out var vm))
            {
                vm = new LineVM(l, s.StartedAt);
                list.Add(vm);
            }
            var number = numbers.TryGetValue(l.Id, out var n) ? n : (int?)null;
            var rawName = number is { } speaker && names.TryGetValue(speaker, out var nm) ? nm : null;
            vm.Update(l, rawName, number, showDst, displayMode, shown?.Invoke(l.Id), canReplay);
        }
    }
}
