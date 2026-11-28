// Optional status lines written by scripts (active ability, potion timers...) and script heartbeats.
// Scripts don't need to reference this library: they write to a shared dictionary stored in the AppDomain,
// so the same scripts keep working on Windows, where this library is not used.
//
// Contract: AppDomain.CurrentDomain.GetData("UOErebor.StatusLines") is a
// ConcurrentDictionary<string, Tuple<string, DateTime>> (key -> text, end of validity in UTC).
//   - DateTime.MaxValue = line without a countdown, otherwise the remaining time is shown,
//   - keys starting with "_hb:" are heartbeats: (description, last beat). When a heartbeat is older
//     than 30 s, the status gump turns red and shows "<description> is not running!",
//   - "_header" = short text shown next to the player's name (e.g. a mage's charger state),
//   - "_exp" = "current|needed for next level|level" -> experience bar,
//   - other keys starting with "_" are ignored (internal data of scripts),
//   - "equip:<anything>" = "name|value" -> EQUIPMENT section (bonuses of worn items), two columns,
//   - "button:<command>" = label -> a button that runs the Infusion command <command> (without the comma).
// Gold in the backpack is shown when it is more than GoldThreshold.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Infusion.LegacyApi;

namespace Infusion.Scripts.UOErebor.Extensions.StatusBars
{
    public static class ScriptStatus
    {
        public const string AppDomainKey = "UOErebor.StatusLines";
        public static readonly TimeSpan HeartbeatLimit = TimeSpan.FromSeconds(30);

        public struct Line
        {
            public string Text;
            public string Remaining;   // "" = no countdown
            public int Seconds;        // -1 = no countdown
        }

        /// <summary>The shared dictionary (created on first use), so scripts can also get it from here.</summary>
        public static ConcurrentDictionary<string, Tuple<string, DateTime>> Data
        {
            get
            {
                var d = AppDomain.CurrentDomain.GetData(AppDomainKey) as ConcurrentDictionary<string, Tuple<string, DateTime>>;
                if (d != null)
                    return d;
                lock (typeof(ScriptStatus))
                {
                    d = AppDomain.CurrentDomain.GetData(AppDomainKey) as ConcurrentDictionary<string, Tuple<string, DateTime>>;
                    if (d == null)
                    {
                        d = new ConcurrentDictionary<string, Tuple<string, DateTime>>();
                        AppDomain.CurrentDomain.SetData(AppDomainKey, d);
                    }
                    return d;
                }
            }
        }

        private static ConcurrentDictionary<string, Tuple<string, DateTime>> Existing()
            => AppDomain.CurrentDomain.GetData(AppDomainKey) as ConcurrentDictionary<string, Tuple<string, DateTime>>;

        /// <summary>Gold in the backpack is shown only above this amount.</summary>
        public static long GoldThreshold { get; set; } = 20000;

        /// <summary>Gold in the backpack (including bags inside it).</summary>
        public static long GoldInBackpack()
        {
            try
            {
                return UO.Items.InBackPack(true).Where(i => (ushort)i.Type == 0x0EED).Sum(i => (long)i.Amount);
            }
            catch { return 0; }
        }

        /// <summary>Value of a key that is still valid (null when missing or expired).</summary>
        public static string Value(string key)
        {
            var d = Existing();
            if (d == null || !d.TryGetValue(key, out var v) || v.Item2 < DateTime.UtcNow) return null;
            return v.Item1;
        }

        /// <summary>Experience from "_exp" = "current|next|level".</summary>
        public static bool Experience(out int current, out int next, out int level)
        {
            current = next = level = 0;
            var v = Value("_exp");
            if (v == null) return false;
            var p = v.Split('|');
            return p.Length == 3 && int.TryParse(p[0], out current) && int.TryParse(p[1], out next)
                && int.TryParse(p[2], out level) && next > 0;
        }

        /// <summary>Bonuses of worn equipment from "equip:*" keys (name, value), sorted by name.</summary>
        public static KeyValuePair<string, string>[] Equipment()
        {
            var d = Existing();
            if (d == null) return new KeyValuePair<string, string>[0];
            var now = DateTime.UtcNow;
            return d.Where(kv => kv.Key.StartsWith("equip:") && kv.Value.Item2 > now)
                .Select(kv => kv.Value.Item1.Split('|'))
                .Where(p => p.Length == 2)
                .Select(p => new KeyValuePair<string, string>(p[0], p[1]))
                .OrderBy(p => p.Key).ToArray();
        }

        /// <summary>Buttons from "button:<command>" keys (command, label), sorted by command.</summary>
        public static KeyValuePair<string, string>[] Buttons()
        {
            var d = Existing();
            if (d == null) return new KeyValuePair<string, string>[0];
            var now = DateTime.UtcNow;
            return d.Where(kv => kv.Key.StartsWith("button:") && kv.Value.Item2 > now)
                .Select(kv => new KeyValuePair<string, string>(kv.Key.Substring(7), kv.Value.Item1))
                .OrderBy(kv => kv.Key).ToArray();
        }

        /// <summary>Runs an Infusion command from a button (in the background, errors go to the log).</summary>
        internal static void RunCommand(string command)
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                try { UO.CommandHandler.Invoke(command); }
                catch (Exception ex) { try { UO.Log($"Button {command}: {ex.Message}"); } catch { } }
            });
        }

        /// <summary>Texts of warnings about scripts that stopped sending heartbeats.</summary>
        public static string[] Warnings()
        {
            var d = Existing();
            if (d == null) return new string[0];
            var now = DateTime.UtcNow;
            return d.Where(kv => kv.Key.StartsWith("_hb:") && now - kv.Value.Item2 > HeartbeatLimit)
                .Select(kv => kv.Value.Item1 + " is not running!")
                .OrderBy(x => x).ToArray();
        }

        public static Line[] Current()
        {
            var d = Existing();
            if (d == null) return new Line[0];

            var now = DateTime.UtcNow;
            var list = new List<Line>();
            foreach (var kv in d.ToArray())
            {
                if (kv.Key.StartsWith("_") || kv.Key.StartsWith("equip:") || kv.Key.StartsWith("button:")) continue;
                var end = kv.Value.Item2;
                if (end == DateTime.MaxValue)
                {
                    list.Add(new Line { Text = kv.Value.Item1, Remaining = "", Seconds = -1 });
                    continue;
                }
                var remaining = end - now;
                if (remaining <= TimeSpan.Zero)
                {
                    if (remaining < TimeSpan.FromSeconds(-5))
                        ((ICollection<KeyValuePair<string, Tuple<string, DateTime>>>)d).Remove(kv);
                    continue;
                }
                int s = (int)Math.Ceiling(remaining.TotalSeconds);
                list.Add(new Line { Text = kv.Value.Item1, Seconds = s, Remaining = s >= 60 ? $"{s / 60}:{s % 60:00}" : $"{s} s" });
            }
            // lines without a countdown first, then by remaining time
            return list.OrderBy(p => p.Seconds < 0 ? 0 : 1).ThenBy(p => p.Seconds).ThenBy(p => p.Text).ToArray();
        }
    }
}
