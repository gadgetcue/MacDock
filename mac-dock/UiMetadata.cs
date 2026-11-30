using System;
using System.Collections.Generic;
using System.Threading;

namespace MacDock
{
    // Fixed STA workers isolate shell extensions/COM. Never wait for these jobs from a window thread.
    static class UiMetadata
    {
        sealed class Value { public object Data; public long At; }
        sealed class Job { public string Key; public Func<object> Read; }
        static readonly object gate = new object();
        static readonly Dictionary<string, Value> cache = new Dictionary<string, Value>();
        static readonly HashSet<string> pending = new HashSet<string>();
        static readonly Queue<Job> jobs = new Queue<Job>();
        internal static Action Changed;
        static UiMetadata()
        {
            for (int i = 0; i < 2; i++)
            {
                var t = new Thread(Loop) { IsBackground = true, Name = "Dock metadata" };
                t.SetApartmentState(ApartmentState.STA); t.Start();
            }
        }
        public static T Get<T>(string key, Func<T> read, T fallback)
        {
            lock (gate)
            {
                Value v; bool hit = cache.TryGetValue(key, out v);
                if ((!hit || System.Diagnostics.Stopwatch.GetTimestamp() - v.At > System.Diagnostics.Stopwatch.Frequency * 30L) && jobs.Count < 256 && pending.Add(key))
                { jobs.Enqueue(new Job { Key = key, Read = () => (object)read() }); Monitor.Pulse(gate); }
                return hit ? (T)v.Data : fallback;
            }
        }
        static void Loop()
        {
            while (true)
            {
                Job j; lock (gate) { while (jobs.Count == 0) Monitor.Wait(gate); j = jobs.Dequeue(); }
                object data;
                try { data = j.Read(); }
                catch (Exception e) { Program.Log(e); lock (gate) pending.Remove(j.Key); continue; }
                lock (gate)
                {
                    if (cache.Count >= 4096) cache.Clear();
                    cache[j.Key] = new Value { Data = data, At = System.Diagnostics.Stopwatch.GetTimestamp() };
                    pending.Remove(j.Key);
                }
                try { var changed = Changed; if (changed != null) changed(); } catch { }
            }
        }
    }
}
