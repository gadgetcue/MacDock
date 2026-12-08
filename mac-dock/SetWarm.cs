// Settings: first-visit costs paid ahead, off the UI thread. Compiling the page code (FillPage alone is huge), decoding the
// wallpaper previews and scanning for music players each took a good part of a second the first time a page was opened.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace MacDock
{
    sealed partial class SettingsForm
    {
        static int warmed;

        // Called once, from the prewarm shortly after the dock starts.
        static void WarmInBackground()
        {
            if (Interlocked.Exchange(ref warmed, 1) != 0) return;
            var t = new Thread(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try { CompileCode(); } catch (Exception ex) { Program.Log(ex); }
                long compiled = sw.ElapsedMilliseconds;
                try { foreach (var p in WpStore.All.ToList()) Small(p); } catch (Exception ex) { Program.Log(ex); }
                long previews = sw.ElapsedMilliseconds;
                try { MusicApps.Warm(SetCfg.Get(MediaFeed.MusicAppKey)); } catch (Exception ex) { Program.Log(ex); }
                Program.Log("SET warm-up: code " + compiled + " ms, previews " + (previews - compiled) + " ms, music apps " + (sw.ElapsedMilliseconds - previews) + " ms");
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "settings-warm" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        // Makes the JIT compile every method of the Settings window and its controls now.
        static void CompileCode()
        {
            var types = new List<Type>();
            Action<Type> add = null;
            add = type => { types.Add(type); foreach (Type n in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) add(n); };
            foreach (Type t in typeof(SettingsForm).Assembly.GetTypes())
                if (t.Name.StartsWith("Set") || t == typeof(SettingsForm) || t.Name == "SideIcons" || t.Name == "WallBadge" || t.Name == "RowSymbol" || t.Name == "OverlayScrollbar") add(t);
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (Type type in types.Distinct())
            {
                if (type.ContainsGenericParameters) continue;
                foreach (MethodBase m in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
                    try { if (!m.IsAbstract && !m.ContainsGenericParameters) RuntimeHelpers.PrepareMethod(m.MethodHandle); } catch (Exception ignoredEx) { DockLog.Swallowed(ignoredEx); }
            }
        }
    }
}
