// Real-time dictation: words are typed while the phrase is still being spoken (Whisper's running transcript, or the Windows
// recogniser's when that is the engine) and the part not yet confirmed is corrected in place when the final arrives. Only the
// characters this dictation just typed are ever taken back, and not after a click, a navigation key or a change of window.

using System;
using System.Linq;
using System.Text;

namespace MacDock
{
    sealed partial class DictationPill
    {
        readonly bool live = SetCfg.Get("dictation-mode") != "accurate";
        string tail = "";          // typed into the field but not yet confirmed
        IntPtr tailWindow;
        int ignoreUntil;           // the user moved on: results for speech up to this moment are already in the field

        int skip, shownWords;      // words of the phrase being spoken that are already in the field, and not typed again

        // The text less its first n words.
        internal static string After(string text, int n)
        {
            if (n <= 0) return text;
            string[] words = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return n >= words.Length ? "" : string.Join(" ", words, n, words.Length - n);
        }


        // Whisper's text for the speech that ended at "ended": it replaces what Windows heard up to then.
        void Confirm(string text, int ended)
        {
            lock (gate)
            {
                partial = ""; heardAt = Environment.TickCount;
                int done = skip; skip = 0; shownWords = 0;
                if (ignoreUntil != 0 && ended - ignoreUntil <= 0) return;
                text = After(text, done);
                if (text.Length > 0 || done == 0) Queue(text);
            }
        }

        // Called with the gate held: what the unconfirmed words should look like in the field.
        string Unconfirmed()
        {
            if (!live || (stopping && finished)) return null; // null: leave what is there
            var words = new StringBuilder();
            bool capital = startOfSentence, typed = typedAny;
            if (partial.Length > 0 && partial != "Transcribing...")
            {
                shownWords = partial.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Length;
                string rest = After(partial, skip);
                if (rest.Length > 0) words.Append(Format(rest, ref capital, ref typed));
            }
            return words.ToString();
        }

        // UI thread, once a frame: commits confirmed text and brings the unconfirmed words up to date.
        void TypeNow()
        {
            if (Held(0x10) || Held(0x11) || Held(0x12) || Held(0x5B) || Held(0x5C)) return; // the app would read the text as commands
            string commit, want;
            lock (gate)
            {
                if (tail.Length > 0 && (Native.GetForegroundWindow() != tailWindow || (Moved() && !Bounds.Contains(System.Windows.Forms.Cursor.Position)))) // a click on the bubble only stops
                {
                    // Taking characters back now could delete the wrong text.
                    skip = shownWords; // the same phrase comes again in full: only its new words are typed
                    tail = ""; partial = ""; ignoreUntil = Environment.TickCount; pending.Length = 0;
                    startOfSentence = false; typedAny = true;
                }
                commit = pending.ToString(); pending.Length = 0;
                want = Unconfirmed();
            }
            if (want == null) { if (commit.Length == 0) return; want = ""; }
            string target = commit + want;
            if (target == tail && commit.Length == 0) return;
            int same = 0;
            while (same < tail.Length && same < target.Length && tail[same] == target[same]) same++;
            Type(target.Substring(same), tail.Length - same);
            tail = target.Length >= commit.Length ? target.Substring(commit.Length) : "";
            tailWindow = Native.GetForegroundWindow();
        }

        // A click or a key that moves the insertion point since the last frame.
        static bool Moved()
        {
            return new[] { 0x01, 0x02, 0x08, 0x09, 0x0D, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2E }.Any(k => Held(k));
        }
    }
}
