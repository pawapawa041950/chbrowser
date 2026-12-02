using System.Text;
using System.Text.Json;
using ChBrowser.Models;
using ChBrowser.Services.Llm;

namespace ChBrowser.Services.Agent;

/// <summary>ツールを使わず、素材をプロンプトに埋め込んだ 1 回きりの LLM 呼び出しを複数同時に走らせる仕組み (Strategist から呼ぶ)。
///
/// <list type="bullet">
/// <item><description>多観点の検討 (consult): 同じ課題を観点ごとに違うプロンプトで同時に考えさせ、案と指摘を Strategist に返す
///   (同じプロンプトを何度投げても似た結果になるだけなので、観点ごとにプロンプトを変えるのが要点)。まとめ直すのは Strategist。</description></item>
/// <item><description>分割処理 (map_thread): 大きなスレを話題のまとまり (返信でつながったツリー / 単発レスの束) に分け、まとまりごとに 1 回の呼び出しを同時に走らせて結果を返す。
///   結果が大きすぎるときだけ、連続するまとまりの結果を束ねて統合する。最後の統合は Strategist。</description></item>
/// </list>
///
/// <para>すべて UI スレッド上の async 並行で動く (ロック不要)。同時に投げる数は <see cref="AgentLlm.WorkerChatAsync"/> が絞る。
/// 中断 (<see cref="OperationCanceledException"/>) は区画を閉じてから投げ直す。それ以外の失敗は結果の JSON に入れる。</para></summary>
public sealed class ParallelOps
{
    private readonly AgentLlm    _llm;
    private readonly ChatArchive _archive;

    public ParallelOps(AgentLlm llm, ChatArchive archive)
    {
        _llm     = llm;
        _archive = archive;
    }

    // =====================================================================
    // 多観点の検討 (consult)
    // =====================================================================

    /// <summary>1 回の consult で使える観点の数の上限。</summary>
    public const int MaxPerspectives = 4;

    /// <summary>観点 1 つ。<see cref="Critic"/> = true は成果物を作らず素材の問題点を挙げる指摘役。</summary>
    public sealed record Perspective(string Name, string Instruction, bool Critic);

    /// <summary>consult の依頼。</summary>
    /// <param name="Task">何を作るか (例: 「次の日本語を reddit への返信として英訳する」)。</param>
    /// <param name="Material">素材 (訳す文など)。</param>
    /// <param name="Perspectives">観点 (最大 <see cref="MaxPerspectives"/>)。</param>
    /// <param name="PostNumbers">素材に添えるレス番号 (返信先など)。空可。</param>
    /// <param name="ThreadUrl"><paramref name="PostNumbers"/> の属するスレ (null = アタッチ中のスレ)。</param>
    /// <param name="UserRequest">ユーザの依頼の原文 (参考)。</param>
    /// <param name="ArgsJson">ツール呼び出しの引数 JSON 原文 (archive 記録用)。</param>
    public sealed record ConsultRequest(
        string Task,
        string Material,
        IReadOnlyList<Perspective> Perspectives,
        IReadOnlyList<long> PostNumbers,
        string? ThreadUrl,
        string UserRequest,
        string ArgsJson);

    /// <summary>素材に添えるレスの最大件数 (返信先の親レスは別枠)。</summary>
    private const int MaxConsultPosts = 10;
    /// <summary>素材に添えるレス 1 件の本文の上限トークン数。</summary>
    private const int ConsultPostBodyTokens = 1500;
    /// <summary>Parent を辿るときの深さ上限 (循環対策)。</summary>
    private const int MaxParentDepth = 64;

    /// <summary>観点ごとに 1 回ずつ LLM を同時に呼び、案 / 指摘を集めて Strategist 向けの JSON を返す。
    /// <paramref name="sections"/> は Perspectives と同数・同順 (呼び出し側が作って渡す)。各区画に案をストリームし、終わったら Complete する。</summary>
    /// <returns>Result = ツール結果の JSON。ShrinkTo = ターン終了後に履歴へ残す短い形 (全案失敗なら null)。</returns>
    public async Task<(string Result, string? ShrinkTo)> ConsultAsync(
        ConsultRequest req, ThreadToolset? thread, IReadOnlyList<IWorkSection> sections, CancellationToken ct)
    {
        var completed = new bool[sections.Count];
        void CompleteSection(int i, TaskOutcome outcome, string finding)
        {
            if (i < 0 || i >= sections.Count || completed[i]) return;
            completed[i] = true;
            sections[i].Complete(outcome, finding);
        }

        try
        {
            var n = System.Math.Min(System.Math.Min(req.Perspectives.Count, sections.Count), MaxPerspectives);
            // 観点に対応しない区画 (数の食い違い・上限超え) は閉じておく
            for (var i = n; i < sections.Count; i++) CompleteSection(i, TaskOutcome.Failed, "使われなかった");
            if (n == 0)
                return (JsonSerializer.Serialize(new { kind = "consult", status = "failed", finding = "観点が指定されていない" }, JsonOpts), null);

            // ---- 素材の組み立て ----
            var reference = req.PostNumbers.Count > 0
                ? await BuildConsultReferenceAsync(req.PostNumbers, req.ThreadUrl, thread, ct).ConfigureAwait(true)
                : "";
            var (material, refText) = FitConsultMaterial(req.Material, reference);

            // ---- 観点ごとに同時に呼ぶ ----
            var tasks = new Task<(bool Ok, string Text, string? Error)>[n];
            for (var i = 0; i < n; i++)
            {
                var idx = i;
                tasks[i] = RunPerspectiveAsync(req, req.Perspectives[idx], material, refText, sections[idx],
                                               (o, f) => CompleteSection(idx, o, f), ct);
            }
            var outs = await Task.WhenAll(tasks).ConfigureAwait(true);

            var drafts    = new List<object>(n);
            var lengths   = new List<int>();
            var anyOk     = false;
            for (var i = 0; i < n; i++)
            {
                var p = req.Perspectives[i];
                var (ok, text, error) = outs[i];
                anyOk |= ok;
                drafts.Add(new
                {
                    perspective = p.Name,
                    role        = p.Critic ? "指摘" : "案",
                    status      = ok ? "ok" : "failed",
                    text        = ok ? text : $"(失敗: {error})",
                });
                if (ok && !p.Critic) lengths.Add(BodyLength(text));
            }

            if (!anyOk)
                return (JsonSerializer.Serialize(new
                {
                    kind    = "consult",
                    status  = "failed",
                    finding = $"全 {n} 観点の LLM 呼び出しに失敗した ({outs[0].Error})",
                }, JsonOpts), null);

            var lengthGuide = Median(lengths);
            // archive には drafts 部分を記録し、その id を最終 JSON に足す
            var body = JsonSerializer.Serialize(new { kind = "consult", drafts, length_guide_chars = lengthGuide }, JsonOpts);
            var id   = _archive.RecordToolCall("consult", req.ArgsJson, body, null);

            var result = JsonSerializer.Serialize(new
            {
                kind               = "consult",
                drafts,
                length_guide_chars = lengthGuide,
                evidence_id        = id,
                instruction        = ConsultInstruction,
            }, JsonOpts);
            var shrink = JsonSerializer.Serialize(new
            {
                kind        = "consult",
                note        = $"各案の全文は履歴から省略した ({n} 案)。必要なら recall_archive(id=\"{id}\") で引ける。",
                evidence_id = id,
            }, JsonOpts);
            return (result, shrink);
        }
        catch (OperationCanceledException)
        {
            for (var i = 0; i < sections.Count; i++) CompleteSection(i, TaskOutcome.Failed, "中断しました");
            throw;
        }
    }

