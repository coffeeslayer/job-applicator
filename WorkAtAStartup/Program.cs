using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

internal static class Program
{
    private const string SearchUrl =
        "https://www.workatastartup.com/companies?demographic=any&hasEquity=any&hasSalary=true&industry=any&interviewProcess=any&layout=list-compact&remote=only&role=eng&sortBy=created_desc&tab=any&usVisaNotRequired=any";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Regex SkippedApplicationHost = new(@"myworkdayjobs|talenthop|bestjobtool", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex JobListingPath = new(@"(?:^/jobs/\d+|^/companies/[^/?#]+/jobs/[^/?#]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ApplyButtonName = new(@"^\s*(?:easy\s+)?apply(?:\s+(?:now|to\s+(?:role|job|position)|for\s+this\s+(?:role|job)))?\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SubmitButtonName = new(@"^\s*(?:submit(?:\s+application)?|send(?:\s+application|\s+message)?|apply(?:\s+now|\s+to\s+(?:role|job))?|finish(?:\s+application)?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NextButtonName = new(@"^\s*(?:next|continue|review|proceed)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ConfirmationText = new(
        @"application (?:has been|was) (?:submitted|sent|received)|thank(?:s| you) for applying|message sent|you(?:'ve| have)? applied|successfully submitted|your application is on its way",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AlreadyAppliedText = new(
        @"\byou(?:'ve| have)? applied\b|\bapplication sent\b|\balready applied\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ApplicationLimitText = new(
        @"you(?:'ve| have)\s+reached\s+your\s+limit\s+of\s+applications|application\s+limit\s+reached|weekly\s+(?:application\s+)?limit",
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
            "WorkAtAStartupJobSearch");
        var profileDirectory = Path.Combine(dataDirectory, "PlaywrightProfile");
        var appliedJobsPath = Path.Combine(dataDirectory, "applied-jobs.json");
        var personalProfilePath = PersonalProfile.FindPath(Environment.CurrentDirectory, AppContext.BaseDirectory);
        var personalProfile = await PersonalProfile.LoadAsync(personalProfilePath);
        var projectRoot = Path.GetDirectoryName(personalProfilePath)!;
        using var logTee = ConsoleLogTee.Attach(projectRoot, "WorkAtAStartup");
        var runnerDirectory = Path.Combine(projectRoot, "WorkAtAStartup");
        var resumePath = Path.Combine(projectRoot, "resume.md");
        var resumeText = File.Exists(resumePath) ? await File.ReadAllTextAsync(resumePath) : "";
        LoadDotEnv(Path.Combine(runnerDirectory, ".env"));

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
            Console.WriteLine("No local model configured; unsupported questions will be left for manual review.");
        }

        Directory.CreateDirectory(profileDirectory);
        var appliedJobs = await LoadAppliedJobsAsync(appliedJobsPath);
        if (personalProfile is null)
        {
            Console.WriteLine($"Personal settings were not found at {personalProfilePath}. Create personal.md with your application answers.");
        }

        Console.WriteLine($"Applied jobs are tracked in {appliedJobsPath} ({appliedJobs.Count} recorded).");
        Console.WriteLine("The browser profile is local to your Windows account. Sign in to Y Combinator / Work at a Startup if prompted.");

        IPlaywright? playwright = null;
        IBrowserContext? context = null;
        ResumeTailorService? resumeTailor = null;
        TaskCompletionSource? browserClosed = null;
        IPage? activePage = null;
        var keepOpenReason = "WorkAtAStartup runner finished.";
        var keepJobPagesForTroubleshooting = false;
        try
        {
            playwright = await Playwright.CreateAsync();
            resumeTailor = await ResumeTailorService.CreateAsync(projectRoot, personalProfile, playwright);
            context = await playwright.Chromium.LaunchPersistentContextAsync(
                profileDirectory,
                new BrowserTypeLaunchPersistentContextOptions { Headless = false, Timeout = 0 });
            NoTimeoutPlaywright.Configure(context);
            browserClosed = NoTimeoutPlaywright.TrackBrowserClose(context);

            var searchPage = context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
            NoTimeoutPlaywright.Configure(searchPage);
            activePage = searchPage;

            Console.WriteLine($"Opening {SearchUrl}");
            await searchPage.GotoAsync(SearchUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
            await searchPage.WaitForTimeoutAsync(1200);
            await CookieBannerAssistant.DismissIfPresentAsync(searchPage, maxAttempts: 4);
            await EnsureSignedInAsync(searchPage, projectRoot, cancellation.Token);
            if (!IsSearchPage(searchPage.Url))
            {
                await searchPage.GotoAsync(SearchUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                await searchPage.WaitForTimeoutAsync(1200);
                await CookieBannerAssistant.DismissIfPresentAsync(searchPage, maxAttempts: 3);
            }

            var scannedThisRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (!searchPage.IsClosed)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                await EnsureSignedInAsync(searchPage, projectRoot, cancellation.Token);
                if (!IsSearchPage(searchPage.Url))
                {
                    await searchPage.GotoAsync(SearchUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                    await searchPage.WaitForTimeoutAsync(1000);
                }
                var listings = await WaitForListingsAsync(searchPage, TimeSpan.FromSeconds(15), cancellation.Token);
                if (listings.Count == 0)
                {
                    await ReportListingDiagnosticsAsync(searchPage);
                    await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(searchPage, projectRoot, "WorkAtAStartup", "No job listings found on search page");
                    if (Console.IsInputRedirected)
                    {
                        keepOpenReason = "WorkAtAStartup paused: no job listings detected on the search page.";
                        Console.WriteLine(keepOpenReason);
                        return 0;
                    }

                    Console.WriteLine("Sign in or adjust filters in Chrome, then press Enter to scan again (or type Q and Enter to exit).");
                    var retry = Console.ReadLine();
                    if (retry is null || retry.Trim().Equals("Q", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                    continue;
                }

                var newListings = listings.Where(listing => scannedThisRun.Add(listing.Key)).ToList();
                Console.WriteLine($"Found {listings.Count} job listing(s); {newListings.Count} not yet scanned this run.");

                foreach (var listing in newListings)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (appliedJobs.Contains(listing.Key))
                    {
                        Console.WriteLine($"Skipping previously recorded application: {listing.DisplayName}");
                        continue;
                    }
                    if (listing.AlreadyApplied)
                    {
                        Console.WriteLine($"Skipping listing already marked as applied: {listing.DisplayName}");
                        appliedJobs.Add(listing.Key);
                        await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                        continue;
                    }
                    var excludedTitleKeyword = ExcludedJobTitleFilter.FindExcludedKeyword(listing.Title);
                    if (excludedTitleKeyword is not null)
                    {
                        Console.WriteLine($"Skipping excluded title keyword '{excludedTitleKeyword}': {listing.DisplayName}");
                        continue;
                    }

                    Console.WriteLine();
                    Console.WriteLine($"Opening: {listing.DisplayName} ({listing.Url})");
                    var jobPage = await context.NewPageAsync();
                    NoTimeoutPlaywright.Configure(jobPage);
                    IPage? applicationPopup = null;
                    var keepCurrentJobTabs = false;
                    try
                    {
                        activePage = jobPage;
                        await jobPage.GotoAsync(listing.Url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                        await jobPage.WaitForTimeoutAsync(900);
                        await CookieBannerAssistant.DismissIfPresentAsync(jobPage, maxAttempts: 3);

                        if (IsSignInUrl(jobPage.Url))
                        {
                            await WaitForSignInIfRedirectedAsync(jobPage, projectRoot, cancellation.Token);
                            if (!jobPage.IsClosed && !string.Equals(jobPage.Url, listing.Url, StringComparison.OrdinalIgnoreCase))
                            {
                                await jobPage.GotoAsync(listing.Url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                                await jobPage.WaitForTimeoutAsync(900);
                            }
                        }

                        if (ShouldSkipApplicationUrl(jobPage.Url))
                        {
                            Console.WriteLine($"Skipping excluded application URL: {jobPage.Url}");
                            continue;
                        }

                        if (await IsAlreadyAppliedPageAsync(jobPage))
                        {
                            Console.WriteLine("Listing already shows Applied on Work at a Startup; recording locally and skipping.");
                            appliedJobs.Add(listing.Key);
                            await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                            continue;
                        }

                        var fullTitle = "";
                        try
                        {
                            var rawPageTitle = await jobPage.TitleAsync();
                            var beforeAt = Regex.Match(rawPageTitle, @"^(?<title>.+?)\s+at\s+", RegexOptions.IgnoreCase);
                            fullTitle = beforeAt.Success ? beforeAt.Groups["title"].Value.Trim() : rawPageTitle;
                        }
                        catch (PlaywrightException)
                        {
                        }
                        var fullTitleExcluded = ExcludedJobTitleFilter.FindExcludedKeyword(fullTitle);
                        if (fullTitleExcluded is not null)
                        {
                            Console.WriteLine($"Skipping excluded title keyword '{fullTitleExcluded}': {fullTitle}");
                            continue;
                        }

                        var locationText = await ReadLocationSectionAsync(jobPage);
                        if (!RemoteLocationFilter.IsEligibleRemoteLocationText(locationText))
                        {
                            var shownLocation = string.IsNullOrWhiteSpace(locationText) ? "(not specified)" : locationText;
                            Console.WriteLine($"Skipping non-US / non-remote listing: {listing.DisplayName} (Location: {shownLocation})");
                            continue;
                        }
                        Console.WriteLine($"Verified eligible Remote / Remote US in Location section: {locationText}");

                        var salaryText = await ReadSalarySectionAsync(jobPage);
                        var salaryCheckText = !string.IsNullOrWhiteSpace(salaryText)
                            ? salaryText
                            : await NoTimeoutPlaywright.SafeGetBodyTextAsync(jobPage);
                        if (!MinimumSalaryFilter.MeetsMinimumSalary(salaryCheckText, out var minSalaryUsd, out var maxSalaryUsd, out var salarySnippet))
                        {
                            var shownSalary = !string.IsNullOrWhiteSpace(salarySnippet)
                                ? $"{salarySnippet} (max ${maxSalaryUsd:N0})"
                                : string.IsNullOrWhiteSpace(salaryText) ? "(not specified)" : salaryText;
                            Console.WriteLine($"Skipping listing with salary range below ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0}: {listing.DisplayName} (Salary: {shownSalary})");
                            continue;
                        }
                        Console.WriteLine(string.IsNullOrWhiteSpace(salarySnippet)
                            ? $"No USD salary listed; proceeding under ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0} range-or-unlisted rule."
                            : $"Verified salary includes/exceeds ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0}: {salarySnippet} (${minSalaryUsd:N0}–${maxSalaryUsd:N0})");

                        TailoredResumeArtifact? tailoredResume = null;
                        var resolvedCompany = listing.Company;
                        if (string.IsNullOrWhiteSpace(resolvedCompany))
                        {
                            try
                            {
                                var pageTitle = await jobPage.TitleAsync();
                                var titleCompany = Regex.Match(pageTitle, @"\bat\s+(?<company>.+?)\s*\|", RegexOptions.IgnoreCase);
                                if (titleCompany.Success)
                                {
                                    resolvedCompany = titleCompany.Groups["company"].Value.Trim();
                                }
                            }
                            catch (PlaywrightException)
                            {
                            }
                        }
                        if (resumeTailor is not null)
                        {
                            var (jdText, extractedCompany) = await JobDescriptionExtractor.ExtractFromPageAsync(jobPage, "WorkAtAStartup", listing.Title);
                            if (string.IsNullOrWhiteSpace(resolvedCompany))
                            {
                                resolvedCompany = extractedCompany;
                            }
                            tailoredResume = await resumeTailor.TailorForJobAsync(
                                new JobTailoringContext("WorkAtAStartup", listing.Title, resolvedCompany, jobPage.Url, jdText),
                                cancellation.Token);
                        }
                        var effectiveListing = string.IsNullOrWhiteSpace(resolvedCompany) ? listing : listing with { Company = resolvedCompany };

                        var effectiveResumeText = tailoredResume?.MarkdownText ?? resumeText;
                        var applyControls = await FindVisibleApplyControlsAsync(jobPage);
                        var hasInlineForm = await HasVisibleApplicationFormAsync(jobPage);
                        IPage? applicationPage = null;

                        if (applyControls.Count >= 1)
                        {
                            var applyTarget = applyControls[0];
                            Console.WriteLine(applyControls.Count == 1
                                ? "Clicking Apply..."
                                : $"Found {applyControls.Count} Apply controls; clicking the primary Apply control...");
                            var pagesBeforeApply = context.Pages.ToHashSet();
                            await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(
                                jobPage,
                                applyTarget,
                                "WorkAtAStartup",
                                projectRoot,
                                cancellation.Token);
                            await jobPage.WaitForTimeoutAsync(1000);

                            if (IsSignInUrl(jobPage.Url) || await HasSignInPromptAsync(jobPage))
                            {
                                await WaitForSignInIfRedirectedAsync(jobPage, projectRoot, cancellation.Token);
                                if (!jobPage.IsClosed)
                                {
                                    await jobPage.GotoAsync(listing.Url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                                    await jobPage.WaitForTimeoutAsync(900);
                                    var refreshedApply = await FindVisibleApplyControlsAsync(jobPage);
                                    if (refreshedApply.Count >= 1)
                                    {
                                        pagesBeforeApply = context.Pages.ToHashSet();
                                        await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(
                                            jobPage,
                                            refreshedApply[0],
                                            "WorkAtAStartup",
                                            projectRoot,
                                            cancellation.Token);
                                        await jobPage.WaitForTimeoutAsync(1000);
                                    }
                                }
                            }

                            applicationPopup = context.Pages.FirstOrDefault(p => !pagesBeforeApply.Contains(p) && !p.IsClosed);
                            if (applicationPopup is not null)
                            {
                                NoTimeoutPlaywright.Configure(applicationPopup);
                                Console.WriteLine($"Application opened in a separate browser tab: {applicationPopup.Url}");
                            }
                            applicationPage = applicationPopup ?? jobPage;
                        }
                        else if (hasInlineForm)
                        {
                            Console.WriteLine("Application form is already visible on the job page; filling recognized fields.");
                            applicationPage = jobPage;
                        }
                        else
                        {
                            Console.WriteLine("No Apply button or application form was found; leaving the job tab open for inspection.");
                            await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(jobPage, projectRoot, "WorkAtAStartup", $"No Apply control found for {listing.DisplayName}");
                        }

                        var continueFilling = true;
                        while (continueFilling)
                        {
                            continueFilling = false;
                            if (applicationPage is not null && !applicationPage.IsClosed)
                            {
                                activePage = applicationPage;
                                if (ShouldSkipApplicationUrl(applicationPage.Url))
                                {
                                    Console.WriteLine($"Skipping excluded application URL: {applicationPage.Url}");
                                    break;
                                }

                                await CookieBannerAssistant.DismissIfPresentAsync(applicationPage, maxAttempts: 3);

                                var outcome = await CompleteApplicationAsync(
                                    applicationPage,
                                    effectiveListing,
                                    personalProfile,
                                    string.IsNullOrWhiteSpace(effectiveResumeText) ? null : localModel,
                                    effectiveResumeText,
                                    tailoredResume,
                                    projectRoot,
                                    cancellation.Token);

                                if (outcome == ApplicationOutcome.ApplicationLimitReached)
                                {
                                    keepCurrentJobTabs = true;
                                    keepJobPagesForTroubleshooting = true;
                                    Console.WriteLine();
                                    Console.WriteLine("===============================================================");
                                    Console.WriteLine("[STOPPED] Work at a Startup application limit reached.");
                                    Console.WriteLine("Detected: \"You've reached your limit of applications.\"");
                                    Console.WriteLine("Work at a Startup resets application limits once a week.");
                                    Console.WriteLine("Stopping the runner now — try again after your weekly limit resets.");
                                    Console.WriteLine("===============================================================");
                                    Console.WriteLine();
                                    keepOpenReason = "WorkAtAStartup runner stopped: you reached Work at a Startup's weekly application limit (resets once a week).";
                                    return 0;
                                }
                                if (outcome == ApplicationOutcome.SubmittedConfirmed)
                                {
                                    appliedJobs.Add(listing.Key);
                                    await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                                    Console.WriteLine($"Work at a Startup confirmed the application for {listing.DisplayName}. Recorded as applied.");
                                    break;
                                }
                                if (outcome == ApplicationOutcome.TimedOutWaitingForInput)
                                {
                                    keepCurrentJobTabs = true;
                                    Console.WriteLine($"Keeping tab open for {listing.DisplayName} and moving on to the next listing after 30 minutes without input.");
                                    break;
                                }
                                if (outcome == ApplicationOutcome.NeedsManual)
                                {
                                    Console.WriteLine("Some fields need manual input; leaving the tab open for review.");
                                }
                                else if (outcome == ApplicationOutcome.SubmittedUnconfirmed)
                                {
                                    Console.WriteLine("Submit was clicked, but no confirmation message was detected. Check the open tab before recording it.");
                                    await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(applicationPage, projectRoot, "WorkAtAStartup", $"Submitted unconfirmed for {listing.DisplayName}");
                                }
                            }

                            if (Console.IsInputRedirected)
                            {
                                keepCurrentJobTabs = true;
                                Console.WriteLine($"Leaving application tab open for {listing.DisplayName} and continuing to the next listing (non-interactive console).");
                                break;
                            }

                            Console.WriteLine("Complete the application in the browser if you want to apply.");
                            Console.WriteLine("After submitting, type A and press Enter to record it. Type C to continue filling out the application, S to skip, or just press Enter to leave it unrecorded (auto-skips after 30 minutes).");
                            var actionResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellation.Token);
                            if (actionResult.TimedOut)
                            {
                                keepCurrentJobTabs = true;
                                break;
                            }
                            var action = actionResult.Value?.Trim();
                            if (action?.Equals("C", StringComparison.OrdinalIgnoreCase) == true)
                            {
                                var newestTab = context.Pages.LastOrDefault(p => p != searchPage && !p.IsClosed);
                                applicationPage = newestTab ?? (applicationPage is not null && !applicationPage.IsClosed ? applicationPage : jobPage);
                                if (!applicationPage.IsClosed)
                                {
                                    await applicationPage.BringToFrontAsync();
                                }
                                Console.WriteLine("Continuing to fill out the application...");
                                continueFilling = true;
                                continue;
                            }
                            if (action?.Equals("A", StringComparison.OrdinalIgnoreCase) == true)
                            {
                                appliedJobs.Add(listing.Key);
                                await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                                Console.WriteLine("Recorded as applied.");
                            }
                            else if (action?.Equals("S", StringComparison.OrdinalIgnoreCase) == true)
                            {
                                Console.WriteLine("Skipped without recording.");
                            }
                            else if (action is null)
                            {
                                keepCurrentJobTabs = true;
                                keepJobPagesForTroubleshooting = true;
                                keepOpenReason = $"Console input ended while reviewing {listing.DisplayName}.";
                                return 0;
                            }
                        }
                    }
                    catch
                    {
                        keepCurrentJobTabs = true;
                        keepJobPagesForTroubleshooting = true;
                        throw;
                    }
                    finally
                    {
                        if (!keepCurrentJobTabs && !keepJobPagesForTroubleshooting && applicationPopup is not null && !applicationPopup.IsClosed)
                        {
                            await applicationPopup.CloseAsync();
                        }
                        if (!keepCurrentJobTabs && !keepJobPagesForTroubleshooting && !jobPage.IsClosed)
                        {
                            await jobPage.CloseAsync();
                        }
                    }
                }

                // Try scrolling the compact company/job list to load additional results automatically.
                var loadedMore = await ScrollToLoadMoreAsync(searchPage, scannedThisRun);
                if (loadedMore)
                {
                    continue;
                }

                if (Console.IsInputRedirected)
                {
                    keepOpenReason = $"WorkAtAStartup finished scanning {scannedThisRun.Count} listing(s).";
                    Console.WriteLine(keepOpenReason);
                    break;
                }

                Console.WriteLine();
                Console.WriteLine("Scan finished. Scroll or adjust filters in the Work at a Startup tab, then press Enter to scan new results.");
                Console.WriteLine("Type Q and press Enter to exit.");
                var next = Console.ReadLine();
                if (next is null || next.Trim().Equals("Q", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
            }

            return 0;
        }
        catch (OperationCanceledException)
        {
            keepOpenReason = "Run cancelled.";
            Console.WriteLine(keepOpenReason);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("WorkAtAStartup runner failed with an exception:");
            Console.Error.WriteLine(ex.ToString());
            await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(activePage, projectRoot, "WorkAtAStartup", $"Unhandled exception: {ex.Message}");
            keepOpenReason = "WorkAtAStartup runner stopped after an error.";
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            await NoTimeoutPlaywright.KeepBrowserOpenUntilClosedAsync(context, browserClosed, keepOpenReason);
            if (resumeTailor is not null)
            {
                await resumeTailor.DisposeAsync();
            }
            playwright?.Dispose();
            localModel?.Dispose();
        }
    }

    private static bool IsSearchPage(string url) =>
        url.Contains("workatastartup.com/companies", StringComparison.OrdinalIgnoreCase) &&
        url.Contains("remote=only", StringComparison.OrdinalIgnoreCase) &&
        url.Contains("hasSalary=true", StringComparison.OrdinalIgnoreCase);

    private static bool IsSignInUrl(string url) =>
        url.Contains("account.ycombinator.com", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/sign_in", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/login", StringComparison.OrdinalIgnoreCase);

    private static bool IsWorkAtAStartupHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Host.EndsWith("workatastartup.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith("ycombinator.com", StringComparison.OrdinalIgnoreCase));

    private static bool ShouldSkipApplicationUrl(string url) => SkippedApplicationHost.IsMatch(url);

    private static async Task<bool> HasSignInPromptAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }
        try
        {
            var passwordInputs = page.Locator("input[type='password']");
            for (var i = 0; i < await passwordInputs.CountAsync(); i++)
            {
                if (await passwordInputs.Nth(i).IsVisibleAsync())
                {
                    return true;
                }
            }
            var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
            return body.Contains("Log in to Y Combinator", StringComparison.OrdinalIgnoreCase) ||
                   body.Contains("Sign in with Hacker News", StringComparison.OrdinalIgnoreCase);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<bool> IsSignedOutHomePageAsync(IPage page)
    {
        if (page.IsClosed || !IsWorkAtAStartupHost(page.Url))
        {
            return false;
        }
        try
        {
            var loginLinks = await GetVisibleLocatorsAsync(
                page.GetByRole(AriaRole.Link, new() { NameRegex = new Regex(@"^\s*Log\s*in\s*$", RegexOptions.IgnoreCase) }));
            if (loginLinks.Count > 0)
            {
                return true;
            }
            var loginButtons = await GetVisibleLocatorsAsync(
                page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex(@"^\s*Log\s*in\s*$", RegexOptions.IgnoreCase) }));
            return loginButtons.Count > 0;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task EnsureSignedInAsync(IPage page, string projectRoot, CancellationToken cancellationToken)
    {
        if (page.IsClosed)
        {
            return;
        }

        if (await IsSignedOutHomePageAsync(page) && !IsSignInUrl(page.Url))
        {
            Console.WriteLine("Work at a Startup redirected to the signed-out home page; opening Log in...");
            var loginLinks = await GetVisibleLocatorsAsync(
                page.GetByRole(AriaRole.Link, new() { NameRegex = new Regex(@"^\s*Log\s*in\s*$", RegexOptions.IgnoreCase) }));
            if (loginLinks.Count > 0)
            {
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, loginLinks[0], "WorkAtAStartup", projectRoot, cancellationToken);
                await page.WaitForTimeoutAsync(1200);
            }
        }

        if (IsSignInUrl(page.Url) || await HasSignInPromptAsync(page) || await IsSignedOutHomePageAsync(page))
        {
            await WaitForSignInIfRedirectedAsync(page, projectRoot, cancellationToken);
        }
    }

    private static async Task WaitForSignInIfRedirectedAsync(IPage page, string projectRoot, CancellationToken cancellationToken)
    {
        if (page.IsClosed || (!IsSignInUrl(page.Url) && !await HasSignInPromptAsync(page) && !await IsSignedOutHomePageAsync(page)))
        {
            return;
        }

        Console.WriteLine($"Y Combinator / Work at a Startup sign-in required ({page.Url}).");
        Console.WriteLine("Sign in directly in the open browser window (no timeout — runner will resume automatically once signed in).");
        await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "WorkAtAStartup", "Waiting for Y Combinator sign-in");

        var lastReminder = DateTimeOffset.UtcNow;
        while (!page.IsClosed && (IsSignInUrl(page.Url) || await HasSignInPromptAsync(page) || await IsSignedOutHomePageAsync(page)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow - lastReminder > TimeSpan.FromSeconds(25))
            {
                lastReminder = DateTimeOffset.UtcNow;
                Console.WriteLine($"Still waiting for Y Combinator sign-in in browser (no timeout). Current page: {page.Url}");
            }
            await page.WaitForTimeoutAsync(1000);
        }

        if (!page.IsClosed)
        {
            Console.WriteLine($"Sign-in complete ({page.Url}). Continuing...");
            await page.WaitForTimeoutAsync(800);
        }
    }

    private static async Task<string> ReadLocationSectionAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return "";
        }

        try
        {
            var domLocation = await page.EvaluateAsync<string>(
                """
                () => {
                    const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                    const isVisible = el => {
                        if (!el) return false;
                        const style = window.getComputedStyle(el);
                        if (!style || style.display === 'none' || style.visibility === 'hidden') return false;
                        const rect = el.getBoundingClientRect();
                        return rect.width > 0 && rect.height > 0;
                    };

                    const all = Array.from(document.querySelectorAll('div, span, dt, th, p, h2, h3, h4, label'));
                    for (const el of all) {
                        if (!isVisible(el) || el.closest('header, nav, footer')) continue;
                        if (el.children.length > 0) continue;
                        const label = clean(el.textContent);
                        if (!/^locations?$/i.test(label)) continue;

                        if (el.nextElementSibling && isVisible(el.nextElementSibling)) {
                            const nextText = clean(el.nextElementSibling.textContent);
                            if (nextText) return nextText;
                        }

                        const parent = el.parentElement;
                        if (parent) {
                            const parentText = clean(parent.innerText || parent.textContent);
                            const stripped = parentText.replace(/^locations?\s*:?\s*/i, '').trim();
                            if (stripped && stripped.length < 300) return stripped;
                        }
                    }
                    return '';
                }
                """);
            if (!string.IsNullOrWhiteSpace(domLocation))
            {
                return domLocation;
            }

            var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
            var match = Regex.Match(
                body,
                @"(?im)^\s*Locations?\s*[\r\n]+\s*(?<loc>[^\r\n]+(?:\r?\n(?!(?:Job type|Salary|Experience|Visa sponsorship|About )\b)[^\r\n]+)?)",
                RegexOptions.IgnoreCase);
            return match.Success ? Regex.Replace(match.Groups["loc"].Value, @"\s+", " ").Trim() : "";
        }
        catch (PlaywrightException)
        {
            return "";
        }
    }

    private static async Task<string> ReadSalarySectionAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return "";
        }

        try
        {
            var domSalary = await page.EvaluateAsync<string>(
                """
                () => {
                    const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                    const isVisible = el => {
                        if (!el) return false;
                        const style = window.getComputedStyle(el);
                        if (!style || style.display === 'none' || style.visibility === 'hidden') return false;
                        const rect = el.getBoundingClientRect();
                        return rect.width > 0 && rect.height > 0;
                    };

                    const all = Array.from(document.querySelectorAll('div, span, dt, th, p, h2, h3, h4, label'));
                    for (const el of all) {
                        if (!isVisible(el) || el.closest('header, nav, footer')) continue;
                        if (el.children.length > 0) continue;
                        const label = clean(el.textContent);
                        if (!/^(?:salary|compensation)$/i.test(label)) continue;

                        if (el.nextElementSibling && isVisible(el.nextElementSibling)) {
                            const nextText = clean(el.nextElementSibling.textContent);
                            if (nextText) return nextText;
                        }

                        const parent = el.parentElement;
                        if (parent) {
                            const parentText = clean(parent.innerText || parent.textContent);
                            const stripped = parentText.replace(/^(?:salary|compensation)\s*:?\s*/i, '').trim();
                            if (stripped && stripped.length < 200) return stripped;
                        }
                    }
                    return '';
                }
                """);
            if (!string.IsNullOrWhiteSpace(domSalary))
            {
                return domSalary;
            }

            var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
            var match = Regex.Match(
                body,
                @"(?im)^\s*(?:Salary|Compensation)\s*[\r\n]+\s*(?<sal>[^\r\n]+)",
                RegexOptions.IgnoreCase);
            return match.Success ? Regex.Replace(match.Groups["sal"].Value, @"\s+", " ").Trim() : "";
        }
        catch (PlaywrightException)
        {
            return "";
        }
    }

    private static async Task<bool> IsAlreadyAppliedPageAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            var appliedButtons = page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex(@"^\s*(?:applied|application sent)\s*$", RegexOptions.IgnoreCase) });
            for (var i = 0; i < await appliedButtons.CountAsync(); i++)
            {
                if (await appliedButtons.Nth(i).IsVisibleAsync())
                {
                    return true;
                }
            }

            // Work at a Startup changes the Apply pill (non-button <a>/<div>/<span>) to "Applied".
            var hasAppliedPill = await page.EvaluateAsync<bool>(
                """
                () => {
                    const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                    const isVisible = el => {
                        if (!el) return false;
                        const style = window.getComputedStyle(el);
                        if (!style || style.display === 'none' || style.visibility === 'hidden') return false;
                        const rect = el.getBoundingClientRect();
                        return rect.width > 0 && rect.height > 0;
                    };
                    const candidates = document.querySelectorAll('a, button, div, span');
                    for (const el of candidates) {
                        if (!isVisible(el) || el.closest('header, nav, footer')) continue;
                        if (el.children.length > 2) continue;
                        const text = clean(el.textContent);
                        if (/^applied(?:\s*✓)?$/i.test(text) || /^application sent$/i.test(text)) {
                            return true;
                        }
                    }
                    return false;
                }
                """);
            if (hasAppliedPill)
            {
                return true;
            }

            var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
            return AlreadyAppliedText.IsMatch(body);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<List<JobListing>> ReadListingsAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return [];
        }

        var probes = await page.Locator("a[href]").EvaluateAllAsync<ListingProbe[]>(
            """
            links => links.filter(link => {
                const style = window.getComputedStyle(link);
                const rect = link.getBoundingClientRect();
                return style.visibility !== 'hidden' && style.display !== 'none' && rect.width > 0 && rect.height > 0;
            }).map(link => {
                const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                const row = link.closest('tr, li, article, [class*="job" i], [class*="role" i], [class*="company" i], [class*="card" i]') || link.parentElement;
                const companyContainer = link.closest('[class*="company" i], article, section, li, div.bg-white, div.border') || row;
                let company = '';
                if (companyContainer) {
                    const companyLink = companyContainer.querySelector('a[href*="/companies/"]:not([href*="/jobs/"])');
                    if (companyLink) {
                        company = clean(companyLink.innerText);
                    } else {
                        const heading = companyContainer.querySelector('h1, h2, h3, [class*="company-name" i], .font-bold');
                        if (heading && !heading.contains(link)) {
                            company = clean(heading.innerText);
                        }
                    }
                }
                return {
                    href: link.href,
                    text: clean(link.innerText),
                    company,
                    rowText: clean(row?.innerText || '')
                };
            })
            """);

        var listings = new Dictionary<string, JobListing>(StringComparer.OrdinalIgnoreCase);
        foreach (var probe in probes)
        {
            if (string.IsNullOrWhiteSpace(probe.Href) ||
                !Uri.TryCreate(probe.Href, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                !IsWorkAtAStartupHost(uri.AbsoluteUri) ||
                !JobListingPath.IsMatch(uri.AbsolutePath))
            {
                continue;
            }

            var key = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            var title = probe.Text;
            if (string.IsNullOrWhiteSpace(title) || ApplyButtonName.IsMatch(title) || title.Equals("View Job", StringComparison.OrdinalIgnoreCase))
            {
                title = uri.Segments.LastOrDefault()?.Trim('/') ?? "Work at a Startup job";
            }

            var alreadyApplied = Regex.IsMatch(probe.RowText ?? "", @"\bApplied\b", RegexOptions.IgnoreCase);
            var listing = new JobListing(key, uri.AbsoluteUri, title, probe.Company ?? "", alreadyApplied);
            if (!listings.TryGetValue(key, out var existing) || title.Length > existing.Title.Length)
            {
                listings[key] = listing;
            }
        }

        return listings.Values.ToList();
    }

    private static async Task<List<JobListing>> WaitForListingsAsync(IPage page, TimeSpan waitWindow, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + waitWindow;
        while (DateTimeOffset.UtcNow < deadline && !page.IsClosed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var listings = await ReadListingsAsync(page);
            if (listings.Count > 0)
            {
                return listings;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        return page.IsClosed ? [] : await ReadListingsAsync(page);
    }

    private static async Task<bool> ScrollToLoadMoreAsync(IPage page, HashSet<string> alreadySeen)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            var beforeCount = (await ReadListingsAsync(page)).Count;
            await page.EvaluateAsync("() => window.scrollTo(0, document.body.scrollHeight)");
            await page.WaitForTimeoutAsync(1500);

            var loadMore = page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex(@"load more|show more|next", RegexOptions.IgnoreCase) });
            var visibleLoadMore = await GetVisibleLocatorsAsync(loadMore);
            if (visibleLoadMore.Count == 1)
            {
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, visibleLoadMore[0], "WorkAtAStartup");
                await page.WaitForTimeoutAsync(1500);
            }

