namespace ChBrowser.Services.Agent;

/// <summary>Agent 本体の抽象。ユーザ送信ごとにターンを回す。実装は <see cref="NewAgentEngine"/>
/// (3 レイヤー: Strategist / Worker / ToolRuntime)。旧単一ループ実装は本機能昇格時に撤去済み
/// (doc/ai-agent-design.md §5.1)。
///
/// <para>UI 出力先 (IAgentHost) と共有ツール土台 (AgentToolContext) は実装ごとに
/// コンストラクタで注入する。セッション内で不変なため per-call ではなく構築時に渡す。</para></summary>
public interface IAgentEngine
{
    /// <summary>ユーザの発言を渡す (すぐ戻る。進行は <see cref="IAgentHost"/> に流れる)。
    /// ターンの実行中でも呼べる: 実行中の作業はバックグラウンドに回り、今のターンを切り上げてこの発言を先に処理する。
    /// バックグラウンドの作業が終わると、エンジンが自分でターンを始めて結果を伝える。</summary>
    void Submit(string userText);

    /// <summary>実行中のターンとバックグラウンドの作業をすべて中断する (会話は次の送信で続けられる)。</summary>
    void Stop();

    /// <summary>ターンの実行中か、バックグラウンドの作業が残っているか。</summary>
    bool IsBusy { get; }

    /// <summary>背景 (対象スレの状況など) を差し替える。会話は維持する (スレの切り替え時)。</summary>
    void UpdateContextPreamble(string contextPreamble);
}
