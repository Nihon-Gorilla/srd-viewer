using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// glb 以外のモデル（Gaussian Splatting など）を ModelLibrary の N / P の一覧に足すための口。
    /// 同じシーンにこれを実装した MonoBehaviour を置くと、glb の後ろに並ぶ。
    /// </summary>
    public interface IExtraModels
    {
        int Count { get; }
        string Name(int index);
        /// <summary>parent の下にモデルを作り、parent のローカル座標での範囲を返す（箱に収めるのに使う）。</summary>
        Bounds Create(int index, Transform parent);
    }

    /// <summary>読み込みに時間がかかるモデル（VRM など）用。</summary>
    public interface IExtraModelsAsync : IExtraModels
    {
        /// <summary>
        /// parent の下にモデルを作り、parent のローカル座標での範囲を返す（null なら Renderer の範囲で収める）。
        /// 失敗したら例外を投げるか、parent の下に何も作らずに null を返す。
        /// </summary>
        System.Threading.Tasks.Task<Bounds?> CreateAsync(int index, Transform parent);
    }
}
