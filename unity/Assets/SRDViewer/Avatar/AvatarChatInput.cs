using System.Collections;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace SRDViewer
{
    /// <summary>
    /// キーボードで話しかける（マイクが無い時用）。Enter で入力欄を開き、打って Enter で相棒のサーバー
    /// （tools/avatar/companion.py の /chat）に送る。Esc でやめる。日本語入力（IME）も使える。
    /// 返事（動き・せりふ・声）はサーバーが AvatarServer に送ってくる。
    /// </summary>
    public class AvatarChatInput : MonoBehaviour
    {
        public AvatarController avatar;
        public AvatarVoice voice;
        public string companionUrl = "http://localhost:8097";

        bool _open, _focus;
        string _text = "";

        void Awake()
        {
            if (avatar == null) avatar = GetComponent<AvatarController>();
            if (voice == null) voice = GetComponent<AvatarVoice>();
        }

        void Update()
        {
            if (!_open && (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)))
            {
                _open = _focus = true;
                _text = "";
                ViewerInput.Blocked = true;
                Input.imeCompositionMode = IMECompositionMode.On;
                if (voice != null) voice.Stop();
                if (avatar != null) avatar.SetState(AvatarState.Listen);
            }
        }

        void OnGUI()
        {
            if (!_open) return;
            var e = Event.current;
            if (e.type == EventType.KeyDown && GUI.GetNameOfFocusedControl() == "avatar-chat")
            {
                // 変換中（IME）の Enter は確定に使うので、文字が確定している時だけ送る
                if ((e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) && string.IsNullOrEmpty(Input.compositionString))
                {
                    var t = _text.Trim();
                    Close();
                    if (t.Length > 0) StartCoroutine(Send(t));
                    else if (avatar != null) avatar.SetState(AvatarState.Idle);
                    e.Use();
                    return;
                }
                if (e.keyCode == KeyCode.Escape)
                {
                    Close();
                    if (avatar != null) avatar.SetState(AvatarState.Idle);
                    e.Use();
                    return;
                }
            }
            var w = Mathf.Min(Screen.width - 20, 700);
            var r = new Rect((Screen.width - w) / 2f, Screen.height - 50, w, 34);
            GUI.Box(new Rect(r.x - 6, r.y - 24, r.width + 12, r.height + 30), "アバターに話しかける（Enter で送る・Esc でやめる）");
            GUI.SetNextControlName("avatar-chat");
            var style = new GUIStyle(GUI.skin.textField) { fontSize = 18 };
            _text = GUI.TextField(r, _text, 200, style);
            if (_focus)
            {
                GUI.FocusControl("avatar-chat");
                _focus = false;
            }
        }

        void Close()
        {
            _open = false;
            ViewerInput.Blocked = false;
            Input.imeCompositionMode = IMECompositionMode.Auto;
        }

        IEnumerator Send(string text)
        {
            if (avatar != null) avatar.Apply("think", $"「{(text.Length > 30 ? text.Substring(0, 30) + "…" : text)}」");
            var body = Encoding.UTF8.GetBytes("{\"text\":\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}");
            using (var r = new UnityWebRequest(companionUrl + "/chat", "POST"))
            {
                r.uploadHandler = new UploadHandlerRaw(body) { contentType = "application/json" };
                r.downloadHandler = new DownloadHandlerBuffer();
                r.timeout = 60;
                yield return r.SendWebRequest();
                if (r.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogWarning($"[SRDViewer] 相棒のサーバーに届きません（{companionUrl}）: {r.error}");
                    if (avatar != null) avatar.Apply("surprised", "相棒のサーバーが動いていません");
                }
            }
        }
    }
}
