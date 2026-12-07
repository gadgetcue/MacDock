using System.IO;
using System.Text;

namespace MacDock.Tests
{
    static class SettingsStoreTests
    {
        [Test]
        public static void ValidJsonIsReadable()
        {
            using (var d = new TempDir()) { File.WriteAllText(d.File("a.json"), "{\"x\":1}"); Assert.True(SettingsStore.Readable(d.File("a.json")), "valid json"); }
        }

        [Test]
        public static void HalfJsonIsNotReadable()
        {
            using (var d = new TempDir()) { File.WriteAllText(d.File("a.json"), "{\"x\":"); Assert.False(SettingsStore.Readable(d.File("a.json")), "truncated json"); }
        }

        [Test]
        public static void EmptyJsonIsNotReadable()
        {
            using (var d = new TempDir()) { File.WriteAllBytes(d.File("a.json"), new byte[0]); Assert.False(SettingsStore.Readable(d.File("a.json")), "empty json"); }
        }

        [Test]
        public static void EmptyDockTxtIsNotReadable()
        {
            using (var d = new TempDir()) { File.WriteAllBytes(d.File("dock.txt"), new byte[0]); Assert.False(SettingsStore.Readable(d.File("dock.txt")), "empty dock.txt"); }
        }

        [Test]
        public static void BlockOfZerosIsNotReadable()
        {
            using (var d = new TempDir()) { File.WriteAllBytes(d.File("pins.txt"), new byte[64]); Assert.False(SettingsStore.Readable(d.File("pins.txt")), "zeros"); }
        }

        [Test]
        public static void Utf16TextIsReadable()
        {
            using (var d = new TempDir()) { File.WriteAllText(d.File("pins.txt"), "Notes", Encoding.Unicode); Assert.True(SettingsStore.Readable(d.File("pins.txt")), "utf-16 with BOM"); }
        }

        [Test]
        public static void WriteLinesReplacesWholeFile()
        {
            using (var d = new TempDir())
            {
                string f = d.File("list.txt");
                File.WriteAllText(f, "old\nlonger old content\n");
                SettingsStore.WriteLines(f, new[] { "a", "b" });
                string got = File.ReadAllText(f).Replace("\r\n", "\n");
                Assert.Equal("a\nb\n", got, "content after WriteLines");
            }
        }
    }
}
