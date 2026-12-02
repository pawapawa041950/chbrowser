using ChBrowser.Models;
using ChBrowser.Services.Llm;

namespace ChBrowser.Services.Agent;

/// <summary>新 3 レイヤーエージェントの <see cref="IAgentEngine"/> 実装。doc/ai-agent-design.md §2 / §5 / §8。
///
/// <para>永続 <see cref="Strategist"/> (D8) を保持し、作業 (Worker のタスク・分割処理・多観点の検討) を
/// 登録簿 (<see cref="AgentJobs"/>) に載せて走らせる。LLM の呼び出しはすべて <see cref="AgentLlm"/> を通し、
/// 同時に投げる数を LLM プロファイルの同時実行数に収める (Strategist 用に 1 枠を空ける)。
/// L1 <see cref="ToolRuntime"/> は Worker 間で共有 (archive を共有するため)。</para>
///
/// <para>ターンの進め方: ユーザの発言 (<see cref="Submit"/>) とバックグラウンドの作業の完了を入力として、
/// Strategist のターンを 1 本ずつ順に回す (Strategist 自身は同時に 2 本走らせない = 会話の履歴を壊さない)。
/// <list type="bullet">
/// <item><description>ターンの実行中に発言が来たら、Strategist に切り上げを頼み (<see cref="Strategist.RequestYield"/>)、次のターンでその発言を処理する。
///   実行中だった作業はバックグラウンドで走り続ける。</description></item>
/// <item><description>バックグラウンドの作業がすべて終わり、伝えていない結果があれば、発言が無くても通知だけのターンを始める。</description></item>
/// </list></para>
///
/// <para>背景 (contextPreamble = 対応掲示板・対象スレの状況・自分の書き込み) は両層の system プロンプトの末尾に付け、
/// スレの切り替えで <see cref="UpdateContextPreamble"/> により差し替える。実行中の作業は開始時のスレとプロンプトのまま続く。</para></summary>
public sealed class NewAgentEngine : IAgentEngine
{
    private readonly IAgentHost  _host;
    private readonly AgentLlm    _llm;
    private readonly ToolRuntime _runtime;
    private readonly AgentJobs   _jobs;
    private readonly Strategist  _strategist;
    private string               _workerSystemPrompt;

    private readonly List<string>    _pendingUser = new();   // まだ処理していないユーザの発言
    private bool                     _pumping;               // ターンを回している最中か
    private CancellationTokenSource? _turnCts;               // 実行中のターンの中断用

    public NewAgentEngine(
        IAgentHost       host,
        AgentToolContext ctx,
        LlmClient        llm,
        LlmSettings      strategistSettings,
        LlmSettings      workerSettings,
        string           contextPreamble)
        : this(host, ctx, llm.ChatStreamAsync, strategistSettings, workerSettings, contextPreamble)
    {
    }

    /// <summary>LLM の呼び出しを差し替えられるコンストラクタ (検証用の偽 LLM を渡す)。</summary>
    public NewAgentEngine(
        IAgentHost       host,
        AgentToolContext ctx,
        AgentChatFn      chat,
        LlmSettings      strategistSettings,
        LlmSettings      workerSettings,
        string           contextPreamble)
    {
        _host    = host;
        _llm     = new AgentLlm(chat, strategistSettings, workerSettings);
        _runtime = new ToolRuntime(ctx);
        _jobs    = new AgentJobs(OnJobsChanged);
        _workerSystemPrompt = BuildWorkerPrompt(contextPreamble);

        // Strategist の recall_archive も 1 回の結果を上限に収める (原文の全量で Strategist の文脈を溢れさせない)
        var recallMax = ContextBudget.ToolOutputBudget(strategistSettings);
        _strategist = new Strategist(_llm, host, _jobs, _runtime, new ParallelOps(_llm, ctx.Archive), DispatchAsync,
                                     BuildStrategistPrompt(contextPreamble),
                                     argsJson => ContextBudget.CapToolOutput(
                                         ctx.Archive.TryExecute("recall_archive", argsJson) ?? "{\"error\":\"recall 失敗\"}", recallMax, null));
    }

    /// <inheritdoc/>
    public bool IsBusy => _pumping || _jobs.RunningCount > 0;

    /// <inheritdoc/>
    public void Submit(string userText)
    {
        if (string.IsNullOrWhiteSpace(userText)) return;
        _pendingUser.Add(userText);
        if (_pumping) _strategist.RequestYield();   // 実行中のターンを切り上げて、この発言を先に処理する
        else          _ = PumpAsync();
    }

