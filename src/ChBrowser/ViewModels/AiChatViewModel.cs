using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using ChBrowser.Models;
using ChBrowser.Services.Agent;
using ChBrowser.Services.Llm;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChBrowser.ViewModels;

/// <summary>
/// AI チャットウィンドウ (<see cref="ChBrowser.Views.AiChatWindow"/>) の ViewModel。
/// 3 レイヤーエージェント (<see cref="NewAgentEngine"/>: Strategist / Worker / ToolRuntime) を駆動する。
///
/// <para>表示は <see cref="IAgentHost"/> 実装 (partial: <c>AiChatViewModel.AgentHost.cs</c>) 経由で
/// WebView2 シェル (ai-chat.html) へ。1 ターン = 1 バブル。会話 (Strategist の履歴) と finding は
/// エンジンインスタンス内でターンを跨いで保持される (= ウィンドウを閉じない限り維持)。</para>
///
/// <para>送信は <see cref="IAgentEngine.Submit"/> に渡すだけですぐ戻る。ターンの実行中でも送信でき、
/// そのときエンジンは実行中の作業をバックグラウンドに回して新しい発言を先に処理する。バックグラウンドの作業が
/// 終わるとエンジンが自分でターンを始める (= ユーザ発言なしでバブルが増える)。前のバブルで開いた区画は、
/// バブル確定後も更新され続けることがある。「停止」はターンとバックグラウンドの作業をすべて中断する。</para>
/// </summary>
public sealed partial class AiChatViewModel : ObservableObject
{
    /// <summary>markdown 再レンダの最小間隔 (ms)。host (AgentHost partial) が使用。</summary>
    private const long RenderThrottleMs = 80;

    private readonly LlmClient        _llmClient;
    /// <summary>セッション共有 archive (= ツール結果の原文置き場・finding の evidence 参照元)。</summary>
    private readonly ChatArchive      _archive = new();
    /// <summary>新エンジンに渡す共有ツール土台。<see cref="SwitchContext"/> で <see cref="AgentToolContext.Thread"/> を差し替える。</summary>
    private readonly AgentToolContext _agentCtx;
    private readonly IAgentEngine     _engine;
    /// <summary>スレッドにアタッチされたチャットなら ThreadToolset を保持。<see cref="SwitchContext"/> で差し替え可。</summary>
    private ThreadToolset?            _threadToolset;

    /// <summary>ウィンドウタイトルに出すスレタイトル。<see cref="SwitchContext"/> で更新可能。</summary>
    [ObservableProperty] private string _threadTitle = "";

    /// <summary>ヘッダ下に出す現在モードの説明文。<see cref="SwitchContext"/> で更新する。</summary>
    [ObservableProperty] private string _contextSubtitle = "";

    [ObservableProperty] private string _inputText = "";

    /// <summary>応答待ち / エラー等の一時ステータス。空ならステータス行は出さない。</summary>
    [ObservableProperty] private string _statusMessage = "";

    /// <summary>送信。ターンの実行中でも押せる (CanExecute は「入力が空でない」だけ)。</summary>
    public IRelayCommand SendCommand { get; }

    // ---- Window (WebView2 シェル) が購読する表示更新イベント (すべて UI スレッド上で発火) ----
    /// <summary>ユーザ発言を 1 件追加 (プレーンテキスト)。</summary>
    public event Action<string>? UserMessageAdded;
    /// <summary>イベント駆動の表示更新 (= ai-chat.html のセマンティックプロトコル: begin / seg / trunc /
    /// section / sectionDone / plan / summary / notice / error / end)。引数は JSON 化される匿名オブジェクト。
    /// 旧「全 HTML を innerHTML 置換」方式は廃止し、<see cref="ChBrowser.Services.Llm.TranscriptStreamer"/> 経由で
    /// 確定ブロックは凍結・末尾だけ更新する追記式に刷新した。</summary>
    public event Action<object>? AssistantEvent;

    /// <summary>AI 向けの板/スレ使い分け説明 (ユーザ編集)。文脈プリアンブルに注入する。空なら注入しない。</summary>
    private readonly string _aiBoardGuide;