    /// <summary>観点 1 つ分の呼び出し (失敗は 1 回だけやり直す)。終わったら区画を Complete する。</summary>
    private async Task<(bool Ok, string Text, string? Error)> RunPerspectiveAsync(
        ConsultRequest req, Perspective p, string material, string refText, IWorkSection section,
        System.Action<TaskOutcome, string> complete, CancellationToken ct)
    {
        try
        {
            var messages = new List<LlmChatMessage>
            {
                new("system", p.Critic ? ConsultCriticSystem : ConsultDraftSystem),
                new("user",   BuildConsultUserPrompt(req, p, material, refText)),
            };
            var r = await ChatWithRetryAsync(messages, section.Stream, w => section.Note(w ? "待機中" : ""),
                                             () => section.Stream("\n\n(応答が得られなかったため、やり直します)\n\n"), ct).ConfigureAwait(true);
            if (r.Ok) complete(TaskOutcome.Done, Head(r.Text, 200));
            else      complete(TaskOutcome.Failed, $"LLM 呼び出しに失敗: {r.Error}");
            return r;
        }
        catch (OperationCanceledException)
        {
            complete(TaskOutcome.Failed, "中断しました");
            throw;
        }
    }

    /// <summary>素材に添える「スレとレス」の部分を作る。読めないときもエラーにせず、その旨を書いて返す。</summary>
    private static async Task<string> BuildConsultReferenceAsync(
        IReadOnlyList<long> postNumbers, string? threadUrl, ThreadToolset? thread, CancellationToken ct)
    {
        if (thread is null) return "(レスは取得できなかった: このチャットではスレを読めない)";
        var (data, error) = await thread.LoadThreadForAgentAsync(threadUrl, ct).ConfigureAwait(true);
        if (data is null) return $"(レスは取得できなかった: {error ?? "不明な理由"})";

        var byNumber = new Dictionary<long, AgentPost>();
        foreach (var p in data.Posts) byNumber.TryAdd(p.Number, p);

        var sb = new StringBuilder();
        sb.Append("スレ: ").Append(data.Title).Append('\n');
        sb.Append("板: ").Append(data.BoardName).Append('\n');

        var shown = new HashSet<long>();
        foreach (var no in postNumbers.Distinct().Take(MaxConsultPosts))
        {
            if (!byNumber.TryGetValue(no, out var post))
            {
                sb.Append("\n## >>").Append(no).Append('\n').Append("(このレスは見つからなかった)\n");
                continue;
            }
            // 返信先の親レスを 1 段だけ添える
            if (post.Parent is { } parentNo && !shown.Contains(parentNo) && byNumber.TryGetValue(parentNo, out var parent))
            {
                sb.Append("\n## 返信先 (>>").Append(no).Append(" の親)\n");
                AppendPost(sb, parent, ConsultPostBodyTokens);
                shown.Add(parentNo);
            }
            if (shown.Add(no))
            {
                sb.Append("\n## >>").Append(no).Append('\n');
                AppendPost(sb, post, ConsultPostBodyTokens);
            }
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>素材とスレの抜粋を合わせて Worker の入力枠の 6 割程度に収める (素材を優先し、残りをスレの抜粋に回す)。</summary>
    private (string Material, string Reference) FitConsultMaterial(string material, string reference)
    {
        var total = ContextBudget.InputBudget(_llm.WorkerSettings, 0) * 6 / 10;
        var materialCap = string.IsNullOrEmpty(reference) ? total : total * 2 / 3;
        var m = TruncateWithMark(material, materialCap);
        var refCap = System.Math.Max(0, total - ContextBudget.EstimateTokens(m));
        var r = string.IsNullOrEmpty(reference) ? "" : TruncateWithMark(reference, refCap);
        return (m, r);
    }

    private static string BuildConsultUserPrompt(ConsultRequest req, Perspective p, string material, string refText)
    {
        var sb = new StringBuilder();
        sb.Append("# 課題\n").Append(req.Task.Trim()).Append("\n\n");
        sb.Append("# 素材\n").Append(material.Trim()).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(refText))
            sb.Append("# 参考: スレとレス\n").Append(refText.Trim()).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(req.UserRequest))
            sb.Append("# ユーザの依頼 (原文・参考)\n").Append(req.UserRequest.Trim()).Append("\n\n");
        sb.Append("# あなたの観点: ").Append(p.Name).Append('\n').Append(p.Instruction.Trim()).Append('\n');
        return sb.ToString();
    }

