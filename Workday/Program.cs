using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

internal static class Program
{
    private const string RequiredTargetDomain = "myworkdayjobs.com";
    private const string SearchQuery = "site:myworkdayjobs.com \"Software Engineer\" \"Remote\"";
    private static readonly string[] SerperSearchQueries =
    [
        "site:myworkdayjobs.com \"Software Engineer\" \"Remote\"",
        "site:myworkdayjobs.com \"Senior Software Engineer\" \"Remote\"",
        "site:myworkdayjobs.com \"Staff Software Engineer\" \"Remote\"",
        "site:myworkdayjobs.com \"Principal Software Engineer\" \"Remote\"",
        "site:myworkdayjobs.com \"Full Stack\" \"Engineer\" \"Remote\"",
        "site:myworkdayjobs.com \"Backend\" \"Engineer\" \"Remote\"",
        "site:myworkdayjobs.com \"Cloud\" \"Software Engineer\" \"Remote\""
    ];
    private const string GoogleBaseSearchUrl =
        "https://www.google.com/search?q=site:myworkdayjobs.com+%22Software+Engineer%22+%22Remote%22";
    private const string GoogleSearchUrl =
        GoogleBaseSearchUrl + "&source=lnt&tbs=qdr:d14";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Regex GoogleInternalHost = new(
        @"(?:^|\.)(?:google\.[a-z.]+|googleusercontent\.com|gstatic\.com|googleapis\.com)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex JobClosedText = new(
        @"job\s+(?:is\s+)?no\s+longer\s+available|position\s+has\s+been\s+filled|the\s+page\s+you\s+are\s+looking\s+for\s+doesn'?t\s+exist|this\s+job\s+posting\s+has\s+expired|job\s+not\s+found",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AlreadyAppliedText = new(
        @"you(?:'ve|\s+have)\s+already\s+applied|already\s+applied\s+(?:to|for)\s+this\s+(?:job|position)|application\s+already\s+submitted",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ConfirmationText = new(
        @"application\s+(?:has\s+been\s+|was\s+)?(?:submitted|sent|received)|thank(?:s|\s+you)\s+for\s+(?:applying|your\s+interest|submitting)|we\s+have\s+received\s+your\s+application|successfully\s+submitted|your\s+application\s+is\s+complete|congratulations|you(?:'ve|\s+have)\s+(?:successfully\s+)?applied|application\s+submitted",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EmailVerificationText = new(
        @"verify\s+your\s+(?:email|account)|email\s+has\s+been\s+sent|verification\s+(?:email|link|code)|check\s+your\s+email|activate\s+your\s+account|sent\s+(?:you\s+)?an?\s+email",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NonUsCountryOnlyPattern = new(
        @"\b(?:canada|ontario|toronto|vancouver|montreal|quebec|alberta|british\s+columbia|united\s+kingdom|uk|england|london|ireland|dublin|germany|berlin|munich|france|paris|spain|madrid|barcelona|poland|warsaw|krakow|netherlands|amsterdam|india|bengaluru|bangalore|hyderabad|pune|mumbai|australia|sydney|melbourne|singapore|japan|tokyo|mexico|brazil|costa\s+rica|colombia|philippines|manila|romania|czech|portugal|lisbon|italy|sweden|switzerland|israel|tel\s+aviv)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex UsLocationSignalPattern = new(
        @"\b(?:us|usa|u\.s\.a?\.?|united\s+states|remote\s*[-–—]\s*us|remote\s+us|us\s+remote|alabama|alaska|arizona|arkansas|california|colorado|connecticut|delaware|florida|georgia|hawaii|idaho|illinois|indiana|iowa|kansas|kentucky|louisiana|maine|maryland|massachusetts|michigan|minnesota|mississippi|missouri|montana|nebraska|nevada|new\s+hampshire|new\s+jersey|new\s+mexico|new\s+york|north\s+carolina|north\s+dakota|ohio|oklahoma|oregon|pennsylvania|rhode\s+island|south\s+carolina|south\s+dakota|tennessee|texas|utah|vermont|virginia|washington|west\s+virginia|wisconsin|wyoming|district\s+of\s+columbia)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PreferredSubmitButtonName = new(
        @"^\s*(?:submit(?:\s+application)?|finish(?:\s+application)?|complete\s+application)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NextButtonName = new(
        @"^\s*(?:save\s+and\s+continue|continue|next|review|proceed)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static async Task<int> Main(string[] args)
    {
        string? directTestUrl = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i]?.Trim() ?? "";
            if ((arg.Equals("--url", StringComparison.OrdinalIgnoreCase) || arg.Equals("-u", StringComparison.OrdinalIgnoreCase)) &&
                i + 1 < args.Length)
            {
                directTestUrl = args[++i]?.Trim();
                break;
            }
            if (arg.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                directTestUrl = arg;
                break;
            }
        }
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WorkdayJobSearch");
        var profileDirectory = Path.Combine(dataDirectory, "PlaywrightProfile");
        var appliedJobsPath = Path.Combine(dataDirectory, "applied-jobs.json");
        var personalProfilePath = PersonalProfile.FindPath(Environment.CurrentDirectory, AppContext.BaseDirectory);
        var personalProfile = await PersonalProfile.LoadAsync(personalProfilePath);
        var projectRoot = Path.GetDirectoryName(personalProfilePath)!;
        using var logTee = ConsoleLogTee.Attach(projectRoot, "Workday");
        var runnerDirectory = Path.Combine(projectRoot, "Workday");
        var resumePath = Path.Combine(projectRoot, "resume.md");
        var resumeText = File.Exists(resumePath) ? await File.ReadAllTextAsync(resumePath) : "";
        LoadDotEnv(Path.Combine(runnerDirectory, ".env"));
        LoadDotEnv(Path.Combine(projectRoot, ".env"));

        var workdayEmail = Environment.GetEnvironmentVariable("WORKDAY_EMAIL")?.Trim();
        if (string.IsNullOrWhiteSpace(workdayEmail))
        {
            workdayEmail = personalProfile?.Email?.Trim();
        }
        var workdayPassword = Environment.GetEnvironmentVariable("WORKDAY_PASSWORD")?.Trim();

        LocalModelAnswerClient? localModel = null;
        var modelConfiguration = LocalModelConfiguration.FromEnvironment();
        if (modelConfiguration is not null)
        {
            localModel = new LocalModelAnswerClient(modelConfiguration);
            try
            {
                if (!await localModel.IsAvailableAsync(cancellation.Token))
                {
                    Console.WriteLine("The configured local model endpoint is unavailable; resume-grounded drafts are disabled for this run.");
                    localModel.Dispose();
                    localModel = null;
                }
            }
            catch (HttpRequestException)
            {
                Console.WriteLine("The configured local model endpoint is unavailable; resume-grounded drafts are disabled for this run.");
                localModel?.Dispose();
                localModel = null;
            }
        }
        else
        {
            Console.WriteLine("No local model configured; unsupported questions will prompt interactively or wait for manual review.");
        }

        Directory.CreateDirectory(profileDirectory);
        var appliedJobs = await LoadAppliedJobsAsync(appliedJobsPath);
        var learnedLogic = await LearnedLogicStore.LoadAsync();
        if (!string.IsNullOrWhiteSpace(workdayEmail))
        {
            foreach (var appliedUrl in appliedJobs)
            {
                await learnedLogic.RecordRegisteredAccountAsync(appliedUrl, workdayEmail);
            }
        }
        Console.WriteLine($"Applied Workday jobs are tracked in {appliedJobsPath} ({appliedJobs.Count} recorded).");
        Console.WriteLine($"Registered employer accounts tracked in {learnedLogic.FilePath} ({learnedLogic.RegisteredAccountCount} host(s)).");
        Console.WriteLine(string.IsNullOrWhiteSpace(workdayEmail) || string.IsNullOrWhiteSpace(workdayPassword)
            ? "Warning: WORKDAY_EMAIL or WORKDAY_PASSWORD is missing in .env; Workday account creation/sign-in will need manual entry."
            : $"Workday account credentials loaded for {workdayEmail} (from .env).");

        IPlaywright? playwright = null;
        IBrowserContext? context = null;
        TaskCompletionSource? browserClosed = null;
        ResumeTailorService? resumeTailor = null;
        IPage? activePage = null;
        var keepOpenReason = "Workday runner finished.";

        try
        {
            playwright = await Playwright.CreateAsync();
            context = await playwright.Chromium.LaunchPersistentContextAsync(
                profileDirectory,
                new BrowserTypeLaunchPersistentContextOptions { Headless = false, Timeout = 0 });
            NoTimeoutPlaywright.Configure(context);
            browserClosed = NoTimeoutPlaywright.TrackBrowserClose(context);
            resumeTailor = await ResumeTailorService.CreateAsync(projectRoot, personalProfile, playwright);

            var searchPage = context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
            NoTimeoutPlaywright.Configure(searchPage);
            activePage = searchPage;

            if (!string.IsNullOrWhiteSpace(directTestUrl))
            {
                Console.WriteLine($"Running Workday runner in direct URL test mode: {directTestUrl}");
                var testCompany = ExtractCompanyFromWorkdayHost(directTestUrl);
                var testListing = new JobListing(
                    CanonicalizeWorkdayJobUrl(directTestUrl),
                    directTestUrl,
                    string.IsNullOrWhiteSpace(testCompany) ? "Workday Test Job" : $"Workday Test Job ({testCompany})",
                    testCompany,
                    "");

                await searchPage.GotoAsync(directTestUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                await searchPage.BringToFrontAsync();
                await WaitForWorkdayPageHydrationAsync(searchPage, cancellation.Token);
                await CookieBannerAssistant.DismissIfPresentAsync(searchPage, maxAttempts: 3);

                var resolvedKey = CanonicalizeWorkdayJobUrl(searchPage.Url);
                var resolvedCompany = !string.IsNullOrWhiteSpace(testListing.Company)
                    ? testListing.Company
                    : ExtractCompanyFromWorkdayHost(searchPage.Url);
                var resolvedTitle = await ReadWorkdayJobTitleAsync(searchPage) ?? testListing.Title;
                var effectiveListing = testListing with { Key = resolvedKey, Url = searchPage.Url, Title = resolvedTitle, Company = resolvedCompany };
                Console.WriteLine($"  Landed on: {searchPage.Url} ({effectiveListing.DisplayName})");

                JobTailoringContext? tailoringContext = null;
                if (resumeTailor is not null)
                {
                    var (jdText, extractedCompany) = await JobDescriptionExtractor.ExtractFromPageAsync(searchPage, "Workday", effectiveListing.Title);
                    var effectiveCompany = string.IsNullOrWhiteSpace(effectiveListing.Company) ? extractedCompany : effectiveListing.Company;
                    tailoringContext = new JobTailoringContext("Workday", effectiveListing.Title, effectiveCompany, searchPage.Url, jdText);
                }

                var tailoredResumeHolder = new TailoredResumeHolder();
                var continueFilling = true;
                while (continueFilling)
                {
                    continueFilling = false;
                    var outcome = await ApplyOnWorkdayAsync(
                        searchPage,
                        effectiveListing,
                        workdayEmail,
                        workdayPassword,
                        personalProfile,
                        localModel,
                        resumeText,
                        personalProfile?.ResumeFile,
                        resumeTailor,
                        tailoringContext,
                        tailoredResumeHolder,
                        learnedLogic,
                        projectRoot,
                        cancellation.Token);

                    if (outcome == ApplicationOutcome.SubmittedConfirmed)
                    {
                        appliedJobs.Add(resolvedKey);
                        await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                        Console.WriteLine($"Workday confirmed application submission for {effectiveListing.DisplayName}. Recorded as applied.");
                        break;
                    }
                    if (outcome == ApplicationOutcome.AlreadyApplied)
                    {
                        appliedJobs.Add(resolvedKey);
                        await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                        Console.WriteLine($"Workday indicated already applied for {effectiveListing.DisplayName}. Recorded.");
                        break;
                    }
                    if (outcome == ApplicationOutcome.TimedOutWaitingForInput)
                    {
                        Console.WriteLine($"Timed out waiting for input on {effectiveListing.DisplayName}; leaving browser open.");
                        break;
                    }

                    Console.WriteLine(outcome == ApplicationOutcome.SubmittedUnconfirmed
                        ? "Clicked Submit, but no confirmation message was detected yet. Review the Workday tab."
                        : "Leaving the Workday application tab open for your review.");
                    Console.WriteLine("After submitting, type A and press Enter to record it. Type C to continue filling out the application, S to skip, or just press Enter to leave it unrecorded (auto-skips after 30 minutes).");
                    Console.Write("\a");

                    var decision = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellation.Token);
                    if (decision.TimedOut || decision.EndOfStream)
                    {
                        break;
                    }
                    var trimmed = (decision.Value ?? "").Trim();
                    if (trimmed.Equals("C", StringComparison.OrdinalIgnoreCase))
                    {
                        var newestTab = context.Pages.LastOrDefault(p => !p.IsClosed);
                        if (newestTab is not null)
                        {
                            searchPage = newestTab;
                            activePage = searchPage;
                            await searchPage.BringToFrontAsync();
                        }
                        Console.WriteLine("Continuing to fill out the Workday application...");
                        continueFilling = true;
                        continue;
                    }
                    if (trimmed.Equals("A", StringComparison.OrdinalIgnoreCase))
                    {
                        appliedJobs.Add(resolvedKey);
                        await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                        Console.WriteLine($"Recorded {effectiveListing.DisplayName} as applied.");
                    }
                }

                keepOpenReason = $"Finished direct Workday test for {effectiveListing.DisplayName}; keeping browser open.";
                return 0;
            }

            var useSerperApi = SearchEngineFallbackHelper.HasSerperApiKey;
            var activeSerperTbs = "qdr:d14";
            var serperQueryIndex = 0;
            if (useSerperApi)
            {
                Console.WriteLine($"Using Serper Google Search API (Past 14 days) across {SerperSearchQueries.Length} queries; starting with: {SerperSearchQueries[serperQueryIndex]}");
            }
            else
            {
                Console.WriteLine("Tip: Add SERPER_API_KEY=... to .env (2,500 free Google searches at https://serper.dev) for full Past-24h Google results with zero CAPTCHAs.");
                await SearchEngineFallbackHelper.OpenPrimaryOrFallbackSearchAsync(searchPage, SearchQuery, RequiredTargetDomain, cancellation.Token);
            }

            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pageNumber = 1;

            while (!cancellation.Token.IsCancellationRequested && !searchPage.IsClosed)
            {
                List<JobListing> listings;
                var serperRawCount = 0;
                if (useSerperApi)
                {
                    var activeQuery = SerperSearchQueries[serperQueryIndex];
                    var (serperResults, rawCount, resolvedTbs) = await SearchEngineFallbackHelper.SearchViaSerperAsync(
                        activeQuery,
                        RequiredTargetDomain,
                        activeSerperTbs,
                        pageNumber,
                        num: 10,
                        cancellation.Token);
                    serperRawCount = rawCount;
                    activeSerperTbs = resolvedTbs;
                    listings = BuildWorkdayListingsFromResults(serperResults);
                    var unseenSerper = listings.Where(l => !seenKeys.Contains(l.Key)).ToList();
                    Console.WriteLine($"Serper Google Search [{serperQueryIndex + 1}/{SerperSearchQueries.Length}] ({activeSerperTbs}) page {pageNumber}: found {listings.Count} Workday job link(s); {unseenSerper.Count} new.");
                    if (listings.Count == 0 && serperRawCount == 0 && pageNumber == 1 && serperQueryIndex == 0)
                    {
                        Console.WriteLine("Serper returned 0 results; falling back to browser search...");
                        useSerperApi = false;
                        await SearchEngineFallbackHelper.OpenPrimaryOrFallbackSearchAsync(searchPage, SearchQuery, RequiredTargetDomain, cancellation.Token);
                        listings = await ReadGoogleWorkdayListingsAsync(searchPage);
                    }
                }
                else
                {
                    if (!await WaitForGoogleCaptchaIfPresentAsync(searchPage, cancellation.Token))
                    {
                        break;
                    }

                    listings = await ReadGoogleWorkdayListingsAsync(searchPage);
                    if (listings.Count == 0 && pageNumber == 1)
                    {
                        if (await SearchEngineFallbackHelper.OpenPrimaryOrFallbackSearchAsync(searchPage, SearchQuery, RequiredTargetDomain, cancellation.Token))
                        {
                            listings = await ReadGoogleWorkdayListingsAsync(searchPage);
                        }
                    }
                    var unseenBrowser = listings.Where(l => !seenKeys.Contains(l.Key)).ToList();
                    var engineName = SearchEngineFallbackHelper.GetActiveEngineName(searchPage.Url);
                    Console.WriteLine($"{engineName} results page {pageNumber}: found {listings.Count} Workday job link(s); {unseenBrowser.Count} new.");
                }
                var unseen = listings.Where(l => !seenKeys.Contains(l.Key)).ToList();

                if (listings.Count == 0 && pageNumber == 1)
                {
                    await ReportGoogleDiagnosticsAsync(searchPage);
                }

                foreach (var listing in unseen)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    seenKeys.Add(listing.Key);

                    if (IsAlreadyAppliedWorkdayJob(appliedJobs, listing.Key))
                    {
                        Console.WriteLine($"Skipping previously recorded Workday application: {listing.DisplayName}");
                        continue;
                    }

                    var excludedKeyword = ExcludedJobTitleFilter.FindExcludedKeyword(listing.Title);
                    if (excludedKeyword is not null)
                    {
                        Console.WriteLine($"Skipping excluded title keyword '{excludedKeyword}': {listing.DisplayName}");
                        continue;
                    }

                    if (!MinimumSalaryFilter.MeetsMinimumSalary(listing.Snippet, out _, out var snippetMaxSalary, out var snippetSalaryText))
                    {
                        var reason = snippetMaxSalary > 0
                            ? $"{snippetSalaryText}, max ${snippetMaxSalary:N0}"
                            : snippetSalaryText;
                        Console.WriteLine($"Skipping listing with salary range below ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0} ({reason}): {listing.DisplayName}");
                        continue;
                    }

                    Console.WriteLine();
                    Console.WriteLine($"Opening Workday job in a new tab: {listing.DisplayName}");

                    var jobPage = await context.NewPageAsync();
                    NoTimeoutPlaywright.Configure(jobPage);
                    await jobPage.BringToFrontAsync();
                    activePage = jobPage;
                    var keepCurrentJobTab = false;
                    var resolvedKey = listing.Key;

                    try
                    {
                        var gotoOptions = new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 };
                        if (!string.IsNullOrWhiteSpace(searchPage.Url) &&
                            searchPage.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        {
                            gotoOptions.Referer = searchPage.Url;
                        }
                        await jobPage.GotoAsync(listing.Url, gotoOptions);
                        await WaitForGoogleRedirectSettleAsync(jobPage, cancellation.Token);
                        await jobPage.BringToFrontAsync();
                        await WaitForWorkdayPageHydrationAsync(jobPage, cancellation.Token);
                        await CookieBannerAssistant.DismissIfPresentAsync(jobPage, maxAttempts: 3);

                        resolvedKey = CanonicalizeWorkdayJobUrl(jobPage.Url);
                        var resolvedCompany = !string.IsNullOrWhiteSpace(listing.Company)
                            ? listing.Company
                            : ExtractCompanyFromWorkdayHost(jobPage.Url);
                        Console.WriteLine($"  Landed on: {jobPage.Url}");

                        // If Google linked directly to .../apply or .../apply/autofillWithResume, open the base job posting first
                        // so we can read its full location, salary, and job description for resume tailoring.
                        if (Regex.IsMatch(jobPage.Url, @"/apply(?:[/?#]|$)", RegexOptions.IgnoreCase) &&
                            !string.Equals(resolvedKey, jobPage.Url, StringComparison.OrdinalIgnoreCase))
                        {
                            Console.WriteLine($"  Opening base Workday job posting first: {resolvedKey}");
                            await jobPage.GotoAsync(resolvedKey, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                            await WaitForWorkdayPageHydrationAsync(jobPage, cancellation.Token);
                            await CookieBannerAssistant.DismissIfPresentAsync(jobPage, maxAttempts: 2);
                        }

                        if (Regex.IsMatch(jobPage.Url, @"/refreshFacet/|/userHome(?:[/?#]|$)", RegexOptions.IgnoreCase) ||
                            (!jobPage.Url.Contains("/job/", StringComparison.OrdinalIgnoreCase) &&
                             await FindWorkdayApplyButtonAsync(jobPage) is null))
                        {
                            Console.WriteLine($"Skipping non-job Workday search/portal page: {jobPage.Url}");
                            continue;
                        }

                        if (IsAlreadyAppliedWorkdayJob(appliedJobs, resolvedKey))
                        {
                            Console.WriteLine($"Skipping previously recorded Workday application: {listing.DisplayName}");
                            continue;
                        }

                        var bodyText = await NoTimeoutPlaywright.SafeGetBodyTextAsync(jobPage);
                        if (JobClosedText.IsMatch(bodyText))
                        {
                            Console.WriteLine($"Skipping closed/unavailable Workday posting: {listing.DisplayName}");
                            continue;
                        }

                        if (AlreadyAppliedText.IsMatch(bodyText))
                        {
                            Console.WriteLine($"Workday shows already applied: {listing.DisplayName}");
                            appliedJobs.Add(resolvedKey);
                            await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                            continue;
                        }

                        var resolvedTitle = await ReadWorkdayJobTitleAsync(jobPage) ?? listing.Title;
                        var titleExcluded = ExcludedJobTitleFilter.FindExcludedKeyword(resolvedTitle);
                        if (titleExcluded is not null)
                        {
                            Console.WriteLine($"Skipping excluded title keyword '{titleExcluded}': {resolvedTitle}");
                            continue;
                        }

                        var locationText = await ReadWorkdayLocationAsync(jobPage);
                        if (!IsEligibleWorkdayLocation(locationText, bodyText, jobPage.Url, resolvedTitle, listing.Snippet))
                        {
                            var shownLocation = string.IsNullOrWhiteSpace(locationText) ? "(unspecified)" : locationText;
                            Console.WriteLine($"Skipping non-US / non-remote Workday listing ('{shownLocation}'): {resolvedTitle}");
                            continue;
                        }
                        Console.WriteLine($"Verified Workday location: '{(string.IsNullOrWhiteSpace(locationText) ? "Remote (from URL/title)" : locationText)}'");

                        var salaryCheckText = $"{listing.Snippet}\n{bodyText}";
                        if (!MinimumSalaryFilter.MeetsMinimumSalary(salaryCheckText, out var minSalary, out var maxSalary, out var salarySnippet))
                        {
                            var reason = maxSalary > 0
                                ? $"{salarySnippet} (max ${maxSalary:N0})"
                                : salarySnippet;
                            Console.WriteLine($"Skipping listing with salary range below ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0} ({reason}): {resolvedTitle}");
                            continue;
                        }
                        Console.WriteLine(string.IsNullOrWhiteSpace(salarySnippet)
                            ? $"No USD salary listed; proceeding under ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0} range-or-unlisted rule."
                            : $"Verified salary includes/exceeds ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0}: {salarySnippet} (${minSalary:N0}–${maxSalary:N0})");

                        var effectiveListing = listing with { Key = resolvedKey, Url = jobPage.Url, Title = resolvedTitle, Company = resolvedCompany };

                        JobTailoringContext? tailoringContext = null;
                        if (resumeTailor is not null)
                        {
                            var (jdText, extractedCompany) = await JobDescriptionExtractor.ExtractFromPageAsync(jobPage, "Workday", effectiveListing.Title);
                            var effectiveCompany = string.IsNullOrWhiteSpace(effectiveListing.Company) ? extractedCompany : effectiveListing.Company;
                            tailoringContext = new JobTailoringContext("Workday", effectiveListing.Title, effectiveCompany, jobPage.Url, jdText);
                        }

                        var tailoredResumeHolder = new TailoredResumeHolder();

                        var continueFilling = true;
                        while (continueFilling)
                        {
                            continueFilling = false;
                            var outcome = await ApplyOnWorkdayAsync(
                                jobPage,
                                effectiveListing,
                                workdayEmail,
                                workdayPassword,
                                personalProfile,
                                localModel,
                                resumeText,
                                personalProfile?.ResumeFile,
                                resumeTailor,
                                tailoringContext,
                                tailoredResumeHolder,
                                learnedLogic,
                                projectRoot,
                                cancellation.Token);

                            if (outcome == ApplicationOutcome.SubmittedConfirmed)
                            {
                                appliedJobs.Add(resolvedKey);
                                await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                                Console.WriteLine($"Workday confirmed application submission for {effectiveListing.DisplayName}. Recorded as applied.");
                                break;
                            }

                            if (outcome == ApplicationOutcome.AlreadyApplied)
                            {
                                appliedJobs.Add(resolvedKey);
                                await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                                Console.WriteLine($"Workday indicated already applied for {effectiveListing.DisplayName}. Recorded.");
                                break;
                            }

                            if (outcome == ApplicationOutcome.TimedOutWaitingForInput)
                            {
                                keepCurrentJobTab = true;
                                Console.WriteLine($"Keeping tab open for {effectiveListing.DisplayName} and moving on to the next listing after 30 minutes without input.");
                                break;
                            }

                            Console.WriteLine(outcome == ApplicationOutcome.SubmittedUnconfirmed
                                ? "Clicked Submit, but no confirmation message was detected yet. Review the Workday tab."
                                : "Leaving the Workday application tab open for your review.");
                            Console.WriteLine("After submitting, type A and press Enter to record it. Type C to continue filling out the application, S to skip, or just press Enter to leave it unrecorded (auto-skips after 30 minutes).");
                            Console.Write("\a");

                            var decision = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellation.Token);
                            if (decision.TimedOut)
                            {
                                keepCurrentJobTab = true;
                                Console.WriteLine("No input received for 30 minutes; keeping this Workday tab open and moving on to the next listing.");
                                break;
                            }
                            if (decision.EndOfStream)
                            {
                                keepCurrentJobTab = true;
                                keepOpenReason = "Input stream closed while waiting for manual confirmation; leaving browser open.";
                                return 0;
                            }

                            var trimmed = (decision.Value ?? "").Trim();
                            if (trimmed.Equals("C", StringComparison.OrdinalIgnoreCase))
                            {
                                var newestTab = context.Pages.LastOrDefault(p => p != searchPage && !p.IsClosed);
                                if (newestTab is not null)
                                {
                                    jobPage = newestTab;
                                    activePage = jobPage;
                                }
                                if (!jobPage.IsClosed)
                                {
                                    await jobPage.BringToFrontAsync();
                                }
                                Console.WriteLine("Continuing to fill out the Workday application...");
                                continueFilling = true;
                                continue;
                            }
                            if (trimmed.Equals("A", StringComparison.OrdinalIgnoreCase))
                            {
                                appliedJobs.Add(resolvedKey);
                                await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                                Console.WriteLine($"Recorded {effectiveListing.DisplayName} as applied.");
                            }
                            else if (trimmed.Equals("S", StringComparison.OrdinalIgnoreCase))
                            {
                                Console.WriteLine($"Skipped {effectiveListing.DisplayName}.");
                            }
                            else
                            {
                                keepCurrentJobTab = true;
                            }
                        }
                    }
                    catch (PlaywrightException ex)
                    {
                        keepCurrentJobTab = true;
                        Console.WriteLine($"Error while processing {listing.DisplayName}: {ex.Message} (keeping tab open for inspection).");
                        await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(jobPage, projectRoot, "Workday", $"Playwright error on {listing.DisplayName}: {ex.Message}");
                    }
                    finally
                    {
                        if (!keepCurrentJobTab && !jobPage.IsClosed)
                        {
                            try
                            {
                                await jobPage.CloseAsync();
                            }
                            catch (PlaywrightException)
                            {
                            }
                        }
                        activePage = searchPage;
                    }
                }

                var movedToNextPage = useSerperApi
                    ? serperRawCount > 0 && pageNumber < 10
                    : await AdvanceGoogleNextPageAsync(searchPage, cancellation.Token);
                if (!movedToNextPage)
                {
                    if (useSerperApi && serperQueryIndex + 1 < SerperSearchQueries.Length)
                    {
                        serperQueryIndex++;
                        pageNumber = 1;
                        Console.WriteLine($"Moving automatically to next Workday search query ({serperQueryIndex + 1}/{SerperSearchQueries.Length}): {SerperSearchQueries[serperQueryIndex]}");
                        continue;
                    }

                    Console.WriteLine("Reached the end of all Workday search queries.");
                    Console.WriteLine(useSerperApi
                        ? "Press Enter to scan again from query 1, or type Q and press Enter to stop."
                        : "Adjust the search or scroll in the browser, then press Enter to scan again, or type Q and press Enter to stop.");
                    var nextAction = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellation.Token);
                    if (nextAction.EndOfStream || nextAction.TimedOut)
                    {
                        keepOpenReason = "Finished scanning Workday search results; leaving browser open.";
                        break;
                    }
                    if ((nextAction.Value ?? "").Trim().Equals("Q", StringComparison.OrdinalIgnoreCase))
                    {
                        keepOpenReason = "Stopped scanning at user request; leaving browser open.";
                        break;
                    }
                    if (useSerperApi)
                    {
                        serperQueryIndex = 0;
                        pageNumber = 1;
                    }
                    continue;
                }

                pageNumber++;
            }

            return 0;
        }
        catch (OperationCanceledException)
        {
            keepOpenReason = "Workday runner interrupted by Ctrl+C; keeping browser open.";
            return 0;
        }
        catch (Exception ex)
        {
            keepOpenReason = $"Workday runner encountered an error ({ex.Message}); keeping browser open.";
            Console.WriteLine(keepOpenReason);
            if (activePage is not null && !activePage.IsClosed)
            {
                await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(activePage, projectRoot, "Workday", ex.Message);
            }
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            localModel?.Dispose();
            resumeTailor?.Dispose();
            if (context is not null && browserClosed is not null)
            {
                await NoTimeoutPlaywright.KeepBrowserOpenUntilClosedAsync(context, browserClosed, keepOpenReason);
            }
            playwright?.Dispose();
        }
    }

    private static async Task<ApplicationOutcome> ApplyOnWorkdayAsync(
        IPage page,
        JobListing listing,
        string? workdayEmail,
        string? workdayPassword,
        PersonalProfile? personalProfile,
        LocalModelAnswerClient? localModel,
        string baseResumeText,
        string? baseResumePdfPath,
        ResumeTailorService? resumeTailor,
        JobTailoringContext? tailoringContext,
        TailoredResumeHolder tailoredResumeHolder,
        LearnedLogicStore learnedLogic,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        var jobPostingUrl = page.Url;
        var attemptedPreApplySignIn = false;
        var preApplyAuthInProgress = false;
        var clickedInitialApply = false;
        var authAttempts = 0;
        var triedSignInThisJob = false;
        var accountCreatedThisJob = false;
        var emailVerificationPrompted = false;
        var passwordResetTriggered = false;
        var resumeUploaded = false;
        var previousStepSignature = "";
        var sameStepRetries = 0;
        var lastAutoSaveAndContinueErrorKey = "";

        for (var step = 0; step < 22; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (page.IsClosed)
            {
                return ApplicationOutcome.NeedsManual;
            }

            await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 2);
            await WaitForWorkdayBusySpinnerToClearAsync(page, cancellationToken);

            var bodyText = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
            if (ConfirmationText.IsMatch(bodyText))
            {
                return ApplicationOutcome.SubmittedConfirmed;
            }
            if (AlreadyAppliedText.IsMatch(bodyText) || await HasWorkdayViewApplicationButtonAsync(page))
            {
                return ApplicationOutcome.AlreadyApplied;
            }

            // 1. Handle explicit Workday email-verification notices when we are NOT already signed in or in the application wizard.
            if (!emailVerificationPrompted &&
                EmailVerificationText.IsMatch(bodyText) &&
                !await IsWorkdaySignedInAsync(page, workdayEmail) &&
                !await IsWorkdayApplicationWizardVisibleAsync(page))
            {
                emailVerificationPrompted = true;
                Console.Write("\a");
                Console.WriteLine();
                Console.WriteLine("===============================================================");
                Console.WriteLine($"[EMAIL VERIFICATION REQUIRED] {listing.DisplayName}");
                Console.WriteLine("Workday sent an account verification email. Click the verification link in your inbox, then press Enter here so the runner can sign in and continue (or type S to skip; auto-skips after 30 minutes).");
                Console.WriteLine("===============================================================");
                var verifyInput = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
                if (verifyInput.TimedOut)
                {
                    return ApplicationOutcome.TimedOutWaitingForInput;
                }
                if (verifyInput.EndOfStream || (verifyInput.Value ?? "").Trim().Equals("S", StringComparison.OrdinalIgnoreCase))
                {
                    return ApplicationOutcome.NeedsManual;
                }
                await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                continue;
            }

            // 2. Always detect Workday Sign In / Create Account screens BEFORE trying to fill out an application.
            if (await IsWorkdayAuthScreenAsync(page))
            {
                if (authAttempts >= 5)
                {
                    Console.WriteLine("  Workday authentication did not advance after multiple attempts; leaving tab open for manual sign-in.");
                    return ApplicationOutcome.NeedsManual;
                }

                authAttempts++;
                var hasKnownTenantAccount =
                    learnedLogic.HasRegisteredAccount(page.Url, workdayEmail) ||
                    learnedLogic.HasRegisteredAccount(jobPostingUrl, workdayEmail);
                if (hasKnownTenantAccount && !accountCreatedThisJob && !emailVerificationPrompted && !passwordResetTriggered)
                {
                    Console.WriteLine($"  Existing Workday account already recorded for {LearnedLogicStore.ExtractHost(page.Url)} ({workdayEmail}); signing in directly...");
                }
                var (authOutcome, createdAccountNow, attemptedSignInNow) = await HandleWorkdayAuthScreenAsync(
                    page,
                    listing.DisplayName,
                    workdayEmail,
                    workdayPassword,
                    preferSignInOnly: hasKnownTenantAccount || accountCreatedThisJob || emailVerificationPrompted || passwordResetTriggered,
                    alreadyTriedSignIn: triedSignInThisJob,
                    learnedLogic,
                    projectRoot,
                    cancellationToken);
                if (attemptedSignInNow)
                {
                    triedSignInThisJob = true;
                }
                if (createdAccountNow)
                {
                    accountCreatedThisJob = true;
                    await learnedLogic.RecordRegisteredAccountAsync(page.Url, workdayEmail);
                    await learnedLogic.RecordRegisteredAccountAsync(jobPostingUrl, workdayEmail);
                }
                if (authOutcome == AuthOutcome.TimedOut)
                {
                    return ApplicationOutcome.TimedOutWaitingForInput;
                }

                await WaitForWorkdayPageHydrationAsync(page, cancellationToken);

                // If we just created an account and Workday didn't automatically sign us in or enter the wizard,
                // try signing in once first (for tenants that don't require email verification).
                var attemptedPostCreateSignIn = false;
                if (createdAccountNow &&
                    !await IsWorkdaySignedInAsync(page, workdayEmail) &&
                    !await IsWorkdayApplicationWizardVisibleAsync(page) &&
                    await IsWorkdayAuthScreenAsync(page) &&
                    !EmailVerificationText.IsMatch(await NoTimeoutPlaywright.SafeGetBodyTextAsync(page)) &&
                    !string.IsNullOrWhiteSpace(workdayEmail) &&
                    !string.IsNullOrWhiteSpace(workdayPassword))
                {
                    Console.WriteLine($"  Attempting sign-in after account creation for {workdayEmail}...");
                    var (_, submittedPostCreate) = await SubmitWorkdaySignInFormAsync(page, workdayEmail, workdayPassword, projectRoot, cancellationToken);
                    attemptedPostCreateSignIn = submittedPostCreate;
                    if (submittedPostCreate)
                    {
                        triedSignInThisJob = true;
                    }
                    await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                }

                var isSignedInNow = await IsWorkdaySignedInAsync(page, workdayEmail);
                var inWizardNow = await IsWorkdayApplicationWizardVisibleAsync(page);
                if (isSignedInNow && !string.IsNullOrWhiteSpace(workdayEmail))
                {
                    await learnedLogic.RecordRegisteredAccountAsync(page.Url, workdayEmail);
                    await learnedLogic.RecordRegisteredAccountAsync(jobPostingUrl, workdayEmail);
                }
                if (!isSignedInNow && !inWizardNow)
                {
                    var afterAuthBody = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
                    var hasExplicitVerifyNotice = EmailVerificationText.IsMatch(afterAuthBody);
                    var hasCredentialMismatch = Regex.IsMatch(
                        afterAuthBody,
                        @"wrong\s+email\s+address\s+or\s+password|invalid\s+(?:email|username|password|credentials)|account\s+might\s+be\s+locked|unable\s+to\s+sign\s+in|incorrect\s+(?:email|username|password)",
                        RegexOptions.IgnoreCase);
                    var hasForgotPasswordLink = await FindWorkdayForgotPasswordLinkAsync(page) is not null;
                    var signInFailedOnSignInScreen =
                        (attemptedSignInNow || attemptedPostCreateSignIn || triedSignInThisJob || createdAccountNow) &&
                        hasForgotPasswordLink &&
                        !await IsWorkdayCreateAccountViewAsync(page);

                    // Password reset / anti-enumeration rule:
                    // If Workday did not sign us in (either explicit credential mismatch OR stuck back on the Sign In screen
                    // with 'Forgot your password?' visible and no email-verification notice), automatically click
                    // 'Forgot your password?', submit the user's email, and let them complete the reset flow.
                    if ((hasCredentialMismatch || signInFailedOnSignInScreen) &&
                        !hasExplicitVerifyNotice &&
                        !passwordResetTriggered &&
                        !string.IsNullOrWhiteSpace(workdayEmail))
                    {
                        passwordResetTriggered = true;
                        emailVerificationPrompted = true;
                        await learnedLogic.RecordRegisteredAccountAsync(page.Url, workdayEmail);
                        await learnedLogic.RecordRegisteredAccountAsync(jobPostingUrl, workdayEmail);
                        Console.WriteLine($"  Workday sign-in did not succeed for {workdayEmail} (anti-enumeration / existing account); triggering 'Forgot your password?'...");
                        var resetSent = await TryTriggerWorkdayPasswordResetAsync(page, workdayEmail, projectRoot, cancellationToken);
                        Console.Write("\a");
                        Console.WriteLine();
                        Console.WriteLine("===============================================================");
                        Console.WriteLine($"[PASSWORD RESET REQUIRED] {listing.DisplayName}");
                        Console.WriteLine(resetSent
                            ? $"Sign-in did not complete on Workday. I clicked 'Forgot your password?' and submitted {workdayEmail}."
                            : $"Sign-in did not complete on Workday for {workdayEmail}, and I could not auto-submit 'Forgot your password?'.");
                        Console.WriteLine("Check your email to reset your password to your standard Workday password (or click a verification link if one arrived, or sign in directly in the browser), then press Enter to sign in and continue (or type S to skip; auto-skips after 30 minutes).");
                        Console.WriteLine("===============================================================");
                        var resetInput = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
                        if (resetInput.TimedOut)
                        {
                            return ApplicationOutcome.TimedOutWaitingForInput;
                        }
                        if (resetInput.EndOfStream || (resetInput.Value ?? "").Trim().Equals("S", StringComparison.OrdinalIgnoreCase))
                        {
                            return ApplicationOutcome.NeedsManual;
                        }
                        await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                        if (!await IsWorkdaySignedInAsync(page, workdayEmail))
                        {
                            var backToSignIn = await FindFirstVisibleAsync(page,
                                "[data-automation-id='signInLink']",
                                "button:has-text('Back to Sign In')",
                                "a:has-text('Back to Sign In')",
                                "button:has-text('Sign In')",
                                "a:has-text('Sign In')");
                            if (backToSignIn is not null &&
                                (await GetVisibleLocatorsAsync(page.Locator("input[type='password']"))).Count == 0)
                            {
                                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, backToSignIn, "Workday", projectRoot, cancellationToken);
                                await page.WaitForTimeoutAsync(1200);
                                await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                            }
                            else if (!await IsWorkdayAuthScreenAsync(page) && !await IsWorkdayApplicationWizardVisibleAsync(page))
                            {
                                // Still on a confirmation/reset-sent screen without a Sign In link: return to the job posting and sign in.
                                attemptedPreApplySignIn = false;
                                await page.GotoAsync(jobPostingUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                                await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                            }
                        }
                        authAttempts = Math.Min(authAttempts, 2);
                        continue;
                    }

                    var shouldPromptAuthAction =
                        createdAccountNow ||
                        accountCreatedThisJob ||
                        hasExplicitVerifyNotice ||
                        hasCredentialMismatch;

                    if (shouldPromptAuthAction && !emailVerificationPrompted)
                    {
                        emailVerificationPrompted = true;
                        Console.Write("\a");
                        Console.WriteLine();
                        Console.WriteLine("===============================================================");
                        Console.WriteLine($"[VERIFY ACCOUNT EMAIL] {listing.DisplayName}");
                        Console.WriteLine($"Account creation/sign-in did not complete automatically for {workdayEmail}.");
                        Console.WriteLine("Check your email (including Spam/Promotions) for a verification link, or sign in directly in the browser, then press Enter to continue (or type S to skip; auto-skips after 30 minutes).");
                        Console.WriteLine("===============================================================");
                        var verifyInput = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
                        if (verifyInput.TimedOut)
                        {
                            return ApplicationOutcome.TimedOutWaitingForInput;
                        }
                        if (verifyInput.EndOfStream || (verifyInput.Value ?? "").Trim().Equals("S", StringComparison.OrdinalIgnoreCase))
                        {
                            return ApplicationOutcome.NeedsManual;
                        }
                        await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                        continue;
                    }

                    if (authOutcome == AuthOutcome.NeedsManual)
                    {
                        return ApplicationOutcome.NeedsManual;
                    }
                }

                // If pre-apply sign-in succeeded and Workday redirected us away from the job posting (e.g. Candidate Home), return to the job posting.
                if (preApplyAuthInProgress && isSignedInNow && !inWizardNow && !IsSameWorkdayJobPostingUrl(page.Url, jobPostingUrl))
                {
                    preApplyAuthInProgress = false;
                    Console.WriteLine($"  Signed in to Workday; returning to job posting: {jobPostingUrl}");
                    await page.GotoAsync(jobPostingUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                    await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                }
                else if (isSignedInNow || inWizardNow)
                {
                    preApplyAuthInProgress = false;
                }

                continue;
            }

            // If pre-apply sign-in finished via redirect (e.g. landed directly on Candidate Home), navigate back to the job posting before applying.
            if (preApplyAuthInProgress)
            {
                preApplyAuthInProgress = false;
                if (!await IsWorkdayApplicationWizardVisibleAsync(page) &&
                    !await HasVisibleWorkdayFormFieldsAsync(page) &&
                    !IsSameWorkdayJobPostingUrl(page.Url, jobPostingUrl))
                {
                    Console.WriteLine($"  Returning to job posting after Workday sign-in: {jobPostingUrl}");
                    await page.GotoAsync(jobPostingUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                    await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                    continue;
                }
            }

            // 2b. Before clicking Apply, sign in to the employer's Workday tenant first (or create credentials if no account exists yet).
            if (!attemptedPreApplySignIn &&
                !clickedInitialApply &&
                !await HasVisibleWorkdayFormFieldsAsync(page) &&
                !await IsWorkdayApplicationWizardVisibleAsync(page))
            {
                attemptedPreApplySignIn = true;
                if (!string.IsNullOrWhiteSpace(workdayEmail) && !string.IsNullOrWhiteSpace(workdayPassword))
                {
                    if (await IsWorkdaySignedInAsync(page, workdayEmail))
                    {
                        Console.WriteLine("  Already signed in to this Workday tenant; proceeding to apply.");
                    }
                    else
                    {
                        var headerSignIn = await FindWorkdayHeaderSignInButtonAsync(page);
                        if (headerSignIn is not null)
                        {
                            Console.WriteLine("  Clicking Workday header 'Sign In' before applying...");
                            preApplyAuthInProgress = true;
                            await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, headerSignIn, "Workday", projectRoot, cancellationToken);
                            await page.WaitForTimeoutAsync(1200);
                            await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                            continue;
                        }

                        if (await InteractiveBlockerResolver.TryOpenLearnedLoginAsync(page, learnedLogic, cancellationToken: cancellationToken))
                        {
                            preApplyAuthInProgress = true;
                            await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                            continue;
                        }

                        if (!learnedLogic.IsNoPreApplyLoginHost(page.Url))
                        {
                            var loginChoice = await InteractiveBlockerResolver.PromptAndLearnLoginLocationAsync(
                                page,
                                "Workday",
                                listing.DisplayName,
                                learnedLogic,
                                allowNoPreApplyOption: true,
                                cancellationToken: cancellationToken);
                            if (loginChoice == LoginResolutionOutcome.TimedOut)
                            {
                                return ApplicationOutcome.TimedOutWaitingForInput;
                            }
                            if (loginChoice == LoginResolutionOutcome.Skip)
                            {
                                return ApplicationOutcome.NeedsManual;
                            }
                            if (loginChoice is LoginResolutionOutcome.OpenedLogin or LoginResolutionOutcome.UserHandledInBrowser)
                            {
                                preApplyAuthInProgress = true;
                                await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                                continue;
                            }
                        }
                    }
                }
            }

            // 2c. Only tailor the resume once logged in to this Workday tenant (never before authentication).
            if (resumeTailor is not null &&
                tailoringContext is not null &&
                tailoredResumeHolder.Artifact is null &&
                (await IsWorkdaySignedInAsync(page, workdayEmail) || await IsWorkdayApplicationWizardVisibleAsync(page)))
            {
                tailoredResumeHolder.Artifact = await resumeTailor.TailorForJobAsync(tailoringContext, cancellationToken);
            }

            var effectiveResumeText = tailoredResumeHolder.Artifact?.MarkdownText ?? baseResumeText;
            var effectiveResumePdfPath = tailoredResumeHolder.Artifact?.PdfPath ?? baseResumePdfPath;

            // 3. Handle Workday's "Apply" modal choices ("Autofill with Resume", "Use My Last Application", "Apply Manually").
            var hasResumePdfAvailable = (!string.IsNullOrWhiteSpace(effectiveResumePdfPath) && File.Exists(effectiveResumePdfPath)) ||
                                        (resumeTailor is not null && tailoringContext is not null);
            if (await TryClickWorkdayApplyModalOptionAsync(page, hasResumePdfAvailable, projectRoot, cancellationToken))
            {
                clickedInitialApply = true;
                await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                continue;
            }

            // 4. On the initial job posting page, click the Apply button.
            if (!clickedInitialApply && !await HasVisibleWorkdayFormFieldsAsync(page))
            {
                var applyButton = await FindWorkdayApplyButtonAsync(page);
                if (applyButton is not null)
                {
                    clickedInitialApply = true;
                    Console.WriteLine("  Clicking Apply on Workday...");
                    var pagesBefore = page.Context.Pages.ToHashSet();
                    await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, applyButton, "Workday", projectRoot, cancellationToken);
                    await page.WaitForTimeoutAsync(1500);

                    var popup = page.Context.Pages.FirstOrDefault(p => !pagesBefore.Contains(p) && !p.IsClosed);
                    if (popup is not null)
                    {
                        NoTimeoutPlaywright.Configure(popup);
                        await popup.BringToFrontAsync();
                        page = popup;
                        Console.WriteLine($"  Workday Apply opened a new tab: {page.Url}");
                    }
                    await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                    continue;
                }
            }

            // 5. Upload tailored PDF resume if a Workday file input is visible on this step (e.g., Autofill with Resume or My Experience).
            if (!string.IsNullOrWhiteSpace(effectiveResumePdfPath) && File.Exists(effectiveResumePdfPath))
            {
                var uploadedNow = await TryUploadWorkdayResumeAsync(page, effectiveResumePdfPath, cancellationToken);
                if (uploadedNow)
                {
                    resumeUploaded = true;
                    await WaitForWorkdayBusySpinnerToClearAsync(page, cancellationToken);
                }
            }

            // 6. Fill Workday-specific widgets ("How Did You Hear About Us?" prompt, Work Experience sync, Self-Identify date).
            await TryFillWorkdaySourcePromptAsync(page, personalProfile, cancellationToken);
            var expectedExperienceRoles = tailoredResumeHolder.Artifact?.Document?.Experience is { Count: > 0 } tailoredRoles
                ? tailoredRoles
                : ExperienceBankParser.ParseExperienceRoles(effectiveResumeText);
            if (expectedExperienceRoles.Count > 0)
            {
                await VerifyAndSyncWorkdayWorkExperienceAsync(page, expectedExperienceRoles, cancellationToken);
            }
            await TryFillWorkdaySignatureDateAsync(page);

            // 7. Fill remaining fields from personal.md and interactively prompt for any unknown required questions.
            if (await IsWorkdayAuthScreenAsync(page))
            {
                continue;
            }
            ExternalDraftResult fillResult;
            try
            {
                fillResult = await ExternalApplicationFormAssistant.DraftBlankFieldsAsync(
                    page,
                    string.IsNullOrWhiteSpace(effectiveResumeText) ? null : localModel,
                    listing.Title,
                    effectiveResumeText,
                    personalProfile?.Residence,
                    cancellationToken,
                    personalProfile,
                    resumeUploaded ? null : effectiveResumePdfPath);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
            {
                Console.WriteLine($"  Could not contact local model; leaving Workday tab open. ({ex.Message})");
                return ApplicationOutcome.NeedsManual;
            }

            if (fillResult.FilledCount > 0)
            {
                Console.WriteLine($"  Filled {fillResult.FilledCount} Workday application field(s).");
                sameStepRetries = 0;
            }
            if (fillResult.TimedOutWaitingForInput)
            {
                return ApplicationOutcome.TimedOutWaitingForInput;
            }
            if (fillResult.UnansweredQuestions.Count > 0)
            {
                Console.Write("\a");
                Console.WriteLine();
                Console.WriteLine("===============================================================");
                Console.WriteLine($"[ACTION REQUIRED] UNANSWERED QUESTIONS FOR: {listing.DisplayName}");
                foreach (var q in fillResult.UnansweredQuestions)
                {
                    Console.WriteLine($"  * {q}");
                }
                Console.WriteLine("===============================================================");
                Console.WriteLine();
                await InteractiveBlockerResolver.WritePendingQuestionsAsync(projectRoot, "Workday", listing.DisplayName, page.Url, fillResult.UnansweredQuestions);
                await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "Workday", $"Unanswered questions for {listing.DisplayName}", fillResult.UnansweredQuestions);
                return ApplicationOutcome.NeedsManual;
            }

            // 8. Click Submit or Save and Continue / Next (falling back to learned buttons, then asking the user).
            var submitButton = await FindWorkdayPrimaryButtonAsync(page, PreferredSubmitButtonName)
                ?? (await InteractiveBlockerResolver.FindLearnedButtonsAsync(page, learnedLogic, LearnedActionKind.Submit)).FirstOrDefault();
            if (submitButton is not null)
            {
                Console.WriteLine($"  Submitting Workday application for {listing.DisplayName}...");
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, submitButton, "Workday", projectRoot, cancellationToken);
                for (var wait = 0; wait < 16; wait++)
                {
                    await page.WaitForTimeoutAsync(500);
                    var afterBody = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
                    if (ConfirmationText.IsMatch(afterBody) ||
                        learnedLogic.MatchesLearnedConfirmation(page.Url, afterBody) ||
                        AlreadyAppliedText.IsMatch(afterBody) ||
                        await HasWorkdayViewApplicationButtonAsync(page) ||
                        page.Url.Contains("/userHome", StringComparison.OrdinalIgnoreCase))
                    {
                        return ApplicationOutcome.SubmittedConfirmed;
                    }
                }
                var submitErrors = await ReadVisibleWorkdayValidationErrorsAsync(page);
                if (submitErrors.Count > 0)
                {
                    Console.Write("\a");
                    Console.WriteLine();
                    Console.WriteLine("===============================================================");
                    Console.WriteLine($"[VALIDATION ERROR] {listing.DisplayName}");
                    Console.WriteLine("Workday reported validation error(s) after clicking Submit:");
                    foreach (var err in submitErrors)
                    {
                        Console.WriteLine($"  * {err}");
                    }
                    Console.WriteLine("===============================================================");
                    Console.WriteLine();
                    await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "Workday", $"Validation errors after Submit for {listing.DisplayName}", submitErrors);
                    return ApplicationOutcome.NeedsManual;
                }
                return ApplicationOutcome.SubmittedUnconfirmed;
            }

