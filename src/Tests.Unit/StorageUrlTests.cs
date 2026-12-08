using Api.Axiom.Interfaces;
using Common.Axiom;
using Common.Axiom.Entities;
using Common.Axiom.Enums;
using Common.Client.Providers;
using Moq;

namespace Tests.Unit;

public sealed class StorageUrlTests
{
    [Fact]
    public async Task WorkerUrlsUseObjectKeysWithoutBucket()
    {
        var provider = CreateProvider(includeLegacyBucket: false);
        var url = await provider.GetFileUrlAsync(@"nested\archive #1.zip");
        Assert.Equal("https://storage.example/superheater/nested/archive%20%231.zip", url);
        Assert.True(await provider.IsS3UrlAsync(url));
        Assert.False(await provider.IsS3UrlAsync("https://storage.example.other/superheater/file.zip"));
    }

    [Fact]
    public async Task OlderStorageSettingsStillIncludeBucket()
    {
        var provider = CreateProvider(includeLegacyBucket: true);
        Assert.Equal("https://storage.example/legacy/superheater/archive.zip", await provider.GetFileUrlAsync("archive.zip"));
    }

    private static S3Provider CreateProvider(bool includeLegacyBucket)
    {
        var data = new Dictionary<string, string>
        {
            [DataJson.S3Endpoint] = "https://storage.example/",
            [DataJson.S3SubFolder] = "superheater"
        };
        if (includeLegacyBucket)
        {
            data.Add(DataJson.S3Bucket, "legacy");
        }

        var api = new Mock<IApiInterface>();
        api.Setup(x => x.GetDataJsonAsync()).ReturnsAsync(new Result<IReadOnlyDictionary<string, string>>(ResultEnum.Success, data, string.Empty));
        return new S3Provider(api.Object);
    }
}
