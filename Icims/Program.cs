using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

internal static class Program
{
    private const string RequiredTargetDomain = "icims.com";
    private const string SearchQuery = "site:icims.com Software Engineer Remote";
    private const string GoogleBaseSearchUrl =
        "https://www.google.com/search?q=site:icims.com+Software+Engineer+Remote";
    private const string GoogleSearchUrl =
        GoogleBaseSearchUrl + "&source=lnt&tbs=qdr:d14";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Regex GoogleInternalHost = new(
        @"(?:^|\.)(?:google\.[a-z.]+|googleusercontent\.com|gstatic\.com|googleapis\.com)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex JobClosedText = new(
        @"job\s+(?:is\s+)?no\s+longer\s+available|position\s+has\s+been\s+filled|this\s+job\s+(?:has\s+)?expired|sorry,\s+this\s+job\s+is\s+no\s+longer\s+open|the\s+job\s+you\s+are\s+looking\s+for\s+is\s+no\s+longer\s+available|job\s+not\s+found",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AlreadyAppliedText = new(
        @"you(?:'ve|\s+have)\s+already\s+applied|already\s+applied\s+(?:to|for)\s+this\s+(?:job|position)|application\s+already\s+submitted|you\s+have\s+already\s+submitted\s+an\s+application|you\s+are\s+currently\s+submitted\s+to\s+this\s+job|we\s+have\s+received\s+the\s+submission\s+for\s+this\s+opportunity",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ConfirmationText = new(
        @"application\s+(?:has\s+been\s+|was\s+)?(?:submitted|sent|received)|thank(?:s|\s+you)\s+for\s+(?:applying|submitting|your\s+application)|we\s+have\s+received\s+your\s+application|successfully\s+submitted|your\s+application\s+is\s+complete",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EmailVerificationText = new(
        @"verify\s+your\s+(?:email|account)|email\s+has\s+been\s+sent|verification\s+(?:email|link|code)|check\s+your\s+email|activate\s+your\s+account|sent\s+(?:you\s+)?an?\s+(?:email|code|link)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NonUsCountryOnlyPattern = new(
        @"\b(?:canada|ontario|toronto|vancouver|montreal|quebec|alberta|british\s+columbia|united\s+kingdom|uk|england|london|ireland|dublin|germany|berlin|munich|france|paris|spain|madrid|barcelona|poland|warsaw|krakow|netherlands|amsterdam|india|bengaluru|bangalore|hyderabad|pune|mumbai|australia|sydney|melbourne|singapore|japan|tokyo|mexico|brazil|costa\s+rica|colombia|philippines|manila|romania|czech|portugal|lisbon|italy|sweden|switzerland|israel|tel\s+aviv)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex UsLocationSignalPattern = new(
        @"\b(?:us|usa|u\.s\.a?\.?|united\s+states|remote\s*[-–—]\s*us|remote\s+us|us\s+remote|alabama|alaska|arizona|arkansas|california|colorado|connecticut|delaware|florida|georgia|hawaii|idaho|illinois|indiana|iowa|kansas|kentucky|louisiana|maine|maryland|massachusetts|michigan|minnesota|mississippi|missouri|montana|nebraska|nevada|new\s+hampshire|new\s+jersey|new\s+mexico|new\s+york|north\s+carolina|north\s+dakota|ohio|oklahoma|oregon|pennsylvania|rhode\s+island|south\s+carolina|south\s+dakota|tennessee|texas|utah|vermont|virginia|washington|west\s+virginia|wisconsin|wyoming|district\s+of\s+columbia)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ApplyButtonName = new(
        @"^\s*(?:apply\s+for\s+this\s+job(?:\s+online)?|apply\s+now|apply\s+online|apply\s+today|apply\s+with\s+resume|apply(?:\s+for\s+(?:this\s+)?(?:role|position))?|start\s+application)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PreferredSubmitButtonName = new(
        @"^\s*(?:submit(?:\s+(?:application|your\s+application))?|finish(?:\s+application)?|complete\s+application|send\s+application)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NextButtonName = new(
        @"^\s*(?:next|continue|save\s*(?:&|and)\s*continue|update\s+profile|submit\s+profile|proceed|review|upload\s*(?:&|and)\s*continue)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static async Task<int> Main()
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "IcimsJobSearch");
        var profileDirectory = Path.Combine(dataDirectory, "PlaywrightProfile");
        var appliedJobsPath = Path.Combine(dataDirectory, "applied-jobs.json");
        var personalProfilePath = PersonalProfile.FindPath(Environment.CurrentDirectory, AppContext.BaseDirectory);
        var personalProfile = await PersonalProfile.LoadAsync(personalProfilePath);
        var projectRoot = Path.GetDirectoryName(personalProfilePath)!;
        using var logTee = ConsoleLogTee.Attach(projectRoot, "Icims");
        var runnerDirectory = Path.Combine(projectRoot, "Icims");
        var resumePath = Path.Combine(projectRoot, "resume.md");
        var resumeText = File.Exists(resumePath) ? await File.ReadAllTextAsync(resumePath) : "";
        LoadDotEnv(Path.Combine(runnerDirectory, ".env"));
        LoadDotEnv(Path.Combine(projectRoot, ".env"));

        var icimsEmail = Environment.GetEnvironmentVariable("ICIMS_EMAIL")?.Trim();
        if (string.IsNullOrWhiteSpace(icimsEmail))
        {
            icimsEmail = Environment.GetEnvironmentVariable("WORKDAY_EMAIL")?.Trim();
        }
        if (string.IsNullOrWhiteSpace(icimsEmail))
        {
            icimsEmail = personalProfile?.Email?.Trim();
        }

        var icimsPassword = Environment.GetEnvironmentVariable("ICIMS_PASSWORD")?.Trim();
        if (string.IsNullOrWhiteSpace(icimsPassword))
        {
            icimsPassword = Environment.GetEnvironmentVariable("WORKDAY_PASSWORD")?.Trim();
        }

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
        Console.WriteLine($"Applied iCIMS jobs are tracked in {appliedJobsPath} ({appliedJobs.Count} recorded).");
        Console.WriteLine(string.IsNullOrWhiteSpace(icimsEmail)
            ? "Warning: ICIMS_EMAIL is not configured in .env or personal.md."
            : $"iCIMS account email loaded: {icimsEmail} (password configured: {!string.IsNullOrWhiteSpace(icimsPassword)}).");

        IPlaywright? playwright = null;
        IBrowserContext? context = null;
        TaskCompletionSource? browserClosed = null;
        ResumeTailorService? resumeTailor = null;
        IPage? activePage = null;
        var keepOpenReason = "iCIMS runner finished.";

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

            var useSerperApi = SearchEngineFallbackHelper.HasSerperApiKey;
            var activeSerperTbs = "qdr:d14";
            if (useSerperApi)
            {
                Console.WriteLine($"Using Serper Google Search API (Past 14 days) for: {SearchQuery}");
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
                    var (serperResults, rawCount, resolvedTbs) = await SearchEngineFallbackHelper.SearchViaSerperAsync(
                        SearchQuery,
                        RequiredTargetDomain,
                        activeSerperTbs,
                        pageNumber,
                        num: 10,
                        cancellation.Token);
                    serperRawCount = rawCount;
                    activeSerperTbs = resolvedTbs;
                    listings = BuildIcimsListingsFromResults(serperResults);
                    var unseenSerper = listings.Where(l => !seenKeys.Contains(l.Key)).ToList();
                    Console.WriteLine($"Serper Google Search ({activeSerperTbs}) page {pageNumber}: found {listings.Count} iCIMS job link(s); {unseenSerper.Count} new.");
                    if (listings.Count == 0 && serperRawCount == 0 && pageNumber == 1)
                    {
                        Console.WriteLine("Serper returned 0 results; falling back to browser search...");
                        useSerperApi = false;
                        await SearchEngineFallbackHelper.OpenPrimaryOrFallbackSearchAsync(searchPage, SearchQuery, RequiredTargetDomain, cancellation.Token);
                        listings = await ReadGoogleIcimsListingsAsync(searchPage);
                    }
                }
                else
                {
                    if (!await WaitForGoogleCaptchaIfPresentAsync(searchPage, cancellation.Token))
                    {
                        break;
                    }

                    listings = await ReadGoogleIcimsListingsAsync(searchPage);
                    if (listings.Count == 0 && pageNumber == 1)
                    {
                        if (await SearchEngineFallbackHelper.OpenPrimaryOrFallbackSearchAsync(searchPage, SearchQuery, RequiredTargetDomain, cancellation.Token))
                        {
                            listings = await ReadGoogleIcimsListingsAsync(searchPage);
                        }
                    }
                    var unseenBrowser = listings.Where(l => !seenKeys.Contains(l.Key)).ToList();
                    var engineName = SearchEngineFallbackHelper.GetActiveEngineName(searchPage.Url);
                    Console.WriteLine($"{engineName} results page {pageNumber}: found {listings.Count} iCIMS job link(s); {unseenBrowser.Count} new.");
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

                    if (appliedJobs.Contains(listing.Key))
                    {
                        Console.WriteLine($"Skipping previously recorded iCIMS application: {listing.DisplayName}");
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
                    Console.WriteLine($"Opening iCIMS job in a new tab: {listing.DisplayName}");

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
                        await WaitForIcimsPageSettleAsync(jobPage, cancellation.Token);

                        // Pause cleanly if iCIMS shows an AWS WAF / Cloudflare "Let's confirm you are human" check BEFORE reading title/JD or tailoring.
                        if (!await WaitForIcimsHumanVerificationIfPresentAsync(jobPage, listing.DisplayName, cancellation.Token))
                        {
                            keepCurrentJobTab = true;
                            continue;
                        }

                        await CookieBannerAssistant.DismissIfPresentAsync(jobPage, maxAttempts: 3);

                        resolvedKey = CanonicalizeIcimsJobUrl(jobPage.Url);
                        var resolvedCompany = !string.IsNullOrWhiteSpace(listing.Company)
                            ? listing.Company
                            : ExtractCompanyFromIcimsHost(jobPage.Url);
                        Console.WriteLine($"  Landed on: {jobPage.Url}");

                        // If Google linked directly to .../login or .../candidate, open the base .../job posting first
                        // to inspect location, salary, and full job description for resume tailoring.
                        if (Regex.IsMatch(jobPage.Url, @"/(?:login|candidate)(?:[/?#]|$)", RegexOptions.IgnoreCase) &&
                            !string.Equals(resolvedKey, StripQueryAndFragment(jobPage.Url), StringComparison.OrdinalIgnoreCase))
                        {
                            Console.WriteLine($"  Opening base iCIMS job posting first: {resolvedKey}");
                            await jobPage.GotoAsync(resolvedKey, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                            await WaitForIcimsPageSettleAsync(jobPage, cancellation.Token);
                        }

                        if (appliedJobs.Contains(resolvedKey))
                        {
                            Console.WriteLine($"Skipping previously recorded iCIMS application: {listing.DisplayName}");
                            continue;
                        }

                        var bodyText = await ReadIcimsBodyTextAsync(jobPage);
                        if (JobClosedText.IsMatch(bodyText))
                        {
                            Console.WriteLine($"Skipping closed/unavailable iCIMS posting: {listing.DisplayName}");
                            continue;
                        }

                        if (AlreadyAppliedText.IsMatch(bodyText))
                        {
                            Console.WriteLine($"iCIMS shows already applied: {listing.DisplayName}");
                            appliedJobs.Add(resolvedKey);
                            await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                            continue;
                        }

                        var resolvedTitle = await ReadIcimsJobTitleAsync(jobPage) ?? listing.Title;
                        var titleExcluded = ExcludedJobTitleFilter.FindExcludedKeyword(resolvedTitle);
                        if (titleExcluded is not null)
                        {
                            Console.WriteLine($"Skipping excluded title keyword '{titleExcluded}': {resolvedTitle}");
                            continue;
                        }

                        var locationText = await ReadIcimsLocationAsync(jobPage);
                        if (!IsEligibleIcimsLocation(locationText, bodyText, jobPage.Url, resolvedTitle, listing.Snippet))
                        {
                            var shownLocation = string.IsNullOrWhiteSpace(locationText) ? "(unspecified)" : locationText;
                            Console.WriteLine($"Skipping non-US / non-remote iCIMS listing ('{shownLocation}'): {resolvedTitle}");
                            continue;
                        }
                        Console.WriteLine($"Verified iCIMS location: '{(string.IsNullOrWhiteSpace(locationText) ? "Remote (from URL/title)" : locationText)}'");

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
                            var (jdText, extractedCompany) = await JobDescriptionExtractor.ExtractFromPageAsync(jobPage, "Icims", effectiveListing.Title);
                            if (string.IsNullOrWhiteSpace(jdText) || jdText.Length < 100)
                            {
                                jdText = bodyText;
                            }
                            var effectiveCompany = string.IsNullOrWhiteSpace(effectiveListing.Company) ? extractedCompany : effectiveListing.Company;
                            tailoringContext = new JobTailoringContext("Icims", effectiveListing.Title, effectiveCompany, jobPage.Url, jdText);
                        }

                        var tailoredResumeHolder = new TailoredResumeHolder();

                        var continueFilling = true;
                        while (continueFilling)
                        {
                            continueFilling = false;
                            var outcome = await ApplyOnIcimsAsync(
                                jobPage,
                                effectiveListing,
                                icimsEmail,
                                icimsPassword,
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
                                Console.WriteLine($"iCIMS confirmed application submission for {effectiveListing.DisplayName}. Recorded as applied.");
                                break;
                            }

                            if (outcome == ApplicationOutcome.AlreadyApplied)
                            {
                                appliedJobs.Add(resolvedKey);
                                await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                                Console.WriteLine($"iCIMS indicated already applied for {effectiveListing.DisplayName}. Recorded.");
                                break;
                            }

                            if (outcome == ApplicationOutcome.TimedOutWaitingForInput)
                            {
                                keepCurrentJobTab = true;
                                Console.WriteLine($"Keeping tab open for {effectiveListing.DisplayName} and moving on to the next listing after 30 minutes without input.");
                                break;
                            }

                            Console.WriteLine(outcome == ApplicationOutcome.SubmittedUnconfirmed
                                ? "Clicked Submit, but no confirmation message was detected yet. Review the iCIMS tab."
                                : "Leaving the iCIMS application tab open for your review.");
                            Console.WriteLine("After submitting, type A and press Enter to record it. Type C to continue filling out the application, S to skip, or just press Enter to leave it unrecorded (auto-skips after 30 minutes).");
                            Console.Write("\a");

                            var decision = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellation.Token);
                            if (decision.TimedOut)
                            {
                                keepCurrentJobTab = true;
                                Console.WriteLine("No input received for 30 minutes; keeping this iCIMS tab open and moving on to the next listing.");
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
                                Console.WriteLine("Continuing to fill out the iCIMS application...");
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
                        await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(jobPage, projectRoot, "Icims", $"Playwright error on {listing.DisplayName}: {ex.Message}");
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
                    Console.WriteLine("Reached the end of iCIMS search results.");
                    Console.WriteLine(useSerperApi
                        ? "Press Enter to scan again, or type Q and press Enter to stop."
                        : "Adjust the search or scroll in the browser, then press Enter to scan again, or type Q and press Enter to stop.");
                    var nextAction = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellation.Token);
                    if (nextAction.EndOfStream || nextAction.TimedOut)
                    {
                        keepOpenReason = "Finished scanning iCIMS search results; leaving browser open.";
                        break;
                    }
                    if ((nextAction.Value ?? "").Trim().Equals("Q", StringComparison.OrdinalIgnoreCase))
                    {
                        keepOpenReason = "Stopped scanning at user request; leaving browser open.";
                        break;
                    }
                    if (useSerperApi)
                    {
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
            keepOpenReason = "iCIMS runner interrupted by Ctrl+C; keeping browser open.";
            return 0;
        }
        catch (Exception ex)
        {
            keepOpenReason = $"iCIMS runner encountered an error ({ex.Message}); keeping browser open.";
            Console.WriteLine(keepOpenReason);
            if (activePage is not null && !activePage.IsClosed)
            {
                await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(activePage, projectRoot, "Icims", ex.Message);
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

    private static async Task<ApplicationOutcome> ApplyOnIcimsAsync(
        IPage page,
        JobListing listing,
        string? icimsEmail,
        string? icimsPassword,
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
        var applyNavigationAttempts = 0;
        var authAttempts = 0;
        var triedSignInThisJob = false;
        var accountCreatedThisJob = false;
        var emailVerificationPrompted = false;
        var resumeUploaded = false;
        var previousStepSignature = "";
        var sameStepRetries = 0;

        for (var step = 0; step < 22; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (page.IsClosed)
            {
                return ApplicationOutcome.NeedsManual;
            }

            await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 2);

            var bodyText = await ReadIcimsBodyTextAsync(page);
            if (ConfirmationText.IsMatch(bodyText))
            {
                return ApplicationOutcome.SubmittedConfirmed;
            }
            if (AlreadyAppliedText.IsMatch(bodyText))
            {
                return ApplicationOutcome.AlreadyApplied;
            }

            // 1. Pause cleanly if a CAPTCHA / human verification challenge is visible (never bypass).
            if (await HasVisibleCaptchaAsync(page))
            {
                if (!await WaitForIcimsHumanVerificationIfPresentAsync(page, listing.DisplayName, cancellationToken))
                {
                    return ApplicationOutcome.TimedOutWaitingForInput;
                }
                await WaitForIcimsPageSettleAsync(page, cancellationToken);
                continue;
            }

            // 2. Handle explicit email-verification notices when we are NOT already signed in or in the application wizard.
            if (!emailVerificationPrompted &&
                EmailVerificationText.IsMatch(bodyText) &&
                !await IsIcimsSignedInAsync(page, icimsEmail) &&
                !await IsIcimsApplicationWizardVisibleAsync(page))
            {
                emailVerificationPrompted = true;
                Console.Write("\a");
                Console.WriteLine();
                Console.WriteLine("===============================================================");
                Console.WriteLine($"[EMAIL VERIFICATION REQUIRED] {listing.DisplayName}");
                Console.WriteLine("iCIMS sent an account verification email/code. Please verify in your inbox/browser, then press Enter to sign in and continue (or type S to skip; auto-skips after 30 minutes).");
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
                await WaitForIcimsPageSettleAsync(page, cancellationToken);
                continue;
            }

            // 3. Always detect iCIMS email-gate, Sign In, or Create Account screens BEFORE trying to fill out an application.
            if (await IsIcimsAuthOrEmailGateAsync(page))
            {
                if (authAttempts >= 6)
                {
                    Console.WriteLine("  iCIMS sign-in/account creation did not advance after multiple attempts; leaving tab open for manual sign-in.");
                    return ApplicationOutcome.NeedsManual;
                }

                // If iCIMS already routed us from /login to /candidate ("Create your profile") with a resume upload input,
                // tailor the resume now so SubmitIcimsCreateAccountFormAsync can attach the tailored PDF.
                if (resumeTailor is not null &&
                    tailoringContext is not null &&
                    tailoredResumeHolder.Artifact is null &&
                    (page.Url.Contains("/candidate", StringComparison.OrdinalIgnoreCase) ||
                     GetIcimsContentFrame(page).Url.Contains("/candidate", StringComparison.OrdinalIgnoreCase)))
                {
                    tailoredResumeHolder.Artifact = await resumeTailor.TailorForJobAsync(tailoringContext, cancellationToken);
                }

                authAttempts++;
                var hasKnownAccount =
                    learnedLogic.HasRegisteredAccount(page.Url, icimsEmail) ||
                    learnedLogic.HasRegisteredAccount(jobPostingUrl, icimsEmail);
                if (hasKnownAccount && !accountCreatedThisJob && !emailVerificationPrompted)
                {
                    Console.WriteLine($"  Existing iCIMS account already recorded for {LearnedLogicStore.ExtractHost(page.Url)} ({icimsEmail}); signing in directly...");
                }
                var (authOutcome, createdAccountNow, attemptedSignInNow) = await HandleIcimsAuthOrEmailGateAsync(
                    page,
                    listing.DisplayName,
                    icimsEmail,
                    icimsPassword,
                    personalProfile,
                    tailoredResumeHolder.Artifact?.PdfPath ?? baseResumePdfPath,
                    preferSignInOnly: hasKnownAccount || accountCreatedThisJob || emailVerificationPrompted,
                    alreadyTriedSignIn: triedSignInThisJob,
                    isPreApplyLoginAttempt: preApplyAuthInProgress,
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
                    await learnedLogic.RecordRegisteredAccountAsync(page.Url, icimsEmail);
                    await learnedLogic.RecordRegisteredAccountAsync(jobPostingUrl, icimsEmail);
                }
                if (authOutcome == AuthOutcome.TimedOut)
                {
                    return ApplicationOutcome.TimedOutWaitingForInput;
                }
                if (authOutcome == AuthOutcome.NoAccountReturnToApply)
                {
                    preApplyAuthInProgress = false;
                    Console.WriteLine($"  Returning to iCIMS job posting to apply and create credentials: {jobPostingUrl}");
                    await page.GotoAsync(jobPostingUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                    await WaitForIcimsPageSettleAsync(page, cancellationToken);
                    continue;
                }

                await WaitForIcimsPageSettleAsync(page, cancellationToken);

                // If we just created an account and iCIMS landed on Sign In without an explicit verification banner, try signing in once first.
                if (createdAccountNow &&
                    !await IsIcimsSignedInAsync(page, icimsEmail) &&
                    !await IsIcimsApplicationWizardVisibleAsync(page) &&
                    await IsIcimsPasswordAuthScreenAsync(page) &&
                    !EmailVerificationText.IsMatch(await ReadIcimsBodyTextAsync(page)) &&
                    !string.IsNullOrWhiteSpace(icimsEmail) &&
                    !string.IsNullOrWhiteSpace(icimsPassword))
                {
                    Console.WriteLine($"  Attempting iCIMS sign-in after account creation for {icimsEmail}...");
                    await SubmitIcimsSignInFormAsync(page, icimsEmail, icimsPassword, projectRoot, cancellationToken);
                    await WaitForIcimsPageSettleAsync(page, cancellationToken);
                }

                // Same condition as Workday: if after account creation we still aren't signed in or in the application wizard, prompt to verify email.
                var isSignedInNow = await IsIcimsSignedInAsync(page, icimsEmail);
                var inWizardNow = await IsIcimsApplicationWizardVisibleAsync(page);
                if (isSignedInNow && !string.IsNullOrWhiteSpace(icimsEmail))
                {
                    await learnedLogic.RecordRegisteredAccountAsync(page.Url, icimsEmail);
                    await learnedLogic.RecordRegisteredAccountAsync(jobPostingUrl, icimsEmail);
                }
                var stillPasswordAuth = await IsIcimsPasswordAuthScreenAsync(page);
                if (createdAccountNow && !isSignedInNow && !inWizardNow && (stillPasswordAuth || EmailVerificationText.IsMatch(await ReadIcimsBodyTextAsync(page))))
                {
                    if (!emailVerificationPrompted)
                    {
                        emailVerificationPrompted = true;
                        Console.Write("\a");
                        Console.WriteLine();
                        Console.WriteLine("===============================================================");
                        Console.WriteLine($"[VERIFY ACCOUNT EMAIL] {listing.DisplayName}");
                        Console.WriteLine($"Account creation/login did not complete automatically for {icimsEmail}.");
                        Console.WriteLine("Please check your email to verify your iCIMS account, then press Enter to sign in and continue (or type S to skip; auto-skips after 30 minutes).");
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
                        await WaitForIcimsPageSettleAsync(page, cancellationToken);
                        continue;
                    }
                }

                if (authOutcome == AuthOutcome.NeedsManual && !isSignedInNow && !inWizardNow)
                {
                    return ApplicationOutcome.NeedsManual;
                }

                // If pre-apply sign-in succeeded and iCIMS redirected away from the job posting (e.g. dashboard/profile), return to the job posting.
                if (preApplyAuthInProgress && isSignedInNow && !inWizardNow && !IsSameIcimsJobPostingUrl(page.Url, jobPostingUrl))
                {
                    preApplyAuthInProgress = false;
                    Console.WriteLine($"  Signed in to iCIMS; returning to job posting: {jobPostingUrl}");
                    await page.GotoAsync(jobPostingUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                    await WaitForIcimsPageSettleAsync(page, cancellationToken);
                }
                else if (isSignedInNow || inWizardNow)
                {
                    preApplyAuthInProgress = false;
                }

                continue;
            }

            // If pre-apply sign-in completed via redirect (e.g. candidate dashboard), return to the job posting before applying.
            if (preApplyAuthInProgress)
            {
                preApplyAuthInProgress = false;
                if (!await IsIcimsApplicationWizardVisibleAsync(page) &&
                    !await HasVisibleIcimsApplicationFormAsync(page) &&
                    !IsSameIcimsJobPostingUrl(page.Url, jobPostingUrl))
                {
                    Console.WriteLine($"  Returning to iCIMS job posting after sign-in: {jobPostingUrl}");
                    await page.GotoAsync(jobPostingUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                    await WaitForIcimsPageSettleAsync(page, cancellationToken);
                    continue;
                }
            }

            // 3b. Before clicking Apply, ONLY attempt pre-apply "Log back in!" when we already know an account
            // exists on this specific employer's iCIMS tenant. Otherwise go straight to Apply -> /login ("Enter Your Information"),
            // where iCIMS checks the email and routes new users directly to /candidate?from=login ("Create your profile" / "Create a login")
            // instead of redirecting to login.icims.com (which has no Sign Up / Create Account link).
            var hasAppForm = await HasVisibleIcimsApplicationFormAsync(page);
            if (!attemptedPreApplySignIn && applyNavigationAttempts == 0 && !hasAppForm)
            {
                attemptedPreApplySignIn = true;
                if (!string.IsNullOrWhiteSpace(icimsEmail))
                {
                    if (await IsIcimsSignedInAsync(page, icimsEmail))
                    {
                        Console.WriteLine("  Already signed in to this iCIMS tenant; proceeding to apply.");
                    }
                    else if (learnedLogic.HasRegisteredAccount(page.Url, icimsEmail) ||
                             learnedLogic.HasRegisteredAccount(jobPostingUrl, icimsEmail))
                    {
                        var preApplySignIn = await FindIcimsPreApplySignInControlAsync(page);
                        if (preApplySignIn is not null)
                        {
                            var label = await ReadControlTextAsync(preApplySignIn);
                            Console.WriteLine($"  Known iCIMS account on this tenant; signing in before applying ('{label}')...");
                            preApplyAuthInProgress = true;
                            var pagesBefore = page.Context.Pages.ToHashSet();
                            await ClickInIcimsFrameAsync(preApplySignIn);
                            await page.WaitForTimeoutAsync(1500);

                            var popup = page.Context.Pages.FirstOrDefault(p => !pagesBefore.Contains(p) && !p.IsClosed);
                            if (popup is not null)
                            {
                                NoTimeoutPlaywright.Configure(popup);
                                await popup.BringToFrontAsync();
                                page = popup;
                                Console.WriteLine($"  iCIMS Sign In opened a new tab: {page.Url}");
                            }
                            await WaitForIcimsPageSettleAsync(page, cancellationToken);
                            continue;
                        }
                    }
                }
            }

            // 3c. Only tailor the resume once logged in to this iCIMS tenant (never before authentication).
            if (resumeTailor is not null &&
                tailoringContext is not null &&
                tailoredResumeHolder.Artifact is null &&
                (await IsIcimsSignedInAsync(page, icimsEmail) || await IsIcimsApplicationWizardVisibleAsync(page)))
            {
                tailoredResumeHolder.Artifact = await resumeTailor.TailorForJobAsync(tailoringContext, cancellationToken);
            }

            var effectiveResumeText = tailoredResumeHolder.Artifact?.MarkdownText ?? baseResumeText;
            var effectiveResumePdfPath = tailoredResumeHolder.Artifact?.PdfPath ?? baseResumePdfPath;

            // 4. On the job description page, click Apply ("Apply for this job online" / "Apply Now" / "Apply").
            if (!hasAppForm && applyNavigationAttempts < 3)
            {
                var applyControl = await FindIcimsApplyControlAsync(page);
                if (applyControl is not null)
                {
                    applyNavigationAttempts++;
                    var label = await ReadControlTextAsync(applyControl);
                    Console.WriteLine($"  Clicking '{label}' on iCIMS...");
                    var pagesBefore = page.Context.Pages.ToHashSet();
                    await ClickInIcimsFrameAsync(applyControl);
                    await page.WaitForTimeoutAsync(1500);

                    var popup = page.Context.Pages.FirstOrDefault(p => !pagesBefore.Contains(p) && !p.IsClosed);
                    if (popup is not null)
                    {
                        NoTimeoutPlaywright.Configure(popup);
                        await popup.BringToFrontAsync();
                        page = popup;
                        Console.WriteLine($"  iCIMS Apply opened a new tab: {page.Url}");
                    }
                    await WaitForIcimsPageSettleAsync(page, cancellationToken);
                    continue;
                }
            }

            // 5. Upload tailored PDF resume if an iCIMS file upload input is present.
            if (!string.IsNullOrWhiteSpace(effectiveResumePdfPath) && File.Exists(effectiveResumePdfPath))
            {
                var uploadedNow = await TryUploadIcimsResumeAsync(page, effectiveResumePdfPath, cancellationToken);
                if (uploadedNow)
                {
                    resumeUploaded = true;
                    await WaitForIcimsPageSettleAsync(page, cancellationToken);
                }
            }

            // 6. Fill form fields from personal.md and interactively prompt for unknown required questions.
            if (await IsIcimsAuthOrEmailGateAsync(page))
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

                // If fields were filled, run a quick second pass for cascading iCIMS dropdowns
                // (e.g., "How did you hear about us?" -> "Please specify*", "Country" -> "State/Province").
                if (fillResult.FilledCount > 0 && !fillResult.TimedOutWaitingForInput && fillResult.UnansweredQuestions.Count == 0)
                {
                    await page.WaitForTimeoutAsync(700);
                    var cascadeResult = await ExternalApplicationFormAssistant.DraftBlankFieldsAsync(
                        page,
                        string.IsNullOrWhiteSpace(effectiveResumeText) ? null : localModel,
                        listing.Title,
                        effectiveResumeText,
                        personalProfile?.Residence,
                        cancellationToken,
                        personalProfile,
                        resumeFilePathOverride: null);
                    fillResult = new ExternalDraftResult(
                        fillResult.FilledCount + cascadeResult.FilledCount,
                        cascadeResult.UnansweredQuestions,
                        cascadeResult.TimedOutWaitingForInput);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
            {
                Console.WriteLine($"  Could not contact local model; leaving iCIMS tab open. ({ex.Message})");
                return ApplicationOutcome.NeedsManual;
            }

            if (fillResult.FilledCount > 0)
            {
                Console.WriteLine($"  Filled {fillResult.FilledCount} iCIMS application field(s).");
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
                await InteractiveBlockerResolver.WritePendingQuestionsAsync(projectRoot, "Icims", listing.DisplayName, page.Url, fillResult.UnansweredQuestions);
                await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "Icims", $"Unanswered questions for {listing.DisplayName}", fillResult.UnansweredQuestions, GetIcimsContentFrame(page));
                return ApplicationOutcome.NeedsManual;
            }

            // 7. Click Submit or Next / Continue / Save & Continue (falling back to learned buttons, then asking the user).
            var submitButton = await FindIcimsActionControlAsync(page, PreferredSubmitButtonName)
                ?? (await InteractiveBlockerResolver.FindLearnedButtonsAsync(page, learnedLogic, LearnedActionKind.Submit, GetIcimsContentFrame(page))).FirstOrDefault();
            if (submitButton is not null)
            {
                var beforeSubmitSignature = await GetIcimsStepSignatureAsync(page);
                var submitLabel = await ReadControlTextAsync(submitButton);
                Console.WriteLine($"  Submitting iCIMS application ('{submitLabel}') for {listing.DisplayName}...");
                await ClickInIcimsFrameAsync(submitButton);
                var advancedToAnotherStep = false;
                for (var wait = 0; wait < 16; wait++)
                {
                    await page.WaitForTimeoutAsync(500);
                    var afterBody = await ReadIcimsBodyTextAsync(page);
                    if (ConfirmationText.IsMatch(afterBody))
                    {
                        return ApplicationOutcome.SubmittedConfirmed;
                    }
                    var afterSubmitSignature = await GetIcimsStepSignatureAsync(page);
                    if (!string.IsNullOrEmpty(afterSubmitSignature) &&
                        !string.Equals(afterSubmitSignature, beforeSubmitSignature, StringComparison.Ordinal) &&
                        (await HasVisibleIcimsApplicationFormAsync(page) ||
                         await FindIcimsActionControlAsync(page, NextButtonName) is not null ||
                         await FindIcimsActionControlAsync(page, PreferredSubmitButtonName) is not null))
                    {
                        advancedToAnotherStep = true;
                        break;
                    }
                }
                if (advancedToAnotherStep)
                {
                    Console.WriteLine("  iCIMS advanced to another application step after Submit; continuing...");
                    await WaitForIcimsPageSettleAsync(page, cancellationToken);
                    continue;
                }
                return ApplicationOutcome.SubmittedUnconfirmed;
            }

            var nextButton = await FindIcimsActionControlAsync(page, NextButtonName)
                ?? (await InteractiveBlockerResolver.FindLearnedButtonsAsync(page, learnedLogic, LearnedActionKind.Next, GetIcimsContentFrame(page))).FirstOrDefault();
            if (nextButton is not null)
            {
                var stepSignature = await GetIcimsStepSignatureAsync(page);
                if (stepSignature == previousStepSignature && stepSignature.Length > 0)
                {
                    sameStepRetries++;
                    if (sameStepRetries >= 2)
                    {
                        Console.WriteLine("  iCIMS did not advance past the current step (likely a validation error or missing field).");
                        await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "Icims", $"iCIMS step did not advance for {listing.DisplayName}", contentFrame: GetIcimsContentFrame(page));
                        var guidance = await InteractiveBlockerResolver.AskAndLearnActionAsync(
                            page,
                            "Icims",
                            listing.DisplayName,
                            "iCIMS stayed on the same step after clicking Next/Continue.",
                            LearnedActionKind.Next,
                            learnedLogic,
                            cancellationToken,
                            secondaryFrame: GetIcimsContentFrame(page));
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
                            await WaitForIcimsPageSettleAsync(page, cancellationToken);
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

                var nextLabel = await ReadControlTextAsync(nextButton);
                Console.WriteLine($"  Clicking '{nextLabel}' (step {step + 1})...");
                await ClickInIcimsFrameAsync(nextButton);
                await page.WaitForTimeoutAsync(1500);
                await WaitForIcimsPageSettleAsync(page, cancellationToken);
                continue;
            }

            // Fallback: if 0 fields were filled and no Submit/Next button exists, check for a secondary Apply button.
            if (fillResult.FilledCount == 0 && applyNavigationAttempts < 3)
            {
                var fallbackApply = await FindIcimsApplyControlAsync(page);
                if (fallbackApply is not null)
                {
                    applyNavigationAttempts++;
                    var label = await ReadControlTextAsync(fallbackApply);
                    Console.WriteLine($"  Application form not open yet; clicking '{label}'...");
                    await ClickInIcimsFrameAsync(fallbackApply);
                    await WaitForIcimsPageSettleAsync(page, cancellationToken);
                    continue;
                }
            }

            var fallbackGuidance = await InteractiveBlockerResolver.AskAndLearnActionAsync(
                page,
                "Icims",
                listing.DisplayName,
                "Could not find a recognized Submit or Next/Continue button on this iCIMS step.",
                LearnedActionKind.Next,
                learnedLogic,
                cancellationToken,
                secondaryFrame: GetIcimsContentFrame(page));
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
                await WaitForIcimsPageSettleAsync(page, cancellationToken);
                continue;
            }

            return ApplicationOutcome.NeedsManual;
        }

        return ApplicationOutcome.NeedsManual;
    }

    private static IFrame GetIcimsContentFrame(IPage page)
    {
        // Prefer nested iCIMS IForm iframe (e.g., OFCCP Veteran/Disability packet inside icims_content_iframe) when present.
        var nestedFormFrame = page.Frames.FirstOrDefault(f =>
            f != page.MainFrame &&
            !f.IsDetached &&
            (f.Name.Equals("icims_formFrame", StringComparison.OrdinalIgnoreCase) ||
             f.Url.Contains("module=Forms", StringComparison.OrdinalIgnoreCase) ||
             f.Url.Contains("/forms?", StringComparison.OrdinalIgnoreCase)));
        if (nestedFormFrame is not null)
        {
            return nestedFormFrame;
        }

        var icimsFrame = page.Frames.FirstOrDefault(f =>
            f != page.MainFrame &&
            !f.IsDetached &&
            (f.Name.Equals("icims_content_iframe", StringComparison.OrdinalIgnoreCase) ||
             f.Name.Contains("icims", StringComparison.OrdinalIgnoreCase) ||
             f.Url.Contains("icims.com", StringComparison.OrdinalIgnoreCase)));
        return icimsFrame ?? page.MainFrame;
    }

    private static async Task ClickInIcimsFrameAsync(ILocator control)
    {
        try
        {
            await NoTimeoutPlaywright.SafeScrollIntoViewAsync(control);
            await control.ClickAsync(new LocatorClickOptions { Timeout = 5000 });
            return;
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
        }

        try
        {
            await control.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 5000 });
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
        }
    }

    private static async Task<ILocator?> FindFirstVisibleInFrameAsync(IFrame frame, params string[] selectors)
    {
        foreach (var selector in selectors)
        {
            try
            {
                var locator = frame.Locator(selector);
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

    private static async Task<bool> IsIcimsApplicationWizardVisibleAsync(IPage page)
    {
        if (page.IsClosed || await IsIcimsAuthOrEmailGateAsync(page))
        {
            return false;
        }

        try
        {
            var frame = GetIcimsContentFrame(page);
            if (await frame.Locator("input[type='file']").CountAsync() > 0)
            {
                return true;
            }
            return await HasVisibleIcimsApplicationFormAsync(page);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<bool> IsIcimsPasswordAuthScreenAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            var frame = GetIcimsContentFrame(page);
            return (await GetVisibleLocatorsAsync(frame.Locator("input[type='password']"))).Count > 0;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<bool> IsIcimsSignedInAsync(IPage page, string? email)
    {
        if (page.IsClosed || await IsIcimsAuthOrEmailGateAsync(page))
        {
            return false;
        }

        var frames = new List<IFrame> { GetIcimsContentFrame(page) };
        if (frames[0] != page.MainFrame)
        {
            frames.Add(page.MainFrame);
        }

        foreach (var frame in frames)
        {
            var signedInControl = await FindFirstVisibleInFrameAsync(frame,
                "a[href*='logout' i]",
                "a:has-text('Log Out')",
                "a:has-text('Logout')",
                "a:has-text('Sign Out')",
                "button:has-text('Log Out')",
                "button:has-text('Sign Out')",
                "a:has-text('Candidate Dashboard')",
                "a:has-text('My Profile')",
                "a:has-text('Welcome back')");
            if (signedInControl is not null)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(email))
            {
                var body = await ReadIcimsBodyTextAsync(page);
                if (body.Contains(email, StringComparison.OrdinalIgnoreCase) &&
                    !Regex.IsMatch(body, @"returning\s+candidate|log\s+back\s+in", RegexOptions.IgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static async Task<ILocator?> FindIcimsPreApplySignInControlAsync(IPage page)
    {
        var frames = new List<IFrame> { GetIcimsContentFrame(page) };
        if (frames[0] != page.MainFrame)
        {
            frames.Add(page.MainFrame);
        }

        var selectors = new[]
        {
            "a:has-text('Log back in')",
            "a:has-text('Returning Candidate')",
            "a:has-text('Candidate Login')",
            "a:has-text('Applicant Login')",
            "a:has-text('Sign In')",
            "button:has-text('Sign In')",
            "a:has-text('Log In')",
            "button:has-text('Log In')",
            "a:has-text('Login')",
            "a[href*='/login' i]:not([href*='/jobs/' i])"
        };

        foreach (var frame in frames)
        {
            foreach (var selector in selectors)
            {
                var candidates = await GetVisibleLocatorsAsync(frame.Locator(selector));
                foreach (var candidate in candidates)
                {
                    try
                    {
                        if (!await candidate.IsEnabledAsync())
                        {
                            continue;
                        }
                        var label = await ReadControlTextAsync(candidate);
                        if (Regex.IsMatch(label, @"\b(?:google|linkedin|facebook|indeed|apple|microsoft|employee|internal|staff|sso)\b", RegexOptions.IgnoreCase))
                        {
                            continue;
                        }
                        if (Regex.IsMatch(label, @"\b(?:log\s*back\s*in|returning\s+candidate|candidate\s+log\s*in|applicant\s+log\s*in|sign\s*in|log\s*in)\b", RegexOptions.IgnoreCase))
                        {
                            return candidate;
                        }
                    }
                    catch (PlaywrightException)
                    {
                    }
                }
            }
        }

        return null;
    }

    private static bool IsSameIcimsJobPostingUrl(string currentUrl, string jobPostingUrl)
    {
        if (string.IsNullOrWhiteSpace(currentUrl) || string.IsNullOrWhiteSpace(jobPostingUrl))
        {
            return false;
        }

        return CanonicalizeIcimsJobUrl(currentUrl).Equals(CanonicalizeIcimsJobUrl(jobPostingUrl), StringComparison.OrdinalIgnoreCase) &&
               currentUrl.Contains("/jobs/", StringComparison.OrdinalIgnoreCase) &&
               !currentUrl.Contains("/login", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> IsIcimsAuthOrEmailGateAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            var frame = GetIcimsContentFrame(page);
            var passwordInputs = await GetVisibleLocatorsAsync(frame.Locator("input[type='password']"));
            if (passwordInputs.Count > 0)
            {
                return true;
            }

            if (await FindFirstVisibleInFrameAsync(frame,
                    "button:has-text('Sign in with email')",
                    "a:has-text('Sign in with email')",
                    "button:has-text('Continue with email')") is not null)
            {
                return true;
            }

            // Recognize iCIMS Auth0 Universal Login host (https://login.icims.com/u/login/identifier or /password).
            if (Uri.TryCreate(page.Url, UriKind.Absolute, out var currentUri) &&
                currentUri.Host.Equals("login.icims.com", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // iCIMS candidate email-entry screen ("Enter Your Information" / "Enter your email to get started" / "/login"),
            // which may also include Phone Country Code + Phone Number inputs inside #enterEmailForm or Auth0 input#username.
            var pageOnLoginUrl = Regex.IsMatch(page.Url ?? "", @"/login(?:[/?#]|$)", RegexOptions.IgnoreCase);
            var isEmailOnlyGate = await frame.EvaluateAsync<bool>(
                """
                (pageOnLoginUrl) => {
                    const isVisible = el => {
                        if (!el) return false;
                        const s = window.getComputedStyle(el);
                        const r = el.getBoundingClientRect();
                        return s.display !== 'none' && s.visibility !== 'hidden' && r.width > 0 && r.height > 0;
                    };

                    const enterEmailForm = document.querySelector('#enterEmailForm');
                    const enterEmailBtn = document.querySelector('#enterEmailSubmitButton');
                    if (isVisible(enterEmailForm) || isVisible(enterEmailBtn)) {
                        return true;
                    }

                    const email = document.querySelector('input[type="email"], input#email, input#username, input[name="username" i], input[name="css_loginName" i], input[name="email" i], input[name*="email" i], input[name*="login" i]');
                    if (!isVisible(email)) return false;

                    const isEmailGateAuxiliaryField = el => {
                        const type = (el.getAttribute('type') || '').toLowerCase();
                        if (type === 'tel') return true;
                        const hint = [
                            el.id || '',
                            el.getAttribute('name') || '',
                            typeof el.className === 'string' ? el.className : '',
                            el.getAttribute('aria-label') || '',
                            el.getAttribute('placeholder') || ''
                        ].join(' ');
                        return /phone|countrycode|country.?code|dropdown-search|\btel\b/i.test(hint);
                    };

                    const otherInputs = Array.from(document.querySelectorAll('form input:not([type="hidden"]):not([type="checkbox"]):not([type="submit"]):not([type="button"]):not([type="search"]), form textarea, form select'))
                        .filter(el => {
                            if (el === email) return false;
                            if (!isVisible(el)) return false;
                            return !isEmailGateAuxiliaryField(el);
                        });
                    if (otherInputs.length > 0) return false;

                    return pageOnLoginUrl ||
                        /\/login(?:[/?#]|$)/i.test(window.location.href) ||
                        /enter\s+your\s+(?:email|information)|accept\s+the\s+privacy\s+policy|welcome\s+back|log\s*in|sign\s*in|get\s+started/i.test(document.body?.innerText || '');
                }
                """,
                pageOnLoginUrl);
            return isEmailOnlyGate;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<(AuthOutcome Outcome, bool CreatedAccount, bool AttemptedSignIn)> HandleIcimsAuthOrEmailGateAsync(
        IPage page,
        string jobDisplayName,
        string? email,
        string? password,
        PersonalProfile? profile,
        string? resumePdfPath,
        bool preferSignInOnly,
        bool alreadyTriedSignIn,
        bool isPreApplyLoginAttempt,
        LearnedLogicStore learnedLogic,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            Console.WriteLine("  iCIMS login/email gate detected, but ICIMS_EMAIL is not configured.");
            return (AuthOutcome.NeedsManual, false, false);
        }

        var frame = GetIcimsContentFrame(page);

        var signInWithEmail = await FindFirstVisibleInFrameAsync(frame,
            "button:has-text('Sign in with email')",
            "a:has-text('Sign in with email')",
            "button:has-text('Continue with email')");
        if (signInWithEmail is not null)
        {
            Console.WriteLine("  Clicking 'Sign in with email' on iCIMS...");
            await ClickInIcimsFrameAsync(signInWithEmail);
            await page.WaitForTimeoutAsync(1200);
            frame = GetIcimsContentFrame(page);
        }

        var passwordInputs = await GetVisibleLocatorsAsync(frame.Locator("input[type='password']"));

        // Case 1: Email-only entry screen ("Enter Your Information" / "Enter your email to get started" / login.icims.com identifier).
        if (passwordInputs.Count == 0)
        {
            var emailInput = await FindFirstVisibleInFrameAsync(frame,
                "input#email",
                "input#username",
                "input[name='username' i]",
                "input[type='email']",
                "input[name='css_loginName' i]",
                "input[name='email' i]",
                "input[name*='email' i]",
                "input[name*='login' i]",
                "input[aria-label*='Email' i]");
            if (emailInput is null)
            {
                if (await InteractiveBlockerResolver.TryOpenLearnedLoginAsync(page, learnedLogic, frame, cancellationToken))
                {
                    await WaitForIcimsPageSettleAsync(page, cancellationToken);
                    return (AuthOutcome.Succeeded, false, false);
                }

                var loginChoice = await InteractiveBlockerResolver.PromptAndLearnLoginLocationAsync(
                    page,
                    "Icims",
                    jobDisplayName,
                    learnedLogic,
                    allowNoPreApplyOption: false,
                    secondaryFrame: frame,
                    cancellationToken: cancellationToken);
                if (loginChoice == LoginResolutionOutcome.TimedOut)
                {
                    return (AuthOutcome.TimedOut, false, false);
                }
                if (loginChoice == LoginResolutionOutcome.Skip)
                {
                    return (AuthOutcome.NeedsManual, false, false);
                }
                await WaitForIcimsPageSettleAsync(page, cancellationToken);
                return (AuthOutcome.Succeeded, false, false);
            }

            await emailInput.ClickAsync();
            await emailInput.FillAsync(email);
            await emailInput.EvaluateAsync("el => { el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); el.dispatchEvent(new Event('blur', { bubbles: true })); }");
            await FillIcimsEmailGatePhoneIfPresentAsync(frame, page, profile);
            await CheckPrivacyPolicyCheckboxesAsync(frame);
            await page.WaitForTimeoutAsync(500);

            // Prefer the submit/Next/Continue button inside the same <form> as the email/username input.
            ILocator? nextBtn = null;
            var emailForm = emailInput.Locator("xpath=ancestor::form[1]");
            if (await emailForm.CountAsync() > 0)
            {
                var formButtons = await GetVisibleLocatorsAsync(emailForm.Locator(
                    "#enterEmailSubmitButton, button[name='action'][type='submit'], input[type='submit'], button[type='submit'], button:has-text('Next'), button:has-text('Continue'), a.iCIMS_PrimaryButton"));
                nextBtn = formButtons.FirstOrDefault();
            }
            nextBtn ??= await FindFirstVisibleInFrameAsync(frame,
                "#enterEmailSubmitButton",
                "button[name='action'][type='submit']",
                "input[type='submit'][value*='Next' i]",
                "button:has-text('Next')",
                "input[type='submit'][value*='Continue' i]",
                "button:has-text('Continue')",
                "input[type='submit']",
                "button[type='submit']",
                "a.iCIMS_PrimaryButton");

            var beforeFrameUrl = frame.Url;
            var beforePageUrl = page.Url;
            var btnLabel = nextBtn is not null ? await ReadControlTextAsync(nextBtn) : "(Enter)";
            Console.WriteLine($"  Submitting iCIMS email & privacy policy step ('{btnLabel}') for {email}...");
            if (nextBtn is not null)
            {
                // Wait briefly for Next button to become enabled after filling email, phone, and checking Privacy Policy.
                for (var wait = 0; wait < 10 && !await nextBtn.IsEnabledAsync(); wait++)
                {
                    await page.WaitForTimeoutAsync(250);
                }
                if (await nextBtn.IsEnabledAsync())
                {
                    await ClickInIcimsFrameAsync(nextBtn);
                }
                else
                {
                    if (await HasVisibleCaptchaAsync(page))
                    {
                        return (AuthOutcome.Succeeded, false, false);
                    }

                    var disableReason = await DiagnoseDisabledEmailGateAsync(frame);
                    Console.WriteLine(string.IsNullOrWhiteSpace(disableReason)
                        ? "  iCIMS Next/Continue button is still disabled; trying Enter on email input..."
                        : $"  iCIMS Next/Continue button is still disabled ({disableReason}); trying Enter on email input...");
                    await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(
                        page,
                        projectRoot,
                        "Icims",
                        $"iCIMS Next button disabled on email gate ({disableReason}) for {jobDisplayName}",
                        contentFrame: frame);
                    await emailInput.PressAsync("Enter");
                }
            }
            else
            {
                await emailInput.PressAsync("Enter");
            }

            // Poll for the email gate to transition (URL change, top-level redirect to login.icims.com detaching the old iframe,
            // password field appearing, CAPTCHA challenge, or form loading).
            for (var poll = 0; poll < 12 && !page.IsClosed; poll++)
            {
                await page.WaitForTimeoutAsync(500);
                try
                {
                    if (!string.Equals(page.Url, beforePageUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        await page.WaitForTimeoutAsync(400);
                        break;
                    }
                    if (await HasVisibleCaptchaAsync(page))
                    {
                        break;
                    }
                    var updatedFrame = GetIcimsContentFrame(page);
                    if (updatedFrame.IsDetached ||
                        !string.Equals(updatedFrame.Url, beforeFrameUrl, StringComparison.OrdinalIgnoreCase) ||
                        (await GetVisibleLocatorsAsync(updatedFrame.Locator("input[type='password']"))).Count > 0 ||
                        !await IsIcimsAuthOrEmailGateAsync(page))
                    {
                        break;
                    }
                    var gateError = await FindFirstVisibleInFrameAsync(updatedFrame, ".iCIMS_ErrorMsgGroup", ".iCIMS_ErrorMessage", "[role='alert']");
                    if (gateError is not null)
                    {
                        var errText = await ReadControlTextAsync(gateError);
                        if (!string.IsNullOrWhiteSpace(errText))
                        {
                            Console.WriteLine($"  iCIMS email gate message: {errText}");
                            break;
                        }
                    }
                }
                catch (PlaywrightException)
                {
                    // Top-level navigation (e.g., redirect from icims_content_iframe to login.icims.com) detached the old frame.
                    await page.WaitForTimeoutAsync(600);
                    break;
                }
            }
            return (AuthOutcome.Succeeded, false, false);
        }

        if (string.IsNullOrWhiteSpace(password))
        {
            Console.WriteLine("  iCIMS requested a password, but ICIMS_PASSWORD / WORKDAY_PASSWORD is not set in .env.");
            return (AuthOutcome.NeedsManual, false, false);
        }

        // Case 2: Check if already on a Create Account / Registration view (2+ password fields or Create Account / Submit Profile button).
        var isCandidateFromLogin =
            page.Url.Contains("/candidate", StringComparison.OrdinalIgnoreCase) &&
            (page.Url.Contains("from=login", StringComparison.OrdinalIgnoreCase) ||
             frame.Url.Contains("from=login", StringComparison.OrdinalIgnoreCase));
        var isCreateAccountView = passwordInputs.Count >= 2 ||
            await FindFirstVisibleInFrameAsync(frame,
                "#cp_form_submit_i",
                "input[type='submit'][value*='Submit Profile' i]",
                "input[type='submit'][value*='Create' i]",
                "input[type='submit'][value*='Register' i]",
                "button:has-text('Create Account')",
                "button:has-text('Create Profile')",
                "button:has-text('Register')") is not null;

        // Try Sign In FIRST before creating credentials — EXCEPT when iCIMS already routed us from /login to /candidate?from=login
        // (iCIMS already verified the email has no account yet; clicking "Log back in!" there loops back to /login).
        if (isCreateAccountView && !alreadyTriedSignIn && !isCandidateFromLogin)
        {
            var switchToSignIn = await FindFirstVisibleInFrameAsync(frame,
                "a:has-text('Log back in')",
                "a:has-text('Sign In')",
                "button:has-text('Sign In')",
                "a:has-text('Log In')",
                "button:has-text('Log In')",
                "a:has-text('Already have an account')");
            if (switchToSignIn is not null)
            {
                Console.WriteLine("  iCIMS opened on Create Account; switching to Sign In first to try existing credentials...");
                await ClickInIcimsFrameAsync(switchToSignIn);
                await page.WaitForTimeoutAsync(1200);
                await WaitForIcimsPageSettleAsync(page, cancellationToken);
                frame = GetIcimsContentFrame(page);
                passwordInputs = await GetVisibleLocatorsAsync(frame.Locator("input[type='password']"));
                isCreateAccountView = passwordInputs.Count >= 2 ||
                    await FindFirstVisibleInFrameAsync(frame,
                        "#cp_form_submit_i",
                        "input[type='submit'][value*='Submit Profile' i]",
                        "input[type='submit'][value*='Create' i]",
                        "input[type='submit'][value*='Register' i]",
                        "button:has-text('Create Account')",
                        "button:has-text('Create Profile')",
                        "button:has-text('Register')") is not null;
            }
        }

        var attemptedSignIn = false;
        if (!isCreateAccountView)
        {
            Console.WriteLine($"  iCIMS Sign In screen detected; trying sign-in for {email}...");
            var signedIn = await SubmitIcimsSignInFormAsync(page, email, password, projectRoot, cancellationToken);
            attemptedSignIn = true;
            if (signedIn)
            {
                return (AuthOutcome.Succeeded, false, true);
            }

            if (preferSignInOnly)
            {
                Console.WriteLine("  Account was already created on this iCIMS tenant, but Sign In did not succeed yet.");
                return (AuthOutcome.NeedsManual, false, true);
            }

            // Account does not exist yet on this company's iCIMS tenant; switch to Create Account / Register.
            frame = GetIcimsContentFrame(page);
            var createAccountLink = await FindFirstVisibleInFrameAsync(frame,
                "a:has-text('Create Account')",
                "button:has-text('Create Account')",
                "a:has-text('Create a new account')",
                "button:has-text('Create a new account')",
                "a:has-text('Create Profile')",
                "a:has-text('New User')",
                "a:has-text('New Candidate')",
                "a:has-text('Sign Up')",
                "button:has-text('Sign Up')",
                "a:has-text('Register')",
                "button:has-text('Register')",
                "a[href*='register' i]",
                "a[href*='signup' i]",
                "a[href*='create' i]");
            if (createAccountLink is null)
            {
                if (isPreApplyLoginAttempt)
                {
                    Console.WriteLine("  No existing iCIMS account found via Sign In and no Create Account link on login page; returning to job posting to apply and create credentials.");
                    return (AuthOutcome.NoAccountReturnToApply, false, true);
                }
                return (AuthOutcome.NeedsManual, false, true);
            }

            var linkLabel = await ReadControlTextAsync(createAccountLink);
            Console.WriteLine($"  Sign-in did not succeed on this iCIMS tenant; clicking '{linkLabel}'...");
            await ClickInIcimsFrameAsync(createAccountLink);
            await page.WaitForTimeoutAsync(1500);
            await WaitForIcimsPageSettleAsync(page, cancellationToken);
        }

        Console.WriteLine($"  Creating iCIMS account for {email}...");
        var created = await SubmitIcimsCreateAccountFormAsync(page, email, password, profile, resumePdfPath, projectRoot, cancellationToken);
        if (created)
        {
            return (AuthOutcome.Succeeded, true, attemptedSignIn);
        }

        // If iCIMS reports the account already exists, switch back to Sign In and try once more.
        var body = await ReadIcimsBodyTextAsync(page);
        if (Regex.IsMatch(body, @"already\s+(?:exists|in\s+use|registered)|duplicate\s+email", RegexOptions.IgnoreCase))
        {
            frame = GetIcimsContentFrame(page);
            var signInLink = await FindFirstVisibleInFrameAsync(frame,
                "a:has-text('Sign In')",
                "button:has-text('Sign In')",
                "a:has-text('Log In')",
                "button:has-text('Log In')");
            if (signInLink is not null)
            {
                Console.WriteLine("  iCIMS reported an existing account; switching to Sign In...");
                await ClickInIcimsFrameAsync(signInLink);
                await page.WaitForTimeoutAsync(1200);
                if (await SubmitIcimsSignInFormAsync(page, email, password, projectRoot, cancellationToken))
                {
                    return (AuthOutcome.Succeeded, false, true);
                }
            }
        }

        return (AuthOutcome.NeedsManual, false, attemptedSignIn);
    }

    private static async Task<bool> SubmitIcimsSignInFormAsync(
        IPage page,
        string email,
        string password,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        var frame = GetIcimsContentFrame(page);
        var emailInput = await FindFirstVisibleInFrameAsync(frame,
            "input#email",
            "input[type='email']",
            "input[name='email' i]",
            "input[name*='username' i]",
            "input[name*='login' i]",
            "input[aria-label*='Email' i]");
        var passwordInput = await FindFirstVisibleInFrameAsync(frame, "input[type='password']");
        if (passwordInput is null)
        {
            return false;
        }

        if (emailInput is not null)
        {
            await emailInput.FillAsync(email);
        }
        await passwordInput.FillAsync(password);
        await page.WaitForTimeoutAsync(300);

        var submitBtn = await FindFirstVisibleInFrameAsync(frame,
            "button[name='action'][type='submit']",
            "button:has-text('LOG IN')",
            "input[type='submit'][value*='Log' i]",
            "input[type='submit'][value*='Sign' i]",
            "button:has-text('Sign In')",
            "button:has-text('Log In')",
            "button:has-text('Continue')",
            "input[type='submit']",
            "button[type='submit']",
            "a.iCIMS_PrimaryButton");
        if (submitBtn is not null)
        {
            await ClickInIcimsFrameAsync(submitBtn);
        }
        else
        {
            await passwordInput.PressAsync("Enter");
        }

        for (var poll = 0; poll < 12; poll++)
        {
            await page.WaitForTimeoutAsync(500);
            if (!await IsIcimsPasswordAuthScreenAsync(page))
            {
                Console.WriteLine("  Signed in to iCIMS tenant.");
                return true;
            }
            frame = GetIcimsContentFrame(page);
            var error = await FindFirstVisibleInFrameAsync(frame,
                ".iCIMS_ErrorMsgGroup",
                ".iCIMS_ErrorMessage",
                "#error-element-password",
                ".ulp-input-error-message",
                "[role='alert']",
                "[class*='error' i]");
            if (error is not null)
            {
                var errText = await ReadControlTextAsync(error);
                if (!string.IsNullOrWhiteSpace(errText) &&
                    Regex.IsMatch(errText, @"wrong|invalid|incorrect|not\s+found|unable|failed|error|doesn'?t\s+match", RegexOptions.IgnoreCase))
                {
                    Console.WriteLine($"  iCIMS Sign In message: {errText}");
                    return false;
                }
            }
        }

        return !await IsIcimsPasswordAuthScreenAsync(page);
    }

    private static async Task<bool> SubmitIcimsCreateAccountFormAsync(
        IPage page,
        string email,
        string password,
        PersonalProfile? profile,
        string? resumePdfPath,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        var frame = GetIcimsContentFrame(page);

        // On iCIMS /candidate ("Basic Information" / "Create your profile"), Resume upload may be required before Submit Profile.
        if (!string.IsNullOrWhiteSpace(resumePdfPath) && File.Exists(resumePdfPath))
        {
            var uploadedResume = await TryUploadIcimsResumeAsync(page, resumePdfPath, cancellationToken);
            if (uploadedResume)
            {
                await WaitForIcimsPageSettleAsync(page, cancellationToken);
                frame = GetIcimsContentFrame(page);
                await CorrectParsedIcimsAddressFromProfileAsync(frame, page, profile);
            }
        }

        var emailInput = await FindFirstVisibleInFrameAsync(frame,
            "input[id='PersonProfileFields.Email']",
            "input#email",
            "input[type='email']",
            "input[name='email' i]",
            "input[name*='Email' i]",
            "input[aria-label*='Email' i]");
        if (emailInput is not null && string.IsNullOrWhiteSpace(await emailInput.InputValueAsync()))
        {
            await emailInput.FillAsync(email);
        }

        // Fill separate Login / Username field when present (e.g. PersonProfileFields.Login on iCIMS /candidate).
        var loginInput = await FindFirstVisibleInFrameAsync(frame,
            "input[id='PersonProfileFields.Login']",
            "input[name='PersonProfileFields.Login']",
            "input[name*='username' i]",
            "input[id*='Login' i]:not([type='password']):not([type='hidden'])",
            "input[name*='login' i]:not([type='password']):not([type='hidden'])");
        if (loginInput is not null && string.IsNullOrWhiteSpace(await loginInput.InputValueAsync()))
        {
            await loginInput.FillAsync(email);
            Console.WriteLine($"  Filled iCIMS Login field with {email}.");
        }

        if (!string.IsNullOrWhiteSpace(profile?.LegalFirstName))
        {
            var firstNameInput = await FindFirstVisibleInFrameAsync(frame,
                "input[id='PersonProfileFields.FirstName']",
                "input[name*='first' i]",
                "input[id*='first' i]",
                "input[aria-label*='First Name' i]");
            if (firstNameInput is not null && string.IsNullOrWhiteSpace(await firstNameInput.InputValueAsync()))
            {
                await firstNameInput.FillAsync(profile.LegalFirstName);
            }
        }
        if (!string.IsNullOrWhiteSpace(profile?.LegalLastName))
        {
            var lastNameInput = await FindFirstVisibleInFrameAsync(frame,
                "input[id='PersonProfileFields.LastName']",
                "input[name*='last' i]",
                "input[id*='last' i]",
                "input[aria-label*='Last Name' i]");
            if (lastNameInput is not null && string.IsNullOrWhiteSpace(await lastNameInput.InputValueAsync()))
            {
                await lastNameInput.FillAsync(profile.LegalLastName);
            }
        }

        await FillIcimsEmailGatePhoneIfPresentAsync(frame, page, profile);
        await CorrectParsedIcimsAddressFromProfileAsync(frame, page, profile);

        var passwordInputs = await GetVisibleLocatorsAsync(frame.Locator("input[type='password']"));
        if (passwordInputs.Count == 0)
        {
            return false;
        }
        foreach (var pw in passwordInputs)
        {
            await pw.FillAsync(password);
        }

        // Combined iCIMS Step 1 ("Candidate Profile" + "Create a login", e.g., TekSynap) also includes Address/Source fields
        // alongside Password; fill any remaining blank profile fields before clicking Submit Profile.
        if (profile is not null)
        {
            try
            {
                var extra = await ExternalApplicationFormAssistant.DraftBlankFieldsAsync(
                    page,
                    model: null,
                    jobTitle: "iCIMS Profile",
                    resumeText: "",
                    residenceCityStateZip: profile.Residence,
                    cancellationToken: cancellationToken,
                    personalProfile: profile,
                    resumeFilePathOverride: null);
                if (extra.FilledCount > 0 && !extra.TimedOutWaitingForInput)
                {
                    await page.WaitForTimeoutAsync(700);
                    await ExternalApplicationFormAssistant.DraftBlankFieldsAsync(
                        page,
                        model: null,
                        jobTitle: "iCIMS Profile",
                        resumeText: "",
                        residenceCityStateZip: profile.Residence,
                        cancellationToken: cancellationToken,
                        personalProfile: profile,
                        resumeFilePathOverride: null);
                }
            }
            catch (PlaywrightException)
            {
            }
            frame = GetIcimsContentFrame(page);
        }

        await CheckPrivacyPolicyCheckboxesAsync(frame);
        await page.WaitForTimeoutAsync(300);

        var createBtn = await FindFirstVisibleInFrameAsync(frame,
            "#cp_form_submit_i",
            "input[type='submit'][value*='Submit Profile' i]",
            "input[type='submit'][value*='Create' i]",
            "input[type='submit'][value*='Register' i]",
            "button:has-text('Submit Profile')",
            "button:has-text('Create Account')",
            "button:has-text('Create Profile')",
            "button:has-text('Register')",
            "button:has-text('Sign Up')",
            "input[type='submit']",
            "button[type='submit']",
            "a.iCIMS_PrimaryButton");
        if (createBtn is not null)
        {
            await ClickInIcimsFrameAsync(createBtn);
        }
        else
        {
            await passwordInputs[^1].PressAsync("Enter");
        }

        for (var poll = 0; poll < 16; poll++)
        {
            await page.WaitForTimeoutAsync(500);
            var body = await ReadIcimsBodyTextAsync(page);
            frame = GetIcimsContentFrame(page);
            var remainingPwCount = (await GetVisibleLocatorsAsync(frame.Locator("input[type='password']"))).Count;
            if (remainingPwCount == 0 ||
                (passwordInputs.Count >= 2 && remainingPwCount < 2) ||
                EmailVerificationText.IsMatch(body))
            {
                Console.WriteLine("  iCIMS Create Account submitted.");
                return true;
            }
            var error = await FindFirstVisibleInFrameAsync(frame,
                ".iCIMS_ErrorMsgGroup",
                ".iCIMS_ErrorMessage",
                "[role='alert']");
            if (error is not null)
            {
                var errText = await ReadControlTextAsync(error);
                if (!string.IsNullOrWhiteSpace(errText))
                {
                    Console.WriteLine($"  iCIMS Create Account message: {errText}");
                    return false;
                }
            }
        }

        return !await IsIcimsPasswordAuthScreenAsync(page);
    }

    private static async Task CorrectParsedIcimsAddressFromProfileAsync(IFrame frame, IPage page, PersonalProfile? profile)
    {
        if (profile is null)
        {
            return;
        }

        try
        {
            var expectedStreet = profile.AdditionalEntries?.GetValueOrDefault("address line 1")
                ?? profile.AdditionalEntries?.GetValueOrDefault("street address")
                ?? profile.AdditionalEntries?.GetValueOrDefault("address");
            var expectedZip = profile.AdditionalEntries?.GetValueOrDefault("postal code")
                ?? profile.AdditionalEntries?.GetValueOrDefault("postal");
            var expectedState = profile.AdditionalEntries?.GetValueOrDefault("state");
            string? expectedCity = null;
            if (!string.IsNullOrWhiteSpace(profile.Residence))
            {
                var comma = profile.Residence.IndexOf(',');
                if (comma > 0)
                {
                    expectedCity = profile.Residence[..comma].Trim();
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedStreet))
            {
                var streetInput = await FindFirstVisibleInFrameAsync(frame, "input[id$='AddressStreet1']", "input[name$='AddressStreet1']");
                if (streetInput is not null)
                {
                    var current = (await streetInput.InputValueAsync()).Trim();
                    if (!string.Equals(current, expectedStreet, StringComparison.OrdinalIgnoreCase))
                    {
                        await streetInput.FillAsync(expectedStreet);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedCity))
            {
                var cityInput = await FindFirstVisibleInFrameAsync(frame, "input[id$='AddressCity']", "input[name$='AddressCity']");
                if (cityInput is not null)
                {
                    var current = (await cityInput.InputValueAsync()).Trim();
                    if (!string.Equals(current, expectedCity, StringComparison.OrdinalIgnoreCase))
                    {
                        await cityInput.FillAsync(expectedCity);
                        Console.WriteLine($"  Corrected parsed iCIMS City to '{expectedCity}'.");
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedZip))
            {
                var zipInput = await FindFirstVisibleInFrameAsync(frame, "input[id$='AddressZip']", "input[name$='AddressZip']");
                if (zipInput is not null)
                {
                    var current = (await zipInput.InputValueAsync()).Trim();
                    if (!string.Equals(current, expectedZip, StringComparison.OrdinalIgnoreCase))
                    {
                        await zipInput.FillAsync(expectedZip);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedState))
            {
                var stateDropdown = await FindFirstVisibleInFrameAsync(frame, "a[id$='AddressState_icimsDropdown'][role='combobox']");
                if (stateDropdown is not null)
                {
                    var current = (await ReadControlTextAsync(stateDropdown)).Trim();
                    if (!string.Equals(current, expectedState, StringComparison.OrdinalIgnoreCase) &&
                        !current.Contains("Please select a country", StringComparison.OrdinalIgnoreCase))
                    {
                        await ClickInIcimsFrameAsync(stateDropdown);
                        await page.WaitForTimeoutAsync(250);
                        await frame.EvaluateAsync(
                            """
                            (targetState) => {
                                const opts = Array.from(document.querySelectorAll('.dropdown-results li[role="option"], li.result-selectable'));
                                const match = opts.find(el => {
                                    const s = window.getComputedStyle(el);
                                    const r = el.getBoundingClientRect();
                                    return s.display !== 'none' && s.visibility !== 'hidden' && r.width > 0 && r.height > 0 &&
                                        (el.innerText || '').trim().toLowerCase() === targetState.toLowerCase();
                                });
                                if (match) match.click();
                            }
                            """,
                            expectedState);
                        Console.WriteLine($"  Corrected parsed iCIMS State/Province to '{expectedState}'.");
                    }
                }
            }
        }
        catch (PlaywrightException)
        {
        }
    }

    private static async Task FillIcimsEmailGatePhoneIfPresentAsync(IFrame frame, IPage page, PersonalProfile? profile)
    {
        try
        {
            var phoneInput = await FindFirstVisibleInFrameAsync(frame,
                "input#phoneNumber",
                "input[name='css_phoneNumber' i]",
                "input[type='tel']",
                "input[name*='phone' i]",
                "input[id*='phone' i]");
            var countryDropdown = await FindFirstVisibleInFrameAsync(frame,
                "a#dropdown.dropdown-select[role='combobox']",
                "a#dropdown[role='combobox']",
                "[role='combobox'][aria-label*='Country Code' i]",
                "[role='combobox'][aria-controls='dropdownOptions']");

            if (countryDropdown is not null)
            {
                var currentSelection = await ReadControlTextAsync(countryDropdown);
                if (string.IsNullOrWhiteSpace(currentSelection) ||
                    currentSelection.Contains("Make a Selection", StringComparison.OrdinalIgnoreCase))
                {
                    await ClickInIcimsFrameAsync(countryDropdown);
                    await page.WaitForTimeoutAsync(250);

                    // Fast-path: iCIMS puts "(+1) United States" at the top of #dropdownResults as li[dropdown-result="US"].
                    var directUsOption = await FindFirstVisibleInFrameAsync(frame,
                        "#dropdownResults li[dropdown-result='US']",
                        "#dropdownOptions li[role='option'][aria-label='(+1) United States']",
                        "#dropdownOptions li.result-selectable[value='US']");
                    var selectedUs = false;
                    if (directUsOption is not null)
                    {
                        await ClickInIcimsFrameAsync(directUsOption);
                        selectedUs = true;
                    }
                    else
                    {
                        var searchInput = await FindFirstVisibleInFrameAsync(frame,
                            "input#countryCode",
                            "input[name='countryCodeSearch' i]",
                            "input.dropdown-search");
                        if (searchInput is not null)
                        {
                            await searchInput.FillAsync("United States");
                            await searchInput.EvaluateAsync("el => { el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('keyup', { bubbles: true })); }");
                            await page.WaitForTimeoutAsync(250);
                        }

                        selectedUs = await frame.EvaluateAsync<bool>(
                            """
                            () => {
                                const container = document.querySelector('#dropdownOptions') || document;
                                const items = Array.from(container.querySelectorAll('li[role="option"], li.dropdown-result, li, a, [role="option"]'))
                                    .filter(el => {
                                        const s = window.getComputedStyle(el);
                                        const r = el.getBoundingClientRect();
                                        if (s.display === 'none' || s.visibility === 'hidden' || r.width <= 0 || r.height <= 0) return false;
                                        const text = (el.innerText || el.getAttribute('aria-label') || '').replace(/\s+/g, ' ').trim();
                                        if (!text || text.length > 60) return false;
                                        if (/minor\s+outlying|virgin\s+islands/i.test(text)) return false;
                                        return /united\s+states/i.test(text) || /^\(\+1\)|^\+1\b/.test(text);
                                    })
                                    .sort((a, b) => ((a.innerText || '').length) - ((b.innerText || '').length));
                                if (items.length === 0) return false;
                                items[0].click();
                                return true;
                            }
                            """);
                    }
                    if (selectedUs)
                    {
                        Console.WriteLine("  Selected '(+1) United States' for iCIMS Phone Country Code.");
                        await page.WaitForTimeoutAsync(200);
                    }
                }
            }
            else
            {
                var countrySelect = await FindFirstVisibleInFrameAsync(frame,
                    "select[id*='country' i]",
                    "select[name*='country' i]");
                if (countrySelect is not null)
                {
                    var currentVal = await countrySelect.InputValueAsync();
                    if (string.IsNullOrWhiteSpace(currentVal))
                    {
                        await countrySelect.EvaluateAsync(
                            """
                            sel => {
                                const opt = Array.from(sel.options).find(o => /united\s+states/i.test(o.text) && !/minor\s+outlying|virgin/i.test(o.text));
                                if (opt) {
                                    sel.value = opt.value;
                                    sel.dispatchEvent(new Event('input', { bubbles: true }));
                                    sel.dispatchEvent(new Event('change', { bubbles: true }));
                                }
                            }
                            """);
                    }
                }
            }

            if (phoneInput is not null && !string.IsNullOrWhiteSpace(profile?.Phone))
            {
                var existing = (await phoneInput.InputValueAsync()).Trim();
                if (string.IsNullOrWhiteSpace(existing))
                {
                    await phoneInput.ClickAsync();
                    await phoneInput.FillAsync(profile.Phone.Trim());
                    await phoneInput.EvaluateAsync("el => { el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); el.dispatchEvent(new Event('blur', { bubbles: true })); }");
                    Console.WriteLine("  Filled iCIMS phone number on email gate.");
                }
            }
        }
        catch (PlaywrightException)
        {
        }
    }

    private static async Task<string> DiagnoseDisabledEmailGateAsync(IFrame frame)
    {
        try
        {
            return await frame.EvaluateAsync<string>(
                """
                () => {
                    const clean = t => (t || '').replace(/\s+/g, ' ').trim();
                    const isVisible = el => {
                        if (!el) return false;
                        const s = window.getComputedStyle(el);
                        const r = el.getBoundingClientRect();
                        return s.display !== 'none' && s.visibility !== 'hidden' && r.width > 0 && r.height > 0;
                    };
                    const notes = [];
                    const errors = Array.from(document.querySelectorAll('.iCIMS_ErrorMsgGroup, .iCIMS_ErrorMessage, [role="alert"], [class*="error" i]'))
                        .filter(isVisible)
                        .map(el => clean(el.innerText))
                        .filter(Boolean);
                    if (errors.length > 0) notes.push(`error: ${errors[0].slice(0, 120)}`);

                    const unchecked = Array.from(document.querySelectorAll('input[type="checkbox"], [role="checkbox"]'))
                        .filter(el => {
                            const checked = el.tagName.toLowerCase() === 'input' ? el.checked : el.getAttribute('aria-checked') === 'true';
                            if (checked) return false;
                            const lbl = (el.id && document.querySelector(`label[for="${CSS.escape(el.id)}"]`)) || el.closest('label');
                            return isVisible(el) || isVisible(lbl);
                        })
                        .map(el => {
                            const lbl = (el.id && document.querySelector(`label[for="${CSS.escape(el.id)}"]`)) || el.closest('label') || el.parentElement;
                            return clean(lbl?.innerText || el.getAttribute('aria-label') || el.id || 'checkbox').slice(0, 60);
                        });
                    if (unchecked.length > 0) notes.push(`unchecked: ${unchecked.join(' | ')}`);

                    const emptyRequired = Array.from(document.querySelectorAll('input[required], select[required], [aria-required="true"]'))
                        .filter(el => isVisible(el) && !clean(el.value || (el.getAttribute('role') === 'combobox' ? el.innerText.replace(/make a selection/i, '') : '')))
                        .map(el => clean(el.getAttribute('aria-label') || el.id || el.name || el.tagName).slice(0, 50));
                    if (emptyRequired.length > 0) notes.push(`empty required: ${emptyRequired.join(', ')}`);

                    return notes.join('; ');
                }
                """);
        }
        catch (PlaywrightException)
        {
            return "";
        }
    }

    private static async Task CheckPrivacyPolicyCheckboxesAsync(IFrame frame)
    {
        var checkboxLocator = frame.Locator("input[type='checkbox'], [role='checkbox']");
        var count = await checkboxLocator.CountAsync();
        for (var i = 0; i < count; i++)
        {
            var cb = checkboxLocator.Nth(i);
            try
            {
                var probe = await cb.EvaluateAsync<CheckboxProbe>(
                    """
                    el => {
                        const clean = t => (t || '').replace(/\s+/g, ' ').trim();
                        const isVisible = node => {
                            if (!node) return false;
                            const s = window.getComputedStyle(node);
                            const r = node.getBoundingClientRect();
                            return s.display !== 'none' && s.visibility !== 'hidden' && r.width > 0 && r.height > 0;
                        };
                        let lbl = null;
                        if (el.id) {
                            lbl = document.querySelector(`label[for="${CSS.escape(el.id)}"]`);
                        }
                        const parentLabel = el.closest('label');
                        const row = el.closest('div, li, p, td, tr') || el.parentElement;
                        if (!isVisible(el) && !isVisible(lbl) && !isVisible(parentLabel)) {
                            return { hidden: true, required: false, text: '' };
                        }
                        const text = clean(lbl?.innerText || parentLabel?.innerText || row?.innerText || el.getAttribute('aria-label') || '');
                        const required = Boolean(el.required || el.getAttribute('aria-required') === 'true');
                        return { hidden: false, required, text };
                    }
                    """);
                if (probe.Hidden)
                {
                    continue;
                }

                var info = probe.Text ?? "";

                // Never check opt-out/unsubscribe boxes, optional SMS/marketing alerts, or non-required EU/UK resident declarations.
                if (Regex.IsMatch(info, @"\b(?:opt[\s-]?out|do\s+not|unsubscribe)\b", RegexOptions.IgnoreCase))
                {
                    continue;
                }
                if (!probe.Required && Regex.IsMatch(info, @"\b(?:(?:european\s+union|united\s+kingdom|eu|uk|eea)\s+resident|resident\s+of\s+(?:the\s+)?(?:eu|eea|uk|european\s+union|united\s+kingdom)|sms|text\s+message|marketing|future\s+job|job\s+alert)\b", RegexOptions.IgnoreCase))
                {
                    continue;
                }

                // Check Privacy Policy / Terms / Consent / Agreement checkboxes (or any required/sole unlabeled checkbox on a login gate).
                var isPolicyConsent = probe.Required ||
                    string.IsNullOrWhiteSpace(info) ||
                    Regex.IsMatch(info, @"\b(?:privacy|policy|terms|conditions|consent|agree|accept|acknowledge|data\s+protection|gdpr)\b", RegexOptions.IgnoreCase);
                if (!isPolicyConsent)
                {
                    continue;
                }

                var isNative = await cb.EvaluateAsync<bool>("el => el.tagName.toLowerCase() === 'input'");
                var alreadyChecked = isNative
                    ? await cb.IsCheckedAsync()
                    : string.Equals(await cb.GetAttributeAsync("aria-checked"), "true", StringComparison.OrdinalIgnoreCase);
                if (alreadyChecked)
                {
                    // Re-dispatch change event so GDPR-gated submit buttons (e.g., .gdprAnswerSubmitButton)
                    // unlock even after a WAF reload or browser form-state restore.
                    await cb.EvaluateAsync("el => { el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); }");
                    continue;
                }

                try
                {
                    if (isNative && await cb.IsVisibleAsync())
                    {
                        await cb.CheckAsync(new LocatorCheckOptions { Timeout = 3000 });
                    }
                    else
                    {
                        await cb.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 3000 });
                    }
                }
                catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
                {
                    // Fallback: click the associated <label> (common on custom-styled checkboxes).
                    await cb.EvaluateAsync(
                        """
                        el => {
                            const lbl = (el.id && document.querySelector(`label[for="${CSS.escape(el.id)}"]`)) || el.closest('label');
                            if (lbl) lbl.click();
                            else el.click();
                        }
                        """);
                }

                Console.WriteLine($"  Checked '{(string.IsNullOrWhiteSpace(info) ? "Privacy Policy" : info)}'.");
            }
            catch (PlaywrightException)
            {
            }
        }
    }

    private static async Task<bool> TryUploadIcimsResumeAsync(IPage page, string resumePdfPath, CancellationToken cancellationToken)
    {
        try
        {
            var frame = GetIcimsContentFrame(page);
            var fileInputs = frame.Locator("input[type='file']");
            var count = await fileInputs.CountAsync();
            for (var i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var input = fileInputs.Nth(i);
                var alreadyUploaded = await input.GetAttributeAsync("data-icims-uploaded");
                if (string.Equals(alreadyUploaded, resumePdfPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                await input.EvaluateAsync(
                    "(el, path) => el.setAttribute('data-icims-uploaded', path)",
                    resumePdfPath);
                await input.SetInputFilesAsync(resumePdfPath);
                Console.WriteLine($"  Uploaded resume to iCIMS: {Path.GetFileName(resumePdfPath)}");
                await page.WaitForTimeoutAsync(2500);

                var uploadBtn = await FindFirstVisibleInFrameAsync(frame,
                    "input[type='submit'][value*='Upload' i]",
                    "button:has-text('Upload')",
                    "input[type='button'][value*='Upload' i]");
                if (uploadBtn is not null && await uploadBtn.IsEnabledAsync())
                {
                    await ClickInIcimsFrameAsync(uploadBtn);
                    await page.WaitForTimeoutAsync(2500);
                }

                return true;
            }
        }
        catch (PlaywrightException)
        {
        }

        return false;
    }

    private static async Task<ILocator?> FindIcimsApplyControlAsync(IPage page)
    {
        var framesToCheck = new List<IFrame> { GetIcimsContentFrame(page) };
        if (framesToCheck[0] != page.MainFrame)
        {
            framesToCheck.Add(page.MainFrame);
        }

        foreach (var frame in framesToCheck)
        {
            var direct = await FindFirstVisibleInFrameAsync(frame,
                "a.iCIMS_ApplyOnlineButton",
                "a[title*='Apply for this job' i]",
                "a.iCIMS_PrimaryButton:has-text('Apply')",
                "a.iCIMS_Anchor:has-text('Apply')",
                "button:has-text('Apply for this job')",
                "a:has-text('Apply for this job')",
                "input[type='submit'][value*='Apply' i]",
                "input[type='button'][value*='Apply' i]",
                "a[href*='/jobs/' i][href*='/login' i]");
            if (direct is not null && await direct.IsEnabledAsync())
            {
                return direct;
            }

            foreach (var role in new[] { AriaRole.Button, AriaRole.Link })
            {
                var matches = await GetVisibleLocatorsAsync(frame.GetByRole(role, new() { NameRegex = ApplyButtonName }));
                foreach (var match in matches)
                {
                    if (!await match.IsEnabledAsync())
                    {
                        continue;
                    }
                    var inChrome = await match.EvaluateAsync<bool>("el => Boolean(el.closest('header, nav, footer'))");
                    if (!inChrome)
                    {
                        return match;
                    }
                }
            }
        }

        return null;
    }

    private static async Task<ILocator?> FindIcimsActionControlAsync(IPage page, Regex namePattern)
    {
        var frame = GetIcimsContentFrame(page);
        var submitInputs = await GetVisibleLocatorsAsync(frame.Locator("input[type='submit'], button[type='submit'], button, a.iCIMS_PrimaryButton"));
        var matching = new List<ILocator>();
        foreach (var item in submitInputs)
        {
            try
            {
                if (!await item.IsEnabledAsync())
                {
                    continue;
                }
                var inChrome = await item.EvaluateAsync<bool>("el => Boolean(el.closest('header, nav, footer'))");
                if (inChrome)
                {
                    continue;
                }
                var label = await ReadControlTextAsync(item);
                if (namePattern.IsMatch(label))
                {
                    matching.Add(item);
                }
            }
            catch (PlaywrightException)
            {
            }
        }

        if (matching.Count == 1)
        {
            return matching[0];
        }
        return matching.Count > 1 ? matching[^1] : null;
    }

    private static async Task<bool> HasVisibleIcimsApplicationFormAsync(IPage page)
    {
        if (page.IsClosed || await IsIcimsAuthOrEmailGateAsync(page))
        {
            return false;
        }

        try
        {
            var frame = GetIcimsContentFrame(page);
            return await frame.EvaluateAsync<bool>(
                """
                () => {
                    if (document.querySelector('#enterEmailForm, #enterEmailSubmitButton')) return false;
                    const excluded = 'header, nav, footer, [role="search"], [class*="cookie" i], [id*="cookie" i]';
                    const fields = Array.from(document.querySelectorAll(
                        'form input:not([type="hidden"]):not([type="search"]):not([type="submit"]):not([type="button"]):not([type="reset"]), form textarea, form select, form [role="combobox"], form button[aria-haspopup="listbox"]'
                    ));
                    let count = 0;
                    for (const el of fields) {
                        if (el.closest(excluded)) continue;
                        if (el.type === 'file') return true;
                        const style = window.getComputedStyle(el);
                        const rect = el.getBoundingClientRect();
                        if (style.display !== 'none' && style.visibility !== 'hidden' && rect.width > 0 && rect.height > 0) {
                            count++;
                        }
                    }
                    return count >= 2;
                }
                """);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<string> GetIcimsStepSignatureAsync(IPage page)
    {
        try
        {
            var frame = GetIcimsContentFrame(page);
            var heading = await frame.EvaluateAsync<string>(
                """
                () => {
                    const h = document.querySelector('.iCIMS_Header, .iCIMS_PageTitle, h1, h2');
                    return (h?.innerText || '').replace(/\s+/g, ' ').trim();
                }
                """);
            return $"{frame.Url}|{heading}";
        }
        catch (PlaywrightException)
        {
            return page.Url;
        }
    }

    private static async Task WaitForIcimsPageSettleAsync(IPage page, CancellationToken cancellationToken)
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
            var hasIcimsIframeTag = false;
            try
            {
                hasIcimsIframeTag = await page.Locator("iframe#icims_content_iframe, iframe[name='icims_content_iframe']").CountAsync() > 0;
            }
            catch (PlaywrightException)
            {
            }

            var contentFrame = GetIcimsContentFrame(page);
            if (hasIcimsIframeTag && contentFrame == page.MainFrame)
            {
                await page.WaitForTimeoutAsync(400);
                continue;
            }

            if (await FindIcimsApplyControlAsync(page) is not null ||
                await FindIcimsPreApplySignInControlAsync(page) is not null ||
                await IsIcimsAuthOrEmailGateAsync(page) ||
                await HasVisibleIcimsApplicationFormAsync(page))
            {
                break;
            }

            var frameTextLen = 0;
            try
            {
                frameTextLen = await contentFrame.EvaluateAsync<int>("() => (document.body?.innerText || '').trim().length");
            }
            catch (PlaywrightException)
            {
            }

            if ((!hasIcimsIframeTag && frameTextLen > 200) || (hasIcimsIframeTag && frameTextLen > 120 && poll >= 3))
            {
                break;
            }
            await page.WaitForTimeoutAsync(400);
        }
    }

    private static async Task<string> ReadIcimsBodyTextAsync(IPage page)
    {
        var parts = new List<string>();
        var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
        if (!string.IsNullOrWhiteSpace(body))
        {
            parts.Add(body);
        }

        var visited = new HashSet<IFrame> { page.MainFrame };
        foreach (var frame in page.Frames)
        {
            if (frame.IsDetached || !visited.Add(frame))
            {
                continue;
            }
            if (!frame.Name.Contains("icims", StringComparison.OrdinalIgnoreCase) &&
                !frame.Url.Contains("icims.com", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            try
            {
                var frameText = await frame.EvaluateAsync<string>("() => document.body ? document.body.innerText : ''");
                if (!string.IsNullOrWhiteSpace(frameText))
                {
                    parts.Add(frameText);
                }
            }
            catch (PlaywrightException)
            {
            }
        }

        return string.Join("\n", parts);
    }

    private static async Task<string?> ReadIcimsJobTitleAsync(IPage page)
    {
        try
        {
            var frame = GetIcimsContentFrame(page);
            var title = await frame.EvaluateAsync<string>(
                """
                () => {
                    const el = document.querySelector('h1.iCIMS_Header, .iCIMS_Header h1, .iCIMS_JobTitle, h1');
                    return (el?.innerText || '').replace(/\s+/g, ' ').trim();
                }
                """);
            if (string.IsNullOrWhiteSpace(title) ||
                Regex.IsMatch(title, @"^(?:sign\s+in|log\s+in|careers?|job\s+opportunities|welcome|enter\s+your\s+information)$|confirm\s+you\s+are\s+human|verify\s+you\s+are\s+human|human\s+verification", RegexOptions.IgnoreCase))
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

    private static async Task<string> ReadIcimsLocationAsync(IPage page)
    {
        try
        {
            var frame = GetIcimsContentFrame(page);
            return await frame.EvaluateAsync<string>(
                """
                () => {
                    const parts = [];
                    document.querySelectorAll('.iCIMS_JobHeaderTag, .iCIMS_JobHeaderField, .iCIMS_JobHeaderData, [class*="location" i]').forEach(el => {
                        const t = (el.innerText || '').replace(/\s+/g, ' ').trim();
                        if (t && t.length <= 120) parts.push(t);
                    });
                    return parts.slice(0, 6).join(' | ');
                }
                """);
        }
        catch (PlaywrightException)
        {
            return "";
        }
    }

    private static bool IsEligibleIcimsLocation(string locationText, string bodyText, string pageUrl, string title, string snippet)
    {
        if (RemoteLocationFilter.IsEligibleRemoteLocationText(locationText))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(locationText))
        {
            var hasNonUs = NonUsCountryOnlyPattern.IsMatch(locationText);
            var hasUs = UsLocationSignalPattern.IsMatch(locationText);
            var mentionsRemote = Regex.IsMatch(locationText, @"\bremote\b", RegexOptions.IgnoreCase);
            if (hasNonUs && !hasUs)
            {
                return false;
            }
            if (mentionsRemote && (!hasNonUs || hasUs))
            {
                return true;
            }
        }

        var combinedContext = $"{Uri.UnescapeDataString(pageUrl ?? "")}\n{title}\n{snippet}\n{bodyText}";
        var hasNonUsOnlyInLocation = !string.IsNullOrWhiteSpace(locationText) &&
                                     NonUsCountryOnlyPattern.IsMatch(locationText) &&
                                     !UsLocationSignalPattern.IsMatch(locationText);
        if (hasNonUsOnlyInLocation)
        {
            return false;
        }

        var mentionsRemoteAnywhere = Regex.IsMatch(combinedContext, @"\bremote\b", RegexOptions.IgnoreCase);
        var hasUsSignal = UsLocationSignalPattern.IsMatch(combinedContext);
        var hasNonUsInTitleOrUrl = NonUsCountryOnlyPattern.IsMatch($"{Uri.UnescapeDataString(pageUrl ?? "")}\n{title}");
        return mentionsRemoteAnywhere && (hasUsSignal || !hasNonUsInTitleOrUrl);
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

            var framesToCheck = new List<IFrame> { page.MainFrame };
            var contentFrame = GetIcimsContentFrame(page);
            if (contentFrame != page.MainFrame)
            {
                framesToCheck.Add(contentFrame);
            }

            foreach (var frame in framesToCheck)
            {
                var captchaFrames = frame.Locator("iframe[src*='recaptcha' i], iframe[src*='hcaptcha' i], iframe[src*='turnstile' i], #captcha-form, #captcha-container, [id*='aws-waf' i], [class*='aws-waf' i]");
                for (var i = 0; i < await captchaFrames.CountAsync(); i++)
                {
                    var candidate = captchaFrames.Nth(i);
                    if (!await candidate.IsVisibleAsync())
                    {
                        continue;
                    }

                    // Ignore invisible hCaptcha / reCAPTCHA badge iframes (0 opacity, pointer-events: none, or tiny/hidden challenge containers).
                    var isBlockingChallenge = await candidate.EvaluateAsync<bool>(
                        """
                        el => {
                            const rect = el.getBoundingClientRect();
                            if (rect.width < 40 || rect.height < 40) return false;
                            let cur = el;
                            while (cur && cur.nodeType === 1) {
                                const s = window.getComputedStyle(cur);
                                if (s.display === 'none' || s.visibility === 'hidden' || Number(s.opacity) === 0 || s.pointerEvents === 'none') {
                                    return false;
                                }
                                cur = cur.parentElement;
                            }
                            const src = (el.getAttribute('src') || '').toLowerCase();
                            if ((src.includes('hcaptcha') || src.includes('recaptcha')) && src.includes('size=invisible')) {
                                return false;
                            }
                            return true;
                        }
                        """);
                    if (isBlockingChallenge)
                    {
                        return true;
                    }
                }
            }

            var body = await ReadIcimsBodyTextAsync(page);
            return Regex.IsMatch(
                body,
                @"unusual\s+traffic\s+from\s+your\s+computer\s+network|our\s+systems\s+have\s+detected\s+unusual\s+traffic|let'?s\s+confirm\s+you\s+are\s+human|confirm\s+you\s+are\s+human|verify\s+you\s+are\s+human|complete\s+the\s+security\s+check",
                RegexOptions.IgnoreCase);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitForIcimsHumanVerificationIfPresentAsync(IPage page, string listingName, CancellationToken cancellationToken)
    {
        if (!await HasVisibleCaptchaAsync(page))
        {
            return true;
        }

        Console.Write("\a");
        Console.WriteLine();
        Console.WriteLine("===============================================================");
        Console.WriteLine($"[HUMAN VERIFICATION REQUIRED] {listingName}");
        Console.WriteLine("iCIMS is showing a human verification / WAF check. Complete it directly in the browser, then press Enter (or wait for it to clear automatically; auto-skips after 30 minutes).");
        Console.WriteLine("===============================================================");
        Console.WriteLine();

        var deadline = DateTimeOffset.UtcNow + ConsolePromptTimeout.DefaultTimeout;
        while (!cancellationToken.IsCancellationRequested && !page.IsClosed && DateTimeOffset.UtcNow < deadline)
        {
            if (!await HasVisibleCaptchaAsync(page))
            {
                await page.WaitForTimeoutAsync(1200);
                Console.WriteLine("  iCIMS human verification cleared; resuming.");
                return true;
            }
            await page.WaitForTimeoutAsync(1000);
        }

        Console.WriteLine("  Timed out waiting for iCIMS human verification (30 minutes); keeping tab open and moving on.");
        return false;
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

    private static async Task<List<JobListing>> ReadGoogleIcimsListingsAsync(IPage page)
    {
        var results = await SearchEngineFallbackHelper.ReadCurrentSearchPageResultsAsync(page, RequiredTargetDomain);
        return BuildIcimsListingsFromResults(results);
    }

    private static List<JobListing> BuildIcimsListingsFromResults(List<SearchEngineResult> results)
    {
        var listings = new List<JobListing>();
        var dedupe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var probe in results)
        {
            var canonicalKey = probe.IsSearchEngineRedirect
                ? probe.Href.Trim()
                : CanonicalizeIcimsJobUrl(probe.Href);
            if (!dedupe.Add(canonicalKey))
            {
                continue;
            }

            var company = !string.IsNullOrWhiteSpace(probe.Cite)
                ? ExtractCompanyFromCiteOrUrl(probe.Cite)
                : probe.IsSearchEngineRedirect ? "" : ExtractCompanyFromIcimsHost(probe.Href);
            if (string.IsNullOrWhiteSpace(company) && !probe.IsSearchEngineRedirect)
            {
                company = ExtractCompanyFromIcimsHost(probe.Href);
            }
            var title = CleanGoogleIcimsTitle(probe.Title, company);
            listings.Add(new JobListing(canonicalKey, probe.Href, title, company, probe.Snippet));
        }

        return listings;
    }

    private static Task WaitForGoogleRedirectSettleAsync(IPage page, CancellationToken cancellationToken) =>
        SearchEngineFallbackHelper.WaitForSearchRedirectSettleAsync(page, cancellationToken);

    private static string ExtractCompanyFromCiteOrUrl(string citeOrUrl)
    {
        var match = Regex.Match(citeOrUrl ?? "", @"https?://([a-z0-9\-]+)\.", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return "";
        }
        return CleanIcimsSubdomain(match.Groups[1].Value);
    }

    private static string ExtractCompanyFromIcimsHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "";
        }

        var hostParts = uri.Host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return hostParts.Length > 0 ? CleanIcimsSubdomain(hostParts[0]) : "";
    }

    private static string CleanIcimsSubdomain(string subdomain)
    {
        var cleaned = Regex.Replace(subdomain ?? "", @"^(?:careers|jobs|external|internal|uscareers|globalcareers|recruiting|talent)[-_]?", "", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"[-_]?(?:careers|jobs|external|icims)$", "", RegexOptions.IgnoreCase);
        return string.IsNullOrWhiteSpace(cleaned) ? (subdomain ?? "") : cleaned;
    }

    private static string StripQueryAndFragment(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath.TrimEnd('/')}"
            : url.Trim();

    private static string CanonicalizeIcimsJobUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url.Trim();
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        path = Regex.Replace(path, @"/(?:login|candidate)(?:/.*)?$", "/job", RegexOptions.IgnoreCase);
        return $"{uri.Scheme}://{uri.Host}{path}";
    }

    private static string CleanGoogleIcimsTitle(string rawTitle, string company)
    {
        var title = Regex.Replace(rawTitle ?? "", @"\s+", " ").Trim();
        title = Regex.Replace(title, @"\s*[-|–—]\s*(?:iCIMS|Careers).*$", "", RegexOptions.IgnoreCase).Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.IsNullOrWhiteSpace(company) ? "iCIMS Job" : $"iCIMS Job ({company})";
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

        if ((await ReadGoogleIcimsListingsAsync(page)).Count == 0)
        {
            return await SearchEngineFallbackHelper.TryFallbackToBingOrDuckDuckGoAsync(page, SearchQuery, RequiredTargetDomain, cancellationToken);
        }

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
                if ((await ReadGoogleIcimsListingsAsync(page)).Count > 0)
                {
                    return true;
                }
            }
        }
        catch (PlaywrightException)
        {
        }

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
            var valueAttr = (await locator.GetAttributeAsync("value") ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(valueAttr))
            {
                return valueAttr;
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
        TimedOut,
        NoAccountReturnToApply
    }

    private sealed class TailoredResumeHolder
    {
        public TailoredResumeArtifact? Artifact { get; set; }
    }

    private sealed record JobListing(string Key, string Url, string Title, string Company, string Snippet)
    {
        public string DisplayName => string.IsNullOrWhiteSpace(Company) ? Title : $"{Title} ({Company})";
    }

    private sealed class CheckboxProbe
    {
        [JsonPropertyName("hidden")]
        public bool Hidden { get; set; }

        [JsonPropertyName("required")]
        public bool Required { get; set; }

        [JsonPropertyName("text")]
        public string Text { get; set; } = "";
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
