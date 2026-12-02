using System;
using System.Collections.Generic;
using ChBrowser.Services.Agent;
using ChBrowser.Services.Llm;

namespace ChBrowser.ViewModels;

/// <summary>新エージェント (NewAgentEngine) の UI 出力先 (<see cref="IAgentHost"/>) 実装。
/// doc/ai-agent-design.md §5.2 / §4.9 (D4 / D14 / D15)。
///
/// <para><b>イベント駆動・追記式</b>: <see cref="TranscriptStreamer"/> にセマンティックなイベントを渡し、
/// streamer がチャネル別 (work / body / sec:&lt;id&gt;) にテキストを「ブロック / think / ツール行」へ
/// 分解して差分イベント (begin/seg/trunc/section/…) を <see cref="AssistantEvent"/> 経由で WebView へ流す。
/// 確定ブロックは凍結され、末尾の伸長中ブロックだけ再変換されるので、旧来の「全 HTML 総入れ替え」による
/// クリック握り潰し / 選択喪失 / 折りたたみ喪失 / O(n²) 再変換が解消される。</para>
///
/// <para>テキスト delta は <see cref="HostFlush"/> で <see cref="RenderThrottleMs"/> 間引きして送出する。
/// 区画完了 / 中断 / エラー / 終了などの構造イベントは streamer 側で該当チャネルを確定フラッシュしてから送る。</para></summary>
public sealed partial class AiChatViewModel : IAgentHost
{
    private TranscriptStreamer? _streamer;
    private TranscriptStreamer  Streamer => _streamer ??= new TranscriptStreamer(o => AssistantEvent?.Invoke(o));

    /// <summary>区画 id の採番。会話全体で一意にするため <see cref="IAgentHost.Begin"/> でリセットしない
    /// (= 前のバブルの区画がバックグラウンドで更新され続けるので、id が被ると混ざる)。</summary>
    private int  _hostSectionCounter;
    private long _hostLastRenderTick;

    /// <summary>バブルの世代番号。<see cref="IAgentHost.Begin"/> ごとに進める。区画は開いたときの世代を持ち、
    /// 世代が違う (= 前のバブルの区画が後から更新された) ときは今のバブルの作業バーのカウンタに触らない。</summary>
    private int _hostBubbleGen;

    /// <summary>バブルが開いているか (<see cref="IAgentHost.Begin"/> 〜 End / Error)。閉じた後に同じ世代の区画が
    /// 進んだときは、作業バーのラベルを「思考工程」のまま数だけ更新する。</summary>
    private bool _hostBubbleOpen;

    /// <summary>中止できる区画: 区画 id → cancel。<see cref="HostWorkSection.Complete"/> で外す。UI スレッドからのみ触る。</summary>
    private readonly Dictionary<string, Action> _hostSectionCancels = new(StringComparer.Ordinal);

    /// <summary>ターンが動いておらず、バックグラウンドの作業だけ残っているときのステータス文言の接頭辞。</summary>
    private const string BackgroundJobsMessagePrefix = "バックグラウンドで ";

    // 計測 (回答欄末尾に TTFT / 推論 / 合計 / token/s / 総トークンを表示する)。
    private readonly ChBrowser.Services.Llm.AgentTurnMetrics _turnMetrics = new();
    private long _turnStartTick;
    private long _turnFirstDeltaTick;

    /// <summary>最初の delta 到達時刻を 1 度だけ記録する (= TTFT 用)。</summary>
    private void HostMarkFirstDelta()
    {
        if (_turnFirstDeltaTick == 0) _turnFirstDeltaTick = Environment.TickCount64;
    }

    /// <summary>このターンの計測値を集計して metrics イベントを送る。</summary>
    private void HostEmitMetrics()
    {
        var now      = Environment.TickCount64;
        var totalMs  = _turnStartTick > 0 ? now - _turnStartTick : 0;
        var ttftMs   = _turnFirstDeltaTick > 0 ? _turnFirstDeltaTick - _turnStartTick : totalMs;
        var reasonMs = _turnMetrics.ReasoningMs;
        var tokens   = _turnMetrics.CompletionTokens;
        var genMs    = _turnMetrics.GenMs;
        var tps      = genMs > 0 ? tokens * 1000.0 / genMs : 0.0;
        Streamer.Metrics(ttftMs / 1000.0, reasonMs / 1000.0, totalMs / 1000.0, tps, tokens);
    }

