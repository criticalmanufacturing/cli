using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cmf.CLI.Core.Constants;
using Cmf.CLI.Core.Interfaces;
using Cmf.CLI.Core.Repository.Credentials;
using Cmf.CLI.Core.Services;
using Cmf.CLI.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NuGet.Protocol.Plugins;
using SMBLibrary.Client;

namespace Cmf.CLI.Core.Objects
{
    /// <summary>
    /// The NPM Registry client interface
    /// </summary>
    public interface INPMClient
    {
        /// <summary>
        /// gets the latest version of the CLI from the NPM registry
        /// </summary>
        /// <param name="preRelease">get the pre-release latest version</param>
        /// <returns>a version identifier</returns>
        Task<string> GetLatestVersion(bool preRelease = false);

        /// <summary>
        /// Find plugins in the optionally provided registries
        /// Uses the NPMJS registry by default
        /// </summary>
        /// <param name="registries">The registries in which to search for plugins</param>
        /// <returns>A set of plugin packages from the registries</returns>
        IPackage[] FindPlugins(Uri[] registries);
    }

    /// <summary>
    /// Resolves npm distribution tags to exact package versions.
    /// </summary>
    public interface INPMDistTagResolver
    {
        /// <summary>Gets the package version referenced by a distribution tag.</summary>
        /// <param name="packageName">The npm package name.</param>
        /// <param name="distTag">The distribution tag to resolve.</param>
        /// <returns>The exact package version referenced by the tag.</returns>
        Task<string> ResolveDistTag(string packageName, string distTag);
    }

    public interface INPMClientEx : INPMClient
    {
        Task<List<string>> SearchPackages(string query);
        
        Task<CmfPackageV1> FetchPackageVersion(string packageName, string version);

        Task<IFileInfo> DownloadPackage(string packageName, string version, IFileInfo output);

        Task PublishPackage(IFileInfo package);
    }

    public interface IPackage
    {
        public string Name { get; set; }
        public bool IsOfficial { get; set; }
        public string Registry { get; set; }
        public Uri Link { get; set; }
    }

    class Package : IPackage
    {
        public string Name { get; set; }
        public bool IsOfficial { get; set; }
        public string Registry { get; set; }
        public Uri Link { get; set; }
    }

    /// <summary>
    /// A live implementation of the NPM Registry client
    /// </summary>
    public class NPMClient : INPMClientEx, INPMDistTagResolver
    {
        private static readonly TimeSpan MaxRequestTimeout = TimeSpan.FromMinutes(15);
        private readonly HttpClient client;
        private readonly string baseUrl;
        private readonly int timeoutSeconds;

        private record SearchResults
        {
            internal record PackageResult
            {
                internal record SearchPackage
                {
                    internal record PackageLinks
                    {
                        public string Npm { get; set; }
                    }
                    public string Name { get; set; }
                    public string Scope { get; set; }
                    public string Version { get; set; }
                    public PackageLinks Links { get; set; }
                }

                public SearchPackage Package { get; set; }
            }
            public List<PackageResult> Objects { get; set; }
        }

        public NPMClient(string baseUrl = CoreConstants.NpmJsUrl, HttpClient client = null)
        {
            this.baseUrl = baseUrl.TrimEnd('/');
            this.client = client ?? new HttpClient();
            var configuredTimeout = Environment.GetEnvironmentVariable("CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS");
            if (string.IsNullOrEmpty(configuredTimeout))
            {
                timeoutSeconds = 30;
            }
            else if (!int.TryParse(configuredTimeout, NumberStyles.None, CultureInfo.InvariantCulture, out timeoutSeconds) || timeoutSeconds <= 0 || timeoutSeconds > MaxRequestTimeout.TotalSeconds)
            {
                throw new CliException(string.Format(CoreMessages.InvalidPackageDownloadTimeout, configuredTimeout));
            }

            var authStore = ExecutionContext.ServiceProvider.GetService<IRepositoryAuthStore>();
            var credentials = authStore.GetCredentialsFor<NPMRepositoryCredentials>(authStore.GetOrLoad().GetAwaiter().GetResult(), baseUrl);

            // Each request has its own timeout, this is a maximum for the shared client.
            this.client.Timeout = MaxRequestTimeout;
            ApplyAuthenticationHeaders(this.client, baseUrl, credentials);
        }

