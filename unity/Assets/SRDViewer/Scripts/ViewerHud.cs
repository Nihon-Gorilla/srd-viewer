using UnityEngine;

namespace SRDViewer
{
    /// <summary>H で表示を切り替える簡単な操作説明とモデル名（開発中の確認用）。</summary>
    public class ViewerHud : MonoBehaviour
    {
        public ModelLibrary library;
        public bool visible = true;

        void Update()
        {
            if (!ViewerInput.Blocked && Input.GetKeyDown(KeyCode.H)) visible = !visible;
        }

        void OnGUI()
        {
            if (!visible) return;
            GUI.Label(new Rect(10, 10, 600, 80),
                $"{library.CurrentName}\n左ドラッグ 回転 / Shift+ホイール 拡大 / Space 自動回転 / R 戻す / N・P 切り替え / H 表示");
        }
    }
}
