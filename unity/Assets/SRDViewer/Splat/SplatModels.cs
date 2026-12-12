using System;
using GaussianSplatting.Runtime;
using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// Gaussian Splatting のモデル（GaussianSplatAsset）を ModelLibrary の N / P の一覧に足す。
    /// メニュー「SRDViewer / GS（.ply）を取り込む」で asset を作ってここに足す。
    ///
    /// train_gs.py の ply は右手系（Y-up）なので、Unity（左手系）では Z を反転して置く
    /// （UnityGaussianSplatting のサンプルと同じやり方）。
    /// </summary>
    public class SplatModels : MonoBehaviour, IExtraModels
    {
        public GaussianSplatAsset[] assets = new GaussianSplatAsset[0];
        [Tooltip("シェーダーなどを設定済みの GaussianSplatRenderer（無効のまま置いておき、複製して使う）")]
        public GaussianSplatRenderer template;
        [Tooltip("Z を反転する（右手系の ply を左手系の Unity に置く）")]
        public bool mirrorZ = true;

        /// <summary>GS のモデルを作った時（Live3D などが動かす仕組みを足すのに使う）。引数は renderer と asset の名前。</summary>
        public static event Action<GaussianSplatRenderer, string> Created;

        public int Count => template == null ? 0 : assets.Length;
        public string Name(int index) => assets[index] != null ? assets[index].name : "(なし)";

        public Bounds Create(int index, Transform parent)
        {
            var r = Instantiate(template, parent, false);
            r.name = Name(index);
            r.m_Asset = assets[index];
            r.transform.localPosition = Vector3.zero;
            r.transform.localRotation = Quaternion.identity;
            r.transform.localScale = mirrorZ ? new Vector3(1, 1, -1) : Vector3.one;
            r.gameObject.SetActive(true);
            Created?.Invoke(r, Name(index));

            var a = assets[index];
            var min = a.boundsMin;
            var max = a.boundsMax;
            if (mirrorZ) (min.z, max.z) = (-max.z, -min.z);
            var b = new Bounds();
            b.SetMinMax(min, max);
            return b;
        }
    }
}