    public AiChatViewModel(
        LlmClient      llmClient,
        string         threadTitle,
        ThreadToolset? threadToolset,
        AppConfig      config,
        string         aiBoardGuide = "")
    {
        _llmClient      = llmClient;
        _threadToolset  = threadToolset;
        _aiBoardGuide   = aiBoardGuide ?? "";
        ThreadTitle     = string.IsNullOrEmpty(threadTitle) ? "(スレッド指定なし)" : threadTitle;
        ContextSubtitle = ComputeContextSubtitle(threadToolset);

        // 共有ツール土台 + 新 3 レイヤーエンジン。会話/finding はエンジン内で永続 (D8)。
        _agentCtx = new AgentToolContext(_threadToolset, _archive);
        _engine   = new NewAgentEngine(
            host:               this,
            ctx:                _agentCtx,
            llm:                _llmClient,
            strategistSettings: LlmSettings.StrategistFromConfig(config),
            workerSettings:     LlmSettings.WorkerFromConfig(config),
            contextPreamble:    BuildAgentContextPreamble());

        SendCommand = new RelayCommand(Send, () => !string.IsNullOrWhiteSpace(InputText));

        // モデル未設定なら、送信前に気づけるよう最初に案内を出す (Strategist 設定 = 空なら LLM 連携にフォールバック)。
        var s = LlmSettings.StrategistFromConfig(config);
        if (string.IsNullOrWhiteSpace(s.ApiUrl) || string.IsNullOrWhiteSpace(s.Model))
            StatusMessage = "AI モデルが未設定です。設定 → LLM でプロファイル (API URL とモデル名) を登録し、設定 → AIチャット で使うプロファイルを選んでください。";
    }

    partial void OnInputTextChanged(string value) => SendCommand.NotifyCanExecuteChanged();

    // ---- 回答中のアンカー (>>N) ----

    /// <summary>スレを開いて指定のレスまでスクロールする処理 (host, directory, threadKey, レス番号)。MainViewModel が差し込む。</summary>
    public Func<string, string, string, long, Task>? OpenThreadAtPost { get; set; }

    /// <summary>回答中の <c>&gt;&gt;N</c> にマウスを乗せたときのポップアップ用に、レスを引く。
    /// 対象のスレは、このチャットに付いているスレ (無ければ Agent が最後に読んだスレ)。引けなければ null。</summary>
    public AnchorLookup? LookupAnchorPosts(IReadOnlyList<long> numbers)
        => _threadToolset?.LookupPostsForPopup(numbers);

    /// <summary>回答中の <c>&gt;&gt;N</c> のクリック: スレ表示でそのレスまでスクロールする (スレが閉じていれば開く)。
    /// 該当するレスが無ければ何もしない。</summary>
    public async Task JumpToAnchorPostAsync(long number)
    {
        var found = _threadToolset?.LookupPostsForPopup(new[] { number });
        if (found is null || found.Posts.Count == 0 || OpenThreadAtPost is null) return;
        await OpenThreadAtPost(found.Host, found.Directory, found.ThreadKey, number).ConfigureAwait(true);
    }

    /// <summary>このチャットの context を別スレに切り替える。会話 (Strategist の履歴) と archive は維持し、
    /// 共有ツール土台のスレッドだけ差し替える (= 「前の会話を引き継いで別スレ質問できる」UX)。
    /// MainViewModel が SelectedThreadTab 変化 / attached スレタブ closure を観測して呼ぶ。</summary>
    public void SwitchContext(ThreadToolset newToolset, string newThreadTitle)
    {
        _threadToolset   = newToolset;
        _agentCtx.Thread = newToolset;   // 新エンジンの ToolRuntime はここを動的参照する
        ThreadTitle      = string.IsNullOrEmpty(newThreadTitle) ? "(スレッド指定なし)" : newThreadTitle;
        ContextSubtitle  = ComputeContextSubtitle(newToolset);

        // 背景 (スレタイ・スレの状況・自分の書き込み) を新しいスレのもので作り直す
        _engine.UpdateContextPreamble(BuildAgentContextPreamble());

        StatusMessage = newToolset.HasAttached
            ? $"コンテキスト切替: 「{ThreadTitle}」にアタッチしました (これまでの会話は保持されています)"
            : "コンテキスト切替: スレッドに非アタッチになりました (横断ツールは引き続き使えます)";
    }

