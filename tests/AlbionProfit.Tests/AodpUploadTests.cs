using System.Net;
using System.Net.Http;
using System.Text.Json;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Data;
using AlbionProfit.App.Services;
using AlbionProfit.App.Services.AodpUpload;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class AodpUploadTests
{
    [Fact]
    public void UploadToAodpDefaultsOn() => Assert.True(new CaptureSettings().UploadToAodp);

    [Fact]
    public async Task ToggleOffQueuesAndSendsNothing()
    {
        var ingest = new FakeIngest();
        var uploader = new AodpMarketUploader(ingest, () => false,
            batchInterval: TimeSpan.FromMilliseconds(20), maxBatch: 100);
        try
        {
            uploader.Observe(Order("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0));
            uploader.Observe(Order("T4_SWORD", "Martlock", 2, 0, 0, 99, 7));
            await Task.Delay(150);

            Assert.Equal(0, ingest.Calls);
            Assert.Equal(0L, uploader.DroppedCount);
            Assert.Empty(ingest.Published);
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    [Fact]
    public async Task ToggleOnSendsOnlyExpectedMarketMessages()
    {
        var ingest = new FakeIngest();
        var uploader = new AodpMarketUploader(ingest, () => true,
            batchInterval: TimeSpan.FromMilliseconds(100), maxBatch: 100);
        try
        {
            uploader.Observe(Order("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0));
            uploader.Observe(Order("T4_SWORD", "Martlock", 2, 0, 0, 99, 7));
            await WaitFor(() => ingest.Published.Count >= 1);

            var published = Assert.Single(ingest.Published);
            Assert.Equal(AodpIngestTopics.MarketOrders, published.Topic);
            using var document = JsonDocument.Parse(published.Json);
            var orders = document.RootElement.GetProperty("Orders");
            Assert.Equal(2, orders.GetArrayLength());

            var offer = orders[0];
            Assert.Equal("T4_BOW", offer.GetProperty("ItemTypeId").GetString());
            Assert.Equal("T4_BOW", offer.GetProperty("ItemGroupTypeId").GetString());
            Assert.Equal("2004", offer.GetProperty("LocationId").GetString());
            Assert.Equal(1, offer.GetProperty("QualityLevel").GetInt32());
            Assert.Equal(123, offer.GetProperty("UnitPriceSilver").GetInt64());
            Assert.Equal(5, offer.GetProperty("Amount").GetInt64());
            Assert.Equal("offer", offer.GetProperty("AuctionType").GetString());

            var request = orders[1];
            Assert.Equal("T4_SWORD", request.GetProperty("ItemTypeId").GetString());
            Assert.Equal("3008", request.GetProperty("LocationId").GetString());
            Assert.Equal(2, request.GetProperty("QualityLevel").GetInt32());
            Assert.Equal(99, request.GetProperty("UnitPriceSilver").GetInt64());
            Assert.Equal(7, request.GetProperty("Amount").GetInt64());
            Assert.Equal("request", request.GetProperty("AuctionType").GetString());

            // Strict data minimisation: no identity or unrelated captured data.
            Assert.DoesNotContain("Alice", published.Json, StringComparison.Ordinal);
            Assert.DoesNotContain("Character", published.Json, StringComparison.Ordinal);
            Assert.DoesNotContain("wallet", published.Json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("session", published.Json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("loot", published.Json, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    [Fact]
    public async Task UnreachableIngesterIsNonFatalAndPumpKeepsRunning()
    {
        var ingest = new FakeIngest(failFirst: true);
        var uploader = new AodpMarketUploader(ingest, () => true,
            batchInterval: TimeSpan.FromMilliseconds(20), maxBatch: 100);
        try
        {
            uploader.Observe(Order("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0));
            await WaitFor(() => ingest.Calls >= 1);
            Assert.Empty(ingest.Published); // failed batch was dropped
            Assert.Equal(0, uploader.PublishedCount);
            Assert.Equal(1, uploader.FailedCount);

            uploader.Observe(Order("T4_SWORD", "Martlock", 2, 0, 0, 99, 7));
            await WaitFor(() => ingest.Published.Count >= 1);
            Assert.Single(ingest.Published);

            uploader.Observe(Order("T4_CLOTH", "Lymhurst", 1, 50, 2, 0, 0));
            await WaitFor(() => ingest.Published.Count >= 2);
            Assert.Equal(2, ingest.Published.Count);
            Assert.Equal(2, uploader.PublishedCount);
            Assert.Equal(1, uploader.FailedCount);
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    [Fact]
    public async Task BoundedQueueDropsWhenFull()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ingest = new FakeIngest(gate);
        var uploader = new AodpMarketUploader(ingest, () => true,
            capacity: 1, batchInterval: TimeSpan.FromMilliseconds(10), maxBatch: 100);
        try
        {
            uploader.Observe(Order("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0));
            await WaitFor(() => ingest.Calls >= 1); // pump is blocked in PublishAsync, queue empty

            uploader.Observe(Order("T4_SWORD", "Martlock", 2, 0, 0, 99, 7)); // fills the single slot
            uploader.Observe(Order("T4_CLOTH", "Lymhurst", 1, 50, 2, 0, 0)); // refused
            Assert.Equal(1L, uploader.DroppedCount);
        }
        finally
        {
            gate.TrySetResult();
            await uploader.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadToAodpPersistsAcrossReopen()
    {
        var path = Path.Combine(Path.GetTempPath(), $"aodp-setting-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new CaptureSettingsStore(path))
                await store.SaveAsync(new CaptureSettings { UploadToAodp = false });
            await using (var store = new CaptureSettingsStore(path))
                Assert.False((await store.LoadAsync()).UploadToAodp);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task MissingUploadColumnMigratesWithOnDefault()
    {
        var path = Path.Combine(Path.GetTempPath(), $"aodp-migration-{Guid.NewGuid():N}.db");
        try
        {
            // Simulate an existing install whose capture_settings predates the column.
            using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE capture_settings (
                        id INTEGER PRIMARY KEY CHECK (id = 1),
                        start_capture INTEGER NOT NULL DEFAULT 1
                    );
                    INSERT INTO capture_settings(id, start_capture) VALUES (1, 0);
                    """;
                command.ExecuteNonQuery();
            }

            await using (var store = new CaptureSettingsStore(path))
            {
                var settings = await store.LoadAsync();
                Assert.True(settings.UploadToAodp);
                Assert.False(settings.StartCapture);
                await store.SaveAsync(new CaptureSettings { StartCapture = false, UploadToAodp = false });
            }

            await using (var store = new CaptureSettingsStore(path))
                Assert.False((await store.LoadAsync()).UploadToAodp);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // 1. LocationId must be the numeric AODP id; unknown cities must be skipped.
    [Fact]
    public async Task NumericLocationIdsAreSentAndUnknownCitiesAreSkipped()
    {
        var ingest = new FakeIngest();
        var uploader = new AodpMarketUploader(ingest, () => true,
            batchInterval: TimeSpan.FromMilliseconds(20), maxBatch: 100);
        try
        {
            uploader.Observe(Order("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0));
            uploader.Observe(Order("T4_SWORD", "Atlantis", 1, 99, 7, 0, 0));
            var orders = await PublishedOrders(ingest);

            var order = Assert.Single(orders);
            Assert.Equal("2004", order.GetProperty("LocationId").GetString());
            Assert.Equal("T4_BOW", order.GetProperty("ItemTypeId").GetString());

            Assert.True(AodpLocations.TryGetLocationId("thetford", out var thetford));
            Assert.Equal(7, thetford);
            Assert.False(AodpLocations.TryGetLocationId("Atlantis", out _));
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    // 2. The real auction id from the packet reaches the message; no Id=0.
    [Fact]
    public void DecoderReadsRealIdAndDerivesStableIdWhenAbsent()
    {
        var decoder = new MarketOrderEventDecoder { OperationCode = 66 };
        var expires = new DateTimeOffset(2026, 12, 21, 15, 30, 0, TimeSpan.Zero);
        var parameters = new Dictionary<byte, object>
        {
            [0] = "T4_BOW", [1] = "Bridgewatch", [2] = 1,
            [3] = 500L, [4] = 3L, [5] = 700L, [6] = 4L,
            [7] = 987654321L, [8] = expires.ToString("O")
        };
        var at = new DateTimeOffset(2026, 12, 21, 11, 0, 0, TimeSpan.Zero);

        Assert.True(decoder.TryDecode(66, parameters, at, "Alice", out var order));
        Assert.Equal(987654321L, order.Id);
        Assert.Equal(987654321L, order.EffectiveId);
        Assert.Equal(expires, order.Expires);

        parameters.Remove(7);
        Assert.True(decoder.TryDecode(66, parameters, at, "Alice", out var derived));
        Assert.Equal(0L, derived.Id);
        Assert.True(derived.EffectiveId > 0);
        Assert.Equal(
            MarketOrderEvent.DeriveId(derived.ItemId, derived.City,
                Math.Max(derived.SellPrice, derived.BuyPrice)),
            derived.EffectiveId);
        var seenAgain = derived with { Character = "Bob" };
        Assert.Equal(derived.EffectiveId, seenAgain.EffectiveId); // stable across observations
    }

    [Fact]
    public async Task RealIdIsSerializedInsteadOfZero()
    {
        var ingest = new FakeIngest();
        var uploader = new AodpMarketUploader(ingest, () => true,
            batchInterval: TimeSpan.FromMilliseconds(20), maxBatch: 100);
        try
        {
            var expires = DateTimeOffset.UtcNow.AddHours(1);
            uploader.Observe(new MarketOrderEvent("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0,
                DateTimeOffset.UtcNow, "Alice", 4242L, expires));
            var orders = await PublishedOrders(ingest);

            var order = Assert.Single(orders);
            Assert.Equal(4242L, order.GetProperty("Id").GetInt64());
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    // 3. The real auction expiry is sent; a packet without one is skipped.
    [Fact]
    public async Task RealExpiryIsSerializedNotTheCaptureTime()
    {
        var ingest = new FakeIngest();
        var uploader = new AodpMarketUploader(ingest, () => true,
            batchInterval: TimeSpan.FromMilliseconds(20), maxBatch: 100);
        try
        {
            var captureTime = new DateTimeOffset(2026, 12, 21, 11, 0, 0, TimeSpan.Zero);
            var expiry = new DateTimeOffset(2026, 12, 21, 15, 30, 0, TimeSpan.Zero);
            uploader.Observe(new MarketOrderEvent("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0,
                captureTime, "Alice", 1L, expiry));
            var orders = await PublishedOrders(ingest);

            var order = Assert.Single(orders);
            Assert.Equal(expiry.ToString("O"), order.GetProperty("Expires").GetString());
            Assert.NotEqual(captureTime.ToString("O"), order.GetProperty("Expires").GetString());
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    [Fact]
    public async Task OrderWithoutRealExpiryIsSkipped()
    {
        var ingest = new FakeIngest();
        var uploader = new AodpMarketUploader(ingest, () => true,
            batchInterval: TimeSpan.FromMilliseconds(20), maxBatch: 100);
        try
        {
            uploader.Observe(new MarketOrderEvent("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0,
                DateTimeOffset.UtcNow, "Alice", 1L, null)); // no expiry in the packet
            uploader.Observe(Order("T4_SWORD", "Lymhurst", 1, 99, 2, 0, 0));
            var orders = await PublishedOrders(ingest);

            var order = Assert.Single(orders);
            Assert.Equal("T4_SWORD", order.GetProperty("ItemTypeId").GetString());
            Assert.DoesNotContain("T4_BOW", string.Join(",", orders.Select(o => o.GetRawText())));
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    // 4. A non-2xx POST is a failed batch, not a published one.
    [Fact]
    public async Task Non2xxPostIsCountedAsFailedNotPublished()
    {
        var handler = new StubHttpHandler(request =>
            request.RequestUri!.AbsolutePath == "/pow"
                ? StubHttpHandler.Json("""{"key":"k","wanted":"0"}""")
                : StubHttpHandler.Error(HttpStatusCode.InternalServerError));
        var ingest = new AodpIngest(new HttpClient(handler));
        var uploader = new AodpMarketUploader(ingest, () => true,
            batchInterval: TimeSpan.FromMilliseconds(20), maxBatch: 100);
        try
        {
            uploader.Observe(Order("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0));
            await WaitFor(() => uploader.FailedCount >= 1);

            Assert.Equal(0, uploader.PublishedCount);
            Assert.Equal(1, uploader.FailedCount);
            Assert.Contains(handler.Requests,
                request => request.Url.Contains("/pow/marketorders.ingest", StringComparison.Ordinal));
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    // 5. @N suffix becomes EnchantmentLevel; ItemGroupTypeId is the base id.
    [Fact]
    public async Task EnchantmentSuffixIsSplitIntoLevelAndBaseId()
    {
        var ingest = new FakeIngest();
        var uploader = new AodpMarketUploader(ingest, () => true,
            batchInterval: TimeSpan.FromMilliseconds(20), maxBatch: 100);
        try
        {
            uploader.Observe(Order("T4_BOW@2", "Bridgewatch", 2, 123, 5, 0, 0));
            uploader.Observe(Order("T4_BOW@0", "Lymhurst", 1, 50, 2, 0, 0));
            var orders = await PublishedOrders(ingest);

            var enchanted = Assert.Single(orders,
                o => o.GetProperty("ItemTypeId").GetString() == "T4_BOW@2");
            Assert.Equal("T4_BOW", enchanted.GetProperty("ItemGroupTypeId").GetString());
            Assert.Equal(2, enchanted.GetProperty("EnchantmentLevel").GetInt32());

            var plain = Assert.Single(orders,
                o => o.GetProperty("ItemTypeId").GetString() == "T4_BOW@0");
            Assert.Equal("T4_BOW", plain.GetProperty("ItemGroupTypeId").GetString());
            Assert.Equal(0, plain.GetProperty("EnchantmentLevel").GetInt32());
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    // 6. Gold is fetched from the documented endpoint through a fake handler.
    [Fact]
    public async Task GoldEndpointIsParsedThroughFakeHandler()
    {
        const string body = """
            [{"price":9937,"timestamp":"2026-11-21T04:00:00"},
             {"price":9940,"timestamp":"2026-11-21T06:00:00"},
             {"price":0,"timestamp":"not-a-date"}]
            """;
        var handler = new StubHttpHandler(body);
        var clock = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = new AodpClient(new HttpClient(handler), cache,
            new AodpRateLimiter(clock), clock);

        var gold = await client.GetGoldAsync();

        Assert.Equal(2, gold.Prices.Count);
        Assert.Equal(9937, gold.Prices[0]);
        Assert.Equal(9940, gold.Prices[1]);
        Assert.Equal(2, gold.Timestamps.Count);
        Assert.Equal(new DateTimeOffset(2026, 11, 21, 4, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(),
            gold.Timestamps[0]);
        Assert.Equal(new DateTimeOffset(2026, 11, 21, 6, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(),
            gold.Timestamps[1]);
        Assert.Contains("/api/v2/stats/gold", Assert.Single(handler.Requests).Url,
            StringComparison.Ordinal);
    }

    // Finding 1: the PoW endpoints live on the regional PoW host, not the website host.
    [Fact]
    public async Task BaseUrlIsOfficialPowHostAndFullFlowUsesIt()
    {
        Assert.Equal("https://pow.europe.albion-online-data.com", AodpIngest.BaseUrl);

        var handler = new CapturingPowHandler(request =>
            request.Method == HttpMethod.Get
                ? StubHttpHandler.Json("""{"key":"k","wanted":"0"}""")
                : StubHttpHandler.Json("")); // POST accepted
        var ingest = new AodpIngest(new HttpClient(handler));
        const string body = """{"Orders":[]}""";

        await ingest.PublishAsync(AodpIngestTopics.MarketOrders, body);

        var get = Assert.Single(handler.Requests, request => request.Method == HttpMethod.Get);
        var post = Assert.Single(handler.Requests, request => request.Method == HttpMethod.Post);
        Assert.Equal($"{AodpIngest.BaseUrl}/pow", get.Url);
        Assert.Equal($"{AodpIngest.BaseUrl}/pow/{AodpIngestTopics.MarketOrders}", post.Url);
        Assert.Equal("k", FormValue(post.Body!, "key"));
        Assert.False(string.IsNullOrEmpty(FormValue(post.Body!, "solution")));
        Assert.Equal(AodpIngest.EuropeServerId, FormValue(post.Body!, "serverid"));
        Assert.Equal(body, FormValue(post.Body!, "natsmsg"));
        Assert.False(string.IsNullOrEmpty(FormValue(post.Body!, "identifier")));
    }

    // Finding 2: one auction id must never produce two rows, and re-observations
    // of the same id in a batch must be deduped before JSON is built.
    [Fact]
    public async Task BothSidesUseDistinctIdsAndReobservationsAreDeduped()
    {
        var ingest = new FakeIngest();
        var uploader = new AodpMarketUploader(ingest, () => true,
            batchInterval: TimeSpan.FromMilliseconds(150), maxBatch: 100);
        try
        {
            var expires = DateTimeOffset.UtcNow.AddHours(1);
            var order = new MarketOrderEvent("T4_BOW", "Bridgewatch", 1, 123, 5, 99, 7,
                DateTimeOffset.UtcNow, "Alice", 777L, expires);
            uploader.Observe(order);
            // Same auction id seen again with a slightly changed price: must not add rows.
            uploader.Observe(order with
            {
                SellPrice = 124, Timestamp = DateTimeOffset.UtcNow.AddSeconds(30)
            });
            var orders = await PublishedOrders(ingest);

            Assert.Equal(2, orders.Count);
            var ids = orders.Select(o => o.GetProperty("Id").GetInt64()).ToArray();
            Assert.Equal(2, ids.Distinct().Count());
            Assert.Contains(777L, ids);
            var request = Assert.Single(orders,
                o => o.GetProperty("AuctionType").GetString() == "request");
            Assert.Equal(AodpMarketUploader.SecondarySideId(777L),
                request.GetProperty("Id").GetInt64());
            Assert.NotEqual(777L, request.GetProperty("Id").GetInt64());

            // The derived side id is stable and id-unique across re-observations.
            Assert.Equal(AodpMarketUploader.SecondarySideId(777L),
                AodpMarketUploader.SecondarySideId(777L));
            Assert.NotEqual(AodpMarketUploader.SecondarySideId(777L),
                AodpMarketUploader.SecondarySideId(778L));
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    // Finding 3: PoW is bounded by cancellation, not a near-difficulty attempt cap.
    [Fact]
    public async Task ImpossiblePowChallengeStopsOnCancellation()
    {
        var wanted = new string('0', 600); // longer than the 512 digest bits: never solvable
        var handler = new StubHttpHandler(request =>
            request.RequestUri!.AbsolutePath == "/pow"
                ? StubHttpHandler.Json($$"""{"key":"k","wanted":"{{wanted}}"}""")
                : StubHttpHandler.Error(HttpStatusCode.InternalServerError));
        var ingest = new AodpIngest(new HttpClient(handler));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ingest.PublishAsync(AodpIngestTopics.MarketOrders, """{"Orders":[]}""", cancellation.Token));

        Assert.Single(handler.Requests); // no POST: the challenge was never solved
    }

    // Finding 4: serverid follows AodpOptions.Server (west/Americas 1, east/Asia 2, Europe 3).
    [Fact]
    public async Task ServerIdIsDerivedFromAodpOptionsServer()
    {
        var cases = new (string Server, string ServerId)[]
        {
            ("europe", AodpIngest.EuropeServerId),
            ("americas", AodpIngest.AmericasServerId),
            ("west", AodpIngest.AmericasServerId),
            ("asia", AodpIngest.AsiaServerId),
            ("east", AodpIngest.AsiaServerId)
        };

        foreach (var (server, expected) in cases)
        {
            Assert.Equal(expected, AodpIngest.ServerIdFor(server));
            var handler = new CapturingPowHandler(request =>
                request.Method == HttpMethod.Get
                    ? StubHttpHandler.Json("""{"key":"k","wanted":"0"}""")
                    : StubHttpHandler.Json(""));
            var ingest = new AodpIngest(new HttpClient(handler), new AodpOptions { Server = server });

            await ingest.PublishAsync(AodpIngestTopics.MarketOrders, """{"Orders":[]}""");

            var post = Assert.Single(handler.Requests, request => request.Method == HttpMethod.Post);
            Assert.Equal(expected, FormValue(post.Body!, "serverid"));
        }
    }

    // Finding 5: an @N level above the official byte field is malformed and skipped.
    [Fact]
    public async Task OverlongEnchantmentIsSkipped()
    {
        var ingest = new FakeIngest();
        var uploader = new AodpMarketUploader(ingest, () => true,
            batchInterval: TimeSpan.FromMilliseconds(50), maxBatch: 100);
        try
        {
            uploader.Observe(Order("T4_BOW@300", "Bridgewatch", 1, 123, 5, 0, 0));
            uploader.Observe(Order("T4_SWORD@2", "Lymhurst", 1, 99, 2, 0, 0));
            var orders = await PublishedOrders(ingest);

            var order = Assert.Single(orders);
            Assert.Equal("T4_SWORD@2", order.GetProperty("ItemTypeId").GetString());
            Assert.Equal(2, order.GetProperty("EnchantmentLevel").GetInt32());
            Assert.DoesNotContain("T4_BOW@300", string.Join(",", orders.Select(o => o.GetRawText())));

            Assert.False(AodpItemId.IsValidLevel(AodpItemId.Split("T4_BOW@300").EnchantmentLevel));
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    // Finding 6: a batch whose orders were all skipped is not POSTed at all.
    [Fact]
    public async Task AllSkippedBatchIsNotPublished()
    {
        var ingest = new FakeIngest();
        var uploader = new AodpMarketUploader(ingest, () => true,
            batchInterval: TimeSpan.FromMilliseconds(20), maxBatch: 100);
        try
        {
            uploader.Observe(Order("T4_BOW", "Atlantis", 1, 123, 5, 0, 0)); // unknown city
            uploader.Observe(new MarketOrderEvent("T4_SWORD", "Lymhurst", 1, 99, 2, 0, 0,
                DateTimeOffset.UtcNow, "Alice", 1L, null)); // no real expiry
            uploader.Observe(Order("T4_CLOTH@300", "Martlock", 1, 50, 2, 0, 0)); // bad enchantment
            await Task.Delay(200);

            Assert.Equal(0, ingest.Calls);
            Assert.Empty(ingest.Published);
            Assert.Equal(0, uploader.PublishedCount);
            Assert.Equal(0, uploader.FailedCount);
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    // Finding 14: re-observing an order must reuse its derived id.
    [Fact]
    public void DerivedIdIgnoresCaptureTimestamp()
    {
        var at = new DateTimeOffset(2026, 12, 21, 11, 0, 0, TimeSpan.Zero);
        var first = new MarketOrderEvent("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0, at, "Alice");
        var seenAgain = first with
        {
            Timestamp = at.AddMinutes(45), Character = "Bob"
        };

        Assert.Equal(first.EffectiveId, seenAgain.EffectiveId);
        Assert.Equal(MarketOrderEvent.DeriveId(first.ItemId, first.City, 123), first.EffectiveId);
    }

    private static string? FormValue(string body, string key)
    {
        foreach (var pair in body.Split('&'))
        {
            var parts = pair.Split('=', 2);
            if (parts[0] == key) return Uri.UnescapeDataString(parts[1]);
        }
        return null;
    }

    private static MarketOrderEvent Order(string item, string city, int quality,
        long sellPrice, long sellAmount, long buyPrice, long buyAmount,
        long id = 0, DateTimeOffset? expires = null) =>
        new(item, city, quality, sellPrice, sellAmount, buyPrice, buyAmount,
            DateTimeOffset.UtcNow, "Alice", id,
            expires ?? DateTimeOffset.UtcNow.AddHours(1));

    private static async Task<List<JsonElement>> PublishedOrders(FakeIngest ingest, int minimum = 1)
    {
        await WaitFor(() => ingest.Published.Count >= minimum);
        // Let any remaining batch land before collecting the orders.
        await Task.Delay(80);
        var orders = new List<JsonElement>();
        foreach (var published in ingest.Published)
        {
            using var document = JsonDocument.Parse(published.Json);
            foreach (var order in document.RootElement.GetProperty("Orders").EnumerateArray())
                orders.Add(order.Clone());
        }
        return orders;
    }

    private static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        // A short real delay lets the background pump advance (Task.Yield can outrun it).
        using var timeout = new CancellationTokenSource(timeoutMs);
        while (!condition())
            await Task.Delay(10, timeout.Token).ConfigureAwait(false);
    }

    private sealed class CapturingPowHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        private readonly object _sync = new();

        public CapturingPowHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
            _responder = responder;

        public List<(HttpMethod Method, string Url, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            lock (_sync)
                Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, body));
            return _responder(request);
        }
    }

    private sealed class FakeIngest : IAodpIngest
    {
        private readonly TaskCompletionSource? _gate;
        private readonly object _sync = new();
        private int _failFirst;
        private int _calls;

        public FakeIngest(TaskCompletionSource? gate = null, bool failFirst = false)
        {
            _gate = gate;
            _failFirst = failFirst ? 1 : 0;
        }

        public List<(string Topic, string Json)> Published { get; } = [];

        public int Calls => Volatile.Read(ref _calls);

        public async Task PublishAsync(string topic, string json, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            if (Interlocked.Exchange(ref _failFirst, 0) == 1)
                throw new InvalidOperationException("simulated unreachable ingester");
            if (_gate is not null)
                await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_sync)
                Published.Add((topic, json));
        }
    }
}
