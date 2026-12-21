using System.Reflection;
using System.Text.Json;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Confirmation residuals for the scale/locale sweep (central log safety,
/// corruption classification, multiset CSV completeness and per-column profile recovery).</summary>
public sealed class ConfirmationScaleTests
{
    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            if (dir is null) throw new DirectoryNotFoundException("Repo root not found.");
            return dir.FullName;
        }
    }

    private static bool IsCorruption(Exception exception) =>
        (bool)typeof(AppServices).GetMethod("IsCorruption", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [exception])!;

    [Fact]
    public void EveryLogMessageIsSanitizedCentrally()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/Capture/CaptureLog.cs"));
        Assert.Contains("SanitizePaths(message)", source);

        const string message = "Alert settings file 'C:\\Users\\someone\\store\\alerts.db' is corrupt";
        var sanitized = (string)typeof(CaptureLog)
            .GetMethod("SanitizePaths", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [message])!;
        Assert.DoesNotContain("C:\\Users", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("store\\", sanitized, StringComparison.Ordinal);
        Assert.Contains("alerts.db", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyCorruptAndNotADatabaseAreTreatedAsCorruption()
    {
        Assert.True(IsCorruption(new JsonException("bad column")));
        Assert.True(IsCorruption(new SqliteException("corrupt", 11)));
        Assert.True(IsCorruption(new SqliteException("not a database", 26)));
        Assert.False(IsCorruption(new SqliteException("busy", 5)));
        Assert.False(IsCorruption(new SqliteException("readonly", 8)));
        Assert.False(IsCorruption(new SqliteException("full", 13)));
        Assert.False(IsCorruption(new SqliteException("cantopen", 14)));
        Assert.False(IsCorruption(new SqliteException("ioerr", 10)));
    }

    private static string WriteIdenticalLegs(string group, int count)
    {
        var header = "group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes";
        var lines = Enumerable.Range(0, count).Select(i =>
            $"{group},2026-12-20T12:{i:00}:00.000Z,Alice,s1,trade,T4_CLOTH,1,10,0,same-leg");
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-multiset-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, string.Join("\n", new[] { header }.Concat(lines)) + "\n");
        return path;
    }

    [Fact]
    public async Task GroupCompletenessComparesLegCountsNotUniqueBodies()
    {
        var path = WriteIdenticalLegs("g", 2);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            // One stored leg with the right body: a set comparison would call the two-leg
            // group complete and skip it, losing a leg.
            await service.AddAsync(new JournalEntryInput("trade",
                new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero), "Alice", "s1",
                "T4_CLOTH", 1, 10, 0, "same-leg", "g"));
            Assert.Equal(2, await service.ImportCsvAsync(path));
            Assert.Equal(2, (await service.QueryAsync(new JournalFilter())).Count);

            // Three stored duplicates: more rows than planned is also incomplete.
            await service.AddAsync(new JournalEntryInput("trade",
                new DateTimeOffset(2026, 12, 20, 12, 1, 0, TimeSpan.Zero), "Alice", "s1",
                "T4_CLOTH", 1, 10, 0, "same-leg", "g"));
            Assert.Equal(2, await service.ImportCsvAsync(path));
            Assert.Equal(2, (await service.QueryAsync(new JournalFilter())).Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task StoreBatchWriterCommitsManyLegsInOneTransaction()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/Journal/JournalStore.cs"));
        var start = source.IndexOf("public async Task<int> AddDetailedBatchAsync", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task<long> InsertDetailedAsync", start, StringComparison.Ordinal);
        var method = source[start..end];
        Assert.Equal(1, method.Split("BeginTransaction()").Length - 1);

        await using var store = new JournalStore(":memory:");
        var entries = Enumerable.Range(0, 12).Select(i => new JournalEntryInput("trade",
            new DateTimeOffset(2026, 12, 20, 12, i, 0, TimeSpan.Zero), "Alice", "s1",
            "T4_CLOTH", 1, 10, 0, $"batch-{i}", "batch")).ToArray();
        Assert.Equal(12, await store.AddDetailedBatchAsync(entries));
        Assert.Equal(12, (await store.QueryDetailedAsync(group: "batch")).Count);
    }

    [Fact]
    public async Task OneCorruptProfileColumnKeepsEveryOtherSetting()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-profilecol-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new ProfileStore(path))
            {
                await store.SaveCharacterAsync(new CharacterProfile
                {
                    Name = "Alice", Premium = true, WalletSilver = 777, City = "Martlock"
                });
            }
            using (var raw = new SqliteConnection(
                       new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                raw.Open();
                using var update = raw.CreateCommand();
                update.CommandText = "UPDATE characters SET doability = '{not json' WHERE name = 'Alice'";
                update.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();

            await using var reopened = new ProfileStore(path);
            var state = await reopened.LoadStateAsync();
            var alice = Assert.Single(state.Characters);
            Assert.Equal("Alice", alice.Name);
            Assert.True(alice.Premium);
            Assert.Equal(777, alice.WalletSilver);
            Assert.Equal("Martlock", alice.City);
            Assert.NotNull(alice.Filters); // only the corrupt column fell back
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(path + suffix); } catch (IOException) { }
        }
    }
}