    /// <summary>長さの目安用の文字数 (末尾の「補足:」以降は数えない)。</summary>
    private static int BodyLength(string text)
    {
        var idx = -1;
        foreach (var mark in new[] { "\n補足:", "\n補足：" })
        {
            var i = text.LastIndexOf(mark, System.StringComparison.Ordinal);
            if (i > idx) idx = i;
        }
        return (idx > 0 ? text[..idx] : text).Trim().Length;
    }

    private static int Median(List<int> values)
    {
        if (values.Count == 0) return 0;
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }

    private const string ConsultDraftSystem =
        "あなたは掲示板ブラウザ内蔵 AI の作業担当です。司令塔が同じ課題を複数の担当に別々の観点で依頼しており、あなたはそのうち 1 つの観点を受け持ちます。\n" +
        "\n" +
        "# 規則\n" +
        "- ツールは使えません。与えられた素材 (と参考のスレ・レス) だけで作業します。\n" +
        "- 指定された観点に徹してください。他の観点とのバランスは取りません (まとめるのは司令塔です)。\n" +
        "- 出力は成果物そのもの 1 つだけ。前置き・挨拶・複数案の列挙はしません。\n" +
        "- 成果物の後に、必要なら「補足:」として判断の理由や迷った点を 1〜3 行だけ添えてかまいません。";

    private const string ConsultCriticSystem =
        "あなたは掲示板ブラウザ内蔵 AI の作業担当です。司令塔が同じ課題を複数の担当に別々の観点で依頼しており、あなたは指摘役を受け持ちます。\n" +
        "\n" +
        "# 規則\n" +
        "- ツールは使えません。与えられた素材 (と参考のスレ・レス) だけで作業します。\n" +
        "- 成果物は作りません。\n" +
        "- 素材 (原文) について、課題を進めるうえで問題になりそうな点 (誤解されやすい表現・失礼に受け取られうる箇所・曖昧さ・事実関係の怪しさ等) を、" +
        "根拠とともに箇条書きで最大 5 点挙げてください。指定された観点があればそれを優先します。\n" +
        "- 問題が無ければ「特になし」とだけ書いてください。前置きは不要です。\n" +
        "\n" + Worker.ConciseRule;

    private const string ConsultInstruction =
        "drafts は素材であり回答ではない。案を並べない・足し合わせない。指摘を踏まえ、各案の良い部分を選んで、成果物を 1 つ書き直すこと。" +
        "長さは length_guide_chars 程度 (案 1 つ分)。採用しなかった案や検討の過程には触れない。" +
        "意味の取り方が案の間で実質的に割れた場合だけ、最後に 1 行で別案を添えてよい。";

    // =====================================================================
    // 分割処理 (map_thread)
    // =====================================================================

    /// <summary>まとまりの種類。</summary>
    public enum MapChunkKind
    {
        /// <summary>返信のつながりが無い単発レスの束 (書き込み順)。</summary>
        Singles,
        /// <summary>返信でつながった 1 本のツリー (大きすぎるツリーはその一部)。</summary>
        Tree,
        /// <summary>小さなツリーを数本まとめた束 (ツリーは途中で切らない)。</summary>
        SmallTrees,
    }

    /// <summary>まとまり 1 つ (= LLM 呼び出し 1 回分)。<see cref="Index"/> は 1 始まり。<see cref="Label"/> は画面と結果に出す名前。
    /// <see cref="Root"/> は、大きなツリーを分けたときに先頭以外の部分へ参考として添えるツリーの最初のレス。</summary>
    public sealed record MapChunk(int Index, IReadOnlyList<AgentPost> Posts, MapChunkKind Kind = MapChunkKind.Singles,
                                  string Label = "", AgentPost? Root = null);

    /// <summary>分割処理の計画。<see cref="Thread"/> は読み込んだスレ全体 (対象外のレスも含む)、<see cref="TotalPosts"/> は対象レス数。</summary>
    public sealed record MapPlan(AgentThreadData Thread, IReadOnlyList<MapChunk> Chunks, string Instruction, int TotalPosts);

    private const int MinChunkSize = 10;
    private const int MaxChunkSize = 200;
    /// <summary>統合を繰り返す最大段数。</summary>
    private const int MaxMergeStages = 3;
    /// <summary>区間に添える「スレの最初のレス」の上限トークン数。</summary>
    private const int FirstPostTokens = 400;
    private const string LongMark = "…(長いため省略)";
    /// <summary>この件数以上のツリーは 1 本で 1 まとまりにする。これより小さいツリーは数本ずつ束ねる
    /// (2〜3 レスのやり取りが大量にあるスレで、LLM 呼び出しがツリーの数だけ増えないように)。</summary>
    private const int TreeOwnChunkMin = 5;
    /// <summary>1 まとまりに入れるツリーの最大レス数。超えるツリーは枝の切れ目で分ける。</summary>
    private const int TreeMaxPosts = 100;
    /// <summary>返信先がこれより多いレスは、どのツリーにも入れない (まとめレス・安価の羅列は話のつながりを表さない)。</summary>
    private const int MaxReplyTargets = 4;

