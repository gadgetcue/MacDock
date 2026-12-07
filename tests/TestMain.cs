// A minimal headless test runner, so tests build with the same csc as the app and need no NuGet packages.
// Build and run:  mac-dock\build.ps1 -Tests ; out\tests\MacDock.Tests.exe
// Every public static void method marked [Test] in namespace MacDock.Tests runs; the exit code is the number of failures.

using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace MacDock.Tests
{
    [AttributeUsage(AttributeTargets.Method)]
    sealed class TestAttribute : Attribute { }

    sealed class AssertFailed : Exception { public AssertFailed(string m) : base(m) { } }

    static class Assert
    {
        public static void True(bool v, string what) { if (!v) throw new AssertFailed("expected true: " + what); }
        public static void False(bool v, string what) { if (v) throw new AssertFailed("expected false: " + what); }
        public static void Equal<T>(T want, T got, string what)
        {
            if (!object.Equals(want, got)) throw new AssertFailed(what + ": expected <" + want + "> got <" + got + ">");
        }
        public static void Throws<TEx>(Action a, string what) where TEx : Exception
        {
            try { a(); } catch (TEx) { return; }
            throw new AssertFailed("expected " + typeof(TEx).Name + ": " + what);
        }
    }

    // Calls a private static method of an app class, for small pure helpers that are not worth making public.
    static class Priv
    {
        public static object Call(Type t, string name, params object[] args)
        {
            MethodInfo m = t.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                .FirstOrDefault(x => x.Name == name && x.GetParameters().Length == args.Length);
            if (m == null) throw new AssertFailed("no method " + t.Name + "." + name);
            try { return m.Invoke(null, args); }
            catch (TargetInvocationException e) { throw e.InnerException; }
        }
    }

    // A throwaway folder per test, deleted afterwards.
    sealed class TempDir : IDisposable
    {
        public readonly string Path;
        public TempDir() { Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "macdock-tests-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Path); }
        public string File(string name) { return System.IO.Path.Combine(Path, name); }
        public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
    }

    static class TestMain
    {
        static int Main(string[] args)
        {
            string filter = args.Length > 0 ? args[0] : null;
            var tests = typeof(TestMain).Assembly.GetTypes()
                .Where(t => t.Namespace == "MacDock.Tests")
                .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public))
                .Where(m => m.GetCustomAttributes(typeof(TestAttribute), false).Length > 0)
                .Where(m => filter == null || (m.DeclaringType.Name + "." + m.Name).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(m => m.DeclaringType.Name).ThenBy(m => m.Name).ToList();
            int failed = 0;
            foreach (MethodInfo m in tests)
            {
                string name = m.DeclaringType.Name + "." + m.Name;
                try { m.Invoke(null, null); Console.WriteLine("pass  " + name); }
                catch (TargetInvocationException e) { failed++; Console.WriteLine("FAIL  " + name + ": " + e.InnerException.Message); }
            }
            Console.WriteLine(tests.Count + " tests, " + failed + " failed");
            return failed;
        }
    }
}
