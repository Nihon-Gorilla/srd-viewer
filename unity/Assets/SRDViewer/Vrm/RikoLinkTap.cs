using UnityEngine;

namespace SRDViewer
{
    /// <summary>RikoLink の声を鳴らす口（OnAudioFilterRead はオーディオのスレッドで呼ばれる）。</summary>
    public class RikoLinkTap : MonoBehaviour
    {
        public RikoLink link;
        void OnAudioFilterRead(float[] data, int channels) { if (link != null) link.Fill(data, channels); }
    }
}
