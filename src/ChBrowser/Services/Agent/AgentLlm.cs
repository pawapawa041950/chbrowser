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
/// </list></summary>
public sealed class AgentLlm
{
    private readonly AgentChatFn   _chat;
    private readonly SemaphoreSlim _workerSlots;
    private readonly bool          _sameProfile;
    private readonly object        _lock = new();
    private int                    _strategistWaiting;
    private TaskCompletionSource   _strategistIdle = Completed();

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
            return await _chat(StrategistSettings, messages, onDelta, tools, ct, extraBody).ConfigureAwait(true);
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
                return await _chat(WorkerSettings, messages, onDelta, tools, ct, extraBody).ConfigureAwait(true);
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
