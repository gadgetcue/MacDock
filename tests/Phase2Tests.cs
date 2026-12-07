using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace MacDock.Tests
{
    static class CrashLoopTests
    {
        [Test]
        public static void StopsAfterTooManyRecentRestarts()
        {
            DateTime now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
            var recent = Enumerable.Range(0, Program.LoopMax).Select(i => now.AddSeconds(-30 * i).Ticks).ToList();
            Assert.True(Program.TooMany(recent, now), Program.LoopMax + " restarts in a few minutes");
        }

        [Test]
        public static void OldRestartsDontCount()
        {
            DateTime now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
            var old = Enumerable.Range(0, 20).Select(i => now.AddMinutes(-10 - i).Ticks).ToList();
            Assert.False(Program.TooMany(old, now), "restarts older than the window");
            Assert.False(Program.TooMany(new List<long>(), now), "no restarts");
        }
    }

    static class KeyStorageTests
    {
        [Test]
        public static void SealedKeyRoundTrips()
        {
            byte[] secret = Encoding.ASCII.GetBytes("private key bytes");
            byte[] stored = LocalSendNode.Seal(secret);
            Assert.False(Encoding.ASCII.GetString(stored).Contains("private key"), "stored in plain text");
            Assert.Equal("private key bytes", Encoding.ASCII.GetString(LocalSendNode.Unseal(stored)), "round trip");
        }
    }
}
