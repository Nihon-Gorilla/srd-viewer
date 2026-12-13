using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace SRDDepth
{
    /// <summary>
    /// tools/depthcast/depthcast.py が書く共有メモリ "SRDDepthCast" を読み、色と深度のテクスチャにする。
    /// 配置: ヘッダー 64 バイト（'SDC1', seq int64（書いている間は奇数）, 色 w/h, 深度 w/h, 時刻 ms int64）
    ///       + 色 RGBA8（最大 1920×1920）+ 深度 float16（最大 1024×1024、0=奥 1=手前）。行は下から。
    /// Mono の MemoryMappedFile は Windows の名前付きマッピングを開けない場合があるので kernel32 を直接使う。
    /// </summary>
    public class DepthCastReader : IDisposable
    {
        const string Name = "SRDDepthCast";
        const int Header = 64, MaxColor = 1920 * 1920 * 4, MaxDepth = 1024 * 1024 * 2;
        const uint FILE_MAP_READ = 0x0004;

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr OpenFileMappingW(uint access, bool inherit, string name);
        [DllImport("kernel32", SetLastError = true)]
        static extern IntPtr MapViewOfFile(IntPtr h, uint access, uint offHi, uint offLo, UIntPtr bytes);
        [DllImport("kernel32")] static extern bool UnmapViewOfFile(IntPtr p);
        [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);

        IntPtr _h, _p;
        long _lastSeq;
        float _nextTry;
        public Texture2D Color { get; private set; }
        public Texture2D Depth { get; private set; }
        public long Frames { get; private set; }
        public long LastStamp { get; private set; }
        public bool Connected => _p != IntPtr.Zero;

        bool Open()
        {
            if (_p != IntPtr.Zero) return true;
            if (Time.realtimeSinceStartup < _nextTry) return false;
            _nextTry = Time.realtimeSinceStartup + 1f;
            _h = OpenFileMappingW(FILE_MAP_READ, false, Name);
            if (_h == IntPtr.Zero) return false;
            _p = MapViewOfFile(_h, FILE_MAP_READ, 0, 0, UIntPtr.Zero);
            if (_p == IntPtr.Zero) { CloseHandle(_h); _h = IntPtr.Zero; return false; }
            Debug.Log("[Depth] 共有メモリにつないだ");
            return true;
        }

        /// <summary>新しい 1 枚があればテクスチャを更新して true。</summary>
        public unsafe bool Poll()
        {
            if (!Open()) return false;
            var b = (byte*)_p;
            if (b[0] != 'S' || b[1] != 'D' || b[2] != 'C' || b[3] != '1') return false;
            var seq = *(long*)(b + 4);
            if ((seq & 1) != 0 || seq == _lastSeq) return false;
            var cw = *(int*)(b + 16); var ch = *(int*)(b + 20);
            var dw = *(int*)(b + 24); var dh = *(int*)(b + 28);
            var stamp = *(long*)(b + 32);
            if (cw <= 0 || ch <= 0 || dw <= 0 || dh <= 0 || cw * ch * 4 > MaxColor || dw * dh * 2 > MaxDepth) return false;
            if (Color == null || Color.width != cw || Color.height != ch)
            {
                if (Color != null) UnityEngine.Object.Destroy(Color);
                Color = new Texture2D(cw, ch, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, name = "DepthCastColor" };
            }
            if (Depth == null || Depth.width != dw || Depth.height != dh)
            {
                if (Depth != null) UnityEngine.Object.Destroy(Depth);
                Depth = new Texture2D(dw, dh, TextureFormat.RHalf, false, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear, name = "DepthCastDepth" };
            }
            Color.LoadRawTextureData((IntPtr)(b + Header), cw * ch * 4);
            Depth.LoadRawTextureData((IntPtr)(b + Header + MaxColor), dw * dh * 2);
            Color.Apply(false);
            Depth.Apply(false);
            _lastSeq = seq;
            LastStamp = stamp;
            Frames++;
            return true;
        }

        public void Dispose()
        {
            if (_p != IntPtr.Zero) UnmapViewOfFile(_p);
            if (_h != IntPtr.Zero) CloseHandle(_h);
            _p = _h = IntPtr.Zero;
        }
    }
}
