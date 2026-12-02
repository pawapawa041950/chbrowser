using System.Text.Json;
using ChBrowser.Services.Llm;

namespace ChBrowser.Services.Agent;

/// <summary>L1 ツール実行ランタイム (LLM なし・純粋コード)。doc/ai-agent-design.md §2.2 / §4.5 (D1 / D5)。
///
/// <para>Worker からの 1 ツール呼び出しを <b>検証・実行・正規化・archive 記録 (id 返却)</b> して
/// <see cref="ToolOutput"/> を返す。estimate ゲートは持たない (= heavy 判定は L3 ポリシー)。
/// 生の tool 出力は全文を archive に置き、Worker へは上限トークン数に収めた結果 + archive id を返す
/// (= 1 回の結果で Worker の文脈を食い尽くさない / D5)。</para>
///
/// <para>Worker に提示するツール = スレ読み取り / 横断 / WEB 系 + <c>recall_archive</c> (id 指定)。
/// <c>list_archive</c> は <b>Worker には渡さない</b> (= session 全体の探索を封じ、タスク隔離 D2 を守る / レビュー①)。
/// アプリの画面を操作するツール (<see cref="ThreadToolset.AppControlToolNames"/>) も Worker には渡さない
/// (同時に動く Worker が画面を取り合わないように。呼ぶのは Strategist = <see cref="ExecuteAppControlAsync"/>)。</para>

/// <para>バックグラウンドで走る作業は、開始時のスレに固定した実行環境 (<see cref="Pin"/>) を使う
/// (途中で AI チャットの対象スレが切り替わっても、読んでいるスレが変わらない)。</para>
///
/// <para>※ B5 の並列実行は「UI スレッド上の async 並行 (複数 HTTP を同時 in-flight にするがスレッドは増やさない)」
/// 方式を採ったため、archive 記録も含め新エンジンの全アクセスが UI スレッドで直列化される (= ロック不要)。
/// もし将来バックグラウンドスレッドで並列化する設計に変える場合は id 採番のロックが要る。</para></summary>
public sealed class ToolRuntime
{
    private readonly AgentToolContext _ctx;
    private readonly ChatArchive      _archive;
    private readonly bool             _pinned;
    private readonly ThreadToolset?   _pinnedThread;

    public ToolRuntime(AgentToolContext ctx)
    {
        _ctx     = ctx;
        _archive = ctx.Archive;
    }

    private ToolRuntime(AgentToolContext ctx, ThreadToolset? pinnedThread) : this(ctx)
    {
        _pinned       = true;
        _pinnedThread = pinnedThread;
    }

    /// <summary>今の対象スレに固定した実行環境を作る (作業 1 件ごとに取る)。</summary>
    public ToolRuntime Pin() => new(_ctx, _ctx.Thread);

    /// <summary>スレ toolset。固定していなければ現在のもの (= context 切替で差し替わるので毎回 ctx から読む)。</summary>
    public ThreadToolset? Thread => _pinned ? _pinnedThread : _ctx.Thread;

    public ChatArchive Archive => _archive;

    /// <summary>Worker に提示するツール定義。公開ツール (= <see cref="ToolCatalog"/> 由来・MCP と同一表面)
    /// + Worker 内部専用の <c>recall_archive</c> (id 指定)。<c>list_archive</c> は含めない。</summary>
    public IReadOnlyList<object> GetWorkerToolDefinitions()
    {
        var defs = new List<object>();
        foreach (var d in ToolCatalog.Definitions(ToolCatalog.PublicToolsets(Thread)))
            if (ToolNameOf(d) is not { } n || !ThreadToolset.AppControlToolNames.Contains(n)) defs.Add(d);
        defs.Add(RecallArchiveToolDef());
        return defs;
    }

    /// <summary>Strategist に提示する、アプリの画面を操作するツールの定義 (スレ toolset が無ければ空)。</summary>
    public IReadOnlyList<object> GetAppControlToolDefinitions()
    {
        var defs = new List<object>();
        if (Thread is { } t)
            foreach (var d in t.GetToolDefinitions())
                if (ToolNameOf(d) is { } n && ThreadToolset.AppControlToolNames.Contains(n)) defs.Add(d);
        return defs;
    }

