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

/// Mac-local 5-language fallback for Wave 3 keys pending Strings*.resx merge after parallel W3-M2 completes.
/// Delegates to L.T(key) first whenever a key exists in Strings*.resx.
public static class MacL10n
{
    private static readonly Dictionary<string, (string En, string ZhTw, string Ja, string Ko)> Fallback = new(StringComparer.Ordinal)
    {
        ["语音与词库"] = ("Speech & Glossary", "語音與詞庫", "音声と用語集", "음성 및 용어집"),
        ["集成与云同步"] = ("Integrations & Sync", "整合與雲端同步", "連携とクラウド同期", "연동 및 클라우드 동기화"),
        ["一键复制 Markdown 纪要"] = ("Copy Markdown Notes", "一鍵複製 Markdown 紀要", "Markdown 議事録をコピー", "Markdown 회의록 복사"),
        ["已复制 Markdown 纪要"] = ("Markdown notes copied", "已複製 Markdown 紀要", "Markdown 議事録をコピーしました", "Markdown 회의록이 복사되었습니다"),
        ["记住声纹（跨会议自动识别）"] = ("Remember voiceprint (auto-recognize across meetings)", "記住聲紋（跨會議自動識別）", "声紋を記憶（会議をまたいで自動認識）", "성문 기억(회의 간 자동 인식)"),
        ["命令面板"] = ("Command Palette", "命令面板", "コマンドパレット", "명령 팔레트"),
        ["搜索会议、设置或快捷操作…"] = ("Search meetings, settings, or actions…", "搜尋會議、設定或快捷操作…", "会議・設定・操作を検索…", "회의, 설정 또는 빠른 작업 검색…"),
        ["未找到匹配结果"] = ("No matching results", "未找到符合的結果", "一致する結果がありません", "일치하는 결과가 없습니다"),
        ["快捷操作"] = ("Quick Actions", "快捷操作", "クイック操作", "빠른 작업"),
        ["打开设置"] = ("Open Settings", "打開設定", "設定を開く", "설정 열기"),
        ["切换翻译字幕"] = ("Toggle Subtitle Translation", "切換翻譯字幕", "字幕翻訳を切り替え", "자막 번역 전환"),
        ["打开待办中心"] = ("Open Todo Center", "打開待辦中心", "Todo センターを開く", "할 일 센터 열기"),
        ["打开词库"] = ("Open Glossary", "打開詞庫", "用語集を開く", "용어집 열기"),
        ["打开纪要模板"] = ("Open Templates", "打開紀要範本", "テンプレートを開く", "템플릿 열기"),
        ["导入音视频"] = ("Import Audio / Video", "匯入音訊或影片", "音声・動画をインポート", "오디오/비디오 가져오기"),
        ["切换侧边栏"] = ("Toggle Sidebar", "切換側邊欄", "サイドバーを切り替え", "사이드바 전환"),
        ["展开/收起 AI 参谋"] = ("Toggle AI Coach", "展開/收起 AI 參謀", "AI コーチを切り替え", "AI 코치 전환"),
        ["快捷键"] = ("Keyboard Shortcuts", "快捷鍵", "ショートカット", "단축키"),
        ["我该怎么回答？"] = ("How should I reply?", "我該怎麼回答？", "どう返答すべきですか？", "어떻게 답변할까요?"),
        ["我方"] = ("Me", "我方", "自分", "나"),
        ["对方"] = ("Other", "對方", "相手", "상대방"),
        ["还没有项目分组"] = ("No project groups yet", "還沒有專案分組", "プロジェクトグループがまだありません", "아직 프로젝트 그룹이 없습니다"),
        ["实时面板内搜索逐字稿…"] = ("Search live transcript…", "搜尋即時逐字稿…", "ライブ文字起こしを検索…", "실시간 전사 검색…"),
        ["允许客户端 MCP 只读查询已授权的会议与项目记忆（不含客户名、微信与个人随手记）。"] = (
            "Allow MCP clients read-only access to authorized meetings and project memory (excludes customer names, WeChat, and scratchpad notes).",
            "允許用戶端 MCP 唯讀查詢已授權的會議與專案記憶（不含客戶名、微信與個人隨手記）。",
            "MCP クライアントに承認済みの会議とプロジェクト記憶の読み取り専用アクセスを許可します（顧客名・WeChat・個人メモは除外）。",
            "MCP 클라이언트에 승인된 회의 및 프로젝트 메모리 읽기 전용 액세스를 허용합니다(고객명, WeChat, 개인 메모 제외)."
        ),
        ["可在本机其他 AI 编程工具中通过 MCP 只读检索已授权会议。"] = (
            "Query authorized meetings read-only via MCP from local AI coding tools.",
            "可在本機其他 AI 程式設計工具中透過 MCP 唯讀檢索已授權會議。",
            "ローカルの AI 開発ツールから MCP 経由で承認済み会議を読み取り専用で検索できます。",
            "로컬 AI 코딩 도구에서 MCP를 통해 승인된 회의를 읽기 전용으로 조회할 수 있습니다."
        ),
        ["全部勾选"] = ("Select All", "全部勾選", "すべて選択", "모두 선택"),
        ["全部取消"] = ("Clear All", "全部取消", "すべて解除", "모두 해제"),
        ["已取消全部授权。"] = ("All authorizations revoked.", "已取消全部授權。", "すべての認可を取り消しました。", "모든 권한이 취소되었습니다."),
        ["已保存 MCP 授权。"] = ("MCP authorizations saved.", "已儲存 MCP 授權。", "MCP 認可を保存しました。", "MCP 권한이 저장되었습니다."),
        ["已复制 mcp.json 配置。"] = ("mcp.json configuration copied.", "已複製 mcp.json 設定。", "mcp.json 設定をコピーしました。", "mcp.json 설정이 복사되었습니다."),
        ["跳转"] = ("Jump", "跳轉", "移動", "이동"),
        ["正在听取新的内容…"] = ("Listening for new speech…", "正在聽取新的內容…", "新しい発話を聞いています…", "새 발화를 듣는 중…"),
        ["正在分析刚才的发言…"] = ("Analyzing recent speech…", "正在分析剛才的發言…", "直前の発話を分析しています…", "방금 발화를 분석하는 중…"),
        ["等待发言，听完一段后自动分析。"] = ("Waiting for speech; will analyze automatically.", "等待發言，聽完一段後自動分析。", "発話待機中。ひとまとまり後に自動分析します。", "발화를 기다리는 중이며, 한 단락 후 자동 분석합니다."),
        ["分析失败，请检查 AI 服务后重试。"] = ("Analysis failed. Check AI service and retry.", "分析失敗，請檢查 AI 服務後重試。", "分析に失敗しました。AI サービスを確認して再試行してください。", "분석에 실패했습니다. AI 서비스를 확인한 후 다시 시도하세요."),
        ["开启 AI 参谋后，将实时提炼重点、建议答复并提醒风险。"] = (
            "Enable AI Coach for live focus points, reply suggestions, and risk alerts.",
            "開啟 AI 參謀後，將即時提煉重點、建議答覆並提醒風險。",
            "AI コーチを有効にすると、リアルタイムで要点・返答提案・リスクを表示します。",
            "AI 코치를 켜면 실시간으로 핵심 요약, 답변 제안, 리스크 알림을 제공합니다."
        ),
        ["暂未开启"] = ("Off", "暫未開啟", "オフ", "꺼짐"),
        ["同时收听我的麦克风"] = ("Include my microphone", "同時收聽我的麥克風", "自分のマイクも含める", "내 마이크도 포함"),
        ["以后自动开启"] = ("Auto-enable next time", "以後自動開啟", "次回から自動で有効化", "다음부터 자동 켜기"),
        ["快捷键一览"] = ("Shortcuts", "快捷鍵一覽", "ショートカット一覧", "단축키 목록"),
        ["搜索：⌘F · 侧边栏/参谋：⌘B · 字号：⌘+/⌘-/⌘0 · 命令面板：⌘K · 复制 MD：⌘⇧C · 播放/暂停：Space · 快进/退：←/→"] = (
            "Search: ⌘F · Sidebar/Coach: ⌘B · Text Size: ⌘+/⌘-/⌘0 · Palette: ⌘K · Copy MD: ⌘⇧C · Play/Pause: Space · Seek: ←/→",
            "搜尋：⌘F · 側邊欄/參謀：⌘B · 字號：⌘+/⌘-/⌘0 · 命令面板：⌘K · 複製 MD：⌘⇧C · 播放/暫停：Space · 快進/退：←/→",
            "検索: ⌘F · サイドバー/コーチ: ⌘B · 文字サイズ: ⌘+/⌘-/⌘0 · パレット: ⌘K · MDコピー: ⌘⇧C · 再生/停止: Space · シーク: ←/→",
            "검색: ⌘F · 사이드바/코치: ⌘B · 글자 크기: ⌘+/⌘-/⌘0 · 팔레트: ⌘K · MD 복사: ⌘⇧C · 재생/일시정지: Space · 탐색: ←/→"
        ),
    };

    public static string T(string key)
    {
        var core = L.T(key);
        if (!string.Equals(core, key, StringComparison.Ordinal)) return core;
        if (!Fallback.TryGetValue(key, out var row)) return core;
        return L.Language switch
        {
            "zh-CN" => key,
            "zh-TW" => row.ZhTw,
            "ja" => row.Ja,
            "ko" => row.Ko,
            _ => row.En,
        };
    }

    public static string F(string key, params object?[] args) => string.Format(T(key), args);
}
