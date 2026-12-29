using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class GitHubUpdatesTests
    {
        private const string Repository = "example-team/test_mod";
        private const string Root = "https://api.github.com/repos/" + Repository + "/releases/";
        private const string Name = "CS2M-1.3.1-win-x64.zip";
        private const string Cdn = "https://release-assets.githubusercontent.com/download/asset?token=example";
        private static readonly string Hash = new string('A', 64);
        private static readonly Version Current = new(1, 3, 0, 0);

        private sealed class Offline : HttpMessageHandler
        {
            public readonly Queue<HttpResponseMessage> Responses = new();
            public readonly List<string> Requests = new();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
                Assert.That(request.Headers.Authorization, Is.Null);
                Assert.That(request.Headers.UserAgent.ToString(), Does.StartWith("CS2M"));
                Assert.That(request.Headers.Accept.ToString(), Is.EqualTo(request.RequestUri.AbsoluteUri == Root + "latest"
                    ? "application/vnd.github+json" : "application/octet-stream"));
                Requests.Add(request.RequestUri.AbsoluteUri);
                return Task.FromResult(Responses.Dequeue());
            }
        }

        private sealed class Chunked : MemoryStream
        {
            public Chunked(byte[] body) : base(body) { }
            public override bool CanSeek => false;
        }

        private readonly Offline _http = new();
        private string _directory;
        private string _destination;
        private HttpClient _client;

        [SetUp]
        public void SetUp()
        {
            _http.Requests.Clear();
            _http.Responses.Clear();
            _client = new HttpClient(_http, disposeHandler: false);
            _directory = Path.Combine(Path.GetTempPath(), "cs2m-update-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _destination = Path.Combine(_directory, "update.zip");
        }

        [TearDown]
        public void TearDown()
        {
            _client.Dispose();
            File.Delete(_destination);
            Directory.Delete(_directory);
        }

        private static string Asset(long id, string name, long size, string digest = null) =>
            $"{{\"id\":{id},\"name\":\"{name}\",\"size\":{size},\"state\":\"uploaded\"," +
            "\"browser_download_url\":\"https://invalid.example/ignored\"," +
            "\"digest\":" + (digest == null ? "null" : $"\"{digest}\"") + "}";

        private void Metadata(string assets, string tag = "v1.3.1", string draft = "false", string beta = "false") =>
            Body(Encoding.UTF8.GetBytes($"{{\"tag_name\":\"{tag}\",\"draft\":{draft},\"prerelease\":{beta},\"assets\":[{assets}]}}"));

        private void Body(byte[] body) => _http.Responses.Enqueue(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });

        private void Redirect(string url) => _http.Responses.Enqueue(
            new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) } });

        private Task<UpdateRelease> Check() => GitHubUpdates.CheckAsync(Current, CancellationToken.None, _client, Repository);

        [TestCase(null)]
        [TestCase("")]
        [TestCase("owner")]
        [TestCase("owner/..")]
        [TestCase("owner/repo?token=123")]
        [TestCase("owner/repo/extra")]
        [TestCase("https://example.com/owner/repo")]
        [TestCase("owner/repo%2flatest")]
        [TestCase("owner/repo\n")]
        public async Task MissingOrInvalidRepositoryNeverContactsNetwork(string repository)
        {
            Assert.That(await GitHubUpdates.CheckAsync(Current, CancellationToken.None, _client, repository), Is.Null);
            Assert.That(_http.Requests, Is.Empty);
        }

        [TestCase("v1.3.0", "false", "false")]
        [TestCase("1.2.9", "false", "false")]
        [TestCase("v1.4.0", "true", "false")]
        [TestCase("v1.4.0-beta", "false", "true")]
        public async Task IgnoresNonStableAndNonNewerVersions(string tag, string draft, string beta)
        {
            Metadata("", tag, draft, beta);
            Assert.That(await Check(), Is.Null);
            Assert.That(_http.Requests, Is.EqualTo(new[] { Root + "latest" }));
        }

        [Test]
        public async Task GatewayTimeoutThenSuccessChecksTheSameReleaseAgain()
        {
            _http.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.GatewayTimeout));
            Metadata(Asset(31, Name, 101, "sha256:" + Hash));
            var result = await Check();
            Assert.That(result.Version, Is.EqualTo("1.3.1"));
            Assert.That(_http.Requests, Is.EqualTo(new[] { Root + "latest", Root + "latest" }));
        }

        [Test]
        public void RepeatedGatewayTimeoutStopsAfterOneRetry()
        {
            _http.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.GatewayTimeout));
            _http.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.GatewayTimeout));
            var error = Assert.ThrowsAsync<TimeoutException>(() => Check());
            Assert.That(error.Message, Does.Contain("504"));
            Assert.That(_http.Requests, Has.Count.EqualTo(2));
        }

        [Test]
        public void RetryAfterDoesNotTriggerAnEarlyRetry()
        {
            var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            busy.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(1));
            _http.Responses.Enqueue(busy);
            Assert.ThrowsAsync<HttpRequestException>(() => Check());
            Assert.That(_http.Requests, Has.Count.EqualTo(1));
        }

        [Test]
        public void CancellingTheCheckDuringBackoffSkipsTheRetry()
        {
            _http.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.BadGateway));
            using var cancel = new CancellationTokenSource();
            var check = GitHubUpdates.CheckAsync(Current, cancel.Token, _client, Repository);
            cancel.Cancel();
            Assert.CatchAsync<OperationCanceledException>(() => check);
            Assert.That(_http.Requests, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task OnlyTheLatestReleaseEndpointMayReturnNotFoundAsNoUpdate()
        {
            _http.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.NotFound));
            Assert.That(await Check(), Is.Null);
            _http.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.Forbidden));
            Assert.ThrowsAsync<HttpRequestException>(() => Check());
            Metadata(Asset(31, Name, 101) + "," + Asset(32, "SHA256SUMS.txt", 100));
            _http.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.NotFound));
            Assert.ThrowsAsync<HttpRequestException>(() => Check());
        }

        [TestCase("v1.3.1-alpha")]
        [TestCase("v01.3.1")]
        [TestCase("v1.3.1.1")]
        [TestCase("v1.3.1/other")]
        public void RejectsNonCanonicalVersionNames(string tag)
        {
            Metadata("", tag);
            Assert.ThrowsAsync<InvalidDataException>(() => Check());
        }

        [Test]
        public void RejectsMissingDuplicateOrSuspiciousAssetsAndDigests()
        {
            string zip = Asset(1, Name, 100, "sha256:" + Hash);
            foreach (string assets in new[]
            {
                "", zip + "," + zip, Asset(0, Name, 100), Asset(1, Name, 0), Asset(1, Name, 33554433),
                Asset(1, Name, 100), Asset(1, Name, 100, "sha1:" + Hash),
                Asset(1, Name, 100, "sha256:" + new string('!', 64)), Asset(1, Name, 100, "sha256:abc")
            })
            {
                Metadata(assets);
                Assert.ThrowsAsync<InvalidDataException>(() => Check(), assets);
            }
        }

        [TestCase("  ")]
        [TestCase(" *")]
        public async Task ReadsExactSameReleaseChecksumWhenGitHubOmitsTheDigest(string separator)
        {
            byte[] sums = Encoding.UTF8.GetBytes($"{Hash}  other.zip\n{Hash}{separator}{Name}\r\n");
            Metadata(Asset(1, Name, 101) + "," + Asset(2, "SHA256SUMS.txt", sums.Length));
            Body(sums);
            var result = await Check();
            Assert.That(result.Sha256, Is.EqualTo(Hash.ToLowerInvariant()));
            Assert.That(result.Version, Is.EqualTo("1.3.1"));
            Assert.That(result.Size, Is.EqualTo(101));
            Assert.That(_http.Requests, Is.EqualTo(new[] { Root + "latest", Root + "assets/2" }));
        }

        [Test]
        public void ChecksumMustAppearOnceUnderTheExpectedFilename()
        {
            foreach (string sum in new[] { $"{Hash}  other.zip", $"{Hash}  {Name}\n{Hash}  {Name}", $"bad  {Name}" })
            {
                byte[] sums = Encoding.ASCII.GetBytes(sum);
                Metadata(Asset(1, Name, 101) + "," + Asset(2, "SHA256SUMS.txt", sums.Length));
                Body(sums);
                Assert.ThrowsAsync<InvalidDataException>(() => Check());
            }
        }

        private static byte[] Archive()
        {
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
            using (var entry = zip.CreateEntry("CS2M/README.md").Open())
                entry.WriteByte(80);
            return memory.ToArray();
        }

        private static string Digest(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
        }

        [Test]
        public async Task DownloadsByNumericAssetIdAndPublishesOnlyAfterVerification()
        {
            byte[] body = Archive();
            Metadata(Asset(42, Name, body.Length, "sha256:" + Digest(body)));
            Redirect(Cdn);
            Body(body);
            var release = await Check();
            await GitHubUpdates.DownloadAsync(release, _destination, CancellationToken.None, _client, Repository);
            Assert.That(_http.Requests, Is.EqualTo(new[] { Root + "latest", Root + "assets/42", Cdn }));
            Assert.That(File.ReadAllBytes(_destination), Is.EqualTo(body));
            Assert.ThrowsAsync<IOException>(() => GitHubUpdates.DownloadAsync(release, _destination, CancellationToken.None, _client, Repository));
            Assert.That(File.ReadAllBytes(_destination), Is.EqualTo(body));
        }

        [TestCase("https://release-assets.githubusercontent.com.example.org/download")]
        [TestCase("http://release-assets.githubusercontent.com/download")]
        [TestCase("https://objects.githubusercontent.com:8443/download")]
        [TestCase("https://me@objects.githubusercontent.com/download")]
        [TestCase("/untrusted")]
        public void RefusesUnexpectedRedirectTargets(string target)
        {
            Redirect(target);
            var release = new UpdateRelease("1.3.1", Hash, 42, 2);
            Assert.ThrowsAsync<InvalidDataException>(() => GitHubUpdates.DownloadAsync(release, _destination, CancellationToken.None, _client, Repository));
            Assert.That(_http.Requests, Has.Count.EqualTo(1));
            Assert.That(Directory.GetFiles(_directory), Is.Empty);
        }

        [Test]
        public void DoesNotFollowRepositoryMovesOrRedirectLoops()
        {
            Redirect(Cdn);
            Assert.ThrowsAsync<InvalidDataException>(() => Check());
            for (int i = 0; i < 4; ++i) Redirect(Cdn);
            var release = new UpdateRelease("1.3.1", Hash, 42, 2);
            Assert.ThrowsAsync<InvalidDataException>(() => GitHubUpdates.DownloadAsync(release, _destination, CancellationToken.None, _client, Repository));
            Assert.That(_http.Requests, Has.Count.EqualTo(5));
            Assert.That(Directory.GetFiles(_directory), Is.Empty);
        }

        [TestCase(-1)]
        [TestCase(1)]
        public void RejectsChunkedResponsesOfUnexpectedLength(int delta)
        {
            byte[] bytes = Archive();
            var release = new UpdateRelease("1.3.1", Digest(bytes), bytes.Length + delta, 3);
            _http.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Chunked(bytes)) });
            Assert.ThrowsAsync<InvalidDataException>(() => GitHubUpdates.DownloadAsync(release, _destination, CancellationToken.None, _client, Repository));
            Assert.That(Directory.GetFiles(_directory), Is.Empty);
        }

        [Test]
        public void BadDigestOrNonZipDataNeverLeavesAFile()
        {
            byte[] zip = Archive();
            byte[] invalid = Encoding.UTF8.GetBytes("not a zip");
            Body(zip);
            Body(invalid);
            foreach (var release in new[] { new UpdateRelease("1.3.1", Hash, zip.Length, 5),
                         new UpdateRelease("1.3.1", Digest(invalid), invalid.Length, 6) })
            {
                Assert.ThrowsAsync<InvalidDataException>(() => GitHubUpdates.DownloadAsync(release, _destination, CancellationToken.None, _client, Repository));
                Assert.That(Directory.GetFiles(_directory), Is.Empty);
            }
        }

        [Test]
        public void CancellationBeforeDownloadCreatesNothing()
        {
            var release = new UpdateRelease("1.3.1", Hash, 123, 2);
            Assert.CatchAsync<OperationCanceledException>(() => GitHubUpdates.DownloadAsync(release, _destination, new CancellationToken(true), _client, Repository));
            Assert.That(_http.Requests, Is.Empty);
            Assert.That(Directory.GetFiles(_directory), Is.Empty);
        }
    }
}
