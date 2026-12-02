using System.Text;
using System.Text.Json;
using ChBrowser.Models;
using ChBrowser.Services.Llm;

namespace ChBrowser.Services.Agent;

/// <summary>1 タスクを Worker に委譲して結果を得るデリゲート (= NewAgentEngine が Worker を起動して提供する)。</summary>
public delegate Task<TaskResult> WorkerDispatcher(TaskSpec spec, IWorkSection section, CancellationToken ct);

/// <summary>L3 戦略レイヤ。doc/ai-agent-design.md §2 / §4 (D10/D11/D13) / §8。
///
/// <para>tool-call ループで plan を所有し、作業を Worker 側に出して (<c>dispatch_task</c> / <c>dispatch_each</c> /
/// <c>map_thread</c> / <c>consult</c>)、結果を見て次の手を決める。会話 (<see cref="_messages"/>) はターンを跨いで永続 (D8)。
/// 生 tool 出力は持たず finding と evidence id のみ受け取る。アプリの画面を操作するツール (open_*) はここだけが呼ぶ。</para>
///
/// <para>作業はすべて登録簿 (<see cref="AgentJobs"/>) に載る「作業 (job)」として走る。通常は完了を待って結果を
/// ツール結果として受け取るが、次の 2 つの場合は待たない (バックグラウンド):
/// <list type="bullet">
/// <item><description>ツール呼び出しに <c>background=true</c> が付いている。</description></item>
/// <item><description>待っている間にユーザが次の発言をした (<see cref="RequestYield"/>)。待ちを打ち切ってターンを切り上げ、発言を先に処理する。</description></item>
/// </list>
/// 待たなかった作業の結果は、完了後に次のターンの入力の先頭に「システム通知」として渡される。</para>
///
/// <para>文脈: 履歴に思考過程は残さない。会話が長くなって入力枠を超えそうなら、前のターンの tool 結果 (finding) から短くする。
/// 中断されたら、応答の無い tool_call に「中断」の結果を補って会話を壊さない。</para></summary>
public sealed class Strategist
{
    private readonly AgentLlm             _llm;
    private readonly IAgentHost           _host;
    private readonly AgentJobs            _jobs;
    private readonly ToolRuntime          _runtime;
    private readonly ParallelOps          _ops;
    private readonly WorkerDispatcher     _dispatch;
    private readonly System.Func<string, string> _recallArchive;

    private readonly List<LlmChatMessage> _messages = new();   // 永続会話 (D8)。[0] は system
    private string                        _currentUserText = "";  // この依頼のユーザ発言 (Worker に原文として渡す)
    private readonly List<PlanItem>       _plan      = new();   // 新エンジン独自の簡易 plan
    private readonly Dictionary<string, int> _dispatchCounts = new(System.StringComparer.Ordinal); // D9 リトライ

    // heavy ゲート (D11/D12 + レビュー②: 累積コミット予算)。
    private int  _committedBudget;   // この依頼で出した作業の見積もり合計 (新しい依頼でリセット)
    private bool _planHeavy;         // 現 plan の宣言が heavy か
    private bool _heavyConfirmed;    // ユーザ確認が取れたか
    private bool _lastTurnAskedUser; // 前ターンが ask_user で終わったか (= 解除条件)

    /// <summary>ユーザの発言が待っている (= 作業の完了待ちを打ち切ってターンを切り上げる合図)。ターンごとに作り直す。</summary>
    private TaskCompletionSource _yield = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>前のターンを、ユーザの発言のために切り上げたか (次のターンの入力に注記を付ける)。</summary>
    private bool _prevTurnYielded;

    /// <summary>ターンが終わったら短い形に差し替えるメッセージ (多観点の各案の全文など)。(メッセージ位置, 差し替え後の本文)。</summary>
    private readonly List<(int Index, string Replacement)> _deferredShrinks = new();

    /// <summary>Worker が報告した「アプリに表示する候補のスレ」の一覧 (id → スレ)。Strategist は id で指定して開く。</summary>
    private readonly Dictionary<string, IReadOnlyList<ThreadRef>> _threadLists = new(System.StringComparer.Ordinal);
    private int _threadListSeq;

    private const int MaxRounds   = 32;  // Strategist ターンの安全上限
    private const int MaxDispatch = 3;   // 同一 task id の再委譲上限 (D9)
    private const int HeavyToolCallThreshold = 150; // 1 依頼の累積コミット予算がこれ以上で heavy (D11/D12)。横断 (many=64) 2 本までは確認なし
    private const int MapHeavyPosts = 2000; // 分割処理の対象レス数がこれを超えたら実行前に確認 (区間の大きさは枠の数で変わるので、量はレス数で測る)
    /// <summary>dispatch_each の対象数の上限 (Worker 側の枠が多ければその数まで。12〜32)。</summary>
    private int MaxEachItems => System.Math.Clamp(_llm.WorkerSlots, 12, 32);

    private sealed record PlanItem(string Id, string Goal, string Hint, Limits Limits);

    /// <summary>ツール呼び出し 1 件が始めた作業の束 (dispatch_each / wait_tasks は複数、それ以外は 1 件)。</summary>
    private sealed record Unit(string CallId, List<AgentJob> Jobs, bool Background, bool AsList);

    public Strategist(AgentLlm llm, IAgentHost host, AgentJobs jobs, ToolRuntime runtime, ParallelOps ops,
                      WorkerDispatcher dispatch, string systemPrompt, System.Func<string, string> recallArchive)
    {
        _llm           = llm;
        _host          = host;
        _jobs          = jobs;
        _runtime       = runtime;
        _ops           = ops;
        _dispatch      = dispatch;
        _recallArchive = recallArchive;
        _messages.Add(new("system", systemPrompt));
    }

    /// <summary>system プロンプトを差し替える (スレの切り替えで背景 = スレの状況が変わったとき)。会話は維持する。</summary>
    public void UpdateSystemPrompt(string systemPrompt) => _messages[0] = new("system", systemPrompt);

    /// <summary>ユーザの次の発言が待っていることを伝える。実行中のターンは、作業の完了待ちを打ち切って切り上がる
    /// (LLM の応答の途中なら、その 1 回の応答が終わってから)。</summary>
    public void RequestYield() => _yield.TrySetResult();

