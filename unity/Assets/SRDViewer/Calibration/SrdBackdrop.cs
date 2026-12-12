using UnityEngine;

namespace SRDViewer.Calibration
{
    /// <summary>
    /// SRD の目のカメラ（実行時に Plugin が作る）を含む全カメラの背景を、明るめの単色にする。
    /// ELF-MN1 では左右の像が少し漏れ、黒地に明るい物ほど二重が目立つ（実機の確認: 黒地 ±2cm から二重、
    /// 明るい背景なら奥 +5cm まで一重）。起動引数 -srd-bg r,g,b（0〜1）で色を変えられる。
    /// </summary>
    public class SrdBackdrop : MonoBehaviour
    {
        public Color color = new Color(0.62f, 0.6f, 0.58f);

        void Awake()
        {
            var a = System.Environment.GetCommandLineArgs();
            var i = System.Array.IndexOf(a, "-srd-bg");
            if (i >= 0 && i + 1 < a.Length)
            {
                var v = a[i + 1].Split(',');
                if (v.Length == 3 && float.TryParse(v[0], out var r) && float.TryParse(v[1], out var g) && float.TryParse(v[2], out var b))
                    color = new Color(r, g, b);
            }
        }

        void LateUpdate()
        {
            foreach (var c in Camera.allCameras)
            {
                if (c.clearFlags != CameraClearFlags.SolidColor) c.clearFlags = CameraClearFlags.SolidColor;
                c.backgroundColor = color;
            }
        }
    }
}