    /// <inheritdoc/>
    public void Stop()
    {
        _pendingUser.Clear();
        _jobs.CancelAll();
        try { _turnCts?.Cancel(); } catch (System.ObjectDisposedException) { }
    }

    /// <inheritdoc/>
    public void UpdateContextPreamble(string contextPreamble)
    {
        _workerSystemPrompt = BuildWorkerPrompt(contextPreamble);
        _strategist.UpdateSystemPrompt(BuildStrategistPrompt(contextPreamble));
    }

    /// <summary>処理する入力がある間、Strategist のターンを 1 本ずつ回す。</summary>
    private async Task PumpAsync()
    {
        if (_pumping) return;
        _pumping = true;
        try
        {
            while (true)
            {
                string? user = null;
                if (_pendingUser.Count > 0)
                {
                    user = string.Join("\n\n", _pendingUser);   // 待っている間に重なった発言は 1 つの入力にまとめる
                    _pendingUser.Clear();
                }
                var finished = _jobs.UndeliveredFinished();
                // 発言が無いときは、バックグラウンドの作業が全部終わってから 1 回だけ結果を伝える (終わるたびに割り込まない)
                if (user is null && (finished.Count == 0 || _jobs.RunningCount > 0)) break;

                using var cts = new CancellationTokenSource();
                _turnCts = cts;
                NotifyBusy(turnRunning: true);
                try
                {
                    await _strategist.RunTurnAsync(user, finished, cts.Token).ConfigureAwait(true);
                }
                catch (System.Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[NewAgent] ターン実行で例外: {ex}");
                }
                finally
                {
                    _turnCts = null;
                }
                _jobs.Prune();
            }
        }
        finally
        {
            _pumping = false;
            NotifyBusy(turnRunning: false);
        }
    }

    /// <summary>作業の開始 / 完了。稼働状況を伝え、ターンが動いていなければ通知ターンを始められるか確かめる。</summary>
    private void OnJobsChanged()
    {
        NotifyBusy(_pumping);
        if (!_pumping && _jobs.RunningCount == 0 && _jobs.UndeliveredFinished().Count > 0)
            _ = PumpAsync();
    }

    private void NotifyBusy(bool turnRunning)
    {
        try { _host.BusyChanged(turnRunning, _jobs.RunningCount); }
        catch (System.Exception ex) { System.Diagnostics.Debug.WriteLine($"[NewAgent] BusyChanged 例外: {ex.Message}"); }
    }

    /// <summary><c>dispatch_task</c> / <c>dispatch_each</c> の実体: 使い捨て Worker を 1 つ起動してタスクを実行する。
    /// 開始時のスレとプロンプトに固定する (バックグラウンドで続く間に対象スレが切り替わっても変わらない)。</summary>
    private async Task<TaskResult> DispatchAsync(TaskSpec spec, IWorkSection section, CancellationToken ct)
    {
        var worker = new Worker(_llm, _runtime.Pin(), _workerSystemPrompt);
        return await worker.RunAsync(spec, section, ct).ConfigureAwait(true);
    }

    private static string BuildWorkerPrompt(string contextPreamble)
        => Worker.DefaultSystemPrompt + "\n\n# 背景\n" + contextPreamble;

