// "Check for Updates..." : compares the running version with the latest GitHub release, downloads its installer to
// %LOCALAPPDATA%\MacDockUpdates, checks the SHA-256 the release states and its Authenticode signature, and runs it only when the person clicks Install. The dock never
// renames or replaces its own exe. Settings live in %APPDATA%\MacDock, which the installer does not touch.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MacDock
{
    static class Updater
    {
        const string Api = "https://api.github.com/repos/gadgetcue/MacDock/releases/latest";
        const string Downloads = "https://github.com/gadgetcue/MacDock/releases/download/";
        const string Setup = "MacDock-Setup.exe";
        static int busy;

        // The publisher every installer must be signed by: a certificate thumbprint or the exact "CN=..." of the signing
        // certificate. While empty (releases are not signed yet) the checksum is the only check, and the Install question
        // says so. Once set, an installer that is unsigned or signed by anyone else is refused.
        internal const string Publisher = "";

        // Not Downloads: a folder only MacDock writes to, so nothing can be planted next to the installer before it runs.
        static string UpdateDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacDockUpdates"); } }

        internal sealed class Release { public string Tag, Url, Sha, SumsUrl; }

        internal static void Run()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            var t = new Thread(() =>
            {
                try { Do(); }
                catch (Exception e) { Program.Log("update: " + e); try { UpdateToast.Post("Update failed: " + e.Message, 8); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); } }
                finally { busy = 0; }
            });
            t.IsBackground = true;
            t.SetApartmentState(ApartmentState.STA); // the Install question
            t.Start();
        }

        static Version Parse(string s)
        {
            Match m = Regex.Match(s ?? "", @"\d+(\.\d+){1,3}");
            Version v;
            return m.Success && Version.TryParse(m.Value, out v) ? v : null;
        }

        // The installer and its SHA-256 from the release JSON (GitHub's asset "digest", else the SHA256SUMS.txt asset).
        // Only addresses under this project's own release downloads are accepted.
        internal static Release Pick(string json)
        {
            var o = new JavaScriptSerializer { MaxJsonLength = 8 << 20 }.DeserializeObject(json) as Dictionary<string, object>;
            if (o == null) return null;
            object v;
            var r = new Release { Tag = o.TryGetValue("tag_name", out v) ? v as string : null };
            var assets = o.TryGetValue("assets", out v) ? v as object[] : null;
            foreach (object a in assets ?? new object[0])
            {
                var d = a as Dictionary<string, object>;
                if (d == null) continue;
                string name = d.TryGetValue("name", out v) ? v as string : null;
                string url = d.TryGetValue("browser_download_url", out v) ? v as string : null;
                if (url == null || !url.StartsWith(Downloads, StringComparison.OrdinalIgnoreCase)) continue;
                if (name == Setup)
                {
                    r.Url = url;
                    string digest = d.TryGetValue("digest", out v) ? v as string : null;
                    if (digest != null && digest.StartsWith("sha256:")) r.Sha = digest.Substring(7);
                }
                else if (name == "SHA256SUMS.txt") r.SumsUrl = url;
            }
            return r;
        }

        internal static string FromSums(string sums)
        {
            Match m = Regex.Match(sums ?? "", @"(?im)^([0-9a-f]{64})[ \t]+\*?" + Regex.Escape(Setup) + @"\s*$");
            return m.Success ? m.Groups[1].Value : null;
        }

        internal static bool Matches(string file, string sha)
        {
            if (sha == null || sha.Length != 64) return false;
            using (var h = SHA256.Create())
            using (var s = File.OpenRead(file))
                return BitConverter.ToString(h.ComputeHash(s)).Replace("-", "").Equals(sha, StringComparison.OrdinalIgnoreCase);
        }

        static string Get(string url)
        {
            using (var wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "MacDock-Updater";
                return wc.DownloadString(url);
            }
        }

        static void Do()
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            UpdateToast.Post("Checking for updates…", 30);
            Release r = Pick(Get(Api));
            Version latest = r == null ? null : Parse(r.Tag), cur = Parse(Application.ProductVersion);
            if (latest == null) throw new Exception("no release found");
            if (cur != null && latest <= cur) { Thread.Sleep(2000); UpdateToast.Post("MacDock " + cur + " is up to date."); return; }
            if (r.Url == null) throw new Exception("the release has no " + Setup);
            if (r.Sha == null && r.SumsUrl != null) r.Sha = FromSums(Get(r.SumsUrl));
            if (r.Sha == null) throw new Exception("the release states no SHA-256 for the installer");

            UpdateToast.Post("Downloading MacDock " + latest + "…", 600);
            string dir = UpdateDir;
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "MacDock-Setup-" + latest + ".exe");
            if (!File.Exists(file) || !Matches(file, r.Sha))
            {
                using (var wc = new WebClient())
                {
                    wc.Headers[HttpRequestHeader.UserAgent] = "MacDock-Updater";
                    wc.DownloadFile(r.Url, file);
                }
                if (!Matches(file, r.Sha)) { File.Delete(file); throw new Exception("the download did not match its checksum and was removed"); }
            }
            UpdateToast.Dismiss();
            Offer(file, latest.ToString(), r.Sha);
        }

        // Nothing runs unless the person clicks Yes (No is the default button).
        internal static void Offer(string file, string version, string sha)
        {
            string trust = Trust(file, Publisher);
            if (MacBox.Show("MacDock " + version + " is downloaded and its checksum matches.\n\n" + trust + "\n\n" + file + "\n\nInstall it now? Your pins and settings are kept.",
                "MacDock Update", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2, (MessageBoxOptions)0x40000) != DialogResult.Yes) return;
            if (!Matches(file, sha)) throw new Exception("the installer changed after it was checked");
            Trust(file, Publisher); // again, right before it runs
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
        }

        // A line for the Install question; throws (and deletes nothing) when a pinned publisher doesn't match.
        internal static string Trust(string file, string publisher)
        {
            Authenticode.Result a = Authenticode.Check(file);
            Program.Log("update: signature " + (a.Signed ? (a.Trusted ? "valid" : "INVALID 0x" + a.Code.ToString("X8")) + " " + a.Subject : "none"));
            if (!string.IsNullOrEmpty(publisher))
            {
                if (!Authenticode.SignedBy(a, publisher))
                    throw new Exception(a.Signed ? "the installer is not signed by MacDock's publisher (" + (a.Subject ?? "unknown") + ")" : "the installer is not signed");
                return "Signed by " + a.Subject + ".";
            }
            if (a.Signed && !a.Trusted) throw new Exception("the installer's signature is not valid");
            return a.Trusted ? "Signed by " + a.Subject + "." : "This installer is not signed. Only its published checksum was checked.";
        }
    }
}
