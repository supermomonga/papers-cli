using System.Net;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml.Linq;
using PapersCli.Cli.Models;

namespace PapersCli.Cli.Sources;

public partial class JStageSource(HttpClient httpClient, CiNiiSource cinii) : IPaperSource
{
    private const string DefaultBaseUrl = "https://api.jstage.jst.go.jp/searchapi/do";
    private static readonly XNamespace AtomNs = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace PrismNs = "http://prismstandard.org/namespaces/basic/2.0/";
    private static readonly XNamespace OpenSearchNs = "http://a9.com/-/spec/opensearch/1.1/";
    private readonly string _baseUrl = ResolveBaseUrl();
    private readonly string _doiBaseUrl = ResolveDoiBaseUrl();

    public string Name => "jstage";
    public IReadOnlyList<string> SupportedFormats => ["pdf"];

    public async Task<SearchResultsPage> SearchAsync(
        string query,
        string? author = null,
        int? fromYear = null,
        int? toYear = null,
        string? category = null,
        string sortKey = "relevance",
        string? sortOrder = null,
        int limit = 20,
        int page = 1,
        CancellationToken cancellationToken = default)
    {
        sortKey = SearchSortOptions.Normalize(sortKey);
        sortOrder = SearchSortOptions.ResolveAndValidate(Name, sortKey, sortOrder);

        return await SearchJStageAsync(query, author, fromYear, toYear, sortKey, sortOrder, limit, page, cancellationToken);
    }

    public async Task<SearchResult?> GetMetadataAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        // Try J-STAGE API first (by DOI)
        var result = await GetMetadataFromJStageAsync(sourceId, cancellationToken);
        if (result is not null)
            return result;

        result = await GetMetadataFromArticlePageAsync(sourceId, cancellationToken);
        if (result is not null)
            return result;

        // Fallback: try CiNii (sourceId might be a CRID)
        var ciniiResult = await cinii.GetMetadataAsync(sourceId, cancellationToken);
        if (ciniiResult is not null)
            return ciniiResult with { Source = "jstage" };