            var afterListings = await ReadListingsAsync(page);
            return afterListings.Count > beforeCount && afterListings.Any(l => !alreadySeen.Contains(l.Key));
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task ReportListingDiagnosticsAsync(IPage page)
    {
        if (page.IsClosed)
        {
            Console.WriteLine("The Work at a Startup tab closed before listings could be read.");
            return;
        }

        var linkCount = await page.Locator("a[href]").CountAsync();
        var candidates = await page.Locator("a[href]").EvaluateAllAsync<string[]>(
            "links => links.slice(0, 12).map(link => `${(link.innerText || '').trim().replace(/\\s+/g, ' ').slice(0, 70)} | ${link.href}`)");
        Console.WriteLine($"Saw {linkCount} link(s), but no Work at a Startup job links matched.");
        Console.WriteLine($"Current page: {page.Url}");
        foreach (var candidate in candidates.Where(c => !string.IsNullOrWhiteSpace(c)))
        {
            Console.WriteLine($"  Link: {candidate}");
        }
    }

    private static async Task<List<ILocator>> FindVisibleApplyControlsAsync(IPage page)
    {
        var controls = new List<ILocator>();
        foreach (var role in new[] { AriaRole.Button, AriaRole.Link })
        {
            var candidates = page.GetByRole(role, new() { NameRegex = ApplyButtonName });
            controls.AddRange(await GetVisibleLocatorsAsync(candidates));
        }

        if (controls.Count > 0)
        {
            return controls;
        }

        // Work at a Startup frequently renders its primary Apply pill as an <a> without an href
        // (or a clickable React element) which does not expose ARIA role "link" or "button".
        var fallbackLocator = page.Locator("a, button, [role='button'], [class*='btn' i]:not(svg):not(path), [class*='button' i]:not(svg):not(path), [class*='cursor-pointer' i]:not(svg):not(path)");
        for (var i = 0; i < await fallbackLocator.CountAsync(); i++)
        {
            var item = fallbackLocator.Nth(i);
            try
            {
                if (!await item.IsVisibleAsync())
                {
                    continue;
                }
                var text = Regex.Replace(await item.TextContentAsync() ?? "", @"\s+", " ").Trim();
                if (!ApplyButtonName.IsMatch(text))
                {
                    continue;
                }
                var inNav = await item.EvaluateAsync<bool>("el => Boolean(el.closest('header, nav'))");
                if (!inNav)
                {
                    controls.Add(item);
                }
            }
            catch (PlaywrightException)
            {
            }
        }

        if (controls.Count > 0)
        {
            return controls;
        }

        var exactTextMatches = await GetVisibleLocatorsAsync(page.GetByText(ApplyButtonName));
        foreach (var match in exactTextMatches)
        {
            var isClickable = await match.EvaluateAsync<bool>(
                "el => !el.closest('header, nav') && (window.getComputedStyle(el).cursor === 'pointer' || Boolean(el.closest('a, button, [role=\"button\"]')))");
            if (isClickable)
            {
                controls.Add(match);
            }
        }

        return controls;
    }

