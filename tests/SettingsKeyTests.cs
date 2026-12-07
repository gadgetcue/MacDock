// dock.txt directive matching: "@key value", "@key=value" and "@key" alone, never a longer key that starts the same.

namespace MacDock.Tests
{
    static class SettingsKeyTests
    {
        static bool IsKey(string line, string key) { return (bool)Priv.Call(typeof(SetCfg), "IsKey", line, key); }

        [Test]
        public static void MatchesSeparators()
        {
            Assert.True(IsKey("@auto-hide-dock on", "auto-hide-dock"), "space");
            Assert.True(IsKey("@auto-hide-dock=on", "auto-hide-dock"), "equals");
            Assert.True(IsKey("@auto-hide-dock\ton", "auto-hide-dock"), "tab");
            Assert.True(IsKey("  @auto-hide-dock", "auto-hide-dock"), "leading spaces, no value");
            Assert.True(IsKey("@Auto-Hide-Dock on", "auto-hide-dock"), "case-insensitive");
        }

        [Test]
        public static void RejectsOtherKeys()
        {
            Assert.False(IsKey("@auto-hide-dock-delay 3", "auto-hide-dock"), "longer key");
            Assert.False(IsKey("auto-hide-dock on", "auto-hide-dock"), "no @");
            Assert.False(IsKey("# @auto-hide-dock on", "auto-hide-dock"), "comment");
        }
    }
}