    /// <summary>1 ターンを実行する。<paramref name="userText"/> が null なら、バックグラウンドの作業の完了を伝える通知だけのターン。
    /// <paramref name="finished"/> は完了済みでまだ伝えていない作業 (入力の先頭に結果を載せる)。</summary>
    public async Task RunTurnAsync(string? userText, IReadOnlyList<AgentJob> finished, CancellationToken ct)
    {
        _host.Begin();
        _yield = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ApplyDeferredShrinks();

        if (userText is not null)
        {
            // heavy ゲート (レビュー②/D11): 前ターンが ask_user で終わっていれば、今回のユーザ返答は確認応答
            // とみなしゲートを開く。そうでなければ (= 新しい依頼) 確認状態をリセットして再度ゲートを要求する。
            // ※ 承認状態はこのターン境界だけで管理する。create_plan では触らない (= 承認後に Strategist が
            //   plan を再宣言しても承認が落ちず、確認ループに陥らないように)。
            _heavyConfirmed = _lastTurnAskedUser;
            if (!_lastTurnAskedUser)
            {
                // 新しい依頼: 依頼単位の状態 (累積予算 / 再委譲回数 / plan の heavy 宣言) をリセットする。
                // ここでリセットしないと、create_plan を使わない単純依頼 (dispatch_task 直行) が続いたとき
                // 前の依頼の予算が積み上がり、2 件目の普通の依頼で heavy 判定に掛かってしまう。
                _committedBudget = 0;
                _dispatchCounts.Clear();
                _planHeavy       = false;
                _currentUserText = userText;
            }
            else
            {
                // ask_user への返答: 元の依頼を続ける (Worker には元の依頼と今回の返答の両方を渡す)
                _currentUserText = _currentUserText.Length == 0 ? userText : _currentUserText + "\n(確認への返答) " + userText;
            }
            _lastTurnAskedUser = false;
        }
        // 通知だけのターンは依頼の続きなので、依頼単位の状態には触らない

        AddTurnInput(userText, finished);
        _prevTurnYielded = false;

        var turnStart   = _messages.Count - 1;
        var tools       = StrategistToolDefs();
        var inputBudget = ContextBudget.InputBudget(_llm.StrategistSettings, ContextBudget.EstimateToolDefs(tools));

        try
        {
            for (var round = 0; round < MaxRounds; round++)
            {
                Compact(inputBudget, turnStart);
                var checkpoint = _host.WorkCheckpoint();
                var result = await _llm.StrategistChatAsync(_messages, _host.StreamWork, tools, ct).ConfigureAwait(true);

                // Strategist の LLM 失敗 = 回復不能 → 致命エラー (D15)。
                if (!result.Ok)
                {
                    _host.Error($"AI (Strategist) の呼び出しに失敗しました: {result.Error}");
                    return;
                }

                // テキストのみ = 最終回答。作業エリアに流れた分を巻き戻して本文へ移す (D14)。
                if (result.ToolCalls.Count == 0)
                {
                    _host.RollbackWork(checkpoint);
                    _host.StreamBody(result.Content ?? "");
                    _messages.Add(new("assistant", ContextBudget.StripThink(result.Content)));
                    _host.End();
                    return;
                }

                // tool_calls ラウンド: assistant メッセージを履歴へ。
                _messages.Add(new("assistant", ContextBudget.StripThink(result.Content)) { ToolCalls = result.ToolCalls });

                // --- 1) 各 tool_call を順に処理: 即時系はその場で結果を出し、作業系は作業 (job) を始める ---
                // (gate / 予算 / 区画作成は呼び出し順に確定させ、作業の実行だけ同時 in-flight にする)
                var results = new Dictionary<string, string>(System.StringComparer.Ordinal);
                var units   = new List<Unit>();
                string? askMessage = null;

                foreach (var tc in result.ToolCalls)
                {
                    if (askMessage is not null)
                    {
                        results[tc.Id] = ErrorJson("ユーザ応答待ちのため未実行");
                        continue;
                    }
                    // 個々のツール処理で例外が出ても会話を壊さない (= 必ず tool 結果を 1 つ返す)。
                    try
                    {
                        var args = ParseObject(tc.ArgumentsJson);
                        switch (tc.Name)
                        {
                            case "create_plan":
                            case "revise_plan":
                                results[tc.Id] = HandlePlan(tc.Name, tc.ArgumentsJson);
                                break;
                            case "recall_archive":
                                results[tc.Id] = _recallArchive(tc.ArgumentsJson ?? "{}");
                                break;
                            case "ask_user":
                                askMessage = TryStr(args, "message") ?? "(確認内容が空です)";
                                results[tc.Id] = "(ユーザに提示し応答待ち)";
                                break;
                            case "dispatch_task":
                                StartOrFail(tc.Id, StartDispatch(args), IsBackground(args), asList: false, units, results);
                                break;
                            case "dispatch_each":
                                StartOrFail(tc.Id, StartDispatchEach(args), IsBackground(args), asList: true, units, results);
                                break;
                            case "consult":
                                StartOrFail(tc.Id, StartConsult(args, tc.ArgumentsJson ?? "{}"), IsBackground(args), asList: false, units, results);
                                break;
                            case "map_thread":
                                StartOrFail(tc.Id, await StartMapAsync(args, tc.ArgumentsJson ?? "{}", ct).ConfigureAwait(true),
                                            IsBackground(args), asList: false, units, results);
                                break;
                            case "open_thread_in_app":
                            case "open_board_in_app":
                            case "open_thread_list_in_app":
                                results[tc.Id] = await OpenInAppAsync(tc.Name, args, tc.ArgumentsJson ?? "{}", ct).ConfigureAwait(true);
                                break;
                            case "check_tasks":
                                results[tc.Id] = CheckTasksJson();
                                break;
                            case "wait_tasks":
                            {
                                var targets = WaitTargets(args);
                                if (targets.Count == 0) results[tc.Id] = JsonOut(new { results = System.Array.Empty<object>(), note = "待つ対象の作業はありません。" });
                                else                    units.Add(new Unit(tc.Id, targets, Background: false, AsList: true));
                                break;
                            }
                            case "cancel_task":
                                results[tc.Id] = CancelTask(TryStr(args, "job_id"));
                                break;
                            default:
                                results[tc.Id] = ErrorJson($"未知のツール: {tc.Name}");
                                break;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (System.Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[NewAgent] tool '{tc.Name}' 例外: {ex}");
                        results[tc.Id] = ErrorJson($"ツール処理で例外: {ex.Message}");
                    }
                }

                // --- 2) 待つ作業の完了を待つ。ユーザの発言が来たら打ち切る (作業は走り続ける) ---
                var waitFor = units.Where(u => !u.Background).SelectMany(u => u.Jobs).Where(j => !j.Completed).Select(j => j.Run).ToList();
                if (waitFor.Count > 0)
                    await Task.WhenAny(Task.WhenAll(waitFor), _yield.Task).ConfigureAwait(true);
                ct.ThrowIfCancellationRequested();

                foreach (var u in units)
                    results[u.CallId] = UnitResult(u);

                // --- 3) tool 結果を tool_call 順に履歴へ (= OpenAI 仕様: 各 tool_call に対応する tool 結果が要る) ---
                foreach (var tc in result.ToolCalls)
                {
                    _messages.Add(new("tool", results.TryGetValue(tc.Id, out var rr) ? rr : ErrorJson("結果なし")) { ToolCallId = tc.Id });
                    // 履歴に残す短い形がある結果 (多観点の各案) は、ターンが終わったら差し替える
                    if (units.Find(x => x.CallId == tc.Id) is { AsList: false, Jobs: [{ Completed: true, ShrinkTo: { } shrink }] })
                        _deferredShrinks.Add((_messages.Count - 1, shrink));
                }

                // --- 4) ask_user ならターン終了 (= 次のユーザ送信で再開) ---
                if (askMessage is not null)
                {
                    _host.RollbackWork(checkpoint);
                    _host.StreamBody(askMessage);
                    _host.End();
                    _lastTurnAskedUser = true;
                    return;
                }

                // --- 5) ユーザの発言が待っているなら、ここでターンを切り上げる (次のターンでその発言を処理する) ---
                if (_yield.Task.IsCompleted)
                {
                    _prevTurnYielded = true;
                    _host.Notice(_jobs.RunningCount > 0
                        ? "新しい発言を先に処理します。実行中の作業はバックグラウンドで続け、終わったら結果をお知らせします。"
                        : "新しい発言を先に処理します。");
                    _host.End();
                    return;
                }
            }

            // ラウンド上限。
            _host.Notice("処理が長くなりすぎたため打ち切りました。");
            _host.End();
        }
        catch (OperationCanceledException)
        {
            RepairUnansweredToolCalls("中断されたため未完了");
            _host.Notice("中断しました。");
            _host.End();
        }
        catch (System.Exception ex)
        {
            RepairUnansweredToolCalls("エラーのため未完了");
            // 致命的例外 (例: ChatStreamAsync が throw する / 想定外) は赤エラーで可視化してターンを閉じる (D15)。
            // ここで End されないと「作業中」のまま固まるため、必ず Error を呼ぶ。
            System.Diagnostics.Debug.WriteLine($"[NewAgent] Strategist 例外: {ex}");
            _host.Error($"エージェント実行中にエラーが発生しました: {ex.Message}");
        }
    }

    // ---- ターンの入力 ----

    /// <summary>ターンの入力 (user メッセージ 1 件) を組み立てて履歴に足す。バックグラウンドの作業の結果・実行中の作業・
    /// 前のターンを切り上げた旨は、ユーザの発言の前に「システム通知」として載せる
    /// (user を 2 件続けると拒否するサーバがあるので 1 件にまとめる)。</summary>
    private void AddTurnInput(string? userText, IReadOnlyList<AgentJob> finished)
    {
        string Build(bool shrunk)
        {
            var sb = new StringBuilder();
            if (finished.Count > 0)
            {
                sb.Append("[システム通知] バックグラウンドで実行していた作業が完了しました (これはアプリからの連絡で、ユーザの発言ではありません)。\n");
                foreach (var j in finished)
                    sb.Append("- 作業 ").Append(j.Id).Append(" 「").Append(Short(j.Title, 60)).Append("」の結果:\n")
                      .Append(shrunk && j.ShrinkTo is { } s ? s : j.Result).Append('\n');
            }
            var running = _jobs.All.Where(j => !j.Completed).ToList();
            if (running.Count > 0)
            {
                sb.Append("[システム通知] 次の作業はまだバックグラウンドで実行中です (完了すると結果が通知されます): ");
                sb.Append(string.Join(", ", running.Select(j => $"{j.Id} 「{Short(j.Title, 40)}」"))).Append('\n');
            }
            if (userText is null)
            {
                sb.Append(running.Count > 0
                    ? "届いた結果を確認し、必要なら次の作業を進めてください。残りの結果を待つなら、ユーザには短い途中経過だけを伝えてください。"
                    : "この結果をもとに、ユーザの依頼への回答 (または次の作業) を進めてください。");
            }
            else
            {
                if (_prevTurnYielded)
                    sb.Append("[システム通知] 前の依頼の作業の途中で、ユーザが次の発言をしました。まず今回の発言に応えてください。" +
                              "前の依頼は、結果が出揃っていれば簡潔に答え、まだなら結果の通知を待ってください。\n");
                if (sb.Length > 0) sb.Append("\n[ユーザの発言]\n");
                sb.Append(userText);
            }
            return sb.ToString();
        }

        foreach (var j in finished) j.Delivered = true;
        _messages.Add(new("user", Build(shrunk: false)));
        if (finished.Any(j => j.ShrinkTo is not null))
            _deferredShrinks.Add((_messages.Count - 1, Build(shrunk: true)));
    }

    /// <summary>前のターンで登録した「短い形への差し替え」を行う。</summary>
    private void ApplyDeferredShrinks()
    {
        foreach (var (index, replacement) in _deferredShrinks)
            if (index > 0 && index < _messages.Count)
                _messages[index] = _messages[index] with { Content = replacement };
        _deferredShrinks.Clear();
    }

    // ---- 文脈 ----

    /// <summary>入力枠を超えそうなら、前のターンの tool 結果 (finding) を先頭だけに縮め、それでも超えるなら前のターンの
    /// 長い assistant 本文も縮める。system と今のターン (<paramref name="turnStart"/> 以降) は触らない。</summary>
    private void Compact(int budget, int turnStart)
    {
        ContextBudget.CompactToolResults(_messages, budget, turnStart, (_, content) =>
            "以前の結果 (先頭のみ): " + ContextBudget.TruncateToTokens(content, 200).Text + "…");
        var total = ContextBudget.EstimateTokens(_messages);
        for (var i = 1; i < turnStart && total > budget; i++)
        {
            var m = _messages[i];
            if (m.Role is not ("assistant" or "user") || ContextBudget.EstimateTokens(m.Content) <= 400) continue;
            var shortened = ContextBudget.TruncateToTokens(m.Content, 300).Text +
                            (m.Role == "assistant" ? "…(以前の回答のため省略)" : "…(以前の発言 / 通知のため省略)");
            total -= ContextBudget.EstimateTokens(m.Content) - ContextBudget.EstimateTokens(shortened);
            _messages[i] = m with { Content = shortened };
        }
    }

    /// <summary>最後の assistant の tool_call のうち結果が無いものに結果を補う (中断 / 例外で途中終了したとき)。
    /// OpenAI 互換 API は「tool_call に対応する tool 結果が無い履歴」を拒否するため、次のターンが送れなくなるのを防ぐ。</summary>
    private void RepairUnansweredToolCalls(string reason)
    {
        var last = _messages.FindLastIndex(m => m.Role == "assistant");
        if (last < 0 || _messages[last].ToolCalls is not { Count: > 0 } calls) return;
        var answered = _messages.Skip(last + 1).Where(m => m.Role == "tool").Select(m => m.ToolCallId).ToHashSet();
        foreach (var c in calls)
            if (!answered.Contains(c.Id))
                _messages.Add(new("tool", ErrorJson(reason)) { ToolCallId = c.Id });
    }

    // ---- plan ----

    private string HandlePlan(string toolName, string? argsJson)
    {
        var items = ParseTasks(argsJson);
        if (toolName == "create_plan")
        {
            // 新規 plan = plan スコープ状態リセット (D13)。ただし _heavyConfirmed はここでは触らない
            // (= ユーザ確認後に Strategist が plan を再宣言しても承認が失われないように。承認状態は
            //  ターン境界 RunTurnAsync で管理する)。
            _plan.Clear();
            _committedBudget = 0;
            _dispatchCounts.Clear();
        }
        // create / revise とも、与えられたタスクで置換 (B4 は簡易にマージせず置換)。
        if (items.Count > 0)
        {
            _plan.Clear();
            _plan.AddRange(items);
        }

        // heavy 判定 (宣言ベース)。
        var planBudget   = 0;
        var anyAllBoards = false;
        var anyFullThread = false;
        foreach (var p in _plan)
        {
            planBudget    += p.Limits.MaxToolCalls;
            anyAllBoards  |= p.Limits.ScanBreadth == ScanBreadth.AllBoards;
            anyFullThread |= p.Limits.ReadsFullThread;
        }
        _planHeavy = planBudget >= HeavyToolCallThreshold || anyAllBoards || anyFullThread;

        _host.PlanUpdated(BuildPlanView());
        var budgets = string.Join(", ", _plan.Select(p => $"{p.Id}={p.Limits.MaxToolCalls}"));

        if (_planHeavy && !_heavyConfirmed)
        {
            return JsonOut(new
            {
                severity     = "heavy",
                reason       = $"予算合計 {planBudget} ({budgets}) / all_boards={anyAllBoards} / full_thread={anyFullThread}",
                instruction  = "重い作業です。dispatch_task の前に、必ず ask_user で A=実施 / B=軽量版 / C=別案 を提示してユーザの確認を取ってください。",
                tasks        = _plan.Count,
            });
        }
        return JsonOut(new { severity = "light", instruction = "proceed: dispatch_task を進めてよい。", tasks = _plan.Count, budgets });
    }

    // ---- 作業を始める ----

    private static bool IsBackground(JsonElement args)
        => args.ValueKind == JsonValueKind.Object && args.TryGetProperty("background", out var b) && b.ValueKind == JsonValueKind.True;

    /// <summary>作業の開始結果を束に登録する (始められなかったらエラーをそのままツール結果にする)。</summary>
    private static void StartOrFail(string callId, (List<AgentJob>? Jobs, string? Error) started, bool background, bool asList,
                                    List<Unit> units, Dictionary<string, string> results)
    {
        if (started.Jobs is { Count: > 0 } jobs) units.Add(new Unit(callId, jobs, background, asList));
        else                                     results[callId] = started.Error ?? ErrorJson("作業を始められませんでした");
    }

    /// <summary>重い作業の確認 (heavy ゲート)。確認前なら、ブロックする旨の JSON を返す (通してよければ null)。
    /// 見積もりには、前の依頼から走り続けているバックグラウンドの作業も含める。</summary>
    private string? HeavyBlock(int addBudget, bool forceHeavy)
    {
        var projected = System.Math.Max(_committedBudget, _jobs.RunningBudget) + addBudget;
        var heavy = forceHeavy || _planHeavy || projected >= HeavyToolCallThreshold;
        if (!heavy || _heavyConfirmed) return null;
        return JsonOut(new
        {
            error       = "heavy_gate",
            instruction = "重い作業です。実行の前に ask_user で A=そのまま実施 / B=範囲を絞った軽量版 / C=別案 を提示して確認を取ってください。",
            projected_budget = projected,
        });
    }

    /// <summary>Worker のタスク 1 件を作業として始める (区画も作る)。</summary>
    private AgentJob StartTaskJob(TaskSpec spec)
    {
        AgentJob? self = null;
        var section = _host.BeginWorkSection(string.IsNullOrEmpty(spec.Goal) ? spec.Id : spec.Goal,
                                             () => { if (self is not null) _jobs.Cancel(self); });
        self = _jobs.Start(_jobs.NextId(), "task", spec.Goal, spec.Limits.MaxToolCalls, section.Note, async (job, jct) =>
        {
            var r = await _dispatch(spec, section, jct).ConfigureAwait(true);
            string? listId = null;
            if (r.Threads is { Count: > 0 } threads)
            {
                listId = "L" + (++_threadListSeq);
                _threadLists[listId] = threads;
            }
            return (JsonOut(new
            {
                job_id          = job.Id,
                id              = r.Id,
                status          = r.Status.ToString().ToLowerInvariant(),
                finding         = r.Finding,
                evidence_ids    = r.EvidenceIds,
                tool_calls_used = r.ToolCallsUsed,
                thread_list_id    = listId,
                thread_list_count = r.Threads?.Count,
            }), null);
        });
        return self;
    }

    /// <summary>dispatch_task: タスク解決・リトライ上限・heavy ゲート判定・予算予約まで済ませて、作業を始める。</summary>
    private (List<AgentJob>? Jobs, string? Error) StartDispatch(JsonElement args)
    {
        // タスク解決: id が plan にあればそれを使う。無ければ ad-hoc。
        var id   = TryStr(args, "id");
        PlanItem? planItem = (id is not null) ? _plan.Find(p => p.Id == id) : null;

        var goal   = planItem?.Goal ?? TryStr(args, "goal") ?? "";
        var hint   = TryStr(args, "context_hint") ?? planItem?.Hint ?? "";
        var limits = planItem?.Limits ?? ParseLimits(args);
        var taskId = id ?? planItem?.Id ?? $"adhoc{_dispatchCounts.Count + 1}";

        if (string.IsNullOrWhiteSpace(goal))
            return (null, ErrorJson("goal が空です (id が plan に無い場合は goal が必須)"));

        // リトライ上限 (D9)。
        _dispatchCounts.TryGetValue(taskId, out var count);
        if (count >= MaxDispatch)
            return (null, JsonOut(new { status = "failed", finding = $"タスク {taskId} は再委譲上限 ({MaxDispatch}) に達しました。別アプローチか skip を検討してください。" }));

        // heavy ゲート (累積予算 + plan 宣言)。確認前はブロック (D11/レビュー②)。
        if (HeavyBlock(limits.MaxToolCalls, limits.ScanBreadth == ScanBreadth.AllBoards || limits.ReadsFullThread) is { } block)
            return (null, block);

        // 予算を予約してから始める。
        _dispatchCounts[taskId] = count + 1;
        _committedBudget += limits.MaxToolCalls;
        return (new List<AgentJob> { StartTaskJob(new TaskSpec(taskId, goal, hint, limits, _currentUserText)) }, null);
    }

    /// <summary>dispatch_each: 同じ作業を対象ごとの Worker に分けて同時に始める。</summary>
    private (List<AgentJob>? Jobs, string? Error) StartDispatchEach(JsonElement args)
    {
        var template = TryStr(args, "goal") ?? "";
        var hint     = TryStr(args, "context_hint") ?? "";
        var items    = StrArray(args, "items");
        if (string.IsNullOrWhiteSpace(template)) return (null, ErrorJson("goal が空です"));
        if (items.Count == 0) return (null, ErrorJson("items が空です (対象を 1 つ以上)"));
        if (items.Count > MaxEachItems)
            return (null, ErrorJson($"items が多すぎます ({items.Count} 個。上限 {MaxEachItems})。対象を絞るか、複数回に分けてください。"));

        var limits = ParseLimits(args);
        if (HeavyBlock(limits.MaxToolCalls * items.Count, limits.ScanBreadth == ScanBreadth.AllBoards || limits.ReadsFullThread) is { } block)
            return (null, block);

        var jobs = new List<AgentJob>(items.Count);
        var baseId = $"each{_dispatchCounts.Count + 1}";
        _dispatchCounts[baseId] = 1;
        for (var i = 0; i < items.Count; i++)
        {
            var goal = template.Contains("{item}", System.StringComparison.Ordinal)
                ? template.Replace("{item}", items[i], System.StringComparison.Ordinal)
                : template + "\n対象: " + items[i];
            _committedBudget += limits.MaxToolCalls;
            jobs.Add(StartTaskJob(new TaskSpec($"{baseId}-{i + 1}", goal, hint, limits, _currentUserText)));
        }
        return (jobs, null);
    }

    /// <summary>consult: 観点を変えた複数の担当に同時に考えさせる (ツールなしの 1 回呼び出し)。</summary>
    private (List<AgentJob>? Jobs, string? Error) StartConsult(JsonElement args, string argsJson)
    {
        var task     = TryStr(args, "task") ?? "";
        var material = TryStr(args, "material") ?? "";
        if (string.IsNullOrWhiteSpace(task)) return (null, ErrorJson("task が空です (何を作るか / 何を検討するかを書く)"));

        var perspectives = new List<ParallelOps.Perspective>();
        if (args.TryGetProperty("perspectives", out var ps) && ps.ValueKind == JsonValueKind.Array)
            foreach (var p in ps.EnumerateArray())
            {
                var instruction = TryStr(p, "instruction") ?? (p.ValueKind == JsonValueKind.String ? p.GetString() : null) ?? "";
                if (string.IsNullOrWhiteSpace(instruction)) continue;
                var name = TryStr(p, "name") is { Length: > 0 } n ? n : $"観点{perspectives.Count + 1}";
                var critic = (TryStr(p, "role") ?? "").Trim().ToLowerInvariant() is "critic" or "指摘";
                perspectives.Add(new ParallelOps.Perspective(name, instruction.Trim(), critic));
            }

        // 観点は 2 つ以上で、互いに違う指示であること (同じ指示を複数回投げても似た案しか出ない)
        var distinct = perspectives.GroupBy(p => Normalize(p.Instruction)).Select(g => g.First()).ToList();
        if (distinct.Count < 2)
            return (null, ErrorJson("perspectives は、互いに違う指示の観点を 2 つ以上指定してください (同じ指示を並べても似た案しか出ません)。"));
        if (distinct.All(p => p.Critic))
            return (null, ErrorJson("perspectives が指摘役だけです。案を出す観点を 1 つ以上入れてください。"));

        var max = MaxPerspectives;
        string? note = null;
        if (distinct.Count > max)
        {
            note = $"観点が多すぎるため先頭の {max} 個だけ実行した (指定 {distinct.Count} 個)。";
            distinct = distinct.Take(max).ToList();
            if (distinct.All(p => p.Critic)) return (null, ErrorJson($"観点は {max} 個までです。案を出す観点を先頭側に入れてください。"));
        }

        var numbers = new List<long>();
        if (args.TryGetProperty("post_numbers", out var pn) && pn.ValueKind == JsonValueKind.Array)
            foreach (var e in pn.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var v)) numbers.Add(v);
                else if (e.ValueKind == JsonValueKind.String && long.TryParse(e.GetString(), out var v2)) numbers.Add(v2);

        var req = new ParallelOps.ConsultRequest(task, material, distinct, numbers, TryStr(args, "thread_url"), _currentUserText, argsJson);
        var thread = _runtime.Thread;   // 開始時のスレに固定

        AgentJob? self = null;
        var sections = new List<IWorkSection>(distinct.Count);
        foreach (var p in distinct)
            sections.Add(_host.BeginWorkSection((p.Critic ? "指摘: " : "観点: ") + p.Name, () => { if (self is not null) _jobs.Cancel(self); }));

        _committedBudget += distinct.Count;
        self = _jobs.Start(_jobs.NextId(), "consult", "多観点の検討: " + task, distinct.Count,
                           text => { foreach (var s in sections) s.Note(text); },
                           async (job, jct) =>
        {
            var (result, shrink) = await _ops.ConsultAsync(req, thread, sections, jct).ConfigureAwait(true);
            return (WithHead(result, job.Id, note), shrink);
        });
        return (new List<AgentJob> { self }, null);
    }

    /// <summary>consult の観点の数の上限 (Worker 側の枠の数に合わせ、1 巡で終わるようにする。2〜<see cref="ParallelOps.MaxPerspectives"/>)。</summary>
    private int MaxPerspectives => System.Math.Clamp(_llm.WorkerSlots, 2, ParallelOps.MaxPerspectives);

    /// <summary>map_thread: スレを区間に分け、区間ごとの処理を同時に走らせる。</summary>
    private async Task<(List<AgentJob>? Jobs, string? Error)> StartMapAsync(JsonElement args, string argsJson, CancellationToken ct)
    {
        var instruction = TryStr(args, "instruction") ?? "";
        if (string.IsNullOrWhiteSpace(instruction)) return (null, ErrorJson("instruction が空です (各まとまりでやることを書く)"));
        var chunkSize = TryInt(args, "chunk_size") ?? 0;   // 0 = 自動 (枠の数とレス数から決める)

        var (plan, error) = await _ops.PrepareMapAsync(_runtime.Thread, TryStr(args, "thread_url"), instruction, chunkSize,
                                                       TryLong(args, "start"), TryLong(args, "end"), ct).ConfigureAwait(true);
        if (plan is null) return (null, ErrorJson(error ?? "スレを読み込めませんでした"));

        // 重さ = LLM 呼び出しの回数 (区間数)。多ければ実行前に確認を取る
        var chunks = plan.Chunks.Count;
        if (plan.TotalPosts > MapHeavyPosts && !_heavyConfirmed)
            return (null, JsonOut(new
            {
                error       = "heavy_gate",
                instruction = $"重い作業です (スレ {plan.TotalPosts} レスを {chunks} のまとまりに分け、LLM を約 {chunks} 回呼びます)。" +
                              "実行の前に ask_user で A=そのまま実施 / B=範囲を絞る (start / end) / C=別案 を提示して確認を取ってください。",
                llm_calls   = chunks,
            }));

        AgentJob? self = null;
        var section = _host.BeginWorkSection($"分割処理 ({chunks} まとまり): {instruction}", () => { if (self is not null) _jobs.Cancel(self); });
        _committedBudget += chunks;
        var userRequest = _currentUserText;
        self = _jobs.Start(_jobs.NextId(), "map", "分割処理: " + instruction, chunks, section.Note, async (job, jct) =>
        {
            var (result, shrink) = await _ops.RunMapAsync(
                plan, section,
                title => _host.BeginWorkSection(title, () => { if (self is not null) _jobs.Cancel(self); }, collapseWhenDone: true),
                userRequest, argsJson, jct).ConfigureAwait(true);
            return (WithHead(result, job.Id, null), shrink);
        });
        return (new List<AgentJob> { self }, null);
    }

    /// <summary>結果の JSON オブジェクトの先頭に job_id (と注記) を足す。</summary>
    private static string WithHead(string json, string jobId, string? note)
    {
        var t = json.TrimStart();
        if (t.Length < 2 || t[0] != '{') return json;
        var head = "\"job_id\":" + JsonSerializer.Serialize(jobId, JsonOpts) +
                   (note is null ? "" : ",\"note\":" + JsonSerializer.Serialize(note, JsonOpts));
        return t[1..].TrimStart().StartsWith('}') ? "{" + head + t[1..] : "{" + head + "," + t[1..];
    }

    // ---- 作業の結果 ----

    /// <summary>ツール呼び出し 1 件の結果。束の作業がすべて完了していればその結果 (渡し済みにする)、
    /// 完了していないもの (background 指定 / ユーザの発言で待ちを打ち切った) は「実行中」の控えにしてバックグラウンドへ回す。</summary>
    private string UnitResult(Unit u)
    {
        string One(AgentJob j)
        {
            if (j.Completed)
            {
                j.Delivered = true;
                return j.Result;
            }
            if (!j.Detached)
            {
                j.Detached = true;
                j.Note?.Invoke("バックグラウンド");
            }
            return JsonOut(new
            {
                job_id = j.Id,
                status = "running",
                note   = "バックグラウンドで実行中。完了すると結果が [システム通知] として届く (wait_tasks で待つこともできる)。",
            });
        }
        if (!u.AsList) return One(u.Jobs[0]);
        return "{\"results\":[" + string.Join(",", u.Jobs.Select(One)) + "]}";
    }

    private string CheckTasksJson()
    {
        var list = _jobs.All.Where(j => !j.Completed || !j.Delivered).Select(j => new
        {
            job_id = j.Id,
            kind   = j.Kind,
            title  = Short(j.Title, 80),
            status = j.Completed ? "finished (結果は未受領。wait_tasks で受け取れる)" : "running",
        }).ToList();
        return JsonOut(new { tasks = list, note = list.Count == 0 ? "実行中・未受領の作業はありません。" : null });
    }

    /// <summary>wait_tasks の対象: job_ids の指定があればそれ、無ければ実行中または結果未受領の作業すべて。</summary>
    private List<AgentJob> WaitTargets(JsonElement args)
    {
        var ids = StrArray(args, "job_ids");
        return ids.Count > 0
            ? ids.Select(id => _jobs.Find(id)).Where(j => j is not null && !(j.Completed && j.Delivered)).Select(j => j!).Distinct().ToList()
            : _jobs.All.Where(j => !j.Completed || !j.Delivered).ToList();
    }

    private string CancelTask(string? jobId)
    {
        var job = _jobs.Find(jobId);
        if (job is null) return ErrorJson($"作業 \"{jobId}\" は見つかりません (check_tasks で確認できる)");
        if (!_jobs.Cancel(job)) return JsonOut(new { job_id = job.Id, note = "既に完了しています。" });
        job.Delivered = true;   // 中止の結果は改めて通知しない
        return JsonOut(new { job_id = job.Id, status = "cancelled", note = "中止しました。" });
    }

    // ---- アプリの画面操作 ----

    /// <summary>open_thread_in_app / open_board_in_app / open_thread_list_in_app。
    /// 一覧は、Worker が報告した候補 (list_id) を指定すればその中身で開く (URL を書き写させない)。</summary>
    private async Task<string> OpenInAppAsync(string name, JsonElement args, string argsJson, CancellationToken ct)
    {
        if (name == "open_thread_list_in_app" && TryStr(args, "list_id") is { Length: > 0 } listId)
        {
            if (!_threadLists.TryGetValue(listId, out var threads))
                return ErrorJson($"list_id \"{listId}\" は見つかりません (使えるのは Worker の結果の thread_list_id: {string.Join(", ", _threadLists.Keys)})");
            argsJson = JsonOut(new
            {
                title   = TryStr(args, "title") ?? "AI 検索結果",
                threads = threads.Select(t => new { thread_url = t.ThreadUrl, title = t.Title, post_count = t.PostCount }),
            });
        }
        return await _runtime.ExecuteAppControlAsync(name, argsJson, ct).ConfigureAwait(true);
    }

    // ---- parsing helpers ----

    private List<PlanItem> ParseTasks(string? argsJson)
    {
        var list = new List<PlanItem>();
        var args = ParseObject(argsJson);
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array)
        {
            var n = 0;
            foreach (var t in tasks.EnumerateArray())
            {
                n++;
                var id   = TryStr(t, "id") ?? $"t{n}";
                var goal = TryStr(t, "goal") ?? "";
                var hint = TryStr(t, "hint") ?? TryStr(t, "context_hint") ?? "";
                list.Add(new PlanItem(id, goal, hint, ParseLimits(t)));
            }
        }
        return list;
    }

