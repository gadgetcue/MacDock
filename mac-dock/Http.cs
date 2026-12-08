// One place for simple HTTP GETs: TLS 1.2+, a user agent, gzip, a connect/read timeout, a cap on total time and size,
// and the "Allow internet features" gate. Use Background for anything the dock fetches on its own (weather, quotes,
// scores); use UserAsked only right after the user clicked something that obviously goes online (find icons, download).

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;

namespace MacDock
{
    enum HttpWhy { Background, UserAsked }

    static class Http
    {
        public const int DefaultTimeoutMs = 15000;
        public const int DefaultMaxBytes = 8 * 1024 * 1024;

        static Http() { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }

        public static string GetString(string url, HttpWhy why, int timeoutMs = DefaultTimeoutMs, int maxBytes = DefaultMaxBytes)
        {
            byte[] b = GetBytes(url, why, timeoutMs, maxBytes);
            using (var r = new StreamReader(new MemoryStream(b), Encoding.UTF8, true)) return r.ReadToEnd(); // honours a BOM
        }

        public static byte[] GetBytes(string url, HttpWhy why, int timeoutMs = DefaultTimeoutMs, int maxBytes = DefaultMaxBytes)
        {
            if (why == HttpWhy.Background && !NetCfg.Allowed) throw new InvalidOperationException(NetCfg.Blocked);
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs; req.UserAgent = "MacDock";
            req.AutomaticDecompression = DecompressionMethods.GZip; // .NET cannot read zlib-wrapped "deflate" answers (Open-Meteo)
            using (var res = req.GetResponse())
            using (var s = res.GetResponseStream())
            using (var ms = new MemoryStream())
            {
                if (res.ContentLength > maxBytes) throw new IOException("Answer too large");
                var buf = new byte[16384]; int n;
                var time = Stopwatch.StartNew();
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > maxBytes) throw new IOException("Answer too large");
                    if (time.ElapsedMilliseconds > 2L * timeoutMs) throw new IOException("Answer too slow");
                }
                return ms.ToArray();
            }
        }
    }
}
