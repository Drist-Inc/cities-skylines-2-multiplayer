using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CS2M.Networking
{
    internal sealed class UpdateRelease
    {
        internal string Version { get; }
        internal string Sha256 { get; }
        internal long Size { get; }
        internal long AssetId { get; }

        internal UpdateRelease(string version, string sha256, long size, long assetId)
        {
            Version = version;
            Sha256 = sha256;
            Size = size;
            AssetId = assetId;
        }
    }

    internal static class GitHubUpdates
    {
        private static readonly string Repository = ReadRepository();
        internal static bool Configured => ValidRepository(Repository);

        private static string ReadRepository()
        {
            foreach (var attribute in typeof(GitHubUpdates).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
                if (attribute.Key == "CS2MUpdateRepository") return attribute.Value;
            return null;
        }

        private static bool ValidRepository(string value) =>
            !string.IsNullOrEmpty(value) && value.Length <= 140 &&
            Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_-][A-Za-z0-9._-]{0,99}\z");
        private const int MaxArchive = 32 * 1024 * 1024;
        private const int MaxMetadata = 512 * 1024;
        private const int MaxChecksums = 64 * 1024;
        private const int MaxRedirects = 3;
        private static readonly HttpClient Client = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false
        });

        [DataContract]
        private sealed class Release
        {
            [DataMember(Name = "tag_name", IsRequired = true)] public string Tag { get; set; }
            [DataMember(Name = "draft", IsRequired = true)] public bool Draft { get; set; }
            [DataMember(Name = "prerelease", IsRequired = true)] public bool PreRelease { get; set; }
            [DataMember(Name = "assets")] public Asset[] Assets { get; set; }
        }

        [DataContract]
        private sealed class Asset
        {
            [DataMember(Name = "id")] public long Id { get; set; }
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "state")] public string State { get; set; }
            [DataMember(Name = "size")] public long Size { get; set; }
            [DataMember(Name = "digest")] public string Digest { get; set; }
        }

        internal static Task<UpdateRelease> CheckAsync(Version current, CancellationToken token) =>
            CheckAsync(current, token, Client, Repository);

        internal static async Task<UpdateRelease> CheckAsync(Version current, CancellationToken token, HttpClient client, string repository)
        {
            if (!ValidRepository(repository)) return null;
            if (current == null) throw new ArgumentNullException(nameof(current));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                using var metadata = new MemoryStream();
                if (!await FetchAsync(client, repository, 0, metadata, MaxMetadata, timeout.Token).ConfigureAwait(false))
                    return null;
                metadata.Position = 0;
                var release = (Release)new DataContractJsonSerializer(typeof(Release)).ReadObject(metadata);
                if (release == null || string.IsNullOrEmpty(release.Tag))
                    throw new InvalidDataException("Missing release metadata.");
                if (release.Draft || release.PreRelease) return null;
                string tag = release.Tag.StartsWith("v", StringComparison.Ordinal) ? release.Tag.Substring(1) : release.Tag;
                if (!Version.TryParse(tag, out var version) || version.Build < 0 || version.Revision >= 0 ||
                    version.ToString() != tag)
                    throw new InvalidDataException("Expected a stable three-part release version.");
                if (version <= current) return null;

                string name = $"CS2M-{tag}-win-x64.zip";
                var zip = FindAsset(release, name, MaxArchive);
                string sha;
                if (zip.Digest == null)
                {
                    var sums = FindAsset(release, "SHA256SUMS.txt", MaxChecksums);
                    using var buffer = new MemoryStream();
                    await FetchAsync(client, repository, sums.Id, buffer, sums.Size, timeout.Token).ConfigureAwait(false);
                    sha = FindChecksum(new UTF8Encoding(false, true).GetString(buffer.ToArray()), name);
                }
                else
                {
                    if (!zip.Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Unsupported release digest.");
                    sha = ValidateHash(zip.Digest.Substring(7));
                }
                timeout.Token.ThrowIfCancellationRequested();
                return new UpdateRelease(tag, sha, zip.Size, zip.Id);
            }
            catch (Exception) when (timeout.IsCancellationRequested)
            {
                token.ThrowIfCancellationRequested();
                throw new TimeoutException("The update check timed out.");
            }
        }

        private static Asset FindAsset(Release release, string name, int maximum)
        {
            Asset found = null;
            foreach (var asset in release.Assets ?? Array.Empty<Asset>())
            {
                if (asset?.Name != name) continue;
                if (found != null || asset.State != "uploaded" || asset.Id <= 0 ||
                    asset.Size <= 0 || asset.Size > maximum)
                    throw new InvalidDataException($"Invalid or ambiguous release asset {name}.");
                found = asset;
            }
            return found ?? throw new InvalidDataException($"Missing release asset {name}.");
        }

        private static string ValidateHash(string hash)
        {
            if (hash?.Length != 64) throw new InvalidDataException("Invalid SHA-256 length.");
            foreach (char c in hash)
                if (!Uri.IsHexDigit(c)) throw new InvalidDataException("Invalid SHA-256 value.");
            return hash.ToLowerInvariant();
        }

        private static string FindChecksum(string text, string name)
        {
            string hash = null;
            using var reader = new StringReader(text.TrimStart('\uFEFF'));
            while (reader.ReadLine() is { } line)
            {
                string[] fields = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 2 || (fields[1] != name && fields[1] != "*" + name)) continue;
                if (hash != null) throw new InvalidDataException("Duplicate archive checksum.");
                hash = ValidateHash(fields[0]);
            }
            return hash ?? throw new InvalidDataException("Missing archive SHA-256.");
        }

        internal static Task DownloadAsync(UpdateRelease release, string destination, CancellationToken token) =>
            DownloadAsync(release, destination, token, Client, Repository);

        internal static async Task DownloadAsync(UpdateRelease release, string destination, CancellationToken token,
            HttpClient client, string repository)
        {
            if (!ValidRepository(repository)) throw new InvalidOperationException("Updates are disabled.");
            if (release == null) throw new ArgumentNullException(nameof(release));
            if (release.AssetId <= 0 || release.Size <= 0 || release.Size > MaxArchive)
                throw new InvalidDataException("Invalid release asset.");
            string expected = ValidateHash(release.Sha256);
            destination = Path.GetFullPath(destination);
            if (File.Exists(destination)) throw new IOException("The update destination already exists.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".part";
            bool created = false;
            try
            {
                token.ThrowIfCancellationRequested();
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                           FileShare.None, 65536, useAsync: true))
                {
                    created = true;
                    await FetchAsync(client, repository, release.AssetId, file, release.Size, timeout.Token).ConfigureAwait(false);
                    file.Position = 0;
                    using var sha = SHA256.Create();
                    string actual = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Downloaded archive SHA-256 mismatch.");
                    file.Position = 0;
                    using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
                    if (archive.Entries.Count == 0) throw new InvalidDataException("Empty update archive.");
                }
                timeout.Token.ThrowIfCancellationRequested();
                File.Move(temporary, destination);
                created = false;
            }
            catch (Exception) when (timeout.IsCancellationRequested)
            {
                token.ThrowIfCancellationRequested();
                throw new TimeoutException("The update download timed out.");
            }
            finally
            {
                if (created) File.Delete(temporary);
            }
        }

        // Only numeric asset IDs from /latest enter a fixed repository endpoint.
        // GitHub may stream the asset directly or redirect to a signed CDN URL.
        private static async Task<bool> FetchAsync(HttpClient client, string repository, long assetId, Stream target, long limit,
            CancellationToken token)
        {
            bool metadata = assetId == 0;
            var url = new Uri($"https://api.github.com/repos/{repository}/releases/" + (metadata ? "latest" : "assets/" + assetId.ToString(CultureInfo.InvariantCulture)));
            bool retried = false;
            int redirects = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("CS2M-Updater/1.0");
                request.Headers.Accept.ParseAdd(metadata ? "application/vnd.github+json" : "application/octet-stream");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                // Retry /latest once, before reading any body and within the original check deadline.
                if (metadata && !retried && (int)response.StatusCode is 502 or 503 or 504 &&
                    !response.Headers.Contains("Retry-After"))
                {
                    retried = true;
                    response.Dispose();
                    await Task.Delay(1000, token).ConfigureAwait(false);
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.GatewayTimeout)
                    throw new TimeoutException("GitHub returned HTTP 504.");
                if (metadata && response.StatusCode == HttpStatusCode.NotFound) return false;
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    var next = response.Headers.Location;
                    if (metadata || redirects >= MaxRedirects || next == null || !next.IsAbsoluteUri ||
                        next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || next.UserInfo.Length != 0 ||
                        (next.Host != "release-assets.githubusercontent.com" && next.Host != "objects.githubusercontent.com" &&
                         next.Host != "github-releases.githubusercontent.com"))
                        throw new InvalidDataException("Unexpected release redirect.");
                    url = next;
                    ++redirects;
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new HttpRequestException($"GitHub returned HTTP {(int)response.StatusCode}.");
                long? length = response.Content.Headers.ContentLength;
                if (length > limit || (!metadata && length.HasValue && length.Value != limit))
                    throw new InvalidDataException("Unexpected GitHub response size.");

                // Mono's HTTP stack may ignore a read token after the response headers.
                using var cancel = token.Register(response.Dispose);
                using var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                byte[] buffer = new byte[metadata ? 8192 : 65536];
                long total = 0;
                int count;
                while ((count = await source.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) != 0)
                {
                    total += count;
                    if (total > limit) throw new InvalidDataException("GitHub response exceeds the size limit.");
                    await target.WriteAsync(buffer, 0, count, token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                if ((!metadata && total != limit) || (length.HasValue && total != length.Value))
                    throw new InvalidDataException("Truncated GitHub response.");
                return true;
            }
        }
    }
}