    /// <summary>タスクの予算。スキャン幅 (と全読みか) からプログラムが決める (<see cref="Limits.For"/>)。
    /// max_tool_calls が明示されたときだけそれで上書きする (モデルに予算の計算はさせない)。</summary>
    private static Limits ParseLimits(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return Limits.Default;
        var breadth = ScanBreadth.Single;
        if (el.TryGetProperty("scan_breadth", out var b) && b.ValueKind == JsonValueKind.String)
            breadth = ParseBreadth(b.GetString());
        var full   = el.TryGetProperty("reads_full_thread", out var f) && f.ValueKind == JsonValueKind.True;
        var limits = Limits.For(breadth, full);
        if (el.TryGetProperty("max_tool_calls", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var mi))
            limits = limits with { MaxToolCalls = System.Math.Clamp(mi, 1, 256) };
        return limits;
    }

    private static ScanBreadth ParseBreadth(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "few"        => ScanBreadth.Few,
        "many"       => ScanBreadth.Many,
        "all_boards" => ScanBreadth.AllBoards,
        _            => ScanBreadth.Single,
    };

    private PlanView BuildPlanView()
    {
        var items = new List<PlanItemView>(_plan.Count);
        foreach (var p in _plan)
            items.Add(new PlanItemView(p.Id, p.Goal, _dispatchCounts.ContainsKey(p.Id)));
        return new PlanView(items);
    }