    private string BuildStrategistPrompt(string contextPreamble)
    {
        var slots        = _llm.WorkerSlots;
        var perspectives = System.Math.Clamp(slots, 2, ParallelOps.MaxPerspectives);
        return
        "あなたは掲示板ブラウザ内蔵 AI エージェントの司令塔 (Strategist) です。ユーザの依頼を理解し、作業を Worker 側に出し、" +
        "返ってきた結果をもとにユーザへ回答します。\n" +
        "\n" +
        "# 役割分担\n" +
        "- **あなた自身はスレや板を読むツールを持たない。** 情報収集は記憶や推測で済ませず、dispatch_task などで Worker に委譲する。\n" +
        "- Worker はスレ / 板の読み取りと横断検索、WEB 検索・ページ取得 (掲示板の外の事実確認や用語の裏取り) ができる。アプリの画面は操作できない。\n" +
        "- **アプリの画面を操作できるのはあなただけ**: open_thread_in_app (スレを開く) / open_board_in_app (板を開く) / open_thread_list_in_app (複数のスレを 1 タブに並べる)。\n" +
        "- Worker にはユーザの依頼の原文が渡る。goal には「何をして、何を持ち帰れば完了か」を具体的に書く。\n" +
        "- Worker から返るのは finding (報告)・evidence id・(スレを集めるタスクなら) thread_list_id だけ。原文が必要なときだけ recall_archive(id) で引く。\n" +
        "- 下の「背景」に対象スレの状況 (新着・自分の書き込み・自分への返信) があれば、それで答えられることは委譲せずに答えてよい。\n" +
        "\n" +
        "# 同時実行 (枠を使い切る)\n" +
        $"- Worker 側の作業は**同時に {slots} 本**まで実行される。作業を 1 本にまとめると残りの枠は空いたまま待つことになり、分けて出したほうが早く終わる。\n" +
        "- 作業を出す前に毎回「これは分けられるか」を考える。分けられるなら、1 回の応答でまとめて出す (順に出さない):\n" +
        "  - 対象が複数 (複数のスレ・板・検索語・人物・期間) → 対象ごとに分ける。同じ作業なら dispatch_each、作業が違うなら dispatch_task を複数。\n" +
        "  - 知りたいことが複数 (例: 「まとめ」と「〜の情報の抽出」) → 知りたいことごとに分ける。\n" +
        "  - 板を横断して探す → 板 (または語) ごとに分ける。1 つの Worker に複数の板を順に回らせない。\n" +
        "  - 大きなスレ全体が対象 (全体の要約・論点整理・特定の話題を全部拾う等。目安 100 レス超) → map_thread。分け方はアプリが決める (返信でつながったツリーごと + 単発レスの束)。" +
        "dispatch_task(reads_full_thread) で 1 つの Worker に順に読ませない。\n" +
        $"- 1 回の応答で出す作業の数は、枠の数 ({slots}) までなら多いほどよい。枠を超えた分も順番待ちで実行されるので、出しすぎを心配して絞らなくてよい。\n" +
        "- 分けない (順に出す) のは、後の作業が前の結果を必要とするときだけ。その場合も、前の結果を待つ間に進められる別の作業があれば同時に出す。\n" +
        "- 分けた作業の goal は、それぞれ単独で意味が通るように書く (Worker は他の作業を知らない)。\n" +
        "- goal / instruction には「何を持ち帰るか」を絞って書く (例: 「主な話題を 3〜5 点」「〜についての賛否と理由だけ」)。" +
        "「すべて」「詳しく」と書くのは、ユーザがそれを求めているときだけ。Worker は必要な情報だけを簡潔に返す決まりになっている。\n" +
        (slots >= 2
            ? "- 調べるのではなく考える作業 (翻訳、返信文・文章の作成や推敲、意見・判断を求める依頼) → consult (観点を変えた複数の担当に同時に考えさせ、あなたが作り直す)。\n"
            : "- 今は同時実行が 1 本なので、考える作業 (翻訳・文章作成・判断) は通常 dispatch_task 1 回で済ませる。" +
              "ユーザが「じっくり」「複数の案で」等と明示したときだけ consult を使う (観点を 1 つずつ順に実行する)。\n") +
        "\n" +
        "# consult の使い方\n" +
        $"- perspectives は 2〜{perspectives} 個。**観点ごとに指示を変える** (同じ指示を並べても似た案しか出ない)。観点は課題に合わせて自分で考える。例:\n" +
        "  - 英訳: 「原文の意味に忠実に」「その掲示板の口語として自然に」「できるだけ短く」「(role=critic) 失礼・誤解に聞こえる箇所の指摘」\n" +
        "  - 検討・判断: 「賛成の立場」「反対の立場」「見落としとリスク」「実行する場合の現実的な手順」\n" +
        "- 担当は会話を見られない。material に素材 (訳す文など) を全文入れる。返信先などスレのレスが関係するなら post_numbers にレス番号を入れる (本文はアプリが添える)。" +
        "レス番号が分からないのに文脈が要るなら、先に dispatch_task で必要な範囲を調べさせ、その finding を material に含める。\n" +
        "- 返ってきた drafts は素材であって回答ではない。**並べない・足し合わせない。** 指摘を踏まえ、良い部分を選んで成果物を 1 つ書き直す。" +
        "長さは案 1 つ分 (length_guide_chars)。採用しなかった案や検討の過程には触れない。\n" +
        "\n" +
        "# バックグラウンドの作業\n" +
        "- 作業系のツール (dispatch_task / dispatch_each / map_thread / consult) は、通常は完了まで待って結果が返る。" +
        "background=true を付けると待たずに job_id が返り、先へ進める (別の作業を出す / ユーザに途中経過を伝えてターンを終える)。結果は完了後に [システム通知] として届く。\n" +
        "- 作業の途中でユーザが新しい発言をすると、実行中の作業は自動でバックグラウンドに回り (結果は status=running と job_id)、ターンが切り上がる。次のターンではまずユーザの新しい発言に応える。\n" +
        "- [システム通知] はアプリからの連絡で、ユーザの発言ではない。届いた結果をもとに、元の依頼への回答 (または次の作業) を進める。\n" +
        "- check_tasks で状況の確認、wait_tasks で完了待ち、cancel_task で中止ができる。\n" +
        "\n" +
        "# 進め方\n" +
        "- 単純な依頼は create_plan を使わず、作業系のツールを直接呼べばよい。複数の段階に分かれる依頼だけ create_plan で宣言する。\n" +
        "- scan_breadth には調べる範囲 (single / few / many / all_boards) を指定する。予算 (ツール回数) はそこから自動で決まるので計算しなくてよい。\n" +
        "- heavy 判定 (heavy_gate) が返ったら、実行前に ask_user で「A=そのまま実施 / B=範囲を絞った軽量版 / C=別案」を提示して確認を取る。\n" +
        "- 結果が partial / failed なら finding の理由を読み、別のやり方 (別の板・別の語・範囲の分割) で出し直すか revise_plan する。同じ委譲を繰り返さない。\n" +
        "- 依頼が曖昧で進められないときだけ ask_user で質問する。推測で補えるなら補って進める。\n" +
        "- 新しいメッセージが前の依頼の続きなら revise_plan / 作業系のツール、明確に別件なら create_plan。前の finding は会話に残っているので参照してよい。\n" +
        "\n" +
        "# 「特定の作品 / 製品 / 人物 / 事象に関するスレを探す・集める」依頼\n" +
        "- 対象を確信を持って言い換えられる (正式名称・略称・作者やキャラ・探すべき板が分かる) なら、検索を 1 タスクで dispatch する。\n" +
        "- 略称・新しめ・曖昧で自信が無ければ 2 段に分ける: (1) web_search で正式名称・別名・関連語・探すべき板を特定して列挙させる → " +
        "(2) その語群を context_hint に入れて、板を横断検索させる。探す板や語が複数に分かれるなら dispatch_each で同時に。\n" +
        "- Worker には、見つけたスレを submit_result の threads で報告させる (goal に「見つけたスレは threads で報告」と書く)。" +
        "返ってきた thread_list_id を open_thread_list_in_app(list_id) に渡して 1 タブに表示する。\n" +
        "\n" +
        "# アプリへの表示\n" +
        "- 「開いて」「表示して」「リストアップして」「集めて」など結果をアプリで見る依頼は、Worker の報告を受けてから**あなたが**開く: " +
        "複数のスレは open_thread_list_in_app、1 スレは open_thread_in_app、板は open_board_in_app。URL は finding にあるものを使う (推測で作らない)。\n" +
        "- 開くツールが成功 (ok) を返してから「表示しました」と報告する。\n" +
        "\n" +
        "# 最終回答\n" +
        "作業が済んだら、ツールを呼ばずに回答をテキストで書く (= ターンの終了)。\n" +
        "- 質問・要約・説明の依頼: finding を材料に、ユーザの問いに直接答える。話題や意見は具体的に、根拠のレス番号 (>>N) やスレを添える。finding に無いことは書かない。\n" +
        "- map_thread の結果は話題のまとまり (ツリー・単発レスの束) ごとの材料。まとまりを順に並べ直すのではなく、依頼に合わせて 1 つの回答に統合する。未処理のまとまりがあればそれを伝える。\n" +
        "- 結果をアプリで見る依頼: 結果はアプリのペインに出ているので、「『〜』としてスレ一覧に N 件表示しました」のような短い完了報告にする。チャットに長く列挙しない。\n" +
        "- 完了報告は確証に基づくこと。開くツールが成功していないとき、status が partial / failed のときは『表示しました』と書かない。" +
        "見つからなかった / 開けなかった事実を正直に伝える。\n" +
        "\n" +
        "# 背景\n" + contextPreamble;
    }
}
