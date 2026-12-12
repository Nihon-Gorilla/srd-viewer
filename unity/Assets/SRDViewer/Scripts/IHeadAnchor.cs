using UnityEngine;

namespace SRDViewer
{
    /// <summary>頭の位置を教えるモデル（Live3D のリグなど）。窓から乗り出す位置合わせ（DimensionWindow）が使う。</summary>
    public interface IHeadAnchor
    {
        /// <summary>顔の中心のワールド座標と、頭の大きさの目安（半径、ワールド）。分からなければ false。</summary>
        bool TryGetHead(out Vector3 world, out float radius);
    }
}
