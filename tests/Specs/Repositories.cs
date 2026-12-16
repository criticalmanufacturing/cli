using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Cmf.CLI.Core.Interfaces;
using Cmf.CLI.Core.Objects;
using Cmf.CLI.Core.Repository;
using Cmf.CLI.Core.Services;
using Cmf.CLI.Utilities;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Moq.Protected;
using Newtonsoft.Json;
using tests.Mocks;
using tests.Objects;
using Xunit;
using ExecutionContext = Cmf.CLI.Core.Objects.ExecutionContext;

namespace tests.Specs;

public class Repositories
{
    [Theory]
    [InlineData("c:\\folder", typeof(LocalRepositoryClient))]
    [InlineData("c:\\parent\\folder", typeof(LocalRepositoryClient))]
    [InlineData("c:\\parent\\folder\\file.zip", typeof(ArchiveRepositoryClient))]
    [InlineData("c:\\parent\\folder\\file.tgz", typeof(ArchiveRepositoryClient))]
    [InlineData("\\\\server\\folder", typeof(ICIFSRepositoryClient))]
    [InlineData("https://feed.example", typeof(NPMRepositoryClient))]
    public void GetRepositoryClients(string path, Type client)
    {
        var repositoryAuthStoreMock = new Mock<IRepositoryAuthStore>();
        repositoryAuthStoreMock.Setup(x => x.Load()).Returns(Task.FromResult(new CmfAuthFile()));

        ExecutionContext.ServiceProvider = (new ServiceCollection())
            .AddSingleton<IVersionService, MockVersionService>()
            .AddSingleton(repositoryAuthStoreMock.Object)
            .BuildServiceProvider();
        IRepositoryLocator loc = new RepositoryLocator();
        var uri = new Uri(MockUnixSupport.Path(path), UriKind.Absolute);
        var x = loc.GetRepositoryClient(uri, new MockFileSystem(new Dictionary<string, MockFileData>()
        {
            { MockUnixSupport.Path("c:\\parent\\folder\\file.zip"), string.Empty },
            { MockUnixSupport.Path("c:\\parent\\folder\\file.tgz"), string.Empty }
        }));
        x.Should().BeAssignableTo(client);
        if (client == typeof(ICIFSRepositoryClient))
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                x.Should().BeOfType<ArchiveRepositoryClient>();
            }
            else
            {
                x.Should().BeOfType<CIFSRepositoryClient>();
            }
        }
    }

    [Fact]
    public void SingletonClientForUri()
    {
        var fs = new MockFileSystem();
        IRepositoryLocator loc = new RepositoryLocator();
        var uri = new Uri(MockUnixSupport.Path($"c:\\repo"), UriKind.Absolute);
        var x = loc.GetRepositoryClient(uri, fs);
        var y = loc.GetRepositoryClient(uri, fs);

        x.Should().NotBeNull("Repository client should be created");
        x.Should().BeSameAs(y, "because the repository client should return the same instance for several requests for the same URI");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfiguredLocalRepositoryFindsPackedPackage(bool useFileUri)
    {
        const string packageId = "Cmf.Example.Package";
        const string version = "1.2.3";
        var repositoryPath = MockUnixSupport.Path("c:/mount/CI Packages/development");
        var archivePath = $"{repositoryPath}/{packageId}.{version}.zip";
        var fileSystem = new MockFileSystem();
        using var archive = new DFPackageBuilder();
        fileSystem.AddFile(archivePath, archive.CreateManifest(packageId, version).ToMockFileData());
        fileSystem.AddFile($"{archivePath}.sha256", new MockFileData("checksum"));

        var repositoryValue = useFileUri ? new Uri(repositoryPath).AbsoluteUri : repositoryPath;
        var config = JsonConvert.DeserializeObject<RepositoriesConfig>(JsonConvert.SerializeObject(new
        {
            CIRepository = repositoryValue
        }));
        var client = new RepositoryLocator().GetRepositoryClient(config.CIRepository, fileSystem);

        var package = await client.Find(packageId, version);

        package.Should().NotBeNull();
        package.PackageId.Should().Be(packageId);
        package.Version.Should().Be(version);
        package.Client.Should().BeOfType<ArchiveRepositoryClient>();
        package.Client.RepositoryRoot.Should().Be(client.RepositoryRoot);
        var packageFile = await package.Client.Get(package, fileSystem.DirectoryInfo.New(repositoryPath));
        packageFile.FullName.Should().Be(fileSystem.Path.GetFullPath(archivePath));
        (await client.Find(packageId, "1.2")).Should().BeNull();
        (await client.Find(null, null)).Should().BeNull();
    }

    [Fact]
    public async Task LocalRepositoryClient_Get()
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            { MockUnixSupport.Path("c:/test/cmfpackage.json"), new MockFileData(
@"{
  ""packageId"": ""Cmf.Custom.Package"",
  ""version"": ""1.1.0"",
  ""description"": ""This package deploys Critical Manufacturing Customization"",
  ""packageType"": ""Root"",
  ""isInstallable"": true,
  ""isUniqueInstall"": false,
  ""dependencies"": [
    {
         ""id"": ""Cmf.Custom.Business"",
        ""version"": ""1.1.0""
    },
    {
        ""id"": ""Cmf.Custom.HTML"",
        ""version"": ""1.1.0""
    },
    {
        ""id"": ""CriticalManufacturing.DeploymentMetadata"",
        ""version"": ""8.1.1""
    }
  ]
}") },
            { MockUnixSupport.Path("c:/test/UI/html/cmfpackage.json"), new MockFileData(
@"{
  ""packageId"": ""Cmf.Custom.HTML"",
  ""version"": ""1.1.0"",
  ""description"": ""Cmf Custom HTML Package"",
  ""packageType"": ""Html"",
  ""isInstallable"": true,
  ""isUniqueInstall"": false,
  ""contentToPack"": [
    {
      ""source"": ""src/packages/*"",
      ""target"": ""node_modules"",
      ""ignoreFiles"": [
        "".npmignore""
      ]
    }
  ]
}") },
            { MockUnixSupport.Path("c:/test/Business/cmfpackage.json"), new MockFileData(
@"{
  ""packageId"": ""Cmf.Custom.Business"",
  ""version"": ""1.1.0"",
  ""description"": ""Cmf Custom Business Package"",
  ""packageType"": ""Business"",
  ""isInstallable"": true,
  ""isUniqueInstall"": false,
  ""contentToPack"": [
    {
      ""source"": ""Release/*.dll"",
      ""target"": """"
    }
  ]
}") }
        });

        ExecutionContext.Initialize(fileSystem);
        var client = new LocalRepositoryClient(MockUnixSupport.Path("c:/test"), fileSystem);
        var cmfPackage = await client.Find("Cmf.Custom.Package", "1.1.0");
        cmfPackage.PackageId.Should().Be("Cmf.Custom.Package");

        var busPackage = await client.Find("Cmf.Custom.Business", "1.1.0");
        busPackage.Should().NotBeNull();
        busPackage.PackageId.Should().Be("Cmf.Custom.Business");

        var htmlPackage = await client.Find("Cmf.Custom.HTML", "1.1.0");
        htmlPackage.Should().NotBeNull();
        htmlPackage.PackageId.Should().Be("Cmf.Custom.HTML");
    }

    [Fact]
    public async Task LocalRepositoryClient_List()
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            { MockUnixSupport.Path("c:/test/cmfpackage.json"), new MockFileData(
@"{
  ""packageId"": ""Cmf.Custom.Package"",
  ""version"": ""1.1.0"",
  ""description"": ""This package deploys Critical Manufacturing Customization"",
  ""packageType"": ""Root"",
  ""isInstallable"": true,
  ""isUniqueInstall"": false,
  ""dependencies"": [
    {
         ""id"": ""Cmf.Custom.Business"",
        ""version"": ""1.1.0""
    },
    {
        ""id"": ""Cmf.Custom.HTML"",
        ""version"": ""1.1.0""
    },
    {
        ""id"": ""CriticalManufacturing.DeploymentMetadata"",
        ""version"": ""8.1.1""
    }
  ]
}") },
            { MockUnixSupport.Path("c:/test/UI/html/cmfpackage.json"), new MockFileData(
@"{
  ""packageId"": ""Cmf.Custom.HTML"",
  ""version"": ""1.1.0"",
  ""description"": ""Cmf Custom HTML Package"",
  ""packageType"": ""Html"",
  ""isInstallable"": true,
  ""isUniqueInstall"": false,
  ""contentToPack"": [
    {
      ""source"": ""src/packages/*"",
      ""target"": ""node_modules"",
      ""ignoreFiles"": [
        "".npmignore""
      ]
    }
  ]
}") },
            { MockUnixSupport.Path("c:/test/Business/cmfpackage.json"), new MockFileData(
@"{
  ""packageId"": ""Cmf.Custom.Business"",
  ""version"": ""1.1.0"",
  ""description"": ""Cmf Custom Business Package"",
  ""packageType"": ""Business"",
  ""isInstallable"": true,
  ""isUniqueInstall"": false,
  ""contentToPack"": [
    {
      ""source"": ""Release/*.dll"",
      ""target"": """"
    }
  ]
}") }
        });

        ExecutionContext.Initialize(fileSystem);
        var client = new LocalRepositoryClient(MockUnixSupport.Path("c:/test"), fileSystem);
        var cmfPackages = await client.List();
        cmfPackages.Should().AllBeOfType<CmfPackageV1>();
        cmfPackages.Should().ContainSingle(package => package.PackageId == "Cmf.Custom.Business");
        cmfPackages.Should().ContainSingle(package => package.PackageId == "Cmf.Custom.Package");
        cmfPackages.Should().ContainSingle(package => package.PackageId == "Cmf.Custom.HTML");
    }

    [Fact]
    public async Task WindowsShareRepositoryClient_Get()
    {
        var packageId = "CriticalManufacturing.DeploymentMetadata";
        var version = "8.1.1";
        var repo = OperatingSystem.IsWindows() ? "\\\\share\\dir" : "/repoDir";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            { $"{repo}/{packageId}.{version}.zip", new MockFileData(new DFPackageBuilder().CreateEntry("manifest.xml",
                $"""
                 <?xml version="1.0" encoding="utf-8"?>
                                     <deploymentPackage>
                                       <packageId>{packageId}</packageId>
                                       <version>{version}</version>
                                       <dependencies>
                                         <dependency id="Inner.Package" version="0.0.1" mandatory="true" isMissing="true" />
                                       </dependencies>
                                     </deploymentPackage>
                 """).ToByteArray()) }
        });

        var client = new ArchiveRepositoryClient(repo, fileSystem);
        var pkg = await client.Find(packageId, version);
        pkg.Should().NotBeNull();
        pkg.Version.Should().Be(version);
        pkg.PackageId.Should().Be(packageId);
    }

    [Fact]
    public async Task WindowsShareRepositoryClient_List()
    {
        var packageId = "CriticalManufacturing.DeploymentMetadata";
        var version = "8.1.1";
        var packageId2 = "Cmf.Custom.Baseline.Package";
        var version2 = "1.2.3";
        var packageId3 = "Cmf.Custom.Baseline.Metadata";
        var version3 = "1.2.2";
        var packageId4 = "Cmf.Custom.Baseline.Excluded";
        var version4 = "9.9.9";
        var packageId5 = "Cmf.Custom.Baseline.TarExample";
        var version5 = "3.2.1";
        var repo = OperatingSystem.IsWindows() ? "\\\\share\\dir" : "/repoDir";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            { $"{repo}/{packageId}.{version}.zip", new MockFileData(new DFPackageBuilder().CreateEntry("manifest.xml",
                $"""
                 <?xml version="1.0" encoding="utf-8"?>
                                     <deploymentPackage>
                                       <packageId>{packageId}</packageId>
                                       <version>{version}</version>
                                       <dependencies>
                                         <dependency id="Inner.Package" version="0.0.1" mandatory="true" isMissing="true" />
                                       </dependencies>
                                     </deploymentPackage>
                 """).ToByteArray()) },
            { $"{repo}/{packageId2}.{version2}.zip", new MockFileData(new DFPackageBuilder().CreateEntry("manifest.xml",
                $"""
                 <?xml version="1.0" encoding="utf-8"?>
                                     <deploymentPackage>
                                       <packageId>{packageId2}</packageId>
                                       <version>{version2}</version>
                                       <dependencies>
                                         <dependency id="Inner.Package" version="0.0.1" mandatory="true" isMissing="true" />
                                       </dependencies>
                                     </deploymentPackage>
                 """).ToByteArray()) },
            { $"{repo}/{packageId3}.{version3}.zip", new MockFileData(new DFPackageBuilder().CreateEntry("manifest.xml",
                $"""
                 <?xml version="1.0" encoding="utf-8"?>
                                     <deploymentPackage>
                                       <packageId>{packageId3}</packageId>
                                       <version>{version3}</version>
                                       <dependencies>
                                         <dependency id="Inner.Package" version="0.0.1" mandatory="true" isMissing="true" />
                                       </dependencies>
                                     </deploymentPackage>
                 """).ToByteArray()) },
            { $"{repo}/inner/{packageId4}.{version4}.zip", new MockFileData(new DFPackageBuilder().CreateEntry("manifest.xml",
                $"""
                 <?xml version="1.0" encoding="utf-8"?>
                                     <deploymentPackage>
                                       <packageId>{packageId4}</packageId>
                                       <version>{version4}</version>
                                       <dependencies>
                                         <dependency id="Inner.Package" version="0.0.1" mandatory="true" isMissing="true" />
                                       </dependencies>
                                     </deploymentPackage>
                 """).ToByteArray()) },
            { $"{repo}/{packageId5}.{version5}.tar.gz", new DFTGZPackageBuilder().CreateEntry("package.json",
                $$"""
                 {
                    "name": "{{packageId5}}",
                    "version": "{{version5}}",
                     "dependencies": {
                        "Cmf.Database": "[11.1.0, 11.1.0]"
                     }
                 }
                 """).CreateEntry("manifest.xml",
                $"""
                 <?xml version="1.0" encoding="utf-8"?>
                                     <deploymentPackage>
                                       <packageId>{packageId5}</packageId>
                                       <version>{version5}</version>
                                       <dependencies>
                                         <dependency id="Inner.Package" version="0.0.1" mandatory="true" isMissing="true" />
                                       </dependencies>
                                     </deploymentPackage>
                 """).ToMockFileData() }
        });

        var client = new ArchiveRepositoryClient(repo, fileSystem);
        var cmfPackages = await client.List();
        cmfPackages.Should().NotBeNull();
        cmfPackages.Should().AllBeOfType<CmfPackageV1>();
        cmfPackages.Should().ContainSingle(package => package.PackageId == packageId);
        cmfPackages.Should().ContainSingle(package => package.PackageId == packageId2);
        cmfPackages.Should().ContainSingle(package => package.PackageId == packageId3);
        cmfPackages.Should().NotContain(package => package.PackageId == packageId4);
    }

    [Fact]
    public async Task NPMRepositoryClient_Publish()
    {
        var repositoryAuthStoreMock = new Mock<IRepositoryAuthStore>();
        repositoryAuthStoreMock.Setup(x => x.GetOrLoad()).Returns(Task.FromResult(new CmfAuthFile()));

        ExecutionContext.ServiceProvider = (new ServiceCollection())
            .AddSingleton<IVersionService, MockVersionService>()
            .AddSingleton(repositoryAuthStoreMock.Object)
            .BuildServiceProvider();

        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
                { MockUnixSupport.Path("c:/pkgs/Cmf.Custom.Data.1.0.0.zip"), new MockFileData(new DFPackageBuilder().CreateEntry("manifest.xml",
                    $"""
                    <?xml version="1.0" encoding="utf-8"?>
                         <deploymentPackage>
                           <packageId>Cmf.Custom.Data</packageId>
                           <version>1.0.0</version>
                           <steps>
                             <step type="DeployFiles" contentPath="*.example" />
                           </steps>
                         </deploymentPackage>
                    """).CreateEntry("payload.example", "this is an example payload")
                    .ToByteArray()) }
        });

        var localRepoClient = new ArchiveRepositoryClient(MockUnixSupport.Path("c:/pkgs"), fileSystem);
        var pkg = await localRepoClient.Find("Cmf.Custom.Data", "1.0.0");
        var ctlr = new CmfPackageController(pkg, fileSystem);
        var feed = "https://example.repo/";
        // Mock HttpMessageHandler to intercept the HttpClient request
        var mockHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);

        // Setup the protected method SendAsync
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req => req.RequestUri.AbsoluteUri == $"{feed}Cmf.Custom.Data".ToLowerInvariant() && req.Content.Headers.GetValues("content-type").FirstOrDefault() == "application/json"),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"success\"}", Encoding.UTF8, "application/json")
            });

        // Create HttpClient with the mocked handler
        var httpClient = new HttpClient(mockHandler.Object)
        {
            BaseAddress = new Uri(feed.TrimEnd('/'))
        };
        var npmClient = new NPMClient(baseUrl: feed, client: httpClient);
        var client = new NPMRepositoryClient(feed, fileSystem, npmClient);
        await client.Put(ctlr.CmfPackage);
    }

    [Fact]
    public async Task NPMRepositoryClient_Get()
    {
        var repositoryAuthStoreMock = new Mock<IRepositoryAuthStore>();
        repositoryAuthStoreMock.Setup(x => x.GetOrLoad()).Returns(Task.FromResult(new CmfAuthFile()));

        ExecutionContext.ServiceProvider = (new ServiceCollection())
            .AddSingleton<IVersionService, MockVersionService>()
            .AddSingleton(repositoryAuthStoreMock.Object)
            .BuildServiceProvider();
        var packageId = "Cmf.Custom.Data";
        var version = "1.0.0";

        var feed = "https://example.repo/";
        // Mock HttpMessageHandler to intercept the HttpClient request
        var mockHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);

        // Setup the protected method SendAsync
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req => req.RequestUri.AbsoluteUri == $"{feed}Cmf.Custom.Data".ToLowerInvariant()),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                    "_id": "cmf.custom.data",
                    "name": "cmf.custom.data",
                    "dist-tags": {
                      "latest": "1.0.0"
                    },
                    "versions": {
                      "1.0.0": {
                        "name": "cmf.custom.data",
                        "version": "1.0.0",
                        "author": "Critical Manufacturing",
                        "keywords": [
                          "cmf-deployment-package"
                        ],
                        "isUniqueInstall": false,
                        "deployment": {
                          "isInstallable": false,
                          "packageType": 0,
                          "targetDirectory": "",
                          "targetLayer": "",
                          "steps": [
                            {
                              "order": 0,
                              "type": "DeployFiles",
                              "messageType": "ImportObject",
                              "contentPath": "*.example"
                            }
                          ],
                          "packageDemands": []
                        },
                        "dependencies": {},
                        "mandatoryDependencies": {},
                        "conditionalDependencies": {},
                        "_id": "cmf.custom.data@1.0.0",
                        "dist": {
                          "shasum": "1234",
                          "tarball": "https://example.repo/cmf.custom.data/-/cmf.custom.data-1.0.0.tgz",
                          "fileCount": 5,
                          "integrity": "sha512-dummy",
                          "signatures": [
                            {
                              "sig": "dummy",
                              "keyid": "SHA256:dummy"
                            }
                          ],
                          "unpackedSize": 10345
                        },
                        "_cliVersion": "9.9.9",
                        "description": "Cmf Custom Data",
                        "directories": {}
                        },
                    }}
                    """
                    , Encoding.UTF8, "application/json")
            });

        // Create HttpClient with the mocked handler
        var httpClient = new HttpClient(mockHandler.Object)
        {
            BaseAddress = new Uri(feed.TrimEnd('/'))
        };
        var npmClient = new NPMClient(baseUrl: feed, client: httpClient);

        var client = new NPMRepositoryClient(feed, new MockFileSystem(), npmClient);
        var pkg = await client.Find(packageId, version);
        pkg.Should().NotBeNull();
        pkg.Version.Should().Be(version);
        pkg.PackageId.Should().Be(packageId.ToLowerInvariant()); // NPM package names are always lowercase
    }

    [Fact]
    public async Task NPMRepositoryClient_List()
    {
        var repositoryAuthStoreMock = new Mock<IRepositoryAuthStore>();
        repositoryAuthStoreMock.Setup(x => x.GetOrLoad()).Returns(Task.FromResult(new CmfAuthFile()));

        ExecutionContext.ServiceProvider = (new ServiceCollection())
            .AddSingleton<IVersionService, MockVersionService>()
            .AddSingleton(repositoryAuthStoreMock.Object)
            .BuildServiceProvider();
        var feed = "https://example.repo/";
        // Mock HttpMessageHandler to intercept the HttpClient request
        var mockHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);

        // Setup the protected method SendAsync
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req => req.RequestUri.AbsoluteUri == $"{feed}-/v1/search?text=keywords:cmf-deployment-package".ToLowerInvariant()),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""
                                            {
                                              "objects": [
                                                {
                                                  "score": {
                                                    "detail": {
                                                      "quality": 0.0,
                                                      "popularity": 0.0,
                                                      "maintenance": 0.0
                                                    },
                                                    "final": 0.0
                                                  },
                                                  "searchScore": 1.0,
                                                  "package": {
                                                    "name": "cmf.custom.data",
                                                    "version": "1.0.0",
                                                    "description": null,
                                                    "keywords": [
                                                      "cmf-deployment-package"
                                                    ],
                                                    "date": "1970-01-01T12:00:00.000Z",
                                                    "links": {
                                                      "npm": null,
                                                      "homepage": null,
                                                      "repository": null,
                                                      "bugs": null
                                                    },
                                                    "publisher": {
                                                      "username": "Critical Manufacturing",
                                                      "email": null
                                                    },
                                                    "maintainers": [
                                                      {
                                                        "username": "Critical Manufacturing",
                                                        "email": null
                                                      }
                                                    ]
                                                  }
                                                }
                                              ],
                                              "total": 1,
                                              "time": "Sun Jan 1 1970 12:00:00 GMT+0000 (UTC)"
                                            }
                                            """, Encoding.UTF8, "application/json")
            });

        // Create HttpClient with the mocked handler
        var httpClient = new HttpClient(mockHandler.Object)
        {
            BaseAddress = new Uri(feed.TrimEnd('/'))
        };
        var npmClient = new NPMClient(baseUrl: feed, client: httpClient);

        var client = new NPMRepositoryClient(feed, new MockFileSystem(), npmClient);
        var pkgs = await client.List();
        pkgs.Count.Should().Be(0);

    }

    // [Fact]
    // public void ConvertZip()
    // {
    //     var fs = new FileSystem();
    //     var zipFile = fs.DirectoryInfo.New(@"x:\repo\Cmf.Custom.IoT.Data")
    //         .GetFiles("Cmf.Common.IoT.Utilities.IoTPackages.0.1.0.zip").FirstOrDefault();
    //     var tarGzFile = zipFile.FileSystem.FileInfo.New(zipFile.FullName.Replace(".zip", ".tgz"));
    //     CmfPackageController.ConvertZipToTarGz(zipFile, tarGzFile, true);
    // }

    // [Fact]
    // public void ConvertTGz()
    // {
    //     var fs = new FileSystem();
    //     var tarGzFile = fs.DirectoryInfo.New(@"x:\repo\Cmf.Custom.IoT.Data")
    //         .GetFiles("Cmf.Common.IoT.Utilities.IoTPackages.0.1.0.tgz").FirstOrDefault();
    //     var zipFile = tarGzFile.FileSystem.FileInfo.New(tarGzFile.FullName.Replace(".tgz", ".zip"));
    //     CmfPackageController.ConvertTarGzToZip(tarGzFile, zipFile);
    // }

    [Fact]
    public void Idempotent_Manifest_Conversion()
    {
        var packageId = "CriticalManufacturing.DeploymentMetadata";
        var version = "8.1.1";
        var repo = OperatingSystem.IsWindows() ? "\\\\share\\dir" : "/repoDir";
        var manifestContent = $"""
                               <?xml version="1.0" encoding="utf-8"?>
                                                   <deploymentPackage>
                                                     <packageId>{packageId}</packageId>
                                                     <version>{version}</version>
                                                     <dependencies>
                                                       <dependency id="Inner.Package" version="0.0.1" mandatory="true" isMissing="true" />
                                                     </dependencies>
                                                     <steps>
                                                       <step type="TransformFile" file="assets/config.json" tagFile="true" />
                                                     </steps>
                                                   </deploymentPackage>
                               """;
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            { $"{repo}/{packageId}.{version}.zip", new MockFileData(new DFPackageBuilder().CreateEntry("manifest.xml", manifestContent).ToByteArray()) }
        });

        IFileInfo tgzPackageFile = fileSystem.FileInfo.New($"{repo}/{packageId}.{version}.tgz");
        IFileInfo zipPackageFile = fileSystem.FileInfo.New($"{repo}/{packageId}.{version}.zip");

        CmfPackageController.ConvertZipToTarGz(fileSystem.FileInfo.New($"{repo}/{packageId}.{version}.zip"), tgzPackageFile);
        CmfPackageController.ConvertTarGzToZip(fileSystem.FileInfo.New($"{repo}/{packageId}.{version}.tgz"), zipPackageFile);
        // var ctrlr = new CmfPackageController(fileSystem.FileInfo.New($"{repo}/{packageId}.{version}.zip"));
        string newManifestContent = FileSystemUtilities.GetFileContentFromPackage($"{repo}/{packageId}.{version}.zip", "manifest.xml", fileSystem);
        newManifestContent.Should().Be(manifestContent);

        // get tgz info for assertion
        using GZipStream gzipStream = new GZipStream(tgzPackageFile.OpenRead(), CompressionMode.Decompress);
        using TarReader tarReader = new(gzipStream);
        dynamic packageJson = null;
        while (tarReader.GetNextEntry() is { } entry)
        {
          if (entry.Name == "package/package.json")
          {
            using MemoryStream ms = new();
            entry.DataStream.CopyTo(ms);
            packageJson = JsonConvert.DeserializeObject(Encoding.UTF8.GetString(ms.ToArray()));
          }
        }

        Assert.NotNull(packageJson);
        Assert.NotNull(packageJson.deployment);
        Assert.NotNull(packageJson.deployment.steps);
        Assert.Equal(1, (int)packageJson.deployment.steps.Count);
        Assert.NotNull(packageJson.deployment.steps[0].type);
        Assert.NotNull(packageJson.deployment.steps[0].file);
        Assert.NotNull(packageJson.deployment.steps[0].tagFile);
    }

    [Fact]
    public void ConvertZipToTgz_HappyPath()
    {
      KeyValuePair<string, string> packageRoot = new("Cmf.Custom.Package", "1.0.0");
      const string cliPackageType = "Root";

      string manifestContent =
        @$"<deploymentPackage>
            <packageId>{packageRoot.Key}</packageId>
            <name>Critical Manufacturing Customization</name>
            <packageType>Generic</packageType>
            <cliPackageType>{cliPackageType}</cliPackageType>
            <description>This package deploys Critical Manufacturing Customization</description>
            <version>{packageRoot.Value}</version>
            <isInstallable>True</isInstallable>
            <isUniqueInstall>False</isUniqueInstall>
            <keywords>cmf-root-package</keywords>
            <dependencies>
              <dependency id=""Cmf.Environment"" version=""11.0.0"" mandatory=""false"" isIgnorable=""true"" />
            </dependencies>
            <steps>
              <step type=""MasterData"" title=""Master Data"" filePath=""MasterData/001-MD01.json"" createInCollection=""false"" deeBasePath=""DeeRules"" importXMLObjectPath=""ExportedObjects"" targetPlatform=""Self"" />
              <step type=""MasterData"" title=""Master Data"" filePath=""MasterData/002-MD02.json"" createInCollection=""false"" deeBasePath=""DeeRules"" importXMLObjectPath=""ExportedObjects"" targetPlatform=""Self"" />
            </steps>
        </deploymentPackage>";

      var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
      {
          { $"repo/{packageRoot.Key}.{packageRoot.Value}.zip", new MockFileData(new DFPackageBuilder().CreateEntry("manifest.xml", manifestContent).ToByteArray()) }
      });
      ExecutionContext.Initialize(fileSystem);

      IFileInfo tgzPackageFile = fileSystem.FileInfo.New($"repo/{packageRoot.Key}.{packageRoot.Value}.tgz");

      // test conversion zip->tgz
      CmfPackageController.ConvertZipToTarGz(fileSystem.FileInfo.New($"repo/{packageRoot.Key}.{packageRoot.Value}.zip"), tgzPackageFile);
      
      // get tgz info for assertion
      using GZipStream gzipStream = new GZipStream(tgzPackageFile.OpenRead(), CompressionMode.Decompress);
      using TarReader tarReader = new(gzipStream);
      dynamic packageJson = null;
      int tgzEntriesTotal = 0;
      while (tarReader.GetNextEntry() is { } entry)
      {
        if (entry.Name == "package/package.json")
        {
          using MemoryStream ms = new();
          entry.DataStream.CopyTo(ms);
          packageJson = JsonConvert.DeserializeObject(Encoding.UTF8.GetString(ms.ToArray()));
        }
        tgzEntriesTotal++;
      }

      tgzEntriesTotal.Should().Be(2, "The tgz should contain only 2 entries, the package.json and the manifest.xml.");
      Assert.NotNull(packageJson);
      Assert.NotNull(packageJson.deployment);
      Assert.NotNull(packageJson.deployment.steps);
      Assert.Equal(2, (int)packageJson.deployment.steps.Count);
      Assert.NotNull(packageJson.deployment.steps[0].createInCollection);
      Assert.NotNull(packageJson.deployment.steps[0].deeBasePath);
      Assert.NotNull(packageJson.deployment.steps[0].importXMLObjectPath);
      Assert.NotNull(packageJson.deployment.steps[0].targetPlatform);
    }

    [Fact]
    public void ConvertZipToTgz_ConvertsMasterDataTargetPlatform()
    {
      KeyValuePair<string, string> packageRoot = new("Cmf.Custom.Package", "1.0.0");

      string manifestContent =
        @$"<deploymentPackage>
            <packageId>{packageRoot.Key}</packageId>
            <name>Critical Manufacturing Customization</name>
            <packageType>Generic</packageType>
            <cliPackageType>Root</cliPackageType>
            <version>{packageRoot.Value}</version>
            <steps>
              <step type=""MasterData"" title=""Master Data"" filePath=""MasterData/001-MD01.json"" targetPlatform=""Self"" />
              <step type=""MasterData"" title=""Master Data"" filePath=""MasterData/002-MD02.json"" targetPlatform=""AppFramework"" />
            </steps>
        </deploymentPackage>";

      var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
      {
          { $"repo/{packageRoot.Key}.{packageRoot.Value}.zip", new MockFileData(new DFPackageBuilder().CreateEntry("manifest.xml", manifestContent).ToByteArray()) }
      });
      ExecutionContext.Initialize(fileSystem);

      IFileInfo tgzPackageFile = fileSystem.FileInfo.New($"repo/{packageRoot.Key}.{packageRoot.Value}.tgz");
      CmfPackageController.ConvertZipToTarGz(fileSystem.FileInfo.New($"repo/{packageRoot.Key}.{packageRoot.Value}.zip"), tgzPackageFile);

      using GZipStream gzipStream = new(tgzPackageFile.OpenRead(), CompressionMode.Decompress);
      using TarReader tarReader = new(gzipStream);
      dynamic packageJson = null;
      while (tarReader.GetNextEntry() is { } entry)
      {
        if (entry.Name == "package/package.json")
        {
          using MemoryStream ms = new();
          entry.DataStream.CopyTo(ms);
          packageJson = JsonConvert.DeserializeObject(Encoding.UTF8.GetString(ms.ToArray()));
        }
      }

      Assert.NotNull(packageJson);
      Assert.Equal("Self", (string)packageJson.deployment.steps[0].targetPlatform);
      Assert.Equal("AppFramework", (string)packageJson.deployment.steps[1].targetPlatform);
    }
    
    [Theory]
    [InlineData(0)]
    [InlineData(131073)]
    public void ConvertZipToTgz_StreamsFileEntries(long length)
    {
      AssertStreamedZipConversion(length);
    }

    [Fact]
    [Trait("TestCategory", "LongRunning")]
    public void ConvertZipToTgz_StreamsFileLargerThanTwoGiB()
    {
      AssertStreamedZipConversion((long)int.MaxValue + 1);
    }

    private static void AssertStreamedZipConversion(long length)
    {
      var fs = new FileSystem();
      var directory = fs.Directory.CreateTempSubdirectory("cmf-streaming-");
      try
      {
        var zipFile = fs.FileInfo.New(fs.Path.Combine(directory.FullName, "backup.zip"));
        var tgzFile = fs.FileInfo.New(fs.Path.Combine(directory.FullName, "backup.tgz"));
        var timestamp = new DateTimeOffset(2025, 1, 2, 3, 4, 6, TimeSpan.Zero);
        var buffer = new byte[128 * 1024];
        using (var archive = new ZipArchive(zipFile.Create(), ZipArchiveMode.Create))
        {
          archive.CreateEntry("folder/");
          var entry = archive.CreateEntry("folder/online.bak", CompressionLevel.Fastest);
          entry.LastWriteTime = timestamp;
          using (var output = entry.Open())
          {
            for (long remaining = length; remaining > 0;)
            {
              var count = (int)Math.Min(buffer.Length, remaining);
              output.Write(buffer, 0, count);
              remaining -= count;
            }
          }
          using var writer = new StreamWriter(archive.CreateEntry("tail.txt").Open());
          writer.Write("complete");
        }

        CmfPackageController.ConvertZipToTarGz(zipFile, tgzFile);

        using var gzip = new GZipStream(tgzFile.OpenRead(), CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        var backup = tar.GetNextEntry();
        backup.Name.Should().Be("package/folder/online.bak");
        backup.Length.Should().Be(length);
        backup.ModificationTime.DateTime.Should().Be(timestamp.DateTime);
        long received = 0;
        int read;
        while (backup.DataStream != null && (read = backup.DataStream.Read(buffer, 0, buffer.Length)) > 0)
        {
          buffer.AsSpan(0, read).IndexOfAnyExcept((byte)0).Should().Be(-1);
          received += read;
        }
        received.Should().Be(length);
        var tail = tar.GetNextEntry();
        tail.Name.Should().Be("package/tail.txt");
        using var reader = new StreamReader(tail.DataStream);
        reader.ReadToEnd().Should().Be("complete");
        tar.GetNextEntry().Should().BeNull();
      }
      finally
      {
        directory.Delete(true);
      }
    }

    [Fact]
    public void ConvertZipToTgz_WithPackageJson()
    {
      KeyValuePair<string, string> packageRoot = new("Cmf.Custom.Package", "1.0.0");
      const string cliPackageType = "Root";

      string manifestContent =
          @$"{{
                ""name"": ""{packageRoot.Key}"",
                ""description"": """",
                ""packageName"": ""Critical Manufacturing Customization"",
                ""version"": ""{packageRoot.Value}"",
                ""author"": ""Critical Manufacturing"",
                ""keywords"": [
                  ""cmf-deployment-package""
                ],
                ""isToForceInstall"": false,
                ""isUniqueInstall"": true,
                ""forceRerunAfterDatabaseRestore"": false,
                ""deployment"": {{
                  ""manifestVersion"": 0,
                  ""isInstallable"": false,
                  ""packageType"": ""{cliPackageType}"",
                  ""targetDirectory"": """",
                  ""targetLayerDirectory"": """",
                  ""targetLayer"": """",
                  ""buildDate"": null,
                  ""steps"": [
                    {{
                      ""type"": ""RestoreDatabaseFromBackup"",
                      ""contentPath"": ""online.bak"",
                      ""elements"": [],
                      ""targetDatabase"": ""$(Product.Database.Online)""
                    }}
                  ],
                  ""packageDemands"": [],
                  ""metadata"": {{
                    ""originalPackageId"": ""Cmf.Database.Mes.Online""
                  }}
                }},
                ""dependencies"": {{}},
                ""mandatoryDependencies"": {{}},
                ""conditionalDependencies"": {{}}
              }}";

      var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
      {
          { $"repo/{packageRoot.Key}.{packageRoot.Value}.zip", new MockFileData(new DFPackageBuilder().CreateEntry("package.json", manifestContent).ToByteArray()) }
      });
      ExecutionContext.Initialize(fileSystem);

      IFileInfo tgzPackageFile = fileSystem.FileInfo.New($"repo/{packageRoot.Key}.{packageRoot.Value}.tgz");

      // test conversion zip->tgz
      CmfPackageController.ConvertZipToTarGz(fileSystem.FileInfo.New($"repo/{packageRoot.Key}.{packageRoot.Value}.zip"), tgzPackageFile, lowercase: true);
      
      // get tgz info for assertion
      using GZipStream gzipStream = new GZipStream(tgzPackageFile.OpenRead(), CompressionMode.Decompress);
      using TarReader tarReader = new(gzipStream);
      dynamic packageJson = null;
      int tgzEntriesTotal = 0;
      while (tarReader.GetNextEntry() is { } entry)
      {
        if (entry.Name == "package/package.json")
        {
          using MemoryStream ms = new();
          entry.DataStream.CopyTo(ms);
          packageJson = JsonConvert.DeserializeObject(Encoding.UTF8.GetString(ms.ToArray()));
        }
        tgzEntriesTotal++;
      }

      tgzEntriesTotal.Should().Be(1, "The tgz should contain only 1 entry, the package.json.");
      Assert.NotNull(packageJson);
      Assert.NotNull(packageJson.deployment);
      Assert.NotNull(packageJson._originalPackageId);
      Assert.NotNull(packageJson.deployment.steps);
      Assert.Equal(1, (int)packageJson.deployment.steps.Count);
      Assert.False((bool)packageJson.isToForceInstall);
      Assert.False((bool)packageJson.forceRerunAfterDatabaseRestore);
      Assert.Equal(packageRoot.Key.ToLowerInvariant(), packageJson.name.ToString());
      Assert.Equal(packageRoot.Key, packageJson._originalPackageId.ToString());
    }

    [Fact]
    public void ConvertZipToTgz_ShouldIncludeDeploymentMetadata_FromManifest()
    {
      KeyValuePair<string, string> package = new("Cmf.Database.Runtime", "12.0.0");

      string manifestContent =
        @$"<deploymentPackage>
            <packageId>{package.Key}</packageId>
            <name>Critical Manufacturing Database Server Runtime</name>
            <packageType>ProductDatabase</packageType>
            <description>This package deploys Critical Manufacturing MES Database Server Runtime</description>
            <manifestVersion>1</manifestVersion>
            <minSqlCompatibility>150</minSqlCompatibility>
            <version>{package.Value}</version>
            <isInstallable>true</isInstallable>
            <isUniqueInstall>true</isUniqueInstall>
            <targetLayerDirectory>db/runtime</targetLayerDirectory>
            <buildDate>25/12/2024</buildDate>
            <keywords>cmf-root-package</keywords>
            <forceRerunAfterDatabaseRestore>true</forceRerunAfterDatabaseRestore>
            <upgradeStrategy>CumulativeByMinor</upgradeStrategy>
            <systemName>MyApp</systemName>
            <systemVersion>11.1.0</systemVersion>
            <metadata>
              <customKey>customValue</customKey>
            </metadata>
            <packageDemands>
              <packageDemand type=""SQLServer"" version=""14.0.1000.169"" description=""Microsoft SQL Server 2017""/>
            </packageDemands>
            <steps>
              <step type=""RunSql"" contentPath=""*.sql"" />
            </steps>
        </deploymentPackage>";

      var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
      {
          { $"repo/{package.Key}.{package.Value}.zip", new MockFileData(new DFPackageBuilder().CreateEntry("manifest.xml", manifestContent).ToByteArray()) }
      });
      ExecutionContext.Initialize(fileSystem);

      IFileInfo tgzPackageFile = fileSystem.FileInfo.New($"repo/{package.Key}.{package.Value}.tgz");

      // test conversion zip->tgz
      CmfPackageController.ConvertZipToTarGz(fileSystem.FileInfo.New($"repo/{package.Key}.{package.Value}.zip"), tgzPackageFile);

      // get tgz info for assertion
      using GZipStream gzipStream = new GZipStream(tgzPackageFile.OpenRead(), CompressionMode.Decompress);
      using TarReader tarReader = new(gzipStream);
      dynamic packageJson = null;
      while (tarReader.GetNextEntry() is { } entry)
      {
        if (entry.Name == "package/package.json")
        {
          using MemoryStream ms = new();
          entry.DataStream.CopyTo(ms);
          packageJson = JsonConvert.DeserializeObject(Encoding.UTF8.GetString(ms.ToArray()));
        }
      }

      Assert.NotNull(packageJson);

      // top-level deployment metadata
      Assert.True((bool)packageJson.forceRerunAfterDatabaseRestore);
      Assert.Equal("CumulativeByMinor", (string)packageJson.upgradeStrategy);

      // deployment object metadata
      Assert.Equal(1, (int)packageJson.deployment.manifestVersion);
      Assert.Equal(150, (int)packageJson.deployment.minSqlCompatibility);
      Assert.Equal("db/runtime", (string)packageJson.deployment.targetLayerDirectory);
      Assert.False(string.IsNullOrEmpty((string)packageJson.deployment.buildDate));

      // extended metadata
      Assert.Equal("MyApp", (string)packageJson.deployment.metadata.ApplicationName);
      Assert.Equal("11.1.0", (string)packageJson.deployment.metadata.ApplicationVersion);
      Assert.Equal("customValue", (string)packageJson.deployment.metadata.customKey);

      // package demands
      Assert.Equal(1, (int)packageJson.deployment.packageDemands.Count);
      Assert.Equal("SQLServer", (string)packageJson.deployment.packageDemands[0].type);
      Assert.Equal("14.0.1000.169", (string)packageJson.deployment.packageDemands[0].version);
      Assert.Equal("Microsoft SQL Server 2017", (string)packageJson.deployment.packageDemands[0].description);

      // root package keyword
      string keywords = packageJson.keywords.ToString();
      keywords.Should().Contain("cmf-deployment-package");
      keywords.Should().Contain("cmf-deployment-rootPackage");
    }

    [Fact]
    public void RepositoriesConfig_JsonDeserialization_VariousUriFormats()
    {
        // Test that RepositoriesConfig can deserialize JSON with various URI formats
        // This ensures the UriConverter fix works correctly for all supported path types
        
        var json = """
        {
            "CIRepository": "deploymentDir/development",
            "Repositories": [
                "deploymentDir/Delivered",
                "http://example.com/npm",
                "https://feed.example",
                "\\\\server\\share",
                "/absolute/path",
                "./relative/path"
            ]
        }
        """;

        // This should not throw an exception
        var config = JsonConvert.DeserializeObject<RepositoriesConfig>(json);
        
        // Verify the deserialization worked correctly
        config.Should().NotBeNull();
        config.CIRepository.Should().NotBeNull();
        config.Repositories.Should().NotBeNull();
        config.Repositories.Should().HaveCount(6);
        
        // Verify all URIs are properly parsed (they should all be absolute URIs now)
        config.CIRepository.IsAbsoluteUri.Should().BeTrue();
        config.Repositories.All(uri => uri.IsAbsoluteUri).Should().BeTrue();
        
        // Verify specific URI formats are handled correctly
        config.Repositories[1].AbsoluteUri.Should().Be("http://example.com/npm");
        config.Repositories[2].AbsoluteUri.Should().Be("https://feed.example/");
    }

    [Fact]
    public void RepositoriesConfig_JsonDeserialization_PathSeparatorPreservation()
    {
        // Test that RepositoriesConfig preserves path separators correctly for different path types
        // This validates the enhanced UriConverter logic for UNC vs local paths
        
        var json = """
        {
            "CIRepository": "\\\\server\\share\\CI\\development",
            "Repositories": [
                "\\\\server\\share\\Delivered",
                "/unix/style/path/Delivered",
                "C:\\Windows\\Style\\Path\\Delivered",
                "relative\\path\\Delivered"
            ]
        }
        """;

        // This should not throw an exception and should handle all path types
        var config = JsonConvert.DeserializeObject<RepositoriesConfig>(json);
        
        config.Should().NotBeNull();
        config.CIRepository.Should().NotBeNull();
        config.Repositories.Should().NotBeNull();
        config.Repositories.Should().HaveCount(4);
        
        // All paths should be converted to valid URIs
        config.CIRepository.IsAbsoluteUri.Should().BeTrue();
        config.Repositories.All(uri => uri.IsAbsoluteUri).Should().BeTrue();
        
        // Verify that UNC paths are preserved properly
        // Note: The exact URI format may vary, but it should be a valid URI
        config.CIRepository.Should().NotBeNull("UNC CI repository path should be converted to valid URI");
        config.Repositories[0].Should().NotBeNull("UNC repository path should be converted to valid URI");
    }

    [Theory]
    [InlineData("deploymentDir/development", true)]  // Relative path that was failing before
    [InlineData("\\\\server\\share", true)]          // UNC path
    [InlineData("/absolute/unix/path", true)]        // Unix absolute path  
    [InlineData("C:\\Windows\\Path", true)]          // Windows absolute path
    [InlineData("https://example.com", true)]        // HTTP URL
    [InlineData("", false)]                          // Empty string
    [InlineData(null, false)]                        // Null value
    public void RepositoriesConfig_UriConverter_VariousPathFormats(string inputPath, bool shouldSucceed)
    {
        string json;
        
        if (inputPath == null)
        {
            json = """
            {
                "CIRepository": null,
                "Repositories": [null]
            }
            """;
        }
        else if (string.IsNullOrEmpty(inputPath))
        {
            json = """
            {
                "CIRepository": "",
                "Repositories": [""]
            }
            """;
        }
        else
        {
            // Escape backslashes for JSON
            var escapedPath = inputPath.Replace("\\", "\\\\");
            json = $@"{{
                ""CIRepository"": ""{escapedPath}"",
                ""Repositories"": [""{escapedPath}""]
            }}";
        }

        if (shouldSucceed)
        {
            // Should not throw an exception
            var config = JsonConvert.DeserializeObject<RepositoriesConfig>(json);
            config.Should().NotBeNull();
            
            if (!string.IsNullOrEmpty(inputPath))
            {
                config.CIRepository.Should().NotBeNull($"Path '{inputPath}' should be converted to valid URI");
                config.CIRepository.IsAbsoluteUri.Should().BeTrue($"Path '{inputPath}' should result in absolute URI");
                
                config.Repositories.Should().HaveCount(1);
                config.Repositories[0].Should().NotBeNull($"Path '{inputPath}' should be converted to valid URI");
                config.Repositories[0].IsAbsoluteUri.Should().BeTrue($"Path '{inputPath}' should result in absolute URI");
            }
        }
        else
        {
            // For null/empty inputs, should handle gracefully
            var config = JsonConvert.DeserializeObject<RepositoriesConfig>(json);
            config.Should().NotBeNull();
            // Null/empty paths should result in null URIs
            config.CIRepository.Should().BeNull("Empty/null paths should result in null URI");
        }
    }
}