    /// <summary>アプリの画面を操作するツールを実行する (Strategist 専用)。結果は JSON 文字列 (失敗は <c>{"error":…}</c>)。</summary>
    public async Task<string> ExecuteAppControlAsync(string name, string argumentsJson, CancellationToken ct)
    {
        if (!ThreadToolset.AppControlToolNames.Contains(name)) return ErrorJson($"\"{name}\" は画面を操作するツールではありません");
        if (Thread is not { } t) return ErrorJson("このチャットではアプリの画面を操作できません");
        try
        {
            return await t.ExecuteAsync(name, string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { throw; }
        catch (System.Exception ex) { return ErrorJson($"ツール実行で例外: {ex.Message}"); }
    }

    private static string? ToolNameOf(object def)
    {
        try
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(def, JsonOpts));
            return doc.RootElement.TryGetProperty("function", out var fn) && fn.TryGetProperty("name", out var n) ? n.GetString() : null;
        }
        catch { return null; }
    }

    /// <summary>1 ツール呼び出しを実行する。
    /// 結果 JSON に top-level <c>"error"</c> があれば失敗 (= structuredError) とみなす。
    /// 成功かつ生データ系ツール (= スレ読み取り) なら archive に全文を記録し <see cref="ToolOutput.ArchiveId"/> を付ける。
    /// Worker に返す結果は上限トークン数で切る (切った旨と取り直し方を添える)。
    /// <paramref name="taskId"/> は archive エントリの紐付け用 (= 後で finding の evidence として引ける)。
    /// <paramref name="maxOutputTokens"/> は Worker に返す結果の上限 (Worker が自分の入力枠から決める)。</summary>
    public async Task<ToolOutput> ExecuteAsync(string name, string argumentsJson, string? taskId, int maxOutputTokens, CancellationToken ct)
    {
        var args = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;

        // list_archive は Worker に渡さない (隔離)。呼ばれたら構造化エラーで弾く。
        if (name == "list_archive")
            return Fail("list_archive は Worker では使用できません (Strategist から渡された id を recall_archive で引いてください)");
        if (ThreadToolset.AppControlToolNames.Contains(name))
            return Fail($"{name} は Worker では使用できません (アプリの画面を開くのは Strategist。表示したいスレは submit_result の threads か finding の URL で報告する)");

        string raw;
        bool   archivable;   // 生データ系か (= archive に記録するか)
        try
        {
            if (name == "recall_archive")
            {
                raw        = _archive.TryExecute(name, args) ?? ErrorJson("recall_archive 実行に失敗");
                archivable = false;  // 既存 archive の引き戻し → 再記録しない
            }
            else
            {
                // 公開ツール (= ToolCatalog 由来・MCP と同一表面) を定義名でルーティングして実行。
                var routed = await ToolCatalog
                    .TryExecuteAsync(ToolCatalog.PublicToolsets(Thread), name, args, ct)
                    .ConfigureAwait(true);
                if (routed is null)
                    return Fail($"ツール \"{name}\" はこのチャットでは利用できません");
                raw        = routed;
                archivable = true;   // ツール結果 = 原文 → archive 対象
            }
        }
        catch (OperationCanceledException)
        {
            throw;  // キャンセルは握り潰さず上位 (Worker / engine) へ
        }
        catch (System.Exception ex)
        {
            return Fail($"ツール実行で例外: {ex.Message}");
        }

        // 正規化 / エラー判定: 結果 JSON に top-level "error" があれば失敗。元の error JSON を構造化エラーとして返す。
        if (IsErrorJson(raw))
            return new ToolOutput(Ok: false, NormalizedResult: null, StructuredError: raw, ArchiveId: null);

        // 成功。生データ系なら archive に全文を記録して id を付け、Worker へは上限内に収めた結果を返す。
        string? archiveId = archivable ? _archive.RecordToolCall(name, args, raw, taskId) : null;
        return new ToolOutput(Ok: true, NormalizedResult: ContextBudget.CapToolOutput(raw, maxOutputTokens, archiveId),
                              StructuredError: null, ArchiveId: archiveId);
    }

    // ---- helpers ----

    private static ToolOutput Fail(string message)
        => new(Ok: false, NormalizedResult: null, StructuredError: ErrorJson(message), ArchiveId: null);

    /// <summary>結果文字列が <c>{ "error": "..." }</c> 形式かどうか。JSON でない通常結果は false (= 正常)。</summary>
    private static bool IsErrorJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var e)
                && e.ValueKind == JsonValueKind.String;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>recall_archive のツール定義 (= 省略された過去の結果や、Strategist から渡された evidence id を引き戻す)。</summary>
    private static object RecallArchiveToolDef() => new
    {
        type     = "function",
        function = new
        {
            name        = "recall_archive",
            description = "archive id (\"aN\") のツール結果を返す (省略された過去の結果や、文脈ヒントで渡された id を見るとき)。",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    id = new { type = "string", description = "archive id (\"aN\")" },
                },
                required = new[] { "id" },
            },
        },
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string ErrorJson(string message)
        => JsonSerializer.Serialize(new { error = message }, JsonOpts);
}
