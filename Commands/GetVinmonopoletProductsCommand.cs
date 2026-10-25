using Newtonsoft.Json.Linq;
using System.Net;

class GetVinmonopoletProductsCommand
{
    private static readonly CookieContainer cookies = new();
    private static readonly HttpClient client = CreateClient();
    private static readonly BrowserSession session = new(client);
    private static readonly SemaphoreSlim requestGate = new(1, 1);
    private static DateTimeOffset nextRequestAt = DateTimeOffset.MinValue;

    internal static HttpClientHandler CreateClientHandler() => new()
    {
        UseCookies = true,
        CookieContainer = cookies
    };

    internal static HttpClient CreateClient(HttpMessageHandler? handler = null)
    {
        var httpClient = new HttpClient(handler ?? CreateClientHandler()) { Timeout = TimeSpan.FromSeconds(60) };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
        httpClient.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
        httpClient.DefaultRequestHeaders.AcceptLanguage.ParseAdd("nb-NO,nb;q=0.9,no;q=0.8,en-US;q=0.7,en;q=0.6");
        httpClient.DefaultRequestHeaders.Add("Sec-Ch-Ua", "\"Chromium\";v=\"128\", \"Not=A?Brand\";v=\"24\"");
        httpClient.DefaultRequestHeaders.Add("Sec-Ch-Ua-Mobile", "?0");
        httpClient.DefaultRequestHeaders.Add("Sec-Ch-Ua-Platform", "\"macOS\"");
        httpClient.DefaultRequestHeaders.Add("Sec-Fetch-Dest", "empty");
        httpClient.DefaultRequestHeaders.Add("Sec-Fetch-Mode", "cors");
        httpClient.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        return httpClient;
    }

    internal sealed class BrowserSession(HttpClient httpClient, Func<TimeSpan, Task>? delayAsync = null)
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private bool initialized;

