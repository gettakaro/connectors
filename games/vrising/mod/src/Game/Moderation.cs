using System;
using System.Collections.Generic;
using System.Text;
using ProjectM;
using ProjectM.Network;
using Stunlock.Network;
using Unity.Collections;

namespace TakaroVRising.Game
{
    /// <summary>Chat output through the game's own system messages. Main thread only.</summary>
    public static class Chat
    {
        /// <summary>System messages are a FixedString512Bytes: cut to 500 UTF-8 bytes on a character boundary.</summary>
        public static string Fit(string s)
        {
            s = (s ?? "").Replace("\r", "");
            if (Encoding.UTF8.GetByteCount(s) <= 500) return s;
            var sb = new StringBuilder();
            int bytes = 0;
            foreach (char c in s)
            {
                int n = Encoding.UTF8.GetByteCount(c.ToString());
                if (bytes + n > 497) break;
                sb.Append(c); bytes += n;
            }
            return sb + "...";
        }

        public static void ToAll(string text)
        {
            var fs = new FixedString512Bytes(text);
            ServerChatUtils.SendSystemMessageToAllClients(Ecs.EM, ref fs);
        }

        public static void ToUser(Players.Info p, string text)
        {
            var fs = new FixedString512Bytes(text);
            User u = Ecs.Read<User>(p.UserEntity);
            ServerChatUtils.SendSystemMessageToClient(Ecs.EM, u, ref fs);
        }
    }

    /// <summary>The game's own kick and ban list (KickBanSystem_Server._LocalBanList, saved to banlist.txt). Main thread only.</summary>
    public static class Moderation
    {
        public static void Kick(ulong platformId, ConnectionStatusChangeReason why)
        {
            Ecs.System<ServerBootstrapSystem>().Kick(platformId, why, false, 0);
        }

        static FileUserList BanList { get { return Ecs.System<KickBanSystem_Server>()._LocalBanList; } }

        public static void AddBan(ulong platformId)
        {
            FileUserList l = BanList;
            if (!l.Contains(platformId)) { l.Add(platformId); l.Save(); }
        }

        public static void RemoveBan(ulong platformId)
        {
            FileUserList l = BanList;
            if (l.Contains(platformId)) { l.Remove(platformId); l.Save(); }
        }

        public static List<ulong> BannedIds()
        {
            var ids = new List<ulong>();
            var e = BanList._Set.GetEnumerator();
            while (e.MoveNext()) ids.Add(e.Current);
            return ids;
        }
    }
}
