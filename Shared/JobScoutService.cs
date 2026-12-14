using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public sealed record ScoutBoardSpec(
    string Platform,
    string Domain,
    string[] Queries,
    int MaxPagesPerQuery = 2);

public sealed record ScoutVerifiedPosting(
    string Url,
    string Platform,
    string Title,
    string Company,
    string Location,
    string RemoteType,
    string JobDescription,
    string PostedHint,
    bool IsClosed);

public sealed record ScoutRunStatus(
    bool IsRunning,
    string CurrentBoard,
    DateTimeOffset? LastStartedAt,
    DateTimeOffset? LastFinishedAt,
    int LastCandidatesChecked,
    int LastAddedCount,
    int LastSkippedCount,
    string LastError);

public sealed class JobScoutService
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static readonly Regex NonUsCountryOnlyPattern = new(
        @"\b(?:canada|ontario|toronto|vancouver|montreal|quebec|alberta|british\s+columbia|united\s+kingdom|uk|england|london|ireland|dublin|germany|berlin|munich|france|paris|spain|madrid|barcelona|poland|warsaw|krakow|netherlands|amsterdam|india|bengaluru|bangalore|hyderabad|pune|mumbai|australia|sydney|melbourne|singapore|japan|tokyo|mexico|brazil|costa\s+rica|colombia|philippines|manila|romania|czech|portugal|lisbon|italy|sweden|switzerland|israel|tel\s+aviv)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex UsLocationSignalPattern = new(
        @"\b(?:us|usa|u\.s\.a?\.?|united\s+states|remote\s*[-–—]\s*us|remote\s+us|us\s+remote|alabama|alaska|arizona|arkansas|california|colorado|connecticut|delaware|florida|georgia|hawaii|idaho|illinois|indiana|iowa|kansas|kentucky|louisiana|maine|maryland|massachusetts|michigan|minnesota|mississippi|missouri|montana|nebraska|nevada|new\s+hampshire|new\s+jersey|new\s+mexico|new\s+york|north\s+carolina|north\s+dakota|ohio|oklahoma|oregon|pennsylvania|rhode\s+island|south\s+carolina|south\s+dakota|tennessee|texas|utah|vermont|virginia|washington|west\s+virginia|wisconsin|wyoming|district\s+of\s+columbia|,\s*(?:AL|AK|AZ|AR|CA|CO|CT|DE|FL|GA|HI|ID|IL|IN|IA|KS|KY|LA|ME|MD|MA|MI|MN|MS|MO|MT|NE|NV|NH|NJ|NM|NY|NC|ND|OH|OK|OR|PA|RI|SC|SD|TN|TX|UT|VT|VA|WA|WV|WI|WY|DC)\b)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex JobClosedPattern = new(
        @"job\s+(?:is\s+)?no\s+longer\s+available|position\s+has\s+been\s+filled|the\s+page\s+you\s+are\s+looking\s+for\s+doesn'?t\s+exist|this\s+job\s+posting\s+has\s+expired|job\s+not\s+found|posting\s+(?:is\s+)?closed|no\s+longer\s+accepting\s+applications",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ExplicitNonRemoteHeaderPattern = new(
        @"\b(?:hybrid|on[\s-]?site(?:\s+only)?|in[\s-]?office|in[\s-]?person|office)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ExplicitOnsiteBodyPattern = new(
        @"\b(?:this\s+(?:role|position|job|opportunity)\s+(?:is|will\s+be)\s+(?:located\s+)?(?:on[\s-]?site|in[\s-]?office|in[\s-]?person|hybrid)|must\s+(?:work|be)\s+(?:on[\s-]?site|in[\s-]?office)|on[\s-]?site\s+(?:only|role|position|at\s+our)|in[\s-]?office\s+(?:only|role|position)|not\s+(?:eligible\s+for\s+|a\s+)?remote)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ExplicitRemoteBodyPattern = new(
        @"\b(?:100%\s+remote|fully\s+remote|remote[\s-]*first|work\s+from\s+home|remote\s+(?:role|position|opportunity|work\s+arrangement|eligible)|this\s+(?:role|position)\s+(?:is|can\s+be)\s+remote)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly ScoutBoardSpec[] DefaultBoards =
    [
        new("Greenhouse", "greenhouse.io",
        [
            "site:boards.greenhouse.io \"Software Engineer\" \"Remote\"",
            "site:job-boards.greenhouse.io \"Software Engineer\" \"Remote\"",
            "site:job-boards.greenhouse.io \"Senior Software Engineer\" \"Remote\"",
            "site:job-boards.greenhouse.io \"Staff Software Engineer\" \"Remote\""
        ], MaxPagesPerQuery: 2),
        new("Ashby", "ashbyhq.com",
        [
            "site:jobs.ashbyhq.com \"Software Engineer\" \"Remote\"",
            "site:jobs.ashbyhq.com \"Senior Software Engineer\" \"Remote\"",
            "site:jobs.ashbyhq.com \"Staff Software Engineer\" \"Remote\""
        ], MaxPagesPerQuery: 2),
        new("Lever", "lever.co",
        [
            "site:jobs.lever.co \"Software Engineer\" \"Remote\"",
            "site:jobs.lever.co \"Senior Software Engineer\" \"Remote\""
        ], MaxPagesPerQuery: 2),
        new("Workday", "myworkdayjobs.com",
        [
            "site:myworkdayjobs.com \"Software Engineer\" \"Remote\"",
            "site:myworkdayjobs.com \"Senior Software Engineer\" \"Remote\"",
            "site:myworkdayjobs.com \"Staff Software Engineer\" \"Remote\"",
            "site:myworkdayjobs.com \"Principal Software Engineer\" \"Remote\"",
            "site:myworkdayjobs.com \"Full Stack\" \"Engineer\" \"Remote\"",
            "site:myworkdayjobs.com \"Backend\" \"Engineer\" \"Remote\""
        ], MaxPagesPerQuery: 2),
        new("Icims", "icims.com",
        [
            "site:icims.com \"Software Engineer\" \"Remote\"",
            "site:icims.com \"Senior Software Engineer\" \"Remote\""
        ], MaxPagesPerQuery: 2)
    ];

    private readonly JobQueueStore queueStore;
    private readonly SemaphoreSlim runLock = new(1, 1);
    private ScoutRunStatus status = new(false, "", null, null, 0, 0, 0, "");

    public JobScoutService(JobQueueStore queueStore)
    {
        this.queueStore = queueStore;
    }

    public ScoutRunStatus GetStatus() => status;

    public async Task<ScoutRunStatus> RunScoutPassAsync(
        string tbs = "qdr:d14",
        IEnumerable<string>? onlyPlatforms = null,
        CancellationToken cancellationToken = default)
    {
        if (!await runLock.WaitAsync(0, cancellationToken))
        {
            return status;
        }

        var startedAt = DateTimeOffset.UtcNow;
        var checkedCount = 0;
        var addedCount = 0;
        var skippedCount = 0;
        var lastError = "";

        try
        {
            if (!SearchEngineFallbackHelper.HasSerperApiKey)
            {
                lastError = "SERPER_API_KEY is not set in .env; cannot run background job scout.";
                Console.WriteLine($"[JobScout] {lastError}");
                status = new ScoutRunStatus(false, "", startedAt, DateTimeOffset.UtcNow, 0, 0, 0, lastError);
                return status;
            }

            var platformAllow = onlyPlatforms?
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var boards = DefaultBoards
                .Where(b => platformAllow is null || platformAllow.Count == 0 || platformAllow.Contains(b.Platform))
                .ToList();

            var knownAppliedIds = await queueStore.LoadAllKnownAppliedIdsAsync(includeExternalRunners: true);
            var existingQueue = await queueStore.GetJobsAsync(statusFilter: "all");
            var seenIds = new HashSet<string>(knownAppliedIds, StringComparer.OrdinalIgnoreCase);
            foreach (var q in existingQueue)
            {
                seenIds.Add(q.Id);
            }

            Console.WriteLine($"[JobScout] Starting background scan ({tbs}) across {boards.Count} ATS board(s); {seenIds.Count} previously seen/applied job(s).");

            foreach (var board in boards)
            {
                cancellationToken.ThrowIfCancellationRequested();
                status = new ScoutRunStatus(true, board.Platform, startedAt, status.LastFinishedAt, checkedCount, addedCount, skippedCount, "");
                var boardDiscovered = new List<QueuedJobItem>();

                foreach (var query in board.Queries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var activeTbs = tbs;

                    for (var page = 1; page <= board.MaxPagesPerQuery; page++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var (results, rawCount, resolvedTbs) = await SearchEngineFallbackHelper.SearchViaSerperAsync(
                            query,
                            board.Domain,
                            activeTbs,
                            page,
                            num: 10,
                            cancellationToken);
                        activeTbs = resolvedTbs;

                        if (results.Count == 0)
                        {
                            if (rawCount == 0) break;
                            continue;
                        }

                        foreach (var result in results)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            var rawUrl = result.Href;
                            if (result.IsSearchEngineRedirect)
                            {
                                rawUrl = await ResolveOutboundRedirectAsync(result.Href, cancellationToken) ?? result.Href;
                            }

                            var normalizedUrl = JobQueueStore.NormalizeUrlForStorage(rawUrl);
                            if (!IsCandidateJobPostingUrl(board.Platform, normalizedUrl))
                            {
                                continue;
                            }

                            var canonicalId = JobQueueStore.BuildCanonicalJobId(normalizedUrl);
                            if (string.IsNullOrWhiteSpace(canonicalId) || !seenIds.Add(canonicalId))
                            {
                                continue;
                            }

                            // Quick title check before making an HTTP request
                            if (ExcludedJobTitleFilter.FindExcludedKeyword(result.Title) is not null)
                            {
                                skippedCount++;
                                continue;
                            }

                            checkedCount++;
                            status = new ScoutRunStatus(true, board.Platform, startedAt, status.LastFinishedAt, checkedCount, addedCount, skippedCount, "");

                            var verified = await FetchAndVerifyPostingAsync(board.Platform, normalizedUrl, result, cancellationToken);
                            if (verified is null)
                            {
                                skippedCount++;
                                continue;
                            }

                            var (eligible, queuedItem, rejectReason) = EvaluateJobEligibility(verified, result.Snippet);
                            if (!eligible || queuedItem is null)
                            {
                                skippedCount++;
                                Console.WriteLine($"  [JobScout] Skipped ({board.Platform}) {verified.Title}: {rejectReason}");
                                continue;
                            }

                            boardDiscovered.Add(queuedItem);
                            Console.WriteLine(
                                $"  [JobScout] + Queued ({queuedItem.Platform}) {queuedItem.Title} @ {queuedItem.Company} [{queuedItem.Location}]" +
                                (string.IsNullOrWhiteSpace(queuedItem.SalaryText) ? " (salary unlisted)" : $" ({queuedItem.SalaryText})"));
                        }

                        if (rawCount < 5)
                        {
                            break;
                        }
                    }
                }

                if (boardDiscovered.Count > 0)
                {
                    addedCount += await queueStore.UpsertDiscoveredJobsAsync(boardDiscovered, knownAppliedIds);
                }
            }

            var counts = await queueStore.GetCountsAsync();
            Console.WriteLine(
                $"[JobScout] Scan complete: checked {checkedCount}, added {addedCount}, skipped {skippedCount}. " +
                $"Queue now has {counts.Pending + counts.Opened} active ({counts.Verified180kPending} listed $180k+), {counts.Applied} applied.");
        }
        catch (OperationCanceledException)
        {
            lastError = "Scan cancelled.";
        }
        catch (Exception ex)
        {
            lastError = ex.Message;
            Console.WriteLine($"[JobScout] Error: {ex.Message}");
        }
        finally
        {
            status = new ScoutRunStatus(false, "", startedAt, DateTimeOffset.UtcNow, checkedCount, addedCount, skippedCount, lastError);
            runLock.Release();
        }

        return status;
    }

    public static (bool Eligible, QueuedJobItem? Item, string Reason) EvaluateJobEligibility(
        ScoutVerifiedPosting posting,
        string? searchSnippet = null)
    {
        if (posting.IsClosed || JobClosedPattern.IsMatch(posting.JobDescription ?? ""))
        {
            return (false, null, "Posting closed or unavailable");
        }

        var excludedKeyword = ExcludedJobTitleFilter.FindExcludedKeyword(posting.Title);
        if (excludedKeyword is not null)
        {
            return (false, null, $"Excluded title keyword '{excludedKeyword}'");
        }

        if (!IsEligibleUsRemotePosting(posting, searchSnippet))
        {
            var locDesc = string.IsNullOrWhiteSpace(posting.RemoteType)
                ? posting.Location
                : $"{posting.Location} | {posting.RemoteType}";
            return (false, null, $"Not US Remote ('{locDesc}')");
        }

        var salaryCorpus = $"{posting.Title}\n{posting.JobDescription}\n{searchSnippet}";
        var hasSalary = MinimumSalaryFilter.TryExtractSalaryRangeFromText(
            salaryCorpus,
            out var minUsd,
            out var maxUsd,
            out var matchedSnippet);

        if (hasSalary && maxUsd < MinimumSalaryFilter.MinimumAnnualSalaryUsd)
        {
            return (false, null, $"Salary below $180,000 ({matchedSnippet})");
        }

        // Reject explicitly non-USD-only salary listings (e.g. CAD/GBP/EUR) when no USD range was extracted
        if (!hasSalary &&
            !MinimumSalaryFilter.MeetsMinimumSalary(salaryCorpus, out _, out _, out var nonUsdSnippet))
        {
            return (false, null, $"Non-USD salary below threshold ({nonUsdSnippet})");
        }

        var now = DateTimeOffset.UtcNow;
        var cleanUrl = JobQueueStore.NormalizeUrlForStorage(posting.Url);
        var item = new QueuedJobItem(
            Id: JobQueueStore.BuildCanonicalJobId(cleanUrl),
            Url: cleanUrl,
            Platform: posting.Platform,
            Title: CleanText(posting.Title),
            Company: CleanText(posting.Company),
            Location: CleanText(string.IsNullOrWhiteSpace(posting.RemoteType)
                ? posting.Location
                : (posting.Location.Contains(posting.RemoteType, StringComparison.OrdinalIgnoreCase)
                    ? posting.Location
                    : $"{posting.Location} ({posting.RemoteType})").Trim(' ', '(', ')')),
            SalaryText: hasSalary ? matchedSnippet : "",
            SalaryMinUsd: hasSalary ? minUsd : null,
            SalaryMaxUsd: hasSalary ? maxUsd : null,
            SalaryStatus: hasSalary ? JobQueueStore.SalaryVerified180kPlus : JobQueueStore.SalaryUnlisted,
            PostedHint: CleanText(posting.PostedHint),
            DiscoveredAt: now,
            Status: JobQueueStore.StatusPending,
            UpdatedAt: now,
            JobDescription: (posting.JobDescription ?? "").Trim());

        return (true, item, "");
    }

    public static bool IsEligibleUsRemotePosting(ScoutVerifiedPosting posting, string? searchSnippet = null)
    {
        var rawHeader = string.Join(" | ", new[] { posting.Location, posting.RemoteType }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        var cleanedHeader = Regex.Replace(
            rawHeader,
            @"(?:^|\|\s*)(?:locations?|remote\s+type|time\s+type)\s*[:\-]?\s*",
            m => m.Value.StartsWith("|") ? "| " : "",
            RegexOptions.IgnoreCase).Trim();

        var headerMentionsRemote = Regex.IsMatch(cleanedHeader, @"\bremote\b|\bwork\s+(?:at|from)\s+home\b|\btelecommute\b", RegexOptions.IgnoreCase);
        var headerNonRemote = ExplicitNonRemoteHeaderPattern.IsMatch(cleanedHeader);
        var headerHasNonUs = NonUsCountryOnlyPattern.IsMatch(cleanedHeader);
        var headerHasUs = UsLocationSignalPattern.IsMatch(cleanedHeader);

        if (headerHasNonUs && !headerHasUs)
        {
            return false;
        }
        if (headerNonRemote && !headerMentionsRemote)
        {
            return false;
        }
        if (!headerMentionsRemote && ExplicitOnsiteBodyPattern.IsMatch(posting.JobDescription ?? ""))
        {
            return false;
        }

        if (RemoteLocationFilter.IsEligibleRemoteLocationText(cleanedHeader))
        {
            return true;
        }
        if (headerMentionsRemote && (!headerHasNonUs || headerHasUs))
        {
            return true;
        }

        var urlAndTitle = $"{Uri.UnescapeDataString(posting.Url ?? "")}\n{posting.Title}";
        if (NonUsCountryOnlyPattern.IsMatch(urlAndTitle) && !UsLocationSignalPattern.IsMatch(urlAndTitle))
        {
            return false;
        }

        var remoteInUrlOrTitle = Regex.IsMatch(urlAndTitle, @"\bremote\b", RegexOptions.IgnoreCase);
        var explicitRemoteInBody = ExplicitRemoteBodyPattern.IsMatch(posting.JobDescription ?? "");
        var hasUsSignal = headerHasUs || UsLocationSignalPattern.IsMatch($"{urlAndTitle}\n{posting.JobDescription}\n{searchSnippet}");

        return (remoteInUrlOrTitle || explicitRemoteInBody) && hasUsSignal;
    }

    public static bool TryBuildWorkdayCxsUrl(string postingUrl, out string cxsUrl, out string companySlug)
    {
        cxsUrl = "";
        companySlug = "";
        if (!Uri.TryCreate(postingUrl, UriKind.Absolute, out var uri) ||
            !uri.Host.EndsWith("myworkdayjobs.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var hostParts = uri.Host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (hostParts.Length < 3)
        {
            return false;
        }
        companySlug = hostParts[0];

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        var jobIdx = segments.FindIndex(s => s.Equals("job", StringComparison.OrdinalIgnoreCase));
        if (jobIdx < 1 || jobIdx + 1 >= segments.Count)
        {
            return false;
        }

        // Workday paths: [/{locale}]/{site}/job/{location?}/{slug}[/apply/...]
        var site = segments[jobIdx - 1];
        var tail = segments.Skip(jobIdx + 1).TakeWhile(s => !s.Equals("apply", StringComparison.OrdinalIgnoreCase)).ToList();
        if (tail.Count == 0)
        {
            return false;
        }

        cxsUrl = $"https://{uri.Host}/wday/cxs/{companySlug}/{site}/job/{string.Join("/", tail)}";
        return true;
    }

    public static ScoutVerifiedPosting? ParseWorkdayCxsJson(string postingUrl, string companyFallback, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("jobPostingInfo", out var info) ||
                info.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var title = ReadJsonString(info, "title");
            var location = ReadJsonString(info, "location");
            var remoteType = ReadJsonString(info, "remoteType");
            var postedOn = ReadJsonString(info, "postedOn");
            var descHtml = ReadJsonString(info, "jobDescription");
            var additionalLocations = new List<string>();
            if (info.TryGetProperty("additionalLocations", out var addLocs) && addLocs.ValueKind == JsonValueKind.Array)
            {
                foreach (var loc in addLocs.EnumerateArray())
                {
                    if (loc.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(loc.GetString()))
                    {
                        additionalLocations.Add(loc.GetString()!.Trim());
                    }
                }
            }

            var fullLocation = additionalLocations.Count > 0
                ? $"{location} ({string.Join(", ", additionalLocations.Take(4))})".Trim()
                : location;

            var company = companyFallback;
            if (doc.RootElement.TryGetProperty("hiringOrganization", out var org) && org.ValueKind == JsonValueKind.Object)
            {
                var orgName = ReadJsonString(org, "name");
                if (!string.IsNullOrWhiteSpace(orgName)) company = orgName;
            }

            return new ScoutVerifiedPosting(
                Url: postingUrl,
                Platform: "Workday",
                Title: title,
                Company: company,
                Location: fullLocation,
                RemoteType: remoteType,
                JobDescription: HtmlToPlainText(descHtml),
                PostedHint: postedOn,
                IsClosed: string.IsNullOrWhiteSpace(title));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static ScoutVerifiedPosting? ParseGreenhouseJobJson(string postingUrl, string boardSlug, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var title = ReadJsonString(root, "title");
            if (string.IsNullOrWhiteSpace(title))
            {
                return null;
            }

            var company = ReadJsonString(root, "company_name");
            if (string.IsNullOrWhiteSpace(company)) company = PrettifySlug(boardSlug);

            var location = "";
            if (root.TryGetProperty("location", out var locObj) && locObj.ValueKind == JsonValueKind.Object)
            {
                location = ReadJsonString(locObj, "name");
            }

            var contentHtml = WebUtility.HtmlDecode(ReadJsonString(root, "content"));
            var updatedAt = ReadJsonString(root, "updated_at");

            return new ScoutVerifiedPosting(
                Url: postingUrl,
                Platform: "Greenhouse",
                Title: title,
                Company: company,
                Location: location,
                RemoteType: "",
                JobDescription: HtmlToPlainText(contentHtml),
                PostedHint: updatedAt,
                IsClosed: false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static ScoutVerifiedPosting? ParseLeverJobJson(string postingUrl, string companySlug, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var title = ReadJsonString(root, "text");
            if (string.IsNullOrWhiteSpace(title))
            {
                return null;
            }

            var location = "";
            if (root.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Object)
            {
                location = ReadJsonString(cats, "location");
            }
            var workplaceType = ReadJsonString(root, "workplaceType");

            var descParts = new List<string>
            {
                ReadJsonString(root, "descriptionPlain"),
                ReadJsonString(root, "additionalPlain")
            };
            if (root.TryGetProperty("lists", out var lists) && lists.ValueKind == JsonValueKind.Array)
            {
                foreach (var list in lists.EnumerateArray())
                {
                    var heading = ReadJsonString(list, "text");
                    var content = HtmlToPlainText(ReadJsonString(list, "content"));
                    if (!string.IsNullOrWhiteSpace(heading)) descParts.Add(heading);
                    if (!string.IsNullOrWhiteSpace(content)) descParts.Add(content);
                }
            }
            if (root.TryGetProperty("salaryRange", out var sal) && sal.ValueKind == JsonValueKind.Object)
            {
                var currency = ReadJsonString(sal, "currency");
                if (sal.TryGetProperty("min", out var sMin) && sal.TryGetProperty("max", out var sMax))
                {
                    descParts.Add($"Salary: {currency} ${sMin} - ${sMax}");
                }
            }

            return new ScoutVerifiedPosting(
                Url: postingUrl,
                Platform: "Lever",
                Title: title,
                Company: PrettifySlug(companySlug),
                Location: location,
                RemoteType: workplaceType,
                JobDescription: string.Join("\n\n", descParts.Where(p => !string.IsNullOrWhiteSpace(p))),
                PostedHint: "",
                IsClosed: false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<ScoutVerifiedPosting?> FetchAndVerifyPostingAsync(
        string platform,
        string url,
        SearchEngineResult searchResult,
        CancellationToken cancellationToken)
    {
        try
        {
            return platform.ToLowerInvariant() switch
            {
                "workday" => await FetchWorkdayPostingAsync(url, searchResult, cancellationToken),
                "greenhouse" => await FetchGreenhousePostingAsync(url, searchResult, cancellationToken),
                "lever" => await FetchLeverPostingAsync(url, searchResult, cancellationToken),
                "ashby" => await FetchHtmlJsonLdPostingAsync("Ashby", url, searchResult, cancellationToken),
                "icims" => await FetchIcimsPostingAsync(url, searchResult, cancellationToken),
                _ => await FetchHtmlJsonLdPostingAsync(platform, url, searchResult, cancellationToken)
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<ScoutVerifiedPosting?> FetchWorkdayPostingAsync(
        string url,
        SearchEngineResult searchResult,
        CancellationToken cancellationToken)
    {
        if (TryBuildWorkdayCxsUrl(url, out var cxsUrl, out var companySlug))
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, cxsUrl);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var resp = await Http.SendAsync(req, cancellationToken);
            if (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.Gone)
            {
                return new ScoutVerifiedPosting(url, "Workday", searchResult.Title, companySlug, "", "", "", "", IsClosed: true);
            }
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cancellationToken);
                var parsed = ParseWorkdayCxsJson(url, PrettifySlug(companySlug), json);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }

        return await FetchHtmlJsonLdPostingAsync("Workday", url, searchResult, cancellationToken);
    }

    private static async Task<ScoutVerifiedPosting?> FetchGreenhousePostingAsync(
        string url,
        SearchEngineResult searchResult,
        CancellationToken cancellationToken)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var match = Regex.Match(uri.AbsolutePath, @"^/([^/]+)/jobs/(\d+)", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                var boardSlug = match.Groups[1].Value;
                var jobId = match.Groups[2].Value;
                var apiUrl = $"https://boards-api.greenhouse.io/v1/boards/{Uri.EscapeDataString(boardSlug)}/jobs/{jobId}";
                using var resp = await Http.GetAsync(apiUrl, cancellationToken);
                if (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.Gone)
                {
                    return new ScoutVerifiedPosting(url, "Greenhouse", searchResult.Title, PrettifySlug(boardSlug), "", "", "", "", IsClosed: true);
                }
                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadAsStringAsync(cancellationToken);
                    var parsed = ParseGreenhouseJobJson(url, boardSlug, json);
                    if (parsed is not null)
                    {
                        return parsed;
                    }
                }
            }
        }

        return await FetchHtmlJsonLdPostingAsync("Greenhouse", url, searchResult, cancellationToken);
    }

    private static async Task<ScoutVerifiedPosting?> FetchLeverPostingAsync(
        string url,
        SearchEngineResult searchResult,
        CancellationToken cancellationToken)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                var companySlug = parts[0];
                var postingId = parts[1];
                var apiUrl = $"https://api.lever.co/v0/postings/{Uri.EscapeDataString(companySlug)}/{Uri.EscapeDataString(postingId)}";
                using var resp = await Http.GetAsync(apiUrl, cancellationToken);
                if (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.Gone)
                {
                    return new ScoutVerifiedPosting(url, "Lever", searchResult.Title, PrettifySlug(companySlug), "", "", "", "", IsClosed: true);
                }
                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadAsStringAsync(cancellationToken);
                    var parsed = ParseLeverJobJson(url, companySlug, json);
                    if (parsed is not null)
                    {
                        return parsed;
                    }
                }
            }
        }

        return await FetchHtmlJsonLdPostingAsync("Lever", url, searchResult, cancellationToken);
    }

    private static async Task<ScoutVerifiedPosting?> FetchIcimsPostingAsync(
        string url,
        SearchEngineResult searchResult,
        CancellationToken cancellationToken)
    {
        var iframeUrl = url.Contains("in_iframe=", StringComparison.OrdinalIgnoreCase)
            ? url
            : (url.Contains('?') ? $"{url}&in_iframe=1" : $"{url}?in_iframe=1");
        return await FetchHtmlJsonLdPostingAsync("Icims", iframeUrl, searchResult, cancellationToken, canonicalUrlOverride: url);
    }

    private static async Task<ScoutVerifiedPosting?> FetchHtmlJsonLdPostingAsync(
        string platform,
        string fetchUrl,
        SearchEngineResult searchResult,
        CancellationToken cancellationToken,
        string? canonicalUrlOverride = null)
    {
        using var resp = await Http.GetAsync(fetchUrl, cancellationToken);
        if (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.Gone)
        {
            return new ScoutVerifiedPosting(canonicalUrlOverride ?? fetchUrl, platform, searchResult.Title, "", "", "", "", "", IsClosed: true);
        }
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var html = await resp.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(html) ||
            html.Contains("cf-turnstile", StringComparison.OrdinalIgnoreCase) ||
            html.Contains("aws-waf", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var finalUrl = canonicalUrlOverride ?? resp.RequestMessage?.RequestUri?.ToString() ?? fetchUrl;
        var ld = TryParseJobPostingJsonLd(html);
        var plainBody = HtmlToPlainText(html);

        var title = !string.IsNullOrWhiteSpace(ld?.Title) ? ld!.Title : CleanSearchTitle(searchResult.Title, platform);
        var company = !string.IsNullOrWhiteSpace(ld?.Company) ? ld!.Company : ExtractCompanyFromUrl(finalUrl);
        var location = !string.IsNullOrWhiteSpace(ld?.Location) ? ld!.Location : ExtractMetaLocationHint(html, searchResult.Snippet);
        var remoteType = ld?.RemoteType ?? "";
        var description = !string.IsNullOrWhiteSpace(ld?.Description) ? ld!.Description : plainBody;
        var posted = ld?.DatePosted ?? ExtractDatePrefixFromSnippet(searchResult.Snippet);

        return new ScoutVerifiedPosting(
            Url: finalUrl,
            Platform: platform,
            Title: title,
            Company: company,
            Location: location,
            RemoteType: remoteType,
            JobDescription: description,
            PostedHint: posted,
            IsClosed: JobClosedPattern.IsMatch(plainBody));
    }

    private sealed record JsonLdJobInfo(string Title, string Company, string Location, string RemoteType, string Description, string DatePosted);

    private static JsonLdJobInfo? TryParseJobPostingJsonLd(string html)
    {
        var scriptMatches = Regex.Matches(
            html,
            @"<script[^>]*type\s*=\s*[""']application/ld\+json[""'][^>]*>(?<json>[\s\S]*?)</script>",
            RegexOptions.IgnoreCase);

        foreach (Match match in scriptMatches)
        {
            var rawJson = match.Groups["json"].Value.Trim();
            if (string.IsNullOrWhiteSpace(rawJson)) continue;
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                var found = FindJobPostingElement(doc.RootElement);
                if (found is null) continue;

                var el = found.Value;
                var title = ReadJsonString(el, "title");
                var company = "";
                if (el.TryGetProperty("hiringOrganization", out var org) && org.ValueKind == JsonValueKind.Object)
                {
                    company = ReadJsonString(org, "name");
                }

                var remoteType = ReadJsonString(el, "jobLocationType");
                if (remoteType.Equals("TELECOMMUTE", StringComparison.OrdinalIgnoreCase))
                {
                    remoteType = "Remote";
                }

                var locations = new List<string>();
                if (el.TryGetProperty("jobLocation", out var jobLoc))
                {
                    CollectJsonLdLocations(jobLoc, locations);
                }
                if (el.TryGetProperty("applicantLocationRequirements", out var appLoc))
                {
                    CollectJsonLdLocations(appLoc, locations);
                }

                var desc = HtmlToPlainText(WebUtility.HtmlDecode(ReadJsonString(el, "description")));
                if (el.TryGetProperty("baseSalary", out var baseSal) && baseSal.ValueKind == JsonValueKind.Object)
                {
                    var currency = ReadJsonString(baseSal, "currency");
                    if (baseSal.TryGetProperty("value", out var val) && val.ValueKind == JsonValueKind.Object)
                    {
                        var minVal = val.TryGetProperty("minValue", out var mn) ? mn.ToString() : "";
                        var maxVal = val.TryGetProperty("maxValue", out var mx) ? mx.ToString() : "";
                        if (!string.IsNullOrWhiteSpace(minVal) && !string.IsNullOrWhiteSpace(maxVal))
                        {
                            desc = $"Base Salary: {currency} ${minVal} - ${maxVal}\n\n{desc}";
                        }
                    }
                }

                return new JsonLdJobInfo(
                    Title: title,
                    Company: company,
                    Location: string.Join("; ", locations.Distinct(StringComparer.OrdinalIgnoreCase)),
                    RemoteType: remoteType,
                    Description: desc,
                    DatePosted: ReadJsonString(el, "datePosted"));
            }
            catch (JsonException)
            {
            }
        }

        return null;
    }

    private static JsonElement? FindJobPostingElement(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("@type", out var t))
            {
                var typeStr = t.ValueKind == JsonValueKind.String ? (t.GetString() ?? "") : t.ToString();
                if (typeStr.Contains("JobPosting", StringComparison.OrdinalIgnoreCase))
                {
                    return el;
                }
            }
            if (el.TryGetProperty("@graph", out var graph) && graph.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in graph.EnumerateArray())
                {
                    var hit = FindJobPostingElement(child);
                    if (hit is not null) return hit;
                }
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in el.EnumerateArray())
            {
                var hit = FindJobPostingElement(child);
                if (hit is not null) return hit;
            }
        }
        return null;
    }

    private static void CollectJsonLdLocations(JsonElement node, List<string> target)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in node.EnumerateArray())
            {
                CollectJsonLdLocations(child, target);
            }
            return;
        }
        if (node.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var name = ReadJsonString(node, "name");
        if (!string.IsNullOrWhiteSpace(name))
        {
            target.Add(name);
        }

        if (node.TryGetProperty("address", out var addr) && addr.ValueKind == JsonValueKind.Object)
        {
            var parts = new[]
            {
                ReadJsonString(addr, "addressLocality"),
                ReadJsonString(addr, "addressRegion"),
                ReadJsonString(addr, "addressCountry")
            }.Where(p => !string.IsNullOrWhiteSpace(p));
            var joined = string.Join(", ", parts);
            if (!string.IsNullOrWhiteSpace(joined))
            {
                target.Add(joined);
            }
        }
    }

    private static async Task<string?> ResolveOutboundRedirectAsync(string url, CancellationToken cancellationToken)
    {
        var unwrapped = SearchEngineFallbackHelper.UnwrapSearchResultUrl(url);
        if (!string.IsNullOrWhiteSpace(unwrapped) &&
            Uri.TryCreate(unwrapped, UriKind.Absolute, out var unwrappedUri) &&
            !SearchEngineFallbackHelper.IsSearchEngineHost(unwrappedUri.Host))
        {
            return unwrapped;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var finalUri = resp.RequestMessage?.RequestUri;
            if (finalUri is not null && !SearchEngineFallbackHelper.IsSearchEngineHost(finalUri.Host))
            {
                return finalUri.ToString();
            }
        }
        catch
        {
        }

        return null;
    }

    private static bool IsCandidateJobPostingUrl(string platform, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }
        var path = uri.AbsolutePath;
        return platform.ToLowerInvariant() switch
        {
            "workday" => uri.Host.EndsWith("myworkdayjobs.com", StringComparison.OrdinalIgnoreCase) &&
                         path.Contains("/job/", StringComparison.OrdinalIgnoreCase) &&
                         !path.Contains("/refreshFacet/", StringComparison.OrdinalIgnoreCase),
            "greenhouse" => uri.Host.Contains("greenhouse.io", StringComparison.OrdinalIgnoreCase) &&
                            Regex.IsMatch(path, @"^/[^/]+/jobs/\d+", RegexOptions.IgnoreCase),
            "lever" => uri.Host.Contains("lever.co", StringComparison.OrdinalIgnoreCase) &&
                       path.Split('/', StringSplitOptions.RemoveEmptyEntries).Length >= 2,
            "ashby" => uri.Host.Contains("ashbyhq.com", StringComparison.OrdinalIgnoreCase) &&
                       path.Split('/', StringSplitOptions.RemoveEmptyEntries).Length >= 2,
            "icims" => uri.Host.EndsWith("icims.com", StringComparison.OrdinalIgnoreCase) &&
                       Regex.IsMatch(path, @"/jobs/\d+", RegexOptions.IgnoreCase),
            _ => true
        };
    }

    private static string ExtractCompanyFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "";
        }

        var host = uri.Host.ToLowerInvariant();
        if (host.EndsWith("myworkdayjobs.com"))
        {
            return PrettifySlug(host.Split('.')[0]);
        }
        if (host.EndsWith("icims.com"))
        {
            var sub = host.Split('.')[0];
            sub = Regex.Replace(sub, @"^(?:careers|jobs|apply|talent)[-_]?", "", RegexOptions.IgnoreCase);
            return PrettifySlug(sub);
        }
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0)
        {
            return PrettifySlug(parts[0]);
        }
        return PrettifySlug(host.Split('.')[0]);
    }

    private static string ExtractMetaLocationHint(string html, string? snippet)
    {
        var ogDesc = Regex.Match(html, @"<meta[^>]+(?:name|property)=[""'](?:og:description|description)[""'][^>]+content=[""'](?<c>[^""']+)[""']", RegexOptions.IgnoreCase);
        var candidate = ogDesc.Success ? WebUtility.HtmlDecode(ogDesc.Groups["c"].Value) : (snippet ?? "");
        var loc = RemoteLocationFilter.ExtractRemoteLabelFromCardText(candidate);
        return loc ?? "";
    }

    private static string ExtractDatePrefixFromSnippet(string? snippet)
    {
        if (string.IsNullOrWhiteSpace(snippet)) return "";
        var idx = snippet.IndexOf(" — ", StringComparison.Ordinal);
        return idx > 0 && idx < 40 ? snippet[..idx].Trim() : "";
    }

    private static string CleanSearchTitle(string title, string platform)
    {
        var clean = CleanText(title);
        clean = Regex.Replace(clean, @"\s*[-|–—]\s*(?:Myworkdayjobs\.com|Workday|Greenhouse|Lever|Ashby|iCIMS).*$", "", RegexOptions.IgnoreCase).Trim();
        return string.IsNullOrWhiteSpace(clean) ? $"{platform} Job" : clean;
    }

    private static string PrettifySlug(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return "";
        var spaced = Regex.Replace(slug, @"[-_]+", " ").Trim();
        if (spaced.Length <= 4) return spaced.ToUpperInvariant();
        return Regex.Replace(spaced, @"\b[a-z]", m => m.Value.ToUpperInvariant());
    }

    private static string ReadJsonString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var val))
        {
            return "";
        }
        return val.ValueKind == JsonValueKind.String ? (val.GetString() ?? "").Trim() : "";
    }

    private static string HtmlToPlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var noScripts = Regex.Replace(html, @"<(?:script|style|noscript)[^>]*>[\s\S]*?</(?:script|style|noscript)>", " ", RegexOptions.IgnoreCase);
        var withBreaks = Regex.Replace(noScripts, @"<(?:br|/p|/div|/li|/h[1-6])[^>]*>", "\n", RegexOptions.IgnoreCase);
        var stripped = Regex.Replace(withBreaks, @"<[^>]+>", " ");
        var decoded = WebUtility.HtmlDecode(stripped);
        var lines = decoded.Split('\n')
            .Select(l => Regex.Replace(l, @"\s+", " ").Trim())
            .Where(l => l.Length > 0);
        return string.Join("\n", lines);
    }

    private static string CleanText(string? text) =>
        Regex.Replace(text ?? "", @"\s+", " ").Trim();

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        return client;
    }
}
