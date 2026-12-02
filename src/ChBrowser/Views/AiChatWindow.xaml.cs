using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using ChBrowser.Controls;
using ChBrowser.Services.Render;
using ChBrowser.Services.Shortcuts;
using ChBrowser.ViewModels;
using Microsoft.Web.WebView2.Core;

namespace ChBrowser.Views;

/// <summary>
/// スレッド単位の AI チャットウィンドウ。モードレスで開かれる (= スレを見ながらやり取りできる)。
/// バインディング元は <see cref="AiChatViewModel"/>。
///
/// 会話表示は WebView2 (ai-chat.html シェル) で行う。VM が公開する表示更新イベントを購読し、
/// それぞれを <see cref="CoreWebView2.PostWebMessageAsJson"/> でシェルに転送する。
/// markdown → HTML 変換は VM 側 (Markdig) で済んでいるので、ここはメッセージ中継に徹する。
///
/// シェルの準備 (= 'ready' メッセージ受信) 前に飛んできた表示更新は <see cref="_pending"/> に
/// 退避し、ready 受信時にまとめて流す。
/// </summary>
public partial class AiChatWindow : Window
{
    private readonly AiChatViewModel _vm;
    /// <summary>ショートカット設定 (= 「AIチャット」カテゴリの送信 / 改行バインドの参照元)。null なら既定動作。</summary>
    private readonly ShortcutManager? _shortcuts;
    /// <summary>シェル (ai-chat.html) の 'ready' を受信済みか。受信前の post はキューに退避する。</summary>
    private bool _shellReady;
    /// <summary>ready 前に発生した表示更新メッセージ (JSON 文字列) の退避キュー。</summary>
    private readonly List<string> _pending = new();

    public AiChatWindow(AiChatViewModel vm, Window? owner, ShortcutManager? shortcuts = null)
    {
        _vm         = vm;
        _shortcuts  = shortcuts;
        DataContext = vm;
        Owner       = owner;

        InitializeComponent();
        ChBrowser.Services.Storage.WindowSizeStore.Attach(this, "AiChat");   // 前回の大きさで開く

        // VM の表示更新イベントを購読 (すべて UI スレッド上で発火する)。
        _vm.UserMessageAdded += OnUserMessageAdded;
        _vm.AssistantEvent   += OnAssistantEvent;

        // 「AIチャット」カテゴリのキーバインドをこのウィンドウへ登録 (= 入力欄外フォーカス時の Enter 送信等)。
        _shortcuts?.AttachAiChatWindow(this);

        Loaded += async (_, _) =>
        {
            await InitWebViewAsync();
            InputBox.Focus();
        };
        Closed += OnWindowClosed;
    }