            var nextButton = await FindWorkdayPrimaryButtonAsync(page, NextButtonName)
                ?? (await InteractiveBlockerResolver.FindLearnedButtonsAsync(page, learnedLogic, LearnedActionKind.Next)).FirstOrDefault();
            if (nextButton is not null)
            {
                var stepSignature = await GetWorkdayStepSignatureAsync(page);
                if (stepSignature == previousStepSignature && stepSignature.Length > 0)
                {
                    sameStepRetries++;
                    if (sameStepRetries >= 2)
                    {
                        Console.WriteLine("  Workday did not advance past the current step (likely a validation error or missing required field).");
                        await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "Workday", $"Workday step did not advance for {listing.DisplayName}");
                        var guidance = await InteractiveBlockerResolver.AskAndLearnActionAsync(
                            page,
                            "Workday",
                            listing.DisplayName,
                            "Workday stayed on the same step after clicking Next/Continue (check for validation errors or choose what to click).",
                            LearnedActionKind.Next,
                            learnedLogic,
                            cancellationToken);
                        if (guidance.Kind == BlockerResolutionKind.AlreadySubmitted)
                        {
                            return ApplicationOutcome.SubmittedConfirmed;
                        }
                        if (guidance.Kind is BlockerResolutionKind.ClickedLearnedButton or BlockerResolutionKind.ManualHandled or BlockerResolutionKind.ReloadProfile)
                        {
                            if (guidance.Kind == BlockerResolutionKind.ReloadProfile && !string.IsNullOrWhiteSpace(personalProfile?.SourcePath))
                            {
                                personalProfile = await PersonalProfile.LoadAsync(personalProfile.SourcePath) ?? personalProfile;
                            }
                            sameStepRetries = 0;
                            await WaitForWorkdayNextStepReadyAsync(page, stepSignature, cancellationToken);
                            continue;
                        }
                        return ApplicationOutcome.NeedsManual;
                    }
                }
                else
                {
                    sameStepRetries = 0;
                    previousStepSignature = stepSignature;
                }

