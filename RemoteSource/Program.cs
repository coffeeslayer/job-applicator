using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

internal static class Program
{
    private const string SearchUrl =
        "https://www.remotesource.com/jobs?search=Software+Engineer&minSalary=180000&confirmedSalaryOnly=true&sortBy=relevance&remoteFirstOnly=true";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Regex SkippedApplicationHost = new(@"myworkdayjobs|talenthop|bestjobtool", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RemoteSourceJobPath = new(@"^/jobs?/[^/?#]+(?:/[^/?#]+)?/?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly HashSet<string> NonJobHubSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "engineering", "software-engineering", "frontend", "backend", "fullstack", "full-stack",
        "devops", "design", "product", "marketing", "sales", "operations", "finance", "legal",
        "data", "security", "support", "hr", "remote", "companies", "categories", "saved",
        "entry-level", "mid-level", "senior", "lead", "executive", "internships"
    };
    private static readonly Regex ExternalAtsHost = new(
        @"greenhouse\.io|ashbyhq\.com|lever\.co|smartrecruiters\.com|workable\.com|rippling\.com|bamboohr\.com|icims\.com|jobvite\.com|gem\.com|dover\.com|pinpointhq\.com|recruitee\.com|breezy\.hr|jazz\.co",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ApplyButtonName = new(
        @"^\s*(?:(?:easy|quick)\s+)?apply(?:\s+(?:now|here|online|directly|externally|for\s+(?:this\s+)?(?:role|job|position)|to\s+(?:this\s+)?(?:role|job|position)|on\s+company(?:\s+(?:site|website))?))?\s*$|^\s*(?:start|begin)\s+(?:your\s+)?application\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AgreementButtonName = new(
        @"^\s*(?:i\s+)?(?:agree|accept|accept\s+and\s+continue|agree\s+and\s+continue|i\s+accept|acknowledge\s+and\s+continue)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PreferredSubmitButtonName = new(
        @"^\s*(?:submit(?:\s+(?:your\s+)?application)?|send(?:\s+(?:your\s+)?application)?|finish(?:\s+(?:your\s+)?application)?|complete\s+(?:your\s+)?application)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SubmitButtonName = new(
        @"^\s*(?:submit(?:\s+(?:your\s+)?application)?|send(?:\s+(?:your\s+)?application)?|apply(?:\s+now)?|finish(?:\s+(?:your\s+)?application)?)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EmbeddedAtsIframeSrc = new(
        @"greenhouse\.io/embed|boards\.greenhouse\.io|job-boards\.greenhouse\.io|jobs\.ashbyhq\.com|jobs\.lever\.co",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NextButtonName = new(
        @"^\s*(?:save\s*(?:&|and)\s*(?:continue|next)|upload\s*(?:&|and)\s*continue|next(?:\s+step)?|continue(?:\s+(?:application|to\s+next(?:\s+step)?))?|review(?:\s+application)?|proceed)\s*[>→»]?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ConfirmationText = new(
        @"application (?:has been|was) (?:submitted|sent|received)|thank(?:s| you) for applying|we have received your application|successfully submitted|your application is on its way",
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
            "RemoteSourceJobSearch");
        var profileDirectory = Path.Combine(dataDirectory, "PlaywrightProfile");
        var appliedJobsPath = Path.Combine(dataDirectory, "applied-jobs.json");
        var personalProfilePath = PersonalProfile.FindPath(Environment.CurrentDirectory, AppContext.BaseDirectory);
        var personalProfile = await PersonalProfile.LoadAsync(personalProfilePath);
        var projectRoot = Path.GetDirectoryName(personalProfilePath)!;
        using var logTee = ConsoleLogTee.Attach(projectRoot, "RemoteSource");
        var runnerDirectory = Path.Combine(projectRoot, "RemoteSource");
        var resumePath = Path.Combine(projectRoot, "resume.md");
        var resumeText = File.Exists(resumePath) ? await File.ReadAllTextAsync(resumePath) : "";
        LoadDotEnv(Path.Combine(runnerDirectory, ".env"));
        LoadDotEnv(Path.Combine(projectRoot, ".env"));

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
        Console.WriteLine("The browser profile is local to your Windows account. Sign in to RemoteSource if prompted.");

        IPlaywright? playwright = null;
        IBrowserContext? context = null;
        ResumeTailorService? resumeTailor = null;
        TaskCompletionSource? browserClosed = null;
        IPage? activePage = null;
        var keepOpenReason = "RemoteSource runner finished.";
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
            await searchPage.WaitForTimeoutAsync(1500);
            await CookieBannerAssistant.DismissIfPresentAsync(searchPage, maxAttempts: 4);
            await EnsureSignedInAsync(searchPage, projectRoot, cancellation.Token);

            var scannedThisRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (!searchPage.IsClosed)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                await EnsureSignedInAsync(searchPage, projectRoot, cancellation.Token);

                var listings = await WaitForListingsAsync(searchPage, TimeSpan.FromSeconds(15), cancellation.Token);
                if (listings.Count == 0)
                {
                    await ReportListingDiagnosticsAsync(searchPage);
                    await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(searchPage, projectRoot, "RemoteSource", "No job listings found on search page");
                    if (Console.IsInputRedirected)
                    {
                        keepOpenReason = "RemoteSource paused: no job listings detected on the search page.";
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
                    if (ShouldSkipApplicationUrl(listing.Url))
                    {
                        Console.WriteLine($"Skipping excluded application URL: {listing.Url}");
                        continue;
                    }
                    var excludedTitleKeyword = ExcludedJobTitleFilter.FindExcludedKeyword(listing.Title);
                    if (excludedTitleKeyword is not null)
                    {
                        Console.WriteLine($"Skipping excluded title keyword '{excludedTitleKeyword}': {listing.DisplayName}");
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(listing.RemoteLabel) &&
                        !RemoteLocationFilter.IsEligibleRemoteLabel(listing.RemoteLabel))
                    {
                        Console.WriteLine($"Skipping non-US remote listing ('{listing.RemoteLabel}'): {listing.DisplayName}");
                        continue;
                    }
                    if (!MinimumSalaryFilter.MeetsMinimumSalary(listing.CardText, out _, out var cardMaxSalary, out var cardSalarySnippet))
                    {
                        var reason = cardMaxSalary > 0
                            ? $"{cardSalarySnippet}, max ${cardMaxSalary:N0}"
                            : cardSalarySnippet;
                        Console.WriteLine($"Skipping listing with salary range below ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0} ({reason}): {listing.DisplayName}");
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
                        await jobPage.WaitForTimeoutAsync(1200);
                        await CookieBannerAssistant.DismissIfPresentAsync(jobPage, maxAttempts: 3);

                        if (ShouldSkipApplicationUrl(jobPage.Url))
                        {
                            Console.WriteLine($"Skipping excluded application URL after redirect: {jobPage.Url}");
                            continue;
                        }

                        var resolvedTitle = listing.Title;
                        var resolvedCompany = listing.Company;
                        try
                        {
                            var pageTitle = await jobPage.TitleAsync();
                            if (string.IsNullOrWhiteSpace(resolvedTitle) || resolvedTitle.Equals("RemoteSource job", StringComparison.OrdinalIgnoreCase))
                            {
                                var beforeSep = Regex.Match(pageTitle, @"^(?<title>.+?)(?:\s+at\s+|\s*[\-|–|]\s*)", RegexOptions.IgnoreCase);
                                if (beforeSep.Success)
                                {
                                    resolvedTitle = beforeSep.Groups["title"].Value.Trim();
                                }
                            }
                            if (string.IsNullOrWhiteSpace(resolvedCompany))
                            {
                                var atCompany = Regex.Match(pageTitle, @"\bat\s+(?<company>.+?)(?:\s*[\-|–|]|$)", RegexOptions.IgnoreCase);
                                if (atCompany.Success)
                                {
                                    resolvedCompany = atCompany.Groups["company"].Value.Trim();
                                }
                            }
                        }
                        catch (PlaywrightException)
                        {
                        }

                        var fullTitleExcluded = ExcludedJobTitleFilter.FindExcludedKeyword(resolvedTitle);
                        if (fullTitleExcluded is not null)
                        {
                            Console.WriteLine($"Skipping excluded title keyword '{fullTitleExcluded}': {resolvedTitle}");
                            continue;
                        }

                        if (IsRemoteSourceHost(jobPage.Url))
                        {
                            var pageRemoteLabel = await ReadRemoteLocationBadgeAsync(jobPage);
                            var effectiveRemoteLabel = !string.IsNullOrWhiteSpace(pageRemoteLabel)
                                ? pageRemoteLabel
                                : listing.RemoteLabel;
                            if (!RemoteLocationFilter.IsEligibleRemoteLabel(effectiveRemoteLabel))
                            {
                                var shownLabel = string.IsNullOrWhiteSpace(effectiveRemoteLabel) ? "(not found)" : effectiveRemoteLabel;
                                Console.WriteLine($"Skipping non-US / non-remote listing ('{shownLabel}'): {resolvedTitle}");
                                continue;
                            }
                            Console.WriteLine($"Verified eligible remote label: '{effectiveRemoteLabel}'");
                        }

                        var pageBodyForSalary = await NoTimeoutPlaywright.SafeGetBodyTextAsync(jobPage);
                        var salaryCheckText = !string.IsNullOrWhiteSpace(listing.CardText)
                            ? $"{listing.CardText}\n{pageBodyForSalary}"
                            : pageBodyForSalary;
                        if (!MinimumSalaryFilter.MeetsMinimumSalary(salaryCheckText, out var verifiedMinSalary, out var verifiedMaxSalary, out var verifiedSalarySnippet))
                        {
                            var reason = verifiedMaxSalary > 0
                                ? $"{verifiedSalarySnippet} (max ${verifiedMaxSalary:N0})"
                                : verifiedSalarySnippet;
                            Console.WriteLine($"Skipping listing with salary range below ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0} ({reason}): {resolvedTitle}");
                            continue;
                        }
                        Console.WriteLine(string.IsNullOrWhiteSpace(verifiedSalarySnippet)
                            ? $"No USD salary listed; proceeding under ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0} range-or-unlisted rule."
                            : $"Verified salary includes/exceeds ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0}: {verifiedSalarySnippet} (${verifiedMinSalary:N0}–${verifiedMaxSalary:N0})");

                        var effectiveListing = listing with { Title = resolvedTitle, Company = resolvedCompany };

                        TailoredResumeArtifact? tailoredResume = null;
                        if (resumeTailor is not null)
                        {
                            var (jdText, extractedCompany) = await JobDescriptionExtractor.ExtractFromPageAsync(jobPage, "RemoteSource", effectiveListing.Title);
                            var effectiveCompany = string.IsNullOrWhiteSpace(effectiveListing.Company) ? extractedCompany : effectiveListing.Company;
                            tailoredResume = await resumeTailor.TailorForJobAsync(
                                new JobTailoringContext("RemoteSource", effectiveListing.Title, effectiveCompany, jobPage.Url, jdText),
                                cancellation.Token);
                        }

                        var effectiveResumeText = tailoredResume?.MarkdownText ?? resumeText;
                        IPage? applicationPage = null;

                        if (IsRemoteSourceHost(jobPage.Url))
                        {
                            var applyControls = await FindVisibleApplyControlsAsync(jobPage);
                            if (applyControls.Count >= 1)
                            {
                                Console.WriteLine(applyControls.Count == 1
                                    ? "Clicking Apply on RemoteSource..."
                                    : $"Found {applyControls.Count} Apply controls; clicking the primary Apply control...");
                                var pagesBeforeApply = context.Pages.ToHashSet();
                                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(
                                    jobPage,
                                    applyControls[0],
                                    "RemoteSource",
                                    projectRoot,
                                    cancellation.Token);
                                await jobPage.WaitForTimeoutAsync(1200);

                                applicationPopup = context.Pages.FirstOrDefault(p => !pagesBeforeApply.Contains(p) && !p.IsClosed);
                                if (applicationPopup is not null)
                                {
                                    NoTimeoutPlaywright.Configure(applicationPopup);
                                    await WaitForExternalPageSettleAsync(applicationPopup, cancellation.Token);
                                    Console.WriteLine($"Application opened in a separate browser tab: {applicationPopup.Url}");
                                }
                                applicationPage = applicationPopup ?? jobPage;
                            }
                            else
                            {
                                Console.WriteLine("No Apply control was found on the RemoteSource job page; leaving the tab open for inspection.");
                                await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(jobPage, projectRoot, "RemoteSource", $"No Apply control found for {effectiveListing.DisplayName}");
                            }
                        }
                        else
                        {
                            applicationPage = jobPage;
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
                                    tailoredResume?.PdfPath,
                                    projectRoot,
                                    cancellation.Token);

                                if (outcome == ApplicationOutcome.SubmittedConfirmed)
                                {
                                    appliedJobs.Add(listing.Key);
                                    await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                                    Console.WriteLine($"Employer confirmed the application for {effectiveListing.DisplayName}. Recorded as applied.");
                                    break;
                                }
                                if (outcome == ApplicationOutcome.TimedOutWaitingForInput)
                                {
                                    keepCurrentJobTabs = true;
                                    Console.WriteLine($"Keeping tab open for {effectiveListing.DisplayName} and moving on to the next listing after 30 minutes without input.");
                                    break;
                                }
                                if (outcome == ApplicationOutcome.NeedsManual)
                                {
                                    Console.WriteLine("Some fields need your input; leaving the application tab open for review.");
                                }
                                else if (outcome == ApplicationOutcome.SubmittedUnconfirmed)
                                {
                                    Console.WriteLine("Submit was clicked, but no confirmation message was detected. Check the open tab before recording it.");
                                    await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(applicationPage, projectRoot, "RemoteSource", $"Submitted unconfirmed for {effectiveListing.DisplayName}");
                                }
                            }

                            if (Console.IsInputRedirected)
                            {
                                keepCurrentJobTabs = true;
                                Console.WriteLine($"Leaving application tab open for {effectiveListing.DisplayName} and continuing to the next listing (non-interactive console).");
                                break;
                            }

                            Console.Write("\a");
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
                                keepOpenReason = $"Console input ended while reviewing {effectiveListing.DisplayName}.";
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

                var loadedMore = await ScrollOrPaginateAsync(searchPage, scannedThisRun);
                if (loadedMore)
                {
                    continue;
                }

                if (Console.IsInputRedirected)
                {
                    keepOpenReason = $"RemoteSource finished scanning {scannedThisRun.Count} listing(s).";
                    Console.WriteLine(keepOpenReason);
                    break;
                }

                Console.WriteLine();
                Console.WriteLine("Scan finished. Scroll or adjust filters in the RemoteSource tab, then press Enter to scan new results.");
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
            Console.Error.WriteLine("RemoteSource runner failed with an exception:");
            Console.Error.WriteLine(ex.ToString());
            await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(activePage, projectRoot, "RemoteSource", $"Unhandled exception: {ex.Message}");
            keepOpenReason = "RemoteSource runner stopped after an error.";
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

    private static bool IsRemoteSourceHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Host.EndsWith("remotesource.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsSignInUrl(string url) =>
        url.Contains("/sign-in", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/sign_in", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/login", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/auth", StringComparison.OrdinalIgnoreCase);

    private static bool ShouldSkipApplicationUrl(string url) => SkippedApplicationHost.IsMatch(url);

    private static readonly Regex SignInControlName = new(
        @"^\s*(?:sign\s*in|log\s*in)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static async Task EnsureSignedInAsync(IPage page, string projectRoot, CancellationToken cancellationToken)
    {
        if (page.IsClosed || !IsRemoteSourceHost(page.Url))
        {
            return;
        }

        var email = Environment.GetEnvironmentVariable("REMOTESOURCE_EMAIL")?.Trim();
        var password = Environment.GetEnvironmentVariable("REMOTESOURCE_PASSWORD");
        var hasCredentials = !string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(password);

        var onSignInPage = IsSignInUrl(page.Url);
        ILocator? signInTrigger = null;
        if (!onSignInPage)
        {
            signInTrigger = await FindVisibleSignInTriggerAsync(page);
            if (signInTrigger is null)
            {
                return;
            }
            if (!hasCredentials)
            {
                return;
            }

            Console.WriteLine("RemoteSource appears logged out; clicking Sign In...");
            await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, signInTrigger, "RemoteSource", projectRoot, cancellationToken);
            await page.WaitForTimeoutAsync(1500);
        }

        if (hasCredentials)
        {
            var submitted = await TrySubmitRemoteSourceCredentialsAsync(page, email!, password!, projectRoot, cancellationToken);
            if (submitted)
            {
                for (var wait = 0; wait < 16 && !page.IsClosed; wait++)
                {
                    await page.WaitForTimeoutAsync(500);
                    if (!IsSignInUrl(page.Url) && await FindVisibleSignInTriggerAsync(page) is null)
                    {
                        break;
                    }
                }
            }
        }

        await WaitForSignInIfRedirectedAsync(page, projectRoot, cancellationToken);

        if (!page.IsClosed && !page.Url.StartsWith("https://www.remotesource.com/jobs?", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"Signed in to RemoteSource; returning to {SearchUrl}");
            await page.GotoAsync(SearchUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
            await page.WaitForTimeoutAsync(1500);
            await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 3);
        }
    }

    private static async Task<ILocator?> FindVisibleSignInTriggerAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return null;
        }

        foreach (var role in new[] { AriaRole.Link, AriaRole.Button })
        {
            var visible = await GetVisibleLocatorsAsync(page.GetByRole(role, new() { NameRegex = SignInControlName }));
            if (visible.Count > 0)
            {
                return visible[0];
            }
        }

        var hrefCandidates = await GetVisibleLocatorsAsync(page.Locator("a[href*='sign-in' i], a[href*='signin' i], a[href*='login' i]"));
        return hrefCandidates.FirstOrDefault();
    }

    private static async Task<bool> TrySubmitRemoteSourceCredentialsAsync(
        IPage page,
        string email,
        string password,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            var emailField = await FindFirstVisibleAsync(
                page,
                "input[type='email'], input[name*='email' i], input[id*='email' i], input[autocomplete='email'], input[autocomplete='username'], input[placeholder*='email' i]");
            if (emailField is null)
            {
                return false;
            }

            Console.WriteLine("Signing in to RemoteSource using credentials from .env...");
            await emailField.FillAsync(email);
            await page.WaitForTimeoutAsync(300);

            var passwordField = await FindFirstVisibleAsync(
                page,
                "input[type='password'], input[name*='password' i], input[id*='password' i], input[autocomplete='current-password']");

            // Support two-step login flows where password appears after clicking Continue.
            if (passwordField is null)
            {
                var continueButtons = await GetVisibleLocatorsAsync(
                    page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex(@"^\s*(?:continue|next|sign\s*in|log\s*in)\s*$", RegexOptions.IgnoreCase) }));
                if (continueButtons.Count >= 1)
                {
                    await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, continueButtons[0], "RemoteSource", projectRoot, cancellationToken);
                    for (var poll = 0; poll < 10 && passwordField is null && !page.IsClosed; poll++)
                    {
                        await page.WaitForTimeoutAsync(400);
                        passwordField = await FindFirstVisibleAsync(
                            page,
                            "input[type='password'], input[name*='password' i], input[id*='password' i], input[autocomplete='current-password']");
                    }
                }
            }

            if (passwordField is null)
            {
                return false;
            }

            await passwordField.FillAsync(password);
            await page.WaitForTimeoutAsync(300);

            var submitButtons = await GetVisibleLocatorsAsync(
                page.Locator("form button[type='submit'], button[type='submit']"));
            if (submitButtons.Count == 0)
            {
                submitButtons = await GetVisibleLocatorsAsync(
                    page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex(@"^\s*(?:sign\s*in|log\s*in|continue|submit)\s*$", RegexOptions.IgnoreCase) }));
            }

            if (submitButtons.Count >= 1)
            {
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, submitButtons[0], "RemoteSource", projectRoot, cancellationToken);
            }
            else
            {
                await passwordField.PressAsync("Enter");
            }
            return true;
        }
        catch (PlaywrightException ex)
        {
            Console.WriteLine($"Could not auto-fill RemoteSource sign-in form ({ex.Message}); waiting for manual sign-in.");
            return false;
        }
    }

    private static async Task<ILocator?> FindFirstVisibleAsync(IPage page, string selector)
    {
        var locator = page.Locator(selector);
        var count = await locator.CountAsync();
        for (var i = 0; i < count; i++)
        {
            var candidate = locator.Nth(i);
            try
            {
                if (await candidate.IsVisibleAsync() && await candidate.IsEnabledAsync())
                {
                    return candidate;
                }
            }
            catch (PlaywrightException)
            {
            }
        }
        return null;
    }

    private static async Task WaitForSignInIfRedirectedAsync(IPage page, string projectRoot, CancellationToken cancellationToken)
    {
        if (page.IsClosed || !IsSignInUrl(page.Url))
        {
            return;
        }

        Console.Write("\a");
        Console.WriteLine($"RemoteSource sign-in required ({page.Url}).");
        Console.WriteLine("Sign in directly in the open browser window (no timeout — runner will resume automatically once signed in).");
        await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "RemoteSource", "Waiting for RemoteSource sign-in");

        var lastReminder = DateTimeOffset.UtcNow;
        while (!page.IsClosed && IsSignInUrl(page.Url))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow - lastReminder > TimeSpan.FromSeconds(25))
            {
                lastReminder = DateTimeOffset.UtcNow;
                Console.WriteLine($"Still waiting for RemoteSource sign-in in browser (no timeout). Current page: {page.Url}");
            }
            await page.WaitForTimeoutAsync(1000);
        }

        if (!page.IsClosed)
        {
            Console.WriteLine($"Sign-in complete ({page.Url}). Continuing...");
            await page.WaitForTimeoutAsync(800);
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
                if (link.closest('header, nav, footer')) return false;
                const style = window.getComputedStyle(link);
                const rect = link.getBoundingClientRect();
                return style.visibility !== 'hidden' && style.display !== 'none' && rect.width > 0 && rect.height > 0;
            }).map(link => {
                const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                const linkWrapsCard = Boolean(link.querySelector('h1, h2, h3, h4')) || clean(link.innerText).length > 25;
                let scope = link;
                if (!linkWrapsCard) {
                    const candidates = ['article', 'li', '[role="listitem"]', '[class*="card" i]', 'div.border', 'div.rounded'];
                    for (const sel of candidates) {
                        const candidate = link.closest(sel);
                        if (candidate && candidate.querySelectorAll('a[href*="/jobs/"]').length <= 1) {
                            scope = candidate;
                            break;
                        }
                    }
                    if (scope === link && link.parentElement && link.parentElement.querySelectorAll('a[href*="/jobs/"]').length <= 1) {
                        scope = link.parentElement;
                    }
                }
                let title = '';
                const heading = scope.querySelector('h1, h2, h3, h4, [class*="title" i]');
                if (heading) {
                    title = clean(heading.innerText);
                }
                if (!title || /^apply(?:\s+now)?$/i.test(title) || title.length < 4) {
                    const firstLine = (link.innerText || '')
                        .split(/\r?\n/)
                        .map(clean)
                        .find(line => line.length >= 4 && !/^apply(?:\s+now)?$/i.test(line)) || '';
                    title = firstLine || clean(link.innerText);
                }

                let company = '';
                const companyEl = scope.querySelector('[class*="company" i], [class*="employer" i]');
                if (companyEl && !companyEl.contains(heading)) {
                    const candidateCompany = clean(companyEl.innerText);
                    if (candidateCompany && candidateCompany !== title && !/remote-first/i.test(candidateCompany)) {
                        company = candidateCompany;
                    }
                }
                if (!company) {
                    const lines = (scope.innerText || '').split(/\r?\n/).map(clean).filter(Boolean);
                    const titleIdx = lines.findIndex(l => l === title);
                    if (titleIdx >= 0 && titleIdx + 1 < lines.length) {
                        const nextLine = lines[titleIdx + 1];
                        if (nextLine && !/^\$|\bremote\b|\bfull[\s-]?time\b|\bposted\b/i.test(nextLine) && nextLine.length <= 80) {
                            company = nextLine;
                        }
                    }
                }

                let remoteLabel = '';
                const badgeCandidates = Array.from(scope.querySelectorAll('span, div, p, li'))
                    .filter(el => {
                        if (el.children.length > 2) return false;
                        const t = clean(el.innerText);
                        if (!t || t.length > 48) return false;
                        if (!(/\bremote\b|\bhires\s+in\b/i.test(t)) || /\bremote[\s-]*first\b/i.test(t)) return false;
                        return true;
                    })
                    .map(el => ({
                        text: clean(el.innerText),
                        hasSvg: !!el.querySelector('svg'),
                        isPill: /rounded-full|badge|pill|tag/i.test(el.className || ''),
                        len: clean(el.innerText).length
                    }))
                    .sort((a, b) => Number(b.hasSvg) - Number(a.hasSvg) || Number(b.isPill) - Number(a.isPill) || a.len - b.len);
                if (badgeCandidates.length > 0) {
                    remoteLabel = badgeCandidates[0].text;
                }

                return {
                    href: link.href,
                    text: title,
                    company,
                    remoteLabel,
                    cardText: clean(scope?.innerText || ''),
                    target: link.getAttribute('target') || ''
                };
            })
            """);

        var listings = new Dictionary<string, JobListing>(StringComparer.OrdinalIgnoreCase);
        foreach (var probe in probes)
        {
            if (string.IsNullOrWhiteSpace(probe.Href) ||
                !Uri.TryCreate(probe.Href, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps)
            {
                continue;
            }

            var isInternalJob = false;
            if (IsRemoteSourceHost(uri.AbsoluteUri) && RemoteSourceJobPath.IsMatch(uri.AbsolutePath))
            {
                var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var slug = segments.Length >= 2 ? segments[^1] : "";
                if (!string.IsNullOrWhiteSpace(slug) && !NonJobHubSegments.Contains(slug))
                {
                    isInternalJob = true;
                }
            }

            var isExternalApply = !IsRemoteSourceHost(uri.AbsoluteUri) &&
                (ExternalAtsHost.IsMatch(uri.Host) ||
                 (string.Equals(probe.Target, "_blank", StringComparison.OrdinalIgnoreCase) &&
                  (ApplyButtonName.IsMatch(probe.Text) || (probe.CardText ?? "").Contains("Apply", StringComparison.OrdinalIgnoreCase))));

            if (!isInternalJob && !isExternalApply)
            {
                continue;
            }

            if (ShouldSkipApplicationUrl(uri.AbsoluteUri))
            {
                continue;
            }

            var key = isInternalJob
                ? uri.GetLeftPart(UriPartial.Path).TrimEnd('/')
                : uri.AbsoluteUri;
            var title = probe.Text;
            if (string.IsNullOrWhiteSpace(title) || ApplyButtonName.IsMatch(title))
            {
                var firstLine = (probe.CardText ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
                title = firstLine.Length is > 3 and < 120 ? firstLine : "RemoteSource job";
            }

            var alreadyApplied = Regex.IsMatch(probe.CardText ?? "", @"\bApplied\b", RegexOptions.IgnoreCase);
            var remoteLabel = !string.IsNullOrWhiteSpace(probe.RemoteLabel)
                ? probe.RemoteLabel.Trim()
                : RemoteLocationFilter.ExtractRemoteLabelFromCardText(probe.CardText) ?? "";
            var listing = new JobListing(key, uri.AbsoluteUri, title, probe.Company ?? "", remoteLabel, alreadyApplied, probe.CardText ?? "");
            if (!listings.TryGetValue(key, out var existing) ||
                (existing.Title.Length < title.Length && title.Length <= 120) ||
                (string.IsNullOrWhiteSpace(existing.RemoteLabel) && !string.IsNullOrWhiteSpace(remoteLabel)))
            {
                listings[key] = listing;
            }
        }

        return listings.Values.ToList();
    }

    private static async Task<string?> ReadRemoteLocationBadgeAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return null;
        }

        try
        {
            var badge = await page.EvaluateAsync<string>(
                """
                () => {
                    const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                    const root = document.querySelector('main, article') || document.body;
                    if (!root) return '';
                    const candidates = Array.from(root.querySelectorAll('span, div, p, li, a'))
                        .filter(el => {
                            if (el.closest('header, nav, footer')) return false;
                            if (el.children.length > 2) return false;
                            const style = window.getComputedStyle(el);
                            const rect = el.getBoundingClientRect();
                            if (style.visibility === 'hidden' || style.display === 'none' || rect.width === 0 || rect.height === 0) return false;
                            const t = clean(el.innerText);
                            if (!t || t.length > 48) return false;
                            if (/^#li[\s-]?remote$/i.test(t)) return false;
                            if (!(/\bremote\b|\bhires\s+in\b/i.test(t)) || /\bremote[\s-]*first\b/i.test(t)) return false;
                            return true;
                        })
                        .map(el => ({
                            text: clean(el.innerText),
                            isHiresIn: /\bhires\s+in\b/i.test(clean(el.innerText)),
                            hasSvg: !!el.querySelector('svg'),
                            isPill: /rounded-full|badge|pill|tag|border/i.test(el.className || ''),
                            top: el.getBoundingClientRect().top,
                            len: clean(el.innerText).length
                        }))
                        .sort((a, b) => Number(b.isHiresIn) - Number(a.isHiresIn) || Number(b.hasSvg) - Number(a.hasSvg) || Number(b.isPill) - Number(a.isPill) || a.top - b.top || a.len - b.len);
                    return candidates.length > 0 ? candidates[0].text : '';
                }
                """);
            if (!string.IsNullOrWhiteSpace(badge))
            {
                return badge.Trim();
            }

            var bodyText = await page.Locator("body").InnerTextAsync();
            return RemoteLocationFilter.ExtractRemoteLabelFromCardText(bodyText);
        }
        catch (PlaywrightException)
        {
            return null;
        }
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

    private static async Task<bool> ScrollOrPaginateAsync(IPage page, HashSet<string> alreadySeen)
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

            var nextPattern = new Regex(
                @"^\s*(?:see\s+more(?:\s+jobs)?|load\s+more(?:\s+jobs)?|show\s+more(?:\s+jobs)?|view\s+more(?:\s+jobs)?|next(?:\s+page)?)\s*$",
                RegexOptions.IgnoreCase);
            var nextControl = await GetVisibleLocatorsAsync(
                page.GetByRole(AriaRole.Button, new() { NameRegex = nextPattern }));
            if (nextControl.Count == 0)
            {
                nextControl = await GetVisibleLocatorsAsync(
                    page.GetByRole(AriaRole.Link, new() { NameRegex = nextPattern }));
            }

            if (nextControl.Count >= 1 && await nextControl[0].IsEnabledAsync())
            {
                var label = Regex.Replace(await nextControl[0].TextContentAsync() ?? "See More Jobs", @"\s+", " ").Trim();
                Console.WriteLine($"Clicking '{label}' to load more RemoteSource jobs...");
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, nextControl[0], "RemoteSource");
                for (var poll = 0; poll < 12 && !page.IsClosed; poll++)
                {
                    await page.WaitForTimeoutAsync(500);
                    var loaded = await ReadListingsAsync(page);
                    if (loaded.Any(l => !alreadySeen.Contains(l.Key)) || loaded.Count > beforeCount)
                    {
                        return true;
                    }
                }
            }

            var afterListings = await ReadListingsAsync(page);
            return afterListings.Any(l => !alreadySeen.Contains(l.Key)) || afterListings.Count > beforeCount;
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
            Console.WriteLine("The RemoteSource tab closed before listings could be read.");
            return;
        }

        var linkCount = await page.Locator("a[href]").CountAsync();
        var candidates = await page.Locator("a[href]").EvaluateAllAsync<string[]>(
            "links => links.slice(0, 15).map(link => `${(link.innerText || '').trim().replace(/\\s+/g, ' ').slice(0, 70)} | ${link.href}`)");
        Console.WriteLine($"Saw {linkCount} link(s), but no RemoteSource job links matched.");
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
            foreach (var item in await GetVisibleLocatorsAsync(candidates))
            {
                try
                {
                    if (await item.IsEnabledAsync())
                    {
                        controls.Add(item);
                    }
                }
                catch (PlaywrightException)
                {
                }
            }
        }

        if (controls.Count == 0)
        {
            var fallbackLocator = page.Locator(
                "a, button, [role='button'], [data-action*='apply' i], [class*='apply' i]:not(svg):not(path), [class*='btn' i]:not(svg):not(path), [class*='button' i]:not(svg):not(path), [class*='cursor-pointer' i]:not(svg):not(path)");
            for (var i = 0; i < await fallbackLocator.CountAsync(); i++)
            {
                var item = fallbackLocator.Nth(i);
                try
                {
                    if (!await item.IsVisibleAsync() || !await item.IsEnabledAsync())
                    {
                        continue;
                    }
                    var text = await ReadControlTextAsync(item);
                    if (!ApplyButtonName.IsMatch(text))
                    {
                        continue;
                    }
                    controls.Add(item);
                }
                catch (PlaywrightException)
                {
                }
            }
        }

        if (controls.Count > 1)
        {
            var mainContentControls = new List<ILocator>();
            foreach (var control in controls)
            {
                try
                {
                    var inChrome = await control.EvaluateAsync<bool>("el => Boolean(el.closest('header, nav, footer'))");
                    if (!inChrome)
                    {
                        mainContentControls.Add(control);
                    }
                }
                catch (PlaywrightException)
                {
                }
            }
            if (mainContentControls.Count > 0)
            {
                return mainContentControls;
            }
        }

        return controls;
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
            var ariaLabel = (await locator.GetAttributeAsync("aria-label") ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(ariaLabel))
            {
                return ariaLabel;
            }
            return (await locator.GetAttributeAsync("value") ?? "").Trim();
        }
        catch (PlaywrightException)
        {
            return "";
        }
    }

    private static async Task WaitForExternalPageSettleAsync(IPage page, CancellationToken cancellationToken)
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

        var blankDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(8);
        while (!page.IsClosed &&
               DateTimeOffset.UtcNow < blankDeadline &&
               (string.IsNullOrWhiteSpace(page.Url) || page.Url.Equals("about:blank", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await page.WaitForTimeoutAsync(250);
        }

        if (!page.IsClosed)
        {
            try
            {
                await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
            }
            catch (PlaywrightException)
            {
            }
            await page.WaitForTimeoutAsync(1200);
        }

        // Wait briefly for JS-rendered company career pages (e.g. Coinbase, Next.js SPAs) to hydrate their Apply button or form.
        for (var poll = 0; poll < 10 && !page.IsClosed; poll++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await HasVisibleApplicationFormAsync(page) ||
                (await FindVisibleApplyControlsAsync(page)).Count > 0 ||
                await HasConfirmationAsync(page))
            {
                break;
            }
            await page.WaitForTimeoutAsync(500);
        }
    }

    private static async Task<List<ILocator>> FindVisibleAgreementControlsAsync(IPage page)
    {
        var controls = new List<ILocator>();
        foreach (var role in new[] { AriaRole.Button, AriaRole.Link })
        {
            var candidates = page.GetByRole(role, new() { NameRegex = AgreementButtonName });
            controls.AddRange(await GetVisibleLocatorsAsync(candidates));
        }

        if (controls.Count == 0)
        {
            var fallback = page.Locator(
                "button, a, [role='button'], [class*='btn' i]:not(svg):not(path), [class*='agree' i]:not(svg):not(path)");
            for (var i = 0; i < await fallback.CountAsync(); i++)
            {
                var item = fallback.Nth(i);
                try
                {
                    if (!await item.IsVisibleAsync() || !await item.IsEnabledAsync())
                    {
                        continue;
                    }
                    var text = await ReadControlTextAsync(item);
                    if (AgreementButtonName.IsMatch(text))
                    {
                        controls.Add(item);
                    }
                }
                catch (PlaywrightException)
                {
                }
            }
        }

        var filtered = new List<ILocator>();
        foreach (var control in controls)
        {
            try
            {
                if (!await control.IsEnabledAsync())
                {
                    continue;
                }
                var inChromeOrCookie = await control.EvaluateAsync<bool>(
                    "el => Boolean(el.closest('header, nav, footer, [class*=\"cookie\" i], [id*=\"cookie\" i], [aria-label*=\"cookie\" i]'))");
                if (!inChromeOrCookie)
                {
                    filtered.Add(control);
                }
            }
            catch (PlaywrightException)
            {
            }
        }

        return filtered;
    }

    private static async Task<bool> ScrollDownModalAndPageAsync(IPage page)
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
                    let scrolled = false;
                    const scrollables = Array.from(document.querySelectorAll('div, section, main, article, [role="dialog"], [aria-modal="true"]'))
                        .filter(el => {
                            const style = window.getComputedStyle(el);
                            const rect = el.getBoundingClientRect();
                            return style.display !== 'none' &&
                                style.visibility !== 'hidden' &&
                                rect.height > 120 &&
                                (style.overflowY === 'auto' || style.overflowY === 'scroll') &&
                                el.scrollHeight > el.clientHeight + 20;
                        });
                    for (const el of scrollables) {
                        const before = el.scrollTop;
                        el.scrollTop = el.scrollHeight;
                        if (el.scrollTop !== before) scrolled = true;
                    }
                    const beforeWin = window.scrollY;
                    window.scrollTo(0, document.body.scrollHeight);
                    if (window.scrollY !== beforeWin) scrolled = true;
                    return scrolled;
                }
                """);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<(bool Clicked, IPage Page)> TryScrollAndClickAgreementButtonAsync(
        IPage page,
        string projectRoot,
        string reasonMessage,
        CancellationToken cancellationToken)
    {
        var agreementControls = await FindVisibleAgreementControlsAsync(page);
        for (var scrollAttempt = 0; agreementControls.Count == 0 && scrollAttempt < 3; scrollAttempt++)
        {
            var didScroll = await ScrollDownModalAndPageAsync(page);
            if (!didScroll)
            {
                break;
            }
            Console.WriteLine("  Agreement button not visible yet; scrolled down to reveal it...");
            await page.WaitForTimeoutAsync(500);
            agreementControls = await FindVisibleAgreementControlsAsync(page);
        }

        if (agreementControls.Count == 0)
        {
            return (false, page);
        }

        await ScrollDownModalAndPageAsync(page);
        await page.WaitForTimeoutAsync(300);

        var clickedLabel = await ReadControlTextAsync(agreementControls[0]);
        Console.WriteLine($"  {reasonMessage}; clicking agreement button '{clickedLabel}'...");
        var pagesBefore = page.Context.Pages.ToHashSet();
        await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, agreementControls[0], "RemoteSource", projectRoot, cancellationToken);
        await page.WaitForTimeoutAsync(1500);
        var openedTab = page.Context.Pages.FirstOrDefault(p => !pagesBefore.Contains(p) && !p.IsClosed);
        if (openedTab is not null)
        {
            NoTimeoutPlaywright.Configure(openedTab);
            page = openedTab;
        }
        await WaitForExternalPageSettleAsync(page, cancellationToken);
        await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 3);
        return (true, page);
    }

    private static async Task<string?> FindVisibleEmbeddedAtsIframeUrlAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return null;
        }

        try
        {
            var srcs = await page.EvaluateAsync<string[]>(
                """
                () => Array.from(document.querySelectorAll('iframe[src]'))
                    .filter(el => {
                        const style = window.getComputedStyle(el);
                        const rect = el.getBoundingClientRect();
                        return style.display !== 'none' &&
                            style.visibility !== 'hidden' &&
                            rect.width >= 200 &&
                            rect.height >= 200;
                    })
                    .map(el => el.src || '')
                    .filter(Boolean)
                """);
            return srcs.FirstOrDefault(src => EmbeddedAtsIframeSrc.IsMatch(src));
        }
        catch (PlaywrightException)
        {
            return null;
        }
    }

    private static async Task<ApplicationOutcome> CompleteApplicationAsync(
        IPage page,
        JobListing listing,
        PersonalProfile? personalProfile,
        LocalModelAnswerClient? localModel,
        string resumeText,
        string? tailoredResumePdfPath,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        await WaitForExternalPageSettleAsync(page, cancellationToken);

        var applyNavigationAttempts = 0;
        var agreementAttempts = 0;
        var iframeRedirected = false;
        var lastNextStepSignature = "";
        var sameNextStepAttempts = 0;
        for (var step = 0; step < 20; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (page.IsClosed)
            {
                return ApplicationOutcome.NeedsManual;
            }

            await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 2);

            if (await HasConfirmationAsync(page))
            {
                return ApplicationOutcome.SubmittedConfirmed;
            }

            var hasFormInputs = await HasVisibleApplicationFormAsync(page);
            if (!hasFormInputs && applyNavigationAttempts < 3)
            {
                var applyControls = await FindVisibleApplyControlsAsync(page);
                if (applyControls.Count >= 1)
                {
                    applyNavigationAttempts++;
                    var clickedLabel = await ReadControlTextAsync(applyControls[0]);
                    Console.WriteLine(applyControls.Count == 1
                        ? $"  No application form visible yet on company site; clicking '{clickedLabel}'..."
                        : $"  No application form visible yet on company site ({applyControls.Count} Apply controls found); clicking '{clickedLabel}'...");
                    var pagesBefore = page.Context.Pages.ToHashSet();
                    await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, applyControls[0], "RemoteSource", projectRoot, cancellationToken);
                    await page.WaitForTimeoutAsync(1500);
                    var openedTab = page.Context.Pages.FirstOrDefault(p => !pagesBefore.Contains(p) && !p.IsClosed);
                    if (openedTab is not null)
                    {
                        NoTimeoutPlaywright.Configure(openedTab);
                        page = openedTab;
                        await WaitForExternalPageSettleAsync(page, cancellationToken);
                        Console.WriteLine($"  Company Apply button opened a new tab: {page.Url}");
                    }
                    else
                    {
                        await WaitForExternalPageSettleAsync(page, cancellationToken);
                    }
                    await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 3);
                    continue;
                }
            }

            if (!hasFormInputs && !iframeRedirected)
            {
                var embeddedAtsUrl = await FindVisibleEmbeddedAtsIframeUrlAsync(page);
                if (!string.IsNullOrWhiteSpace(embeddedAtsUrl))
                {
                    iframeRedirected = true;
                    Console.WriteLine($"  Detected embedded ATS application iframe; opening directly: {embeddedAtsUrl}");
                    await page.GotoAsync(embeddedAtsUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
                    await WaitForExternalPageSettleAsync(page, cancellationToken);
                    await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 3);
                    continue;
                }
            }

            if (!hasFormInputs && agreementAttempts < 3)
            {
                var (clickedAgreement, nextPage) = await TryScrollAndClickAgreementButtonAsync(
                    page,
                    projectRoot,
                    "No application fields visible yet",
                    cancellationToken);
                if (clickedAgreement)
                {
                    agreementAttempts++;
                    page = nextPage;
                    continue;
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
                    tailoredResumePdfPath);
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
                var hasAgreementQuestion = fillResult.UnansweredQuestions.Any(q =>
                    Regex.IsMatch(q, @"\b(?:agree|terms|conditions|privacy|consent|policy|acknowledge|disclaimer)\b", RegexOptions.IgnoreCase));
                if (agreementAttempts < 3 && (hasAgreementQuestion || (await FindVisibleAgreementControlsAsync(page)).Count > 0))
                {
                    var (clickedAgreement, nextPage) = await TryScrollAndClickAgreementButtonAsync(
                        page,
                        projectRoot,
                        "Terms/agreement modal detected while completing form",
                        cancellationToken);
                    if (clickedAgreement)
                    {
                        agreementAttempts++;
                        page = nextPage;
                        continue;
                    }
                }

                Console.Write("\a");
                Console.WriteLine();
                Console.WriteLine("===============================================================");
                Console.WriteLine($"[ACTION REQUIRED] UNANSWERED QUESTIONS FOR: {listing.DisplayName}");
                foreach (var question in fillResult.UnansweredQuestions)
                {
                    Console.WriteLine($"  * {question}");
                }
                Console.WriteLine("===============================================================");
                Console.WriteLine();

                await InteractiveBlockerResolver.WritePendingQuestionsAsync(projectRoot, "RemoteSource", listing.DisplayName, page.Url, fillResult.UnansweredQuestions);
                await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "RemoteSource", $"Unanswered questions for {listing.DisplayName}", fillResult.UnansweredQuestions);
                return ApplicationOutcome.NeedsManual;
            }

            if (await HasVisiblePasswordFieldAsync(page))
            {
                Console.WriteLine("A password field is visible; leaving the page for you instead of submitting.");
                return ApplicationOutcome.NeedsManual;
            }

            var submitButtons = await FindPrimarySubmitButtonsAsync(page);
            if (submitButtons.Count > 1)
            {
                Console.WriteLine($"Several submit controls ({submitButtons.Count}) are visible; leaving the form for you to choose.");
                await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "RemoteSource", $"Multiple submit controls ({submitButtons.Count}) for {listing.DisplayName}");
                return ApplicationOutcome.NeedsManual;
            }
            if (submitButtons.Count == 1)
            {
                Console.WriteLine($"Submitting the completed application for {listing.DisplayName}...");
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(
                    page,
                    submitButtons[0],
                    "RemoteSource",
                    projectRoot,
                    cancellationToken);

                for (var wait = 0; wait < 12; wait++)
                {
                    await page.WaitForTimeoutAsync(500);
                    if (await HasConfirmationAsync(page))
                    {
                        return ApplicationOutcome.SubmittedConfirmed;
                    }
                }
                return ApplicationOutcome.SubmittedUnconfirmed;
            }

            var nextButton = await FindPrimaryNextButtonAsync(page);
            if (nextButton is not null)
            {
                var nextLabel = await ReadControlTextAsync(nextButton);
                if (string.IsNullOrWhiteSpace(nextLabel))
                {
                    nextLabel = "Next";
                }

                var stepSignature = await GetApplicationStepSignatureAsync(page);
                if (!string.IsNullOrEmpty(stepSignature) &&
                    string.Equals(stepSignature, lastNextStepSignature, StringComparison.Ordinal))
                {
                    sameNextStepAttempts++;
                    if (sameNextStepAttempts >= 2)
                    {
                        Console.WriteLine($"  Application stayed on the same step after clicking '{nextLabel}' (likely a validation error or missing field); leaving tab open for review.");
                        await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "RemoteSource", $"Step did not advance after clicking '{nextLabel}' for {listing.DisplayName}");
                        return ApplicationOutcome.NeedsManual;
                    }
                }
                else
                {
                    sameNextStepAttempts = 0;
                    lastNextStepSignature = stepSignature;
                }

                Console.WriteLine($"  Clicking '{nextLabel}' to advance to the next application step...");
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(
                    page,
                    nextButton,
                    "RemoteSource",
                    projectRoot,
                    cancellationToken);

                await page.WaitForTimeoutAsync(500);
                for (var poll = 0; poll < 10 && !page.IsClosed; poll++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (await HasConfirmationAsync(page))
                    {
                        return ApplicationOutcome.SubmittedConfirmed;
                    }
                    var updatedSignature = await GetApplicationStepSignatureAsync(page);
                    if (!string.IsNullOrEmpty(updatedSignature) &&
                        !string.Equals(updatedSignature, stepSignature, StringComparison.Ordinal))
                    {
                        await page.WaitForTimeoutAsync(350);
                        break;
                    }
                    await page.WaitForTimeoutAsync(250);
                }
                continue;
            }

            if (fillResult.FilledCount == 0 && applyNavigationAttempts < 3)
            {
                var applyControls = await FindVisibleApplyControlsAsync(page);
                if (applyControls.Count >= 1)
                {
                    applyNavigationAttempts++;
                    var clickedLabel = await ReadControlTextAsync(applyControls[0]);
                    Console.WriteLine($"  Application form not found yet; clicking secondary Apply control '{clickedLabel}'...");
                    var pagesBefore = page.Context.Pages.ToHashSet();
                    await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, applyControls[0], "RemoteSource", projectRoot, cancellationToken);
                    await page.WaitForTimeoutAsync(1500);
                    var openedTab = page.Context.Pages.FirstOrDefault(p => !pagesBefore.Contains(p) && !p.IsClosed);
                    if (openedTab is not null)
                    {
                        NoTimeoutPlaywright.Configure(openedTab);
                        page = openedTab;
                    }
                    await WaitForExternalPageSettleAsync(page, cancellationToken);
                    await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 3);
                    continue;
                }
            }

            if (fillResult.FilledCount == 0 && !iframeRedirected)
            {
                var embeddedAtsUrl = await FindVisibleEmbeddedAtsIframeUrlAsync(page);
                if (!string.IsNullOrWhiteSpace(embeddedAtsUrl))
                {
                    iframeRedirected = true;
                    Console.WriteLine($"  Detected embedded ATS application iframe; opening directly: {embeddedAtsUrl}");
                    await page.GotoAsync(embeddedAtsUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
                    await WaitForExternalPageSettleAsync(page, cancellationToken);
                    await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 3);
                    continue;
                }
            }

            if (fillResult.FilledCount == 0 && agreementAttempts < 3)
            {
                var (clickedAgreement, nextPage) = await TryScrollAndClickAgreementButtonAsync(
                    page,
                    projectRoot,
                    "Application fields still not present",
                    cancellationToken);
                if (clickedAgreement)
                {
                    agreementAttempts++;
                    page = nextPage;
                    continue;
                }
            }

            return ApplicationOutcome.NeedsManual;
        }

        return ApplicationOutcome.NeedsManual;
    }

    private static async Task<List<ILocator>> FindPrimarySubmitButtonsAsync(IPage page)
    {
        // Prefer explicit Submit/Send/Finish buttons over generic "Apply" jump buttons (e.g., Greenhouse top "Apply" + bottom "Submit application").
        var preferred = await GetActionButtonsAsync(page, PreferredSubmitButtonName);
        if (preferred.Count == 1)
        {
            return preferred;
        }
        if (preferred.Count > 1)
        {
            var formSubmits = new List<ILocator>();
            foreach (var button in preferred)
            {
                try
                {
                    var isFormSubmit = await button.EvaluateAsync<bool>(
                        "el => Boolean(el.closest('form')) && ((el.getAttribute('type') || '').toLowerCase() === 'submit' || el.tagName === 'BUTTON')");
                    if (isFormSubmit)
                    {
                        formSubmits.Add(button);
                    }
                }
                catch (PlaywrightException)
                {
                }
            }
            if (formSubmits.Count == 1)
            {
                return formSubmits;
            }
            return preferred;
        }

        var fallback = await GetActionButtonsAsync(page, SubmitButtonName);
        if (fallback.Count > 0)
        {
            var inForm = new List<ILocator>();
            foreach (var button in fallback)
            {
                try
                {
                    var isInForm = await button.EvaluateAsync<bool>(
                        "el => Boolean(el.closest('form')) && ((el.getAttribute('type') || '').toLowerCase() === 'submit' || el.tagName === 'BUTTON')");
                    if (isInForm)
                    {
                        inForm.Add(button);
                    }
                }
                catch (PlaywrightException)
                {
                }
            }
            if (inForm.Count > 0)
            {
                return inForm;
            }

            // Do not mistake an out-of-form "Apply now" job-description CTA button for a final form submission button.
            var nonApplyFallback = new List<ILocator>();
            foreach (var button in fallback)
            {
                var text = await ReadControlTextAsync(button);
                if (!ApplyButtonName.IsMatch(text))
                {
                    nonApplyFallback.Add(button);
                }
            }
            return nonApplyFallback;
        }
        return fallback;
    }

    private static async Task<bool> HasVisibleApplicationFormAsync(IPage page)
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
                    const excludedContainer = 'header, nav, footer, [class*="cookie" i], [id*="cookie" i], [aria-label*="cookie" i], [class*="newsletter" i], [id*="newsletter" i], [class*="subscribe" i], [class*="search" i]';
                    const appFieldPattern = /first.?name|last.?name|full.?name|resume|cv\b|phone|linkedin|question_|screening|cover.?letter/i;
                    const fields = Array.from(document.querySelectorAll(
                        'form input:not([type="hidden"]):not([type="search"]):not([type="submit"]):not([type="button"]):not([type="reset"]), form textarea, form select, form [role="combobox"], [role="dialog"] input:not([type="hidden"]):not([type="search"]):not([type="submit"]):not([type="button"]):not([type="reset"]), [role="dialog"] textarea, [role="dialog"] select, [role="dialog"] [role="combobox"]'
                    ));
                    let visibleCount = 0;
                    for (const el of fields) {
                        if (el.closest(excludedContainer)) continue;
                        const style = window.getComputedStyle(el);
                        if (style.display === 'none' || style.visibility === 'hidden') continue;
                        const rect = el.getBoundingClientRect();
                        const type = (el.getAttribute('type') || '').toLowerCase();
                        if (type === 'file') return true;
                        if (rect.width <= 0 || rect.height <= 0) continue;
                        visibleCount++;
                        const hint = [
                            el.getAttribute('id') || '',
                            el.getAttribute('name') || '',
                            el.getAttribute('aria-label') || '',
                            el.getAttribute('placeholder') || ''
                        ].join(' ');
                        if (appFieldPattern.test(hint)) return true;
                    }
                    return visibleCount >= 2;
                }
                """);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<bool> HasVisiblePasswordFieldAsync(IPage page) =>
        (await GetVisibleLocatorsAsync(page.Locator("input[type='password']"))).Count > 0;

    private static async Task<bool> HasConfirmationAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }
        var body = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
        return ConfirmationText.IsMatch(body);
    }

    private static async Task<ILocator?> FindPrimaryNextButtonAsync(IPage page)
    {
        var candidates = await GetActionButtonsAsync(page, NextButtonName);
        var scored = await ScoreNextButtonCandidatesAsync(candidates);

        if (scored.Count == 0)
        {
            var links = await GetActionLinksAsync(page, NextButtonName);
            scored = await ScoreNextButtonCandidatesAsync(links);
        }

        if (scored.Count == 0)
        {
            var fallbackCandidates = new List<ILocator>();
            var fallbackLocator = page.Locator(
                "form button, form input[type='button'], form input[type='submit'], form a, form [role='button'], [role='dialog'] button, [role='dialog'] input[type='button'], [role='dialog'] input[type='submit'], [role='dialog'] a, [role='dialog'] [role='button']");
            var fallbackCount = await fallbackLocator.CountAsync();
            for (var i = 0; i < fallbackCount; i++)
            {
                var item = fallbackLocator.Nth(i);
                try
                {
                    if (!await item.IsVisibleAsync() || !await item.IsEnabledAsync())
                    {
                        continue;
                    }
                    var text = await ReadControlTextAsync(item);
                    if (NextButtonName.IsMatch(text))
                    {
                        fallbackCandidates.Add(item);
                    }
                }
                catch (PlaywrightException)
                {
                }
            }
            scored = await ScoreNextButtonCandidatesAsync(fallbackCandidates);
        }

        if (scored.Count == 0)
        {
            return null;
        }

        return scored.OrderByDescending(item => item.Score).First().Locator;
    }

    private static async Task<List<(ILocator Locator, int Score)>> ScoreNextButtonCandidatesAsync(List<ILocator> candidates)
    {
        var scored = new List<(ILocator Locator, int Score)>();
        foreach (var candidate in candidates)
        {
            try
            {
                var info = await candidate.EvaluateAsync<NextButtonCandidateInfo>(
                    """
                    el => {
                        const excluded = 'header, nav, footer, [class*="cookie" i], [id*="cookie" i], [aria-label*="cookie" i]';
                        if (el.closest(excluded)) return { usable: false, score: 0 };
                        if (el.closest('[aria-hidden="true"], [inert]')) return { usable: false, score: 0 };
                        const style = window.getComputedStyle(el);
                        const rect = el.getBoundingClientRect();
                        if (style.display === 'none' || style.visibility === 'hidden' || style.pointerEvents === 'none' || Number(style.opacity) === 0) {
                            return { usable: false, score: 0 };
                        }
                        if (rect.width <= 0 || rect.height <= 0) return { usable: false, score: 0 };

                        let score = 10;
                        const hash = (window.location.hash || '').replace(/^#/, '');
                        if (hash) {
                            const hashTarget = document.getElementById(hash);
                            if (hashTarget && hashTarget.contains(el)) score += 100;
                        }
                        if (el.closest('form, fieldset, [role="dialog"]')) score += 40;
                        const inViewport = rect.bottom > 0 && rect.top < window.innerHeight && rect.right > 0 && rect.left < window.innerWidth;
                        if (inViewport) score += 20;
                        if (el.tagName === 'BUTTON' || el.tagName === 'INPUT') score += 5;
                        return { usable: true, score };
                    }
                    """);
                if (info.Usable)
                {
                    scored.Add((candidate, info.Score));
                }
            }
            catch (PlaywrightException)
            {
            }
        }
        return scored;
    }

    private static async Task<List<ILocator>> GetActionLinksAsync(IPage page, Regex pattern)
    {
        var links = await GetVisibleLocatorsAsync(page.GetByRole(AriaRole.Link, new() { NameRegex = pattern }));
        var enabled = new List<ILocator>();
        foreach (var link in links)
        {
            try
            {
                if (await link.IsEnabledAsync())
                {
                    enabled.Add(link);
                }
            }
            catch (PlaywrightException)
            {
            }
        }
        return enabled;
    }

    private static async Task<string> GetApplicationStepSignatureAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return "";
        }

        try
        {
            return await page.EvaluateAsync<string>(
                """
                () => {
                    const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                    const hash = window.location.hash || '';
                    const url = window.location.origin + window.location.pathname + window.location.search + hash;
                    const fields = Array.from(document.querySelectorAll('form input:not([type="hidden"]), form textarea, form select, form [role="combobox"], [role="dialog"] input:not([type="hidden"]), [role="dialog"] textarea, [role="dialog"] select'))
                        .filter(el => {
                            const s = window.getComputedStyle(el);
                            const r = el.getBoundingClientRect();
                            if (s.display === 'none' || s.visibility === 'hidden') return false;
                            if (el.type === 'file') {
                                const container = el.closest('fieldset, section, form');
                                if (!container) return false;
                                const cr = container.getBoundingClientRect();
                                return cr.width > 0 && cr.height > 0;
                            }
                            return r.width > 0 && r.height > 0;
                        })
                        .slice(0, 12)
                        .map(el => `${el.tagName}:${el.type || ''}:${el.id || el.name || el.getAttribute('aria-label') || ''}`);
                    return `${url}|${fields.join(',')}`;
                }
                """);
        }
        catch (PlaywrightException)
        {
            return page.Url;
        }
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
        TimedOutWaitingForInput
    }

    private sealed record JobListing(string Key, string Url, string Title, string Company, string RemoteLabel, bool AlreadyApplied, string CardText = "")
    {
        public string DisplayName => string.IsNullOrWhiteSpace(Company) ? Title : $"{Title} ({Company})";
    }

    private sealed class NextButtonCandidateInfo
    {
        [JsonPropertyName("usable")]
        public bool Usable { get; set; }

        [JsonPropertyName("score")]
        public int Score { get; set; }
    }

    private sealed class ListingProbe
    {
        [JsonPropertyName("href")]
        public string Href { get; set; } = "";

        [JsonPropertyName("text")]
        public string Text { get; set; } = "";

        [JsonPropertyName("company")]
        public string Company { get; set; } = "";

        [JsonPropertyName("remoteLabel")]
        public string RemoteLabel { get; set; } = "";

        [JsonPropertyName("cardText")]
        public string CardText { get; set; } = "";

        [JsonPropertyName("target")]
        public string Target { get; set; } = "";
    }
}