    private static JsonElement ParseObject(string? json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.Clone();
        }
        catch { return default; }
    }

    private static string? TryStr(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static long? TryLong(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s)) return s;
        return null;
    }

    private static int? TryInt(JsonElement el, string name)
        => TryLong(el, name) is { } v && v is >= int.MinValue and <= int.MaxValue ? (int)v : null;

    private static List<string> StrArray(JsonElement el, string name)
    {
        var list = new List<string>();
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var e in arr.EnumerateArray())
                if (e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString())) list.Add(e.GetString()!.Trim());
        return list;
    }

    /// <summary>比較用の正規化 (空白と大文字小文字の違いを無視)。</summary>
    private static string Normalize(string s) => new string(s.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToLowerInvariant();

    private static string Short(string s, int max)
    {
        s = (s ?? "").Replace('\n', ' ').Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    // ---- tool definitions ----

    private IReadOnlyList<object> StrategistToolDefs()
    {
        var background = new { type = "boolean", description = "true で完了を待たずに job_id だけ受け取り、先へ進む (結果は後で通知される)。通常は省略 (完了まで待つ)。" };
        var defs = new List<object>
        {
            Fn("create_plan", "依頼を複数タスクに分割した計画を宣言する。複雑な依頼の最初に呼ぶ。単純な依頼なら呼ばず dispatch_task を直接使ってよい。", new
            {
                type = "object",
                properties = new
                {
                    tasks = new
                    {
                        type  = "array",
                        description = "タスク配列。",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                id    = new { type = "string", description = "タスク id (任意・短い識別子)。" },
                                goal  = new { type = "string", description = "このタスクのゴール (自然文)。何を持ち帰れば完了かまで書く。" },
                                hint  = new { type = "string", description = "解くための文脈ヒント (前タスクの finding 抜粋・別名・対象板など)。" },
                                scan_breadth      = new { type = "string", @enum = BreadthValues, description = BreadthDescription },
                                reads_full_thread = new { type = "boolean", description = "スレを最初から最後まで全部読むタスクなら true (予算が増える)。大きなスレは map_thread を使う。" },
                                max_tool_calls    = new { type = "integer", description = "通常は省略 (予算は scan_breadth から自動で決まる)。特別に変えたいときだけ指定 (1〜256)。" },
                            },
                            required = new[] { "goal" },
                        },
                    },
                },
                required = new[] { "tasks" },
            }),
            Fn("revise_plan", "計画を作り直す (タスクの追加 / 差し替え)。実行中に方針を変えるときに呼ぶ。", new
            {
                type = "object",
                properties = new
                {
                    tasks = new { type = "array", description = "新しいタスク配列 (create_plan と同形式)。", items = new { type = "object" } },
                },
                required = new[] { "tasks" },
            }),
            Fn("dispatch_task", "1 タスクを Worker に委譲して実行し、finding (報告) を受け取る。plan のタスク id を指定するか、id 無しで goal を直接渡す (= 単純依頼の近道)。" +
                                "Worker にはユーザの依頼の原文も渡る。互いに独立したタスクは 1 回の応答で複数呼ぶと同時に実行される。", new
            {
                type = "object",
                properties = new
                {
                    id           = new { type = "string", description = "plan のタスク id (指定時はそのタスクを実行)。" },
                    goal         = new { type = "string", description = "id 未指定時のタスクゴール。" },
                    context_hint = new { type = "string", description = "Worker に渡す文脈ヒント (前タスクの finding 抜粋・別名・対象板・thread_url など)。" },
                    scan_breadth      = new { type = "string", @enum = BreadthValues, description = BreadthDescription },
                    reads_full_thread = new { type = "boolean", description = "スレを最初から最後まで全部読むタスクなら true (予算が増える)。大きなスレは map_thread を使う。" },
                    max_tool_calls    = new { type = "integer", description = "通常は省略 (予算は scan_breadth から自動で決まる)。特別に変えたいときだけ指定 (1〜256)。" },
                    background,
                },
                required = System.Array.Empty<string>(),
            }),
            Fn("dispatch_each", "同じ作業を複数の対象 (スレ・板・検索語など) に対して行う。対象ごとに Worker が 1 つ立ち、同時に実行される。結果は対象の順の results 配列。", new
            {
                type = "object",
                properties = new
                {
                    goal         = new { type = "string", description = "作業の雛形。{item} が各対象に置き換わる (例: 「{item} のスレの直近の話題を 3 点にまとめる」)。" },
                    items        = new { type = "array", description = $"対象の一覧 (スレ URL・板名・検索語など。最大 {MaxEachItems} 個)。", items = new { type = "string" } },
                    context_hint = new { type = "string", description = "全 Worker に共通で渡す文脈ヒント。" },
                    scan_breadth      = new { type = "string", @enum = BreadthValues, description = "対象 1 つあたりの調べる範囲。" + BreadthDescription },
                    background,
                },
                required = new[] { "goal", "items" },
            }),
            Fn("map_thread", "大きなスレ全体 (または範囲) を話題のまとまりに分け、まとまりごとに同じ指示を同時に実行して結果を受け取る (最後の統合はあなたが行う)。" +
                             "分け方: 返信でつながったレスは 1 本のツリーとしてまとめ、返信の無い単発レスは数十件ずつ束ねる (話が途中で切れない)。" +
                             "スレ全体の要約・論点整理・特定の話題を全部拾う等に使う。レスの本文はアプリが各まとまりに渡すので Worker の読み取りは要らない。", new
            {
                type = "object",
                properties = new
                {
                    instruction = new { type = "string", description = "各まとまりでやること (例: 「話題と主な意見を、根拠のレス番号つきで抜き出す」)。" },
                    thread_url  = new { type = "string", description = "対象スレの URL (省略時は今のスレ)。" },
                    start       = new { type = "integer", description = "範囲を絞るときの開始レス番号 (省略時は最初から)。" },
                    end         = new { type = "integer", description = "範囲を絞るときの終了レス番号 (省略時は最後まで)。" },
                    chunk_size  = new { type = "integer", description = "単発レスを束ねる件数。通常は省略 (アプリが、同時に実行できる数とレス数から 20〜50 の範囲で決める)。ツリーの分け方には影響しない。" },
                    background,
                },
                required = new[] { "instruction" },
            }),
            Fn("consult", "調べるのではなく考える作業 (翻訳・返信文や文章の作成と推敲・意見や判断) を、観点を変えた複数の担当に同時に考えさせる。" +
                          "返ってくる drafts は素材。並べたり足し合わせたりせず、あなたが良い部分を選んで成果物を 1 つ書き直す。", new
            {
                type = "object",
                properties = new
                {
                    task     = new { type = "string", description = "何を作るか / 何を検討するか (例: 「次の日本語を、reddit のコメントへの返信として英訳する」)。" },
                    material = new { type = "string", description = "素材の全文 (訳す文・推敲する文・判断の前提など)。担当は会話を見られないので省略しない。" },
                    perspectives = new
                    {
                        type        = "array",
                        description = $"観点の一覧 (2〜{MaxPerspectives} 個)。観点ごとに指示を変えること (同じ指示を並べても似た案しか出ない)。",
                        items       = new
                        {
                            type       = "object",
                            properties = new
                            {
                                name        = new { type = "string", description = "観点の短い名前 (例: 「原文に忠実」「口語で自然」)。" },
                                instruction = new { type = "string", description = "この担当への具体的な指示 (どういう観点・方針で作るか)。" },
                                role        = new { type = "string", @enum = new[] { "draft", "critic" }, description = "draft=案を出す (既定) / critic=案は作らず、素材の問題点を指摘する。" },
                            },
                            required = new[] { "name", "instruction" },
                        },
                    },
                    post_numbers = new { type = "array", description = "素材に添えるレスの番号 (返信先のレスなど)。本文はアプリが取得して各担当に渡す。", items = new { type = "integer" } },
                    thread_url   = new { type = "string", description = "post_numbers のスレの URL (省略時は今のスレ)。" },
                    background,
                },
                required = new[] { "task", "material", "perspectives" },
            }),
            Fn("check_tasks", "バックグラウンドの作業 (実行中 / 完了して結果が未受領) の一覧を返す。", new { type = "object", properties = new { } }),
            Fn("wait_tasks", "バックグラウンドの作業の完了を待って結果を受け取る。", new
            {
                type = "object",
                properties = new { job_ids = new { type = "array", description = "待つ作業の job_id (省略時は全部)。", items = new { type = "string" } } },
            }),
            Fn("cancel_task", "不要になったバックグラウンドの作業を中止する。", new
            {
                type = "object",
                properties = new { job_id = new { type = "string", description = "中止する作業の job_id。" } },
                required = new[] { "job_id" },
            }),
            Fn("ask_user", "ユーザに確認 / 質問してターンを終了する。重い作業前の A/B/C 確認や、依頼が曖昧なときに使う。", new
            {
                type = "object",
                properties = new { message = new { type = "string", description = "ユーザに見せる確認 / 質問文。" } },
                required = new[] { "message" },
            }),
            Fn("recall_archive", "finding の evidence id から原文を id 指定で引く (最終回答で逐語引用したいとき)。", new
            {
                type = "object",
                properties = new { id = new { type = "string", description = "エントリ id (= \"aN\")。" } },
                required = new[] { "id" },
            }),
        };

        // アプリの画面を操作するツール (スレの toolset があるときだけ)
        if (_runtime.Thread is not null)
        {
            defs.Add(Fn("open_thread_in_app", "スレをアプリのスレ表示ペインで開く。ユーザが見たい (開いて / 見せて) 依頼なら、報告で済ませず必ず呼ぶ。", new
            {
                type = "object",
                properties = new { thread_url = new { type = "string", description = "スレの URL (Worker の finding にあるもの)。" } },
                required = new[] { "thread_url" },
            }));
            defs.Add(Fn("open_board_in_app", "板をアプリのスレ一覧ペインで開く。ユーザが板を見たい依頼なら必ず呼ぶ。", new
            {
                type = "object",
                properties = new { board_url = new { type = "string", description = "板の URL (Worker の finding にあるもの)。" } },
                required = new[] { "board_url" },
            }));
            defs.Add(Fn("open_thread_list_in_app", "複数のスレを 1 つのタブに並べてアプリに表示する (関連スレを集める依頼の結果を出す)。" +
                                                   "Worker の結果に thread_list_id があれば list_id に渡す (URL を書き写さない)。", new
            {
                type = "object",
                properties = new
                {
                    title   = new { type = "string", description = "タブの見出し (例: 「鬼滅の刃 関連スレ」)。" },
                    list_id = new { type = "string", description = "Worker の結果の thread_list_id (例: \"L1\")。" },
                    threads = new
                    {
                        type        = "array",
                        description = "list_id が無いときだけ: 表示するスレ。",
                        items       = new
                        {
                            type       = "object",
                            properties = new
                            {
                                thread_url = new { type = "string" },
                                title      = new { type = "string" },
                                post_count = new { type = "integer" },
                            },
                            required = new[] { "thread_url" },
                        },
                    },
                },
                required = new[] { "title" },
            }));
        }
        return defs;
    }

    private static readonly string[] BreadthValues = { "single", "few", "many", "all_boards" };
    private static readonly string BreadthDescription =
        $"調べる範囲。single=1 スレ / 1 板 (予算 {Limits.BudgetFor(ScanBreadth.Single, false)} 回)、few=2〜4 板 ({Limits.BudgetFor(ScanBreadth.Few, false)})、" +
        $"many=5 板以上 ({Limits.BudgetFor(ScanBreadth.Many, false)})、all_boards=全板 ({Limits.BudgetFor(ScanBreadth.AllBoards, false)}・要確認)。既定 single。";

    private static object Fn(string name, string description, object parameters) => new
    {
        type     = "function",
        function = new { name, description, parameters },
    };

    // ---- json out ----

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static string JsonOut(object o) => JsonSerializer.Serialize(o, JsonOpts);
    private static string ErrorJson(string message) => JsonSerializer.Serialize(new { error = message }, JsonOpts);
}
