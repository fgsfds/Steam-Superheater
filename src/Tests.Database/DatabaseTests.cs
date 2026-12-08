using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Api.Axiom.Interfaces;
using Common.Axiom;
using Common.Axiom.Entities;
using Common.Axiom.Entities.Fixes;
using Common.Axiom.Entities.Fixes.FileFix;
using Common.Axiom.Enums;
using Common.Client;
using Common.Client.FilesTools;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Tests.Database;

public sealed class DatabaseTests
{
    private static readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(60) };

    private static IEnumerable<FileFixEntity> GetCatalogFiles()
    {
        var path = ClientProperties.PathToLocalFixesJson;
        Assert.NotNull(path);
        var fixes = JsonSerializer.Deserialize(File.ReadAllText(path), FixesListContext.Default.ListFixesList);
        Assert.NotNull(fixes);
        return fixes.SelectMany(game => game.Fixes).OfType<FileFixEntity>()
            .Where(fix => Uri.TryCreate(fix.Url, UriKind.Absolute, out _));
    }

    [Fact]
    public Task WorkerFilesIntegrityTest()
    {
        return VerifyFilesAsync(checkWorker: true);
    }

    [Fact]
    [Trait("StoragePermissions", "External")]
    public Task ExternalFilesIntegrityTest()
    {
        return VerifyFilesAsync(checkWorker: false);
    }

    private static async Task VerifyFilesAsync(bool checkWorker)
    {
        var endpoint = new Uri(Helpers.GetDataJson()[DataJson.S3Endpoint]);
        var legacy = new Uri("https://s3-nl.hostkey.com/b8743306-fgsfds/superheater/");
        var files = GetCatalogFiles()
            .Where(fix => !fix.IsDisabled && endpoint.IsBaseOf(new Uri(fix.Url!)) == checkWorker)
            .DistinctBy(fix => (fix.Url, fix.FileSize, fix.Sha256));
        Assert.NotEmpty(files);

        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = TestContext.Current.CancellationToken };
        await Parallel.ForEachAsync(files, options, async (fix, token) =>
        {
            try
            {
                var url = new Uri(fix.Url!);
                Assert.False(string.IsNullOrWhiteSpace(fix.Sha256), $"Missing SHA-256 for {url}.");
                Assert.True(fix.FileSize > 0, $"Missing size for {url}.");
                using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
                Assert.True(response.IsSuccessStatusCode, $"{url} returned HTTP {(int)response.StatusCode}.");
                Assert.Equal(fix.FileSize, response.Content.Headers.ContentLength);
                if ((endpoint.IsBaseOf(url) || legacy.IsBaseOf(url)) && response.Headers.TryGetValues("x-amz-meta-checksum-sha256", out var checksums))
                {
                    Assert.Equal(fix.Sha256, Assert.Single(checksums), ignoreCase: true);
                    return;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(token);
                Assert.Equal(fix.Sha256, Convert.ToHexString(await SHA256.HashDataAsync(stream, token)), ignoreCase: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                failures.Enqueue($"{fix.Url}: {ex.Message}");
            }
        });
        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void DatabaseNewsIntegrityTest()
    {
        var path = ClientProperties.PathToLocalNewsJson;
        Assert.NotNull(path);
        Assert.NotNull(JsonSerializer.Deserialize(File.ReadAllText(path), NewsListEntityContext.Default.ListNewsEntity));
    }

    [Fact]
    public async Task UploadFixTest()
    {
        var folder = new Uri(new Uri(Helpers.GetDataJson()[DataJson.S3Endpoint]), StoragePermissionsTests.PublicTestFolder + "/");
        var fixtureId = Guid.NewGuid().ToString("N");
        var remoteFile = fixtureId + "/test_fix.zip";
        var url = new Uri(folder, remoteFile);
        var api = new Mock<IApiInterface>();
        _ = api.Setup(item => item.GetSignedUrlAsync(Path.Combine(fixtureId, "test_fix.zip")))
            .ReturnsAsync(new Result<string?>(ResultEnum.Success, url.AbsoluteUri, string.Empty));
        var uploader = new FilesUploader(NullLogger.Instance, api.Object, new ProgressReport());
        var localFile = Path.Combine(Helpers.RootFolder, "Resources", "test_fix.zip");
        var token = TestContext.Current.CancellationToken;
        var started = DateTimeOffset.UtcNow;
        var result = await uploader.UploadFilesAsync(fixtureId, [localFile], token);
        Assert.True(result.IsSuccess, result.Message);

        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        Assert.True(response.IsSuccessStatusCode, $"GET returned HTTP {(int)response.StatusCode}.");
        Assert.Equal(new FileInfo(localFile).Length, response.Content.Headers.ContentLength);
        Assert.True(response.Content.Headers.LastModified >= started.AddSeconds(-5));
        await using var remote = await response.Content.ReadAsStreamAsync(token);
        await using var local = File.OpenRead(localFile);
        Assert.Equal(await SHA256.HashDataAsync(local, token), await SHA256.HashDataAsync(remote, token));
    }

    /// <summary>
    ///     Tests that there are no loose files in the S3 bucket not referenced by the database.
    /// </summary>
    [Fact]
    public async Task LooseFilesTest()
    {
        var data = Helpers.GetDataJson();
        var endpoint = new Uri(data[DataJson.S3Endpoint].TrimEnd('/') + '/');
        var prefix = data[DataJson.S3SubFolder].Trim('/') + '/';
        var catalogKeys = GetCatalogFiles()
                         .Select(file => new Uri(file.Url!))
                         .Where(endpoint.IsBaseOf)
                         .Select(url => Uri.UnescapeDataString(endpoint.MakeRelativeUri(url).ToString()))
                         .ToHashSet(StringComparer.Ordinal);
        var looseFiles = await FindLooseFilesAsync(_httpClient, endpoint, prefix, catalogKeys, TestContext.Current.CancellationToken);

        Assert.True(looseFiles.Count == 0, $"Loose files: {Environment.NewLine}{string.Join(Environment.NewLine, looseFiles)}");
    }

    /// <summary>
    ///     Verifies that the loose-file check finds an unexpected object on a later page.
    /// </summary>
    [Fact]
    public async Task LooseFilesChecksLaterPagesTest()
    {
        var endpoint = new Uri("https://storage.example/");
        const string prefix = "superheater/";
        const string expectedKey = "superheater/release.zip";
        const string unexpectedKey = "superheater/loose.zip";
        using var handler = new ListingPagesHandler();
        using var client = new HttpClient(handler, disposeHandler: false);
        var catalogKeys = new HashSet<string>(StringComparer.Ordinal) { expectedKey };

        var looseFiles = await FindLooseFilesAsync(client, endpoint, prefix, catalogKeys, TestContext.Current.CancellationToken);

        Assert.Equal(unexpectedKey, Assert.Single(looseFiles));
    }

    /// <summary>
    ///     Checks each Worker listing page for objects missing from the catalog.
    /// </summary>
    /// <param name="client">The client used to read the listing.</param>
    /// <param name="endpoint">The Worker base URL.</param>
    /// <param name="prefix">The catalog object prefix.</param>
    /// <param name="catalogKeys">The expected object keys.</param>
    /// <param name="cancellationToken">The test cancellation token.</param>
    /// <returns>The keys that were not found in the catalog.</returns>
    private static async Task<IReadOnlyList<string>> FindLooseFilesAsync(
        HttpClient client,
        Uri endpoint,
        string prefix,
        IReadOnlySet<string> catalogKeys,
        CancellationToken cancellationToken)
    {
        var query = $"?prefix={Uri.EscapeDataString(prefix)}";
        var fixturesPrefix = $"{prefix}{StoragePermissionsTests.FixtureFolder}/";
        var syncMetadata = prefix + "s3browser-sync-metadata";
        var looseFiles = new List<string>();
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        var listingUrl = new Uri(endpoint, query);

        while (true)
        {
            using var response = await client.GetAsync(listingUrl, cancellationToken);
            Assert.True(response.IsSuccessStatusCode, $"Worker listing returned HTTP {(int)response.StatusCode}.");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var listing = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var page = listing.RootElement;
            using var objects = page.GetProperty("objects").EnumerateArray();
            looseFiles.AddRange(objects.Select(item => item.GetProperty("key").GetString()!)
                                       .Where(key => !key.EndsWith('/') && key != syncMetadata)
                                       .Where(key => !key.StartsWith(fixturesPrefix, StringComparison.Ordinal) && !catalogKeys.Contains(key)));

            if (!page.GetProperty("truncated").GetBoolean())
            {
                return looseFiles;
            }

            Assert.True(page.TryGetProperty("cursor", out var nextCursor), "The truncated listing has no continuation cursor.");
            var cursor = nextCursor.GetString();
            Assert.False(string.IsNullOrWhiteSpace(cursor), "The continuation cursor is empty.");
            Assert.True(seenCursors.Add(cursor), "The Worker repeated a continuation cursor.");
            listingUrl = new Uri(endpoint, $"{query}&cursor={Uri.EscapeDataString(cursor)}");
        }
    }


    /// <summary>
    ///     Serves two Worker listing pages for the pagination regression test.
    /// </summary>
    private sealed class ListingPagesHandler : HttpMessageHandler
    {
        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var query = request.RequestUri!.Query;
            var json = query switch
            {
                "?prefix=superheater%2F" => """{"objects":[{"key":"superheater/release.zip"}],"truncated":true,"cursor":"next+/="}""",
                "?prefix=superheater%2F&cursor=next%2B%2F%3D" => """{"objects":[{"key":"superheater/loose.zip"}],"truncated":false}""",
                _ => throw new InvalidOperationException($"Unexpected listing query: {query}")
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
