using UnityEngine;
using UniVRM10.FastSpringBones;

namespace SRDViewer
{
    /// <summary>
    /// 髪や服の揺れ（スプリングボーン）を、決まった間隔（1/60 秒）で進める。
    /// SRD の表示ではフレームの間隔が 3ms と 30ms で交互にばらつく（12/12 に記録）。揺れの計算（verlet）は
    /// 「前のフレームの動きをそのまま次へ持ち越す」ので、30ms 分の動きを 3ms のフレームに持ち越して行き過ぎ、髪が跳ねる。
    /// そこで UniVRM の毎フレームの更新を止め（Manual）、経過時間をためて 1/60 秒ずつ進める。
    /// 起動引数 -spring-raw で元の（毎フレームの）更新に戻す（比べる用）。
    /// </summary>
    [DefaultExecutionOrder(10000)] // Vrm10Instance が体の骨を動かした後
    public class VrmSpringStep : MonoBehaviour
    {
        public const float Step = 1f / 60f;
        static readonly bool Raw = System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "-spring-raw") >= 0;
        float _acc;

        void LateUpdate()
        {
            if (Raw) return;
            var svc = FastSpringBoneService.Instance;
            if (svc.UpdateType != FastSpringBoneService.UpdateTypes.Manual) { svc.UpdateType = FastSpringBoneService.UpdateTypes.Manual; _acc = 0; }
            _acc = Mathf.Min(_acc + Time.deltaTime, Step * 4); // 長く止まった後に一気に進めない
            while (_acc >= Step)
            {
                svc.ManualUpdate(Step);
                _acc -= Step;
            }
        }
    }
}
