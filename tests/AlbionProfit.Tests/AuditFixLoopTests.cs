using AlbionProfit.App.Calc;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Capture.Protocol18;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>End-to-end coverage for the service/VM seams the audit findings lived in.</summary>
public sealed class AuditFixLoopTests
{
    private static Opportunity Flip(string item, double profit) => new(
        "Flipper", "flip", item, "Black Market", profit, 10, 100, 1, 2,
        DateTimeOffset.UtcNow, 1);

    [Fact]
    public void DismissedAlertStaysDismissedUntilTheDealChangesMaterially()
    {
        var alerts = new AlertCenter();
        var original = Flip("T4_CLOTH", 1000);
        var raised = alerts.Raise(original, DateTimeOffset.UtcNow);
        alerts.Dismiss(raised.Id);
        Assert.Empty(alerts.Visible(DateTimeOffset.UtcNow));

        alerts.Raise(original, DateTimeOffset.UtcNow);
        Assert.Empty(alerts.Visible(DateTimeOffset.UtcNow));

        alerts.Raise(Flip("T4_CLOTH", 1500), DateTimeOffset.UtcNow);
        Assert.Single(alerts.Visible(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void EnchantingAndLaborersAlertTogglesAreHonoured()
    {
        var settings = new AlertSettings { Enchanting = true, Laborers = true };
        Assert.True(settings.IsEnabled("Enchanting"));
        Assert.True(settings.IsEnabled("Laborers"));
        Assert.False(new AlertSettings().IsEnabled("Enchanting"));
    }

    [Fact]
    public async Task JournalPeriodFiltersUseTheirKeyAndRejectInvalidKeys()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-period-{Guid.NewGuid():N}.db");
        try
        {
            await using var store = new JournalStore(path);
            var service = new JournalService(store);
            var december = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
            var january = new DateTimeOffset(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);
            await service.AddAsync(new JournalEntryInput("trade", december, "Alice", "s1", "T4_CLOTH", 1, 100, 0, ""));
            await service.AddAsync(new JournalEntryInput("trade", january, "Alice", "s1", "T4_CLOTH", 1, 200, 0, ""));

            var dec = new JournalFilter(JournalPeriod.Month, JournalPeriods.KeyFor(JournalPeriod.Month, december, ""));
            var jan = new JournalFilter(JournalPeriod.Month, JournalPeriods.KeyFor(JournalPeriod.Month, january, ""));
            Assert.Equal(100, Assert.Single(await service.QueryAsync(dec)).RealizedSilver);
            Assert.Equal(200, Assert.Single(await service.QueryAsync(jan)).RealizedSilver);

            Assert.Empty(await service.QueryAsync(new JournalFilter(JournalPeriod.Month, "not-a-month")));
            Assert.Empty(await service.QueryAsync(new JournalFilter(JournalPeriod.Year, "not-a-year")));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MaterialsVsMoneyChecksQuantitiesEvenWithoutAnIdList()
    {
        var service = new DoabilityService();
        var opportunity = new Opportunity("Crafting", "craft", "T4_BOW", "Black Market",
            1000, 10, 100, 1, 2, DateTimeOffset.UtcNow, 1,
            RequiredSilver: 1000,
            RequiredMaterialQuantities: new Dictionary<string, long> { ["T4_WOOD"] = 2 });
        var profile = new CharacterProfile { WalletSilver = 0 };

        var filters = new DoabilityFilters { Master = true, MaterialsVsMoney = true };
        var verdict = service.Evaluate(opportunity, profile, filters);
        Assert.Contains("No materials or money", verdict.Reasons);

        profile.MaterialsOnHand["T4_WOOD"] = 5;
        verdict = service.Evaluate(opportunity, profile, new DoabilityFilters { MaterialsVsMoney = true });
        Assert.DoesNotContain("No materials or money", verdict.Reasons);
    }

    [Fact]
    public void CompressedIntegersRejectOverflowInTheFinalByte()
    {
        byte[] overflow32 = [9, 0xFF, 0xFF, 0xFF, 0xFF, 0x1F];
        byte[] valid32 = [9, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F];
        byte[] overflow64 = [10, .. Enumerable.Repeat((byte) 0xFF, 9), 0x03];
        Assert.Throws<InvalidDataException>(() => Protocol18Deserializer.Deserialize(overflow32));
        Assert.Throws<InvalidDataException>(() => Protocol18Deserializer.Deserialize(overflow64));
        Assert.NotNull(Protocol18Deserializer.Deserialize(valid32));
    }

    [Fact]
    public async Task ManualSwitchWorksAgainAfterCaptureStops()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-capture-stop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });

            await tracker.StartWithCharacterAsync("Alice");
            await tracker.DetectedChangeAsync("Bob");
            await tracker.ManualSwitchAsync("Alice"); // blocked while capture drives identity
            Assert.Equal("Bob", tracker.CurrentCharacter);

            tracker.StopCapture();
            await tracker.ManualSwitchAsync("Alice");
            Assert.Equal("Alice", tracker.CurrentCharacter);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task NewCharacterAppearsInTheSharedHeaderCollection()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-characters-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);

            viewModel.NewCharacterName = "Bob";
            viewModel.AddCharacterCommand.Execute(null);
            for (var i = 0; i < 50 && !state.Characters.Any(character => character.Name == "Bob"); i++)
                await Task.Delay(5);

            Assert.Contains(state.Characters, character => character.Name == "Bob");
            Assert.Same(state.Characters, viewModel.Characters);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void LootFingerprintTracksValueChanges()
    {
        var source = new Dictionary<byte, object> { [1] = "Rat", [2] = "Alice", [4] = "T4_CLOTH", [5] = 2 };
        var at = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var cheap = LootEventParser.Parse(source, "Alice", "s1", at, _ => 100)!;
        var expensive = LootEventParser.Parse(source, "Alice", "s1", at, _ => 200)!;
        Assert.NotEqual(LootEventParser.Fingerprint(cheap), LootEventParser.Fingerprint(expensive));
    }

    [Fact]
    public async Task SnapshotLoopSurvivesAThrowingHotSetProvider()
    {
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:");
        await store.SetLastRefreshAsync("europe", "baseline", time.UtcNow);
        var handler = new StubHttpHandler("[]");
        var service = new SnapshotService(
            new AodpClient(new HttpClient(handler), store, new AodpRateLimiter(time), time),
            store, time, new SnapshotOptions { Locations = ["Bridgewatch"], Qualities = [1] });
        var repository = new DatasetRepository(new HttpClient(new StubHttpHandler("[]")),
            new DatasetOptions { DataDirectory = new DatasetOptions().DataDirectory });
        var catalog = await ItemCatalog.LoadAsync(repository);

        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var run = service.RunAsync(catalog, _ =>
        {
            calls++;
            if (calls == 1) throw new InvalidOperationException("transient hot-set failure");
            cancellation.Cancel();
            return Task.FromResult<IReadOnlyList<string>>([]);
        }, cancellation.Token);

        await FakeTimePump.AwaitAsync(run, time, TimeSpan.FromSeconds(30));
        Assert.Equal(2, calls);
    }
}
