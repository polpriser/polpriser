using System.Data.SQLite;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Newtonsoft.Json.Linq;
using Xunit;

public class ImporterTests
{
    [Fact]
    public void DownloadUrlRequestsAscendingPriceOrder()
    {
        var url = string.Format(Config.baseUrl, 0, "%C3%B8l");
        Assert.Equal("/vmpws/v2/vmp/search", new Uri(url).AbsolutePath);
        Assert.Contains("currentPage=0", url);
        Assert.Contains("query=%3Aprice-asc%3AmainCategory%3A%C3%B8l", url);
        Assert.Contains("searchTypes=product", url);
    }

    [Theory]
    [InlineData(0, 565, 24, "page 1 of 565")]
    [InlineData(564, 565, 15, "page 565 of 565")]
    [InlineData(565, 565, 0, "complete (565 pages)")]
    [InlineData(0, null, 24, "page 1 of unknown")]
    [InlineData(0, 0, 0, "complete (0 pages)")]
    public void PageProgressUsesOneBasedNumbers(int page, int? totalPages, int count, string expected)
    {
        Assert.Equal(expected, GetVinmonopoletProductsCommand.FormatPageProgress(page, totalPages, count));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumeFetchesFromFirstMissingOrInvalidPage(bool corruptPage)
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var oldDirectory = Config.jsonProductsDirectory;
        try
        {
            Config.jsonProductsDirectory = directory;
            string Page(int page, string products) => "{\"pagination\":{\"currentPage\":" + page + "},\"products\":" + products + "}";
            var firstPage = Page(0, "[{\"code\":\"123\"}]");
            File.WriteAllText(Path.Combine(directory, "wine_0.json"), firstPage);
            if (corruptPage)
                File.WriteAllText(Path.Combine(directory, "wine_1.json"), "{broken");
            File.WriteAllText(Path.Combine(directory, "wine_2.json"), Page(2, "[]"));
            var requests = new List<string>();
            string WrappedPage(int page, string products) =>
                "{\"contentSearchResult\":{\"products\":[{\"code\":\"ignored\"}]},\"productSearchResult\":" + Page(page, products) + "}";
            var responses = new Queue<string>(new[] { WrappedPage(1, "[{\"code\":\"456\"}]"), WrappedPage(2, "[]") });
            await GetVinmonopoletProductsCommand.GetProducts("wine", 0, resume: true, fetchAsync: url =>
            {
                requests.Add(url);
                return Task.FromResult(responses.Dequeue());
            });
            Assert.Equal(new[] { string.Format(Config.baseUrl, 1, "wine"), string.Format(Config.baseUrl, 2, "wine") }, requests);
            Assert.Equal(firstPage, File.ReadAllText(Path.Combine(directory, "wine_0.json")));
            Assert.Equal(JObject.Parse(Page(1, "[{\"code\":\"456\"}]")).ToString(Newtonsoft.Json.Formatting.Indented),
                File.ReadAllText(Path.Combine(directory, "wine_1.json")));
            Assert.Equal(JObject.Parse(Page(2, "[]")).ToString(Newtonsoft.Json.Formatting.Indented),
                File.ReadAllText(Path.Combine(directory, "wine_2.json")));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
            await GetVinmonopoletProductsCommand.GetProducts("wine", 0, resume: true,
                fetchAsync: _ => throw new Exception("Completed category must not make requests."));
        }
        finally
        {
            Config.jsonProductsDirectory = oldDirectory;
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ResumeRejectsOverlapWithCachedProducts()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var oldDirectory = Config.jsonProductsDirectory;
        try
        {
            Config.jsonProductsDirectory = directory;
            File.WriteAllText(Path.Combine(directory, "wine_0.json"),
                "{\"pagination\":{\"currentPage\":0},\"products\":[{\"code\":\"123\"}]}");
            await Assert.ThrowsAsync<InvalidDataException>(() => GetVinmonopoletProductsCommand.GetProducts(
                "wine", 0, resume: true, fetchAsync: _ => Task.FromResult(
                    "{\"pagination\":{\"currentPage\":1},\"products\":[{\"code\":\"123\"}]}")));
            Assert.False(File.Exists(Path.Combine(directory, "wine_1.json")));
        }
        finally
        {
            Config.jsonProductsDirectory = oldDirectory;
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task InvalidProductSearchWrapperIsNotCached(string wrapper)
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var oldDirectory = Config.jsonProductsDirectory;
        try
        {
            Config.jsonProductsDirectory = directory;
            await Assert.ThrowsAsync<InvalidDataException>(() => GetVinmonopoletProductsCommand.GetProducts(
                "wine", 0, fetchAsync: _ => Task.FromResult(
                    "{\"pagination\":{\"currentPage\":0},\"products\":[],\"productSearchResult\":" + wrapper + "}")));
            Assert.Empty(Directory.GetFiles(directory));
        }
        finally
        {
            Config.jsonProductsDirectory = oldDirectory;
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void PaginationRejectsRepeatedProductsAndMissingIds()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        GetVinmonopoletProductsCommand.ValidateProductProgress(JArray.Parse("[{\"code\":\"123\"}]"), seen);
        GetVinmonopoletProductsCommand.ValidateProductProgress(JArray.Parse("[{\"code\":\"456\"}]"), seen);
        GetVinmonopoletProductsCommand.ValidateProductProgress(new JArray(), seen);
        Assert.Throws<InvalidDataException>(() => GetVinmonopoletProductsCommand.ValidateProductProgress(
            JArray.Parse("[{\"code\":\"123\"}]"), seen));
        Assert.Throws<InvalidDataException>(() => GetVinmonopoletProductsCommand.ValidateProductProgress(
            JArray.Parse("[{}]"), seen));
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public Queue<HttpResponseMessage> Responses { get; } = new();
        public List<HttpRequestMessage> Requests { get; } = new();
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Requests.Add(request);
            return Task.FromResult(Responses.Dequeue());
        }
    }

    [Fact]
    public void BrowserHandlersShareCookies()
    {
        using var first = GetVinmonopoletProductsCommand.CreateClientHandler();
        using var second = GetVinmonopoletProductsCommand.CreateClientHandler();
        Assert.True(first.UseCookies);
        Assert.True(second.UseCookies);
        Assert.Same(first.CookieContainer, second.CookieContainer);
    }

    [Fact]
    public async Task BrowserSessionWarmsUpOnceAndSendsRequestedHeaders()
    {
        using var handler = new FakeHandler();
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("homepage") });
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("first") });
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("second") });
        using var client = GetVinmonopoletProductsCommand.CreateClient(handler);
        var session = new GetVinmonopoletProductsCommand.BrowserSession(client, _ => Task.CompletedTask);

        Assert.Equal("first", await session.FetchAsync("https://www.vinmonopolet.no/vmpws/first"));
        Assert.Equal("second", await session.FetchAsync("https://www.vinmonopolet.no/vmpws/second"));
        Assert.Equal(new[] { "/", "/vmpws/first", "/vmpws/second" },
            handler.Requests.Select(request => request.RequestUri!.AbsolutePath));
        foreach (var request in handler.Requests)
        {
            Assert.Contains("Chrome/128.0.0.0", request.Headers.UserAgent.ToString());
            var expectedAccept = request.RequestUri!.AbsolutePath.StartsWith("/vmpws/", StringComparison.Ordinal)
                ? new[] { "application/json" }
                : new[] { "text/html", "application/xhtml+xml", "application/xml", "image/avif", "image/webp", "*/*" };
            Assert.Equal(expectedAccept,
                request.Headers.Accept.Select(value => value.MediaType));
            Assert.Equal(new[] { "nb-NO", "nb", "no", "en-US", "en" },
                request.Headers.AcceptLanguage.Select(value => value.Value));
            Assert.Equal("\"Chromium\";v=\"128\", \"Not=A?Brand\";v=\"24\"", string.Join(", ", request.Headers.GetValues("Sec-Ch-Ua")));
            Assert.Equal("?0", Assert.Single(request.Headers.GetValues("Sec-Ch-Ua-Mobile")));
            Assert.Equal("\"macOS\"", Assert.Single(request.Headers.GetValues("Sec-Ch-Ua-Platform")));
            Assert.Equal("empty", Assert.Single(request.Headers.GetValues("Sec-Fetch-Dest")));
            Assert.Equal("cors", Assert.Single(request.Headers.GetValues("Sec-Fetch-Mode")));
            Assert.Equal("same-origin", Assert.Single(request.Headers.GetValues("Sec-Fetch-Site")));
        }
    }

    [Fact]
    public async Task FailedWarmupDoesNotQueryProductsAndCanBeRetried()
    {
        using var handler = new FakeHandler();
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.Forbidden));
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("homepage") });
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("products") });
        using var client = GetVinmonopoletProductsCommand.CreateClient(handler);
        var session = new GetVinmonopoletProductsCommand.BrowserSession(client, _ => Task.CompletedTask);
        await Assert.ThrowsAsync<HttpRequestException>(() => session.FetchAsync("https://www.vinmonopolet.no/vmpws/products"));
        Assert.Equal("/", Assert.Single(handler.Requests).RequestUri!.AbsolutePath);
        Assert.Equal("products", await session.FetchAsync("https://www.vinmonopolet.no/vmpws/products"));
        Assert.Equal(new[] { "/", "/", "/vmpws/products" },
            handler.Requests.Select(request => request.RequestUri!.AbsolutePath));
    }

    [Fact]
    public void RequestIntervalsStayWithinThreeToFifteenSeconds()
    {
        for (var sample = 0; sample < 100; sample++)
            Assert.InRange(GetVinmonopoletProductsCommand.GetRequestInterval(),
                TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task RequestsArePacedAndRespectRetryAfter()
    {
        using var handler = new FakeHandler();
        var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
        handler.Responses.Enqueue(limited);
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("first") });
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("second") });
        using var client = new HttpClient(handler);
        var waits = new List<TimeSpan>();
        Task Delay(TimeSpan wait) { waits.Add(wait); return Task.CompletedTask; }

        Assert.Equal("first", await GetVinmonopoletProductsCommand.FetchDataAsync("https://example.org/", client, Delay));
        Assert.Contains(waits, wait => wait > TimeSpan.FromSeconds(29));
        waits.Clear();
        Assert.Equal("second", await GetVinmonopoletProductsCommand.FetchDataAsync("https://example.org/", client, Delay));
        Assert.Contains(waits, wait => wait > TimeSpan.FromSeconds(2));
        Assert.Equal(3, handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 5)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 5)]
    [InlineData(HttpStatusCode.Forbidden, 1)]
    public async Task RetriesAreBoundedAndDoNotRetryForbidden(HttpStatusCode statusCode, int attempts)
    {
        using var handler = new FakeHandler();
        for (var attempt = 0; attempt < attempts; attempt++)
            handler.Responses.Enqueue(new HttpResponseMessage(statusCode));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => GetVinmonopoletProductsCommand.FetchDataAsync(
            "https://example.org/", client, _ => Task.CompletedTask));
        Assert.Equal(attempts, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LongRetryAfterWaitsBeforeRetrying(bool useDate)
    {
        using var handler = new FakeHandler();
        var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter = useDate
            ? new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddHours(1))
            : new RetryConditionHeaderValue(TimeSpan.FromHours(1));
        handler.Responses.Enqueue(limited);
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("success") });
        using var client = new HttpClient(handler);
        var waitedAfterResponse = false;
        Task Delay(TimeSpan wait)
        {
            if (handler.Calls == 1)
            {
                Assert.InRange(wait.TotalMinutes, 59, 61);
                waitedAfterResponse = true;
            }
            return Task.CompletedTask;
        }
        Assert.Equal("success", await GetVinmonopoletProductsCommand.FetchDataAsync(
            "https://example.org/", client, Delay));
        Assert.True(waitedAfterResponse);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public void ExtractionUpsertsAndRollsBackOnLaterInvalidPage()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var oldDirectory = Config.jsonProductsDirectory;
        var oldDatabase = Config.databaseFilePath;
        var oldCategories = Config.Categories;
        var oldCulture = CultureInfo.CurrentCulture;
        try
        {
            Config.jsonProductsDirectory = directory;
            Config.databaseFilePath = Path.Combine(directory, "test.db");
            Config.Categories = new() { { "wine", 0 } };
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("nb-NO");
            using var connection = new SQLiteConnection($"Data Source={Config.databaseFilePath}");
            connection.Open();
            using (var schema = new SQLiteCommand("CREATE TABLE vino (id INTEGER UNIQUE, type INTEGER, name TEXT, volume TEXT, alcohol NUMERIC, price INTEGER)", connection))
                schema.ExecuteNonQuery();

            void Page(int page, string products) => File.WriteAllText(Path.Combine(directory, $"wine_{page}.json"), "{\"products\":" + products + "}");
            string Product(string price) => "[{\"code\":\"123\",\"name\":\"Wine\",\"price\":{\"value\":" + price + "}}]";
            Page(0, Product("199.90"));
            Page(1, "[]");
            GetVinmonopoletProductsDataCommand.ExecuteAsync();
            Page(0, Product("209.90"));
            GetVinmonopoletProductsDataCommand.ExecuteAsync();
            GetVinmonopoletProductsDataCommand.ExecuteAsync();
            using var query = new SQLiteCommand("SELECT price FROM vino WHERE id=123", connection);
            Assert.Equal(20990L, Convert.ToInt64(query.ExecuteScalar()));
            using var count = new SQLiteCommand("SELECT COUNT(*) FROM vino", connection);
            Assert.Equal(1L, Convert.ToInt64(count.ExecuteScalar()));

            Page(0, Product("299.90"));
            Page(1, "[{\"code\":\"456\",\"name\":\"Missing price\"}]");
            Assert.Throws<InvalidDataException>(() => GetVinmonopoletProductsDataCommand.ExecuteAsync());
            Assert.Equal(20990L, Convert.ToInt64(query.ExecuteScalar()));
        }
        finally
        {
            Config.jsonProductsDirectory = oldDirectory;
            Config.databaseFilePath = oldDatabase;
            Config.Categories = oldCategories;
            CultureInfo.CurrentCulture = oldCulture;
            SQLiteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }
}