        return null;
    }

    public async Task<Dictionary<string, string>> GetDownloadUrlsAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        // Try DOI resolution to get PDF URL
        var doi = sourceId.Contains('/') ? sourceId : null;

        if (doi is not null)
        {
            var doiUrl = $"{_doiBaseUrl}/{doi}";
            try
            {
                var request = new HttpRequestMessage(HttpMethod.Head, doiUrl);
                var response = await HttpRetryHandler.SendWithRetryAsync(httpClient, request, cancellationToken: cancellationToken);
                var resolvedUrl = response.RequestMessage?.RequestUri?.ToString();

                if (resolvedUrl is not null && resolvedUrl.Contains("jstage.jst.go.jp"))
                {
                    var pdfUrl = JStageArticleToPdfPattern().Replace(resolvedUrl, "/_pdf/");
                    return new Dictionary<string, string> { ["pdf"] = pdfUrl };
                }
            }
            catch (HttpRequestException) { }
        }

        return new Dictionary<string, string>();
    }

    public string? ParseUrl(string url)
    {
        var match = JStageArticleUrlPattern().Match(url);
        return match.Success ? match.Groups[1].Value : null;
    }

    private async Task<SearchResultsPage> SearchJStageAsync(
        string query, string? author, int? fromYear, int? toYear,
        string sortKey, string sortOrder, int limit, int page, CancellationToken cancellationToken)
    {
        var start = (page - 1) * limit + 1;
        var parameters = new List<string>
        {
            "service=3",
            $"article={HttpUtility.UrlEncode(query)}",
            $"count={limit}",
            $"start={start}",
        };

        if (!string.IsNullOrEmpty(author))
            parameters.Add($"author={HttpUtility.UrlEncode(author)}");
        if (fromYear.HasValue)
            parameters.Add($"pubyearfrom={fromYear.Value}");
        if (toYear.HasValue)
            parameters.Add($"pubyearto={toYear.Value}");

        parameters.Add(sortKey switch
        {
            "date" => "sortflg=2",
            "title" => "sortflg=5",
            _ => "sortflg=1",
        });

        var url = $"{_baseUrl}?{string.Join("&", parameters)}";

        try
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            var response = await HttpRetryHandler.SendWithRetryAsync(httpClient, request, cancellationToken: cancellationToken);
            response.EnsureSuccessStatusCode();

            var xml = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(xml);
            var totalResults = ParseIntElement(doc.Root, OpenSearchNs + "totalResults") ?? 0;

            var results = new List<SearchResult>();
            foreach (var entry in doc.Descendants(AtomNs + "entry"))
            {
                var result = ParseEntry(entry);
                if (result is not null)
                    results.Add(result);
            }
            return new SearchResultsPage
            {
                Source = Name,
                Query = query,
                Results = results,
                TotalResults = totalResults,
                Page = page,
                Limit = limit,
                SortKey = sortKey,
                SortOrder = sortOrder,
            };
        }
        catch (HttpRequestException)
        {
            return new SearchResultsPage
            {
                Source = Name,
                Query = query,
                Results = [],
                TotalResults = 0,
                Page = page,
                Limit = limit,
                SortKey = sortKey,
                SortOrder = sortOrder,
            };
        }
    }

    private async Task<SearchResult?> GetMetadataFromJStageAsync(string sourceId, CancellationToken cancellationToken)
    {
        var parameters = new List<string> { "service=3", "count=10" };

        if (sourceId.Contains('/'))
            parameters.Add($"article={HttpUtility.UrlEncode(sourceId)}");

        var url = $"{_baseUrl}?{string.Join("&", parameters)}";

        try
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            var response = await HttpRetryHandler.SendWithRetryAsync(httpClient, request, cancellationToken: cancellationToken);
            response.EnsureSuccessStatusCode();

            var xml = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(xml);

            foreach (var entry in doc.Descendants(AtomNs + "entry"))
            {
                var doi = entry.Element(PrismNs + "doi")?.Value?.Trim();
                if (doi == sourceId)
                    return ParseEntry(entry);
            }

            var firstEntry = doc.Descendants(AtomNs + "entry").FirstOrDefault();
            return firstEntry is not null ? ParseEntry(firstEntry) : null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    private async Task<SearchResult?> GetMetadataFromArticlePageAsync(string sourceId, CancellationToken cancellationToken)
    {
        foreach (var url in BuildArticlePageCandidates(sourceId))
        {
            var currentUrl = url;
            try
            {
                for (var redirectCount = 0; redirectCount < 5; redirectCount++)
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, currentUrl);
                    var response = await HttpRetryHandler.SendWithRetryAsync(httpClient, request, cancellationToken: cancellationToken);
                    if (IsRedirect(response.StatusCode) && response.Headers.Location is not null)
                    {
                        currentUrl = ResolveRedirectUrl(currentUrl, response.Headers.Location);
                        response.Dispose();
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                        break;

                    var html = await response.Content.ReadAsStringAsync(cancellationToken);
                    var resolvedUrl = response.RequestMessage?.RequestUri?.ToString() ?? currentUrl;
                    var result = ParseCitationMetadata(html, resolvedUrl, sourceId);
                    if (result is not null)
                        return result;
                    break;
                }
            }
            catch (HttpRequestException)
            {
            }
        }

        return null;
    }

    private SearchResult? ParseEntry(XElement entry)
    {
        var title = entry.Element(AtomNs + "article_title")?.Element(AtomNs + "ja")?.Value?.Trim()
            ?? entry.Element(AtomNs + "title")?.Value?.Trim()
            ?? "";

        var articleLink = entry.Element(AtomNs + "article_link")?.Element(AtomNs + "ja")?.Value?.Trim()
            ?? entry.Element(AtomNs + "link")?.Attribute("href")?.Value
            ?? "";

        var authorNames = entry.Element(AtomNs + "author")?.Element(AtomNs + "ja")?
            .Elements(AtomNs + "name")
            .Select(n => n.Value.Trim())
            .Where(n => !string.IsNullOrEmpty(n))
            .ToArray() ?? [];

        var doi = entry.Element(PrismNs + "doi")?.Value?.Trim();
        var pubyear = entry.Element(AtomNs + "pubyear")?.Value?.Trim();
        var journal = entry.Element(AtomNs + "material_title")?.Element(AtomNs + "ja")?.Value?.Trim();

        var sourceId = doi;
        if (string.IsNullOrEmpty(sourceId) && !string.IsNullOrEmpty(articleLink))
            sourceId = ParseUrl(articleLink);
        if (string.IsNullOrEmpty(sourceId))
            return null;

        var downloadUrls = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(articleLink))
        {
            var pdfUrl = JStageArticleToPdfPattern().Replace(articleLink, "/_pdf/");
            downloadUrls["pdf"] = pdfUrl;
        }

        string? publishedAt = null;
        if (!string.IsNullOrEmpty(pubyear))
        {
            var year = pubyear.Split('-')[0];
            publishedAt = $"{year}-01-01";
        }

        return new SearchResult
        {
            Source = "jstage",
            SourceId = sourceId,
            Title = title,
            Authors = authorNames,
            PublishedAt = publishedAt,
            Url = articleLink,
            Doi = doi,
            Journal = journal,
            Categories = [],
            DownloadUrls = downloadUrls,
        };
    }

    private SearchResult? ParseCitationMetadata(string html, string url, string sourceId)
    {
        var metadata = ExtractMetaTags(html);
        var title = GetFirstMeta(metadata, "citation_title");
        if (string.IsNullOrEmpty(title))
            return null;

        var doi = GetFirstMeta(metadata, "citation_doi");
        var resultSourceId = !string.IsNullOrEmpty(doi)
            ? doi
            : ParseUrl(url) ?? sourceId;
        var pdfUrl = GetFirstMeta(metadata, "citation_pdf_url") ?? GetFirstMeta(metadata, "pdf_url");
        var downloadUrls = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(pdfUrl))
            downloadUrls["pdf"] = pdfUrl;

        return new SearchResult
        {
            Source = "jstage",
            SourceId = resultSourceId,
            Title = title,
            Authors = metadata.TryGetValue("citation_author", out var authors) ? authors.ToArray() : [],
            PublishedAt = FormatPublicationDate(GetFirstMeta(metadata, "citation_publication_date")),
            Url = url,
            Doi = doi,
            Journal = GetFirstMeta(metadata, "citation_journal_title"),
            Categories = [],
            DownloadUrls = downloadUrls,
        };
    }

    [GeneratedRegex(@"jstage\.jst\.go\.jp/article/((?:[^/]+/){3}[^/]+)")]
    private static partial Regex JStageArticleUrlPattern();

    [GeneratedRegex(@"/_article(?:/|$)")]
    private static partial Regex JStageArticleToPdfPattern();

    [GeneratedRegex(@"<meta\s+[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex MetaTagPattern();

    [GeneratedRegex(@"(?<name>[A-Za-z_:.-]+)\s*=\s*(?<quote>[""'])(?<value>.*?)\k<quote>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlAttributePattern();

    private static int? ParseIntElement(XElement? root, XName name)
        => int.TryParse(root?.Element(name)?.Value, out var value) ? value : null;

    private IEnumerable<string> BuildArticlePageCandidates(string sourceId)
    {
        if (IsDoi(sourceId))
            yield return $"{_doiBaseUrl}/{sourceId}";
        else if (sourceId.Contains('/'))
            yield return $"https://www.jstage.jst.go.jp/article/{sourceId}/_article/-char/ja/";
    }

    private static Dictionary<string, List<string>> ExtractMetaTags(string html)
    {
        var metadata = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (Match tag in MetaTagPattern().Matches(html))
        {
            string? name = null;
            string? content = null;
            foreach (Match attr in HtmlAttributePattern().Matches(tag.Value))
            {
                var attrName = attr.Groups["name"].Value;
                var attrValue = WebUtility.HtmlDecode(attr.Groups["value"].Value.Trim());
                if (attrName.Equals("name", StringComparison.OrdinalIgnoreCase))
                    name = attrValue;
                else if (attrName.Equals("content", StringComparison.OrdinalIgnoreCase))
                    content = attrValue;
            }

            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(content))
                continue;

            if (!metadata.TryGetValue(name, out var values))
            {
                values = [];
                metadata[name] = values;
            }
            values.Add(content);
        }

        return metadata;
    }

    private static string? GetFirstMeta(Dictionary<string, List<string>> metadata, string name)
        => metadata.TryGetValue(name, out var values)
            ? values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))
            : null;

    private static string? FormatPublicationDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        return trimmed.Length == 4 && int.TryParse(trimmed, out _)
            ? $"{trimmed}-01-01"
            : trimmed;
    }

    private static bool IsDoi(string sourceId) =>
        sourceId.StartsWith("10.", StringComparison.Ordinal) && sourceId.Contains('/');

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Moved
            or HttpStatusCode.Redirect
            or HttpStatusCode.RedirectMethod
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static string ResolveRedirectUrl(string currentUrl, Uri location)
    {
        var next = location.IsAbsoluteUri ? location : new Uri(new Uri(currentUrl), location);
        if (next.Scheme == Uri.UriSchemeHttp && next.Host.Equals("www.jstage.jst.go.jp", StringComparison.OrdinalIgnoreCase))
            next = new UriBuilder(next) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;

        return next.ToString();
    }

    private static string ResolveBaseUrl()
    {
        var value = Environment.GetEnvironmentVariable("PAPERS_CLI_JSTAGE_API_BASE_URL");
        return string.IsNullOrWhiteSpace(value) ? DefaultBaseUrl : value.TrimEnd('/');
    }

    private static string ResolveDoiBaseUrl()
    {
        var value = Environment.GetEnvironmentVariable("PAPERS_CLI_DOI_BASE_URL");
        return string.IsNullOrWhiteSpace(value) ? "https://doi.org" : value.TrimEnd('/');
    }
}
