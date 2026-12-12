using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace SRDViewer.EditorTools
{
    /// <summary>
    /// メニュー「SRDViewer / アバターにする」: ビューア（DisplayVolume）に AvatarController・AvatarServer・声（AvatarVoice・AvatarMic）・せりふの吹き出しを足す。
    /// 何度実行してもよい（足りない部品だけ足す）。
    /// 先に「ビューアをシーンに置く」で DisplayVolume を置いておく。
    /// </summary>
    public static class AvatarSetup
    {
        // GetComponent はエディタでは「偽の null」を返すので ?? は使えない
        static T GetOrAdd<T>(GameObject go) where T : Component
        {
            var c = go.GetComponent<T>();
            return c != null ? c : Undo.AddComponent<T>(go);
        }

        [MenuItem("SRDViewer/アバターにする")]
        static void Setup()
        {
            if (EditorApplication.isPlaying)
            {
                EditorUtility.DisplayDialog("SRDViewer", "再生中は変更が保存されません。再生を止めてから実行してください。", "OK");
                return;
            }
            var volume = Object.FindFirstObjectByType<DisplayVolume>();
            if (volume == null)
            {
                EditorUtility.DisplayDialog("SRDViewer", "DisplayVolume がありません。先に「SRDViewer > ビューアをシーンに置く」を実行してください。", "OK");
                return;
            }
            var go = volume.gameObject;
            var library = go.GetComponent<ModelLibrary>();

            var avatar = GetOrAdd<AvatarController>(go);
            avatar.library = library;
            avatar.volume = volume;
            if (library != null && library.modelRoot != null)
                avatar.turntable = library.modelRoot.GetComponent<TurntableController>();

            var bubbleTr = go.transform.Find("AvatarBubble");
            if (bubbleTr == null)
            {
                var b = new GameObject("AvatarBubble");
                Undo.RegisterCreatedObjectUndo(b, "Avatar Bubble");
                b.transform.SetParent(go.transform, false);
                bubbleTr = b.transform;
            }
            var bubble = GetOrAdd<AvatarBubble>(bubbleTr.gameObject);
            bubble.volume = volume;
            avatar.bubble = bubble;

            var voice = GetOrAdd<AvatarVoice>(go);  // AudioSource も付く
            voice.avatar = avatar;
            var mic = GetOrAdd<AvatarMic>(go);
            mic.avatar = avatar;
            mic.voice = voice;

            var chat = GetOrAdd<AvatarChatInput>(go);
            chat.avatar = avatar;
            chat.voice = voice;

            var inbox = GetOrAdd<AvatarInbox>(go);
            inbox.avatar = avatar;
            inbox.voice = voice;

            var server = GetOrAdd<AvatarServer>(go);
            server.avatar = avatar;
            server.voice = voice;

            var director = GetOrAdd<ShotDirector>(go);  // F9 で台本どおりに収録（docs/shots.md）
            director.avatar = avatar;
            director.voice = voice;
            director.library = library;
            director.volume = volume;

            EditorUtility.SetDirty(go);
            EditorSceneManager.MarkSceneDirty(go.scene);
            Selection.activeGameObject = go;
            Debug.Log("[SRDViewer] アバターにしました。シーンを保存（Ctrl+S）して再生すると http://localhost:8096/state で動かせます。" +
                      "1〜0 キーで動きを試せます（A で止める）。Enter で文字、V を押している間は声で話しかけられます（companion.py が要る）");
        }
    }
}