    // 作業バー (agent-work の summary) に出す進捗カウンタ。値が変わるたびに summary を更新する。
    private int _hostTaskDone;       // 完了した区画 (dispatch_task) 数
    private int _hostSectionsBegun;  // 開始した区画数
    private int _hostPlanCount;      // 直近の plan のタスク総数 (= 宣言済み)
    private int _hostToolUses;       // ツール使用回数 (= ToolMarker の発火数)

    /// <summary>作業バー文言を組み立てて更新する。<paramref name="finished"/> でラベルを「思考工程」に切替える。
    /// 総タスク数は「宣言済み plan 数」と「実際に開始した区画数」の大きい方 (= fast-path で plan が無くても出る)。
    /// バブルが閉じた後 (= バックグラウンドの作業が同じバブルの区画を進めた) も「思考工程」のまま数だけ更新する。</summary>
    private void HostUpdateSummary(bool finished)
    {
        var label = finished || !_hostBubbleOpen ? "思考工程" : "作業中…";
        var total = System.Math.Max(_hostSectionsBegun, _hostPlanCount);
        Streamer.Summary($"{label}　タスク {_hostTaskDone}/{total}　ツール使用回数 {_hostToolUses}");
    }

    /// <summary>text delta 送出の throttle。構造イベントや完了時は force=true で即時フラッシュ。</summary>
    private void HostFlush(bool force)
    {
        var now = Environment.TickCount64;
        if (!force && now - _hostLastRenderTick < RenderThrottleMs) return;
        _hostLastRenderTick = now;
        Streamer.Flush();
    }

    void IAgentHost.Begin()
    {
        _hostBubbleGen++;   // 区画 id (_hostSectionCounter) は会話全体で一意にするためリセットしない
        _hostBubbleOpen = true;
        _hostLastRenderTick = 0;
        _hostTaskDone = _hostSectionsBegun = _hostPlanCount = _hostToolUses = 0;
        // 計測リセット + LlmClient に集計先を設定。
        _turnMetrics.Reset();
        _turnStartTick      = Environment.TickCount64;
        _turnFirstDeltaTick = 0;
        _llmClient.ActiveMetrics = _turnMetrics;
        Streamer.Begin();
        HostUpdateSummary(false);
    }

    void IAgentHost.StreamWork(string deltaMd)
    {
        HostMarkFirstDelta();
        Streamer.WorkText(deltaMd);
        HostFlush(false);
    }

    int IAgentHost.WorkCheckpoint() => Streamer.WorkCheckpoint();

    void IAgentHost.RollbackWork(int checkpoint) => Streamer.RollbackWork(checkpoint);

    IWorkSection IAgentHost.BeginWorkSection(string title, Action? cancel, bool collapseWhenDone)
    {
        var id = "s" + (++_hostSectionCounter);
        _hostSectionsBegun++;
        if (cancel is not null) _hostSectionCancels[id] = cancel;
        Streamer.BeginSection(id, title, cancellable: cancel is not null, collapseWhenDone: collapseWhenDone);
        HostUpdateSummary(false);
        return new HostWorkSection(this, id, _hostBubbleGen);
    }

    /// <summary>区画の「中止」ボタン (ai-chat.html の cancelSection)。中止できる区画なら cancel を呼ぶ。</summary>
    public void CancelSection(string id)
    {
        if (string.IsNullOrEmpty(id) || !_hostSectionCancels.TryGetValue(id, out var cancel)) return;
        try { cancel(); }
        catch { /* 中止の失敗で UI を落とさない */ }
    }

    /// <summary>直近の <see cref="IAgentHost.BusyChanged"/> で通知されたバックグラウンドの作業数。
    /// End / Error でステータスを消すとき、作業が残っていればその文言に戻すために使う。</summary>
    private int _hostRunningJobs;

    private static string HostBackgroundJobsMessage(int runningJobs)
        => $"{BackgroundJobsMessagePrefix}{runningJobs} 件の作業を実行中…";

    /// <summary>ターン終了時のステータス: バックグラウンドの作業が残っていればその文言、無ければ空。</summary>
    private string HostIdleStatus() => _hostRunningJobs > 0 ? HostBackgroundJobsMessage(_hostRunningJobs) : "";

