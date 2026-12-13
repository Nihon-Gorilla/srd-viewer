using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace SRDMaps
{
    /// <summary>
    /// Google マップの URL（地図・航空写真・3D・ストリートビュー）や「緯度, 経度」の文字から、場所と見る向きを読む。
    /// 例:
    ///   https://www.google.com/maps/@35.6585805,139.7454329,17z
    ///   https://www.google.com/maps/@35.65858,139.74543,500m/data=!3m1!1e3          （航空写真・高さ 500m）
    ///   https://www.google.com/maps/@35.6586,139.7454,3a,75y,90h,80t/data=...      （ストリートビュー: 90h が向き）
    ///   https://www.google.com/maps/place/東京タワー/@35.65,139.74,17z/data=...!3d35.6585805!4d139.7454329
    ///   35.6585805, 139.7454329
    /// </summary>
    public struct MapsTarget
    {
        public double lat, lon;
        public double? widthMeters;   // 箱の幅に入れる範囲 [m]（ズームから見積もる）
        public double? heading;       // 北から時計回り [度]（ストリートビューの向き）
        public string label;
        public override string ToString() =>
            $"{lat.ToString("F6", CultureInfo.InvariantCulture)},{lon.ToString("F6", CultureInfo.InvariantCulture)}" +
            (widthMeters.HasValue ? $" 幅{widthMeters:F0}m" : "") + (heading.HasValue ? $" 向き{heading:F0}°" : "");
    }

    public static class MapsLink
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const string Num = @"-?\d{1,3}(?:\.\d+)?";

        static readonly Regex At = new Regex(@"@(" + Num + @"),(" + Num + @")(?:,([^/?]*))?");
        static readonly Regex Place = new Regex(@"!3d(" + Num + @")!4d(" + Num + @")");
        static readonly Regex Query = new Regex(@"[?&](?:q|ll|query|center|destination|viewpoint|cbll)=(" + Num + @")(?:,|%2C)\s*(" + Num + @")", RegexOptions.IgnoreCase);
        static readonly Regex PlainLatLon = new Regex(@"^\s*\(?\s*(" + Num + @")\s*[,、，\s]\s*(" + Num + @")\s*\)?\s*$");
        static readonly Regex PlaceName = new Regex(@"/maps/(?:place|search)/([^/@?]+)");
        static readonly Regex ShortLink = new Regex(@"^https?://(?:maps\.app\.goo\.gl|goo\.gl/maps|g\.co/kgs)/\S+$", RegexOptions.IgnoreCase);
        static readonly Regex ApiKey = new Regex(@"^\s*(AIza[0-9A-Za-z_\-]{35})\s*$");

        /// <summary>Google マップの URL らしいか（短縮リンクを含む）。</summary>
        public static bool LooksLikeMapsUrl(string s)
        {
            if (string.IsNullOrWhiteSpace(s) || s.Length > 4000) return false;
            s = s.Trim();
            return Regex.IsMatch(s, @"^https?://(?:www\.)?google\.[a-z.]+/maps", RegexOptions.IgnoreCase)
                || Regex.IsMatch(s, @"^https?://maps\.google\.[a-z.]+/", RegexOptions.IgnoreCase)
                || ShortLink.IsMatch(s);
        }

        public static bool IsShortLink(string s) => !string.IsNullOrEmpty(s) && ShortLink.IsMatch(s.Trim());

        /// <summary>Google Maps Platform の API キー（AIza で始まる 39 文字）だけが書かれているなら返す。</summary>
        public static string ApiKeyIn(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 100) return null;
            var m = ApiKey.Match(s);
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>URL か「緯度, 経度」から場所を読む。読めなければ false。</summary>
        public static bool TryParse(string s, out MapsTarget t)
        {
            t = default;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            var decoded = s;
            try { decoded = Uri.UnescapeDataString(s); } catch { }

            var m = PlainLatLon.Match(decoded);
            if (m.Success && TrySet(m.Groups[1].Value, m.Groups[2].Value, ref t)) return true;
            if (!LooksLikeMapsUrl(s)) return false;

            var ok = false;
            var at = At.Match(decoded);
            if (at.Success && TrySet(at.Groups[1].Value, at.Groups[2].Value, ref t))
            {
                ok = true;
                ReadView(at.Groups[3].Value, t.lat, ref t);
            }
            // 場所のページは !3d!4d がその場所の正確な位置（@ は画面の中心）
            var pl = Place.Match(decoded);
            if (pl.Success) { var lat = t.lat; var lon = t.lon; if (TrySet(pl.Groups[1].Value, pl.Groups[2].Value, ref t)) ok = true; else { t.lat = lat; t.lon = lon; } }
            if (!ok)
            {
                var q = Query.Match(decoded);
                if (q.Success && TrySet(q.Groups[1].Value, q.Groups[2].Value, ref t)) ok = true;
            }
            var name = PlaceName.Match(decoded);
            if (name.Success) t.label = name.Groups[1].Value.Replace('+', ' ');
            return ok;
        }

        /// <summary>場所の名前だけが分かる URL（/maps/place/名前 で座標が無いもの）から名前を返す。</summary>
        public static string PlaceNameIn(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            string d = s;
            try { d = Uri.UnescapeDataString(s); } catch { }
            var m = PlaceName.Match(d);
            return m.Success ? m.Groups[1].Value.Replace('+', ' ') : null;
        }

        static bool TrySet(string a, string b, ref MapsTarget t)
        {
            if (!double.TryParse(a, NumberStyles.Float, Inv, out var lat) || !double.TryParse(b, NumberStyles.Float, Inv, out var lon)) return false;
            if (Math.Abs(lat) > 90 || Math.Abs(lon) > 180) return false;
            t.lat = lat; t.lon = lon;
            return true;
        }

        /// <summary>@lat,lon の後ろ（17z / 500m / 3a,75y,90h,80t）から、見る範囲と向きを見積もる。</summary>
        static void ReadView(string rest, double lat, ref MapsTarget t)
        {
            if (string.IsNullOrEmpty(rest)) return;
            foreach (var part in rest.Split(','))
            {
                if (part.Length < 2) continue;
                var unit = part[part.Length - 1];
                if (!double.TryParse(part.Substring(0, part.Length - 1), NumberStyles.Float, Inv, out var v)) continue;
                switch (unit)
                {
                    case 'z':
                        // 地図のズーム: 1 ピクセルの長さ × 画面の幅（ブラウザの地図の幅を 1000 px とみる）
                        t.widthMeters = 156543.03392 * Math.Cos(lat * Math.PI / 180) / Math.Pow(2, v) * 1000;
                        break;
                    case 'm':
                        // 航空写真・3D の高さ [m]。画面の縦に入る範囲がだいたい高さと同じ
                        t.widthMeters = v;
                        break;
                    case 'h':
                        t.heading = v;
                        break;
                    case 'y':
                        // ストリートビュー（視野角 y）は近くを見ている → 街区がひとつ入るくらい
                        if (!t.widthMeters.HasValue) t.widthMeters = 250;
                        break;
                }
            }
        }
    }
}
