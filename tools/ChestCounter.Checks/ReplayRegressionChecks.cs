using System.Reflection;
using System.Text.Json;
using ChestCounter;

internal static class ReplayRegressionChecks
{
    public static int Run(string output, string? replayPath)
    {
        var checks = 0;
        void Check(bool value, string message) { if (!value) throw new Exception(message); checks++; }
        var root = Path.Combine(output, "history-regression-" + Guid.NewGuid().ToString("N"));
        var store = new Store(Path.Combine(root, "upgrade"));
        var config = new Config { Profile = "fixture", CountLootCannons = true, InitialChests = new() { ["fixture"] = 2000 } };
        var oldVersion = ReplayAnalyzer.CurrentVersion - 1;
        var data = new TrackerData
        {
            AnalyzerVersion = oldVersion,
            Matches = new() { new() { SessionId = "fixture", EpicId = "fixture", ChestsOpened = 19 } },
            ProcessedFiles = new() { ["replay"] = "fixture", ["ignored"] = "skipped" },
        };
        store.SaveData(data);
        store.SaveConfig(config);
        var tracker = new Tracker(store, config, data);
        Check(tracker.UpgradeIfNeeded(), "Existing history did not trigger analysis upgrade");
        var snapshot = Directory.GetDirectories(Path.Combine(store.Folder, "backups")).Single();
        var backupStore = new Store(snapshot);
        var before = backupStore.LoadData();
        Check(before.AnalyzerVersion == oldVersion && before.Matches.Single().ChestsOpened == 19, "Pre-upgrade history was not preserved");
        Check(before.ProcessedFiles.ContainsKey("replay") && before.ProcessedFiles.ContainsKey("ignored"), "Backup was made after analysis markers were changed");
        var oldConfig = backupStore.LoadConfig()!;
        Check(oldConfig.InitialChests["fixture"] == 2000 && oldConfig.CountLootCannons, "Backup omitted settings affecting totals");
        Check(data.AnalyzerVersion == ReplayAnalyzer.CurrentVersion && !data.ProcessedFiles.ContainsKey("replay") && data.ProcessedFiles.ContainsKey("ignored"), "Upgrade markers were not updated correctly");
        Check(!tracker.UpgradeIfNeeded() && Directory.GetDirectories(Path.Combine(store.Folder, "backups")).Length == 1, "Repeated startup created another migration backup");

        var blockedStore = new Store(Path.Combine(root, "backup-failure"));
        File.WriteAllText(Path.Combine(blockedStore.Folder, "backups"), "Not a directory");
        var blocked = new TrackerData { AnalyzerVersion = oldVersion, Matches = new() { new() { ChestsOpened = 19 } }, ProcessedFiles = new() { ["replay"] = "fixture" } };
        blockedStore.SaveData(blocked);
        var originalJson = File.ReadAllText(blockedStore.DataPath);
        var refused = false;
        try { new Tracker(blockedStore, config, blocked).UpgradeIfNeeded(); }
        catch (IOException) { refused = true; }
        Check(refused && blocked.AnalyzerVersion == oldVersion && blocked.ProcessedFiles.ContainsKey("replay"), "Failed backup still mutated the migration state");
        Check(File.ReadAllText(blockedStore.DataPath) == originalJson, "Failed backup overwrote saved history");

        // New season: everyone's "chests before the counter" go back to 0 once, with a restorable copy.
        var seasonStore = new Store(Path.Combine(root, "season-reset"));
        var seasonConfig = new Config { InitialChests = new() { ["a"] = 2000, ["b"] = 15 } };
        Check(Profiles.ResetInitialChestsForSeason(seasonStore, seasonConfig), "Previous-season initial chests were not reset");
        Check(seasonConfig.InitialChests.Count == 0 && seasonStore.LoadConfig()!.InitialChests.Count == 0, "Reset initial chests not saved");
        var seasonBackup = new Store(Directory.GetDirectories(Path.Combine(seasonStore.Folder, "backups")).Single()).LoadConfig()!;
        Check(seasonBackup.InitialChests["a"] == 2000 && seasonBackup.InitialChests["b"] == 15, "Initial chests not backed up before reset");
        seasonConfig.InitialChests["a"] = 300;
        Check(!Profiles.ResetInitialChestsForSeason(seasonStore, seasonConfig) && seasonConfig.InitialChests["a"] == 300, "Chests entered after the reset were cleared again");
        var freshConfig = new Config();
        Check(!Profiles.ResetInitialChestsForSeason(new Store(Path.Combine(root, "season-fresh")), freshConfig) && freshConfig.InitialChestsSeason == Profiles.MinFortniteMajorVersion, "New install not marked for the current season");

        if (replayPath == null) return checks;
        // Real replay bytes, with all writes confined to isolated fixtures. Never touch the user's history.
        var bytes = File.ReadAllBytes(replayPath);
        using var completeStream = new MemoryStream(bytes, false);
        var completeReader = new ReplayAnalyzer();
        var complete = completeReader.Analyze(completeStream, replayPath, "");
        Check(!completeReader.IsPartialReplay && complete.IsBattleRoyale && complete.ChestsOpened > 0, "Integration fixture needs a complete BR replay with chests");
        var process = typeof(Tracker).GetMethod("Process", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var analyze = typeof(Tracker).GetMethod("Analyze", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var fraction in new[] { 0.5, 0.75 })
        {
            var cut = bytes[..(int)(bytes.Length * fraction)];
            using var cutStream = new MemoryStream(cut, false);
            var cutReader = new ReplayAnalyzer();
            var partial = cutReader.Analyze(cutStream, replayPath, "");
            Check(cutReader.IsPartialReplay && partial.SessionId == complete.SessionId && partial.ChestsOpened < complete.ChestsOpened, "Cut fixture did not reproduce a lower partial count");
            var fixtureStore = new Store(Path.Combine(root, "cut-" + fraction.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            var filePath = Path.Combine(fixtureStore.Folder, "fixture.replay");
            File.WriteAllBytes(filePath, cut);
            var existing = JsonSerializer.Deserialize<MatchRecord>(JsonSerializer.Serialize(complete))!;
            existing.AnalyzerVersion = oldVersion;
            var fixtureData = new TrackerData { Matches = new() { existing } };
            fixtureStore.SaveData(fixtureData);
            var fixtureTracker = new Tracker(fixtureStore, new Config(), fixtureData);
            var file = new FileInfo(filePath);
            var partialKey = Tracker.FileKey(file);
            var outcome = process.Invoke(fixtureTracker, new object[] { file })!;
            Check(outcome.GetType().GetProperty("Error")!.GetValue(outcome) is string, "Incomplete finalized replay was not rejected");
            Check(ReferenceEquals(fixtureData.Matches.Single(), existing) && fixtureStore.LoadData().Matches.Single().ChestsOpened == complete.ChestsOpened, "Partial replay reduced previously saved chests");
            Check(fixtureData.ProcessedFiles[partialKey].StartsWith("error:"), "Unchanged corrupt file will be retried on every scan");
            var live = (MatchRecord)analyze.Invoke(fixtureTracker, new object[] { file, TimeSpan.FromMinutes(1), true })!;
            Check(live.ChestsOpened == partial.ChestsOpened, "Live estimates no longer accept partial replay data");
            File.WriteAllBytes(filePath, bytes);
            file.Refresh();
            Check(Tracker.FileKey(file) != partialKey, "Completed file does not get a fresh processing key");
            process.Invoke(fixtureTracker, new object[] { file });
            var final = fixtureData.Matches.Single();
            Check(final.AnalyzerVersion == ReplayAnalyzer.CurrentVersion && final.ChestsOpened == complete.ChestsOpened, "Complete replay did not replace the previous analysis");
            Check(final.AnalyzedAtUtc == existing.AnalyzedAtUtc, "Reanalysis changed the original match history date");

            var emptyStore = new Store(Path.Combine(fixtureStore.Folder, "empty-history"));
            var empty = new TrackerData();
            emptyStore.SaveData(empty);
            File.WriteAllBytes(filePath, cut);
            process.Invoke(new Tracker(emptyStore, new Config(), empty), new object[] { new FileInfo(filePath) });
            Check(empty.Matches.Count == 0 && emptyStore.LoadData().Matches.Count == 0, "New partial replay was saved as a completed match");
        }
        return checks;
    }
}
