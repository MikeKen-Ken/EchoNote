using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Widget;
using Google.Android.Material.Dialog;
using Flora.Localization;
using ClipboardManager = Android.Content.ClipboardManager;
using Orientation = Android.Widget.Orientation;

namespace Flora.App.UI;

public sealed partial class CloudSyncActivity
{
    private void HandleScannedQr(string? decoded)
    {
        if (IsFinishing || IsDestroyed) return;
        if (!ConfigPairing.LooksLikePairingCode(decoded))
        {
            Toast.MakeText(this, L.T("未识别到拾声配对二维码，请重试或改用粘贴配对码"), ToastLength.Long)?.Show();
            return;
        }
        ShowPairingPinDialog(decoded!.Trim());
    }

    private void ShowPairingPinDialog(string code)
    {
        var wrap = new LinearLayout(this) { Orientation = Orientation.Vertical };
        wrap.SetPadding(Dp(20), Dp(12), Dp(20), Dp(4));

        var note = new TextView(this)
        {
            Text = L.T("已识别加密配对二维码，请输入电脑端显示的配对解锁码："),
            TextSize = 13f,
        };
        note.SetTextColor(new Color(ColorMuted));
        wrap.AddView(note);

        var pinBox = CreatePairingPinEditText(18f, topMarginDp: 10);
        wrap.AddView(pinBox);

        new MaterialAlertDialogBuilder(this)
            .SetTitle(L.T("输入配对解锁码"))!
            .SetView(wrap)!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .SetPositiveButton(L.T("解密并导入"), (_, _) => _ = TryImportPairingAsync(code, pinBox.Text ?? ""))!
            .Show();
    }

    private void ShowPastePairingDialog()
    {
        var wrap = new LinearLayout(this) { Orientation = Orientation.Vertical };
        wrap.SetPadding(Dp(20), Dp(12), Dp(20), Dp(4));

        var clip = (GetSystemService(ClipboardService) as ClipboardManager)?.PrimaryClip?.GetItemAt(0)?.Text?.Trim();
        var prefill = ConfigPairing.LooksLikePairingCode(clip) ? clip : "";

        var codeBox = new EditText(this)
        {
            Text = prefill,
            Hint = L.T("先在电脑端点击「复制加密配对码」，再粘贴到这里"),
            TextSize = 13f,
            Gravity = GravityFlags.Top | GravityFlags.Start,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        codeBox.SetMinLines(3);
        codeBox.SetMaxLines(5);
        codeBox.SetTextColor(new Color(ColorInk));
        codeBox.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        codeBox.Background = LiveNotesViewBuilder.MakeRounded(ColorGround, Dp(10));
        wrap.AddView(codeBox);

        var pinLabel = new TextView(this)
        {
            Text = L.T("输入电脑端显示的配对解锁码"),
            TextSize = 12.5f,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = Dp(10),
            },
        };
        pinLabel.SetTextColor(new Color(ColorMuted));
        wrap.AddView(pinLabel);

        var pinBox = CreatePairingPinEditText(15f, topMarginDp: 6);
        wrap.AddView(pinBox);

        new MaterialAlertDialogBuilder(this)
            .SetTitle(L.T("粘贴加密配对码"))!
            .SetView(wrap)!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .SetPositiveButton(L.T("解密并导入"), (_, _) => _ = TryImportPairingAsync(codeBox.Text ?? "", pinBox.Text ?? ""))!
            .Show();

        if (!string.IsNullOrEmpty(prefill)) pinBox.RequestFocus();
    }

    private EditText CreatePairingPinEditText(float textSizeSp, int topMarginDp)
    {
        var pinBox = new EditText(this)
        {
            Hint = "XXXX-XXXX-XXXX",
            TextSize = textSizeSp,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = Dp(topMarginDp),
            },
        };
        pinBox.SetSingleLine(true);
        pinBox.InputType = InputTypes.ClassText | InputTypes.TextFlagCapCharacters | InputTypes.TextVariationVisiblePassword;
        pinBox.SetTextColor(new Color(ColorInk));
        pinBox.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        pinBox.Background = LiveNotesViewBuilder.MakeRounded(ColorGround, Dp(10));
        return pinBox;
    }

    private async Task TryImportPairingAsync(string code, string pin)
    {
        var rawPin = (pin ?? "").Trim();
        var normalizedPin = ConfigPairing.NormalizePin(pin);
        ShowFeedback(L.T("正在解密配对配置…"), ColorMuted);
        var payload = await Task.Run(() =>
            ConfigPairing.Decode(code, normalizedPin)
            ?? (rawPin.Length >= 4 && !string.Equals(rawPin, normalizedPin, StringComparison.Ordinal)
                ? ConfigPairing.Decode(code, rawPin)
                : null));
        if (IsFinishing || IsDestroyed) return;
        if (payload == null)
        {
            ShowFeedback(L.T("配对码或解锁码不正确，请检查后重试"), ColorWarn);
            Toast.MakeText(this, L.T("配对码或解锁码不正确，请检查后重试"), ToastLength.Long)?.Show();
            return;
        }

        var (syncOk, aiOk) = ConfigPairing.Apply(payload, Model.Settings, Model.Ai);
        LoadFromSettings();
        RefreshStatus();

        var imported = new List<string>();
        if (syncOk) imported.Add(L.T("云同步"));
        if (aiOk) imported.Add(L.T("AI 服务"));
        var summary = string.Join(" + ", imported);
        ShowFeedback(L.F("已导入：{0}，正在验证连接…", summary), ColorOnAir);
        Toast.MakeText(this, L.F("已成功导入：{0}", summary), ToastLength.Long)?.Show();

        if (aiOk) _ = Model.Ai.Check();
        if (syncOk) _ = RunSyncAsync();
    }
}
