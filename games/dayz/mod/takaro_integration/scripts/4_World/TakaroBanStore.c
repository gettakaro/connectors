// M3 — Takaro ban list, enforced by the mod.
//
// Root cause of the M3 ban failure: the old code appended Steam64 IDs to
// "ban.txt" / "battleye/bans.txt" via OpenFile() with a bare relative path.
// Enforce only resolves prefixed paths ($profile:, $saves:, ...), so nothing was
// ever written, listBans always returned [], and a banned player could rejoin.
// Vanilla ban.txt also expects the 44-char DayZ player ID, not a Steam64.
//
// Now: bans live in $profile:TakaroIntegration/bans.txt, one per line
//   <steam64>|<expiresAt ISO or "-" = permanent>|<reason or "-">
// and MissionServer.InvokeOnConnect kicks a banned player (with a notification).
class TakaroBanStore
{
    static const string BAN_FILE = "$profile:TakaroIntegration/bans.txt";

    // False when the file exists but cannot be read (permissions, a lock, a folder in its
    // place). Then nothing may be written over it and nothing may be reported as "no bans":
    // callers answer an error until the file reads again.
    static bool Load(out array<string> ids, out array<string> expires, out array<string> reasons)
    {
        if (!FileExist(BAN_FILE)) return true;
        FileHandle f = OpenFile(BAN_FILE, FileMode.READ);
        if (f == 0)
        {
            TakaroLog.Error("TakaroBanStore: " + BAN_FILE + " exists but cannot be read: ban, unban and listBans answer an error until it can (joins are not checked meanwhile)");
            return false;
        }
        string line;
        while (FGets(f, line) >= 0)
        {
            line.TrimInPlace();
            if (line == "" || line.IndexOf("//") == 0) continue;
            array<string> parts = new array<string>;
            line.Split("|", parts);
            if (parts.Count() < 1 || parts[0] == "") continue;
            ids.Insert(parts[0]);
            // Enforce's string.Split drops empty tokens, so "permanent" is stored as "-".
            string exp = "";
            if (parts.Count() >= 2 && parts[1] != "-") exp = parts[1];
            expires.Insert(exp);
            string reason = "";
            if (parts.Count() >= 3)
            {
                reason = parts[2];
                if (reason == "-") reason = "";
                for (int i = 3; i < parts.Count(); i++) reason += "|" + parts[i];
            }
            reasons.Insert(reason);
        }
        CloseFile(f);
        return true;
    }

    // True only when the file was written and reads back with every ban.
    static bool Save(array<string> ids, array<string> expires, array<string> reasons)
    {
        MakeDirectory("$profile:TakaroIntegration");
        FileHandle f = OpenFile(BAN_FILE, FileMode.WRITE);
        if (f == 0) { TakaroLog.Error("TakaroBanStore: cannot write " + BAN_FILE); return false; }
        FPrintln(f, "// Takaro bans: steam64|expiresAt(ISO, - = permanent)|reason");
        for (int i = 0; i < ids.Count(); i++)
        {
            string e = expires[i];
            if (e == "" || e == "null") e = "-";
            string r = reasons[i];
            if (r == "") r = "-";
            FPrintln(f, ids[i] + "|" + e + "|" + r);
        }
        CloseFile(f);

        array<string> backIds = new array<string>;
        array<string> backEx = new array<string>;
        array<string> backRs = new array<string>;
        if (!Load(backIds, backEx, backRs) || backIds.Count() != ids.Count())
        {
            TakaroLog.Error("TakaroBanStore: " + BAN_FILE + " did not read back after writing");
            return false;
        }
        for (int j = 0; j < ids.Count(); j++)
        {
            if (backIds[j] != ids[j]) { TakaroLog.Error("TakaroBanStore: " + BAN_FILE + " did not read back after writing"); return false; }
        }
        return true;
    }

    // expiresAt as UTC to the second, "YYYY-MM-DDTHH:MM:SS[.fff]Z": the form the sidecar hands
    // over and the only one IsExpired can compare.
    static bool IsUtcIso(string s)
    {
        if (s.Length() < 20 || s.Substring(s.Length() - 1, 1) != "Z") return false;
        string digits = "0123456789";
        for (int i = 0; i < 19; i++)
        {
            string ch = s.Get(i);
            if (i == 4 || i == 7) { if (ch != "-") return false; }
            else if (i == 10) { if (ch != "T") return false; }
            else if (i == 13 || i == 16) { if (ch != ":") return false; }
            else if (digits.IndexOf(ch) < 0) return false;
        }
        if (s.Length() == 20) return true;
        if (s.Get(19) != ".") return false;
        for (int k = 20; k < s.Length() - 1; k++)
        {
            if (digits.IndexOf(s.Get(k)) < 0) return false;
        }
        return s.Length() > 21;
    }

    static bool IsExpired(string expiresAt)
    {
        if (expiresAt == "" || expiresAt == "null") return false;
        string now = TakaroEventFactory.NowIso();
        string a = expiresAt;
        if (a.Length() > 19) a = a.Substring(0, 19);
        string b = now.Substring(0, 19);
        return a <= b;
    }

