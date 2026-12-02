using ChBrowser.Models;
using ChBrowser.Services.Llm;

namespace ChBrowser.Services.Agent;

/// <summary>エージェントが LLM を 1 回呼ぶ関数 (= <see cref="LlmClient.ChatStreamAsync"/> と同じ形。検証では偽物に差し替える)。</summary>
public delegate Task<LlmChatResult> AgentChatFn(
    LlmSettings settings, IReadOnlyList<LlmChatMessage> messages, System.Action<string> onDelta,
    IReadOnlyList<object>? tools, CancellationToken ct, IReadOnlyDictionary<string, object?>? extraBody);

/// <summary>エージェントの LLM 呼び出しの窓口。同時に投げる数を LLM プロファイルの同時実行数に収める。
///
/// <list type="bullet">
/// <item><description>枠はプロファイル単位 (<see cref="LlmConcurrency"/>) で、NG 判定 AI・AI 翻訳とも共有する。</description></item>
/// <item><description>枠を持つのは LLM を 1 回呼んでいる間だけ。ツールの実行中や Worker の完了待ちの間は持たない
///   (同時実行数 1 でも Strategist と Worker が 1 つの枠を交互に使って進む)。</description></item>
/// <item><description>Strategist と Worker が同じプロファイルなら、Worker (分割処理・多観点の呼び出しを含む) が同時に使えるのは
///   「同時実行数 − 1」本 (最低 1 本)。残りの 1 枠は Strategist のために空けておく。別プロファイルなら Worker は自分の同時実行数いっぱいまで。</description></item>
/// <item><description>Strategist が枠を待っている間は、Worker は新しく枠を取りに行かない (ユーザへの応答を Worker の列の後ろに回さない)。</description></item>
/// </list>
///
/// <para>呼び出しごとに、開始 (枠の待ち時間・その時点で同時に走っている本数) と終了 (所要時間・出力の量) をログに書く
/// (アプリのログウィンドウで、実際に同時に走っているかを確かめられる)。</para></summary>
public sealed class AgentLlm
{
    private readonly AgentChatFn   _chat;
    private readonly SemaphoreSlim _workerSlots;
    private readonly bool          _sameProfile;
    private readonly object        _lock = new();
    private int                    _strategistWaiting;
    private TaskCompletionSource   _strategistIdle = Completed();
    private int                    _inFlight;         // 今 LLM を呼んでいる本数 (Strategist + Worker 側)
    private int                    _workerInFlight;   // そのうち Worker 側
    private static int             _callSeq;

    /// <summary>今 LLM を呼んでいる Worker 側の本数 (区画の進捗表示用)。</summary>
    public int WorkerInFlight => Volatile.Read(ref _workerInFlight);

    /// <summary>LLM を 1 回呼ぶ (枠は取得済み)。開始と終了をログに書く。</summary>
    private async Task<LlmChatResult> CallAsync(bool strategist, LlmSettings settings, long waitedMs,
        IReadOnlyList<LlmChatMessage> messages, System.Action<string> onDelta, IReadOnlyList<object>? tools,
        CancellationToken ct, IReadOnlyDictionary<string, object?>? extraBody)
    {
        var id    = Interlocked.Increment(ref _callSeq);
        var role  = strategist ? "Strategist" : "Worker";
        var all   = Interlocked.Increment(ref _inFlight);
        var wk    = strategist ? WorkerInFlight : Interlocked.Increment(ref _workerInFlight);
        var log   = ChBrowser.Services.Logging.LogService.Instance;
        var limit = System.Math.Clamp(settings.Concurrency, 1, LlmProfile.MaxConcurrency);
        log.Write($"[agent-llm] #{id} 開始 {role} 枠待ち {waitedMs}ms / 同時実行中 {all} 本 (うち Worker 側 {wk}・Worker 側の上限 {WorkerSlots}・プロファイルの同時実行数 {limit})");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var outcome = "中断";
        try
        {
            var r = await _chat(settings, messages, onDelta, tools, ct, extraBody).ConfigureAwait(true);
            outcome = r.Ok
                ? $"出力 {r.Content?.Length ?? 0} 文字" + (r.ToolCalls.Count > 0 ? $" + ツール呼び出し {r.ToolCalls.Count} 件" : "")
                : $"失敗: {r.Error}";
            return r;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
            if (!strategist) Interlocked.Decrement(ref _workerInFlight);
            log.Write($"[agent-llm] #{id} 終了 {role} {sw.ElapsedMilliseconds / 1000.0:F1}秒 {outcome}");
        }
    }

