using System.Net;
using System.Text.Json;
using Api.Axiom.Interfaces;
using Common.Axiom;
using Common.Axiom.Entities;
using Common.Axiom.Enums;
using Common.Client;
using Common.Client.FilesTools;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Tests.Database;

/// <summary>
///     Verifies the Cloudflare Worker's public read and write permissions.
/// </summary>
public sealed class StoragePermissionsTests
{
    /// <summary>
    ///     Folder reserved for generated permission fixtures.
    /// </summary>
    internal const string FixtureFolder = "test/storage-permissions";

    /// <summary>
    ///     Public upload folder reserved for integration test fixtures.
    /// </summary>
    internal const string PublicTestFolder = "uploads/superheater/" + FixtureFolder;

    /// <summary>
    ///     Prevents requests with a Referer from following redirects.
    /// </summary>
    private static readonly HttpClientHandler _handler = new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        CheckCertificateRevocationList = true
    };

    /// <summary>
    ///     Sends requests to the Worker.
    /// </summary>
    private static readonly HttpClient _client = new(_handler)
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    /// <summary>
    ///     Verifies that the catalog namespace requires the correct Referer for creates and overwrites.
    /// </summary>
    [Fact]
    [Trait("StoragePermissions", "Credentialed")]
    public async Task CatalogPermissionsTest()
    {
        var referer = GetUploadSecret();
        var data = Helpers.GetDataJson();
        var endpoint = GetEndpoint(data);
        var key = $"{data[DataJson.S3SubFolder].Trim('/')}/{FixtureFolder}/{Guid.NewGuid():N}/probe.txt";
        var url = new Uri(endpoint, key);
        const string original = "Original fixture";
        const string replacement = "Updated catalog fixture";

        await AssertDeniedAsync(HttpMethod.Put, url, original);
        await AssertDeniedAsync(HttpMethod.Put, url, original, "invalid-upload-secret");

        using (var missing = await SendAsync(HttpMethod.Head, url))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        await UploadAsync(url, original, referer);
        await AssertPublicReadsAsync(endpoint, key, original);

        await AssertDeniedAsync(HttpMethod.Put, url, replacement);
        await AssertDeniedAsync(HttpMethod.Put, url, replacement, "invalid-upload-secret");
        await AssertPublicReadsAsync(endpoint, key, original);

        await UploadAsync(url, replacement, referer);
        await AssertPublicReadsAsync(endpoint, key, replacement);

        await AssertDeniedAsync(HttpMethod.Delete, url);
        await AssertDeniedAsync(HttpMethod.Delete, url, referer: referer);
        await AssertPublicReadsAsync(endpoint, key, replacement);
    }

    /// <summary>
    ///     Verifies create and overwrite through the launcher's protected upload API.
    /// </summary>
    [Fact]
    [Trait("StoragePermissions", "Credentialed")]
    public async Task ProtectedSuperheaterUploadTest()
    {
        var referer = GetUploadSecret();
        var data = Helpers.GetDataJson();
        var endpoint = GetEndpoint(data);
        var folder = $"{FixtureFolder}/{Guid.NewGuid():N}";
        var relativePath = $"{folder}/superheater.txt";
        var key = $"{data[DataJson.S3SubFolder].Trim('/')}/{relativePath}";
        var url = new Uri(endpoint, key);
        var api = new Mock<IApiInterface>();
        _ = api.Setup(item => item.GetSignedUrlAsync(Path.Combine(folder, "superheater.txt")))
            .ReturnsAsync(new Result<string?>(ResultEnum.Success, url.AbsoluteUri, string.Empty));
        var uploader = new FilesUploader(NullLogger.Instance, api.Object, new ProgressReport());

        var cancellationToken = TestContext.Current.CancellationToken;
        var localPath = Path.GetTempFileName();
        try
        {
            foreach (var content in new[] { "Superheater fixture", "Overwritten launcher fixture" })
            {
                await File.WriteAllTextAsync(localPath, content, cancellationToken);
                var result = await uploader.UploadFilesAsync(folder, [localPath], cancellationToken, "superheater.txt", referer);
                Assert.True(result.IsSuccess, result.Message);

                await AssertPublicReadsAsync(endpoint, key, content);
            }
        }
        finally
        {
            File.Delete(localPath);
        }
    }

    /// <summary>
    ///     Verifies that anonymous clients can create and read an upload but cannot overwrite or delete it.
    /// </summary>
    [Fact]
    public Task PublicUploadsPermissionsTest()
    {
        return AssertPublicUploadsPermissionsAsync();
    }

    /// <summary>
    ///     Verifies that a valid Referer cannot overwrite or delete a public upload.
    /// </summary>
    [Fact]
    [Trait("StoragePermissions", "Credentialed")]
    public Task PublicUploadsWithRefererTest()
    {
        return AssertPublicUploadsPermissionsAsync(GetUploadSecret());
    }

    /// <summary>
    ///     Checks public reads and rejected changes to a new public upload.
    /// </summary>
    /// <param name="referer">The optional credential to use in rejected requests.</param>
    private static async Task AssertPublicUploadsPermissionsAsync(string? referer = null)
    {
        var data = Helpers.GetDataJson();
        var endpoint = GetEndpoint(data);
        var key = $"{PublicTestFolder}/{Guid.NewGuid():N}/probe.txt";
        var url = new Uri(endpoint, key);
        const string original = "Original public fixture";

        await UploadAsync(url, original);
        await AssertPublicReadsAsync(endpoint, key, original);

        await AssertDeniedAsync(HttpMethod.Put, url, "Forbidden replacement", referer);
        await AssertDeniedAsync(HttpMethod.Delete, url, referer: referer);
        await AssertPublicReadsAsync(endpoint, key, original);
    }

    /// <summary>
    ///     Loads the Worker base URL from the catalog settings.
    /// </summary>
    /// <param name="data">The catalog settings.</param>
    /// <returns>The Worker base URL.</returns>
    private static Uri GetEndpoint(IReadOnlyDictionary<string, string> data)
    {
        var endpoint = new Uri(data[DataJson.S3Endpoint].TrimEnd('/') + '/');
        Assert.Equal(Uri.UriSchemeHttps, endpoint.Scheme);
        return endpoint;
    }

    /// <summary>
    ///     Reads the test credential from the process environment or the Windows user environment.
    /// </summary>
    /// <returns>The valid Referer value.</returns>
    private static string GetUploadSecret()
    {
        var secret = Environment.GetEnvironmentVariable("UPLOAD_SECRET");
        if (string.IsNullOrWhiteSpace(secret) && OperatingSystem.IsWindows())
        {
            secret = Environment.GetEnvironmentVariable("UPLOAD_SECRET", EnvironmentVariableTarget.User);
        }

        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
        {
            Assert.False(string.IsNullOrWhiteSpace(secret), "The trusted upload job requires UPLOAD_SECRET.");
        }

        Assert.SkipUnless(!string.IsNullOrWhiteSpace(secret), "Set UPLOAD_SECRET to run checks that require a valid Referer.");
        return secret!;
    }

    /// <summary>
    ///     Verifies anonymous listing, metadata retrieval, and download for an object.
    /// </summary>
    /// <param name="endpoint">The Worker base URL.</param>
    /// <param name="key">The object key.</param>
    /// <param name="expected">The expected object body.</param>
    private static async Task AssertPublicReadsAsync(Uri endpoint, string key, string expected)
    {
        var prefix = key[..(key.LastIndexOf('/') + 1)];
        var listingUrl = new Uri(endpoint, $"?prefix={Uri.EscapeDataString(prefix)}");

        using var listing = await SendAsync(HttpMethod.Get, listingUrl);
        Assert.True(listing.IsSuccessStatusCode, $"Public listing returned HTTP {(int)listing.StatusCode} for {prefix}.");
        using var json = JsonDocument.Parse(await listing.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        using var objects = json.RootElement.GetProperty("objects").EnumerateArray();
        Assert.Contains(objects, item => item.GetProperty("key").GetString() == key);

        var url = new Uri(endpoint, key);
        using var head = await SendAsync(HttpMethod.Head, url);
        Assert.True(head.IsSuccessStatusCode, $"Public HEAD returned HTTP {(int)head.StatusCode} for {key}.");
        Assert.Equal(expected.Length, head.Content.Headers.ContentLength);
        Assert.NotNull(head.Content.Headers.LastModified);

        using var download = await SendAsync(HttpMethod.Get, url);
        Assert.True(download.IsSuccessStatusCode, $"Public download returned HTTP {(int)download.StatusCode} for {key}.");
        Assert.Equal(expected, await download.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>
    ///     Writes the given payload and requires a successful response.
    /// </summary>
    /// <param name="url">The object URL.</param>
    /// <param name="body">The test payload.</param>
    /// <param name="referer">The optional upload credential.</param>
    private static async Task UploadAsync(Uri url, string body, string? referer = null)
    {
        using var response = await SendAsync(HttpMethod.Put, url, body, referer);
        Assert.True(response.IsSuccessStatusCode, $"PUT returned HTTP {(int)response.StatusCode} for {url.AbsolutePath}.");
    }

    /// <summary>
    ///     Requires an explicit permission or overwrite rejection.
    /// </summary>
    /// <param name="method">The HTTP method.</param>
    /// <param name="url">The object URL.</param>
    /// <param name="body">The optional test payload.</param>
    /// <param name="referer">The optional upload credential.</param>
    private static async Task AssertDeniedAsync(HttpMethod method, Uri url, string? body = null, string? referer = null)
    {
        using var response = await SendAsync(method, url, body, referer);
        var denied = method == HttpMethod.Delete
            ? response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed
            : response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed;
        Assert.True(denied, $"Expected {method} to be denied for {url.AbsolutePath}, got HTTP {(int)response.StatusCode}.");
    }

    /// <summary>
    ///     Sends a single request to the configured Worker.
    /// </summary>
    /// <param name="method">The HTTP method.</param>
    /// <param name="url">The request URL.</param>
    /// <param name="body">The optional test payload.</param>
    /// <param name="referer">The optional upload credential.</param>
    /// <returns>The response, which the caller disposes.</returns>
    private static async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri url, string? body = null, string? referer = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = new StringContent(body);
        }

        if (referer is not null)
        {
            Assert.Equal(Uri.UriSchemeHttps, url.Scheme);
            Assert.True(request.Headers.TryAddWithoutValidation("Referer", referer), "Could not set the Referer header.");
        }

        return await _client.SendAsync(request, TestContext.Current.CancellationToken);
    }
}
