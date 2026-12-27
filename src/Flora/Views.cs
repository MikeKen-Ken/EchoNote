using Flora.Localization;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Flora.App;

/// ObservableCollection with batched Reset replacement to avoid thousands of CollectionChanged events
/// when switching to or heavily updating a long transcript.
public sealed class LineVMCollection : ObservableCollection<LineVM>
{
    private bool suppressNotification;

    public void ReplaceAll(IList<LineVM> next)
    {
        CheckReentrancy();
        suppressNotification = true;
        try
        {
            Items.Clear();
            for (var i = 0; i < next.Count; i++) Items.Add(next[i]);
        }
        finally
        {
            suppressNotification = false;
        }
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (!suppressNotification) base.OnCollectionChanged(e);
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (!suppressNotification) base.OnPropertyChanged(e);
    }
}

/// One transcript line as the windows show it.
public sealed class LineVM : INotifyPropertyChanged
{
    public string Id { get; }
    public double T { get; }
    private bool located;
    public bool Located { get => located; set => Set(ref located, value); }
    private bool playing;
    public bool Playing { get => playing; set => Set(ref playing, value); }
    private bool isEditing;
    public bool IsEditing { get => isEditing; set => Set(ref isEditing, value); }
    private string editDraft = "";
    public string EditDraft { get => editDraft; set => Set(ref editDraft, value); }
    private string editDstDraft = "";
    public string EditDstDraft { get => editDstDraft; set => Set(ref editDstDraft, value); }
    private bool showEditDst;
    public bool ShowEditDst
    {
        get => showEditDst;
        set
        {
            if (showEditDst == value) return;
            showEditDst = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EditDstVisibility));
        }
    }
    public Visibility EditDstVisibility => showEditDst ? Visibility.Visible : Visibility.Collapsed;
    public static int Locate(IList<LineVM> items, string? id)
    {
        int index = -1;
        for (int i = 0; i < items.Count; i++)
        {
            items[i].Located = items[i].Id == id;
            if (items[i].Located) index = i;
        }
        return index;
    }
    public static int MarkPlaying(IList<LineVM> items, string? id)
    {
        int index = -1;
        for (int i = 0; i < items.Count; i++)
        {
            var match = id != null && items[i].Id == id;
            items[i].Playing = match;
            if (match) index = i;
        }
        return index;
    }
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
    private Brush whoBrush = Theme.Grey2;
    private string whoBadge = "?";
    private Brush whoBadgeForeground = Theme.SpeakerBadgeForeground;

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
    public Brush StarBrush => starred ? Theme.StarGold : Theme.ControlBorder;
    public Brush StarBrushNight => starred ? Theme.StarGold : Theme.NightFaint;
    public double StarOpacity => 1.0;
    public string Who { get => who; set => Set(ref who, value); }
    public Brush WhoBrush { get => whoBrush; set => Set(ref whoBrush, value); }
    public string WhoBadge { get => whoBadge; private set => Set(ref whoBadge, value); }
    public Brush WhoBadgeForeground { get => whoBadgeForeground; private set => Set(ref whoBadgeForeground, value); }
    public string? Dst
    {
        get => dst;
        set
        {
            Set(ref dst, value);
            OnPropertyChanged(nameof(DstVisibility));
        }
    }
    public Visibility DstVisibility => string.IsNullOrEmpty(dst) ? Visibility.Collapsed : Visibility.Visible;

    private bool canReplay;
    public bool CanReplay
    {
        get => canReplay;
        set
        {
            if (canReplay == value) return;
            canReplay = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ReplayVisibility));
            OnPropertyChanged(nameof(Time));
        }
    }
    public Visibility ReplayVisibility => canReplay ? Visibility.Visible : Visibility.Collapsed;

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

    // Tentative letters describe a voice cluster, not a confirmed name or speaker number.
    internal static string Unconfirmed(TranscriptLine line)
    {
        if (line.Voice is not { } voice || voice < 0)
            return line.ViaMicrophone ? L.T("麦克风") : L.T("发言人");
        string code = "";
        do
        {
            code = (char)('A' + voice % 26) + code;
            voice = voice / 26 - 1;
        } while (voice >= 0);
        return L.F("待确认 {0}", code);
    }

    internal static bool IsProposed(Session session, TranscriptLine line, SpeakerDisplayMode mode) =>
        line.Speaker == "them" && line.Voice is { } voice && IsProposed(session, voice, mode);

    internal static bool IsProposed(Session session, int voice, SpeakerDisplayMode mode) =>
        mode != SpeakerDisplayMode.NumberOnly && session.VoiceNames?.ContainsKey(voice.ToString()) != true &&
        session.VoiceGuesses?.ContainsKey(voice.ToString()) == true;

    internal static string VoiceLabel(Session session, int voice, int number, string? name, SpeakerDisplayMode mode)
    {
        var label = SpeakerLabels.Format(number, name, mode, n => L.F("发言人 {0}", n));
        return IsProposed(session, voice, mode) ? L.F("{0}（待确认）", label) : label;
    }

    public void Update(TranscriptLine l, string? rawName, int? number, bool showDst = true,
        SpeakerDisplayMode displayMode = SpeakerDisplayMode.Name, string? shownDst = null, bool canReplay = false, bool proposed = false)
    {
        Src = l.Src;
        if (!SameFixes(fixes, l.Fixes)) Fixes = l.Fixes?.ToList();
        Starred = l.Starred == true;
        Dst = showDst ? shownDst ?? l.Dst : null;
        IsMe = l.Speaker == "me";
        // Speaker names and transcript text are user content. Only generated labels follow the UI.
        RawName = !string.IsNullOrWhiteSpace(rawName) ? rawName : null;
        HasName = RawName != null;
        var who = IsMe ? L.T("我") : number is { } speaker
            ? SpeakerLabels.Format(speaker, RawName, displayMode, num => L.F("发言人 {0}", num))
            : Unconfirmed(l);
        Who = proposed && HasName ? L.F("{0}（待确认）", who) : who;
        Voice = l.Voice;
        Number = number;
        WhoBrush = IsMe ? Theme.Primary : number is { } n ? Theme.Speaker(n) : Voice is >= 0 and < int.MaxValue ? Theme.Speaker(Voice.Value + 1) : Theme.Grey2;
        WhoBadge = IsMe ? L.T("我")[..1] : number is { } spk ? spk.ToString() : Voice is >= 0 and < int.MaxValue ? ClusterCode(Voice.Value) : "?";
        WhoBadgeForeground = Theme.SpeakerBadgeForeground;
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

        // Batch large loads / wholesale changes into a single Reset notification (avoids 5,000+ CollectionChanged events).
        if (list is LineVMCollection batch && (list.Count == 0 && s.Lines.Count > 0 || Math.Abs(s.Lines.Count - list.Count) > 32))
        {
            Dictionary<string, LineVM>? existing = null;
            if (list.Count > 0)
            {
                existing = new Dictionary<string, LineVM>(list.Count, StringComparer.Ordinal);
                for (var i = 0; i < list.Count; i++) existing[list[i].Id] = list[i];
            }
            var next = new List<LineVM>(s.Lines.Count);
            for (var i = 0; i < s.Lines.Count; i++)
            {
                var l = s.Lines[i];
                LineVM vm;
                if (existing != null && existing.TryGetValue(l.Id, out var prev))
                {
                    vm = prev.T == l.T ? prev : new LineVM(l, s.StartedAt)
                    {
                        Located = prev.Located,
                        Playing = prev.Playing,
                        IsEditing = prev.IsEditing,
                        EditDraft = prev.EditDraft,
                        EditDstDraft = prev.EditDstDraft,
                        ShowEditDst = prev.ShowEditDst,
                    };
                }
                else
                {
                    vm = new LineVM(l, s.StartedAt);
                }
                var number = numbers.TryGetValue(l.Id, out var n) ? n : (int?)null;
                var rawName = number is { } speaker && names.TryGetValue(speaker, out var nm) ? nm : null;
                vm.Update(l, rawName, number, showDst, displayMode, shown?.Invoke(l.Id), canReplay, IsProposed(s, l, displayMode));
                next.Add(vm);
            }
            batch.ReplaceAll(next);
            return;
        }

        var present = s.Lines.Select(l => l.Id).ToHashSet();
        for (var i = list.Count - 1; i >= 0; i--)
            if (!present.Contains(list[i].Id)) list.RemoveAt(i);
        var known = list.ToDictionary(v => v.Id);
        for (int i = 0; i < s.Lines.Count; i++)
        {
            var l = s.Lines[i];
            if (!known.TryGetValue(l.Id, out var vm))
            {
                vm = new LineVM(l, s.StartedAt);
                list.Insert(i, vm);
            }
            else
            {
                // Post-processing can insert a turn or move a boundary inside the transcript.
                if (list[i] != vm) list.Move(list.IndexOf(vm), i);
                if (vm.T != l.T)
                    list[i] = vm = new LineVM(l, s.StartedAt)
                    {
                        Located = vm.Located,
                        Playing = vm.Playing,
                        IsEditing = vm.IsEditing,
                        EditDraft = vm.EditDraft,
                        EditDstDraft = vm.EditDstDraft,
                        ShowEditDst = vm.ShowEditDst,
                    };
            }
            var number = numbers.TryGetValue(l.Id, out var n) ? n : (int?)null;
            var rawName = number is { } speaker && names.TryGetValue(speaker, out var nm) ? nm : null;
            vm.Update(l, rawName, number, showDst, displayMode, shown?.Invoke(l.Id), canReplay, IsProposed(s, l, displayMode));
        }
    }
}
