using System.ComponentModel;
using Avalonia;
using Avalonia.Data;
using Avalonia.Markup.Xaml;
using Flora.Localization;

namespace Flora.Mac;

/// `{l:Loc 文案}` in XAML: the text in the interface language, updated when it changes.
public sealed class LocExtension : MarkupExtension
{
    public LocExtension() { }
    public LocExtension(string key) => Key = key;

    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding(nameof(UiText.Value)) { Source = new UiText(() => L.T(Key)), Mode = BindingMode.OneWay };
}

/// A piece of interface text that follows the interface language. Held weakly by the language
/// switch: views re-set their texts on every render, and old ones must be free to go.
public sealed class UiText : INotifyPropertyChanged
{
    private readonly Func<string> read;
    public string Value => read();
    public event PropertyChangedEventHandler? PropertyChanged;

    private static readonly List<WeakReference<UiText>> Live = [];

    static UiText() => L.Changed += Refresh;

    public UiText(Func<string> expression)
    {
        read = L.Capture(expression);
        lock (Live)
        {
            if (Live.Count > 256 && Live.Count % 256 == 0) Live.RemoveAll(w => !w.TryGetTarget(out _));
            Live.Add(new WeakReference<UiText>(this));
        }
    }

    private static void Refresh()
    {
        List<UiText> alive = [];
        lock (Live)
        {
            Live.RemoveAll(w => !w.TryGetTarget(out _));
            foreach (var w in Live)
                if (w.TryGetTarget(out var t)) alive.Add(t);
        }
        foreach (var t in alive) t.PropertyChanged?.Invoke(t, new PropertyChangedEventArgs(nameof(Value)));
    }

    /// Binds a property of `target` to text in the interface language.
    public static void Set(AvaloniaObject target, AvaloniaProperty property, Func<string> expression) =>
        target.Bind(property, new Binding(nameof(Value)) { Source = new UiText(expression), Mode = BindingMode.OneWay });

    public static T Bind<T>(T target, params (AvaloniaProperty Property, Func<string> Expression)[] messages) where T : AvaloniaObject
    {
        foreach (var (property, expression) in messages) Set(target, property, expression);
        return target;
    }
}
