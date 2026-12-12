using UnityEngine;

namespace SRDViewer
{
    /// <summary>
    /// モデル側を回す・拡大する（空間再現ディスプレイではカメラは目の位置で決まるので動かさない）。
    /// 左ドラッグ: 回転、ホイール: 拡大縮小、Space: 自動回転、R: 元に戻す。
    /// RunWithout モードの視点操作（右ドラッグ・ホイール）と重ならないよう、ホイールは Shift を押している間だけ。
    /// 入力は Input Manager（SRD の RunWithout の条件に合わせる）。
    /// </summary>
    public class TurntableController : MonoBehaviour
    {
        public float dragSpeed = 0.3f;
        public float zoomSpeed = 0.1f;
        public Vector2 scaleRange = new Vector2(0.2f, 8f);
        public float pitchLimit = 60f;
        public bool autoRotate = true;
        [Tooltip("自動回転の速さ [度/秒]")]
        public float autoSpeed = 12f;

        float _yaw, _pitch, _scale = 1f;

        void Update()
        {
            if (!ViewerInput.Blocked && Input.GetKeyDown(KeyCode.Space)) autoRotate = !autoRotate;
            if (!ViewerInput.Blocked && Input.GetKeyDown(KeyCode.R)) ResetView();

            if (Input.GetMouseButton(0))
            {
                autoRotate = false;
                _yaw -= Input.GetAxis("Mouse X") * dragSpeed * 10f;
                _pitch = Mathf.Clamp(_pitch + Input.GetAxis("Mouse Y") * dragSpeed * 10f, -pitchLimit, pitchLimit);
            }
            else if (autoRotate)
            {
                _yaw += autoSpeed * Time.deltaTime;
            }

            var wheel = Input.mouseScrollDelta.y;
            if (wheel != 0 && (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)))
                _scale = Mathf.Clamp(_scale * (1f + wheel * zoomSpeed), scaleRange.x, scaleRange.y);

            transform.localRotation = Quaternion.Euler(_pitch, _yaw, 0f);
            transform.localScale = Vector3.one * _scale;
        }

        /// <summary>今の回転 [度]（収録の台本で回す時に使う）。</summary>
        public float Yaw { get => _yaw; set => _yaw = value; }

        public void ResetView()
        {
            _yaw = _pitch = 0f;
            _scale = 1f;
        }
    }
}
