// Quiet synthesized sounds for the island opening and for its buttons. Off unless "@island-sounds on".

using System;
using System.IO;
using System.Media;
using System.Text;

namespace MacDock
{
    static class IslandSounds
    {
        static SoundPlayer open, tap;

        public static void Expand() { Play(ref open, 520, 780, 0.09); }
        public static void Action() { Play(ref tap, 900, 900, 0.035); }

        static void Play(ref SoundPlayer player, double from, double to, double seconds)
        {
            try
            {
                if (player == null) { player = new SoundPlayer(Wave(from, to, seconds)); player.Load(); }
                player.Play(); // returns immediately
            }
            catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
        }

        // 16-bit mono sine glide with a soft attack and exponential decay.
        static MemoryStream Wave(double from, double to, double seconds)
        {
            const int rate = 44100;
            int n = (int)(rate * seconds);
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms, Encoding.ASCII);
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + n * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write(n * 2);
            double phase = 0;
            for (int i = 0; i < n; i++)
            {
                double t = i / (double)n, env = Math.Min(1, i / (rate * 0.004)) * Math.Exp(-4 * t) * (1 - t);
                phase += 2 * Math.PI * (from + (to - from) * t) / rate;
                w.Write((short)(Math.Sin(phase) * env * 3200));
            }
            w.Flush();
            ms.Position = 0;
            return ms;
        }
    }
}
