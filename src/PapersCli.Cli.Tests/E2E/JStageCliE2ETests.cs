using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PapersCli.Cli.Tests.E2E;

public class JStageCliE2ETests
{
    private const string TestDoi = "10.4295/audiology.20.27";
    private const string SearchTitle = "Metz-Test (ABLB-Test, SISI-Test, B&eacute;k&eacute;sy-Testとの比較)";
    private const string MetadataTitle = "The Metz-Test (Comparison with the ABLB-Test, the SISI-Test, and Békésy Audiometry)";
    private const string SearchAuthor = "北條 和博";
    private const string MetadataAuthor = "Kazuhiro Hojo";
    private const string TestJournal = "AUDIOLOGY JAPAN";
    private static readonly byte[] PdfBytes = Encoding.UTF8.GetBytes("%PDF-1.4\r\n% actual-route fixture\r\n");

    [Test]
    public async Task Search_UsesObservedJStageApiResponseAndReturnsJson()
    {
        await using var server = JStageFixtureServer.Start();
        using var environment = TestEnvironment.Create(server.SearchApiUrl, server.Origin);

        var result = await CliRunner.RunAsync(
            environment,
            "search", "test",
            "--source", "jstage",
            "--limit", "1",
            "--json");

        await Assert.That(result.ExitCode).IsEqualTo(0);
        await Assert.That(result.StandardError).IsEqualTo("");

        using var json = JsonDocument.Parse(result.StandardOutput);
        var root = json.RootElement;
        await Assert.That(root.GetProperty("source").GetString()).IsEqualTo("jstage");
        await Assert.That(root.GetProperty("query").GetString()).IsEqualTo("test");
        await Assert.That(root.GetProperty("limit").GetInt32()).IsEqualTo(1);
        await Assert.That(root.GetProperty("sort_key").GetString()).IsEqualTo("relevance");
        await Assert.That(root.GetProperty("sort_order").GetString()).IsEqualTo("desc");
        await Assert.That(root.GetProperty("total_results").GetInt32()).IsEqualTo(31644);

        var resultItem = root.GetProperty("results")[0];
        await Assert.That(resultItem.GetProperty("source_id").GetString()).IsEqualTo(TestDoi);
        await Assert.That(resultItem.GetProperty("title").GetString()).IsEqualTo(SearchTitle);
        await Assert.That(resultItem.GetProperty("authors")[0].GetString()).IsEqualTo(SearchAuthor);
        await Assert.That(resultItem.GetProperty("journal").GetString()).IsEqualTo(TestJournal);
        await Assert.That(resultItem.GetProperty("download_urls").GetProperty("pdf").GetString())
            .IsEqualTo("https://www.jstage.jst.go.jp/article/audiology1968/20/1/20_1_27/_pdf/-char/ja/");

        await Assert.That(server.RequestTargets.Any(t =>
            t.StartsWith("/searchapi/do?", StringComparison.Ordinal)
            && t.Contains("article=test", StringComparison.Ordinal)
            && t.Contains("count=1", StringComparison.Ordinal)
            && t.Contains("start=1", StringComparison.Ordinal)
            && t.Contains("sortflg=1", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task DownloadThenShow_HandlesObservedDoiLookupFailureAndUsesCitationMetadata()
    {
        await using var server = JStageFixtureServer.Start();
        using var environment = TestEnvironment.Create(server.SearchApiUrl, server.Origin);

        var download = await CliRunner.RunAsync(environment, "download", $"jstage:{TestDoi}");

        await Assert.That(download.ExitCode).IsEqualTo(0);
        await Assert.That(download.StandardError).IsEqualTo("");
        await Assert.That(download.StandardOutput.Contains($"Downloaded: jstage:{TestDoi}", StringComparison.Ordinal)).IsTrue();
        await Assert.That(server.DoiApiErrorRequestCount).IsEqualTo(1);
        await Assert.That(server.DoiRedirectRequestCount).IsEqualTo(1);
        await Assert.That(server.ArticlePageRequestCount).IsEqualTo(1);
        await Assert.That(server.PdfRequestCount).IsEqualTo(1);

        var pdfPath = Path.Combine(environment.DownloadDir, "jstage", "10.4295_audiology.20.27.pdf");
        await Assert.That(File.Exists(pdfPath)).IsTrue();
        await Assert.That(Convert.ToBase64String(await File.ReadAllBytesAsync(pdfPath))).IsEqualTo(Convert.ToBase64String(PdfBytes));

        var show = await CliRunner.RunAsync(environment, "show", $"jstage:{TestDoi}", "--json");

        await Assert.That(show.ExitCode).IsEqualTo(0);
        await Assert.That(show.StandardError).IsEqualTo("");

        using var json = JsonDocument.Parse(show.StandardOutput);
        var root = json.RootElement;
        await Assert.That(root.GetProperty("source").GetString()).IsEqualTo("jstage");
        await Assert.That(root.GetProperty("source_id").GetString()).IsEqualTo(TestDoi);
        await Assert.That(root.GetProperty("title").GetString()).IsEqualTo(MetadataTitle);
        await Assert.That(root.GetProperty("authors")[0].GetString()).IsEqualTo(MetadataAuthor);
        await Assert.That(root.GetProperty("doi").GetString()).IsEqualTo(TestDoi);
        await Assert.That(root.GetProperty("journal").GetString()).IsEqualTo(TestJournal);
    }

    [Test]
    public async Task Download_ReturnsNonZeroWhenMetadataCannotBeFetched()
    {
        await using var server = JStageFixtureServer.Start();
        using var environment = TestEnvironment.Create(server.SearchApiUrl, server.Origin);

        var download = await CliRunner.RunAsync(environment, "download", "jstage:10.0000/missing");

        await Assert.That(download.ExitCode).IsEqualTo(1);
        await Assert.That(download.StandardOutput.Contains("Could not fetch metadata", StringComparison.Ordinal)).IsTrue();
    }

    private sealed class TestEnvironment : IDisposable
    {
        private TestEnvironment(string rootDir, string downloadDir, IReadOnlyDictionary<string, string> variables)
        {
            RootDir = rootDir;
            DownloadDir = downloadDir;
            Variables = variables;
        }

        public string RootDir { get; }
        public string DownloadDir { get; }
        public IReadOnlyDictionary<string, string> Variables { get; }

        public static TestEnvironment Create(string jStageApiUrl, string doiBaseUrl)
        {
            var rootDir = Path.Combine(Path.GetTempPath(), $"papers-cli-e2e-{Guid.NewGuid():N}");
            var configHome = Path.Combine(rootDir, "config");
            var dataHome = Path.Combine(rootDir, "data");
            var home = Path.Combine(rootDir, "home");
            var downloadDir = Path.Combine(rootDir, "downloads");
            var configDir = Path.Combine(configHome, "papers-cli");

            Directory.CreateDirectory(configDir);
            Directory.CreateDirectory(dataHome);
            Directory.CreateDirectory(home);
            Directory.CreateDirectory(downloadDir);

            File.WriteAllText(
                Path.Combine(configDir, "config.toml"),
                $"""
                download-dir = "{EscapeTomlString(downloadDir)}"
                default-source = "jstage"

                [api-keys]
                """);

            return new TestEnvironment(
                rootDir,
                downloadDir,
                new Dictionary<string, string>
                {
                    ["XDG_CONFIG_HOME"] = configHome,
                    ["XDG_DATA_HOME"] = dataHome,
                    ["HOME"] = home,
                    ["PAPERS_CLI_JSTAGE_API_BASE_URL"] = jStageApiUrl,
                    ["PAPERS_CLI_DOI_BASE_URL"] = doiBaseUrl,
                    ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                    ["NO_COLOR"] = "1",
                });
        }

        public void Dispose()
        {
            if (Directory.Exists(RootDir))
                Directory.Delete(RootDir, recursive: true);
        }

        private static string EscapeTomlString(string value) =>
            value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    private static class CliRunner
    {
        public static async Task<CliResult> RunAsync(TestEnvironment environment, params string[] args)
        {
            var cliPath = Path.Combine(AppContext.BaseDirectory, "papers-cli.dll");
            if (!File.Exists(cliPath))
                throw new FileNotFoundException("CLI assembly was not copied to the test output directory.", cliPath);

            var startInfo = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add(cliPath);
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);
            foreach (var (key, value) in environment.Variables)
                startInfo.Environment[key] = value;

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start papers-cli process.");

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            var waitForExit = process.WaitForExitAsync();
            var exited = await Task.WhenAny(waitForExit, Task.Delay(TimeSpan.FromSeconds(30)));
            if (exited != waitForExit)
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException($"papers-cli timed out: {string.Join(" ", args)}");
            }

            return new CliResult(process.ExitCode, await stdout, await stderr);
        }
    }

    private sealed record CliResult(int ExitCode, string StandardOutput, string StandardError);

    private sealed class JStageFixtureServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Task _acceptLoop;
        private readonly ConcurrentQueue<string> _requestTargets = new();
        private int _articlePageRequestCount;
        private int _doiApiErrorRequestCount;
        private int _doiRedirectRequestCount;
        private int _pdfRequestCount;

        private JStageFixtureServer(TcpListener listener)
        {
            _listener = listener;
            var endpoint = (IPEndPoint)_listener.LocalEndpoint;
            Origin = $"http://127.0.0.1:{endpoint.Port}";
            SearchApiUrl = $"{Origin}/searchapi/do";
            ArticleUrl = $"{Origin}/article/audiology1968/20/1/20_1_27/_article";
            PdfUrl = $"{Origin}/article/audiology1968/20/1/20_1_27/_pdf";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public string Origin { get; }
        public string SearchApiUrl { get; }
        public string ArticleUrl { get; }
        public string PdfUrl { get; }
        public IReadOnlyCollection<string> RequestTargets => _requestTargets.ToArray();
        public int ArticlePageRequestCount => Volatile.Read(ref _articlePageRequestCount);
        public int DoiApiErrorRequestCount => Volatile.Read(ref _doiApiErrorRequestCount);
        public int DoiRedirectRequestCount => Volatile.Read(ref _doiRedirectRequestCount);
        public int PdfRequestCount => Volatile.Read(ref _pdfRequestCount);

        public static JStageFixtureServer Start()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new JStageFixtureServer(listener);
        }

        public async ValueTask DisposeAsync()
        {
            _cancellation.Cancel();
            _listener.Stop();

            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }

            _cancellation.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cancellation.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(_cancellation.Token);
                    _ = Task.Run(() => HandleClientAsync(client), _cancellation.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using var clientRegistration = client;
            try
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync(_cancellation.Token);
                if (string.IsNullOrEmpty(requestLine))
                    return;

                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(_cancellation.Token)))
                {
                }

                var parts = requestLine.Split(' ', 3);
                var target = parts.Length >= 2 ? parts[1] : "/";
                _requestTargets.Enqueue(target);

                if (target.StartsWith("/searchapi/do", StringComparison.Ordinal))
                {
                    var article = GetQueryParameter(target, "article");
                    if (article == TestDoi || article == "10.0000/missing")
                    {
                        Interlocked.Increment(ref _doiApiErrorRequestCount);
                        await WriteResponseAsync(stream, HttpStatusCode.OK, "application/xml", Encoding.UTF8.GetBytes(BuildObservedDoiLookupErrorFeed(article)));
                    }
                    else
                    {
                        await WriteResponseAsync(stream, HttpStatusCode.OK, "application/xml", Encoding.UTF8.GetBytes(BuildObservedSearchFeed()));
                    }
                }
                else if (target == $"/{TestDoi}")
                {
                    Interlocked.Increment(ref _doiRedirectRequestCount);
                    await WriteRedirectAsync(stream, ArticleUrl);
                }
                else if (target == "/10.0000/missing")
                {
                    Interlocked.Increment(ref _doiRedirectRequestCount);
                    await WriteResponseAsync(stream, HttpStatusCode.NotFound, "text/plain", Encoding.UTF8.GetBytes("not found"));
                }
                else if (target.StartsWith("/article/audiology1968/20/1/20_1_27/_article", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _articlePageRequestCount);
                    await WriteResponseAsync(stream, HttpStatusCode.OK, "text/html", Encoding.UTF8.GetBytes(BuildObservedArticleHtml()));
                }
                else if (target.StartsWith("/article/audiology1968/20/1/20_1_27/_pdf", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _pdfRequestCount);
                    await WriteResponseAsync(stream, HttpStatusCode.OK, "application/pdf", PdfBytes);
                }
                else
                {
                    await WriteResponseAsync(stream, HttpStatusCode.NotFound, "text/plain", Encoding.UTF8.GetBytes("not found"));
                }
            }
            catch (IOException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }

        private string BuildObservedSearchFeed() =>
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom" xmlns:prism="http://prismstandard.org/namespaces/basic/2.0/" xmlns:opensearch="http://a9.com/-/spec/opensearch/1.1/" xml:lang="ja">
              <result>
                <status>0</status>
                <message/>
              </result>
              <title>Articles</title>
              <opensearch:totalResults>31644</opensearch:totalResults>
              <opensearch:startIndex>1</opensearch:startIndex>
              <opensearch:itemsPerPage>1</opensearch:itemsPerPage>
              <entry>
                <article_title>
                  <en><![CDATA[The Metz-Test (Comparison with the ABLB-Test, the SISI-Test, and B&eacute;k&eacute;sy Audiometry)]]></en>
                  <ja><![CDATA[Metz-Test (ABLB-Test, SISI-Test, B&eacute;k&eacute;sy-Testとの比較)]]></ja>
                </article_title>
                <article_link>
                  <en>https://www.jstage.jst.go.jp/article/audiology1968/20/1/20_1_27/_article</en>
                  <ja>https://www.jstage.jst.go.jp/article/audiology1968/20/1/20_1_27/_article/-char/ja/</ja>
                </article_link>
                <author>
                  <ja>
                    <name><![CDATA[北條 和博]]></name>
                    <name><![CDATA[細川 智]]></name>
                    <name><![CDATA[戸田 行雄]]></name>
                    <name><![CDATA[大野 吉昭]]></name>
                    <name><![CDATA[水越 鉄理]]></name>
                  </ja>
                </author>
                <material_title>
                  <en><![CDATA[AUDIOLOGY JAPAN]]></en>
                  <ja><![CDATA[AUDIOLOGY JAPAN]]></ja>
                </material_title>
                <pubyear>1977</pubyear>
                <prism:doi>10.4295/audiology.20.27</prism:doi>
              </entry>
            </feed>
            """;

        private static string BuildObservedDoiLookupErrorFeed(string article) =>
            $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom" xmlns:prism="http://prismstandard.org/namespaces/basic/2.0/" xmlns:opensearch="http://a9.com/-/spec/opensearch/1.1/" xml:lang="ja">
              <result>
                <status>ERR_001</status>
                <message>ERR_001</message>
              </result>
              <title>Articles</title>
              <link href="https://api.jstage.jst.go.jp/searchapi/do?service=3&amp;count=10&amp;article={{WebUtility.HtmlEncode(article)}}"/>
              <id>https://api.jstage.jst.go.jp/searchapi/do?service=3&amp;count=10&amp;article={{WebUtility.HtmlEncode(article)}}</id>
              <servicecd>3</servicecd>
              <opensearch:totalResults/>
              <opensearch:startIndex/>
              <opensearch:itemsPerPage/>
              <entry>
                <title/>
                <link/>
                <id/>
                <updated/>
              </entry>
            </feed>
            """;

        private string BuildObservedArticleHtml() =>
            $$"""
            <!doctype html>
            <html>
            <head>
              <meta name="citation_journal_title" content="AUDIOLOGY JAPAN" />
              <meta name="citation_author" content="Kazuhiro Hojo" />
              <meta name="citation_author_institution" content="Dept. of Otolaryngology, School of Medicine, Niigata Univ." />
              <meta name="citation_author" content="Satoru Hosokawa" />
              <meta name="citation_author" content="Yukio Toda" />
              <meta name="citation_author" content="Yoshiaki Ohno" />
              <meta name="citation_author" content="Kanemasa Mizukoshi" />
              <meta name="citation_title" content="The Metz-Test (Comparison with the ABLB-Test, the SISI-Test, and B&eacute;k&eacute;sy Audiometry)" />
              <meta name="citation_publication_date" content="1977" />
              <meta name="citation_doi" content="10.4295/audiology.20.27" />
              <meta name="citation_pdf_url" content="{{PdfUrl}}" />
              <meta name="pdf_url" content="{{PdfUrl}}" />
            </head>
            <body>
              <a href="{{PdfUrl}}" class="thirdlevel-pdf-btn">Download PDF</a>
            </body>
            </html>
            """;

        private static string? GetQueryParameter(string target, string name)
        {
            var question = target.IndexOf('?');
            if (question < 0)
                return null;

            foreach (var pair in target[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                if (parts.Length == 0 || parts[0] != name)
                    continue;

                return parts.Length == 1
                    ? ""
                    : Uri.UnescapeDataString(parts[1].Replace('+', ' '));
            }

            return null;
        }

        private static async Task WriteRedirectAsync(NetworkStream stream, string location)
        {
            var headers = Encoding.ASCII.GetBytes(
                "HTTP/1.1 302 Found\r\n" +
                $"Location: {location}\r\n" +
                "Content-Length: 0\r\n" +
                "Connection: close\r\n" +
                "\r\n");

            await stream.WriteAsync(headers);
        }

        private static async Task WriteResponseAsync(NetworkStream stream, HttpStatusCode status, string contentType, byte[] body)
        {
            var reasonPhrase = status switch
            {
                HttpStatusCode.OK => "OK",
                HttpStatusCode.NotFound => "Not Found",
                _ => status.ToString(),
            };
            var headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {(int)status} {reasonPhrase}\r\n" +
                $"Content-Type: {contentType}\r\n" +
                $"Content-Length: {body.Length}\r\n" +
                "Connection: close\r\n" +
                "\r\n");

            await stream.WriteAsync(headers);
            await stream.WriteAsync(body);
        }
    }
}