    // "" when the ban is stored, else why not.
    static string Add(string steamId, string expiresAt, string reason)
    {
        array<string> ids = new array<string>;
        array<string> ex = new array<string>;
        array<string> rs = new array<string>;
        if (!Load(ids, ex, rs)) return "the ban file cannot be read";
        reason.Replace("|", "/");
        reason.Replace("\n", " ");
        int idx = ids.Find(steamId);
        if (idx >= 0) { ex[idx] = expiresAt; rs[idx] = reason; }
        else { ids.Insert(steamId); ex.Insert(expiresAt); rs.Insert(reason); }
        if (!Save(ids, ex, rs)) return "the ban file cannot be written";
        return "";
    }

    // "" when the player is no longer banned (removed is false if there was no ban), else why not.
    static string Remove(string steamId, out bool removed)
    {
        removed = false;
        array<string> ids = new array<string>;
        array<string> ex = new array<string>;
        array<string> rs = new array<string>;
        if (!Load(ids, ex, rs)) return "the ban file cannot be read";
        int idx = ids.Find(steamId);
        if (idx < 0) return "";
        ids.Remove(idx); ex.Remove(idx); rs.Remove(idx);
        if (!Save(ids, ex, rs)) return "the ban file cannot be written";
        removed = true;
        return "";
    }

    static bool IsBanned(string steamId, out string reason)
    {
        array<string> ids = new array<string>;
        array<string> ex = new array<string>;
        array<string> rs = new array<string>;
        Load(ids, ex, rs);
        int idx = ids.Find(steamId);
        if (idx < 0) return false;
        if (IsExpired(ex[idx])) return false;
        reason = rs[idx];
        return true;
    }
}

// Notify, emit player-disconnected, then disconnect after a short delay so the
// client can read the reason. Instance-based so CallLater has a live target.
class TakaroKicker
{
    static ref TakaroKicker s_Instance;
    static const int KICK_DELAY_MS = 2500;
    // Players whose disconnect Takaro already has, during the delay before they really leave.
    // getPlayers leaves them out, so Takaro does not see them online again and read an
    // inventory that is gone a moment later.
    ref map<string, bool> m_Leaving = new map<string, bool>;

    static bool IsLeaving(PlayerIdentity id)
    {
        if (!id || !s_Instance) return false;
        return s_Instance.m_Leaving.Contains(id.GetId());
    }

    static TakaroKicker Get()
    {
        if (!s_Instance) s_Instance = new TakaroKicker();
        return s_Instance;
    }

    void Kick(PlayerBase pb, PlayerIdentity id, string title, string reason, bool reportDisconnect = true)
    {
        if (!id) return;
        string body = reason;
        if (body == "") body = "No reason given";
        if (pb)
            NotificationSystem.SendNotificationToPlayerExtended(pb, 5.0, title, body, "");
        TakaroBridge bridge = TakaroBridge.Cast(TakaroBridgeAccessor.Get());
        if (bridge && reportDisconnect) bridge.OnPlayerKickedByTakaro(pb, id);
        m_Leaving.Set(id.GetId(), true);
        TakaroLog.Info(title + " " + id.GetPlainId() + ": " + body);
        GetGame().GetCallQueue(CALL_CATEGORY_SYSTEM).CallLater(this.DoDisconnect, KICK_DELAY_MS, false, id);
    }

    void DoDisconnect(PlayerIdentity id)
    {
        if (!id) return;
        m_Leaving.Remove(id.GetId());
        PlayerBase pb = TakaroLogout.FindPlayer(id);
        TakaroLogout.Run(pb, id);
    }
}

// Ends a player's session the way a normal logout does. GetGame().DisconnectPlayer on its own
// skips MissionServer.PlayerDisconnected, which is where vanilla saves the character, unlocks it
// in the hive and removes the body: a Takaro kick, ban or shutdown then lost everything since the
// last autosave, and a fresh spawn not saved yet came back as a new character. MissionServer
// lives in 5_Mission, so it installs the real implementation (TakaroMissionLogout) at init; this
// fallback only disconnects.
class TakaroLogout
{
    static ref TakaroLogout s_Impl;

    static void Run(PlayerBase pb, PlayerIdentity id)
    {
        if (!id) return;
        if (pb && s_Impl)
            s_Impl.Logout(pb, id, id.GetId());
        else
            GetGame().DisconnectPlayer(id);
    }

    static PlayerBase FindPlayer(PlayerIdentity id)
    {
        array<Man> players = new array<Man>;
        GetGame().GetPlayers(players);
        for (int i = 0; i < players.Count(); i++)
        {
            PlayerBase pb = PlayerBase.Cast(players[i]);
            if (pb && pb.GetIdentity() == id) return pb;
        }
        return null;
    }

    void Logout(PlayerBase pb, PlayerIdentity id, string uid)
    {
        GetGame().DisconnectPlayer(id);
    }
}