    /// <summary>スレを読み込んでまとまりに分ける (LLM は呼ばない)。まとまりの数を見て重い作業の確認をするため、実行と分けてある。</summary>
    public async Task<(MapPlan? Plan, string? Error)> PrepareMapAsync(
        ThreadToolset? thread, string? threadUrl, string instruction, int chunkSize, long? start, long? end, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(instruction)) return (null, "instruction (各まとまりに何をするか) が空です");
        if (thread is null) return (null, "このチャットではスレを読めません");

        var (data, error) = await thread.LoadThreadForAgentAsync(threadUrl, ct).ConfigureAwait(true);
        if (data is null) return (null, error ?? "スレの読み込みに失敗しました");

        var posts = data.Posts
            .Where(p => (start is not { } s || p.Number >= s) && (end is not { } e || p.Number <= e))
            .ToList();
        if (posts.Count == 0)
            return (null, start is null && end is null
                ? "スレにレスがありません"
                : $"指定の範囲 (>>{start?.ToString() ?? "最初"}〜>>{end?.ToString() ?? "最後"}) にレスがありません");

        var tokenCap = ChunkTokenCap();
        var postCap  = tokenCap / 2;

        // 1 件で区間上限の半分を超えるレスは本文を切る
        for (var i = 0; i < posts.Count; i++)
        {
            if (EstimatePost(posts[i]) <= postCap) continue;
            var (body, _) = ContextBudget.TruncateToTokens(posts[i].Body, System.Math.Max(100, postCap - 50));
            posts[i] = posts[i] with { Body = body + LongMark };
        }