    private static async Task<bool> HasVisibleApplicationFormAsync(IPage page)
    {
        var inputs = page.Locator("form input:not([type='hidden']):not([type='search']), form textarea, form select, [role='dialog'] textarea, [role='dialog'] input:not([type='hidden'])");
        for (var i = 0; i < await inputs.CountAsync(); i++)
        {
            if (await inputs.Nth(i).IsVisibleAsync())
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<ApplicationOutcome> CompleteApplicationAsync(
        IPage page,
        JobListing listing,
        PersonalProfile? personalProfile,
        LocalModelAnswerClient? localModel,
        string resumeText,
        TailoredResumeArtifact? tailoredResume,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        for (var step = 0; step < 8; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (page.IsClosed)
            {
                return ApplicationOutcome.NeedsManual;
            }

            await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 2);

            if (await HasApplicationLimitReachedAsync(page))
            {
                return ApplicationOutcome.ApplicationLimitReached;
            }

            if (await HasConfirmationAsync(page))
            {
                return ApplicationOutcome.SubmittedConfirmed;
            }

            // On native Work at a Startup / YC Apply modal, fill the optional/required founder intro note if blank.
            if (IsWorkAtAStartupHost(page.Url))
            {
                var filledNote = await TryFillYcFounderIntroNoteAsync(page, listing, tailoredResume);
                if (!string.IsNullOrWhiteSpace(filledNote))
                {
                    Console.WriteLine($"  Filled founder intro note ({filledNote.Length} chars): {filledNote}");
                }
            }

            ExternalDraftResult fillResult;
            try
            {
                fillResult = await ExternalApplicationFormAssistant.DraftBlankFieldsAsync(
                    page,
                    localModel,
                    listing.Title,
                    resumeText,
                    personalProfile?.Residence,
                    cancellationToken,
                    personalProfile,
                    tailoredResume?.PdfPath);
            }
            catch (HttpRequestException ex)
            {
                Console.WriteLine($"Could not contact the local model; leaving the application open for review. ({ex.Message})");
                return ApplicationOutcome.NeedsManual;
            }
            catch (JsonException ex)
            {
                Console.WriteLine($"The local model returned an unusable answer; leaving the application open for review. ({ex.Message})");
                return ApplicationOutcome.NeedsManual;
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                Console.WriteLine($"The local model request timed out; leaving the application open for review. ({ex.Message})");
                return ApplicationOutcome.NeedsManual;
            }

            if (fillResult.FilledCount > 0)
            {
                Console.WriteLine($"Filled {fillResult.FilledCount} recognized application field(s).");
            }
            if (fillResult.TimedOutWaitingForInput)
            {
                return ApplicationOutcome.TimedOutWaitingForInput;
            }
            if (fillResult.UnansweredQuestions.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("===============================================================");
                Console.WriteLine($"[ACTION REQUIRED] UNANSWERED QUESTIONS FOR: {listing.DisplayName}");
                foreach (var question in fillResult.UnansweredQuestions)
                {
                    Console.WriteLine($"  * {question}");
                }
                Console.WriteLine("===============================================================");
                Console.WriteLine();

                await InteractiveBlockerResolver.WritePendingQuestionsAsync(projectRoot, "WorkAtAStartup", listing.DisplayName, page.Url, fillResult.UnansweredQuestions);
                await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "WorkAtAStartup", $"Unanswered questions for {listing.DisplayName}", fillResult.UnansweredQuestions);
                return ApplicationOutcome.NeedsManual;
            }

            if (await HasSignInPromptAsync(page))
            {
                Console.WriteLine("A password/sign-in field is visible; leaving the page for you instead of submitting.");
                return ApplicationOutcome.NeedsManual;
            }

            var submitButtons = await GetActionButtonsAsync(page, SubmitButtonName);
            if (submitButtons.Count > 1)
            {
                // Prefer a submit button inside a visible modal/dialog if one is open.
                var dialogSubmits = await GetVisibleLocatorsAsync(
                    page.Locator("[role='dialog'], dialog[open], .modal").GetByRole(AriaRole.Button, new() { NameRegex = SubmitButtonName }));
                if (dialogSubmits.Count == 1)
                {
                    submitButtons = dialogSubmits;
                }
                else
                {
                    Console.WriteLine($"Several submit controls ({submitButtons.Count}) are visible; leaving the form for you to choose.");
                    return ApplicationOutcome.NeedsManual;
                }
            }

            if (submitButtons.Count == 1)
            {
                Console.WriteLine($"Submitting the completed application for {listing.DisplayName}...");
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(
                    page,
                    submitButtons[0],
                    "WorkAtAStartup",
                    projectRoot,
                    cancellationToken);

                for (var wait = 0; wait < 12; wait++)
                {
                    await page.WaitForTimeoutAsync(500);
                    if (await HasApplicationLimitReachedAsync(page))
                    {
                        return ApplicationOutcome.ApplicationLimitReached;
                    }
                    if (await HasConfirmationAsync(page))
                    {
                        return ApplicationOutcome.SubmittedConfirmed;
                    }
                }
                return ApplicationOutcome.SubmittedUnconfirmed;
            }

            var nextButtons = await GetActionButtonsAsync(page, NextButtonName);
            if (nextButtons.Count == 1)
            {
                Console.WriteLine("Advancing to the next application step...");
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(
                    page,
                    nextButtons[0],
                    "WorkAtAStartup",
                    projectRoot,
                    cancellationToken);
                await page.WaitForTimeoutAsync(800);
                continue;
            }

            return ApplicationOutcome.NeedsManual;
        }

        return ApplicationOutcome.NeedsManual;
    }

