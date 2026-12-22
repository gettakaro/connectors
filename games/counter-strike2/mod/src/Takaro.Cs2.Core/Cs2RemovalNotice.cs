using System.Text;

namespace Takaro.Cs2.Core;

/// <summary>
/// CS2's disconnect screen only shows the game's own fixed texts, so a kick or ban reason has to
/// reach the player while they are still connected.
/// </summary>
public static class Cs2RemovalNotice
{
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(5);
    private const int MaxReasonLength = 200;

    public static string Text(bool banned, string? reason)
    {
        var lead = banned ? "You are banned from this server" : "You are being kicked from this server";
        var clean = Clean(reason);
        return clean.Length == 0 ? $"{lead}." : $"{lead}: {clean}";
    }

    // One line, without the control characters CS2 reads as chat colors.
    private static string Clean(string? reason)
    {
        var builder = new StringBuilder();
        foreach (var character in reason ?? "")
        {
            var next = char.IsControl(character) || char.IsWhiteSpace(character) ? ' ' : character;
            if (next == ' ' && (builder.Length == 0 || builder[^1] == ' ')) continue;
            builder.Append(next);
            if (builder.Length == MaxReasonLength) break;
        }
        return builder.ToString().TrimEnd();
    }
}
