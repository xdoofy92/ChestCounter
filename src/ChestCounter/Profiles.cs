using System.Globalization;
using System.Text.RegularExpressions;

namespace ChestCounter;

/// <summary>An Epic account that recorded replays on this PC. Stats are kept per profile.</summary>
public sealed record Profile(string Key, string Name, int Matches, int Chests, DateTime LastPlayed);

/// <summary>
/// Replays saved on a PC are normally those of its player, so the replay owner (the recording player) is tracked.
/// When several accounts recorded replays here, each one gets its own profile and the player picks the account
/// they play on: the overlay and the report only show that profile.
/// </summary>
public static class Profiles
{
    /// <summary>Minimum Fortnite major version counted: only the current season (v44.X) counts.</summary>
    public const int MinFortniteMajorVersion = 44;

    /// <summary>Start of the current season, for matches without a readable version (v44.00, after the Dec 5 event).</summary>
    public static readonly DateTime SeasonStartUtc = new(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Extracts the Fortnite major version from the engine branch string (e.g. "++Fortnite+Release-43.00" -> 43).
    /// </summary>
    public static int? ParseFortniteMajorVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var match = Regex.Match(version, @"(?:Release-|v|\b)(\d+)\.(\d+)", RegexOptions.IgnoreCase);
        if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major))
        {
            return major;
        }

        return null;
    }

    /// <summary>
    /// True when the match belongs to the current season (Fortnite v44.X) or later.
    /// Matches from earlier versions (v43 and before) are kept in the history but excluded from statistics.
    /// </summary>
    public static bool IsSupportedVersion(MatchRecord? m)
    {
        if (m == null)
        {
            return false;
        }

        var major = ParseFortniteMajorVersion(m.GameVersion);
        if (major.HasValue)
        {
            return major.Value >= MinFortniteMajorVersion;
        }

        // If GameVersion is missing or unparseable, check the match date against the season start.
        var when = m.MatchStartUtc ?? m.AnalyzedAtUtc;
        if (when != default && when < SeasonStartUtc)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Once per season: the "chests before the counter" of every profile go back to 0, because only this season's
    /// chests count now. A copy of the previous settings is saved first; if that fails nothing changes.
    /// Returns true when values were actually cleared (to tell the player).
    /// </summary>
    public static bool ResetInitialChestsForSeason(Store store, Config config)
    {
        if (config.InitialChestsSeason >= MinFortniteMajorVersion)
        {
            return false;
        }
        var cleared = config.InitialChests.Values.Any(n => n > 0);
        if (cleared)
        {
            store.BackupConfig(config, $"initial-chests-before-v{MinFortniteMajorVersion}");
        }
        config.InitialChests.Clear();
        config.InitialChestsSeason = MinFortniteMajorVersion;
        store.SaveConfig(config);
        return cleared;
    }

    // Explicit standard BR playlists. Unknown modes fail closed; a chest alone proves nothing.
    public static bool IsBattleRoyalePlaylist(string? playlist)
    {
        var name = (playlist ?? "").Split('/').Last().Split('.').Last();
        return Regex.IsMatch(name, @"^Playlist_(?:Default(?:Solo|Duo|Trio|Squad)|Trios|Habanero(?:BR_|_NoBuildBR_)?(?:Solo|Duo|Trio|Squad)|NoBuildBR_(?:Solo|Duo|Trio|Squad)|(?:Ranked|RankedNoBuildBR|NoBuildBR_Ranked)_(?:Solo|Duo|Trio|Squad))$", RegexOptions.IgnoreCase);
    }

    /// <summary>Stable key of a match's account: Epic id (survives a name change), else the display name.</summary>
    public static string Key(MatchRecord m) => !string.IsNullOrEmpty(m.EpicId) ? m.EpicId : m.PlayerName ?? "";

    public static List<Profile> List(TrackerData d, Config? c = null) => d.Matches
        .GroupBy(Key)
        .Select(g =>
        {
            var validMatches = g.Where(m => c == null ? IsSupportedVersion(m) && IsBattleRoyalePlaylist(m.Playlist) : Counted(m, c)).ToList();
            if (validMatches.Count == 0)
            {
                return null;
            }
            var latest = validMatches.OrderByDescending(When).First();
            var name = validMatches.OrderByDescending(When).Select(m => m.PlayerName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
            var chests = validMatches.Sum(m => (c != null ? Adjust(m, c)! : m).ChestsOpened);
            return new Profile(g.Key, name ?? L.T("Cuenta desconocida", "Unknown account"), validMatches.Count, chests, When(latest));
        })
        .Where(p => p != null)
        .Select(p => p!)
        .OrderByDescending(p => p.LastPlayed)
        .ToList();

    private static DateTime When(MatchRecord m) => m.MatchStartUtc ?? m.AnalyzedAtUtc;

    /// <summary>The selected profile when it exists, else the most recently played one (null = no match yet).</summary>
    public static Profile? Current(TrackerData d, Config c)
    {
        var all = List(d, c);
        return all.FirstOrDefault(p => p.Key == c.Profile) ?? all.FirstOrDefault();
    }

    /// <summary>
    /// The data of one profile only, as seen by the window, the overlay and the report. With the "count ammo
    /// boxes / food boxes / loot cannons" settings, the matches are copies whose total includes them.
    /// </summary>
    public static TrackerData View(TrackerData d, Config c)
    {
        var current = Current(d, c);
        return new TrackerData
        {
            Version = d.Version,
            AnalyzerVersion = d.AnalyzerVersion,
            CreatedUtc = d.CreatedUtc,
            Matches = d.Matches.Where(m => (current == null || Key(m) == current.Key) && Counted(m, c)).Select(m => Adjust(m, c)!).ToList(),
            ProcessedFiles = d.ProcessedFiles,
        };
    }

    /// <summary>Local day a match was played on.</summary>
    public static DateTime Day(MatchRecord m) => When(m).ToLocalTime().Date;

    /// <summary>True when the match counts for statistics (current season v44.X+ and respects the "count from" date setting).</summary>
    public static bool Counted(MatchRecord m, Config c) =>
        IsBattleRoyalePlaylist(m.Playlist) && IsSupportedVersion(m) && (c.CountFrom is not { } from || Day(m) >= from.Date);

    /// <summary>A match as shown: its total also includes the non-chest kinds and, if chosen, the teammates' chests.</summary>
    public static MatchRecord? Adjust(MatchRecord? m, Config c) => m?.WithExtras(c.ExtraKinds(), c.CountTeammateChests, c.CountTeammateTreasures);

    /// <summary>Estimated chests opened before the tool for a profile key ("" = before the first match).</summary>
    public static int InitialChests(Config c, string? key) =>
        c.InitialChests != null && c.InitialChests.TryGetValue(key ?? "", out var n) ? Math.Max(0, n) : 0;

    /// <summary>Estimated chests opened before the tool for the profile shown.</summary>
    public static int InitialChests(TrackerData d, Config c) => InitialChests(c, Current(d, c)?.Key);

    public static string Describe(Profile p) =>
        $"{p.Name}  ({L.Count(p.Matches, "partida", "partidas", "match", "matches")}, {L.Count(p.Chests, "cofre", "cofres", "chest", "chests")})";
}