        var threadFirstNo = data.Posts.Count > 0 ? data.Posts[0].Number : -1;
        var chunks = SplitByTree(posts, threadFirstNo, chunkSize, tokenCap);
        return (new MapPlan(data, chunks, instruction.Trim(), posts.Count), null);
    }

    /// <summary>単発レス・小さなツリーの束の大きさの既定 (レス数)。Worker 側の枠に余裕があるほど小さく分けて、同時に走る本数を増やす
    /// (分割処理の所要時間は一番遅い区間で決まるので、区間が小さいほど早く終わる)。
    /// 「レス数 ÷ 枠の数」を <see cref="AutoMinChunkSize"/>〜<see cref="AutoMaxChunkSize"/> に収める:
    /// 枠が少なければ今までどおり 50 レス、枠が多ければ 20 レスまで縮む (それより小さくすると区間の境目で話が切れすぎる)。</summary>
    private int AutoChunkSize(int postCount)
    {
        var perSlot = (postCount + _llm.WorkerSlots - 1) / System.Math.Max(1, _llm.WorkerSlots);
        return System.Math.Clamp(perSlot, AutoMinChunkSize, AutoMaxChunkSize);
    }

    private const int AutoMinChunkSize = 20;
    private const int AutoMaxChunkSize = 50;

    /// <summary>区間 1 つに入れてよいトークン数 (Worker の入力枠の半分)。</summary>
    private int ChunkTokenCap() => ContextBudget.InputBudget(_llm.WorkerSettings, 0) / 2;

    /// <summary>返信のつながりでまとまりに分ける。
    /// <list type="bullet">
    /// <item><description>各レスの親を 1 つ決めてツリーを組む (どのレスも 1 つのツリーにだけ入る)。親は構造上の返信先 (reddit)、
    ///   無ければ本文のアンカー等の返信先のうち一番近い (番号の大きい) 前方のレス。スレの最初のレスへの返信は親にしない
    ///   (スレ全体への感想であり、全部が 1 本のツリーになってしまうため)。</description></item>
    /// <item><description><see cref="TreeOwnChunkMin"/> 件以上のツリーは 1 本で 1 まとまり (返信をたどる順)。上限を超えるツリーは枝の切れ目で分ける。</description></item>
    /// <item><description>それより小さいツリーは、途中で切らずに数本ずつ束ねる。</description></item>
    /// <item><description>返信の無い単発レスは、書き込み順に束ねる (束の大きさ = chunk_size、省略時は枠の数から決める)。</description></item>
    /// </list>
    /// まとまりの順は、含まれる最初のレスの順。</summary>
    private List<MapChunk> SplitByTree(List<AgentPost> posts, long threadFirstNo, int chunkSize, int tokenCap)
    {
        var position = new Dictionary<long, int>();
        for (var i = 0; i < posts.Count; i++) position.TryAdd(posts[i].Number, i);

        // ---- 親を決める (必ず自分より前のレス = 循環しない) ----
        long? ParentOf(AgentPost p, int index)
        {
            bool Usable(long n) => n != threadFirstNo && position.TryGetValue(n, out var pi) && pi < index;
            if (p.Parent is { } structural && Usable(structural)) return structural;
            if (p.ReplyTo is not { Count: > 0 } targets || targets.Count > MaxReplyTargets) return null;
            long? best = null;
            foreach (var t in targets)
                if (Usable(t) && (best is null || t > best.Value)) best = t;
            return best;
        }

        var display  = new AgentPost[posts.Count];        // 見出しの返信先を「ツリー上の親」にしたもの
        var children = new Dictionary<int, List<int>>();
        var roots    = new List<int>();
        for (var i = 0; i < posts.Count; i++)
        {
            var parent = ParentOf(posts[i], i);
            display[i] = posts[i] with { Parent = parent };
            if (parent is { } pn)
            {
                var pi = position[pn];
                if (!children.TryGetValue(pi, out var cs)) children[pi] = cs = new List<int>();
                cs.Add(i);
            }
            else roots.Add(i);
        }

        // 返信をたどる順 (親の直後に子、子は書き込み順)
        List<AgentPost> Preorder(int root)
        {
            var list  = new List<AgentPost>();
            var stack = new Stack<int>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                list.Add(display[n]);
                if (children.TryGetValue(n, out var cs))
                    for (var j = cs.Count - 1; j >= 0; j--) stack.Push(cs[j]);
            }
            return list;
        }

        var result  = new List<(MapChunkKind Kind, List<AgentPost> Posts, string Label, AgentPost? Root)>();
        var singles = new List<AgentPost>();
        var small   = new List<List<AgentPost>>();

        foreach (var r in roots)
        {
            if (!children.ContainsKey(r)) { singles.Add(display[r]); continue; }
            var tree   = Preorder(r);
            var tokens = tree.Sum(EstimatePost);
            var rootNo = display[r].Number;
            if (tree.Count < TreeOwnChunkMin && tokens <= tokenCap)
            {
                small.Add(tree);
            }
            else if (tree.Count <= TreeMaxPosts && tokens <= tokenCap)
            {
                result.Add((MapChunkKind.Tree, tree, $"ツリー >>{rootNo} ({tree.Count} 件)", null));
            }
            else
            {
                // 大きすぎるツリー: 返信をたどる順に詰め、半分以上埋まっていれば「最初のレスへの直接の返信」(= 新しい枝) の手前で切る
                var pieces = new List<List<AgentPost>>();
                var cur = new List<AgentPost>();
                var curTokens = 0;
                foreach (var p in tree)
                {
                    var t = EstimatePost(p);
                    var full        = cur.Count + 1 > TreeMaxPosts || curTokens + t > tokenCap;
                    var halfFull    = cur.Count >= TreeMaxPosts / 2 || curTokens >= tokenCap / 2;
                    var branchStart = p.Parent == rootNo;
                    if (cur.Count > 0 && (full || (branchStart && halfFull)))
                    {
                        pieces.Add(cur);
                        cur = new List<AgentPost>();
                        curTokens = 0;
                    }
                    cur.Add(p);
                    curTokens += t;
                }
                if (cur.Count > 0) pieces.Add(cur);
                for (var n = 0; n < pieces.Count; n++)
                    result.Add((MapChunkKind.Tree, pieces[n],
                                pieces.Count == 1 ? $"ツリー >>{rootNo} ({pieces[n].Count} 件)"
                                                  : $"ツリー >>{rootNo} の一部 {n + 1}/{pieces.Count} ({pieces[n].Count} 件)",
                                n == 0 ? null : display[r]));
            }
        }

        var size = chunkSize > 0
            ? System.Math.Clamp(chunkSize, MinChunkSize, MaxChunkSize)
            : AutoChunkSize(singles.Count + small.Sum(t => t.Count));

        // ---- 小さなツリーを束ねる (ツリーは切らない) ----
        {
            var cur = new List<AgentPost>();
            var curTokens = 0;
            var trees = 0;
            void Flush()
            {
                if (cur.Count == 0) return;
                var (lo, hi) = RangeOf(cur);
                result.Add((MapChunkKind.SmallTrees, cur, $"小さなツリー {trees} 本 ({cur.Count} 件・>>{lo}〜>>{hi} の範囲)", null));
                cur = new List<AgentPost>();
                curTokens = 0;
                trees = 0;
            }
            foreach (var t in small)
            {
                var tk = t.Sum(EstimatePost);
                if (cur.Count > 0 && (cur.Count + t.Count > size || curTokens + tk > tokenCap)) Flush();
                cur.AddRange(t);
                curTokens += tk;
                trees++;
            }
            Flush();
        }

        // ---- 単発レスを束ねる (書き込み順) ----
        {
            var cur = new List<AgentPost>();
            var curTokens = 0;
            void Flush()
            {
                if (cur.Count == 0) return;
                var (lo, hi) = RangeOf(cur);
                result.Add((MapChunkKind.Singles, cur, $"単発レス {cur.Count} 件 (>>{lo}〜>>{hi} の範囲)", null));
                cur = new List<AgentPost>();
                curTokens = 0;
            }
            foreach (var p in singles)
            {
                var t = EstimatePost(p);
                if (cur.Count > 0 && (cur.Count + 1 > size || curTokens + t > tokenCap)) Flush();
                cur.Add(p);
                curTokens += t;
            }
            Flush();
        }

        return result
            .OrderBy(c => c.Posts.Min(p => p.Number))
            .Select((c, i) => new MapChunk(i + 1, c.Posts, c.Kind, c.Label, c.Root))
            .ToList();
    }

    /// <summary>まとまりごとの結果 1 件 (統合後は複数のまとまりにまたがる)。<see cref="Range"/> は何のまとまりかの名前。</summary>
    private sealed record MapEntry(string Range, string Text);

    /// <summary>全区間を同時に処理し、結果を区間順に並べて返す。section に全体の進捗を出し、終わったら Complete する。
    /// 区間ごとの生成の様子は <paramref name="beginChunkSection"/> で開く区間別の区画に流す
    /// (同時に動いていることが見えるように。区画は区間ごとなので文字は混ざらない)。</summary>
    /// <returns>Result = ツール結果の JSON。ShrinkTo は常に null。</returns>
    public async Task<(string Result, string? ShrinkTo)> RunMapAsync(
        MapPlan plan, IWorkSection section, System.Func<string, IWorkSection> beginChunkSection,
        string userRequest, string argsJson, CancellationToken ct)
    {
        var chunkSections = new IWorkSection?[plan.Chunks.Count];
        var chunkDone     = new bool[plan.Chunks.Count];
        try
        {
            var k = plan.Chunks.Count;
            var firstPost = plan.Thread.Posts.Count > 0 ? plan.Thread.Posts[0] : null;
            var done = 0;
            section.Note($"0/{k} 完了");
            for (var i = 0; i < k; i++)
            {
                chunkSections[i] = beginChunkSection($"第 {plan.Chunks[i].Index}/{k}: {plan.Chunks[i].Label}");
            }

            // ---- 全区間を同時に開始 ----
            async Task<(bool Ok, string Text, string? Error)> RunChunkAsync(MapChunk chunk)
            {
                var messages = new List<LlmChatMessage>
                {
                    new("system", MapChunkSystem),
                    new("user",   BuildChunkUserPrompt(plan, chunk, k, firstPost, userRequest)),
                };
                // 生成の様子は区間ごとの区画に流す (全体の区画には進捗だけ)
                var idx = chunk.Index - 1;
                var sec = chunkSections[idx]!;
                var sw  = new System.Diagnostics.Stopwatch();
                var r = await ChatWithRetryAsync(messages, delta =>
                {
                    if (!sw.IsRunning)
                    {
                        sw.Start();   // 最初の応答が届いた = この区間は実際に生成中
                        section.Note($"{done}/{k} 完了・同時に {_llm.WorkerInFlight} 本を実行中");
                    }
                    sec.Stream(delta);
                }, w => sec.Note(w ? "待機中" : ""), () => sec.Stream("\n\n(応答が得られなかったため、やり直します)\n\n"), ct).ConfigureAwait(true);
                done++;
                var took = sw.IsRunning ? $" ({sw.ElapsedMilliseconds / 1000.0:F0} 秒)" : "";
                chunkDone[idx] = true;
                sec.Complete(r.Ok ? TaskOutcome.Done : TaskOutcome.Failed,
                             r.Ok ? Head(r.Text, 160) + took : $"失敗: {r.Error}{took}");
                section.Note(done < k ? $"{done}/{k} 完了・同時に {_llm.WorkerInFlight} 本を実行中" : $"{done}/{k} 完了");
                return r;
            }
            var outs = await Task.WhenAll(plan.Chunks.Select(RunChunkAsync)).ConfigureAwait(true);

            // ---- 集計 ----
            var failedRanges = new List<string>();
            var rawChunks    = new List<object>(k);
            var entries      = new List<MapEntry>();
            var okCount      = 0;
            for (var i = 0; i < k; i++)
            {
                var chunk = plan.Chunks[i];
                var (ok, text, error) = outs[i];
                rawChunks.Add(new
                {
                    range  = chunk.Label,
                    status = ok ? "ok" : "failed",
                    text   = ok ? text : $"(失敗: {error})",
                });
                if (!ok)
                {
                    failedRanges.Add(chunk.Label);
                    continue;
                }
                okCount++;
                if (!IsNoMatch(text)) entries.Add(new MapEntry(chunk.Label, text));
            }

            // 統合前の全区間結果を archive へ
            var raw = JsonSerializer.Serialize(new
            {
                kind         = "map_thread",
                thread_title = plan.Thread.Title,
                thread_url   = plan.Thread.ThreadUrl,
                instruction  = plan.Instruction,
                chunks       = rawChunks,
            }, JsonOpts);
            var id = _archive.RecordToolCall("map_thread", argsJson, raw, null);

            // ---- 大きすぎるときは統合 ----
            var merged = false;
            if (entries.Count > 0)
            {
                (entries, merged) = await MergeIfLargeAsync(entries, plan, userRequest, section, id, ct).ConfigureAwait(true);
            }

            var status  = okCount == k ? "done" : okCount == 0 ? "failed" : "partial";
            var outcome = okCount == k ? TaskOutcome.Done : okCount == 0 ? TaskOutcome.Failed : TaskOutcome.Partial;
            var instr   = MapInstruction;
            if (okCount > 0 && entries.Count == 0)
                instr += " 処理できたまとまりでは、指示に該当する内容は見つからなかった (全部が「該当なし」)。その旨を回答で伝えること。";

            var result = JsonSerializer.Serialize(new
            {
                kind           = "map_thread",
                status,
                thread_title   = plan.Thread.Title,
                thread_url     = plan.Thread.ThreadUrl,
                posts          = plan.TotalPosts,
                chunks         = k,
                failed_ranges  = failedRanges,
                merged,
                results        = entries.Select(e => new { range = e.Range, text = e.Text }).ToList(),
                evidence_id    = id,
                instruction    = instr,
            }, JsonOpts);

            section.Note("");
            section.Complete(outcome, $"{k} まとまり中 {okCount} を処理" + (merged ? " (結果を統合)" : ""));
            return (result, null);
        }
        catch (OperationCanceledException)
        {
            for (var i = 0; i < chunkSections.Length; i++)
                if (chunkSections[i] is { } s && !chunkDone[i]) s.Complete(TaskOutcome.Failed, "中断しました");
            section.Complete(TaskOutcome.Failed, "中断しました");
            throw;
        }
    }

    /// <summary>区間結果の合計が Strategist に返せる量を超えるなら、連続する結果を束ねて統合する (最大 <see cref="MaxMergeStages"/> 段)。
    /// それでも収まらなければ各結果を均等に切る。戻り値: (統合後の結果, 統合したか)。</summary>
    private async Task<(List<MapEntry> Entries, bool Merged)> MergeIfLargeAsync(
        List<MapEntry> entries, MapPlan plan, string userRequest, IWorkSection section, string archiveId, CancellationToken ct)
    {
        var limit = System.Math.Min(ContextBudget.ToolOutputBudget(_llm.StrategistSettings),
                                    ContextBudget.InputBudget(_llm.StrategistSettings, 0) / 3);
        var bundleCap = ChunkTokenCap();
        var merged = false;
        var total = TotalTokens(entries);

        for (var stage = 0; stage < MaxMergeStages && total > limit; stage++)
        {
            section.Note("結果を統合中");

            // 連続する結果を Worker の区間上限に収まる単位で束ねる
            var bundles = new List<List<MapEntry>>();
            var cur = new List<MapEntry>();
            var curTokens = 0;
            foreach (var e in entries)
            {
                var t = EntryTokens(e);
                if (cur.Count > 0 && curTokens + t > bundleCap)
                {
                    bundles.Add(cur);
                    cur = new List<MapEntry>();
                    curTokens = 0;
                }
                cur.Add(e);
                curTokens += t;
            }
            if (cur.Count > 0) bundles.Add(cur);

            // 束ごとの目標字数 (日本語 1 字 ≒ 1 トークンの見積もりに合わせる)
            var targetChars = System.Math.Max(300, limit / bundles.Count);
            var tasks = bundles.Select(b => MergeBundleAsync(b, targetChars, plan, userRequest, ct)).ToList();
            var next = (await Task.WhenAll(tasks).ConfigureAwait(true)).ToList();
            merged = true;

            var nextTotal = TotalTokens(next);
            entries = next;
            // 縮まらない (束が 1 つしか作れない等) なら打ち切る
            if (nextTotal >= total) { total = nextTotal; break; }
            total = nextTotal;
        }

        if (total > limit)
        {
            // それでも収まらなければ各結果を均等に切る (JSON を壊さないよう結果ごとに切る)
            var per = System.Math.Max(200, limit / entries.Count);
            entries = entries.Select(e => e with { Text = ContextBudget.CapToolOutput(e.Text, per, archiveId) }).ToList();
        }
        return (entries, merged);
    }

    /// <summary>束 1 つを 1 回の LLM 呼び出しで統合する。失敗したら元の結果を連結して残す。</summary>
    private async Task<MapEntry> MergeBundleAsync(List<MapEntry> bundle, int targetChars, MapPlan plan, string userRequest, CancellationToken ct)
    {
        var label = bundle.Count == 1 ? bundle[0].Range : $"{bundle[0].Range} 〜 {bundle[^1].Range} (統合)";
        var concat = string.Join("\n\n", bundle.Select(e => $"## {e.Range}\n{e.Text}"));
        if (bundle.Count == 1 && bundle[0].Text.Length <= targetChars) return bundle[0];

        var sb = new StringBuilder();
        sb.Append("# スレ\n").Append(plan.Thread.Title).Append(" (").Append(plan.Thread.BoardName).Append(")\n\n");
        sb.Append("# 各まとまりへの指示 (参考)\n").Append(plan.Instruction).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(userRequest))
            sb.Append("# ユーザの依頼 (原文・参考)\n").Append(userRequest.Trim()).Append("\n\n");
        sb.Append("# 統合する結果\n").Append(concat).Append("\n\n");
        sb.Append("# 依頼\n上の結果を、依頼に答えるのに必要な情報 (話題・意見・固有名詞・数字・レス番号) を残して 1 つに統合してください。")
          .Append("重複はまとめてください。").Append(targetChars).Append(" 字以内。統合した結果だけを書き、前置きは不要です。\n");

        var messages = new List<LlmChatMessage>
        {
            new("system", MapMergeSystem),
            new("user",   sb.ToString()),
        };
        var r = await ChatWithRetryAsync(messages, _ => { }, null, null, ct).ConfigureAwait(true);
        return new MapEntry(label, r.Ok ? r.Text : concat);
    }

    private static string BuildChunkUserPrompt(MapPlan plan, MapChunk chunk, int k, AgentPost? firstPost, string userRequest)
    {
        var sb = new StringBuilder();
        sb.Append("# スレ\n").Append("タイトル: ").Append(plan.Thread.Title).Append('\n')
          .Append("板: ").Append(plan.Thread.BoardName).Append("\n\n");
        if (firstPost is not null && !chunk.Posts.Any(p => p.Number == firstPost.Number))
        {
            sb.Append("# スレの最初のレス (参考)\n");
            AppendPost(sb, firstPost, FirstPostTokens);
            sb.Append('\n');
        }
        sb.Append("# 指示\n").Append(plan.Instruction).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(userRequest))
            sb.Append("# ユーザの依頼 (原文・参考)\n").Append(userRequest.Trim()).Append("\n\n");
        if (chunk.Root is { } root && !chunk.Posts.Any(p => p.Number == root.Number))
        {
            sb.Append("# このツリーの最初のレス (参考。まとめる対象は下のレス)\n");
            AppendPost(sb, root, FirstPostTokens);
            sb.Append('\n');
        }
        sb.Append("# 担当するレス (第 ").Append(chunk.Index).Append('/').Append(k).Append("・");
        switch (chunk.Kind)
        {
            case MapChunkKind.Tree:
                sb.Append("返信でつながった 1 本のツリー・").Append(chunk.Posts.Count)
                  .Append(" 件。返信をたどる順に並べてあり、見出しに返信先を書いてあります)\n");
                break;
            case MapChunkKind.SmallTrees:
                sb.Append("返信でつながった小さなツリーの束・").Append(chunk.Posts.Count)
                  .Append(" 件。「--- ツリー ---」ごとに別の話です)\n");
                break;
            default:
                sb.Append("返信のつながりが無い単発のレス・").Append(chunk.Posts.Count).Append(" 件。書き込み順)\n");
                break;
        }
        foreach (var p in chunk.Posts)
        {
            if (chunk.Kind == MapChunkKind.SmallTrees && p.Parent is null) sb.Append("--- ツリー ---\n");
            AppendPost(sb, p, null);
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>「該当なし」だけの結果か。</summary>
    private static bool IsNoMatch(string text)
    {
        var t = text.Trim().TrimEnd('。', '.', '！', '!').Trim();
        return t == "該当なし" || t == "該当無し";
    }

    private static (long Lo, long Hi) RangeOf(IReadOnlyList<AgentPost> posts)
        => posts.Count == 0 ? (0, 0) : (posts.Min(p => p.Number), posts.Max(p => p.Number));

    private static int EntryTokens(MapEntry e) => ContextBudget.EstimateTokens(e.Range) + ContextBudget.EstimateTokens(e.Text) + 8;

    private static int TotalTokens(IEnumerable<MapEntry> entries) => entries.Sum(EntryTokens);

    private const string MapChunkSystem =
        "あなたは掲示板ブラウザ内蔵 AI の作業担当です。長いスレを話題のまとまり (返信でつながったツリー、または返信の無い単発レスの束) に分けて" +
        "複数の担当が同時に処理しており、あなたはそのうち 1 つのまとまりを受け持ちます。\n" +
        "\n" +
        "# 規則\n" +
        "- ツールは使えません。与えられたレスだけを根拠にします (それ以外は推測しない)。\n" +
        "- 指示に対する、このまとまりの結果だけを書きます。前置きや全体のまとめは不要です (統合は司令塔が行います)。\n" +
        "- ツリーは 1 つの話として扱います。レスを 1 件ずつ並べずに、何の話で、どんな意見や反論が出て、どう落ち着いたか (落ち着いていなければその旨) を 1 つにまとめます。" +
        "ツリーの束の場合は、ツリーごとに 1 つずつまとめます。\n" +
        "- 単発レスの束は、似た内容のレスをまとめて書きます。\n" +
        "- 要点は具体的に書きます (答えに必要な固有名詞・数字は残す)。\n" +
        "- 根拠のレス番号を >>N の形で添えます。\n" +
        "- 指示に該当する内容が無ければ「該当なし」とだけ書きます。\n" +
        "- 長さは内容に見合う量にします (目安: ツリー 1 本なら 100〜400 字、束なら 200〜800 字)。\n" +
        "\n" + Worker.ConciseRule;

    private const string MapMergeSystem =
        "あなたは掲示板ブラウザ内蔵 AI の作業担当です。長いスレを話題のまとまりごとに処理した結果が大きすぎるため、いくつかのまとまりの結果を 1 つに統合します。\n" +
        "ツールは使えません。与えられた結果だけを根拠にし、書かれていないことは足しません。根拠のレス番号 (>>N) は残してください。\n" +
        "\n" + Worker.ConciseRule;

    private const string MapInstruction =
        "results は話題のまとまりごとの結果 (range が「ツリー」= 返信でつながった 1 つの話、「単発レス」= 返信の無いレスの束。順番はおおよそスレの順)。" +
        "ユーザの依頼に合わせて 1 つの回答に統合すること。" +
        "failed_ranges があれば、そのまとまりは未処理であることを回答で伝える。";

    // =====================================================================
    // 共通
    // =====================================================================

    /// <summary>Worker 枠で 1 回呼ぶ。失敗 (<c>!Ok</c> または空) は 1 回だけやり直す。中断は投げる。</summary>
    private async Task<(bool Ok, string Text, string? Error)> ChatWithRetryAsync(
        IReadOnlyList<LlmChatMessage> messages, System.Action<string> onDelta, System.Action<bool>? onWaiting,
        System.Action? onRetry, CancellationToken ct)
    {
        string? error = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) onRetry?.Invoke();
            var r = await _llm.WorkerChatAsync(messages, onDelta, null, ct, null, onWaiting).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            var text = r.Ok ? ContextBudget.StripThink(r.Content).Trim() : "";
            if (r.Ok && text.Length > 0) return (true, text, null);
            error = r.Ok ? "応答が空だった" : (string.IsNullOrEmpty(r.Error) ? "不明なエラー" : r.Error);
        }
        return (false, "", error);
    }

    /// <summary>レス 1 件をプロンプト用に書き出す (<c>[番号] 名前 ID:xxx 日付 (>>親 への返信)</c> + 本文)。
    /// <paramref name="bodyTokens"/> を渡すと本文をその量で切る。</summary>
    private static void AppendPost(StringBuilder sb, AgentPost p, int? bodyTokens)
    {
        AppendPostHeader(sb, p);
        var body = p.Body.Trim();
        if (bodyTokens is { } cap) body = TruncateWithMark(body, cap);
        sb.Append(body).Append('\n');
    }

    private static void AppendPostHeader(StringBuilder sb, AgentPost p)
    {
        sb.Append('[').Append(p.Number).Append(']');
        if (!string.IsNullOrWhiteSpace(p.Name)) sb.Append(' ').Append(p.Name.Trim());
        if (!string.IsNullOrWhiteSpace(p.Id))   sb.Append(" ID:").Append(p.Id.Trim());
        if (!string.IsNullOrWhiteSpace(p.Date)) sb.Append(' ').Append(p.Date.Trim());
        if (p.Parent is { } parent)             sb.Append(" (>>").Append(parent).Append(" への返信)");
        sb.Append('\n');
    }

    /// <summary>レス 1 件をプロンプトに書き出したときのトークン数の概算。</summary>
    private static int EstimatePost(AgentPost p)
    {
        var sb = new StringBuilder();
        AppendPostHeader(sb, p);
        return ContextBudget.EstimateTokens(sb.ToString()) + ContextBudget.EstimateTokens(p.Body) + 2;
    }

    /// <summary>概算 <paramref name="maxTokens"/> トークンまでに切り、切ったら末尾に印を付ける。</summary>
    private static string TruncateWithMark(string s, int maxTokens)
    {
        var (text, truncated) = ContextBudget.TruncateToTokens(s, System.Math.Max(0, maxTokens));
        return truncated ? text + LongMark : text;
    }

    /// <summary>先頭 <paramref name="max"/> 字 (区画の見出し用・改行は空白に)。</summary>
    private static string Head(string s, int max)
    {
        var t = s.Replace("\r", "").Replace('\n', ' ').Trim();
        return t.Length <= max ? t : t[..max] + "…";
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