    private static async Task<string?> TryFillYcFounderIntroNoteAsync(
        IPage page,
        JobListing listing,
        TailoredResumeArtifact? tailoredResume)
    {
        try
        {
            var scope = await page.Locator("[role='dialog'], dialog[open], .modal").CountAsync() > 0
                ? page.Locator("[role='dialog'], dialog[open], .modal").Last
                : page.Locator("body");
            var textareas = await GetVisibleLocatorsAsync(scope.Locator("textarea"));
            if (textareas.Count != 1)
            {
                return null;
            }

            var textarea = textareas[0];
            if (!await textarea.IsEditableAsync())
            {
                return null;
            }

            var existing = (await textarea.InputValueAsync()).Trim();
            if (existing.Length > 0)
            {
                return null;
            }

            var placeholder = (await textarea.GetAttributeAsync("placeholder")) ?? "";
            var ariaLabel = (await textarea.GetAttributeAsync("aria-label")) ?? "";
            var surrounding = await textarea.EvaluateAsync<string>(
                "el => (el.closest('form, [role=\"dialog\"], .modal, div')?.innerText || '').slice(0, 400)");
            var combined = $"{placeholder} {ariaLabel} {surrounding}";
            if (!Regex.IsMatch(combined, @"founder|message|note|introduce|interested|why|fit|about yourself|cover", RegexOptions.IgnoreCase))
            {
                return null;
            }

            var modalHeading = "";
            try
            {
                modalHeading = await scope.EvaluateAsync<string>(
                    "el => (el.querySelector('h1, h2, h3, h4, [class*=\"title\" i], [class*=\"header\" i]')?.innerText || '').trim()");
            }
            catch (PlaywrightException)
            {
            }

            var recipientFirstName = "";
            var reachOutMatch = Regex.Match(modalHeading, @"reach\s+out\s+to\s+(?<name>[A-Z][a-zA-Z'\-]{1,20})\b", RegexOptions.IgnoreCase);
            if (reachOutMatch.Success)
            {
                recipientFirstName = reachOutMatch.Groups["name"].Value.Trim();
            }

            var note = BuildFactualFounderNote(listing, tailoredResume, recipientFirstName);
            await NoTimeoutPlaywright.SafeScrollIntoViewAsync(textarea);
            await textarea.FillAsync(note);
            await textarea.EvaluateAsync("(el, v) => el.setAttribute('data-codex-answered', v)", "yc-founder-note");
            return note;
        }
        catch (PlaywrightException)
        {
            return null;
        }
    }

