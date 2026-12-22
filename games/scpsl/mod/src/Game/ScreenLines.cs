using System;
using System.Collections.Generic;
using System.Linq;

namespace TakaroScpsl.Game
{
    /// <summary>
    /// An on-screen hint replaces the one before it, so a burst of replies would show only the last line.
    /// This keeps the lines that are still on a player's screen, to send them together as one hint.
    /// </summary>
    public sealed class ScreenLines
    {
        public const int MaxLines = 5;
        readonly Dictionary<string, List<KeyValuePair<DateTime, string>>> _lines = new Dictionary<string, List<KeyValuePair<DateTime, string>>>();

        public string Add(string playerId, string line, DateTime now, int seconds)
        {
            List<KeyValuePair<DateTime, string>> list;
            if (!_lines.TryGetValue(playerId, out list)) _lines[playerId] = list = new List<KeyValuePair<DateTime, string>>();
            list.RemoveAll(l => l.Key <= now);
            list.Add(new KeyValuePair<DateTime, string>(now.AddSeconds(seconds), line));
            if (list.Count > MaxLines) list.RemoveRange(0, list.Count - MaxLines);
            return string.Join("\n", list.Select(l => l.Value));
        }
    }
}
