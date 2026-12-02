using System.Text.Json;

namespace ChBrowser.Services.Agent;

/// <summary>エンジンが走らせている作業 1 件 (Worker のタスク / 分割処理 / 多観点の検討)。
/// Strategist のツール呼び出しから始まり、完了を待ってもらえる場合 (フォアグラウンド) と、
/// 待たれずに走り続ける場合 (バックグラウンド) がある。どちらも同じ登録簿 (<see cref="AgentJobs"/>) に載る。</summary>
public sealed class AgentJob
{
    public required string Id    { get; init; }
    /// <summary>種類 (task / map / consult)。</summary>
    public required string Kind  { get; init; }
    public required string Title { get; init; }
    /// <summary>重い作業の判定に使う見積もり (ツール回数 / LLM 呼び出し回数)。</summary>
    public int Budget { get; init; }

    internal CancellationTokenSource Cts { get; } = new();

    /// <summary>完了したか (結果が <see cref="Result"/> に入っている)。</summary>
    public bool Completed { get; internal set; }
    /// <summary>Strategist に返す結果 (JSON オブジェクトの文字列)。完了まで空。</summary>
    public string Result { get; internal set; } = "";
    /// <summary>結果を、ターンが終わった後の履歴に残す短い形 (多観点の各案の全文を次のターンに持ち越さないため)。無ければ null。</summary>
    public string? ShrinkTo { get; internal set; }
    /// <summary>結果を Strategist に渡し済みか (渡していない完了済みの作業は、後で通知として渡す)。</summary>
    public bool Delivered { get; set; }
    /// <summary>Strategist が完了を待たずに先へ進んだ作業か。</summary>
    public bool Detached { get; set; }
    /// <summary>ユーザ / Strategist が中止したか。</summary>
    public bool Cancelled { get; internal set; }

    /// <summary>完了を待つための Task (例外は投げない。中止・失敗も結果の JSON になる)。</summary>
    public Task Run { get; internal set; } = Task.CompletedTask;

    /// <summary>区画の見出しに状態を出す (「バックグラウンド」)。</summary>
    public System.Action<string>? Note { get; init; }
}

/// <summary>作業の登録簿。開始・完了・中止を管理する。すべて UI スレッド上の async 並行で動く前提 (ロックなし)。</summary>
public sealed class AgentJobs
{
    private readonly List<AgentJob> _jobs = new();
    private readonly System.Action  _onChanged;
    private int _seq;

    /// <param name="onChanged">作業の開始 / 完了のたびに呼ぶ (エンジンが稼働状況の通知と、通知ターンの開始判断に使う)。</param>
    public AgentJobs(System.Action onChanged) => _onChanged = onChanged;

    public IReadOnlyList<AgentJob> All => _jobs;

    public int RunningCount => _jobs.Count(j => !j.Completed);

    /// <summary>まだ終わっていない作業の見積もりの合計 (重い作業の判定用)。</summary>
    public int RunningBudget => _jobs.Where(j => !j.Completed).Sum(j => j.Budget);

    public string NextId() => "j" + (++_seq);

    /// <summary>作業を始める。<paramref name="body"/> は結果の JSON と、履歴に残す短い形 (任意) を返す。</summary>
    public AgentJob Start(string id, string kind, string title, int budget, System.Action<string>? note,
                          System.Func<AgentJob, CancellationToken, Task<(string Result, string? ShrinkTo)>> body)
    {
        var job = new AgentJob { Id = id, Kind = kind, Title = title, Budget = budget, Note = note };
        _jobs.Add(job);
        job.Run = RunAsync(job, body);
        _onChanged();
        return job;
    }

    private async Task RunAsync(AgentJob job, System.Func<AgentJob, CancellationToken, Task<(string Result, string? ShrinkTo)>> body)
    {
        string  result;
        string? shrink = null;
        try
        {
            (result, shrink) = await body(job, job.Cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            result = Json(new { job_id = job.Id, status = "cancelled", finding = "中止されたため未完了。" });
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[NewAgent] job {job.Id} 例外: {ex}");
            result = Json(new { job_id = job.Id, status = "failed", finding = $"作業中にエラーが発生した: {ex.Message}" });
        }
        job.Result    = result;
        job.ShrinkTo  = shrink;
        job.Completed = true;
        job.Cts.Dispose();
        _onChanged();
    }

    public AgentJob? Find(string? id) => id is null ? null : _jobs.Find(j => j.Id == id);

    /// <summary>作業 1 件を中止する。実行中でなければ false。</summary>
    public bool Cancel(AgentJob job)
    {
        if (job.Completed) return false;
        job.Cancelled = true;
        try { job.Cts.Cancel(); } catch (System.ObjectDisposedException) { }
        return true;
    }

    /// <summary>実行中の作業をすべて中止する (「停止」ボタン)。結果は通知しない (渡し済み扱い)。</summary>
    public void CancelAll()
    {
        foreach (var j in _jobs.ToArray())
        {
            if (j.Completed) continue;
            j.Delivered = true;
            Cancel(j);
        }
    }

    /// <summary>完了していて、まだ Strategist に渡していない作業。</summary>
    public List<AgentJob> UndeliveredFinished() => _jobs.Where(j => j.Completed && !j.Delivered).ToList();

    /// <summary>渡し済みの完了した作業を登録簿から外す (溜め込まない)。</summary>
    public void Prune() => _jobs.RemoveAll(j => j.Completed && j.Delivered);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string Json(object o) => JsonSerializer.Serialize(o, JsonOpts);
}
