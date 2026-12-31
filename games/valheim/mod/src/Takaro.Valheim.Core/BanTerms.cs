using System.Text.Json;
using System.Text.Json.Serialization;

namespace Takaro.Valheim.Core;

/// <summary>The reason and end of one ban, as Takaro sent them.</summary>
public sealed record BanTerm(
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("expiresAt")] DateTimeOffset? ExpiresAt);

/// <summary>
/// Reason and expiry per banned player, persisted across restarts. Valheim's ban list holds ids
/// only, so without this a timed ban from Takaro would never end and listBans could not report
/// what the operator set. A change is on disk or it did not happen: a failed save undoes it and
/// throws. A file that cannot be read is copied aside and never written; every use throws until
/// someone repairs or deletes it.
/// </summary>
public sealed class BanTerms
{
    private readonly string? path;
    private readonly object gate = new();
    private readonly Dictionary<string, BanTerm> terms = new(StringComparer.OrdinalIgnoreCase);
    private string? problem;

    public BanTerms(string? path = null)
    {
        this.path = path;
    }

    /// <summary>Why the stored terms cannot be used, or null when they can.</summary>
    public string? Problem
    {
        get
        {
            lock (gate)
            {
                return problem;
            }
        }
    }

    /// <summary>
    /// Reads the persisted terms; a missing file starts empty. An unreadable file is copied
    /// aside, kept as it is, and reported by <see cref="Problem"/>; this then throws.
    /// </summary>
    public void Load()
    {
        lock (gate)
        {
            LoadLocked();
            if (problem is not null)
            {
                throw new InvalidDataException(problem);
            }
        }
    }

    /// <summary>Throws while the stored terms cannot be read; a repaired file is read again.</summary>
    public void RequireReadable()
    {
        lock (gate)
        {
            RequireReadableLocked();
        }
    }

    /// <summary>Stores the terms of a new ban, replacing earlier ones for the same player.</summary>
    public void Record(string gameId, string? reason, DateTimeOffset? expiresAt)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return;
        }

        lock (gate)
        {
            RequireReadableLocked();
            var key = Key(gameId);
            var had = terms.TryGetValue(key, out var previous);
            terms[key] = new BanTerm(reason?.Trim() ?? string.Empty, expiresAt);
            try
            {
                Save(JsonSerializer.Serialize(terms));
            }
            catch
            {
                if (had)
                {
                    terms[key] = previous!;
                }
                else
                {
                    terms.Remove(key);
                }

                throw;
            }
        }
    }

    /// <summary>Drops the terms of the given players; returns how many were stored.</summary>
    public int Forget(IEnumerable<string> gameIds)
    {
        lock (gate)
        {
            RequireReadableLocked();
            var removed = new Dictionary<string, BanTerm>(StringComparer.OrdinalIgnoreCase);
            foreach (var gameId in gameIds.Where(id => !string.IsNullOrWhiteSpace(id)))
            {
                var key = Key(gameId);
                if (terms.TryGetValue(key, out var term) && terms.Remove(key))
                {
                    removed[key] = term;
                }
            }

            if (removed.Count == 0)
            {
                return 0;
            }

            try
            {
                Save(JsonSerializer.Serialize(terms));
            }
            catch
            {
                foreach (var entry in removed)
                {
                    terms[entry.Key] = entry.Value;
                }

                throw;
            }

            return removed.Count;
        }
    }

    public bool TryGet(string? gameId, out BanTerm term)
    {
        term = new BanTerm(string.Empty, null);
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return false;
        }

        lock (gate)
        {
            if (terms.TryGetValue(Key(gameId!), out var stored))
            {
                term = stored;
                return true;
            }
        }

        return false;
    }

    /// <summary>Players whose ban has ended at <paramref name="now"/>.</summary>
    public IReadOnlyList<string> Due(DateTimeOffset now)
    {
        lock (gate)
        {
            return terms
                .Where(entry => entry.Value.ExpiresAt is { } end && end <= now)
                .Select(entry => entry.Key)
                .ToArray();
        }
    }

    /// <summary>Drops terms for players the game no longer bans (an admin lifted them in game).</summary>
    public int Retain(IEnumerable<string> bannedIds)
    {
        var banned = new HashSet<string>(bannedIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(Key), StringComparer.OrdinalIgnoreCase);
        string[] stale;
        lock (gate)
        {
            stale = terms.Keys.Where(key => !banned.Contains(key)).ToArray();
        }

        return stale.Length == 0 ? 0 : Forget(stale);
    }

    private static string Key(string gameId) => PlayerMapper.ToCanonicalPlatformUserId(gameId.Trim());

    private void RequireReadableLocked()
    {
        if (problem is null)
        {
            return;
        }

        LoadLocked();
        if (problem is not null)
        {
            throw new InvalidOperationException(problem);
        }
    }

    private void LoadLocked()
    {
        if (path is null)
        {
            return;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (FileNotFoundException)
        {
            terms.Clear();
            problem = null;
            return;
        }
        catch (DirectoryNotFoundException)
        {
            terms.Clear();
            problem = null;
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            problem = $"The stored ban terms in {path} could not be read ({exception.Message}). "
                + "No ban can be changed or listed until that works.";
            return;
        }

        Dictionary<string, BanTerm>? stored;
        try
        {
            stored = JsonSerializer.Deserialize<Dictionary<string, BanTerm>>(bytes);
        }
        catch (Exception exception)
        {
            problem = $"The stored ban terms in {path} could not be read ({exception.Message}). "
                + "No ban can be changed or listed until that file is repaired or deleted.";
            try
            {
                problem += $" A copy is in {KeepCopy(bytes)}.";
            }
            catch (Exception copyFailure)
            {
                problem += $" Copying it aside failed too ({copyFailure.Message}).";
            }

            return;
        }

        terms.Clear();
        foreach (var entry in stored ?? new Dictionary<string, BanTerm>())
        {
            if (!string.IsNullOrWhiteSpace(entry.Key) && entry.Value is not null)
            {
                terms[Key(entry.Key)] = entry.Value with { Reason = entry.Value.Reason ?? string.Empty };
            }
        }

        problem = null;
    }

    // Named after the content, so loading the same broken file again keeps one copy.
    private string KeepCopy(byte[] bytes)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty).Substring(0, 12).ToLowerInvariant();
        var copy = Path.ChangeExtension(path!, $".unreadable-{hash}.json");
        if (!File.Exists(copy))
        {
            File.WriteAllBytes(copy, bytes);
        }

        return copy;
    }

    // A failed write leaves the previous file, never half of the new one.
    private void Save(string snapshot)
    {
        if (path is null)
        {
            return;
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, snapshot);
        if (File.Exists(path))
        {
            File.Replace(temp, path, null);
        }
        else
        {
            File.Move(temp, path);
        }
    }
}