    public LlmSettings StrategistSettings { get; }
    public LlmSettings WorkerSettings     { get; }

    /// <summary>Worker 側の LLM 呼び出しを同時に走らせられる数 (1 以上)。</summary>
    public int WorkerSlots { get; }

    public AgentLlm(AgentChatFn chat, LlmSettings strategistSettings, LlmSettings workerSettings)
    {
        _chat              = chat;
        StrategistSettings = strategistSettings;
        WorkerSettings     = workerSettings;
        _sameProfile       = ProfileKey(strategistSettings) == ProfileKey(workerSettings);
        var n              = System.Math.Clamp(workerSettings.Concurrency, 1, LlmProfile.MaxConcurrency);
        WorkerSlots        = _sameProfile ? System.Math.Max(1, n - 1) : n;
        _workerSlots       = new SemaphoreSlim(WorkerSlots);
    }

    private static string ProfileKey(LlmSettings s) => !string.IsNullOrEmpty(s.ProfileId) ? s.ProfileId : $"{s.ApiUrl}|{s.Model}";

    private static TaskCompletionSource Completed()
    {
        var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        t.SetResult();
        return t;
    }

    /// <summary>Strategist の LLM 呼び出し (枠の順番待ちでは Worker より先)。</summary>
    public async Task<LlmChatResult> StrategistChatAsync(
        IReadOnlyList<LlmChatMessage> messages, System.Action<string> onDelta, IReadOnlyList<object>? tools,
        CancellationToken ct, IReadOnlyDictionary<string, object?>? extraBody = null)
    {
        var gate = LlmConcurrency.Gate(StrategistSettings);
        var waitSw = System.Diagnostics.Stopwatch.StartNew();
        lock (_lock)
        {
            if (_strategistWaiting++ == 0)
                _strategistIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(true);
        }
        finally
        {
            lock (_lock)
            {
                if (--_strategistWaiting == 0) _strategistIdle.TrySetResult();
            }
        }
        try
        {
            return await CallAsync(true, StrategistSettings, waitSw.ElapsedMilliseconds, messages, onDelta, tools, ct, extraBody).ConfigureAwait(true);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Worker 側の LLM 呼び出し (Worker の ReAct の各ラウンド・分割処理の各区間・多観点の各案)。
    /// <paramref name="onWaiting"/> は枠の空きを待つことになったとき true、取れたとき false で呼ばれる (区画に「待機中」を出す用)。</summary>
    public async Task<LlmChatResult> WorkerChatAsync(
        IReadOnlyList<LlmChatMessage> messages, System.Action<string> onDelta, IReadOnlyList<object>? tools,
        CancellationToken ct, IReadOnlyDictionary<string, object?>? extraBody = null, System.Action<bool>? onWaiting = null)
    {
        var waited = false;
        var waitSw = System.Diagnostics.Stopwatch.StartNew();
        if (!_workerSlots.Wait(0))
        {
            waited = true;
            onWaiting?.Invoke(true);
            await _workerSlots.WaitAsync(ct).ConfigureAwait(true);
        }
        try
        {
            var gate = LlmConcurrency.Gate(WorkerSettings);
            if (_sameProfile)
            {
                // Strategist が枠を待っているなら先に行かせる
                while (true)
                {
                    Task idle;
                    lock (_lock) idle = _strategistWaiting > 0 ? _strategistIdle.Task : Task.CompletedTask;
                    if (idle.IsCompleted) break;
                    if (!waited) { waited = true; onWaiting?.Invoke(true); }
                    await idle.WaitAsync(ct).ConfigureAwait(true);
                }
            }
            if (!gate.Wait(0))
            {
                if (!waited) { waited = true; onWaiting?.Invoke(true); }
                await gate.WaitAsync(ct).ConfigureAwait(true);
            }
            try
            {
                if (waited) onWaiting?.Invoke(false);
                return await CallAsync(false, WorkerSettings, waitSw.ElapsedMilliseconds, messages, onDelta, tools, ct, extraBody).ConfigureAwait(true);
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            _workerSlots.Release();
        }
    }
}