    /// <summary>WebView2 を初期化して ai-chat.html シェルをロードする。
    /// 共有 CoreWebView2Environment を使うため <see cref="WebView2Helper.EnsureCoreAsync"/> 経由で初期化する。</summary>
    private async Task InitWebViewAsync()
    {
        try
        {
            await WebView2Helper.EnsureCoreAsync(TranscriptView).ConfigureAwait(true);
            var core = TranscriptView.CoreWebView2;
            if (core is null) return;

            core.Settings.IsStatusBarEnabled            = false;
            core.Settings.AreDefaultContextMenusEnabled = true; // テキスト選択 / コピーは許可
            core.Settings.AreDevToolsEnabled            = false;
            core.WebMessageReceived += OnWebMessageReceived;
            core.NewWindowRequested += OnNewWindowRequested;

            core.NavigateToString(EmbeddedAssets.Read("ai-chat.html"));
            // 以降の表示更新は OnWebMessageReceived で 'ready' を受け取ってから流す (= _shellReady)。
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AiChatWindow] WebView2 init failed: {ex.Message}");
        }
    }

    // ---- VM イベント → シェルへのメッセージ転送 ----

    private void OnUserMessageAdded(string text) => PostToShell(new { type = "addUser", text });
    /// <summary>イベント駆動の表示更新を JS シェルへそのまま中継する (= begin / seg / trunc / section / … )。</summary>
    private void OnAssistantEvent(object payload) => PostToShell(payload);

    /// <summary>表示更新メッセージをシェルに送る。ready 前なら退避キューに積む。</summary>
    private void PostToShell(object message)
    {
        var json = JsonSerializer.Serialize(message);
        if (_shellReady && TranscriptView.CoreWebView2 is { } core)
        {
            try { core.PostWebMessageAsJson(json); }
            catch (Exception ex) { Debug.WriteLine($"[AiChatWindow] post failed: {ex.Message}"); }
        }
        else
        {
            _pending.Add(json);
        }
    }

    /// <summary>シェル (ai-chat.html) からのメッセージ受信。
    /// 'ready' でキューを流し、'openExternal' でリンクを既定ブラウザに渡す。
    /// 'anchorHover' / 'anchorClick' は回答中の >>N のポップアップとスレ表示へのジャンプ。</summary>
    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;

            if (type == "ready")
            {
                _shellReady = true;
                if (TranscriptView.CoreWebView2 is { } core)
                {
                    foreach (var json in _pending)
                    {
                        try { core.PostWebMessageAsJson(json); }
                        catch (Exception ex) { Debug.WriteLine($"[AiChatWindow] flush failed: {ex.Message}"); }
                    }
                }
                _pending.Clear();
                return;
            }

            if (type == "openExternal")
            {
                var url = doc.RootElement.TryGetProperty("url", out var u) ? u.GetString() : null;
                OpenExternal(url);
            }
            else if (type == "cancelSection")
            {
                // 区画の「中止」ボタン (= その作業だけ中止する)
                var id = doc.RootElement.TryGetProperty("id", out var i) ? i.GetString() : null;
                if (!string.IsNullOrEmpty(id)) _vm.CancelSection(id);
            }
            else if (type == "anchorHover")
            {
                // 回答中の >>N にマウスが乗った: レスを引いてポップアップの中身を返す
                var reqId   = doc.RootElement.TryGetProperty("reqId", out var r) && r.TryGetInt32(out var rv) ? rv : 0;
                var numbers = new List<long>();
                if (doc.RootElement.TryGetProperty("numbers", out var ns) && ns.ValueKind == JsonValueKind.Array)
                    foreach (var n in ns.EnumerateArray())
                        if (n.TryGetInt64(out var v) && numbers.Count < 20) numbers.Add(v);
                var found = numbers.Count > 0 ? _vm.LookupAnchorPosts(numbers) : null;
                var posts = new List<object>();
                if (found is not null)
                    foreach (var p in found.Posts)
                        posts.Add(new { number = p.Number, name = p.Name, id = p.Id, date = p.Date, body = p.Body });
                PostToShell(new { type = "anchorPosts", reqId, title = found?.Title ?? "", posts });
            }
            else if (type == "anchorClick")
            {
                if (doc.RootElement.TryGetProperty("number", out var n) && n.TryGetInt64(out var number))
                    _ = JumpToAnchorAsync(number);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AiChatWindow] message handling failed: {ex.Message}");
        }
    }

    private async Task JumpToAnchorAsync(long number)
    {
        try { await _vm.JumpToAnchorPostAsync(number).ConfigureAwait(true); }
        catch (Exception ex) { Debug.WriteLine($"[AiChatWindow] jump to post failed: {ex.Message}"); }
    }

    /// <summary>WebView2 内からの新規ウィンドウ要求は出さず、外部ブラウザに委譲する (= 安全策)。
    /// 通常のリンクは JS 側で openExternal に変換済みなので、ここに来るのは想定外経路。</summary>
    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        OpenExternal(e.Uri);
    }

    /// <summary>http/https の URL を OS 既定ブラウザで開く。それ以外は無視。</summary>
    private static void OpenExternal(string? url)
    {
        if (string.IsNullOrEmpty(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AiChatWindow] open external failed: {ex.Message}");
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _shortcuts?.DetachAiChatWindow(this);

        _vm.UserMessageAdded -= OnUserMessageAdded;
        _vm.AssistantEvent   -= OnAssistantEvent;

        if (TranscriptView.CoreWebView2 is { } core)
        {
            core.WebMessageReceived -= OnWebMessageReceived;
            core.NewWindowRequested -= OnNewWindowRequested;
        }
        TranscriptView.Dispose();
    }

    /// <summary>入力欄のキー処理。「AIチャット」カテゴリのショートカット設定 (送信 / 改行) を参照して動作する。
    /// 既定は Enter=送信 / Shift+Enter=改行 (= ShortcutRegistry の ai_chat.send / ai_chat.newline)。
    /// **PreviewKeyDown** で受けるのが要点 — TextBox は AcceptsReturn 時に Enter / Shift+Enter を内部で
    /// 先に処理 (改行挿入) してイベントを handled 済みにするため、通常の KeyDown では届かない。トンネリングの
    /// PreviewKeyDown なら TextBox の既定処理より前に横取りできる。
    /// IME 変換中は <see cref="KeyEventArgs.Key"/> が <see cref="Key.ImeProcessed"/> になり介入しないので、
    /// 変換確定の Enter で誤送信は起きない。</summary>
    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.ImeProcessed) return; // IME 変換中は介入しない
        // 修飾キー単独は無視
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;

        var descriptor = ShortcutManager.BuildModifiedKey(Keyboard.Modifiers, key.ToString());
        var bindings   = _shortcuts?.GetBindingsForCategory(CategoryResolver.AiChatCategory);

        // ショートカット系が有効 (= マップが populate 済) なら厳密にそれに従う (= ユーザが送信を未割当にしたら送信しない)。
        if (bindings is { Count: > 0 })
        {
            if (bindings.TryGetValue(descriptor, out var actionId))
            {
                if (actionId == "ai_chat.send")
                {
                    e.Handled = true; // 改行を挿入させず送信
                    if (_vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
                }
                // ai_chat.newline は何もしない → TextBox 既定 (AcceptsReturn) が改行を挿入する。
            }
            return; // 未割当の descriptor は TextBox 既定に委ねる
        }

        // フォールバック (= ショートカット未配線): Enter=送信 / Shift+Enter=改行。
        if (key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) != ModifierKeys.Shift)
        {
            e.Handled = true;
            if (_vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
        }
    }
}
