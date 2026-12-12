using System.Collections;
using UnityEngine;
using UnityEngine.Networking;

namespace SRDViewer
{
    /// <summary>
    /// 押している間だけ録音して（既定 V キー）、相棒のサーバー（tools/avatar/companion.py、既定 http://localhost:8097）に送る。
    /// サーバーが聞き取り（faster-whisper）→ ローカル LLM の返事 → AvatarServer に動き・せりふを返す。
    /// 録音中は listen、送った後は返事が来るまで think。
    /// </summary>
    public class AvatarMic : MonoBehaviour
    {
        public AvatarController avatar;
        public AvatarVoice voice;
        public KeyCode key = KeyCode.V;
        public string companionUrl = "http://localhost:8097";
        [Tooltip("マイクの名前（空なら既定のマイク）")]
        public string device = "";
        public int maxSeconds = 15;
        const int Rate = 16000;

        AudioClip _clip;
        bool _recording;
        float _started;

        void Awake()
        {
            if (avatar == null) avatar = GetComponent<AvatarController>();
            if (voice == null) voice = GetComponent<AvatarVoice>();
        }

        void Update()
        {
            if (!ViewerInput.Blocked && Microphone.devices.Length > 0 && Input.GetKeyDown(key)) Begin();
            if (_recording && (Input.GetKeyUp(key) || Time.time - _started > maxSeconds)) End();
        }

        void Begin()
        {
            if (_recording) return;
            if (Microphone.devices.Length == 0)
            {
                if (avatar != null) avatar.Say("マイクが見つかりません");
                return;
            }
            if (voice != null) voice.Stop();  // 話しかけたら黙る
            var dev = string.IsNullOrEmpty(device) ? null : device;
            _clip = Microphone.Start(dev, false, maxSeconds, Rate);
            _recording = true;
            _started = Time.time;
            if (avatar != null) avatar.SetState(AvatarState.Listen);
        }

        void End()
        {
            var dev = string.IsNullOrEmpty(device) ? null : device;
            var samples = Microphone.GetPosition(dev);
            Microphone.End(dev);
            _recording = false;
            if (samples < Rate / 4)  // 0.25 秒未満は押し間違い
            {
                if (avatar != null) avatar.SetState(AvatarState.Idle);
                return;
            }
            if (avatar != null) avatar.SetState(AvatarState.Think);
            StartCoroutine(Send(AvatarVoice.ClipToWav(_clip, samples)));
        }

        IEnumerator Send(byte[] wav)
        {
            using (var r = new UnityWebRequest(companionUrl + "/listen", "POST"))
            {
                r.uploadHandler = new UploadHandlerRaw(wav) { contentType = "audio/wav" };
                r.downloadHandler = new DownloadHandlerBuffer();
                r.timeout = 60;
                yield return r.SendWebRequest();
                if (r.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogWarning($"[SRDViewer] 相棒のサーバーに届きません（{companionUrl}）: {r.error}");
                    if (avatar != null) avatar.Apply("surprised", "相棒のサーバーが動いていません");
                }
                // 返事（動き・せりふ）はサーバーが AvatarServer に送ってくる
            }
        }
    }
}
