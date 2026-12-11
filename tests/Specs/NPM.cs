using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Cmf.CLI.Core.Interfaces;
using Cmf.CLI.Core.Objects;
using Cmf.CLI.Core.Repository;
using Cmf.CLI.Core.Repository.Credentials;
using Cmf.CLI.Core.Services;
using Cmf.CLI.Utilities;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Moq.Protected;
using Newtonsoft.Json.Linq;
using tests.Mocks;
using tests.Objects;
using Xunit;
using ExecutionContext = Cmf.CLI.Core.Objects.ExecutionContext;

namespace tests.Specs;

public class NPM
{
    [Fact]
    public async Task GetLatestVersion_AllowsResponseAfterConfiguredOneSecondLimit()
    {
        Setup();
        var previousTimeout = Environment.GetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS");
        Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", "1");
        try
        {
            var handler = new Mock<HttpMessageHandler>();
            handler.Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(),
                    ItExpr.IsAny<CancellationToken>())
                .Returns(async (HttpRequestMessage _, CancellationToken token) =>
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(1200), token);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"dist-tags\":{\"latest\":\"6.0.1\"}}")
                    };
                });
            using var httpClient = new HttpClient(handler.Object);
            var npmClient = new NPMClient("https://registry.example", httpClient);

            var version = await npmClient.GetLatestVersion();

            version.Should().Be("6.0.1");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", previousTimeout);
        }
    }

    [Fact]
    public async Task SearchPackages_UsesConfiguredTimeoutAfterVersionCheck()
    {
        Setup();
        var previousTimeout = Environment.GetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS");
        Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", "1");
        try
        {
            var handler = new Mock<HttpMessageHandler>();
            handler.Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(),
                    ItExpr.IsAny<CancellationToken>())
                .Returns(async (HttpRequestMessage request, CancellationToken token) =>
                {
                    if (request.RequestUri!.AbsolutePath.Contains("/search"))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), token);
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"dist-tags\":{\"latest\":\"6.0.1\"}}")
                    };
                });
            using var httpClient = new HttpClient(handler.Object);
            var npmClient = new NPMClient("https://registry.example", httpClient);

            await npmClient.GetLatestVersion();
            Func<Task> search = () => npmClient.SearchPackages("Cmf.ConnectIoT");

            await search.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", previousTimeout);
        }
    }

    [Fact]
    public async Task DownloadPackage_DefaultTimeout_AllowsResponseAfterFiveSeconds()
    {
        Setup();
        var previousTimeout = Environment.GetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS");
        Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", null);
        try
        {
            using var httpClient = new HttpClient(new PackageDownloadHandler(async cancellationToken =>
            {
                await Task.Delay(TimeSpan.FromSeconds(6), cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([1, 2, 3])
                };
            }));
            var npmClient = new NPMClient("https://registry.example", httpClient);
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                ["/tmp/.gitkeep"] = new MockFileData("")
            });

            var output = await npmClient.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9",
                fileSystem.FileInfo.New("/tmp/package.tgz"));

            output.Should().NotBeNull();
            output.Length.Should().Be(3);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", previousTimeout);
        }
    }

    [Fact]
    public async Task DownloadPackage_ConfiguredTimeout_ReportsPackageAndEffectiveLimit()
    {
        Setup();
        var previousTimeout = Environment.GetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS");
        Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", "1");
        try
        {
            var attempts = 0;
            using var httpClient = new HttpClient(new PackageDownloadHandler(async cancellationToken =>
            {
                attempts++;
                await Task.Delay(TimeSpan.FromSeconds(6), cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([1, 2, 3])
                };
            }));
            var npmClient = new NPMClient("https://registry.example", httpClient);
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                ["/tmp/.gitkeep"] = new MockFileData("")
            });

            Func<Task> download = () => npmClient.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9",
                fileSystem.FileInfo.New("/tmp/package.tgz"));

            var exception = await download.Should().ThrowAsync<CliException>();
            exception.Which.Message.Should().Contain("Cmf.ConnectIoT.Repository").And.Contain("10.2.9")
                .And.Contain("1 second");
            attempts.Should().Be(3);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", previousTimeout);
        }
    }

    [Fact]
    public async Task DownloadPackage_Timeout_RetriesWithFreshTimeout()
    {
        Setup();
        var previousTimeout = Environment.GetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS");
        Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", "1");
        try
        {
            var attempts = 0;
            using var httpClient = new HttpClient(new PackageDownloadHandler(async cancellationToken =>
            {
                if (++attempts == 1)
                {
                    await Task.Delay(TimeSpan.FromSeconds(6), cancellationToken);
                }
                cancellationToken.ThrowIfCancellationRequested();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            }));
            var client = new NPMClient("https://registry.example", httpClient);
            var fs = new MockFileSystem();
            fs.AddDirectory("/tmp");

            var result = await client.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9",
                fs.FileInfo.New("/tmp/package.tgz"));

            attempts.Should().Be(2);
            fs.File.ReadAllBytes(result.FullName).Should().Equal([1, 2, 3]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", previousTimeout);
        }
    }

    [Fact]
    public async Task DownloadPackage_MetadataTimeout_ReportsPackageAndEffectiveLimit()
    {
        Setup();
        var previousTimeout = Environment.GetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS");
        Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", "1");
        try
        {
            var handler = new Mock<HttpMessageHandler>();
            handler.Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(),
                    ItExpr.IsAny<CancellationToken>())
                .Returns(async (HttpRequestMessage _, CancellationToken token) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                });
            using var httpClient = new HttpClient(handler.Object);
            var npmClient = new NPMClient("https://registry.example", httpClient);
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                ["/tmp/.gitkeep"] = new MockFileData("")
            });

            Func<Task> download = () => npmClient.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9",
                fileSystem.FileInfo.New("/tmp/package.tgz"));

            var exception = await download.Should().ThrowAsync<CliException>();
            exception.Which.Message.Should().Contain("Cmf.ConnectIoT.Repository").And.Contain("10.2.9")
                .And.Contain("1 second");
            handler.Protected().Verify("SendAsync", Times.Exactly(3), ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", previousTimeout);
        }
    }

    [Fact]
    public async Task FindPackage_MetadataTimeout_ReportsPackageInsteadOfMissingIt()
    {
        Setup();
        var previousTimeout = Environment.GetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS");
        Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", "1");
        try
        {
            var handler = new Mock<HttpMessageHandler>();
            handler.Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(),
                    ItExpr.IsAny<CancellationToken>())
                .Returns(async (HttpRequestMessage _, CancellationToken token) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                });
            using var httpClient = new HttpClient(handler.Object);
            var npmClient = new NPMClient("https://registry.example", httpClient);
            var repository = new NPMRepositoryClient("https://registry.example", new MockFileSystem(), npmClient);
            var locator = new RepositoryLocator([repository]);

            Func<Task> find = () => locator.FindPackage("Cmf.ConnectIoT.Repository", "10.2.9");

            var exception = await find.Should().ThrowAsync<CliException>();
            exception.Which.Message.Should().Contain("Cmf.ConnectIoT.Repository").And.Contain("10.2.9")
                .And.Contain("1 second");
            handler.Protected().Verify("SendAsync", Times.Exactly(3), ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", previousTimeout);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    [InlineData(HttpStatusCode.BadGateway, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.GatewayTimeout, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task DownloadPackage_TransientHttpFailure_Retries(HttpStatusCode status, bool metadata)
    {
        Setup();
        var metadataAttempts = 0;
        var tarballAttempts = 0;
        using var httpClient = new HttpClient(new PackageDownloadHandler(
            _ => Task.FromResult(new HttpResponseMessage(!metadata && ++tarballAttempts == 1 ? status : HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3])
            }),
            _ => Task.FromResult(metadata && ++metadataAttempts == 1
                ? new HttpResponseMessage(status)
                : PackageMetadataResponse())));
        var client = new NPMClient("https://registry.example", httpClient);
        var fs = new MockFileSystem();
        fs.AddDirectory("/tmp");

        var result = await client.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9",
            fs.FileInfo.New("/tmp/package.tgz"));

        fs.File.ReadAllBytes(result.FullName).Should().Equal([1, 2, 3]);
        (metadata ? metadataAttempts : tarballAttempts).Should().Be(2);
    }

    [Theory]
    [InlineData("manifest")]
    [InlineData("metadata")]
    [InlineData("archive")]
    public async Task PackageDownload_RetryAfter_WaitsBeforeRetrying(string requestKind)
    {
        Setup();
        var attempts = 0;
        var stopwatch = new Stopwatch();
        TimeSpan? elapsedBeforeRetry = null;
        Task<HttpResponseMessage> Respond(CancellationToken _)
        {
            if (++attempts == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.TryAddWithoutValidation("Retry-After", "2");
                stopwatch.Start();
                return Task.FromResult(response);
            }

            elapsedBeforeRetry = stopwatch.Elapsed;
            return Task.FromResult(requestKind == "archive"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) }
                : PackageMetadataResponse());
        }

        using var httpClient = new HttpClient(new PackageDownloadHandler(
            requestKind == "archive"
                ? Respond
                : _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([1, 2, 3])
                }),
            requestKind != "archive" ? Respond : null));
        var client = new NPMClient("https://registry.example", httpClient);

        if (requestKind == "manifest")
        {
            (await client.FetchPackageVersion("Cmf.ConnectIoT.Repository", "10.2.9")).Should().NotBeNull();
        }
        else
        {
            var fs = new MockFileSystem();
            fs.AddDirectory("/tmp");
            var result = await client.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9",
                fs.FileInfo.New("/tmp/package.tgz"));
            fs.File.ReadAllBytes(result.FullName).Should().Equal([1, 2, 3]);
        }

        attempts.Should().Be(2);
        elapsedBeforeRetry.Should().NotBeNull();
        elapsedBeforeRetry.Value.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(1900));
    }

    [Theory]
    [InlineData("30", 30)]
    [InlineData("120", 60)]
    [InlineData("2147483647", 60)]
    [InlineData("0", 0)]
    [InlineData("Thu, 10 Dec 2026 12:00:30 GMT", 30)]
    [InlineData("Thu, 10 Dec 2026 12:02:00 GMT", 60)]
    [InlineData("Thu, 10 Dec 2026 11:59:00 GMT", null)]
    [InlineData(null, null)]
    [InlineData("invalid", null)]
    [InlineData("-1", null)]
    public void RetryAfterDelay_ParsesAndCapsServerDelay(string header, int? expectedSeconds)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        if (header != null)
        {
            response.Headers.TryAddWithoutValidation("Retry-After", header);
        }
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        TimeSpan? expected = expectedSeconds.HasValue ? TimeSpan.FromSeconds(expectedSeconds.Value) : null;

        NPMClient.GetRetryAfterDelay(response, now).Should().Be(expected);
    }

    [Fact]
    public async Task DownloadPackage_RetryAfter_StopsAfterThreeAttemptsAndPreservesCause()
    {
        Setup();
        var attempts = 0;
        using var httpClient = new HttpClient(new PackageDownloadHandler(_ =>
        {
            attempts++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("Retry-After", "0");
            return Task.FromResult(response);
        }));
        var client = new NPMClient("https://registry.example", httpClient);
        var output = new MockFileSystem().FileInfo.New("/tmp/package.tgz");

        Func<Task> download = () => client.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9", output);

        var exception = await download.Should().ThrowAsync<HttpRequestException>();
        exception.Which.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        exception.Which.InnerException.Should().BeOfType<HttpRequestException>()
            .Which.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        attempts.Should().Be(3);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.NotFound, true)]
    public async Task DownloadPackage_PermanentHttpFailure_DoesNotRetry(HttpStatusCode status, bool metadata)
    {
        Setup();
        var attempts = 0;
        Task<HttpResponseMessage> Fail(CancellationToken _)
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(status));
        }
        using var httpClient = new HttpClient(new PackageDownloadHandler(Fail, metadata ? Fail : null));
        var client = new NPMClient("https://registry.example", httpClient);
        var output = new MockFileSystem().FileInfo.New("/tmp/package.tgz");

        if (metadata)
        {
            (await client.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9", output)).Should().BeNull();
        }
        else
        {
            Func<Task> download = () => client.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9", output);
            var exception = await download.Should().ThrowAsync<HttpRequestException>();
            exception.Which.StatusCode.Should().Be(status);
        }

        attempts.Should().Be(1);
        output.Exists.Should().BeFalse();
    }

    [Fact]
    public async Task DownloadPackage_ConnectionFailure_StopsAfterThreeAttemptsAndPreservesCause()
    {
        Setup();
        var failure = new HttpRequestException("Connection reset by peer");
        var attempts = 0;
        using var httpClient = new HttpClient(new PackageDownloadHandler(_ =>
        {
            attempts++;
            throw failure;
        }));
        var client = new NPMClient("https://registry.example", httpClient);
        var output = new MockFileSystem().FileInfo.New("/tmp/package.tgz");

        Func<Task> download = () => client.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9", output);

        var exception = await download.Should().ThrowAsync<HttpRequestException>();
        exception.Which.Should().BeSameAs(failure);
        attempts.Should().Be(3);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("http")]
    [InlineData("socket")]
    public async Task DownloadPackage_PartialStreamFailure_RestartsAndTruncatesOutput(string failureKind)
    {
        Setup();
        var attempts = 0;
        Exception failure = failureKind switch
        {
            "timeout" => new OperationCanceledException(),
            "http" => new HttpIOException(HttpRequestError.ResponseEnded, "Connection closed"),
            _ => new IOException("Connection reset", new System.Net.Sockets.SocketException())
        };
        using var partialContent = new StreamContent(new PartialDownloadStream(failure));
        using var completedContent = new ByteArrayContent([1, 2, 3]);
        using var httpClient = new HttpClient(new PackageDownloadHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = ++attempts == 1 ? partialContent : completedContent
            })));
        var client = new NPMClient("https://registry.example", httpClient);
        var fs = new MockFileSystem();
        fs.AddFile("/tmp/package.tgz", new MockFileData(new byte[20]));

        var result = await client.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9",
            fs.FileInfo.New("/tmp/package.tgz"));

        attempts.Should().Be(2);
        fs.File.ReadAllBytes(result.FullName).Should().Equal([1, 2, 3]);
        Func<Task> readPartial = () => partialContent.ReadAsStreamAsync();
        Func<Task> readCompleted = () => completedContent.ReadAsStreamAsync();
        await readPartial.Should().ThrowAsync<ObjectDisposedException>();
        await readCompleted.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task DownloadPackage_LocalFileFailure_DoesNotRetry()
    {
        Setup();
        var attempts = 0;
        using var httpClient = new HttpClient(new PackageDownloadHandler(_ =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));
        var client = new NPMClient("https://registry.example", httpClient);
        var output = new Mock<IFileInfo>();
        var failure = new IOException("Disk full");
        output.Setup(file => file.Create()).Throws(failure);

        Func<Task> download = () => client.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9", output.Object);

        var exception = await download.Should().ThrowAsync<IOException>();
        exception.Which.Should().BeSameAs(failure);
        attempts.Should().Be(1);
    }

    [Theory]
    [InlineData("""{"versions":{}}""")]
    [InlineData("invalid json")]
    public async Task DownloadPackage_MissingVersionOrInvalidMetadata_DoesNotRetry(string metadata)
    {
        Setup();
        var attempts = 0;
        using var httpClient = new HttpClient(new PackageDownloadHandler(
            _ => throw new InvalidOperationException("No tarball request expected"),
            _ =>
            {
                attempts++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(metadata)
                });
            }));
        var client = new NPMClient("https://registry.example", httpClient);
        var output = new MockFileSystem().FileInfo.New("/tmp/package.tgz");

        if (metadata == """{"versions":{}}""")
        {
            (await client.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9", output)).Should().BeNull();
        }
        else
        {
            Func<Task> download = () => client.DownloadPackage("Cmf.ConnectIoT.Repository", "10.2.9", output);
            await download.Should().ThrowAsync<Newtonsoft.Json.JsonReaderException>();
        }

        attempts.Should().Be(1);
        output.Exists.Should().BeFalse();
    }

    [Fact]
    public async Task FetchPackageVersion_TransientMetadataFailure_Retries()
    {
        Setup();
        var attempts = 0;
        using var httpClient = new HttpClient(new PackageDownloadHandler(
            _ => throw new InvalidOperationException("No tarball request expected"),
            _ => Task.FromResult(++attempts == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : PackageMetadataResponse())));
        var client = new NPMClient("https://registry.example", httpClient);

        var result = await client.FetchPackageVersion("Cmf.ConnectIoT.Repository", "10.2.9");

        result.PackageId.Should().Be("Cmf.ConnectIoT.Repository");
        result.Version.Should().Be("10.2.9");
        attempts.Should().Be(2);
    }

    private sealed class PartialDownloadStream(Exception failure) : MemoryStream
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync(new byte[10], cancellationToken);
            throw failure;
        }
    }

    private static HttpResponseMessage PackageMetadataResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""
            {"versions":{"10.2.9":{"name":"Cmf.ConnectIoT.Repository","version":"10.2.9","keywords":["cmf-deployment-package"],"deployment":{"packageType":"Generic"},"dist":{"tarball":"https://registry.example/tarball"}}}}
            """, Encoding.UTF8, "application/json")
    };

    private sealed class PackageDownloadHandler(Func<CancellationToken, Task<HttpResponseMessage>> tarballResponse,
        Func<CancellationToken, Task<HttpResponseMessage>> metadataResponse = null)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/tarball")
            {
                return tarballResponse(cancellationToken);
            }

            return metadataResponse?.Invoke(cancellationToken) ?? Task.FromResult(PackageMetadataResponse());
        }
    }

    [Fact]
    public async Task ResolveDistTag_ReturnsExactVersionFromConfiguredRegistry()
    {
        Setup();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(request => request.RequestUri.ToString() == "https://registry.example/npm/@criticalmanufacturing/ngx-schematics"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"dist-tags\":{\"beta-1200\":\"12.0.0-beta.99\"}}", Encoding.UTF8, "application/json")
            });
        var client = new NPMClient("https://registry.example/npm/", new HttpClient(handler.Object));

        var result = await client.ResolveDistTag("@criticalmanufacturing/ngx-schematics", "beta-1200");

        result.Should().Be("12.0.0-beta.99");
        handler.VerifyAll();
    }

    [Theory]
    [InlineData("{\"dist-tags\":{}}")]
    [InlineData("{}")]
    [InlineData("{\"dist-tags\":{\"beta-1200\":\"\"}}")]
    public async Task ResolveDistTag_MissingTag_Throws(string responseBody)
    {
        Setup();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            });
        var client = new NPMClient("https://registry.example", new HttpClient(handler.Object));

        Func<Task> resolve = () => client.ResolveDistTag("@criticalmanufacturing/ngx-schematics", "beta-1200");

        await resolve.Should().ThrowAsync<CliException>().WithMessage("*beta-1200*ngx-schematics*");
    }

    [Fact]
    public async Task ResolveDistTag_RegistryError_Throws()
    {
        Setup();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized));
        var client = new NPMClient("https://registry.example", new HttpClient(handler.Object));

        Func<Task> resolve = () => client.ResolveDistTag("@criticalmanufacturing/ngx-schematics", "beta-1200");

        await resolve.Should().ThrowAsync<HttpRequestException>();
    }

    protected void Setup(bool? streaming = false)
    {
        var repositoryAuthStoreMock = new Mock<IRepositoryAuthStore>();
        repositoryAuthStoreMock.Setup(x => x.GetOrLoad()).Returns(Task.FromResult(new CmfAuthFile()));

        var features = new Mock<IFeaturesService>();
        features.SetupGet(x => x.UseStreamingPublish).Returns(streaming ?? true);
        IFeaturesService featureService = streaming.HasValue
            ? features.Object
            : new FeaturesService("cmf_cli_test_upload");

        ExecutionContext.ServiceProvider = (new ServiceCollection())
            .AddSingleton<IVersionService, MockVersionService>()
            .AddSingleton(repositoryAuthStoreMock.Object)
            .AddSingleton(featureService)
            .BuildServiceProvider();
    }

    [Fact]
    public async Task FindPackage()
    {
        Setup();

        var httpClient = new HttpClient();

        var npmClient = new NPMClient(client: httpClient);

        var pkgNames = await npmClient.SearchPackages("@criticalmanufacturing/cli");

        pkgNames.Should().Contain("@criticalmanufacturing/cli");
    }
    
    [Fact]
    public async Task GetPackageVersion()
    {
        Setup();

        var httpClient = new HttpClient();

        var npmClient = new NPMClient(client: httpClient);

        var pkgInfo = await npmClient.FetchPackageInfo("@criticalmanufacturing/cli", "5.1.0");

        pkgInfo.Name.Should().Be("@criticalmanufacturing/cli");
        pkgInfo.Version.Should().Be("5.1.0");
        pkgInfo.Dist.Tarball.Should().NotBeEmpty();
    }

    [Fact]
    public async Task DownloadPackage()
    {
        Setup();

        var httpClient = new HttpClient();
        var npmClient = new NPMClient(client: httpClient);
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>()
        {
            { "/tmp/.gitkeep", new MockFileData("")} // ensure output directory exists
        });
        // var fs = new FileSystem();
        var output = fs.FileInfo.New("/tmp/cli@5.1.0.tgz");
        var outputFile = await npmClient.DownloadPackage("@criticalmanufacturing/cli", "5.1.0", output);
        
        outputFile.Should().NotBeNull();
        outputFile.Exists.Should().BeTrue();
        outputFile.Length.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task PublishPackage()
    {
        var repositoryAuthStoreMock = new Mock<IRepositoryAuthStore>();
        repositoryAuthStoreMock.Setup(x => x.GetOrLoad()).Returns(Task.FromResult(new CmfAuthFile()));

        ExecutionContext.ServiceProvider = (new ServiceCollection())
            .AddSingleton<IVersionService, MockVersionService>()
            .AddSingleton(repositoryAuthStoreMock.Object)
            .BuildServiceProvider();

        var feed = "https://example.repo/";
        var packageId = "Cmf.Custom.Baseline.TarExample";
        var version = "3.2.1";
        
        // Mock HttpMessageHandler to intercept the HttpClient request
        var mockHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        
        // Setup the protected method SendAsync
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req => req.RequestUri.AbsoluteUri == $"{feed}{packageId}".ToLowerInvariant() && req.Content.Headers.GetValues("content-type").FirstOrDefault() == "application/json"),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"success\"}", Encoding.UTF8, "application/json")
            });

        // Create HttpClient with the mocked handler
        var client = new HttpClient(mockHandler.Object)
        {
            BaseAddress = new Uri(feed.TrimEnd('/'))
        };
        
        var npmClient = new NPMClient(baseUrl: feed, client: client);

        
        var repo = OperatingSystem.IsWindows() ? "\\\\share\\dir" : "/repoDir";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            { $"{repo}/{packageId}.{version}.tgz", new DFTGZPackageBuilder().CreateEntry("manifest.xml",
                $"""
                 <?xml version="1.0" encoding="utf-8"?>
                                     <deploymentPackage>
                                       <packageId>{packageId}</packageId>
                                       <version>{version}</version>
                                       <dependencies>
                                         <dependency id="Inner.Package" version="0.0.1" mandatory="true" isMissing="true" />
                                       </dependencies>
                                     </deploymentPackage>
                 """).ToMockFileData() }
        });
        var pkg = fileSystem.FileInfo.New($"{repo}/{packageId}.{version}.tgz");
        pkg.Exists.Should().BeTrue();
        await npmClient.PublishPackage(pkg);
        
        // Verify that the mocked handler was called as expected
        mockHandler.Protected().Verify(
            "SendAsync",
            Times.Once(), // Ensure it was called once
            ItExpr.Is<HttpRequestMessage>(req => req.RequestUri.ToString() == $"{feed}{packageId}".ToLowerInvariant()),
            ItExpr.IsAny<CancellationToken>()
        );
    }

    protected void SetupCredentials(ICredential credentials, out NPMClient npmClient, out Mock<HttpMessageHandler> mockHandler)
    {
        string baseUrl = "https://example.repo/";

        var repositoryAuthStoreMock = new Mock<IRepositoryAuthStore>();
        repositoryAuthStoreMock.Setup(x => x.GetOrLoad()).Returns(Task.FromResult(new CmfAuthFile()));
        repositoryAuthStoreMock.Setup(x => x.GetCredentialsFor<NPMRepositoryCredentials>(It.IsAny<CmfAuthFile>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns(credentials);

        ExecutionContext.ServiceProvider = (new ServiceCollection())
            .AddSingleton<IVersionService, MockVersionService>()
            .AddSingleton(repositoryAuthStoreMock.Object)
            .BuildServiceProvider();

        mockHandler = new Mock<HttpMessageHandler>();
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""
                 {
                     "dist-tags": {
                        "latest": "0.0.1"
                     }
                 }
                 """, Encoding.UTF8, "application/json")
            });

        npmClient = new NPMClient(baseUrl, new HttpClient(mockHandler.Object));
    }

    [Fact]
    public async Task Authentication_BasicCredentials()
    {
        // Arrange
        SetupCredentials(new BasicCredential { Username = "user", Password = "password" },
            out var npmClient,
            out var mockHandler);

        // Act
        var pkg = await npmClient.GetLatestVersion();

        // Assert
        mockHandler.Protected().Verify(
            "SendAsync",
            Times.Once(),
            ItExpr.Is<HttpRequestMessage>(req => req.Headers != null &&
                                                 req.Headers.Authorization != null &&
                                                 req.Headers.Authorization.Scheme == "Basic" &&
                                                 req.Headers.Authorization.Parameter == Convert.ToBase64String(Encoding.UTF8.GetBytes("user:password"))),
            ItExpr.IsAny<CancellationToken>()
        );
    }

    [Fact]
    public async Task Authentication_BearerCredentials()
    {
        // Arrange
        SetupCredentials(new BearerCredential { Token = "A.B.C" },
            out var npmClient,
            out var mockHandler);

        // Act
        var pkg = await npmClient.GetLatestVersion();

        // Assert
        mockHandler.Protected().Verify(
            "SendAsync",
            Times.Once(),
            ItExpr.Is<HttpRequestMessage>(req => req.Headers != null &&
                                                 req.Headers.Authorization != null &&
                                                 req.Headers.Authorization.Scheme == "Bearer" &&
                                                 req.Headers.Authorization.Parameter == "A.B.C"),
            ItExpr.IsAny<CancellationToken>()
        );
    }

    [Fact]
    public async Task Authentication_NoCredentials()
    {
        // Arrange
        SetupCredentials(credentials: null,
            out var npmClient,
            out var mockHandler);

        // Act
        var pkg = await npmClient.GetLatestVersion();

        // Assert
        mockHandler.Protected().Verify(
            "SendAsync",
            Times.Once(),
            ItExpr.Is<HttpRequestMessage>(req => req.Headers != null &&
                                                 req.Headers.Authorization == null),
            ItExpr.IsAny<CancellationToken>()
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(null)]
    public async Task Upload_SendsCompletePayloadAndDisposesContent(bool? streaming)
    {
        Setup(streaming);
        var package = CreatePublishPackage();
        var bytes = package.FileSystem.File.ReadAllBytes(package.FullName);
        using var handler = new UploadHandler();
        using var httpClient = new HttpClient(handler);
        var client = new NPMClient("https://registry.example", httpClient);

        // Reuse the client just as publishing a directory of packages does.
        await client.PublishPackage(package);
        await client.PublishPackage(package);

        handler.RequestCount.Should().Be(2);
        if (!streaming.HasValue)
        {
            handler.Content.Should().NotBeOfType<StringContent>("publishing streams by default");
        }
        var body = JObject.Parse(handler.Payload);
        var attachment = body["_attachments"]["cmf.custom.test-1.0.0.tgz"];
        Convert.FromBase64String(attachment["data"].Value<string>()).Should().Equal(bytes);
        attachment["length"].Value<long>().Should().Be(bytes.Length);
        body["versions"]["1.0.0"]["dist"]["integrity"].Value<string>()
            .Should().Be("sha512-" + Convert.ToBase64String(SHA512.HashData(bytes)));
        handler.ContentLength.Should().Be(System.Text.Encoding.UTF8.GetByteCount(handler.Payload));
        Func<Task> readDisposedContent = () => handler.Content.ReadAsStringAsync();
        await readDisposedContent.Should().ThrowAsync<ObjectDisposedException>();
        Func<Task> readDisposedResponse = () => handler.Response.Content.ReadAsStringAsync();
        await readDisposedResponse.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task PublishPackage_AfterVersionCheck_AllowsResponseAfterConfiguredLimit()
    {
        Setup();
        var previousTimeout = Environment.GetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS");
        Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", "1");
        try
        {
            var handler = new Mock<HttpMessageHandler>();
            handler.Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(),
                    ItExpr.IsAny<CancellationToken>())
                .Returns(async (HttpRequestMessage request, CancellationToken token) =>
                {
                    if (request.Method == HttpMethod.Put)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(1200), token);
                        return new HttpResponseMessage(HttpStatusCode.OK);
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"dist-tags\":{\"latest\":\"6.0.1\"}}")
                    };
                });
            using var httpClient = new HttpClient(handler.Object);
            var npmClient = new NPMClient("https://registry.example", httpClient);

            await npmClient.GetLatestVersion();
            await npmClient.PublishPackage(CreatePublishPackage());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS", previousTimeout);
        }
    }

    [Theory]
    [InlineData(false, "", true)]
    [InlineData(true, "", true)]
    [InlineData(false, "package/", true)]
    [InlineData(true, "package/", true)]
    [InlineData(false, "", false)]
    [InlineData(true, "", false)]
    [InlineData(false, "package/", false)]
    [InlineData(true, "package/", false)]
    public async Task Upload_PreservesExistingPackageJson(bool streaming, string prefix, bool includeXml)
    {
        Setup(streaming);
        var manifest = CreateDeploymentManifest(includeXml ? "ClickHouseRole" : "Generic");
        using var builder = new DFTGZPackageBuilder();
        // A nested dependency's package.json must never become the publication manifest.
        builder.CreateEntry("package/node_modules/dependency/package.json", "{} ");
        if (includeXml)
        {
            builder.CreateEntry(prefix + "manifest.xml", """
                <deploymentPackage>
                  <packageId>Cmf.Custom.Test</packageId><version>1.0.0</version>
                  <steps><step type="ClickHouseRole" roleKey="ANALYTICS_READ" /></steps>
                </deploymentPackage>
                """);
        }
        builder.CreateEntry(prefix + "package.json", manifest.ToString());
        var fs = new MockFileSystem();
        fs.AddFile("/repo/test.tgz", builder.ToMockFileData());
        var package = fs.FileInfo.New("/repo/test.tgz");
        var bytes = fs.File.ReadAllBytes(package.FullName);
        using var handler = new UploadHandler();
        using var httpClient = new HttpClient(handler);
        var client = new NPMClient("https://registry.example", httpClient);

        await client.PublishPackage(package);

        AssertPublishedManifest(handler, manifest, bytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upload_ZipConversionPreservesExistingPackageJson(bool streaming)
    {
        Setup(streaming);
        var manifest = CreateDeploymentManifest("ClickHouseRole");
        using var builder = new DFPackageBuilder();
        var data = builder.CreateManifest("Cmf.Custom.Test", "1.0.0")
            .CreateEntry("package.json", manifest.ToString()).ToMockFileData();
        var fs = new MockFileSystem();
        fs.AddFile("/repo/test.zip", data);
        var source = new ArchiveRepositoryClient("/repo/test.zip", fs);
        var package = await source.Find("Cmf.Custom.Test", "1.0.0");
        using var handler = new UploadHandler();
        using var httpClient = new HttpClient(handler);
        var repository = new NPMRepositoryClient("https://registry.example", fs,
            new NPMClient("https://registry.example", httpClient));

        await repository.Put(package);

        var bytes = fs.File.ReadAllBytes("/repo/test.tgz");
        AssertPublishedManifest(handler, manifest, bytes);
        using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var tar = new System.Formats.Tar.TarReader(gzip);
        while (tar.GetNextEntry() is { } entry)
        {
            if (entry.Name == "package/package.json")
            {
                using var reader = new StreamReader(entry.DataStream);
                JToken.DeepEquals(JObject.Parse(reader.ReadToEnd()), manifest).Should().BeTrue();
                return;
            }
        }
        Assert.Fail("The converted archive must retain package/package.json.");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Upload_PreservesSelectedIdentityAndOriginalPackageId(bool streaming, bool hasOriginalId)
    {
        Setup(streaming);
        var manifest = CreateDeploymentManifest("ClickHouseRole");
        manifest["name"] = "Cmf.Json.Identity";
        manifest["version"] = "2.0.0";
        if (!hasOriginalId)
        {
            manifest.Remove("_originalPackageId");
        }
        using var builder = new DFTGZPackageBuilder();
        var fs = new MockFileSystem();
        fs.AddFile("/repo/test.tgz", builder.CreateManifest("Cmf.Custom.Test", "1.0.0")
            .CreateEntry("package.json", manifest.ToString()).ToMockFileData());
        var package = fs.FileInfo.New("/repo/test.tgz");
        using var handler = new UploadHandler();
        using var httpClient = new HttpClient(handler);
        var client = new NPMClient("https://registry.example", httpClient);

        await client.PublishPackage(package);

        manifest["_originalPackageId"] ??= manifest["name"]?.DeepClone();
        manifest["name"] = "cmf.custom.test";
        manifest["version"] = "1.0.0";
        AssertPublishedManifest(handler, manifest, fs.File.ReadAllBytes(package.FullName));
        var body = JObject.Parse(handler.Payload);
        body["dist-tags"]["latest"].Value<string>().Should().Be("1.0.0");
        body["versions"]["1.0.0"]["_id"].Value<string>().Should().Be("cmf.custom.test@1.0.0");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upload_InvalidPackageJsonDoesNotFallBackToXml(bool streaming)
    {
        Setup(streaming);
        using var builder = new DFTGZPackageBuilder();
        var fs = new MockFileSystem();
        fs.AddFile("/repo/test.tgz", builder.CreateManifest("Cmf.Custom.Test", "1.0.0")
            .CreateEntry("package.json", "invalid json").ToMockFileData());
        using var handler = new UploadHandler();
        using var httpClient = new HttpClient(handler);
        var client = new NPMClient("https://registry.example", httpClient);

        Func<Task> publish = () => client.PublishPackage(fs.FileInfo.New("/repo/test.tgz"));

        await publish.Should().ThrowAsync<Newtonsoft.Json.JsonReaderException>();
        handler.RequestCount.Should().Be(0);
    }

    private static JObject CreateDeploymentManifest(string stepType) => JObject.Parse($$$"""
        {
          "name": "cmf.custom.test",
          "version": "1.0.0",
          "description": "Converted by EnvManager",
          "keywords": ["cmf-deployment-package"],
          "_originalPackageId": "Cmf.Custom.Test",
          "customMetadata": {"preserve": true},
          "dependencies": {"inner.package": "npm:other.package@2.0.0"},
          "mandatoryDependencies": {"inner.package": "npm:other.package@2.0.0"},
          "conditionalDependencies": {"inner.package": "npm:other.package@2.0.0"},
          "deployment": {
            "manifestVersion": 1,
            "packageType": "ClickhouseDatabase",
            "steps": [{
              "type": "{{{stepType}}}",
              "roleKey": "ANALYTICS_READ",
              "replaceTokens": "true",
              "elements": [{"clickHouseGrant": {"permissions": "SELECT"}}]
            }]
          }
        }
        """);

    private static void AssertPublishedManifest(UploadHandler handler, JObject expected, byte[] archive)
    {
        var body = JObject.Parse(handler.Payload);
        var published = (JObject)body["versions"]["1.0.0"];
        published["_cliVersion"].Value<string>().Should().NotBeNullOrEmpty();
        published["dist"]["integrity"].Value<string>()
            .Should().Be("sha512-" + Convert.ToBase64String(SHA512.HashData(archive)));
        published.Remove("_id");
        published.Remove("_cliVersion");
        published.Remove("_integrity");
        published.Remove("dist");
        JToken.DeepEquals(published, expected).Should().BeTrue(
            "registry metadata must preserve the JSON manifest without typed step conversion");
        Convert.FromBase64String(body["_attachments"]["cmf.custom.test-1.0.0.tgz"]["data"].Value<string>())
            .Should().Equal(archive);
        handler.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task Upload_StreamsByDefaultWhenFeaturesServiceIsUnavailable()
    {
        Setup();
        var package = CreatePublishPackage();
        using var handler = new UploadHandler();
        using var httpClient = new HttpClient(handler);
        var client = new NPMClient("https://registry.example", httpClient);
        var previousServiceProvider = ExecutionContext.ServiceProvider;
        using var serviceProvider = new ServiceCollection()
            .AddSingleton<IVersionService, MockVersionService>()
            .BuildServiceProvider();
        ExecutionContext.ServiceProvider = serviceProvider;
        try
        {
            await client.PublishPackage(package);

            handler.Content.Should().BeOfType<StreamContent>();
            var attachment = JObject.Parse(handler.Payload)["_attachments"]["cmf.custom.test-1.0.0.tgz"];
            Convert.FromBase64String(attachment["data"].Value<string>())
                .Should().Equal(package.FileSystem.File.ReadAllBytes(package.FullName));
        }
        finally
        {
            ExecutionContext.ServiceProvider = previousServiceProvider;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UploadFailure_PreservesUnderlyingExceptionAndDisposesContent(bool streaming)
    {
        Setup(streaming);
        var rootCause = new IOException("Connection reset by peer");
        var failure = new HttpRequestException("Error while copying content to a stream.", rootCause);
        using var handler = new UploadHandler { Failure = failure };
        using var httpClient = new HttpClient(handler);
        var client = new NPMClient("https://registry.example", httpClient);

        Func<Task> publish = () => client.PublishPackage(CreatePublishPackage());

        var exception = await publish.Should().ThrowAsync<CliException>()
            .WithMessage("*Cmf.Custom.Test*Connection reset by peer*");
        exception.Which.InnerException.Should().BeSameAs(failure);
        Func<Task> readDisposedContent = () => handler.Content.ReadAsStringAsync();
        await readDisposedContent.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Theory]
    [Trait("TestCategory", "LongRunning")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upload_ZipWithBackupLargerThanTwoGiB_StreamsConversionManifestAndUpload(bool includeXml)
    {
        Setup(streaming: null);
        var fs = new FileSystem();
        var directory = fs.Directory.CreateTempSubdirectory("cmf-large-publish-");
        try
        {
            var zipFile = fs.FileInfo.New(fs.Path.Combine(directory.FullName, "backup.zip"));
            using (var archive = new ZipArchive(zipFile.Create(), ZipArchiveMode.Create))
            {
                using (var backup = archive.CreateEntry("online.bak", CompressionLevel.Fastest).Open())
                {
                    var buffer = new byte[128 * 1024];
                    for (long remaining = (long)int.MaxValue + 1; remaining > 0;)
                    {
                        var count = (int)Math.Min(buffer.Length, remaining);
                        backup.Write(buffer, 0, count);
                        remaining -= count;
                    }
                }
                // Put the manifests after the large entry so discovery must stream past it.
                using (var writer = new StreamWriter(archive.CreateEntry("package.json").Open()))
                {
                    writer.Write("""{"name":"Cmf.Custom.Json","version":"1.0.0","keywords":["cmf-deployment-package"],"deployment":{"packageType":"Generic"}}""");
                }
                if (includeXml)
                {
                    using var writer = new StreamWriter(archive.CreateEntry("manifest.xml").Open());
                    writer.Write("<deploymentPackage><packageId>Cmf.Custom.Xml</packageId><version>1.0.0</version></deploymentPackage>");
                }
            }
            var source = new ArchiveRepositoryClient(zipFile.FullName, fs);
            var packageId = includeXml ? "Cmf.Custom.Xml" : "Cmf.Custom.Json";
            var package = await source.Find(packageId, "1.0.0");
            using var handler = new DiscardingUploadHandler();
            using var httpClient = new HttpClient(handler);
            var repository = new NPMRepositoryClient("https://registry.example", fs,
                new NPMClient("https://registry.example", httpClient));

            await repository.Put(package);

            handler.RequestUri.AbsoluteUri.Should().Be("https://registry.example/" + packageId.ToLowerInvariant());
            handler.Transferred.Should().Be(handler.ContentLength);
            var tgzFile = fs.FileInfo.New(fs.Path.ChangeExtension(zipFile.FullName, "tgz"));
            handler.Transferred.Should().BeGreaterThan(4 * ((tgzFile.Length + 2) / 3));
            using var gzip = new GZipStream(tgzFile.OpenRead(), CompressionMode.Decompress);
            using var tar = new System.Formats.Tar.TarReader(gzip);
            var backupEntry = tar.GetNextEntry();
            backupEntry.Name.Should().Be("package/online.bak");
            backupEntry.Length.Should().Be((long)int.MaxValue + 1);
            tar.GetNextEntry().Name.Should().Be("package/package.json");
            if (includeXml)
            {
                tar.GetNextEntry().Name.Should().Be("package/manifest.xml");
            }
            tar.GetNextEntry().Should().BeNull();
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static System.IO.Abstractions.IFileInfo CreatePublishPackage()
    {
        using var builder = new DFTGZPackageBuilder();
        var data = builder.CreateManifest("Cmf.Custom.Test", "1.0.0")
            .CreateEntry("content.txt", new string('a', 100000)).ToMockFileData();
        var fs = new MockFileSystem();
        fs.AddFile("/repo/test.tgz", data);
        return fs.FileInfo.New("/repo/test.tgz");
    }

    private sealed class DiscardingUploadHandler : HttpMessageHandler
    {
        public Uri RequestUri { get; private set; }
        public long? ContentLength { get; private set; }
        public long Transferred { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Content.Should().BeOfType<StreamContent>();
            RequestUri = request.RequestUri;
            ContentLength = request.Content.Headers.ContentLength;
            using var stream = await request.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[128 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                Transferred += read;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private sealed class UploadHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public string Payload { get; private set; }
        public long? ContentLength { get; private set; }
        public HttpContent Content { get; private set; }
        public HttpResponseMessage Response { get; private set; }
        public Exception Failure { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            Content = request.Content;
            ContentLength = Content.Headers.ContentLength;
            // Unlike a handler that just returns OK, consume the actual upload stream.
            using var output = new MemoryStream();
            await Content.CopyToAsync(output, cancellationToken);
            Payload = System.Text.Encoding.UTF8.GetString(output.ToArray());
            if (Failure != null)
            {
                throw Failure;
            }
            Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            return Response;
        }
    }
}