        public NPMClient(object client) : this(client: client as HttpClient)
        {
            
        }


        /// <summary>
        /// gets the latest version of the CLI from the NPM registry
        /// </summary>
        /// <param name="preRelease">get the pre-release latest version</param>
        /// <returns>a version identifier</returns>
        public async Task<string> GetLatestVersion(bool preRelease = false)
        {
            var client = this.client;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                using var res = await client.GetAsync($"{this.baseUrl}/{ExecutionContext.PackageId}", timeout.Token);
                var body = await res.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token);
                return body.GetProperty("dist-tags").GetProperty(preRelease ? "next" : "latest").GetString();
            }
            catch (Exception e)
            {
                Log.Debug(e.Message);
                Log.Warning($"Could not retrieve {ExecutionContext.PackageId} latest version information. Try again later.");
            }

            return null;
        }

        public IPackage[] FindPlugins(Uri[] registries)
        {
            var client = this.client;
            try
            {
                IEnumerable<IPackage>[] results = (registries ?? new[] { new Uri(this.baseUrl) }).Select(async registry =>
                {
                    using var timeout = CreateDefaultTimeout();
                    var queryUri = $"{registry.AbsoluteUri.TrimEnd('/')}/-/v1/search?text=+keywords:cmf-cli-plugin";
                    Log.Debug($"Querying {queryUri} for packages with keyword 'cmf-cli-plugin'...");

                    using var res = await client.GetAsync(queryUri, timeout.Token);
                    Log.Debug($"Got response HTTP code {res.StatusCode}");
                    if (res.StatusCode != HttpStatusCode.OK)
                    {
                        Log.Error($"Search request to {registry.AbsoluteUri} failed: {res.StatusCode}");
                        return Array.Empty<IPackage>();
                    }
                    var body = await res.Content.ReadFromJsonAsync<SearchResults>(cancellationToken: timeout.Token);
                    return body.Objects.Select(obj => new Package()
                    {
                        Name = obj.Package.Name,
                        IsOfficial = string.Equals(obj.Package.Scope, "criticalmanufacturing"),
                        Registry = registry.AbsoluteUri,
                        Link = new Uri(obj.Package.Links.Npm)
                    } as IPackage);

                }).Select(t => t.Result).ToArray();

                return results.SelectMany(res => res).ToArray();
            }
            catch (Exception e)
            {
                Log.Exception(e);
            }

            return Array.Empty<IPackage>();
        }
        
        public async Task<List<string>> SearchPackages(string query)
        {
            var client = this.client;
            using var timeout = CreateDefaultTimeout();
            var url = $"{this.baseUrl}/-/v1/search?text={query}";
            using var res = await client.GetAsync(url, timeout.Token);
            Log.Debug($"Got response HTTP code {res.StatusCode}");
            if (res.StatusCode != HttpStatusCode.OK)
            {
                Log.Error($"Search request to {CoreConstants.NpmJsUrl} failed: {res.StatusCode}");
                return [];
            }
            var searchResult = await res.Content.ReadFromJsonAsync<SearchResults>(cancellationToken: timeout.Token);

            return searchResult.Objects.Select(package => package.Package.Name).ToList();
        }
        
        /// <inheritdoc />
        public async Task<string> ResolveDistTag(string packageName, string distTag)
        {
            using var timeout = CreateDefaultTimeout();
            using var response = await this.client.GetAsync($"{this.baseUrl}/{packageName}", timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token).ConfigureAwait(false);
            if (!body.TryGetProperty("dist-tags", out var tags) ||
                !tags.TryGetProperty(distTag, out var version) ||
                version.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(version.GetString()))
            {
                throw new CliException($"Could not resolve npm dist-tag '{distTag}' for {packageName} from {this.baseUrl}.");
            }

            return version.GetString();
        }

        public async Task<NpmPackageVersion> FetchPackageInfo(string packageName, string version)
        {
            using var timeout = CreateDefaultTimeout();
            var client = this.client;
            var url = $"{this.baseUrl}/{packageName}";
            using var res = await client.GetAsync(url, timeout.Token);
            Log.Debug($"Got response HTTP code {res.StatusCode}");
            if (res.StatusCode != HttpStatusCode.OK)
            {
                if (IsTransientStatusCode(res.StatusCode))
                {
                    EnsurePackageDownloadSuccess(res);
                }
                Log.Error($"Could not get package {packageName}@{version} from {this.baseUrl}: {res.StatusCode}");
                return null;
            }
            var body = await res.Content.ReadAsStringAsync(timeout.Token);
            
            var packageVersion = JsonConvert.DeserializeObject<NpmPackageInfo>(body);

            return !packageVersion.Versions.ContainsKey(version) ? null : packageVersion.Versions[version];
        }
        
        /// <summary>Fetches a package manifest, retrying transient download failures.</summary>
        /// <param name="packageName">The package name.</param>
        /// <param name="version">The exact package version.</param>
        /// <returns>The package manifest, or null if the package or version is not found.</returns>
        public Task<CmfPackageV1> FetchPackageVersion(string packageName, string version) =>
            RetryPackageDownload(() => FetchPackageVersionOnce(packageName, version), packageName, version);

        private async Task<CmfPackageV1> FetchPackageVersionOnce(string packageName, string version)
        {
            try
            {
                var client = this.client;
                using var timeout = CreateDefaultTimeout();
                var url = $"{this.baseUrl}/{packageName.ToLowerInvariant()}";
                using var res = await client.GetAsync(url, timeout.Token);
                Log.Debug($"Got response HTTP code {res.StatusCode}");
                if (res.StatusCode != HttpStatusCode.OK)
                {
                    Log.Debug($"Could not get package {packageName}@{version} from {this.baseUrl}: {res.StatusCode}");
                    if (IsTransientStatusCode(res.StatusCode))
                    {
                        EnsurePackageDownloadSuccess(res);
                    }
                    return null;
                }
                var body = await res.Content.ReadAsStringAsync(timeout.Token);
            
                // Parse the JSON string into a JObject
                var bodyJson = JObject.Parse(body);

                // Extract the 'address' property as a JObject
                var versions = (JObject)bodyJson["versions"];

                if (!versions.ContainsKey(version))
                {
                    Log.Debug($"Could not get package {packageName}@{version} from {this.baseUrl}: no matching version found.");

                    return null;
                }
            
                // Convert the address JObject back into a string
                string versionManifest = versions[version].ToString();

                var ctrlr = new CmfPackageController(CmfPackageController.FromJson(versionManifest), null);

                return ctrlr.CmfPackage;
            }
            catch (OperationCanceledException exception)
            {
                throw new CliException(string.Format(CoreMessages.PackageDownloadTimedOut, packageName, version, timeoutSeconds), exception);
            }
        }

        /// <summary>Downloads a package archive, restarting on transient failures.</summary>
        /// <param name="packageName">The package name.</param>
        /// <param name="version">The exact package version.</param>
        /// <param name="output">The file to create or overwrite.</param>
        /// <returns>The downloaded file, or null if the package or version is not found.</returns>
        public Task<IFileInfo> DownloadPackage(string packageName, string version, IFileInfo output) =>
            RetryPackageDownload(() => DownloadPackageOnce(packageName, version, output), packageName, version);

        private async Task<IFileInfo> DownloadPackageOnce(string packageName, string version, IFileInfo output)
        {
            var client = this.client;

            try
            {
                var pkg = await FetchPackageInfo(packageName, version);
                if (pkg == null)
                {
                    return null;
                }

                Log.Warning($"Downloading package {pkg.Dist.Tarball}");
                using var timeout = CreateDefaultTimeout();
                // Get the HTTP response as a stream
                using var response = await client.GetAsync(pkg.Dist.Tarball, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                EnsurePackageDownloadSuccess(response);
                // A retry must discard any partial content, including trailing bytes.
                await using var fileStream = output.Create();
                Log.Debug("Download got a successful code, saving to temp file");
                Stopwatch stopwatch = new Stopwatch();
                stopwatch.Start();
                // Open the content stream from the HTTP response
                await using var contentStream = await response.Content.ReadAsStreamAsync(timeout.Token);
                Log.Debug("Got response");
                // Stream the content directly into the file
                await contentStream.CopyToAsync(fileStream, timeout.Token);
                Log.Debug($"Saving to file {output.FullName} finished, took {stopwatch.ElapsedMilliseconds}ms");
                return output;
            }
            catch (OperationCanceledException exception)
            {
                throw new CliException(string.Format(CoreMessages.PackageDownloadTimedOut, packageName, version, timeoutSeconds), exception);
            }
        }

        public async Task PublishPackage(IFileInfo package)
        {
            var ctrlr = new CmfPackageController(package, package.FileSystem);

            var jsonManifest = CmfPackageController.ReadPackageJson(package);
            var name = ctrlr.CmfPackage.PackageId.ToLowerInvariant();
            if (jsonManifest != null)
            {
                jsonManifest["_originalPackageId"] ??= jsonManifest["name"]?.DeepClone();
                jsonManifest["name"] = name;
                jsonManifest["version"] = ctrlr.CmfPackage.Version;
            }
            // Preserve EnvManager's JSON instead of rebuilding deployment metadata through CLI models.
            var manifest = jsonManifest?.ToString(Formatting.None) ?? ctrlr.ToJson(lowercase: true, addManifestVersion: true);

            var tgz = $"{name}-{ctrlr.CmfPackage.Version}.tgz";
            Log.Debug($"Trying to publish {name} to {this.baseUrl}");
            HttpContent content;

            try
            {
                bool useStreamingPublish = ExecutionContext.ServiceProvider?.GetService<IFeaturesService>()?.UseStreamingPublish ?? true;

                Log.Debug($"Load package content (streaming mode {(useStreamingPublish ? "enabled" : "disabled")})...");

                content = useStreamingPublish
                    ? GetPublishBodyStream(package, ctrlr, name, tgz, manifest)
                    : GetPublishBody(package, ctrlr, name, tgz, manifest); 
            }
            catch (Exception ex)
            {
                throw new CliException($"Could not publish package {ctrlr.CmfPackage.PackageAtRef}!", ex);
            }

            using var publishContent = content;
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            Log.Debug($"PUTing package to {this.baseUrl}...");
            try
            {
                var httpClient = this.client;
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                using var response = await httpClient.PutAsync($"{this.baseUrl}/{name}", content, timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    Log.Debug($"Failed to publish the package: {(int)response.StatusCode} {response.ReasonPhrase}");
                    Log.Warning(await response.Content.ReadAsStringAsync(timeout.Token));
                    throw new CliException(
                        $"{(int)response.StatusCode} {response.ReasonPhrase}");
                }
            }
            catch (Exception e)
            {
                Log.Debug($"Failed to publish the package: {e}");
                throw new CliException(
                    string.Format(CoreMessages.PublishPackageFailed, ctrlr.CmfPackage.PackageAtRef,
                        e.GetBaseException().Message), e);
            }
        }

        private HttpContent GetPublishBody(
            IFileInfo package,
            CmfPackageController ctrlr,
            string name,
            string tgz,
            string manifest
        )
        {
            using var fileStream = package.OpenRead();
            using var memoryStream = new MemoryStream();

            fileStream.CopyTo(memoryStream);  // this can lead to large memory consumption
            byte[] fileBytes = memoryStream.ToArray();

            string dataBase64 = Convert.ToBase64String(fileBytes);

            using SHA1 sha1 = SHA1.Create();
            byte[] sha1HashBytes = sha1.ComputeHash(fileBytes);
            var sha1Hash = BitConverter.ToString(sha1HashBytes).Replace("-", "").ToLower();

            using SHA512 sha512 = SHA512.Create();
            byte[] sha512HashBytes = sha512.ComputeHash(fileBytes);
            var sha512_64 = Convert.ToBase64String(sha512HashBytes);
            // var sha512Hash = BitConverter.ToString(sha512HashBytes).Replace("-", "").ToLower();
            var sha512Hash = $"sha512-{sha512_64}";

            var payload = GetPublicManifest(package, ctrlr, name, tgz, manifest, dataBase64, sha1Hash, sha512Hash);
            var content = new StringContent(payload, Encoding.UTF8, "application/json");

            return content;
        }

        private HttpContent GetPublishBodyStream(
            IFileInfo package,
            CmfPackageController ctrlr,
            string name,
            string tgz,
            string manifest
        )
        {
            const string JSON_DATA_PLACEHOLDER = "$$$TGZ_BASE_64_TOKEN$$$";

            string sha1Hash;
            {
                using var fileStream = package.OpenRead();
                using SHA1 sha1 = SHA1.Create();
                byte[] sha1HashBytes = sha1.ComputeHash(fileStream);
                sha1Hash = BitConverter.ToString(sha1HashBytes).Replace("-", "").ToLower();
            }

            string sha512Hash;
            {
                using var fileStream = package.OpenRead();
                using SHA512 sha512 = SHA512.Create();
                byte[] sha512HashBytes = sha512.ComputeHash(fileStream);
                var sha512_64 = Convert.ToBase64String(sha512HashBytes);
                // var sha512Hash = BitConverter.ToString(sha512HashBytes).Replace("-", "").ToLower();
                sha512Hash = $"sha512-{sha512_64}";
            }

            // Create the JSON string with a dummy placeholder in the data field. Because the real data can be quite big sometimes (packages with hundreds of MBs)
            // it is better to send the data as a stream than to hold it all in memory at the same time while performing JSON operations on it
            var payload = GetPublicManifest(package, ctrlr, name, tgz, manifest, JSON_DATA_PLACEHOLDER, sha1Hash, sha512Hash);
            var payloadPrefix = payload.Split(JSON_DATA_PLACEHOLDER)[0];
            var payloadSuffix = payload.Split(JSON_DATA_PLACEHOLDER)[1];

            var stream = new ConcatStreams([
                new MemoryStream(Encoding.UTF8.GetBytes(payloadPrefix)),
                new CryptoStream(package.OpenRead(), new ToBase64Transform(), CryptoStreamMode.Read),
                new MemoryStream(Encoding.UTF8.GetBytes(payloadSuffix)),
            ]);

            var content = new StreamContent(stream);
            // The encoded length is known even though CryptoStream cannot seek. Avoid chunked uploads.
            content.Headers.ContentLength = Encoding.UTF8.GetByteCount(payloadPrefix)
                + 4 * ((package.Length + 2) / 3)
                + Encoding.UTF8.GetByteCount(payloadSuffix);

            return content;
        }

        private string GetPublicManifest(
            IFileInfo package,
            CmfPackageController ctrlr,
            string name,
            string tgz,
            string manifest,
            string data,
            string sha1Hash,
            string sha512Hash
        ) {
            Log.Debug($"Package content with hash {sha512Hash} and checksum {sha1Hash}");

            var root = JObject.Parse(
                $$"""
                { 
                    "_id": "{{name}}",
                    "name": "{{name}}",
                    "description": "{{ctrlr.CmfPackage.Description}}",
                    "dist-tags": { "latest": "{{ctrlr.CmfPackage.Version}}" },
                    "versions": {
                        "{{ctrlr.CmfPackage.Version}}" : {{manifest}}
                    },
                    "access": null,
                    "_attachments": {
                      "{{tgz}}": {
                        "content_type": "application/octet-stream",
                        "data": "",
                        "length": {{package.Length}}
                      }
                    }
                }
                """);
            // patch version manifest
            root["versions"][ctrlr.CmfPackage.Version]["_id"] = $"{name}@{ctrlr.CmfPackage.Version}";
            root["versions"][ctrlr.CmfPackage.Version]["_cliVersion"] = ExecutionContext.CurrentVersion;
            root["versions"][ctrlr.CmfPackage.Version]["_integrity"] = sha512Hash;
            root["versions"][ctrlr.CmfPackage.Version]["dist"] = JObject.Parse($$"""
                  {
                    "integrity": "{{sha512Hash}}",
                    "shasum": "{{sha1Hash}}",
                    "tarball": "{{this.baseUrl.Replace("https://", "http://")}}/{{name}}/-/{{tgz}}"
                  }
                  """);

            // patch the base64-encoded data
            root["_attachments"][tgz]["data"] = data;

            return root.ToString(Formatting.None);
        }

        private static async Task<T> RetryPackageDownload<T>(Func<Task<T>> download, string packageName, string version)
        {
            const int maxAttempts = 3;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await download();
                }
                catch (Exception exception) when (attempt < maxAttempts && IsTransientDownloadFailure(exception))
                {
                    var delay = exception is PackageDownloadHttpException request
                        ? request.RetryDelay
                        : TimeSpan.FromSeconds(attempt);
                    Log.Warning(string.Format(CoreMessages.PackageDownloadRetry, packageName, version, attempt + 1,
                        maxAttempts, delay.TotalSeconds, exception.Message));
                    await Task.Delay(delay);
                }
            }
        }

        private sealed class PackageDownloadHttpException(HttpRequestException exception, TimeSpan retryDelay)
            : HttpRequestException(exception.Message, exception, exception.StatusCode)
        {
            internal TimeSpan RetryDelay { get; } = retryDelay;
        }

        private static void EnsurePackageDownloadSuccess(HttpResponseMessage response)
        {
            try
            {
                response.EnsureSuccessStatusCode();
            }
            catch (HttpRequestException exception) when (IsTransientStatusCode(response.StatusCode) &&
                GetRetryAfterDelay(response, DateTimeOffset.UtcNow) is { } retryDelay)
            {
                // Preserve the server's delay after the response is disposed.
                throw new PackageDownloadHttpException(exception, retryDelay);
            }
        }

        internal static TimeSpan? GetRetryAfterDelay(HttpResponseMessage response, DateTimeOffset now)
        {
            var retryAfter = response.Headers.RetryAfter;
            var delay = retryAfter?.Delta ?? retryAfter?.Date - now;
            if (delay is null || delay < TimeSpan.Zero)
            {
                return null;
            }

            var maxDelay = TimeSpan.FromSeconds(60);
            return delay > maxDelay ? maxDelay : delay;
        }

        private static bool IsTransientDownloadFailure(Exception exception) => exception switch
        {
            CliException { InnerException: OperationCanceledException } => true,
            HttpRequestException request => request.StatusCode == null || IsTransientStatusCode(request.StatusCode.Value),
            HttpIOException => true,
            IOException { InnerException: System.Net.Sockets.SocketException } => true,
            _ => false
        };

        private static bool IsTransientStatusCode(HttpStatusCode statusCode) =>
            statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)statusCode >= 500;

        private CancellationTokenSource CreateDefaultTimeout() => new(TimeSpan.FromSeconds(timeoutSeconds));

        private static HttpClient ApplyAuthenticationHeaders(HttpClient client, string baseUrl, ICredential credentials)
        {
            // handle authentication
            client.DefaultRequestHeaders.Authorization = credentials switch
            {
                BearerCredential bearer =>
                    new AuthenticationHeaderValue("Bearer", bearer.Token),
                BasicCredential basic =>
                    new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{basic.Username}:{basic.Password}"))),
                _ => null,
            };

            if (baseUrl != CoreConstants.NpmJsUrl)
            {
                // remove the scope @ as it's not a valid user agent character
                client.DefaultRequestHeaders.Add("User-Agent",
                    $"{ExecutionContext.PackageId.Replace("@", "")} v{ExecutionContext.CurrentVersion}");
            }

            return client;
        }
    }

    public class NpmPackageInfo
    {
        public string Name { get; set; }
        public string Description { get; set; }
        public Dictionary<string, string> DistTags { get; set; }
        public Dictionary<string, NpmPackageVersion> Versions { get; set; }
    }
    
    public class NpmPackageVersion
    {
        public string Name { get; set; }
        public string Version { get; set; }
        public NpmPackageDist Dist { get; set; }
    }

    public class NpmPackageDist
    {
        public string ShaSum { get; set; }
        public string Tarball { get; set; }
    }
}