    /// <summary>ヘッダのサブタイトル文字列を toolset 状態から組み立てる。</summary>
    private static string ComputeContextSubtitle(ThreadToolset? toolset)
        => toolset is { HasAttached: true }
            ? "このスレッドを文脈に LLM と会話します (他スレも横断アクセス可)"
            : "スレッドに非アタッチ — 板やスレを横断して質問できます";

    /// <summary>新エンジン (Strategist / Worker) の system プロンプトの末尾に付ける背景 (= 対応掲示板・対象スレの状況・自分の書き込み)。
    /// スレの切り替え (<see cref="SwitchContext"/>) で作り直す。</summary>
    private string BuildAgentContextPreamble()
    {
        var attached = _threadToolset is { HasAttached: true };
        var sb = new StringBuilder();
        sb.Append("これは掲示板ブラウザ「ChBrowser」内蔵の AI です (5ch / したらば / まちBBS / エッヂ / reddit / 4chan / ふたば 等に対応)。");
        sb.Append(attached
            ? $"現在「{ThreadTitle}」というスレッドを文脈にしています。"
            : "特定スレッドには非アタッチです。");
        sb.Append("板やスレッドはツールで横断的に参照できます。");
        if (attached)
        {
            var t = _threadToolset!;
            sb.Append("\n\n# 対象スレの状況 (この会話にスレを付けた時点。スレ読み取りツールで thread_url を省略するとこのスレが対象)\n");
            sb.Append("- スレタイ: ").Append(t.ThreadTitle).Append('\n');
            sb.Append("- 板: ").Append(t.BoardName).Append('\n');
            sb.Append(t.BuildInitialStateSnapshot());
            var own = t.BuildOwnPostsWithRepliesSummary(repliesPerOwnLimit: 5, maxChars: 2000);
            if (own.Length > 0)
                sb.Append("\n# 自分の書き込みと、それへの返信\n").Append(own);
        }
        if (!string.IsNullOrWhiteSpace(_aiBoardGuide))
        {
            sb.Append("\n\n# 板/スレの使い分け (ユーザ提供メモ)\n");
            sb.Append("関連スレを探すときの板選びにこのメモを優先的に参考にすること。板名は list_boards (したらば / reddit は search_boards) で実 URL に解決する。\n");
            sb.Append(_aiBoardGuide.Trim());
        }
        return sb.ToString();
    }

    /// <summary>入力欄の内容をエンジンに渡す (すぐ戻る。進行は <see cref="IAgentHost"/> 経由で流れてくる)。
    /// ターンの実行中でも呼べる (= エンジンが実行中の作業をバックグラウンドに回してこの発言を先に処理する)。</summary>
    private void Send()
    {
        var userText = (InputText ?? "").Trim();
        if (userText.Length == 0) return;

        InputText = "";
        UserMessageAdded?.Invoke(userText);   // ユーザ発言バブル
        _engine.Submit(userText);
    }

    /// <summary>ターンの実行中か、バックグラウンドの作業が残っているか (「停止」ボタンの表示 / 有効)。
    /// エンジンからの <see cref="IAgentHost.BusyChanged"/> で更新する。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _isRunning;

    /// <summary>「停止」ボタン: 実行中のターンとバックグラウンドの作業をすべて中断する (会話は次の送信で続けられる)。</summary>
    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Stop()
    {
        // 先に文言を出す (= Stop 内で同期的に BusyChanged(false, 0) が来たらそこで消える)
        StatusMessage = StoppingMessage;
        _engine.Stop();
    }

    private const string StoppingMessage = "中断しています…";

    /// <summary>HTML 出力に直接埋め込む文字列のエスケープ。host (AgentHost partial) が使用。</summary>
    private static string EscapeHtml(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;");
    }
}
