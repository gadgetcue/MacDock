// Sports scores for one followed team: an island pop-up when its game starts, the score changes or it ends.
// Off by default; also needs "Allow internet features". The only network call is ESPN's public scoreboard for the
// chosen league, once a minute (no key; nothing about the user is sent).
// Settings keys (dock.txt): island-sports, island-sports-league, island-sports-team.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace MacDock
{
    static class SportsCfg
    {
        public static readonly string[] Names = { "Premier League", "La Liga", "NBA", "NFL", "NHL", "MLB" };
        public static readonly string[] Paths = { "soccer/eng.1", "soccer/esp.1", "basketball/nba", "football/nfl", "hockey/nhl", "baseball/mlb" };
        public static bool On { get { return NetCfg.Allowed && SetCfg.GetBool("island-sports", false); } }
        public static int League { get { return Math.Max(0, Array.IndexOf(Paths, SetCfg.Get("island-sports-league"))); } }
        public static string Team { get { return (SetCfg.Get("island-sports-team") ?? "").Trim(); } }
    }

    sealed partial class IslandForm
    {
        DateTime sportsAt = DateTime.MinValue;
        volatile bool sportsBusy;
        string sportsGame, sportsSeen; // the followed game and what was last seen of it

        // Hub thread, once a second.
        void CheckSports()
        {
            string team = SportsCfg.Team;
            if (!SportsCfg.On || team.Length == 0) { sportsGame = sportsSeen = null; return; }
            if (sportsBusy || (DateTime.Now - sportsAt).TotalSeconds < 60) return;
            sportsAt = DateTime.Now;
            sportsBusy = true;
            string path = SportsCfg.Paths[SportsCfg.League];
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string json;
                    json = Http.GetString("https://site.api.espn.com/apis/site/v2/sports/" + path + "/scoreboard", HttpWhy.Background);
                    ReadScores(json, team);
                }
                catch (Exception ex) { Program.Log("Sports scores: " + ex.Message); }
                finally { sportsBusy = false; }
            });
        }

        static object At(object node, string key)
        {
            var d = node as IDictionary<string, object>;
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        static IEnumerable Items(object node) { return node as IEnumerable ?? new object[0]; }

        void ReadScores(string json, string team)
        {
            object root = new JavaScriptSerializer { MaxJsonLength = 16 << 20 }.DeserializeObject(json);
            foreach (object ev in Items(At(root, "events")))
                foreach (object game in Items(At(ev, "competitions")))
                {
                    var sides = new List<string>();
                    bool mine = false;
                    foreach (object side in Items(At(game, "competitors")))
                    {
                        object t = At(side, "team");
                        string name = At(t, "displayName") as string ?? "", abbr = At(t, "abbreviation") as string ?? "";
                        if (name.IndexOf(team, StringComparison.OrdinalIgnoreCase) >= 0 || abbr.Equals(team, StringComparison.OrdinalIgnoreCase)) mine = true;
                        sides.Add(abbr + " " + At(side, "score"));
                    }
                    if (!mine || sides.Count != 2) continue;
                    object type = At(At(ev, "status"), "type");
                    string state = At(type, "state") as string; // pre, in, post
                    string id = At(ev, "id") as string, now = state + "|" + sides[0] + "|" + sides[1];
                    // The first sight of a game says something only while it is being played.
                    bool tell = id == sportsGame ? now != sportsSeen : state == "in";
                    sportsGame = id; sportsSeen = now;
                    if (tell && state != "pre")
                        MorePop(sides[0] + "  –  " + sides[1], At(type, "shortDetail") as string, "sportscourt", PopGreen, 5);
                    return;
                }
        }
    }

    sealed partial class SettingsForm
    {
        void SportsSettings()
        {
            Head("Sports scores");
            SetCard c = NewCard();
            Toggle(c, "Sports score pop-ups (uses internet)", SetCfg.GetBool("island-sports", false), v => SetCfg.SetBool("island-sports", v));
            int at = SportsCfg.League;
            Link(c, "League", SportsCfg.Names[at], () =>
            {
                SetCfg.Set("island-sports-league", SportsCfg.Paths[(at + 1) % SportsCfg.Paths.Length], false);
                BuildPage(current);
            });
            Field(c, "Team", SportsCfg.Team, null, false, v => SetCfg.Set("island-sports-team", v.Length == 0 ? null : v, false));
            Note("Needs \"Allow internet features\". Scores come from ESPN once a minute.");
        }
    }
}