                var label = await ReadControlTextAsync(nextButton);
                Console.WriteLine($"  Clicking '{label}' (step {step + 1})...");
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, nextButton, "Workday", projectRoot, cancellationToken);
                await WaitForWorkdayNextStepReadyAsync(page, stepSignature, cancellationToken);

                var afterNextSignature = await GetWorkdayStepSignatureAsync(page);
                if (!string.IsNullOrWhiteSpace(stepSignature) && afterNextSignature == stepSignature)
                {
                    var validationErrors = await ReadVisibleWorkdayValidationErrorsAsync(page);
                    if (validationErrors.Count > 0)
                    {
                        var errorKey = $"{stepSignature}|{string.Join("|", validationErrors)}";
                        var allowAutoSaveAndContinue = !string.Equals(errorKey, lastAutoSaveAndContinueErrorKey, StringComparison.OrdinalIgnoreCase);
                        lastAutoSaveAndContinueErrorKey = errorKey;

                        Console.Write("\a");
                        Console.WriteLine();
                        Console.WriteLine("===============================================================");
                        Console.WriteLine($"[VALIDATION ERROR] {listing.DisplayName}");
                        Console.WriteLine($"Workday stayed on this step after clicking '{label}' with validation error(s):");
                        foreach (var err in validationErrors)
                        {
                            Console.WriteLine($"  * {err}");
                        }
                        Console.WriteLine("===============================================================");
                        Console.WriteLine();
                        await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "Workday", $"Validation errors after '{label}' for {listing.DisplayName}", validationErrors);
                        var guidance = await InteractiveBlockerResolver.AskAndLearnActionAsync(
                            page,
                            "Workday",
                            listing.DisplayName,
                            $"Workday reported {validationErrors.Count} validation error(s) after clicking '{label}'. Fix them in the browser and resume, or skip.",
                            LearnedActionKind.Next,
                            learnedLogic,
                            cancellationToken,
                            autoClickSaveAndContinue: allowAutoSaveAndContinue);
                        if (guidance.Kind == BlockerResolutionKind.AlreadySubmitted)
                        {
                            return ApplicationOutcome.SubmittedConfirmed;
                        }
                        if (guidance.Kind is BlockerResolutionKind.ClickedLearnedButton or BlockerResolutionKind.ManualHandled or BlockerResolutionKind.ReloadProfile)
                        {
                            if (guidance.Kind == BlockerResolutionKind.ReloadProfile && !string.IsNullOrWhiteSpace(personalProfile?.SourcePath))
                            {
                                personalProfile = await PersonalProfile.LoadAsync(personalProfile.SourcePath) ?? personalProfile;
                            }
                            sameStepRetries = 0;
                            await WaitForWorkdayNextStepReadyAsync(page, stepSignature, cancellationToken);
                            continue;
                        }
                        return ApplicationOutcome.NeedsManual;
                    }
                }
                continue;
            }

            // Before asking for guidance, wait briefly in case Workday is still finishing an async step transition.
            await WaitForWorkdayBusySpinnerToClearAsync(page, cancellationToken);
            if (await FindWorkdayPrimaryButtonAsync(page, PreferredSubmitButtonName) is not null ||
                await FindWorkdayPrimaryButtonAsync(page, NextButtonName) is not null ||
                await HasVisibleWorkdayFormFieldsAsync(page))
            {
                continue;
            }

            var fallbackGuidance = await InteractiveBlockerResolver.AskAndLearnActionAsync(
                page,
                "Workday",
                listing.DisplayName,
                "Could not find a recognized Submit or Next/Continue button on this Workday step.",
                LearnedActionKind.Next,
                learnedLogic,
                cancellationToken);
            if (fallbackGuidance.Kind == BlockerResolutionKind.AlreadySubmitted)
            {
                return ApplicationOutcome.SubmittedConfirmed;
            }
            if (fallbackGuidance.Kind is BlockerResolutionKind.ClickedLearnedButton or BlockerResolutionKind.ManualHandled or BlockerResolutionKind.ReloadProfile)
            {
                if (fallbackGuidance.Kind == BlockerResolutionKind.ReloadProfile && !string.IsNullOrWhiteSpace(personalProfile?.SourcePath))
                {
                    personalProfile = await PersonalProfile.LoadAsync(personalProfile.SourcePath) ?? personalProfile;
                }
                await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                continue;
            }

            return ApplicationOutcome.NeedsManual;
        }

        return ApplicationOutcome.NeedsManual;
    }

    private static async Task<bool> IsWorkdayApplicationWizardVisibleAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            if (await IsWorkdayAuthScreenAsync(page))
            {
                return false;
            }

            return await page.EvaluateAsync<bool>(
                """
                () => {
                    const activeStep = document.querySelector('[data-automation-id="progressBarActiveStep"]');
                    if (activeStep && /sign\s*in|create\s+account/i.test(activeStep.innerText || '')) {
                        return false;
                    }
                    if (document.querySelector('[data-automation-id="file-upload-input-ref"], [data-automation-id="file-upload-drop-zone"]')) {
                        return true;
                    }
                    if (document.querySelector('[data-automation-id="progressBar"], [data-automation-id="progressBarActiveStep"]')) {
                        const mainHeading = Array.from(document.querySelectorAll('h1, h2'))
                            .map(el => (el.innerText || '').replace(/\s+/g, ' ').trim())
                            .join(' | ');
                        if (/\b(?:sign\s+in|create\s+account)\b/i.test(mainHeading) &&
                            !/\b(?:autofill\s+with\s+resume|my\s+information|my\s+experience|application\s+questions|voluntary\s+disclosures|self\s+identify|review)\b/i.test(mainHeading)) {
                            return false;
                        }
                        return true;
                    }
                    const headings = Array.from(document.querySelectorAll('h1, h2, h3, [data-automation-id*="step" i]'))
                        .map(el => (el.innerText || '').replace(/\s+/g, ' ').trim())
                        .join(' | ');
                    return /\b(?:autofill\s+with\s+resume|my\s+information|my\s+experience|application\s+questions|voluntary\s+disclosures|self\s+identify)\b/i.test(headings);
                }
                """);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<bool> IsWorkdaySignedInAsync(IPage page, string? email)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            var headerSignIn = await FindFirstVisibleAsync(page, "[data-automation-id='utilityButtonSignIn']");
            if (headerSignIn is not null)
            {
                return false;
            }

            var signedInControls = await FindFirstVisibleAsync(page,
                "[data-automation-id='utilityButtonSignedIn']",
                "[data-automation-id='accountSettingsButton']",
                "[data-automation-id='candidateHomeButton']",
                "button:has-text('Candidate Home')",
                "a:has-text('Candidate Home')",
                "button:has-text('Sign Out')",
                "a:has-text('Sign Out')");
            if (signedInControls is not null)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(email))
            {
                var emailButtons = await GetVisibleLocatorsAsync(page.Locator("header button, nav button, button"));
                foreach (var btn in emailButtons)
                {
                    var text = await ReadControlTextAsync(btn);
                    if (text.Equals(email, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
        catch (PlaywrightException)
        {
        }

        return false;
    }

    private static async Task<bool> HasWorkdayViewApplicationButtonAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            var viewBtn = await FindFirstVisibleAsync(page,
                "[data-automation-id='viewApplicationButton']",
                "a:has-text('View Application')",
                "button:has-text('View Application')");
            return viewBtn is not null;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<ILocator?> FindWorkdayHeaderSignInButtonAsync(IPage page)
    {
        var direct = await FindFirstVisibleAsync(page,
            "[data-automation-id='utilityButtonSignIn']",
            "button[data-automation-id='navigationItem-Sign In']",
            "a[data-automation-id='navigationItem-Sign In']");
        if (direct is not null && await direct.IsEnabledAsync())
        {
            return direct;
        }

        var candidates = await GetVisibleLocatorsAsync(page.Locator("header button, header a, nav button, nav a, [role='banner'] button, [role='banner'] a, button, a"));
        foreach (var candidate in candidates)
        {
            var text = await ReadControlTextAsync(candidate);
            if (!Regex.IsMatch(text, @"^\s*sign\s+in\s*$", RegexOptions.IgnoreCase))
            {
                continue;
            }
            if (!await candidate.IsEnabledAsync())
            {
                continue;
            }

            var isTopHeaderButton = await candidate.EvaluateAsync<bool>(
                """
                el => {
                    if (el.closest('[role="dialog"], [data-automation-id="signInContent"], [data-automation-id="createAccountContent"]')) {
                        return false;
                    }
                    if (el.closest('header, nav, [role="banner"]')) {
                        return true;
                    }
                    const rect = el.getBoundingClientRect();
                    return rect.top >= 0 && rect.top <= 240;
                }
                """);
            if (isTopHeaderButton)
            {
                return candidate;
            }
        }

        return null;
    }

    private static Task<ILocator?> FindWorkdaySignInWithEmailButtonAsync(IPage page) =>
        FindFirstVisibleAsync(page,
            "[data-automation-id='signInWithEmail']",
            "button:has-text('Sign in with email')",
            "a:has-text('Sign in with email')",
            "button:has-text('Sign In with Email')",
            "a:has-text('Sign In with Email')",
            "button:has-text('Continue with email')",
            "button:has-text('Use email')");

    private static bool IsSameWorkdayJobPostingUrl(string currentUrl, string jobPostingUrl)
    {
        if (string.IsNullOrWhiteSpace(currentUrl) || string.IsNullOrWhiteSpace(jobPostingUrl))
        {
            return false;
        }

        var currentCanon = CanonicalizeWorkdayJobUrl(currentUrl);
        var targetCanon = CanonicalizeWorkdayJobUrl(jobPostingUrl);
        return currentCanon.Equals(targetCanon, StringComparison.OrdinalIgnoreCase) &&
               currentUrl.Contains("/job/", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> IsWorkdayAuthScreenAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            var passwordInputs = await GetVisibleLocatorsAsync(
                page.Locator("[data-automation-id='password'], input[type='password']"));
            if (passwordInputs.Count > 0)
            {
                return true;
            }

            if (await FindWorkdaySignInWithEmailButtonAsync(page) is not null)
            {
                return true;
            }

            var authContainers = await GetVisibleLocatorsAsync(
                page.Locator("[data-automation-id='signInContent'], [data-automation-id='createAccountContent']"));
            return authContainers.Count > 0;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<bool> IsWorkdayCreateAccountViewAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            var verifyInputs = await GetVisibleLocatorsAsync(page.Locator(
                "[data-automation-id='verifyPassword'], [data-automation-id='formField-verifyPassword'] input[type='password'], input[name*='verifyPassword' i], input[aria-label*='Verify New Password' i], input[aria-label*='Verify Password' i]"));
            if (verifyInputs.Count > 0)
            {
                return true;
            }

            var passwordInputs = await GetVisibleLocatorsAsync(page.Locator("input[type='password']"));
            if (passwordInputs.Count >= 2)
            {
                return true;
            }

            var createSubmit = await FindFirstVisibleAsync(page,
                "[data-automation-id='click_filter'][aria-label*='Create Account' i]",
                "[data-automation-id='createAccountSubmitButton']");
            return createSubmit is not null;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<(AuthOutcome Outcome, bool CreatedAccount, bool AttemptedSignIn)> HandleWorkdayAuthScreenAsync(
        IPage page,
        string jobDisplayName,
        string? email,
        string? password,
        bool preferSignInOnly,
        bool alreadyTriedSignIn,
        LearnedLogicStore learnedLogic,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            Console.WriteLine("  Workday sign-in/create-account screen detected, but WORKDAY_EMAIL/WORKDAY_PASSWORD are not set in .env.");
            return (AuthOutcome.NeedsManual, false, false);
        }

        if (await HasVisibleCaptchaAsync(page))
        {
            Console.Write("\a");
            Console.WriteLine("  A CAPTCHA / human verification challenge is visible on Workday; please complete it in the browser and press Enter (auto-skips after 30 minutes).");
            var response = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
            if (response.TimedOut)
            {
                return (AuthOutcome.TimedOut, false, false);
            }
            return (response.EndOfStream ? AuthOutcome.NeedsManual : AuthOutcome.Succeeded, false, false);
        }

        // Some Workday tenants (e.g. CVS Health) show Google / LinkedIn / "Sign in with email" before revealing Email/Password inputs.
        var signInWithEmailBtn = await FindWorkdaySignInWithEmailButtonAsync(page);
        if (signInWithEmailBtn is not null)
        {
            Console.WriteLine("  Clicking 'Sign in with email' on Workday...");
            await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, signInWithEmailBtn, "Workday", projectRoot, cancellationToken);
            await page.WaitForTimeoutAsync(1200);
            await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
        }

        var isCreateAccountView = await IsWorkdayCreateAccountViewAsync(page);

        // Workflow: after clicking top-right Sign In, if there is a "Create Account" link (and we aren't returning after creating/verifying an account),
        // click "Create Account", fill standard email/password, check the acknowledgement checkbox, and submit.
        // If Workday reports an account already exists (or there is no "Create Account" link), sign in with standard credentials instead.
        if (!preferSignInOnly && !isCreateAccountView)
        {
            var createAccountLink = await FindFirstVisibleAsync(page,
                "[data-automation-id='createAccountLink']",
                "button:has-text('Create Account')",
                "a:has-text('Create Account')");
            if (createAccountLink is not null)
            {
                Console.WriteLine("  Found 'Create Account' link on Workday Sign In; clicking 'Create Account'...");
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, createAccountLink, "Workday", projectRoot, cancellationToken);
                await page.WaitForTimeoutAsync(1200);
                isCreateAccountView = await IsWorkdayCreateAccountViewAsync(page);
            }
        }

        if (isCreateAccountView && !preferSignInOnly)
        {
            Console.WriteLine($"  Creating Workday account for {email}...");
            var (created, createErrorText) = await SubmitWorkdayCreateAccountFormAsync(page, email, password, projectRoot, cancellationToken);
            if (created)
            {
                return (AuthOutcome.Succeeded, true, false);
            }

            // If Workday says an account already exists, switch to Sign In and log in with standard credentials.
            var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
            var combinedError = $"{createErrorText}\n{body}";
            if (Regex.IsMatch(combinedError, @"already\s+(?:exists|in\s+use|registered|associated|taken|created)|duplicate\s+email|account\s+(?:already\s+)?exists|existing\s+account", RegexOptions.IgnoreCase))
            {
                await learnedLogic.RecordRegisteredAccountAsync(page.Url, email);
                var signInLink = await FindFirstVisibleAsync(page,
                    "[data-automation-id='signInLink']",
                    "button:has-text('Sign In')",
                    "a:has-text('Sign In')");
                if (signInLink is not null)
                {
                    Console.WriteLine("  Workday reported an existing account; switching to 'Sign In'...");
                    await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, signInLink, "Workday", projectRoot, cancellationToken);
                    await page.WaitForTimeoutAsync(1200);
                    var (signedInAfterExists, submittedAfterExists) = await SubmitWorkdaySignInFormAsync(page, email, password, projectRoot, cancellationToken);
                    if (signedInAfterExists)
                    {
                        return (AuthOutcome.Succeeded, false, true);
                    }
                    return (AuthOutcome.NeedsManual, false, submittedAfterExists);
                }
            }

            return (AuthOutcome.NeedsManual, false, false);
        }

        // Otherwise (no Create Account link, or returning to Sign In after account creation / email verification), sign in directly.
        if (isCreateAccountView && preferSignInOnly)
        {
            var switchToSignIn = await FindFirstVisibleAsync(page,
                "[data-automation-id='signInLink']",
                "button:has-text('Sign In')",
                "a:has-text('Sign In')");
            if (switchToSignIn is not null)
            {
                Console.WriteLine("  Switching to Workday 'Sign In'...");
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, switchToSignIn, "Workday", projectRoot, cancellationToken);
                await page.WaitForTimeoutAsync(1200);
            }
        }

        Console.WriteLine($"  Workday Sign In screen detected; trying sign-in for {email}...");
        var (signedIn, submittedSignIn) = await SubmitWorkdaySignInFormAsync(page, email, password, projectRoot, cancellationToken);
        if (!signedIn && !submittedSignIn)
        {
            // Could not find Email/Password inputs (e.g. an unfamiliar login gateway button); try learned login controls first, then ask the user.
            if (await InteractiveBlockerResolver.TryOpenLearnedLoginAsync(page, learnedLogic, cancellationToken: cancellationToken))
            {
                await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                (signedIn, submittedSignIn) = await SubmitWorkdaySignInFormAsync(page, email, password, projectRoot, cancellationToken);
            }
            else
            {
                var loginChoice = await InteractiveBlockerResolver.PromptAndLearnLoginLocationAsync(
                    page,
                    "Workday",
                    jobDisplayName,
                    learnedLogic,
                    allowNoPreApplyOption: false,
                    cancellationToken: cancellationToken);
                if (loginChoice == LoginResolutionOutcome.TimedOut)
                {
                    return (AuthOutcome.TimedOut, false, false);
                }
                if (loginChoice == LoginResolutionOutcome.Skip)
                {
                    return (AuthOutcome.NeedsManual, false, false);
                }
                await WaitForWorkdayPageHydrationAsync(page, cancellationToken);
                if (!await IsWorkdayAuthScreenAsync(page) || await IsWorkdaySignedInAsync(page, email))
                {
                    return (AuthOutcome.Succeeded, false, true);
                }
                (signedIn, submittedSignIn) = await SubmitWorkdaySignInFormAsync(page, email, password, projectRoot, cancellationToken);
            }
        }

        if (signedIn)
        {
            return (AuthOutcome.Succeeded, false, true);
        }

        if (preferSignInOnly)
        {
            Console.WriteLine("  Account was already created on this tenant, but Sign In did not succeed yet (email verification may still be pending).");
        }

        return (AuthOutcome.NeedsManual, false, submittedSignIn);
    }

    private static async Task<(bool SignedIn, bool Submitted)> SubmitWorkdaySignInFormAsync(
        IPage page,
        string email,
        string password,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        var signInWithEmailBtn = await FindWorkdaySignInWithEmailButtonAsync(page);
        if (signInWithEmailBtn is not null)
        {
            await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, signInWithEmailBtn, "Workday", projectRoot, cancellationToken);
            await page.WaitForTimeoutAsync(1200);
        }

        ILocator? emailInput = null;
        ILocator? passwordInput = null;
        for (var wait = 0; wait < 20; wait++)
        {
            emailInput = await FindFirstVisibleAsync(page,
                "[data-automation-id='email']",
                "[data-automation-id='formField-email'] input",
                "input[type='email']",
                "input[autocomplete='username']",
                "input[autocomplete='email']",
                "input[aria-label*='Email' i]");
            passwordInput = await FindFirstVisibleAsync(page,
                "[data-automation-id='password']",
                "[data-automation-id='formField-password'] input[type='password']",
                "input[type='password']");
            if (emailInput is not null || passwordInput is not null)
            {
                break;
            }
            await page.WaitForTimeoutAsync(250);
        }

        // Handle two-step email-first Workday sign-in if email is visible without password yet.
        if (emailInput is not null && passwordInput is null)
        {
            await emailInput.FillAsync(email);
            await page.WaitForTimeoutAsync(300);
            var nextBtn = await FindFirstVisibleAsync(page,
                "[data-automation-id='click_filter']",
                "button:has-text('Next')",
                "button:has-text('Continue')",
                "button[type='submit']");
            if (nextBtn is not null)
            {
                await ClickWorkdayAuthSubmitAsync(nextBtn, emailInput);
            }
            else
            {
                await emailInput.PressAsync("Enter");
            }
            await page.WaitForTimeoutAsync(1500);
            passwordInput = await FindFirstVisibleAsync(page,
                "[data-automation-id='password']",
                "[data-automation-id='formField-password'] input[type='password']",
                "input[type='password']");
            emailInput = await FindFirstVisibleAsync(page,
                "[data-automation-id='email']",
                "[data-automation-id='formField-email'] input",
                "input[type='email']",
                "input[autocomplete='username']",
                "input[autocomplete='email']",
                "input[aria-label*='Email' i]");
        }

        if (passwordInput is null)
        {
            return (false, false);
        }

        if (emailInput is not null)
        {
            await NoTimeoutPlaywright.SafeScrollIntoViewAsync(emailInput);
            await emailInput.FillAsync(email);
        }
        await NoTimeoutPlaywright.SafeScrollIntoViewAsync(passwordInput);
        await passwordInput.FillAsync(password);
        await page.WaitForTimeoutAsync(300);

        // Workday intentionally places div[role="button"][data-automation-id="click_filter"] on top of the submit button.
        var submitBtn = await FindFirstVisibleAsync(page,
            "[data-automation-id='click_filter'][aria-label*='Sign In' i]",
            "div[role='button']:has-text('Sign In')",
            "[data-automation-id='click_filter']",
            "[data-automation-id='signInSubmitButton']",
            "button[type='submit']",
            "button:has-text('Sign In')");
        if (submitBtn is not null)
        {
            await ClickWorkdayAuthSubmitAsync(submitBtn, passwordInput);
        }
        else
        {
            await passwordInput.PressAsync("Enter");
        }

        for (var poll = 0; poll < 12; poll++)
        {
            await page.WaitForTimeoutAsync(500);
            if (!await IsWorkdayAuthScreenAsync(page) || await IsWorkdaySignedInAsync(page, email))
            {
                Console.WriteLine("  Signed in to Workday tenant.");
                return (true, true);
            }
            var error = await FindFirstVisibleAsync(page,
                "[data-automation-id='errorMessage']",
                "[data-automation-id='formError']",
                "[role='dialog'] [role='alert']",
                "[data-automation-id='signInContent'] [role='alert']",
                "[role='alert']");
            if (error is not null)
            {
                var errText = await ReadControlTextAsync(error);
                if (!string.IsNullOrWhiteSpace(errText) &&
                    !Regex.IsMatch(errText, @"page\s+is\s+loaded", RegexOptions.IgnoreCase))
                {
                    Console.WriteLine($"  Workday Sign In message: {errText}");
                    return (false, true);
                }
            }
        }

        return (!await IsWorkdayAuthScreenAsync(page) || await IsWorkdaySignedInAsync(page, email), true);
    }

    private static async Task<(bool Created, string ErrorText)> SubmitWorkdayCreateAccountFormAsync(
        IPage page,
        string email,
        string password,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        var emailInput = await FindFirstVisibleAsync(page,
            "[data-automation-id='email']",
            "[data-automation-id='formField-email'] input",
            "input[type='email']",
            "input[autocomplete='email']",
            "input[aria-label*='Email' i]");
        var passwordInputs = await GetVisibleLocatorsAsync(page.Locator("input[type='password']"));
        var passwordInput = await FindFirstVisibleAsync(page,
            "[data-automation-id='password']",
            "[data-automation-id='formField-password'] input[type='password']") ?? passwordInputs.FirstOrDefault();
        var verifyPasswordInput = await FindFirstVisibleAsync(page,
            "[data-automation-id='verifyPassword']",
            "[data-automation-id='formField-verifyPassword'] input[type='password']",
            "input[name*='verifyPassword' i]",
            "input[aria-label*='Verify' i]") ?? (passwordInputs.Count >= 2 ? passwordInputs[1] : null);

        if (emailInput is null || passwordInput is null)
        {
            return (false, "");
        }

        await NoTimeoutPlaywright.SafeScrollIntoViewAsync(emailInput);
        await emailInput.FillAsync(email);
        await NoTimeoutPlaywright.SafeScrollIntoViewAsync(passwordInput);
        await passwordInput.FillAsync(password);
        if (verifyPasswordInput is not null)
        {
            await NoTimeoutPlaywright.SafeScrollIntoViewAsync(verifyPasswordInput);
            await verifyPasswordInput.FillAsync(password);
        }

        // Scroll to and check the Create Account acknowledgement / privacy policy checkbox (even if inside a scrollable modal or styled behind a label).
        var checkboxCandidates = page.Locator(
            "[data-automation-id='createAccountCheckbox'], [role='dialog'] input[type='checkbox'], [data-automation-id='createAccountContent'] input[type='checkbox'], input[type='checkbox']");
        var cbCount = await checkboxCandidates.CountAsync();
        for (var i = 0; i < cbCount; i++)
        {
            var checkbox = checkboxCandidates.Nth(i);
            try
            {
                await NoTimeoutPlaywright.SafeScrollIntoViewAsync(checkbox);
                if (await checkbox.IsCheckedAsync())
                {
                    break;
                }

                try
                {
                    await checkbox.CheckAsync(new LocatorCheckOptions { Timeout = 3000 });
                }
                catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
                {
                    try
                    {
                        await checkbox.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 3000 });
                    }
                    catch (Exception ex2) when (ex2 is PlaywrightException or TimeoutException)
                    {
                        await checkbox.EvaluateAsync(
                            """
                            el => {
                                const lbl = (el.id && document.querySelector(`label[for="${CSS.escape(el.id)}"]`)) || el.closest('label');
                                if (lbl) lbl.click();
                                else el.click();
                            }
                            """);
                    }
                }

                if (await checkbox.IsCheckedAsync())
                {
                    Console.WriteLine("  Checked Workday Create Account acknowledgement checkbox.");
                    break;
                }
            }
            catch (PlaywrightException)
            {
            }
        }

        await page.WaitForTimeoutAsync(300);

        // Workday intentionally places div[role="button"][data-automation-id="click_filter"] on top of createAccountSubmitButton.
        var createBtn = await FindFirstVisibleAsync(page,
            "[data-automation-id='click_filter'][aria-label*='Create Account' i]",
            "div[role='button']:has-text('Create Account')",
            "[data-automation-id='click_filter']",
            "[data-automation-id='createAccountSubmitButton']",
            "button[type='submit']",
            "button:has-text('Create Account')");
        if (createBtn is not null)
        {
            await ClickWorkdayAuthSubmitAsync(createBtn, verifyPasswordInput ?? passwordInput);
        }
        else
        {
            await (verifyPasswordInput ?? passwordInput).PressAsync("Enter");
        }

        for (var poll = 0; poll < 16; poll++)
        {
            await page.WaitForTimeoutAsync(500);
            var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
            var stillCreateAccountView = await IsWorkdayCreateAccountViewAsync(page);
            if (!await IsWorkdayAuthScreenAsync(page) || EmailVerificationText.IsMatch(body) || !stillCreateAccountView)
            {
                Console.WriteLine("  Workday Create Account submitted.");
                return (true, "");
            }
            var error = await FindFirstVisibleAsync(page,
                "[data-automation-id='errorMessage']",
                "[role='dialog'] [role='alert']",
                "[data-automation-id='createAccountContent'] [role='alert']");
            if (error is not null)
            {
                var errText = await ReadControlTextAsync(error);
                if (!string.IsNullOrWhiteSpace(errText) &&
                    !Regex.IsMatch(errText, @"page\s+is\s+loaded", RegexOptions.IgnoreCase))
                {
                    Console.WriteLine($"  Workday Create Account message: {errText}");
                    return (false, errText);
                }
            }
        }

        return (!await IsWorkdayAuthScreenAsync(page), "");
    }

    private static Task<ILocator?> FindWorkdayForgotPasswordLinkAsync(IPage page) =>
        FindFirstVisibleAsync(page,
            "[data-automation-id='forgotPasswordLink']",
            "[data-automation-id='forgotPasswordButton']",
            "button:has-text('Forgot your password')",
            "a:has-text('Forgot your password')",
            "button:has-text('Forgot Password')",
            "a:has-text('Forgot Password')",
            "button:has-text('Reset Password')",
            "a:has-text('Reset Password')",
            "[role='button']:has-text('Forgot your password')",
            "[role='link']:has-text('Forgot your password')");

    private static async Task<bool> TryTriggerWorkdayPasswordResetAsync(
        IPage page,
        string email,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        if (page.IsClosed || string.IsNullOrWhiteSpace(email))
        {
            return false;
        }

        try
        {
            var signInWithEmailBtn = await FindWorkdaySignInWithEmailButtonAsync(page);
            if (signInWithEmailBtn is not null)
            {
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, signInWithEmailBtn, "Workday", projectRoot, cancellationToken);
                await page.WaitForTimeoutAsync(1200);
            }

            var forgotLink = await FindWorkdayForgotPasswordLinkAsync(page);
            if (forgotLink is null)
            {
                return false;
            }

            Console.WriteLine("  Clicking 'Forgot your password?' on Workday...");
            await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, forgotLink, "Workday", projectRoot, cancellationToken);
            await page.WaitForTimeoutAsync(1000);
            await WaitForWorkdayPageHydrationAsync(page, cancellationToken);

            ILocator? emailInput = null;
            for (var wait = 0; wait < 20; wait++)
            {
                emailInput = await FindFirstVisibleAsync(page,
                    "[data-automation-id='email']",
                    "[data-automation-id='formField-email'] input",
                    "input[type='email']",
                    "input[autocomplete='email']",
                    "input[autocomplete='username']",
                    "input[aria-label*='Email' i]");
                if (emailInput is not null)
                {
                    break;
                }
                await page.WaitForTimeoutAsync(250);
            }
            if (emailInput is null)
            {
                return false;
            }

            await NoTimeoutPlaywright.SafeScrollIntoViewAsync(emailInput);
            await emailInput.FillAsync(email);
            await page.WaitForTimeoutAsync(300);

            var submitBtn = await FindFirstVisibleAsync(page,
                "[data-automation-id='click_filter'][aria-label*='Submit' i]",
                "[data-automation-id='forgotPasswordSubmitButton']",
                "[data-automation-id='resetPasswordSubmitButton']",
                "div[role='button']:has-text('Submit')",
                "[data-automation-id='click_filter']",
                "button[type='submit']",
                "button:has-text('Submit')",
                "button:has-text('Reset Password')",
                "button:has-text('Send')",
                "button:has-text('Continue')");
            if (submitBtn is not null)
            {
                await ClickWorkdayAuthSubmitAsync(submitBtn, emailInput);
            }
            else
            {
                await emailInput.PressAsync("Enter");
            }

            for (var poll = 0; poll < 10; poll++)
            {
                await page.WaitForTimeoutAsync(500);
                var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
                if (Regex.IsMatch(body, @"email\s+sent|reset\s+(?:link|email|instructions)|check\s+your\s+email|password\s+reset", RegexOptions.IgnoreCase))
                {
                    break;
                }
            }
            Console.WriteLine($"  Submitted Workday password reset request for {email}.");
            return true;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task ClickWorkdayAuthSubmitAsync(ILocator button, ILocator fallbackEnterField)
    {
        try
        {
            await NoTimeoutPlaywright.SafeScrollIntoViewAsync(button);
            await button.ClickAsync(new LocatorClickOptions { Timeout = 4000 });
            return;
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
        }

        try
        {
            await button.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 4000 });
            return;
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
        }

        try
        {
            await fallbackEnterField.PressAsync("Enter");
        }
        catch (PlaywrightException)
        {
        }
    }

    private static async Task<bool> TryClickWorkdayApplyModalOptionAsync(
        IPage page,
        bool hasResumePdf,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        var preferredSelectors = hasResumePdf
            ? new[]
            {
                "[data-automation-id='autofillWithResume']",
                "a:has-text('Autofill with Resume')",
                "button:has-text('Autofill with Resume')",
                "[data-automation-id='useMyLastApplication']",
                "a:has-text('Use My Last Application')",
                "button:has-text('Use My Last Application')",
                "[data-automation-id='applyManually']",
                "a:has-text('Apply Manually')",
                "button:has-text('Apply Manually')"
            }
            : new[]
            {
                "[data-automation-id='useMyLastApplication']",
                "a:has-text('Use My Last Application')",
                "button:has-text('Use My Last Application')",
                "[data-automation-id='applyManually']",
                "a:has-text('Apply Manually')",
                "button:has-text('Apply Manually')",
                "[data-automation-id='autofillWithResume']"
            };

        var option = await FindFirstVisibleAsync(page, preferredSelectors);
        if (option is null)
        {
            return false;
        }

        var label = await ReadControlTextAsync(option);
        Console.WriteLine($"  Selecting Workday apply option '{label}'...");
        await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, option, "Workday", projectRoot, cancellationToken);
        await page.WaitForTimeoutAsync(1500);
        return true;
    }

    private static async Task<bool> TryUploadWorkdayResumeAsync(IPage page, string resumePdfPath, CancellationToken cancellationToken)
    {
        try
        {
            var fileInputs = page.Locator("[data-automation-id='file-upload-input-ref'], input[type='file']");
            var count = await fileInputs.CountAsync();
            for (var i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var input = fileInputs.Nth(i);
                var alreadyUploaded = await input.GetAttributeAsync("data-workday-uploaded");
                if (string.Equals(alreadyUploaded, resumePdfPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Skip if Workday already shows a successfully attached file in this upload section.
                var hasExistingAttachment = await input.EvaluateAsync<bool>(
                    """
                    el => {
                        const section = el.closest('[data-automation-id="resumeSection"], [data-automation-id="file-upload-drop-zone"], section, form') || document.body;
                        return Boolean(section.querySelector('[data-automation-id="file-upload-item"], [data-automation-id="delete-file"]'));
                    }
                    """);
                if (hasExistingAttachment)
                {
                    continue;
                }

                await input.EvaluateAsync(
                    "(el, path) => el.setAttribute('data-workday-uploaded', path)",
                    resumePdfPath);
                await input.SetInputFilesAsync(resumePdfPath);
                Console.WriteLine($"  Uploaded resume to Workday: {Path.GetFileName(resumePdfPath)}");
                await page.WaitForTimeoutAsync(2500);
                return true;
            }
        }
        catch (PlaywrightException)
        {
        }

        return false;
    }

    private static async Task TryFillWorkdaySourcePromptAsync(IPage page, PersonalProfile? profile, CancellationToken cancellationToken)
    {
        try
        {
            var sourceInput = await FindFirstVisibleAsync(page,
                "[data-automation-id='sourcePrompt'] input",
                "[data-automation-id='formField-sourcePrompt'] input",
                "[data-automation-id*='sourcePrompt' i] input",
                "input[id*='source' i][placeholder='Search' i]",
                "input[data-automation-id='searchBox'][aria-label*='How Did You Hear' i]");

            if (sourceInput is null)
            {
                var byLabel = page.GetByLabel(new Regex(@"how\s+did\s+you\s+hear", RegexOptions.IgnoreCase));
                for (var i = 0; i < await byLabel.CountAsync(); i++)
                {
                    var candidate = byLabel.Nth(i);
                    if (await candidate.IsVisibleAsync())
                    {
                        sourceInput = candidate;
                        break;
                    }
                }
            }

            if (sourceInput is null)
            {
                var searchBoxes = await GetVisibleLocatorsAsync(page.Locator("input[placeholder='Search' i], input[data-automation-id='searchBox']"));
                foreach (var box in searchBoxes)
                {
                    var isHearAboutUs = await box.EvaluateAsync<bool>(
                        """
                        el => {
                            const field = el.closest('[data-automation-id^="formField"], fieldset, section, div[class*="formField" i]') || el.parentElement?.parentElement?.parentElement;
                            return /how\s+did\s+you\s+hear/i.test(field?.innerText || '');
                        }
                        """);
                    if (isHearAboutUs)
                    {
                        sourceInput = box;
                        break;
                    }
                }
            }

            if (sourceInput is null)
            {
                return;
            }

            var hasSelection = await sourceInput.EvaluateAsync<bool>(
                """
                el => {
                    const container = el.closest('[data-automation-id*="source" i], [data-automation-id="multiSelectContainer"], [data-automation-id^="formField"]') || el.parentElement?.parentElement;
                    return Boolean(container?.querySelector('[data-automation-id="selectedItem"], [data-automation-id="pill"], [data-automation-id="DELETE_charm"]'));
                }
                """);
            if (hasSelection)
            {
                await sourceInput.EvaluateAsync("el => el.setAttribute('data-codex-answered', 'Corporate Website')");
                return;
            }

            await NoTimeoutPlaywright.SafeScrollIntoViewAsync(sourceInput);
            await sourceInput.ClickAsync();
            await page.WaitForTimeoutAsync(500);

            // Preferred path for Workday's hierarchical "How Did You Hear About Us?*" prompt:
            // Step 1: "Website" (or "Job Board" if no Website category), Step 2: "Corporate Website" (or Dice/LinkedIn/first leaf).
            for (var depth = 0; depth < 3; depth++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Scope strictly to the currently active popup listbox so we never click options from unrelated fields (like Country Phone Code).
                var activeContainers = await GetVisibleLocatorsAsync(page.Locator("[data-automation-id='activeListContainer']"));
                var optionScope = activeContainers.Count > 0 ? activeContainers[^1] : page.Locator("body");
                var rawOptions = await GetVisibleLocatorsAsync(
                    optionScope.Locator("[data-automation-id='promptOption'], [data-automation-id='promptLeafNode'], [data-automation-id='menuItem'], [role='option']"));
                if (rawOptions.Count == 0)
                {
                    break;
                }

                // Filter out Workday's back-navigation header (e.g. "← Website") and unrelated country phone codes (e.g. "United States (+1)").
                var options = new List<(ILocator Locator, string Text)>();
                foreach (var opt in rawOptions)
                {
                    var isHeaderOrBack = await opt.EvaluateAsync<bool>(
                        "el => Boolean(el.closest('[data-automation-id=\"promptTitle\"], [data-automation-id=\"promptBackButton\"], [data-automation-id=\"backButton\"]'))");
                    if (isHeaderOrBack)
                    {
                        continue;
                    }
                    var text = await ReadControlTextAsync(opt);
                    if (string.IsNullOrWhiteSpace(text) || Regex.IsMatch(text, @"\(\+\d+\)"))
                    {
                        continue;
                    }
                    options.Add((opt, text));
                }

                if (options.Count == 0)
                {
                    break;
                }

                (ILocator Locator, string Text)? chosen = null;
                if (depth == 0)
                {
                    chosen = options.FirstOrDefault(o => o.Text.Equals("Website", StringComparison.OrdinalIgnoreCase));
                    if (chosen?.Locator is null)
                    {
                        chosen = options.FirstOrDefault(o => Regex.IsMatch(o.Text, @"\bcorporate\s+website\b", RegexOptions.IgnoreCase));
                    }
                    if (chosen?.Locator is null)
                    {
                        chosen = options.FirstOrDefault(o => Regex.IsMatch(o.Text, @"\bwebsite\b", RegexOptions.IgnoreCase));
                    }
                    if (chosen?.Locator is null)
                    {
                        chosen = options.FirstOrDefault(o => Regex.IsMatch(o.Text, @"\b(?:linkedin|job\s+boards?|career|online)\b", RegexOptions.IgnoreCase));
                    }
                }
                else
                {
                    chosen = options.FirstOrDefault(o => o.Text.Equals("Corporate Website", StringComparison.OrdinalIgnoreCase));
                    if (chosen?.Locator is null)
                    {
                        chosen = options.FirstOrDefault(o => Regex.IsMatch(o.Text, @"\bcorporate\s+website\b", RegexOptions.IgnoreCase));
                    }
                    if (chosen?.Locator is null)
                    {
                        chosen = options.FirstOrDefault(o => Regex.IsMatch(o.Text, @"\b(?:company\s+website|career\s+website|website|linkedin|indeed|dice|glassdoor)\b", RegexOptions.IgnoreCase));
                    }
                }

                var selected = chosen?.Locator is not null ? chosen.Value : options[0];
                await selected.Locator.ClickAsync();
                await page.WaitForTimeoutAsync(500);
                Console.WriteLine($"  Selected '{selected.Text}' for 'How Did You Hear About Us?'.");

                var nowSelected = await sourceInput.EvaluateAsync<bool>(
                    """
                    el => {
                        const container = el.closest('[data-automation-id*="source" i], [data-automation-id="multiSelectContainer"], [data-automation-id^="formField"]') || el.parentElement?.parentElement;
                        return Boolean(container?.querySelector('[data-automation-id="selectedItem"], [data-automation-id="pill"], [data-automation-id="DELETE_charm"]'));
                    }
                    """);
                if (nowSelected)
                {
                    await sourceInput.EvaluateAsync("(el, v) => el.setAttribute('data-codex-answered', v)", selected.Text);
                    break;
                }
            }

            // Close any remaining dropdown popup so its internal radio/checkbox option nodes are not scanned as standalone form questions.
            try
            {
                await page.Keyboard.PressAsync("Escape");
                await page.WaitForTimeoutAsync(200);
            }
            catch (PlaywrightException)
            {
            }
        }
        catch (PlaywrightException)
        {
        }
    }

    private static async Task<List<string>> ReadVisibleWorkdayValidationErrorsAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return [];
        }

        try
        {
            var raw = await page.EvaluateAsync<string[]>(
                """
                () => {
                    const isVisible = el => {
                        if (!el) return false;
                        const s = window.getComputedStyle(el);
                        const r = el.getBoundingClientRect();
                        return s.display !== 'none' && s.visibility !== 'hidden' && r.width > 0 && r.height > 0;
                    };
                    const clean = s => (s || '').replace(/\s+/g, ' ').trim();
                    const seen = new Set();
                    const results = [];
                    const add = text => {
                        const t = clean(text);
                        if (!t || t.length > 320) return;
                        if (/page\s+is\s+loaded/i.test(t)) return;
                        if (!seen.has(t.toLowerCase())) {
                            seen.add(t.toLowerCase());
                            results.push(t);
                        }
                    };

                    const candidates = document.querySelectorAll(
                        '[data-automation-id="errorMessage"], [data-automation-id="formError"], [data-automation-id*="error" i], [role="alert"]'
                    );
                    for (const el of candidates) {
                        if (!isVisible(el)) continue;
                        const text = clean(el.innerText || el.textContent);
                        if (!text) continue;
                        if (el.getAttribute('role') === 'alert' && !/error|required|invalid|must|please|enter|select|valid|missing|cannot/i.test(text)) {
                            continue;
                        }
                        // Prepend Work Experience panel heading if inside a Work Experience card so the user knows exactly which entry failed.
                        const panel = el.closest('[data-codex-work-panel], [data-automation-id^="workExperience-"]');
                        const panelHeading = panel ? clean((panel.querySelector('h3, h4, legend') || {}).innerText) : '';
                        add(panelHeading && !text.toLowerCase().includes(panelHeading.toLowerCase()) ? `${panelHeading}: ${text}` : text);
                    }

                    // Also catch aria-invalid inputs whose validation text is in aria-describedby.
                    for (const invalid of document.querySelectorAll('[aria-invalid="true"]')) {
                        if (!isVisible(invalid)) continue;
                        const descId = invalid.getAttribute('aria-describedby') || '';
                        for (const id of descId.split(/\s+/).filter(Boolean)) {
                            const desc = document.getElementById(id);
                            if (desc && isVisible(desc)) {
                                const panel = invalid.closest('[data-codex-work-panel], [data-automation-id^="workExperience-"]');
                                const panelHeading = panel ? clean((panel.querySelector('h3, h4, legend') || {}).innerText) : '';
                                const msg = clean(desc.innerText || desc.textContent);
                                if (msg) {
                                    add(panelHeading && !msg.toLowerCase().includes(panelHeading.toLowerCase()) ? `${panelHeading}: ${msg}` : msg);
                                }
                            }
                        }
                    }

                    return results.slice(0, 12);
                }
                """);
            return raw?.Where(s => !string.IsNullOrWhiteSpace(s)).ToList() ?? [];
        }
        catch (PlaywrightException)
        {
            return [];
        }
    }

    private static async Task VerifyAndSyncWorkdayWorkExperienceAsync(
        IPage page,
        IReadOnlyList<TailoredExperienceRole> expectedRoles,
        CancellationToken cancellationToken)
    {
        if (page.IsClosed || expectedRoles.Count == 0)
        {
            return;
        }

        try
        {
            var (section, panels) = await LocateWorkdayWorkExperienceSectionAndPanelsAsync(page);
            if (section is null || panels is null)
            {
                return;
            }

            if (string.Equals(await section.GetAttributeAsync("data-workday-exp-sync-done"), "true", StringComparison.OrdinalIgnoreCase))
            {
                await MarkWorkExperienceInputsAnsweredAsync(section);
                return;
            }

            var panelCount = await panels.CountAsync();
            if (panelCount == 0 && await section.Locator("button:has-text('Add')").CountAsync() == 0)
            {
                return;
            }

            const int MaxSyncPasses = 2;
            for (var pass = 1; pass <= MaxSyncPasses; pass++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (section, panels) = await LocateWorkdayWorkExperienceSectionAndPanelsAsync(page);
                if (section is null || panels is null)
                {
                    return;
                }

                panelCount = await panels.CountAsync();
                var mismatches = await InspectWorkdayExperienceMismatchesAsync(panels, expectedRoles, cancellationToken);
                if (mismatches.Count == 0)
                {
                    await MarkWorkExperienceInputsAnsweredAsync(section);
                    await section.EvaluateAsync("el => { el.setAttribute('data-workday-exp-verified', 'true'); el.setAttribute('data-workday-exp-sync-done', 'true'); }");
                    Console.WriteLine(pass == 1
                        ? $"  Verified Workday Work Experience ({expectedRoles.Count} role(s)) matches tailored resume."
                        : $"  Synced and verified all {expectedRoles.Count} Workday Work Experience role(s) against tailored resume (pass {pass - 1}/{MaxSyncPasses}).");
                    return;
                }

                Console.WriteLine($"  Workday Work Experience autofill mismatch detected ({panelCount} parsed vs {expectedRoles.Count} in tailored resume, pass {pass}/{MaxSyncPasses}):");
                foreach (var note in mismatches.Take(6))
                {
                    Console.WriteLine($"    - {note}");
                }
                Console.WriteLine($"  Syncing Workday Work Experience entries to match tailored resume (pass {pass}/{MaxSyncPasses})...");

                // 1. Delete bogus/split panels parsed by Workday autofill (e.g. bullet headings like
                // "Cloud Microservices Systems" parsed as a separate employer with blank title/unrecognized company)
                // BEFORE trimming trailing extra panels, so real employers stay aligned in order.
                for (var guard = 0; guard < 12 && await panels.CountAsync() > expectedRoles.Count; guard++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var currentCount = await panels.CountAsync();
                    var deleteIndex = -1;
                    for (var idx = 0; idx < currentCount; idx++)
                    {
                        var candidatePanel = panels.Nth(idx);
                        var candTitle = await ReadPanelInputValueAsync(candidatePanel, "[data-automation-id='jobTitle'], input[name='jobTitle'], [data-automation-id='formField-jobTitle'] input");
                        var candCompany = await ReadPanelInputValueAsync(candidatePanel, "[data-automation-id='company'], input[name='companyName'], input[name='company'], [data-automation-id='formField-company'] input, [data-automation-id='formField-companyName'] input");
                        var matchesAnyExpectedCompany = expectedRoles.Any(r => CompaniesLooselyMatch(candCompany, r.Company));
                        if (!matchesAnyExpectedCompany && (string.IsNullOrWhiteSpace(candTitle) || !string.IsNullOrWhiteSpace(candCompany)))
                        {
                            deleteIndex = idx;
                            Console.WriteLine($"    Removing bogus split Workday panel #{idx + 1} (Company='{candCompany}', Title='{candTitle}').");
                            break;
                        }
                    }

                    if (deleteIndex < 0)
                    {
                        deleteIndex = currentCount - 1;
                    }

                    var targetPanel = panels.Nth(deleteIndex);
                    var deleteBtn = targetPanel.Locator("[data-automation-id='panel-set-delete-button'], button:has-text('Delete')");
                    if (await deleteBtn.CountAsync() == 0)
                    {
                        break;
                    }
                    await ScrollCenterAsync(deleteBtn.First);
                    try
                    {
                        await deleteBtn.First.ClickAsync(new LocatorClickOptions { Timeout = 4000 });
                    }
                    catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
                    {
                        await deleteBtn.First.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 4000 });
                    }
                    await page.WaitForTimeoutAsync(500);
                    (section, panels) = await LocateWorkdayWorkExperienceSectionAndPanelsAsync(page);
                    if (section is null || panels is null)
                    {
                        return;
                    }
                }

                // 2. Add missing panels so we have one panel per tailored resume role.
                for (var guard = 0; guard < 12 && await panels.CountAsync() < expectedRoles.Count; guard++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var addBtn = section.Locator("[data-automation-id='add-button'], button:has-text('Add Another'), button:has-text('Add')");
                    if (await addBtn.CountAsync() == 0)
                    {
                        break;
                    }
                    await ScrollCenterAsync(addBtn.First);
                    try
                    {
                        await addBtn.First.ClickAsync(new LocatorClickOptions { Timeout = 4000 });
                    }
                    catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
                    {
                        await addBtn.First.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 4000 });
                    }
                    await page.WaitForTimeoutAsync(500);
                    (section, panels) = await LocateWorkdayWorkExperienceSectionAndPanelsAsync(page);
                    if (section is null || panels is null)
                    {
                        return;
                    }
                }

                // 3. Only update fields that actually differ or are blank so we finish quickly and never hang on already-valid fields.
                var syncedCount = Math.Min(await panels.CountAsync(), expectedRoles.Count);
                for (var i = 0; i < syncedCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var panel = panels.Nth(i);
                    var role = expectedRoles[i];

                    const string titleSel = "[data-automation-id='jobTitle'], input[name='jobTitle'], [data-automation-id='formField-jobTitle'] input";
                    const string companySel = "[data-automation-id='company'], input[name='companyName'], input[name='company'], [data-automation-id='formField-company'] input, [data-automation-id='formField-companyName'] input";
                    const string locationSel = "[data-automation-id='location'], input[name='location'], [data-automation-id='formField-location'] input";
                    const string descSel = "[data-automation-id='description'], textarea[data-automation-id='description'], textarea";

                    var actualTitle = await ReadPanelInputValueAsync(panel, titleSel);
                    if (!NormalizedTextEquals(actualTitle, role.Title))
                    {
                        await FillPanelInputAsync(panel, titleSel, role.Title);
                    }

                    var actualCompany = await ReadPanelInputValueAsync(panel, companySel);
                    if (!NormalizedTextEquals(actualCompany, role.Company))
                    {
                        await FillPanelInputAsync(panel, companySel, role.Company);
                    }

                    if (!string.IsNullOrWhiteSpace(role.Location))
                    {
                        var actualLocation = await ReadPanelInputValueAsync(panel, locationSel);
                        if (string.IsNullOrWhiteSpace(actualLocation))
                        {
                            await FillPanelInputAsync(panel, locationSel, role.Location);
                        }
                    }

                    if (ExperienceBankParser.TryParseExperienceDateRange(role.Dates, out var dateRange))
                    {
                        var currentCb = panel.Locator("[data-automation-id='currentlyWorkHere'], input[name='currentlyWorkHere'], [data-automation-id='formField-currentlyWorkHere'] input[type='checkbox'], input[type='checkbox']");
                        if (await currentCb.CountAsync() > 0)
                        {
                            var cb = currentCb.First;
                            var isChecked = await cb.IsCheckedAsync();
                            if (dateRange.IsCurrent && !isChecked)
                            {
                                await ScrollCenterAsync(cb);
                                try { await cb.CheckAsync(new LocatorCheckOptions { Timeout = 3000 }); }
                                catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { await cb.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 3000 }); }
                                await page.WaitForTimeoutAsync(300);
                            }
                            else if (!dateRange.IsCurrent && isChecked)
                            {
                                await ScrollCenterAsync(cb);
                                try { await cb.UncheckAsync(new LocatorUncheckOptions { Timeout = 3000 }); }
                                catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { await cb.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 3000 }); }
                                await page.WaitForTimeoutAsync(300);
                            }
                        }

                        var (actualStartMonth, actualStartYear) = await ReadWorkdayMonthYearDateAsync(panel, isEndDate: false);
                        if (actualStartMonth != dateRange.StartMonth || actualStartYear != dateRange.StartYear)
                        {
                            await FillWorkdayMonthYearDateAsync(page, panel, isEndDate: false, dateRange.StartMonth, dateRange.StartYear);
                        }

                        if (!dateRange.IsCurrent && dateRange.EndMonth.HasValue && dateRange.EndYear.HasValue)
                        {
                            var (actualEndMonth, actualEndYear) = await ReadWorkdayMonthYearDateAsync(panel, isEndDate: true);
                            if (actualEndMonth != dateRange.EndMonth.Value || actualEndYear != dateRange.EndYear.Value)
                            {
                                await FillWorkdayMonthYearDateAsync(page, panel, isEndDate: true, dateRange.EndMonth.Value, dateRange.EndYear.Value);
                            }
                        }
                    }

                    var description = FormatRoleDescriptionForWorkday(role);
                    if (!string.IsNullOrWhiteSpace(description))
                    {
                        var actualDesc = await ReadPanelInputValueAsync(panel, descSel);
                        if (!DescriptionMatchesRole(actualDesc, role))
                        {
                            await FillPanelInputAsync(panel, descSel, description);
                        }
                    }
                }

                await MarkWorkExperienceInputsAnsweredAsync(section);

                var remainingMismatches = await InspectWorkdayExperienceMismatchesAsync(panels, expectedRoles, cancellationToken);
                if (remainingMismatches.Count == 0)
                {
                    await section.EvaluateAsync("el => { el.setAttribute('data-workday-exp-verified', 'true'); el.setAttribute('data-workday-exp-sync-done', 'true'); }");
                    Console.WriteLine($"  Synced and verified all {expectedRoles.Count} Workday Work Experience role(s) against tailored resume (pass {pass}/{MaxSyncPasses}).");
                    return;
                }

                if (pass == MaxSyncPasses)
                {
                    await section.EvaluateAsync("el => el.setAttribute('data-workday-exp-sync-done', 'true')");
                    Console.WriteLine($"  Completed {MaxSyncPasses} Work Experience sync passes ({syncedCount} role(s)); {remainingMismatches.Count} detail(s) still differed — proceeding to submit and check for validation errors:");
                    foreach (var note in remainingMismatches.Take(6))
                    {
                        Console.WriteLine($"    - {note}");
                    }
                }
            }
        }
        catch (PlaywrightException ex)
        {
            Console.WriteLine($"  Workday Work Experience verification encountered a page error: {ex.Message}");
        }
    }

    private static async Task<(ILocator? Section, ILocator? Panels)> LocateWorkdayWorkExperienceSectionAndPanelsAsync(IPage page)
    {
        // Tag each visible Work Experience panel container in the DOM so we work uniformly across all Workday tenant DOM variants.
        var found = await page.EvaluateAsync<bool>(
            """
            () => {
                document.querySelectorAll('[data-codex-work-section]').forEach(el => el.removeAttribute('data-codex-work-section'));
                document.querySelectorAll('[data-codex-work-panel]').forEach(el => el.removeAttribute('data-codex-work-panel'));

                const isVisible = el => {
                    if (!el) return false;
                    const s = window.getComputedStyle(el);
                    const r = el.getBoundingClientRect();
                    return s.display !== 'none' && s.visibility !== 'hidden' && r.width > 0 && r.height > 0;
                };

                let section = document.querySelector('[data-automation-id="workExperienceSection"], [aria-labelledby="Work-Experience-section"]');
                if (!section || !isVisible(section)) {
                    const heading = Array.from(document.querySelectorAll('h2, h3, h4, legend'))
                        .find(h => /^\s*work\s+experience\s*$/i.test((h.innerText || '').trim()) && isVisible(h));
                    if (heading) {
                        section = heading.closest('[role="group"], section, div[data-automation-id]') || heading.parentElement;
                    }
                }

                // Collect individual Work Experience panels either by data-automation-id or by each Job Title input's card container.
                let panels = [];
                if (section) {
                    panels = Array.from(section.querySelectorAll('[data-automation-id^="workExperience-"]')).filter(isVisible);
                }
                if (panels.length === 0) {
                    const titleInputs = Array.from(document.querySelectorAll('[data-automation-id="jobTitle"], input[name="jobTitle"], [data-automation-id="formField-jobTitle"] input')).filter(isVisible);
                    for (const input of titleInputs) {
                        let node = input.parentElement;
                        let card = null;
                        for (let d = 0; node && d < 8 && node !== document.body; d++, node = node.parentElement) {
                            const hasCompany = Boolean(node.querySelector('[data-automation-id="company"], input[name="companyName"], input[name="company"], [data-automation-id="formField-company"] input, [data-automation-id="formField-companyName"] input'));
                            const titleCount = node.querySelectorAll('[data-automation-id="jobTitle"], input[name="jobTitle"], [data-automation-id="formField-jobTitle"] input').length;
                            if (hasCompany && titleCount === 1) {
                                card = node;
                                // Keep walking up only while this card still contains exactly 1 Job Title input and has date inputs or Delete button.
                                if (node.querySelector('[data-automation-id="dateInputWrapper"], [data-automation-id="dateSectionYear-input"], [data-automation-id="panel-set-delete-button"]')) {
                                    break;
                                }
                            }
                            if (titleCount > 1) break;
                        }
                        if (card && !panels.includes(card)) {
                            panels.push(card);
                        }
                    }
                }

                if (!section && panels.length > 0) {
                    section = panels[0].parentElement || document.body;
                }
                if (!section) return false;

                section.setAttribute('data-codex-work-section', 'true');
                panels.forEach((p, idx) => p.setAttribute('data-codex-work-panel', String(idx + 1)));
                return panels.length > 0 || Boolean(section.querySelector('[data-automation-id="add-button"], button'));
            }
            """);

        if (!found)
        {
            return (null, null);
        }

        var sectionLoc = page.Locator("[data-codex-work-section='true']").First;
        var panelsLoc = page.Locator("[data-codex-work-panel]");
        return (sectionLoc, panelsLoc);
    }

    private static async Task<List<string>> InspectWorkdayExperienceMismatchesAsync(
        ILocator panels,
        IReadOnlyList<TailoredExperienceRole> expectedRoles,
        CancellationToken cancellationToken)
    {
        var mismatches = new List<string>();
        var panelCount = await panels.CountAsync();
        if (panelCount != expectedRoles.Count)
        {
            mismatches.Add($"Role count mismatch: Workday has {panelCount}, tailored resume has {expectedRoles.Count}.");
        }

        var checkCount = Math.Min(panelCount, expectedRoles.Count);
        for (var i = 0; i < checkCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var panel = panels.Nth(i);
            var role = expectedRoles[i];

            var actualTitle = await ReadPanelInputValueAsync(panel, "[data-automation-id='jobTitle'], input[name='jobTitle'], [data-automation-id='formField-jobTitle'] input");
            var actualCompany = await ReadPanelInputValueAsync(panel, "[data-automation-id='company'], input[name='companyName'], input[name='company'], [data-automation-id='formField-company'] input, [data-automation-id='formField-companyName'] input");
            if (!NormalizedTextEquals(actualTitle, role.Title))
            {
                mismatches.Add($"Work Experience {i + 1}: Job Title is '{actualTitle}' (expected '{role.Title}').");
            }
            if (!NormalizedTextEquals(actualCompany, role.Company))
            {
                mismatches.Add($"Work Experience {i + 1}: Company is '{actualCompany}' (expected '{role.Company}').");
            }

            if (ExperienceBankParser.TryParseExperienceDateRange(role.Dates, out var dateRange))
            {
                var currentCb = panel.Locator("[data-automation-id='currentlyWorkHere'], input[name='currentlyWorkHere'], [data-automation-id='formField-currentlyWorkHere'] input[type='checkbox'], input[type='checkbox']");
                if (await currentCb.CountAsync() > 0)
                {
                    var isChecked = await currentCb.First.IsCheckedAsync();
                    if (isChecked != dateRange.IsCurrent)
                    {
                        mismatches.Add($"Work Experience {i + 1}: 'I currently work here' is {isChecked} (expected {dateRange.IsCurrent}).");
                    }
                }

                var (actualStartMonth, actualStartYear) = await ReadWorkdayMonthYearDateAsync(panel, isEndDate: false);
                if (actualStartMonth != dateRange.StartMonth || actualStartYear != dateRange.StartYear)
                {
                    mismatches.Add($"Work Experience {i + 1}: From date is '{actualStartMonth:D2}/{actualStartYear:D4}' (expected '{dateRange.StartMonth:D2}/{dateRange.StartYear:D4}').");
                }

                if (!dateRange.IsCurrent && dateRange.EndMonth.HasValue && dateRange.EndYear.HasValue)
                {
                    var (actualEndMonth, actualEndYear) = await ReadWorkdayMonthYearDateAsync(panel, isEndDate: true);
                    if (actualEndMonth != dateRange.EndMonth.Value || actualEndYear != dateRange.EndYear.Value)
                    {
                        mismatches.Add($"Work Experience {i + 1}: To date is '{actualEndMonth:D2}/{actualEndYear:D4}' (expected '{dateRange.EndMonth.Value:D2}/{dateRange.EndYear.Value:D4}').");
                    }
                }
            }

            var actualDesc = await ReadPanelInputValueAsync(panel, "[data-automation-id='description'], textarea[data-automation-id='description'], textarea");
            if (role.Bullets.Count > 0 && !DescriptionMatchesRole(actualDesc, role))
            {
                mismatches.Add($"Work Experience {i + 1}: Role Description is blank or missing bullets from tailored resume.");
            }
        }

        return mismatches;
    }

    private static async Task<ILocator?> FindWorkdayDateContainerAsync(ILocator panel, bool isEndDate)
    {
        var selector = isEndDate
            ? "[data-automation-id='formField-endDate'], [data-automation-id='formField-end-date'], [data-automation-id*='endDate' i]"
            : "[data-automation-id='formField-startDate'], [data-automation-id='formField-start-date'], [data-automation-id*='startDate' i]";
        var direct = panel.Locator(selector);
        if (await direct.CountAsync() > 0)
        {
            return direct.First;
        }

        var wrappers = panel.Locator("[data-automation-id='dateInputWrapper']");
        var wrapperCount = await wrappers.CountAsync();
        if (!isEndDate && wrapperCount >= 1)
        {
            return wrappers.Nth(0);
        }
        if (isEndDate && wrapperCount >= 2)
        {
            return wrappers.Nth(1);
        }

        return null;
    }

    private static async Task ScrollCenterAsync(ILocator target)
    {
        try
        {
            await target.EvaluateAsync("el => el.scrollIntoView({ block: 'center', inline: 'nearest' })");
        }
        catch (PlaywrightException)
        {
            await NoTimeoutPlaywright.SafeScrollIntoViewAsync(target);
        }
    }

    private static async Task FillPanelInputAsync(ILocator panel, string selector, string value)
    {
        var input = panel.Locator(selector);
        if (await input.CountAsync() == 0)
        {
            return;
        }
        var target = input.First;
        var text = value ?? "";
        await ScrollCenterAsync(target);
        try
        {
            await target.FillAsync(text, new LocatorFillOptions { Timeout = 4000 });
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            try
            {
                await target.FillAsync(text, new LocatorFillOptions { Force = true, Timeout = 4000 });
            }
            catch (Exception ex2) when (ex2 is PlaywrightException or TimeoutException)
            {
                await target.EvaluateAsync(
                    """
                    (el, v) => {
                        const proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
                        const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
                        if (setter) setter.call(el, v);
                        else el.value = v;
                        el.dispatchEvent(new Event('input', { bubbles: true }));
                        el.dispatchEvent(new Event('change', { bubbles: true }));
                        el.dispatchEvent(new Event('blur', { bubbles: true }));
                    }
                    """,
                    text);
            }
        }
        await target.EvaluateAsync("(el, v) => el.setAttribute('data-codex-answered', v)", text);
    }

    private static async Task<string> ReadPanelInputValueAsync(ILocator panel, string selector)
    {
        var input = panel.Locator(selector);
        if (await input.CountAsync() == 0)
        {
            return "";
        }
        try
        {
            return (await input.First.InputValueAsync()).Trim();
        }
        catch (PlaywrightException)
        {
            return "";
        }
    }

    private const string WorkdayMonthSpinSelector =
        "input[data-automation-id='dateSectionMonth-input'], input[aria-label='Month' i], [role='spinbutton'][aria-label='Month' i], input[placeholder='MM' i]";
    private const string WorkdayYearSpinSelector =
        "input[data-automation-id='dateSectionYear-input'], input[aria-label='Year' i], [role='spinbutton'][aria-label='Year' i], input[placeholder='YYYY' i]";

    private static async Task<(int Month, int Year)> ReadWorkdayMonthYearDateAsync(ILocator panel, bool isEndDate)
    {
        var container = await FindWorkdayDateContainerAsync(panel, isEndDate);
        if (container is null)
        {
            return (0, 0);
        }

        var monthInput = container.Locator(WorkdayMonthSpinSelector);
        var yearInput = container.Locator(WorkdayYearSpinSelector);
        if (await monthInput.CountAsync() > 0 && await yearInput.CountAsync() > 0)
        {
            var mText = await ReadDateSpinValueAsync(monthInput.First);
            var yText = await ReadDateSpinValueAsync(yearInput.First);
            int.TryParse(mText, out var m);
            int.TryParse(yText, out var y);
            return (m, y);
        }

        var single = container.Locator("input");
        if (await single.CountAsync() > 0)
        {
            var raw = (await single.First.InputValueAsync()).Trim();
            var match = Regex.Match(raw, @"^(?<m>\d{1,2})\s*/\s*(?<y>\d{4})$");
            if (match.Success &&
                int.TryParse(match.Groups["m"].Value, out var m) &&
                int.TryParse(match.Groups["y"].Value, out var y))
            {
                return (m, y);
            }
        }

        return (0, 0);
    }

    private static async Task<string> ReadDateSpinValueAsync(ILocator input)
    {
        try
        {
            var ariaNow = (await input.GetAttributeAsync("aria-valuenow") ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(ariaNow) && ariaNow.All(char.IsDigit))
            {
                return ariaNow;
            }
            var tag = (await input.EvaluateAsync<string>("el => (el.tagName || '').toUpperCase()")).Trim();
            if (tag == "INPUT")
            {
                var val = (await input.InputValueAsync()).Trim();
                if (!string.IsNullOrWhiteSpace(val) && val.All(char.IsDigit))
                {
                    return val;
                }
            }
            else
            {
                var text = (await input.InnerTextAsync()).Trim();
                if (!string.IsNullOrWhiteSpace(text) && text.All(char.IsDigit))
                {
                    return text;
                }
            }
        }
        catch (PlaywrightException)
        {
        }
        return "";
    }

    private static async Task FillWorkdayMonthYearDateAsync(IPage page, ILocator panel, bool isEndDate, int month, int year)
    {
        var container = await FindWorkdayDateContainerAsync(panel, isEndDate);
        if (container is null)
        {
            return;
        }

        var monthText = month.ToString("D2");
        var yearText = year.ToString("D4");
        var monthInput = container.Locator(WorkdayMonthSpinSelector);
        var yearInput = container.Locator(WorkdayYearSpinSelector);
        if (await monthInput.CountAsync() > 0 && await yearInput.CountAsync() > 0)
        {
            await FillWorkdayDateSpinInputAsync(page, monthInput.First, monthText);
            await FillWorkdayDateSpinInputAsync(page, yearInput.First, yearText);
            return;
        }

        var single = container.Locator("input");
        if (await single.CountAsync() > 0)
        {
            await ScrollCenterAsync(single.First);
            try
            {
                await single.First.FillAsync($"{monthText}/{yearText}", new LocatorFillOptions { Timeout = 4000 });
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
            {
                await single.First.FillAsync($"{monthText}/{yearText}", new LocatorFillOptions { Force = true, Timeout = 4000 });
            }
            await single.First.EvaluateAsync("(el, v) => el.setAttribute('data-codex-answered', v)", $"{monthText}/{yearText}");
        }
    }

    private static async Task FillWorkdayDateSpinInputAsync(IPage page, ILocator input, string digits)
    {
        await ScrollCenterAsync(input);
        try
        {
            await input.ClickAsync(new LocatorClickOptions { Timeout = 4000 });
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            try
            {
                await input.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 4000 });
            }
            catch (Exception ex2) when (ex2 is PlaywrightException or TimeoutException)
            {
                await input.EvaluateAsync(
                    """
                    el => {
                        el.scrollIntoView({ block: 'center', inline: 'center' });
                        el.focus();
                        el.click();
                    }
                    """);
            }
        }
        await page.Keyboard.PressAsync("Control+A");
        await page.Keyboard.PressAsync("Backspace");
        await page.Keyboard.TypeAsync(digits, new KeyboardTypeOptions { Delay = 25 });
        await page.WaitForTimeoutAsync(100);

        var current = await ReadDateSpinValueAsync(input);
        if (!int.TryParse(current, out var parsedCurrent) || !int.TryParse(digits, out var expectedVal) || parsedCurrent != expectedVal)
        {
            try
            {
                var tag = (await input.EvaluateAsync<string>("el => (el.tagName || '').toUpperCase()")).Trim();
                if (tag == "INPUT")
                {
                    await input.FillAsync(digits, new LocatorFillOptions { Force = true, Timeout = 3000 });
                }
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
            {
            }
        }
        await page.Keyboard.PressAsync("Tab");
        await input.EvaluateAsync("(el, v) => el.setAttribute('data-codex-answered', v)", digits);
    }

    private static async Task MarkWorkExperienceInputsAnsweredAsync(ILocator section)
    {
        try
        {
            await section.EvaluateAsync(
                """
                root => {
                    root.querySelectorAll('input:not([type="checkbox"]):not([type="radio"]):not([type="file"]), textarea').forEach(el => {
                        if ((el.value || '').trim().length > 0 || (el.getAttribute('aria-valuenow') || '').trim().length > 0) {
                            el.setAttribute('data-codex-answered', el.value || el.getAttribute('aria-valuenow') || 'verified');
                        }
                    });
                    root.querySelectorAll('input[type="checkbox"][name="currentlyWorkHere"], input[type="checkbox"][data-automation-id="currentlyWorkHere"]').forEach(el => {
                        el.setAttribute('data-codex-answered', el.checked ? 'true' : 'false');
                    });
                }
                """);
        }
        catch (PlaywrightException)
        {
        }
    }

    private static string FormatRoleDescriptionForWorkday(TailoredExperienceRole role)
    {
        if (role.Bullets is null || role.Bullets.Count == 0)
        {
            return "";
        }

        var lines = new List<string>();
        foreach (var bullet in role.Bullets)
        {
            var text = Regex.Replace(bullet.Text ?? "", @"[<>\[\]""{}\\]", "").Trim();
            var lead = Regex.Replace(bullet.LeadIn ?? "", @"[<>\[\]""{}\\]", "").Trim().TrimEnd(':');
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }
            lines.Add(string.IsNullOrWhiteSpace(lead) ? $"- {text}" : $"- {lead}: {text}");
        }

        var joined = string.Join("\n", lines);
        return joined.Length <= 1900 ? joined : joined[..1897] + "...";
    }

    private static bool CompaniesLooselyMatch(string? actual, string? expected)
    {
        var a = Regex.Replace(actual ?? "", @"[^\p{L}\p{N}]+", " ").Trim().ToLowerInvariant();
        var e = Regex.Replace(expected ?? "", @"[^\p{L}\p{N}]+", " ").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(e))
        {
            return false;
        }
        var eBase = Regex.Replace((expected ?? "").Split('(')[0], @"[^\p{L}\p{N}]+", " ").Trim().ToLowerInvariant();
        return a == e || a.Contains(e, StringComparison.Ordinal) || e.Contains(a, StringComparison.Ordinal) ||
               (eBase.Length >= 3 && (a.Contains(eBase, StringComparison.Ordinal) || eBase.Contains(a, StringComparison.Ordinal)));
    }

    private static bool DescriptionMatchesRole(string? actualDesc, TailoredExperienceRole role)
    {
        if (role.Bullets is null || role.Bullets.Count == 0)
        {
            return true;
        }
        var normActual = Regex.Replace(actualDesc ?? "", @"[^\p{L}\p{N}]+", " ").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normActual))
        {
            return false;
        }
        foreach (var bullet in role.Bullets)
        {
            var normText = Regex.Replace(bullet.Text ?? "", @"[^\p{L}\p{N}]+", " ").Trim().ToLowerInvariant();
            if (normText.Length < 12)
            {
                continue;
            }
            var probe = normText.Length <= 42 ? normText : normText[..42].Trim();
            if (!normActual.Contains(probe, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool NormalizedTextEquals(string? a, string? b)
    {
        var na = Regex.Replace(a ?? "", @"\s+", " ").Trim();
        var nb = Regex.Replace(b ?? "", @"\s+", " ").Trim();
        return na.Equals(nb, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task TryFillWorkdaySignatureDateAsync(IPage page)
    {
        try
        {
            var today = DateTime.Now;
            var monthInput = await FindFirstVisibleAsync(page,
                "[data-automation-id='dateSectionMonth-input']",
                "input[aria-label='Month']");
            var dayInput = await FindFirstVisibleAsync(page,
                "[data-automation-id='dateSectionDay-input']",
                "input[aria-label='Day']");
            var yearInput = await FindFirstVisibleAsync(page,
                "[data-automation-id='dateSectionYear-input']",
                "input[aria-label='Year']");

            if (monthInput is not null && dayInput is not null && yearInput is not null)
            {
                var monthVal = (await monthInput.InputValueAsync()).Trim();
                var dayVal = (await dayInput.InputValueAsync()).Trim();
                var yearVal = (await yearInput.InputValueAsync()).Trim();
                if (string.IsNullOrEmpty(monthVal) && string.IsNullOrEmpty(dayVal) && string.IsNullOrEmpty(yearVal))
                {
                    await monthInput.FillAsync(today.ToString("MM"));
                    await dayInput.FillAsync(today.ToString("dd"));
                    await yearInput.FillAsync(today.ToString("yyyy"));
                    Console.WriteLine($"  Filled Workday date field with {today:MM/dd/yyyy}.");
                }
            }
        }
        catch (PlaywrightException)
        {
        }
    }

    private static async Task<ILocator?> FindWorkdayApplyButtonAsync(IPage page)
    {
        var byAutomation = await FindFirstVisibleAsync(page,
            "[data-automation-id='adventureButton']",
            "a[data-automation-id='adventureButton']",
            "button[data-automation-id='adventureButton']");
        if (byAutomation is not null)
        {
            return byAutomation;
        }

        var applyRegex = new Regex(@"^\s*(?:apply(?:\s+now)?|continue\s+application|resume\s+application)\s*$", RegexOptions.IgnoreCase);
        foreach (var role in new[] { AriaRole.Button, AriaRole.Link })
        {
            var matches = await GetVisibleLocatorsAsync(page.GetByRole(role, new() { NameRegex = applyRegex }));
            foreach (var match in matches)
            {
                if (await match.IsEnabledAsync())
                {
                    return match;
                }
            }
        }
        return null;
    }

    private static async Task<ILocator?> FindWorkdayPrimaryButtonAsync(IPage page, Regex namePattern)
    {
        var bottomNext = await FindFirstVisibleAsync(page,
            "[data-automation-id='pageFooterNextButton']",
            "[data-automation-id='bottom-navigation-next-button']",
            "button:has-text('Save and Continue')");
        if (bottomNext is not null && await bottomNext.IsEnabledAsync())
        {
            var label = await ReadControlTextAsync(bottomNext);
            if (namePattern.IsMatch(label))
            {
                return bottomNext;
            }
        }

        var buttons = await GetVisibleLocatorsAsync(page.GetByRole(AriaRole.Button, new() { NameRegex = namePattern }));
        var enabled = new List<ILocator>();
        foreach (var btn in buttons)
        {
            if (await btn.IsEnabledAsync())
            {
                enabled.Add(btn);
            }
        }
        if (enabled.Count == 1)
        {
            return enabled[0];
        }
        return enabled.Count > 1 ? enabled[^1] : null;
    }

    private static async Task<bool> HasVisibleWorkdayFormFieldsAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            return await page.EvaluateAsync<bool>(
                """
                () => {
                    const excluded = 'header, nav, footer, [role="search"]';
                    const fields = Array.from(document.querySelectorAll(
                        'input:not([type="hidden"]):not([type="search"]):not([type="submit"]):not([type="button"]), textarea, select, button[aria-haspopup="listbox"], [role="combobox"], [data-automation-id="file-upload-input-ref"]'
                    ));
                    for (const el of fields) {
                        if (el.closest(excluded)) continue;
                        const style = window.getComputedStyle(el);
                        const rect = el.getBoundingClientRect();
                        if (el.type === 'file') return true;
                        if (style.display !== 'none' && style.visibility !== 'hidden' && rect.width > 0 && rect.height > 0) {
                            return true;
                        }
                    }
                    return false;
                }
                """);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<string> GetWorkdayStepSignatureAsync(IPage page)
    {
        try
        {
            var heading = await page.EvaluateAsync<string>(
                """
                () => {
                    const h = document.querySelector('[data-automation-id="progressBarActiveStep"], h2, h1');
                    return (h?.innerText || '').replace(/\s+/g, ' ').trim();
                }
                """);
            return $"{page.Url}|{heading}";
        }
        catch (PlaywrightException)
        {
            return page.Url;
        }
    }

    private static async Task WaitForWorkdayPageHydrationAsync(IPage page, CancellationToken cancellationToken)
    {
        if (page.IsClosed)
        {
            return;
        }

        try
        {
            await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
        }
        catch (PlaywrightException)
        {
        }

        await page.WaitForTimeoutAsync(1200);
        for (var poll = 0; poll < 16 && !page.IsClosed; poll++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await IsWorkdayAuthScreenAsync(page) ||
                await FindWorkdayApplyButtonAsync(page) is not null ||
                await HasVisibleWorkdayFormFieldsAsync(page))
            {
                break;
            }
            var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
            if (JobClosedText.IsMatch(body) || ConfirmationText.IsMatch(body) || AlreadyAppliedText.IsMatch(body))
            {
                break;
            }
            await page.WaitForTimeoutAsync(500);
        }
    }

    private static async Task WaitForWorkdayNextStepReadyAsync(IPage page, string previousStepSignature, CancellationToken cancellationToken)
    {
        if (page.IsClosed)
        {
            return;
        }

        await page.WaitForTimeoutAsync(1500);
        await WaitForWorkdayBusySpinnerToClearAsync(page, cancellationToken);

        // Workday's "Autofill with Resume" -> "My Information" transition can parse the PDF for 4-15 seconds before rendering form fields and Save and Continue.
        for (var poll = 0; poll < 30 && !page.IsClosed; poll++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await WaitForWorkdayBusySpinnerToClearAsync(page, cancellationToken);

            var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
            if (ConfirmationText.IsMatch(body) || await IsWorkdayAuthScreenAsync(page))
            {
                return;
            }

            var currentSignature = await GetWorkdayStepSignatureAsync(page);
            var stepChanged = !string.IsNullOrWhiteSpace(previousStepSignature) &&
                              !string.Equals(currentSignature, previousStepSignature, StringComparison.Ordinal);
            var hasReadyControls = await HasVisibleWorkdayFormFieldsAsync(page) ||
                                   await FindWorkdayPrimaryButtonAsync(page, NextButtonName) is not null ||
                                   await FindWorkdayPrimaryButtonAsync(page, PreferredSubmitButtonName) is not null;

            if (stepChanged && hasReadyControls)
            {
                return;
            }
            if (poll >= 6 && hasReadyControls)
            {
                return;
            }

            await page.WaitForTimeoutAsync(500);
        }
    }

    private static async Task WaitForWorkdayBusySpinnerToClearAsync(IPage page, CancellationToken cancellationToken)
    {
        for (var poll = 0; poll < 30 && !page.IsClosed; poll++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var spinners = page.Locator("[data-automation-id='loadingSpinner'], [data-automation-id*='spinner' i], [aria-busy='true'][role='progressbar'], [role='progressbar']");
                var count = await spinners.CountAsync();
                var anyVisible = false;
                for (var i = 0; i < count; i++)
                {
                    if (await spinners.Nth(i).IsVisibleAsync())
                    {
                        anyVisible = true;
                        break;
                    }
                }
                if (!anyVisible)
                {
                    return;
                }
            }
            catch (PlaywrightException)
            {
                return;
            }
            await page.WaitForTimeoutAsync(400);
        }
    }

    private static async Task<string?> ReadWorkdayJobTitleAsync(IPage page)
    {
        try
        {
            var title = await page.EvaluateAsync<string>(
                """
                () => {
                    const el = document.querySelector('[data-automation-id="jobPostingHeader"] h2, [data-automation-id="jobPostingHeader"] h1, [data-automation-id="jobPostingHeader"], h1');
                    return (el?.innerText || '').replace(/\s+/g, ' ').trim();
                }
                """);
            if (string.IsNullOrWhiteSpace(title) ||
                Regex.IsMatch(title, @"^(?:sign\s+in|create\s+account|careers?|search\s+for\s+jobs)$", RegexOptions.IgnoreCase))
            {
                return null;
            }
            return title;
        }
        catch (PlaywrightException)
        {
            return null;
        }
    }

    private static async Task<string> ReadWorkdayLocationAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<string>(
                """
                () => {
                    const isInsideSimilarJobs = el => Boolean(
                        el.closest('[data-automation-id="similarJobs"], [data-automation-id="similarJob"], [data-automation-id*="similar" i], aside, [aria-label*="Similar" i]')
                    );
                    const isVisible = el => {
                        if (!el) return false;
                        const s = window.getComputedStyle(el);
                        const r = el.getBoundingClientRect();
                        return s.display !== 'none' && s.visibility !== 'hidden' && r.width > 0 && r.height > 0;
                    };
                    const root = document.querySelector('[data-automation-id="jobPostingPage"], [data-automation-id="job-posting-details"], main') || document;
                    const parts = [];
                    for (const sel of ['[data-automation-id="locations"]', '[data-automation-id="remoteType"]', '[data-automation-id="time"]']) {
                        // Only take the primary job posting's metadata (first visible match outside Similar Jobs sidebar).
                        const matches = Array.from(root.querySelectorAll(sel)).filter(el => isVisible(el) && !isInsideSimilarJobs(el));
                        if (matches.length > 0) {
                            let t = (matches[0].innerText || '').replace(/\s+/g, ' ').trim();
                            t = t.replace(/^(?:locations?|remote\s+type|time\s+type)\s*[:\-]?\s*/i, '').trim();
                            if (t) parts.push(t);
                        }
                    }
                    return parts.join(' | ');
                }
                """);
        }
        catch (PlaywrightException)
        {
            return "";
        }
    }

    private static bool IsEligibleWorkdayLocation(string locationText, string bodyText, string pageUrl, string title, string snippet)
    {
        // Strip Workday's accessible field prefixes ("remote type", "locations", "time type") so the label "remote type"
        // itself never falsely matches \bremote\b on "remote type Office" or "remote type Hybrid".
        var cleanedLocation = Regex.Replace(
            locationText ?? "",
            @"(?:^|\|\s*)(?:locations?|remote\s+type|time\s+type)\s*[:\-]?\s*",
            m => m.Value.StartsWith("|") ? "| " : "",
            RegexOptions.IgnoreCase).Trim();

        var hasExplicitNonRemoteHeader = !string.IsNullOrWhiteSpace(cleanedLocation) &&
            Regex.IsMatch(
                cleanedLocation,
                @"\b(?:hybrid|on[\s-]?site(?:\s+only)?|in[\s-]?office|in[\s-]?person|office)\b",
                RegexOptions.IgnoreCase);
        var headerMentionsRemote = !string.IsNullOrWhiteSpace(cleanedLocation) &&
            Regex.IsMatch(cleanedLocation, @"\bremote\b", RegexOptions.IgnoreCase);
        var headerHasNonUs = !string.IsNullOrWhiteSpace(cleanedLocation) &&
            NonUsCountryOnlyPattern.IsMatch(cleanedLocation);
        var headerHasUs = !string.IsNullOrWhiteSpace(cleanedLocation) &&
            UsLocationSignalPattern.IsMatch(cleanedLocation);

        // Hard reject: Workday's own job metadata explicitly says Office / Onsite / Hybrid / In-Person (without Remote), or non-US only.
        if (headerHasNonUs && !headerHasUs)
        {
            return false;
        }
        if (hasExplicitNonRemoteHeader && !headerMentionsRemote)
        {
            return false;
        }

        // Hard reject: Job description explicitly states the role is onsite / in-office (e.g. "This role will be onsite at our Dallas, TX ... location")
        // unless the Workday header itself explicitly declares Remote.
        if (!headerMentionsRemote &&
            !string.IsNullOrWhiteSpace(bodyText) &&
            Regex.IsMatch(
                bodyText,
                @"\b(?:this\s+(?:role|position|job|opportunity)\s+(?:is|will\s+be)\s+(?:located\s+)?(?:on[\s-]?site|in[\s-]?office|in[\s-]?person|hybrid)|must\s+(?:work|be)\s+(?:on[\s-]?site|in[\s-]?office)|on[\s-]?site\s+(?:only|role|position|at\s+our)|in[\s-]?office\s+(?:only|role|position)|not\s+(?:eligible\s+for\s+|a\s+)?remote)\b",
                RegexOptions.IgnoreCase))
        {
            return false;
        }

        if (RemoteLocationFilter.IsEligibleRemoteLocationText(cleanedLocation))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(cleanedLocation))
        {
            if (headerMentionsRemote && (!headerHasNonUs || headerHasUs))
            {
                return true;
            }
        }

        // If Workday's own location header exists and does NOT mention Remote (e.g. "locations Dallas, TX"),
        // require an explicit Remote indicator in the URL, title, or explicit remote-work phrase in the JD
        // (never just a stray word "remote" in a Google snippet or Similar Jobs sidebar).
        var urlAndTitle = $"{Uri.UnescapeDataString(pageUrl ?? "")}\n{title}";
        var hasNonUsInUrlOrTitle = NonUsCountryOnlyPattern.IsMatch(urlAndTitle) && !UsLocationSignalPattern.IsMatch(urlAndTitle);
        if (hasNonUsInUrlOrTitle)
        {
            return false;
        }

        var remoteInUrlOrTitle = Regex.IsMatch(urlAndTitle, @"\bremote\b", RegexOptions.IgnoreCase);
        var explicitRemoteInBody = !string.IsNullOrWhiteSpace(bodyText) &&
            Regex.IsMatch(
                bodyText,
                @"\b(?:100%\s+remote|fully\s+remote|remote[\s-]*first|work\s+from\s+home|remote\s+(?:role|position|opportunity|work\s+arrangement|eligible)|this\s+(?:role|position)\s+(?:is|can\s+be)\s+remote)\b",
                RegexOptions.IgnoreCase);
        var hasUsSignal = headerHasUs || UsLocationSignalPattern.IsMatch($"{urlAndTitle}\n{bodyText}");

        if ((remoteInUrlOrTitle || explicitRemoteInBody) && hasUsSignal)
        {
            return true;
        }

        return false;
    }

    private static async Task DismissGoogleConsentIfPresentAsync(IPage page)
    {
        var consentButton = await FindFirstVisibleAsync(page,
            "button:has-text('Accept all')",
            "button:has-text('I agree')",
            "button[id='L2AGLb']");
        if (consentButton is not null)
        {
            try
            {
                await consentButton.ClickAsync();
                await page.WaitForTimeoutAsync(1000);
            }
            catch (PlaywrightException)
            {
            }
        }
    }

    private static async Task<bool> HasVisibleCaptchaAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            if (page.Url.Contains("/sorry/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var captchaFrames = page.Locator("iframe[src*='recaptcha' i], iframe[src*='hcaptcha' i], iframe[src*='turnstile' i], #captcha-form");
            for (var i = 0; i < await captchaFrames.CountAsync(); i++)
            {
                if (await captchaFrames.Nth(i).IsVisibleAsync())
                {
                    return true;
                }
            }

            var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
            return Regex.IsMatch(body, @"unusual\s+traffic\s+from\s+your\s+computer\s+network|our\s+systems\s+have\s+detected\s+unusual\s+traffic", RegexOptions.IgnoreCase);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitForGoogleCaptchaIfPresentAsync(IPage page, CancellationToken cancellationToken)
    {
        if (!await HasVisibleCaptchaAsync(page))
        {
            return true;
        }

        Console.Write("\a");
        Console.WriteLine();
        Console.WriteLine("===============================================================");
        Console.WriteLine("[ACTION REQUIRED] Google asked for human verification / CAPTCHA.");
        Console.WriteLine("Please complete the verification directly in the browser window. The runner will automatically continue once Google search results appear.");
        Console.WriteLine("===============================================================");
        Console.WriteLine();

        while (!cancellationToken.IsCancellationRequested && !page.IsClosed)
        {
            await page.WaitForTimeoutAsync(1000);
            if (!await HasVisibleCaptchaAsync(page))
            {
                await page.WaitForTimeoutAsync(1000);
                Console.WriteLine("Google search results are ready; resuming scan.");
                return true;
            }
        }

        return false;
    }

    private static async Task<List<JobListing>> ReadGoogleWorkdayListingsAsync(IPage page)
    {
        var results = await SearchEngineFallbackHelper.ReadCurrentSearchPageResultsAsync(page, RequiredTargetDomain);
        return BuildWorkdayListingsFromResults(results);
    }

    private static List<JobListing> BuildWorkdayListingsFromResults(List<SearchEngineResult> results)
    {
        var listings = new List<JobListing>();
        var dedupe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var probe in results)
        {
            var canonicalKey = probe.IsSearchEngineRedirect
                ? probe.Href.Trim()
                : CanonicalizeWorkdayJobUrl(probe.Href);
            if (!dedupe.Add(canonicalKey))
            {
                continue;
            }

            var company = !string.IsNullOrWhiteSpace(probe.Cite)
                ? ExtractCompanyFromCiteOrUrl(probe.Cite)
                : probe.IsSearchEngineRedirect ? "" : ExtractCompanyFromWorkdayHost(probe.Href);
            if (string.IsNullOrWhiteSpace(company) && !probe.IsSearchEngineRedirect)
            {
                company = ExtractCompanyFromWorkdayHost(probe.Href);
            }
            var title = CleanGoogleWorkdayTitle(probe.Title, company);
            listings.Add(new JobListing(canonicalKey, probe.Href, title, company, probe.Snippet));
        }

        return listings;
    }

    private static Task WaitForGoogleRedirectSettleAsync(IPage page, CancellationToken cancellationToken) =>
        SearchEngineFallbackHelper.WaitForSearchRedirectSettleAsync(page, cancellationToken);

    private static string ExtractCompanyFromCiteOrUrl(string citeOrUrl)
    {
        var match = Regex.Match(citeOrUrl ?? "", @"https?://([a-z0-9\-]+)\.", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : "";
    }

    private static bool IsAlreadyAppliedWorkdayJob(HashSet<string> appliedJobs, string candidateUrl)
    {
        if (appliedJobs.Contains(candidateUrl))
        {
            return true;
        }

        var candidateReqKey = ExtractWorkdayHostAndReqId(candidateUrl);
        if (string.IsNullOrWhiteSpace(candidateReqKey))
        {
            return false;
        }

        foreach (var existing in appliedJobs)
        {
            if (candidateReqKey.Equals(ExtractWorkdayHostAndReqId(existing), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string? ExtractWorkdayHostAndReqId(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }
        var path = Regex.Replace(uri.AbsolutePath.TrimEnd('/'), @"/apply(?:/.*)?$", "", RegexOptions.IgnoreCase);
        var match = Regex.Match(path, @"_([A-Za-z0-9\-]{4,})$");
        return match.Success ? $"{uri.Host.ToLowerInvariant()}::{match.Groups[1].Value.ToLowerInvariant()}" : null;
    }

    private static string CanonicalizeWorkdayJobUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url.Trim();
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        path = Regex.Replace(path, @"/apply(?:/.*)?$", "", RegexOptions.IgnoreCase);
        return $"{uri.Scheme}://{uri.Host}{path}";
    }

    private static string ExtractCompanyFromWorkdayHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "";
        }

        var hostParts = uri.Host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return hostParts.Length > 0 ? hostParts[0] : "";
    }

    private static string CleanGoogleWorkdayTitle(string rawTitle, string company)
    {
        var title = Regex.Replace(rawTitle ?? "", @"\s+", " ").Trim();
        title = Regex.Replace(title, @"\s*[-|–—]\s*(?:Myworkdayjobs\.com|Workday).*$", "", RegexOptions.IgnoreCase).Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.IsNullOrWhiteSpace(company) ? "Workday Job" : $"Workday Job ({company})";
        }
        return title;
    }

    private static async Task<bool> TryRecoverGooglePast24HoursViaUiAsync(IPage page, CancellationToken cancellationToken)
    {
        if (page.IsClosed)
        {
            return false;
        }

        Console.WriteLine("Google returned 0 results for direct tbs=qdr:d URL; opening base search and applying Tools -> Past 24 hours...");
        await page.GotoAsync(GoogleBaseSearchUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
        await page.WaitForTimeoutAsync(1500);
        await DismissGoogleConsentIfPresentAsync(page);
        if (!await WaitForGoogleCaptchaIfPresentAsync(page, cancellationToken))
        {
            return false;
        }

        // If even unfiltered Google search returned 0 results (Google shadow-zero on site: queries in automated Chromium),
        // jump straight to Bing / DuckDuckGo (Past 24 hours).
        if ((await ReadGoogleWorkdayListingsAsync(page)).Count == 0)
        {
            return await SearchEngineFallbackHelper.TryFallbackToBingOrDuckDuckGoAsync(page, SearchQuery, RequiredTargetDomain, cancellationToken);
        }

        // Click Tools -> Any time -> Past 24 hours so Google generates its own session-bound time filter URL.
        try
        {
            var toolsBtn = await FindFirstVisibleAsync(page, "#hdtb-tls", "div[role='button']:has-text('Tools')", "button:has-text('Tools')");
            if (toolsBtn is not null)
            {
                await toolsBtn.ClickAsync();
                await page.WaitForTimeoutAsync(600);
            }

            var anyTimeBtn = await FindFirstVisibleAsync(page,
                "div[role='button']:has-text('Any time')",
                "span:has-text('Any time')",
                "[aria-label='Any time']");
            if (anyTimeBtn is not null)
            {
                await anyTimeBtn.ClickAsync();
                await page.WaitForTimeoutAsync(600);
            }

            var past24h = await FindFirstVisibleAsync(page,
                "a:has-text('Past 24 hours')",
                "[role='menuitem']:has-text('Past 24 hours')",
                "a[href*='qdr:d']");
            if (past24h is not null)
            {
                Console.WriteLine("Applying Google UI filter: Past 24 hours...");
                await past24h.ClickAsync();
                await page.WaitForTimeoutAsync(2000);
                if (!await WaitForGoogleCaptchaIfPresentAsync(page, cancellationToken))
                {
                    return false;
                }
                if ((await ReadGoogleWorkdayListingsAsync(page)).Count > 0)
                {
                    return true;
                }
            }
        }
        catch (PlaywrightException)
        {
        }

        // Google Past 24h returned 0 results — try Bing / DuckDuckGo (Past 24h) before relaxing to Past week.
        if (await SearchEngineFallbackHelper.TryFallbackToBingOrDuckDuckGoAsync(page, SearchQuery, RequiredTargetDomain, cancellationToken))
        {
            return true;
        }

        Console.WriteLine("Bing/DuckDuckGo fallback returned 0 results; trying Google base search...");
        await page.GotoAsync(GoogleBaseSearchUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
        await page.WaitForTimeoutAsync(1500);
        return await WaitForGoogleCaptchaIfPresentAsync(page, cancellationToken);
    }

    private static async Task<bool> AdvanceGoogleNextPageAsync(IPage page, CancellationToken cancellationToken)
    {
        var advanced = await SearchEngineFallbackHelper.AdvanceSearchNextPageAsync(page, cancellationToken, RequiredTargetDomain);
        if (advanced && (page.Url ?? "").Contains("google.", StringComparison.OrdinalIgnoreCase))
        {
            await WaitForGoogleCaptchaIfPresentAsync(page, cancellationToken);
        }
        return advanced;
    }

    private static async Task ReportGoogleDiagnosticsAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return;
        }

        var linkCount = await page.Locator("a[href]").CountAsync();
        Console.WriteLine($"Saw {linkCount} link(s) on Google page ({page.Url}), but no organic search result links matched.");
        var sample = await page.Locator("a[href]:has(h3), #search a[href]").EvaluateAllAsync<string[]>(
            "links => links.slice(0, 12).map(l => `${(l.innerText || '').trim().replace(/\\s+/g, ' ').slice(0, 70)} | ${l.href}`)");
        foreach (var item in sample.Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            Console.WriteLine($"  Link: {item}");
        }
    }

    private static async Task<ILocator?> FindFirstVisibleAsync(IPage page, params string[] selectors)
    {
        foreach (var selector in selectors)
        {
            try
            {
                var locator = page.Locator(selector);
                var count = await locator.CountAsync();
                for (var i = 0; i < count; i++)
                {
                    var item = locator.Nth(i);
                    if (await item.IsVisibleAsync())
                    {
                        return item;
                    }
                }
            }
            catch (PlaywrightException)
            {
            }
        }
        return null;
    }

    private static async Task<List<ILocator>> GetVisibleLocatorsAsync(ILocator locator)
    {
        var visible = new List<ILocator>();
        var count = await locator.CountAsync();
        for (var i = 0; i < count; i++)
        {
            var item = locator.Nth(i);
            try
            {
                if (await item.IsVisibleAsync())
                {
                    visible.Add(item);
                }
            }
            catch (PlaywrightException)
            {
            }
        }
        return visible;
    }

    private static async Task<string> ReadControlTextAsync(ILocator locator)
    {
        try
        {
            var text = Regex.Replace(await locator.TextContentAsync() ?? "", @"\s+", " ").Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
            return (await locator.GetAttributeAsync("aria-label") ?? "").Trim();
        }
        catch (PlaywrightException)
        {
            return "";
        }
    }

    private static void LoadDotEnv(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        foreach (var line in File.ReadLines(path))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var separator = trimmed.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = trimmed[..separator].Trim();
            var value = trimmed[(separator + 1)..].Trim();
            if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }

            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
            {
                Environment.SetEnvironmentVariable(key, value);
            }
        }
    }

    private static async Task<HashSet<string>> LoadAppliedJobsAsync(string path)
    {
        if (!File.Exists(path))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var items = JsonSerializer.Deserialize<List<string>>(await File.ReadAllTextAsync(path));
            return new HashSet<string>(items ?? [], StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static async Task SaveAppliedJobsAsync(string path, HashSet<string> appliedJobs)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sorted = appliedJobs.OrderBy(item => item, StringComparer.OrdinalIgnoreCase).ToList();
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(sorted, JsonOptions));
    }

    private enum ApplicationOutcome
    {
        SubmittedConfirmed,
        SubmittedUnconfirmed,
        AlreadyApplied,
        NeedsManual,
        TimedOutWaitingForInput
    }

    private enum AuthOutcome
    {
        Succeeded,
        NeedsManual,
        TimedOut
    }

    private sealed class TailoredResumeHolder
    {
        public TailoredResumeArtifact? Artifact { get; set; }
    }

    private sealed record JobListing(string Key, string Url, string Title, string Company, string Snippet)
    {
        public string DisplayName => string.IsNullOrWhiteSpace(Company) ? Title : $"{Title} ({Company})";
    }

    private sealed class GoogleResultProbe
    {
        [JsonPropertyName("href")]
        public string Href { get; set; } = "";

        [JsonPropertyName("title")]
        public string Title { get; set; } = "";

        [JsonPropertyName("snippet")]
        public string Snippet { get; set; } = "";

        [JsonPropertyName("cite")]
        public string Cite { get; set; } = "";
    }
}