    void IAgentHost.BusyChanged(bool turnRunning, int runningJobs)
    {
        _hostRunningJobs = runningJobs;
        IsRunning = turnRunning || runningJobs > 0;
        if (!turnRunning && runningJobs > 0)
        {
            StatusMessage = HostBackgroundJobsMessage(runningJobs);
        }
        else if (!turnRunning && runningJobs <= 0)
        {
            // 自分が出した文言 (または停止中の文言) が残っているときだけ消す (他のステータスは残す)
            var cur = StatusMessage ?? "";
            if (cur == StoppingMessage || cur.StartsWith(BackgroundJobsMessagePrefix, StringComparison.Ordinal))
                StatusMessage = "";
        }
    }

    void IAgentHost.PlanUpdated(PlanView plan)
    {
        var items = new List<(string, bool)>(plan.Items.Count);
        foreach (var i in plan.Items) items.Add((i.Goal, i.Completed));
        Streamer.Plan(items);
        _hostPlanCount = plan.Items.Count;
        HostUpdateSummary(false);
    }

    void IAgentHost.StreamBody(string deltaMd)
    {
        HostMarkFirstDelta();
        Streamer.BodyText(deltaMd);
        HostFlush(false);
    }

    void IAgentHost.Status(string text)
    {
        // 1 行ステータスは WPF ステータスバーへ。作業バー文言は進捗カウンタ (HostUpdateSummary) が担う。
        StatusMessage = text ?? "";
    }

    void IAgentHost.Notice(string text)
    {
        HostFlush(true);          // 保留中の本文を先に確定してから注記を追記
        Streamer.Notice(text);
    }

    void IAgentHost.Error(string text)
    {
        HostUpdateSummary(true);  // ラベルを「思考工程」に
        HostEmitMetrics();
        Streamer.Error(text);     // FlushAll + error イベント (JS が現バブル確定 + エラーバブル追加)
        _hostBubbleOpen = false;
        StatusMessage = HostIdleStatus();
    }

    void IAgentHost.End()
    {
        HostUpdateSummary(true);  // ラベルを「思考工程」に
        HostEmitMetrics();
        Streamer.End();           // FlushAll + end イベント
        _hostBubbleOpen = false;
        StatusMessage = HostIdleStatus();   // バックグラウンドの作業が残っていればその表示に戻す
    }

    /// <summary>1 タスク = 1 区画。自分の section id にだけ書き込むので、並列実行で複数 Worker が
    /// 同時にストリームしてもログが混ざらない (B5)。
    ///
    /// <para>区画は開いたバブルが確定した後や次のバブルが始まった後も更新され続けることがある (バックグラウンドの作業)。
    /// そのときは表示だけ更新し、今のバブルの作業バーのカウンタ (<see cref="_gen"/> が違う) には触らない。</para></summary>
    private sealed class HostWorkSection : IWorkSection
    {
        private readonly AiChatViewModel _vm;
        private readonly string          _id;
        private readonly int             _gen;   // 区画を開いたときのバブル世代

        public HostWorkSection(AiChatViewModel vm, string id, int gen) { _vm = vm; _id = id; _gen = gen; }

        /// <summary>この区画が今のバブルのものか (= 作業バーのカウンタに数えてよいか)。</summary>
        private bool IsCurrentBubble => _gen == _vm._hostBubbleGen;

        public void Stream(string deltaMd)
        {
            if (IsCurrentBubble && _vm._hostBubbleOpen) _vm.HostMarkFirstDelta();
            _vm.Streamer.SectionText(_id, deltaMd);
            _vm.HostFlush(false);
        }

        public void ToolMarker(string label, bool failed)
        {
            _vm.Streamer.SectionTool(_id, label, failed);
            if (IsCurrentBubble)
            {
                _vm._hostToolUses++;
                _vm.HostUpdateSummary(false);
            }
            _vm.HostFlush(false);
        }

        public void Note(string text) => _vm.Streamer.SectionNote(_id, text ?? "");

        public void Complete(TaskOutcome status, string finding)
        {
            var s = status switch
            {
                TaskOutcome.Done    => "done",
                TaskOutcome.Partial => "partial",
                _                   => "failed",
            };
            _vm._hostSectionCancels.Remove(_id);
            _vm.Streamer.SectionComplete(_id, s, finding);
            if (IsCurrentBubble)
            {
                _vm._hostTaskDone++;
                _vm.HostUpdateSummary(false);
            }
        }
    }
}