    private static string BuildFactualFounderNote(
        JobListing listing,
        TailoredResumeArtifact? tailoredResume,
        string? recipientFirstName = null)
    {
        var excludedPatterns = new Regex(
            @"\b(?:python|aws|amazon\s+web\s+services|remote|full[\s-]?time|agile|scrum|mentoring|collaboration|cross[\s-]?functional)\b",
            RegexOptions.IgnoreCase);

        var titleNorm = Regex.Replace(listing.Title ?? "", @"[^\p{L}\p{N}]+", " ").Trim();
        var companyNorm = Regex.Replace(listing.Company ?? "", @"[^\p{L}\p{N}]+", " ").Trim();

        bool IsAllowedKeyword(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || excludedPatterns.IsMatch(raw))
            {
                return false;
            }
            var norm = Regex.Replace(raw, @"[^\p{L}\p{N}]+", " ").Trim();
            if (norm.Length < 2)
            {
                return false;
            }
            if (!string.IsNullOrWhiteSpace(titleNorm) &&
                (norm.Equals(titleNorm, StringComparison.OrdinalIgnoreCase) ||
                 norm.Contains(titleNorm, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
            if (!string.IsNullOrWhiteSpace(companyNorm) &&
                companyNorm.Length >= 3 &&
                norm.Contains(companyNorm, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }

        string CleanKeyword(string raw)
        {
            var cleaned = Regex.Replace(raw, @"\s+", " ").Trim();
            cleaned = Regex.Replace(cleaned, @"\bRESTful APIs\b", "REST APIs", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"\s*\([^)]*\)", "").Trim();
            return cleaned;
        }

        var skills = new List<string>();
        if (tailoredResume is not null)
        {
            foreach (var kw in tailoredResume.Document.MatchedKeywords)
            {
                var cleaned = CleanKeyword(kw);
                if (!IsAllowedKeyword(cleaned))
                {
                    continue;
                }
                if (skills.Any(existing =>
                        existing.Equals(cleaned, StringComparison.OrdinalIgnoreCase) ||
                        existing.Contains(cleaned, StringComparison.OrdinalIgnoreCase) ||
                        cleaned.Contains(existing, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                skills.Add(cleaned);
                if (skills.Count == 3)
                {
                    break;
                }
            }
        }

        string[] fallbackSkills = [".NET", "TypeScript", "React", "Azure", "AI workflows"];
        foreach (var fallback in fallbackSkills)
        {
            if (skills.Count >= 3)
            {
                break;
            }
            if (!skills.Any(s => s.Equals(fallback, StringComparison.OrdinalIgnoreCase)))
            {
                skills.Add(fallback);
            }
        }

        var skillsPhrase = skills.Count switch
        {
            >= 3 => $"{skills[0]}, {skills[1]}, and {skills[2]}",
            2 => $"{skills[0]} and {skills[1]}",
            1 => skills[0],
            _ => "full-stack and cloud systems"
        };

        var greeting = !string.IsNullOrWhiteSpace(recipientFirstName)
            ? $"Hi {recipientFirstName},"
            : "Hi there,";

        return $"{greeting} I'm looking for a focused IC role where people care about solid engineering and safety in production, without all the big-company red tape slowing things down. I bring strong hands-on experience with {skillsPhrase} and like teams where I can contribute deeply while still stretching beyond a single silo. Let's talk if this sounds like a fit.";
    }

    private static async Task<bool> HasApplicationLimitReachedAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }
        var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
        return ApplicationLimitText.IsMatch(body);
    }

    private static async Task<bool> HasConfirmationAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }
        if (await IsAlreadyAppliedPageAsync(page))
        {
            return true;
        }
        var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
        return ConfirmationText.IsMatch(body);
    }

    private static async Task<List<ILocator>> GetActionButtonsAsync(IPage page, Regex pattern)
    {
        var buttons = await GetVisibleLocatorsAsync(page.GetByRole(AriaRole.Button, new() { NameRegex = pattern }));
        var enabled = new List<ILocator>();
        foreach (var button in buttons)
        {
            if (await button.IsEnabledAsync())
            {
                enabled.Add(button);
            }
        }
        if (enabled.Count > 0)
        {
            return enabled;
        }

        // Also match <a> elements without href or styled action links inside forms/modals on Work at a Startup.
        var scope = await page.Locator("[role='dialog'], dialog[open], .modal").CountAsync() > 0
            ? page.Locator("[role='dialog'], dialog[open], .modal").Last
            : page.Locator("body");
        var fallback = scope.Locator("a, button, [role='button'], input[type='submit'], input[type='button']");
        for (var i = 0; i < await fallback.CountAsync(); i++)
        {
            var item = fallback.Nth(i);
            try
            {
                if (!await item.IsVisibleAsync())
                {
                    continue;
                }
                var text = Regex.Replace(await item.TextContentAsync() ?? "", @"\s+", " ").Trim();
                if (string.IsNullOrWhiteSpace(text))
                {
                    text = (await item.GetAttributeAsync("value") ?? "").Trim();
                }
                if (!pattern.IsMatch(text))
                {
                    continue;
                }
                var inNav = await item.EvaluateAsync<bool>("el => Boolean(el.closest('header, nav'))");
                if (!inNav)
                {
                    enabled.Add(item);
                }
            }
            catch (PlaywrightException)
            {
            }
        }
        return enabled;
    }

    private static async Task<List<ILocator>> GetVisibleLocatorsAsync(ILocator locator)
    {
        var visible = new List<ILocator>();
        for (var i = 0; i < await locator.CountAsync(); i++)
        {
            var item = locator.Nth(i);
            if (await item.IsVisibleAsync())
            {
                visible.Add(item);
            }
        }
        return visible;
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
        NeedsManual,
        ApplicationLimitReached,
        TimedOutWaitingForInput
    }

    private sealed record JobListing(string Key, string Url, string Title, string Company, bool AlreadyApplied)
    {
        public string DisplayName => string.IsNullOrWhiteSpace(Company) ? Title : $"{Title} ({Company})";
    }

    private sealed class ListingProbe
    {
        [JsonPropertyName("href")]
        public string Href { get; set; } = "";

        [JsonPropertyName("text")]
        public string Text { get; set; } = "";

        [JsonPropertyName("company")]
        public string Company { get; set; } = "";

        [JsonPropertyName("rowText")]
        public string RowText { get; set; } = "";
    }
}