        internal async Task<string> FetchAsync(string url, bool verbose = false)
        {
            await gate.WaitAsync();
            try
            {
                if (!initialized)
                {
                    if (verbose)
                        Console.WriteLine("Initializing session: https://www.vinmonopolet.no/");
                    await FetchDataAsync("https://www.vinmonopolet.no/", httpClient, delayAsync, verbose);
                    initialized = true;
                }
                return await FetchDataAsync(url, httpClient, delayAsync, verbose);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    public static async Task ExecuteAsync(bool verbose = false, bool resume = false)
    {
        Config.CreateDirectories();
        foreach (var category in Config.Categories)
        {
            await GetProducts(category.Key, category.Value, verbose, resume);
        }
    }

    public static async Task GetProducts(string productCategory, int type, bool verbose = false,
        bool resume = false, Func<string, Task<string>>? fetchAsync = null)
    {
        Console.WriteLine("Fetching product files for category: " + productCategory);
        int currentPage = 0;
        var noOfProducts = 0;
        var seenProductIds = new HashSet<string>(StringComparer.Ordinal);
        var totalProducts = 0;
        var reuseCachedPages = resume;
        do
        {
            var url = string.Format(Config.baseUrl, currentPage, productCategory);
            var cachePath = GetCachePath(productCategory, currentPage);
            string? responseBody = null;
            if (reuseCachedPages && File.Exists(cachePath))
            {
                try
                {
                    var cachedBody = File.ReadAllText(cachePath);
                    var cachedPage = JObject.Parse(cachedBody);
                    if (cachedPage["pagination"] is not JObject pagination
                        || pagination["currentPage"]?.Type != JTokenType.Integer
                        || pagination.Value<int>("currentPage") != currentPage
                        || cachedPage["products"] is not JArray cachedProducts)
                        throw new InvalidDataException("Invalid cached page structure or page number.");
                    ValidateProductProgress(cachedProducts, new HashSet<string>(StringComparer.Ordinal));
                    responseBody = cachedBody;
                }
                catch (Exception error) when (error is Newtonsoft.Json.JsonException or InvalidDataException)
                {
                    Console.Error.WriteLine($"Cannot resume from {cachePath}: {error.Message} Refetching this and subsequent pages.");
                }
            }
            var fromCache = responseBody != null;
            if (!fromCache)
            {
                if (reuseCachedPages)
                    Console.WriteLine($"Resuming category {productCategory} at page {currentPage}; {totalProducts} cached products validated.");
                reuseCachedPages = false;
                if (verbose)
                    Console.WriteLine($"[{DateTimeOffset.Now:O}] Category={productCategory}, requested page={currentPage} (zero-based), URL={url}");
                responseBody = fetchAsync != null ? await fetchAsync(url) : await session.FetchAsync(url, verbose);
            }

            // Parse the JSON string
            JObject parsedJson = JObject.Parse(responseBody!);
            if (!fromCache && parsedJson.TryGetValue("productSearchResult", out var productSearchResult))
            {
                parsedJson = productSearchResult as JObject
                    ?? throw new InvalidDataException("Product search result is missing or invalid.");
                responseBody = parsedJson.ToString(Newtonsoft.Json.Formatting.Indented);
            }

            // Extract the pagination object
            var pageInfo = parsedJson["pagination"];

            if (pageInfo != null)
            {
                JToken? productsToken = parsedJson["products"];
                if (productsToken is JArray products)
                {
                    noOfProducts = products.Count;
                    var currentPageNumber = pageInfo.Value<int?>("currentPage");
                    if (currentPageNumber != currentPage)
                        throw new InvalidDataException("Unexpected page number; stopping to avoid repeated requests.");

                    ValidateProductProgress(products, seenProductIds);
                    totalProducts += noOfProducts;
                    var pageProgress = FormatPageProgress(currentPage, pageInfo.Value<int?>("totalPages"), noOfProducts);
                    Console.WriteLine($"Category: {productCategory}, {pageProgress}, products: {noOfProducts}, cumulative products: {totalProducts}, source: {(fromCache ? "cache" : "HTTP")}");
                    if (verbose)
                    {
                        Console.WriteLine($"Pagination: {pageInfo.ToString(Newtonsoft.Json.Formatting.None)}");
                        Console.WriteLine($"First SKU: {products.FirstOrDefault()?["code"]}, last SKU: {products.LastOrDefault()?["code"]}");
                        Console.WriteLine($"Response characters: {responseBody!.Length}, cache file: {cachePath}");
                        if (noOfProducts == 0)
                            Console.WriteLine("Empty page received; category complete.");
                    }

                    if (!fromCache)
                        SaveToFile(productCategory, responseBody!, currentPage);
                }
                else
                {
                    Console.WriteLine("Products data is missing or invalid.");
                    throw new InvalidOperationException("Products data is missing or invalid.");
                }
            }
            else
            {
                Console.WriteLine("Pagination info not found.");
                throw new InvalidOperationException("Pagination info not found.");
            }
            currentPage++;
        } while (noOfProducts > 0);
    }
    internal static string FormatPageProgress(int currentPage, int? totalPages, int productCount) =>
        productCount == 0 ? $"complete ({currentPage} pages)"
        : $"page {currentPage + 1} of {(totalPages > 0 ? totalPages.Value.ToString() : "unknown")}";

    internal static void ValidateProductProgress(JArray products, HashSet<string> seenProductIds)
    {
        foreach (var product in products)
        {
            var sku = product is JObject item ? item.Value<string>("code") : null;
            if (string.IsNullOrWhiteSpace(sku))
                throw new InvalidDataException("Product has no SKU; cannot verify pagination progress.");
            if (!seenProductIds.Add(sku))
                throw new InvalidDataException($"Repeated product SKU {sku}; stopping because pagination overlaps or is not advancing.");
        }
    }

    internal static async Task<string> FetchDataAsync(string url, HttpClient? httpClient = null,
        Func<TimeSpan, Task>? delayAsync = null, bool verbose = false)
    {
        httpClient ??= client;
        delayAsync ??= delay => Task.Delay(delay);
        await requestGate.WaitAsync();
        try
        {
            const int maxRetries = 4;
            for (var attempt = 0; ; attempt++)
            {
                var wait = nextRequestAt - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    if (verbose)
                        Console.WriteLine($"Waiting {wait.TotalSeconds:F1}s before HTTP attempt {attempt + 1}/{maxRetries + 1}.");
                    await delayAsync(wait);
                }

                try
                {
                    var started = System.Diagnostics.Stopwatch.StartNew();
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    if (request.RequestUri!.AbsolutePath.StartsWith("/vmpws/", StringComparison.Ordinal))
                        request.Headers.Accept.ParseAdd("application/json");
                    using var response = await httpClient.SendAsync(request);
                    if (verbose)
                        Console.WriteLine($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}; elapsed={started.Elapsed.TotalSeconds:F2}s; content-type={response.Content.Headers.ContentType}; final URL={response.RequestMessage?.RequestUri}");
                    var transient = response.StatusCode == HttpStatusCode.TooManyRequests
                        || response.StatusCode == HttpStatusCode.RequestTimeout
                        || response.StatusCode == HttpStatusCode.InternalServerError
                        || response.StatusCode == HttpStatusCode.BadGateway
                        || response.StatusCode == HttpStatusCode.ServiceUnavailable
                        || response.StatusCode == HttpStatusCode.GatewayTimeout;
                    if (transient && attempt < maxRetries)
                    {
                        var delay = TimeSpan.FromSeconds(3 * Math.Pow(2, attempt));
                        var retryAfter = response.Headers.RetryAfter;
                        var serverDelay = retryAfter?.Delta
                            ?? (retryAfter?.Date - DateTimeOffset.UtcNow)
                            ?? TimeSpan.Zero;
                        if (serverDelay > delay)
                            delay = serverDelay;
                        nextRequestAt = DateTimeOffset.UtcNow + delay;
                        Console.Error.WriteLine(
                            $"HTTP {(int)response.StatusCode}; Retry-After: {retryAfter}. "
                            + $"Waiting {delay.TotalSeconds:F0}s ({delay.TotalMinutes:F1} minutes) "
                            + $"until {nextRequestAt:O} (UTC), then retry {attempt + 1}/{maxRetries} automatically.");
                        continue;
                    }
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadAsStringAsync();
                }
                catch (Exception error) when ((error is HttpRequestException { StatusCode: null }
                    || error is TaskCanceledException) && attempt < maxRetries)
                {
                    var delay = TimeSpan.FromSeconds(3 * Math.Pow(2, attempt));
                    Console.Error.WriteLine($"Network failure; retry {attempt + 1}/{maxRetries} in {delay.TotalSeconds:F0}s.");
                    nextRequestAt = DateTimeOffset.UtcNow + delay;
                }
                finally
                {
                    var minimumNextRequest = DateTimeOffset.UtcNow + GetRequestInterval();
                    if (nextRequestAt < minimumNextRequest)
                        nextRequestAt = minimumNextRequest;
                }
            }
        }
        finally
        {
            requestGate.Release();
        }
    }

    internal static TimeSpan GetRequestInterval() =>
        TimeSpan.FromMilliseconds(Random.Shared.Next(3000, 15001));

    private static void SaveToFile(string category, string data, int pageNumber)
    {
        var path = GetCachePath(category, pageNumber);
        var temporaryPath = path + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, data);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static string GetCachePath(string category, int pageNumber) =>
        Path.Combine(Config.jsonProductsDirectory, Config.GetSafeFileName($"{category}_{pageNumber}.json"));
}

