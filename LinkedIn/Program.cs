using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

internal static class Program
{
    private const string SearchUrl =
        "https://www.linkedin.com/jobs/search-results/?currentJobId=4489288400&keywords=senior%20software%20engineer%20cloud%2C%20remote&origin=PREFERENCES_LANDING&referralSearchId=lfADMfcl%2F86A9Rd4DbZuog%3D%3D&geoId=100939624&f_TPR=r604800";
    private const string MouseIdleTrackingScript =
        """
        (() => {
            const key = '__linkedinJobSearchMouseIdle';
            if (window[key]) {
                window[key].reset();
                return window[key].documentId;
            }
            let lastMovement = performance.now();
            const onMouseMove = () => { lastMovement = performance.now(); };
            window.addEventListener('mousemove', onMouseMove, { capture: true, passive: true });
            const state = {
                documentId: performance.timeOrigin,
                reset() { lastMovement = performance.now(); },
                get inactivityMs() { return performance.now() - lastMovement; }
            };
            window[key] = state;
            return state.documentId;
        })();
        """;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Regex DatePattern = new(
        @"\b(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:tember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)\s+\d{1,2},?\s+\d{4}\b|\b\d{1,2}/\d{1,2}/\d{2,4}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SkippedApplicationUrl = new(@"talenthop|bestjobtool", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ResidenceQuestion = new(@"city\s*,\s*state\s+and\s+zip[\s\S]*currently residing", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static bool IsDiagnosticRun => string.Equals(
        Environment.GetEnvironmentVariable("LINKEDIN_JOB_SEARCH_DIAGNOSTIC"),
        "1",
        StringComparison.Ordinal);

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
            "LinkedInJobSearch");
        var profileDirectory = Path.Combine(dataDirectory, "PlaywrightProfile");
        var appliedJobsPath = Path.Combine(dataDirectory, "applied-jobs.json");
        var uncertainJobsPath = Path.Combine(dataDirectory, "uncertain-jobs.json");
        var confirmedAnswersPath = Path.Combine(dataDirectory, "confirmed-answers.json");
        var questionAnswersPath = Path.Combine(dataDirectory, "question-answers.json");
        var projectRoot = ResumePaths.FindProjectRoot(
            AppContext.BaseDirectory,
            Environment.CurrentDirectory);
        var personalProfilePath = PersonalProfile.FindPath(projectRoot, Environment.CurrentDirectory);
        var repositoryRoot = Path.GetDirectoryName(personalProfilePath) ?? projectRoot;
        using var logTee = ConsoleLogTee.Attach(repositoryRoot, "LinkedIn");
        var personalProfile = await PersonalProfile.LoadAsync(personalProfilePath);
        var residenceCityStateZip = personalProfile?.Residence;
        var resumeTextPath = ResumePaths.GetResumePath(projectRoot);
        var resumeAnswersPath = Path.Combine(dataDirectory, "resume-answers.json");
        Directory.CreateDirectory(profileDirectory);

        var appliedJobs = await LoadListingIdsAsync(appliedJobsPath);
        var uncertainJobs = await LoadListingIdsAsync(uncertainJobsPath);
        var legacyStatePath = Path.Combine(projectRoot, ".linkedin-application-state.json");
        var importedAppliedIds = await LoadLegacyAppliedJobIdsAsync(legacyStatePath);
        var importedCount = importedAppliedIds.Count(id => appliedJobs.Add(id));
        await SaveListingIdsAsync(appliedJobsPath, appliedJobs);
        Console.WriteLine(
            $"Applied job IDs are tracked in: {appliedJobsPath} ({appliedJobs.Count} recorded; " +
            $"imported {importedCount} from the previous application history).");
        var confirmedAnswers = await ConfirmedAnswerStore.LoadAsync(confirmedAnswersPath);
        var questionAnswers = await QuestionAnswerStore.LoadAsync(questionAnswersPath);
        foreach (var confirmedAnswer in confirmedAnswers.Entries)
        {
            if (!questionAnswers.ContainsExactQuestion(confirmedAnswer.Question))
            {
                await questionAnswers.AddAndSaveAsync(
                    questionAnswersPath,
                    confirmedAnswer.Question,
                    confirmedAnswer.Answer);
            }
        }
        Console.WriteLine($"Exact question/answer key-value pairs: {questionAnswersPath} ({questionAnswers.Count} saved).");
        var resumeAnswers = await ResumeAnswerStore.LoadAsync(resumeAnswersPath);
        var resumeText = File.Exists(resumeTextPath)
            ? await File.ReadAllTextAsync(resumeTextPath)
            : "";
        if (string.IsNullOrWhiteSpace(resumeText))
        {
            Console.WriteLine($"Optional repository-root resume for excerpt suggestions: {resumeTextPath}");
        }
        Console.WriteLine($"Optional local resume-based answers: {resumeAnswersPath}");

        LocalModelAnswerClient? localModel = null;
        var localModelAvailable = false;
        var localModelConfiguration = LocalModelConfiguration.FromEnvironment();
        if (localModelConfiguration is null)
        {
            Console.WriteLine(
                "Local AI form drafts are disabled: no local model is configured. " +
                "Set LINKEDIN_JOB_SEARCH_LOCAL_MODEL_URL and LINKEDIN_JOB_SEARCH_LOCAL_MODEL to enable them.");
        }
        else
        {
            localModel = new LocalModelAnswerClient(localModelConfiguration);
            try
            {
                localModelAvailable = await localModel.IsAvailableAsync(cancellation.Token);
                Console.WriteLine(localModelAvailable
                    ? $"Local AI form drafts are available using model '{localModelConfiguration.Model}'."
                    : "The configured local model endpoint is unavailable; AI drafts are disabled for this run.");
            }
            catch (HttpRequestException)
            {
                Console.WriteLine("The configured local model endpoint is unavailable; AI drafts are disabled for this run.");
            }
            catch (TaskCanceledException) when (!cancellation.IsCancellationRequested)
            {
                Console.WriteLine("The local model availability check timed out; AI drafts are disabled for this run.");
            }
        }
        using var localModelLifetime = localModel;

        IPlaywright? playwright = null;
        IBrowserContext? context = null;
        ResumeTailorService? resumeTailor = null;
        TaskCompletionSource? browserClosed = null;
        IPage? activePage = null;
        var keepOpenReason = "LinkedIn runner finished.";

        try
        {
            playwright = await Playwright.CreateAsync();
            resumeTailor = await ResumeTailorService.CreateAsync(repositoryRoot, personalProfile, playwright);
            context = await playwright.Chromium.LaunchPersistentContextAsync(
                profileDirectory,
                new BrowserTypeLaunchPersistentContextOptions { Headless = false, Timeout = 0 });
            NoTimeoutPlaywright.Configure(context);
            browserClosed = NoTimeoutPlaywright.TrackBrowserClose(context);

            var page = context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
            NoTimeoutPlaywright.Configure(page);
            activePage = page;
            await page.AddInitScriptAsync(MouseIdleTrackingScript);
            await page.EvaluateAsync(MouseIdleTrackingScript);
            await page.GotoAsync(SearchUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });

            var seenListings = new HashSet<string>(StringComparer.Ordinal);
            Console.WriteLine("A persistent Chromium window is open. Sign in to LinkedIn there if needed.");
            await WaitForLinkedInReadyAsync(page, repositoryRoot, cancellation.Token);

            while (!cancellation.IsCancellationRequested)
            {
                await ProcessListingsAsync(
                    page,
                    repositoryRoot,
                    appliedJobs,
                    appliedJobsPath,
                    uncertainJobs,
                    uncertainJobsPath,
                    confirmedAnswers,
                    confirmedAnswersPath,
                    questionAnswers,
                    questionAnswersPath,
                    resumeAnswers,
                    resumeText,
                    residenceCityStateZip,
                    personalProfile,
                    localModelAvailable ? localModel : null,
                    resumeTailor,
                    seenListings,
                    cancellation.Token);

                if (page.IsClosed)
                {
                    keepOpenReason = "The LinkedIn browser window was closed. Scan finished.";
                    Console.WriteLine(keepOpenReason);
                    break;
                }

                if (Console.IsInputRedirected)
                {
                    keepOpenReason = "LinkedIn finished scanning the current batch (non-interactive console).";
                    Console.WriteLine(keepOpenReason);
                    break;
                }

                Console.WriteLine();
                Console.WriteLine("Finished scanning the listings currently loaded in LinkedIn.");
                Console.WriteLine("The browser is still open and signed in. Load more results or adjust the search there,");
                Console.WriteLine("then press Enter to scan again, or type Q and press Enter to exit.");
                var input = Console.ReadLine();
                var action = ScanCompletion.ParseAction(input);
                if (action == ScanCompletionAction.Exit)
                {
                    break;
                }
                if (action == ScanCompletionAction.Invalid)
                {
                    Console.WriteLine("Enter only Enter (scan again) or Q (exit).");
                }
            }
            return 0;
        }
        catch (OperationCanceledException)
        {
            keepOpenReason = "Run cancelled. No further form or listing actions will be taken.";
            Console.WriteLine(keepOpenReason);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("LinkedIn runner failed with an exception:");
            Console.Error.WriteLine(ex.ToString());
            await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(activePage, repositoryRoot, "LinkedIn", $"Unhandled exception: {ex.Message}");
            keepOpenReason = "LinkedIn runner stopped after an error.";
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
        }
    }

    private static async Task<bool> WaitForMouseIdleAsync(
        IPage page,
        TimeSpan idleDuration,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (page.IsClosed)
        {
            return false;
        }

        var startingUrl = page.Url;
        double startingDocumentId;
        try
        {
            // Start a fresh idle window when the question page is detected, not when
            // the browser document was first loaded.
            startingDocumentId = await page.EvaluateAsync<double>(MouseIdleTrackingScript);
        }
        catch (PlaywrightException ex)
        {
            if (!page.IsClosed && page.Url == startingUrl)
            {
                Console.Error.WriteLine($"Could not start the mouse-idle wait: {ex.Message}");
            }
            return false;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (page.IsClosed || page.Url != startingUrl)
            {
                return false;
            }

            double[] idleState;
            try
            {
                idleState = await page.EvaluateAsync<double[]>(
                    """
                    () => {
                        const state = window.__linkedinJobSearchMouseIdle;
                        return state
                            ? [state.documentId, state.inactivityMs]
                            : [-1, -1];
                    }
                    """);
            }
            catch (PlaywrightException ex)
            {
                if (!page.IsClosed && page.Url == startingUrl)
                {
                    Console.Error.WriteLine($"Could not monitor mouse inactivity: {ex.Message}");
                }
                return false;
            }

            if (idleState.Length != 2 || idleState[0] != startingDocumentId || idleState[1] < 0)
            {
                return false;
            }
            var inactivity = TimeSpan.FromMilliseconds(idleState[1]);
            if (ManualAnswerWindow.HasBeenIdleFor(inactivity, idleDuration))
            {
                return true;
            }

            var remaining = idleDuration - inactivity;
            await Task.Delay(
                remaining < ManualAnswerWindow.PollInterval
                    ? remaining
                    : ManualAnswerWindow.PollInterval,
                cancellationToken);
        }
    }

    private static bool IsLinkedInSignInUrl(string url) =>
        url.Contains("/login", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/uas/login", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/checkpoint", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/authwall", StringComparison.OrdinalIgnoreCase);

    private static async Task WaitForLinkedInReadyAsync(IPage page, string projectRoot, CancellationToken cancellationToken)
    {
        var lastReminder = DateTimeOffset.UtcNow;
        var dumpedSignIn = false;
        while (!page.IsClosed && IsLinkedInSignInUrl(page.Url))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow - lastReminder > TimeSpan.FromSeconds(20))
            {
                lastReminder = DateTimeOffset.UtcNow;
                Console.WriteLine($"Waiting for LinkedIn sign-in in Chromium (no timeout). Current page: {page.Url}");
                if (!dumpedSignIn)
                {
                    dumpedSignIn = true;
                    await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "LinkedIn", "Waiting for LinkedIn sign-in");
                }
            }
            await page.WaitForTimeoutAsync(1000);
        }

        if (page.IsClosed)
        {
            return;
        }

        if (!page.Url.Contains("/jobs/", StringComparison.OrdinalIgnoreCase))
        {
            await page.GotoAsync(SearchUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
        }

        var started = DateTimeOffset.UtcNow;
        while (!page.IsClosed && DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(15))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var listings = await ReadVisibleJobListingsAsync(page);
            if (listings.Count > 0)
            {
                Console.WriteLine($"LinkedIn job search results ready ({listings.Count} visible card(s)); starting scan automatically.");
                return;
            }
            await page.WaitForTimeoutAsync(500);
        }

        await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "LinkedIn", "LinkedIn search cards not yet visible after initial load");
    }

    private static async Task ProcessListingsAsync(
        IPage page,
        string projectRoot,
        HashSet<string> appliedJobs,
        string appliedJobsPath,
        HashSet<string> uncertainJobs,
        string uncertainJobsPath,
        ConfirmedAnswerStore confirmedAnswers,
        string confirmedAnswersPath,
        QuestionAnswerStore questionAnswers,
        string questionAnswersPath,
        ResumeAnswerStore resumeAnswers,
        string resumeText,
        string? residenceCityStateZip,
        PersonalProfile? personalProfile,
        LocalModelAnswerClient? localModel,
        ResumeTailorService? resumeTailor,
        HashSet<string> seenThisRun,
        CancellationToken cancellationToken)
    {
        var stagnantRounds = 0;
        var reportedMissingListings = false;
        var seenJobIdsThisRun = new HashSet<string>(StringComparer.Ordinal);

        while (stagnantRounds < 3)
        {
            var listings = await ReadVisibleJobListingsAsync(page);
            var newListings = listings.Where(listing => seenThisRun.Add(listing.Identity)).ToList();
            if (listings.Count == 0 && !reportedMissingListings)
            {
                var candidateCount = await page.Locator(JobListingDiscovery.CardSelector).CountAsync();
                var jobLinkCount = await page.Locator("a[href*='/jobs/view/']").CountAsync();
                var currentDetailsJobId = JobListingDiscovery.ExtractCurrentJobId(page.Url);
                Console.WriteLine(
                    $"No visible left-pane listing cards were recognized " +
                    $"(candidate elements: {candidateCount}; left-pane cards: {listings.Count}; " +
                    $"job-view links: {jobLinkCount}; current details job ID: {currentDetailsJobId ?? "none"}). " +
                    "The current details job ID is not treated as a result-card ID. " +
                    "Confirm the result list is visible and try scanning again.");
                reportedMissingListings = true;
            }

            foreach (var listing in newListings)
            {
                var jobId = listing.JobId;
                var card = listing.Card;
                var cardText = await card.InnerTextAsync();
                var title = FirstNonEmptyLine(cardText);
                if (ContainsAppliedMarker(cardText))
                {
                    if (jobId is not null)
                    {
                        appliedJobs.Add(jobId);
                        await SaveListingIdsAsync(appliedJobsPath, appliedJobs);
                    }
                    Console.WriteLine($"Skipping listing marked as already applied: {title} ({jobId ?? "ID unavailable"})");
                    continue;
                }

                if (jobId is not null && appliedJobs.Contains(jobId))
                {
                    Console.WriteLine($"Skipping already-applied listing: {title} ({jobId})");
                    continue;
                }
                if (jobId is not null && uncertainJobs.Contains(jobId))
                {
                    Console.WriteLine($"Skipping listing with an unconfirmed prior submission: {title} ({jobId})");
                    continue;
                }
                if (SkippedApplicationUrl.IsMatch(cardText))
                {
                    Console.WriteLine($"Skipping excluded employer/listing: {title} ({jobId ?? "ID pending"})");
                    continue;
                }
                if (ChromeExtensionJobExclusion.ShouldSkipForChromeExtension(projectRoot, externalUrl: null, title, cardText, out var extCardSkipReason))
                {
                    Console.WriteLine($"Skipping listing handled by Chrome Extension ({extCardSkipReason}): {title} ({jobId ?? "ID pending"})");
                    continue;
                }

                await DismissStaleLinkedInDialogsAsync(page);
                if (!page.Url.Contains("/jobs/search", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"  LinkedIn navigated away from search results ({page.Url}); restoring search URL.");
                    await page.GotoAsync(SearchUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                    await page.WaitForTimeoutAsync(800);
                    break;
                }

                var previousDetailsJobId = JobListingDiscovery.ExtractCurrentJobId(page.Url);
                Console.WriteLine(
                    $"Selecting left-pane listing: {title} " +
                    $"({jobId ?? "ID pending selection"}; current details ID before selection: {previousDetailsJobId ?? "none"}).");
                await NoTimeoutPlaywright.SafeScrollIntoViewAsync(card);
                var jobLink = card.Locator("a[href*='/jobs/view/']").First;
                if (await jobLink.CountAsync() > 0 && await jobLink.IsVisibleAsync())
                {
                    await jobLink.ClickAsync(new LocatorClickOptions { Force = true });
                }
                else
                {
                    await card.ClickAsync(new LocatorClickOptions { Force = true });
                }
                for (var detailWait = 0; detailWait < 10; detailWait++)
                {
                    await page.WaitForTimeoutAsync(300);
                    var updatedDetailsId = JobListingDiscovery.ExtractCurrentJobId(page.Url);
                    if (updatedDetailsId is not null && updatedDetailsId != previousDetailsJobId)
                    {
                        break;
                    }
                }
                var updatedDetailsJobId = JobListingDiscovery.ExtractCurrentJobId(page.Url);
                if (jobId is null && updatedDetailsJobId is not null && updatedDetailsJobId == previousDetailsJobId)
                {
                    Console.WriteLine($"  Details pane stayed on previous job ID ({previousDetailsJobId}); skipping to avoid reprocessing it.");
                    continue;
                }
                jobId ??= updatedDetailsJobId;
                if (jobId is null)
                {
                    Console.WriteLine(
                        $"  The listing was selected, but no job ID could be verified from its card or updated details URL ({page.Url}); " +
                        "skipping application controls to avoid processing the wrong listing.");
                    continue;
                }
                if (!seenJobIdsThisRun.Add(jobId))
                {
                    Console.WriteLine($"  Selected listing was already processed earlier in this run ({jobId}); skipping duplicate.");
                    continue;
                }
                // Wait briefly for LinkedIn's right-hand details pane to re-render the newly selected listing.
                var normalizedTitlePrefix = Regex.Replace(title, @"\(Verified job\)", "", RegexOptions.IgnoreCase).Trim();
                if (normalizedTitlePrefix.Length > 24)
                {
                    normalizedTitlePrefix = normalizedTitlePrefix[..24].Trim();
                }
                for (var renderWait = 0; renderWait < 8; renderWait++)
                {
                    await page.WaitForTimeoutAsync(250);
                    if (string.IsNullOrWhiteSpace(normalizedTitlePrefix))
                    {
                        break;
                    }
                    var rightPaneMatches = await page.EvaluateAsync<bool>(
                        """
                        prefix => {
                            const needle = (prefix || '').toLowerCase();
                            if (!needle) return true;
                            const headings = Array.from(document.querySelectorAll('h1, h2, [class*="job-title" i], [class*="top-card" i]'));
                            return headings.some(el => {
                                const rect = el.getBoundingClientRect();
                                return rect.width > 0 && rect.height > 0 && rect.left >= window.innerWidth * 0.35 &&
                                    (el.innerText || '').toLowerCase().includes(needle);
                            });
                        }
                        """,
                        normalizedTitlePrefix);
                    if (rightPaneMatches)
                    {
                        break;
                    }
                }
                if (appliedJobs.Contains(jobId))
                {
                    Console.WriteLine($"  Selected listing is already recorded as applied ({jobId}); skipping.");
                    continue;
                }
                if (uncertainJobs.Contains(jobId))
                {
                    Console.WriteLine($"  Selected listing has an unconfirmed prior submission ({jobId}); skipping.");
                    continue;
                }

                var easyApplyButtons = await GetVisibleButtonsAsync(
                    page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex(@"^\s*Easy Apply\b", RegexOptions.IgnoreCase) }));
                if (easyApplyButtons.Count > 1)
                {
                    Console.WriteLine("  Multiple Easy Apply buttons are visible; moving on rather than guessing.");
                    continue;
                }

                var externalApplyLinks = easyApplyButtons.Count == 1
                    ? []
                    : await GetVisibleExternalApplyLinksAsync(page);
                var applyButtons = easyApplyButtons.Count == 1 || externalApplyLinks.Count == 1
                    ? []
                    : await GetVisibleButtonsAsync(
                        page.GetByRole(AriaRole.Button, new() { Name = "Apply", Exact = true }));
                var buttonKind = ApplyButtonHandling.Select(
                    easyApplyButtons.Count,
                    externalApplyLinks.Count,
                    applyButtons.Count);

                if (buttonKind == ApplyButtonKind.None)
                {
                    if (externalApplyLinks.Count > 1)
                    {
                        Console.WriteLine("  Multiple external Apply links are visible; moving on rather than guessing.");
                    }
                    else
                    {
                        Console.WriteLine("  No unique supported Apply button or external Apply link; moving on.");
                    }
                    continue;
                }

                TailoredResumeArtifact? tailoredResume = null;
                async Task<TailoredResumeArtifact?> EnsureTailoredResumeAsync()
                {
                    if (tailoredResume is not null || resumeTailor is null)
                    {
                        return tailoredResume;
                    }
                    var (jdText, company) = await JobDescriptionExtractor.ExtractFromPageAsync(page, "LinkedIn", title);
                    tailoredResume = await resumeTailor.TailorForJobAsync(
                        new JobTailoringContext("LinkedIn", title, company, page.Url, jdText),
                        cancellationToken);
                    return tailoredResume;
                }

                if (buttonKind == ApplyButtonKind.ExternalApplyLink)
                {
                    if (ShouldSkipApplicationUrl(externalApplyLinks[0].Destination.AbsoluteUri))
                    {
                        Console.WriteLine($"  Skipping excluded/Chrome Extension application URL: {externalApplyLinks[0].Destination}");
                        continue;
                    }
                    if (ChromeExtensionJobExclusion.ShouldSkipForChromeExtension(projectRoot, externalApplyLinks[0].Destination.AbsoluteUri, title, cardText, out var extLinkSkipReason))
                    {
                        Console.WriteLine($"  Skipping job handled by Chrome Extension ({extLinkSkipReason}): {externalApplyLinks[0].Destination}");
                        continue;
                    }
                    var (jdText, company) = resumeTailor is null
                        ? ("", "")
                        : await JobDescriptionExtractor.ExtractFromPageAsync(page, "LinkedIn", title);
                    if (!await OpenExternalApplyAndPauseAsync(
                            page,
                            projectRoot,
                            externalApplyLinks[0].Destination,
                            title,
                            jobId,
                            appliedJobs,
                            appliedJobsPath,
                            resumeText,
                            residenceCityStateZip,
                            personalProfile,
                            localModel,
                            cancellationToken,
                            resumeTailor,
                            company,
                            jdText))
                    {
                        return;
                    }
                    continue;
                }

                var applyButton = buttonKind == ApplyButtonKind.EasyApply
                    ? easyApplyButtons[0]
                    : applyButtons[0];
                var pageUriBeforeApply = new Uri(page.Url);
                if (buttonKind == ApplyButtonKind.Apply &&
                    ApplyButtonHandling.IsExternalDestination(
                        pageUriBeforeApply,
                        await applyButton.GetAttributeAsync("href")))
                {
                    var destination = ApplyButtonHandling.ResolveDestination(
                        pageUriBeforeApply,
                        await applyButton.GetAttributeAsync("href"));
                    if (destination is not null && ShouldSkipApplicationUrl(destination.AbsoluteUri))
                    {
                        Console.WriteLine($"  Skipping excluded/Chrome Extension application URL: {destination}");
                        continue;
                    }
                    if (destination is not null &&
                        ChromeExtensionJobExclusion.ShouldSkipForChromeExtension(projectRoot, destination.AbsoluteUri, title, cardText, out var extBtnSkipReason))
                    {
                        Console.WriteLine($"  Skipping job handled by Chrome Extension ({extBtnSkipReason}): {destination}");
                        continue;
                    }
                    var (jdText, company) = destination is not null && resumeTailor is not null
                        ? await JobDescriptionExtractor.ExtractFromPageAsync(page, "LinkedIn", title)
                        : ("", "");
                    if (destination is null ||
                        !await OpenExternalApplyAndPauseAsync(
                            page,
                            projectRoot,
                            destination,
                            title,
                            jobId,
                            appliedJobs,
                            appliedJobsPath,
                            resumeText,
                            residenceCityStateZip,
                            personalProfile,
                            localModel,
                            cancellationToken,
                            resumeTailor,
                            company,
                            jdText))
                    {
                        return;
                    }
                    continue;
                }

                await EnsureTailoredResumeAsync();
                var easyApplyResumeText = tailoredResume?.MarkdownText ?? resumeText;

                var pagesBeforeApply = page.Context.Pages.ToHashSet();
                await applyButton.ClickAsync();
                await page.WaitForTimeoutAsync(500);
                var openedPages = page.Context.Pages.Where(openedPage => !pagesBeforeApply.Contains(openedPage)).ToList();
                if (openedPages.Count > 0)
                {
                    foreach (var openedPage in openedPages)
                    {
                        await openedPage.CloseAsync();
                    }
                    Console.WriteLine("  Apply opened a separate page; closed it and skipped this unsupported flow.");
                    continue;
                }

                if (buttonKind == ApplyButtonKind.Apply &&
                    ApplyButtonHandling.IsExternalDestination(pageUriBeforeApply, page.Url))
                {
                    if (ShouldSkipApplicationUrl(page.Url))
                    {
                        Console.WriteLine($"  Skipping excluded application URL: {page.Url}");
                        try
                        {
                            await page.GoBackAsync(new PageGoBackOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
                        }
                        catch (PlaywrightException)
                        {
                            Console.WriteLine("  Could not return to LinkedIn after skipping the external URL; stopping this run.");
                            return;
                        }
                        continue;
                    }
                    Console.WriteLine("  Apply navigated to an external site; stopping without interacting with it.");
                    return;
                }

                var result = await CompleteEasyApplyAsync(
                    page,
                    title,
                    confirmedAnswers,
                    confirmedAnswersPath,
                    questionAnswers,
                    questionAnswersPath,
                    resumeAnswers,
                    easyApplyResumeText,
                    residenceCityStateZip,
                    personalProfile,
                    localModel,
                    cancellationToken,
                    tailoredResume?.PdfPath);

                if (buttonKind == ApplyButtonKind.Apply &&
                    result == ApplyResult.UnsupportedDialog &&
                    new Uri(page.Url) != pageUriBeforeApply)
                {
                    Console.WriteLine("  Apply opened an unsupported on-site flow; stopping without interacting with it.");
                    return;
                }

                if (result == ApplyResult.WaitInterrupted)
                {
                    Console.WriteLine("  Browser page changed or closed during the idle wait; stopping this run safely.");
                    return;
                }
                if (result == ApplyResult.ManualReviewPending)
                {
                    uncertainJobs.Add(jobId);
                    await SaveListingIdsAsync(uncertainJobsPath, uncertainJobs);
                    Console.WriteLine("  Submission is unconfirmed; recorded this listing to prevent applying again on a rerun.");
                    Console.WriteLine("  Manual application review is still pending; stopping without moving to another listing.");
                    return;
                }

                if (result == ApplyResult.Submitted)
                {
                    appliedJobs.Add(jobId);
                    await SaveListingIdsAsync(appliedJobsPath, appliedJobs);
                    Console.WriteLine("  Application submission was confirmed.");
                }
                else
                {
                    if (result == ApplyResult.UnconfirmedSubmission)
                    {
                        uncertainJobs.Add(jobId);
                        await SaveListingIdsAsync(uncertainJobsPath, uncertainJobs);
                    }
                    if (result == ApplyResult.UnsupportedDialog)
                    {
                        await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(
                            page,
                            projectRoot,
                            "LinkedIn",
                            $"UnsupportedDialog for {title} ({jobId}) on {page.Url}");
                        await DismissStaleLinkedInDialogsAsync(page);
                    }
                    Console.WriteLine($"  {result}; moving on without guessing or retrying (url: {page.Url}).");
                }
            }

            var hasUnseenListings = (await ReadVisibleJobListingsAsync(page))
                .Any(listing => !seenThisRun.Contains(listing.Identity));
            if (hasUnseenListings)
            {
                stagnantRounds = 0;
                continue;
            }

            Console.WriteLine("No unprocessed visible listings remain; scrolling the LinkedIn results pane for more.");
            var didScroll = await ScrollResultsAsync(page);
            await page.WaitForTimeoutAsync(900);
            hasUnseenListings = (await ReadVisibleJobListingsAsync(page))
                .Any(listing => !seenThisRun.Contains(listing.Identity));
            if (!didScroll && !hasUnseenListings)
            {
                if (await AdvanceResultsPageAsync(page, cancellationToken))
                {
                    stagnantRounds = 0;
                    continue;
                }
                Console.WriteLine("  The left results pane did not move and no next page advanced; checking again for newly loaded listings.");
            }
            stagnantRounds = didScroll || hasUnseenListings ? 0 : stagnantRounds + 1;
        }
    }

    private static async Task<List<JobListing>> ReadVisibleJobListingsAsync(IPage page)
    {
        var cards = page.Locator(JobListingDiscovery.CardSelector);
        var count = await cards.CountAsync();
        var listings = new List<JobListing>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var viewportWidth = await page.EvaluateAsync<double>("() => window.innerWidth");
        var viewportHeight = await page.EvaluateAsync<double>("() => window.innerHeight");

        for (var index = 0; index < count; index++)
        {
            var card = cards.Nth(index);
            if (!await card.IsVisibleAsync())
            {
                continue;
            }

            var bounds = await card.BoundingBoxAsync();
            if (bounds is null)
            {
                continue;
            }

            var links = card.Locator("a[href*='/jobs/view/']");
            var hrefs = new List<string?>();
            for (var linkIndex = 0; linkIndex < await links.CountAsync(); linkIndex++)
            {
                hrefs.Add(await links.Nth(linkIndex).GetAttributeAsync("href"));
            }

            var id = JobListingDiscovery.ExtractJobId(
                await card.GetAttributeAsync("data-job-id"),
                await card.GetAttributeAsync("data-occludable-job-id"),
                hrefs);
            var text = await card.InnerTextAsync();
            if (!JobListingDiscovery.IsLeftPaneCandidate(
                    bounds.X,
                    bounds.Y,
                    bounds.Width,
                    bounds.Height,
                    viewportWidth,
                    viewportHeight,
                    text))
            {
                continue;
            }

            var identity = JobListingDiscovery.CreateIdentity(id, text);
            if (ids.Add(identity))
            {
                listings.Add(new JobListing(identity, id, card));
            }
        }

        return listings;
    }

    private sealed record JobListing(string Identity, string? JobId, ILocator Card);

    private static async Task<List<ILocator>> GetVisibleButtonsAsync(ILocator buttons)
    {
        var visibleButtons = new List<ILocator>();
        for (var index = 0; index < await buttons.CountAsync(); index++)
        {
            var button = buttons.Nth(index);
            if (await button.IsVisibleAsync())
            {
                visibleButtons.Add(button);
            }
        }

        return visibleButtons;
    }

    private sealed class ExternalLinkProbe
    {
        public string Href { get; set; } = "";
        public string[] SpanTexts { get; set; } = [];
    }

    private static async Task<List<ExternalApplyLink>> GetVisibleExternalApplyLinksAsync(IPage page)
    {
        var matches = new List<ExternalApplyLink>();
        var currentPage = new Uri(page.Url);
        var probes = await page.EvaluateAsync<ExternalLinkProbe[]>(
            """
            () => {
                const isVisible = el => {
                    if (!el) return false;
                    const s = window.getComputedStyle(el);
                    if (s.display === "none" || s.visibility === "hidden") return false;
                    const r = el.getBoundingClientRect();
                    return r.width > 0 && r.height > 0;
                };
                return Array.from(document.querySelectorAll("a[href]"))
                    .filter(isVisible)
                    .map(link => ({
                        href: link.getAttribute("href") || "",
                        spanTexts: Array.from(link.querySelectorAll("span"))
                            .filter(isVisible)
                            .map(sp => (sp.innerText || "").trim())
                            .filter(Boolean)
                    }))
                    .filter(item => item.href.length > 0 && item.spanTexts.length > 0);
            }
            """);

        foreach (var probe in probes)
        {
            var applySpanText = probe.SpanTexts.FirstOrDefault(ApplyButtonHandling.IsApplySpanText) ?? "";
            if (!ApplyButtonHandling.IsExternalApplyLink(currentPage, applySpanText, probe.Href))
            {
                continue;
            }

            var destination = ApplyButtonHandling.ResolveDestination(currentPage, probe.Href);
            if (destination is not null)
            {
                matches.Add(new ExternalApplyLink(destination));
            }
        }

        return matches;
    }

    private static async Task<bool> OpenExternalApplyAndPauseAsync(
        IPage sourcePage,
        string projectRoot,
        Uri destination,
        string jobTitle,
        string jobId,
        HashSet<string> appliedJobs,
        string appliedJobsPath,
        string resumeText,
        string? residenceCityStateZip,
        PersonalProfile? personalProfile,
        LocalModelAnswerClient? localModel,
        CancellationToken cancellationToken,
        ResumeTailorService? resumeTailor = null,
        string company = "",
        string jobDescription = "")
    {
        var keepExternalPageForTroubleshooting = false;
        if (!ApplyButtonHandling.IsSafeExternalDestination(destination))
        {
            Console.Error.WriteLine($"  External Apply destination is not HTTPS; refusing to open it: {destination}");
            return !sourcePage.IsClosed;
        }

        var externalPage = await sourcePage.Context.NewPageAsync();
        NoTimeoutPlaywright.Configure(externalPage);
        try
        {
            await externalPage.GotoAsync(
                destination.AbsoluteUri,
                new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            // Allow immediate client-side redirects (e.g. LinkedIn /redir/ or ATS bounce pages) to settle.
            await externalPage.WaitForTimeoutAsync(900);
            if (ShouldSkipApplicationUrl(externalPage.Url))
            {
                Console.WriteLine($"  Skipping excluded/Chrome Extension application URL: {externalPage.Url}");
                return !sourcePage.IsClosed;
            }
            if (ChromeExtensionJobExclusion.ShouldSkipForChromeExtension(projectRoot, externalPage.Url, jobTitle, company, out var extOpenSkipReason))
            {
                Console.WriteLine($"  Skipping job handled by Chrome Extension ({extOpenSkipReason}): {externalPage.Url}");
                return !sourcePage.IsClosed;
            }
            if (externalPage.Url.Contains("myworkdayjobs", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("  Workday application detected; closing this tab and skipping to the next LinkedIn listing.");
                return !sourcePage.IsClosed;
            }
            await AcceptCookieBannerAsync(externalPage);
            if (ShouldSkipApplicationUrl(externalPage.Url))
            {
                Console.WriteLine($"  Skipping excluded/Chrome Extension application URL after redirect: {externalPage.Url}");
                return !sourcePage.IsClosed;
            }
            if (ChromeExtensionJobExclusion.ShouldSkipForChromeExtension(projectRoot, externalPage.Url, jobTitle, company, out var extRedirectSkipReason))
            {
                Console.WriteLine($"  Skipping job handled by Chrome Extension after redirect ({extRedirectSkipReason}): {externalPage.Url}");
                return !sourcePage.IsClosed;
            }
            if (externalPage.Url.Contains("myworkdayjobs", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("  Workday application detected after redirect; closing this tab and skipping to the next LinkedIn listing.");
                return !sourcePage.IsClosed;
            }

            TailoredResumeArtifact? tailoredResume = null;
            if (resumeTailor is not null)
            {
                var effectiveJd = jobDescription;
                var effectiveCompany = company;
                if (string.IsNullOrWhiteSpace(effectiveJd) || effectiveJd.Length < 200)
                {
                    var (extJd, extCompany) = await JobDescriptionExtractor.ExtractFromPageAsync(externalPage, "External", jobTitle);
                    if (extJd.Length > effectiveJd.Length) effectiveJd = extJd;
                    if (string.IsNullOrWhiteSpace(effectiveCompany)) effectiveCompany = extCompany;
                }
                tailoredResume = await resumeTailor.TailorForJobAsync(
                    new JobTailoringContext("LinkedIn", jobTitle, effectiveCompany, externalPage.Url, effectiveJd),
                    cancellationToken);
            }
            var effectiveResumeText = tailoredResume?.MarkdownText ?? resumeText;

            Console.WriteLine();
            Console.WriteLine($"External company application opened for {jobTitle}.");
            while (true)
            {
                var submitted = await CompleteExternalApplicationAsync(
                    externalPage,
                    jobTitle,
                    localModel,
                    effectiveResumeText,
                    residenceCityStateZip,
                    personalProfile,
                    cancellationToken,
                    tailoredResume?.PdfPath,
                    projectRoot);
                if (submitted || (!externalPage.IsClosed && ContainsExternalConfirmation(await externalPage.Locator("body").InnerTextAsync())))
                {
                    appliedJobs.Add(jobId);
                    await SaveListingIdsAsync(appliedJobsPath, appliedJobs);
                    Console.WriteLine("  External application confirmation detected and recorded.");
                    return true;
                }

                if (IsDiagnosticRun)
                {
                    keepExternalPageForTroubleshooting = true;
                    Console.WriteLine();
                    Console.WriteLine("Diagnostic run stopped at the external application page. No answers were filled or submitted.");
                    Console.WriteLine("Inspect the open job tab, then press Enter here to close the runner.");
                    await Console.In.ReadLineAsync(cancellationToken);
                    return false;
                }

                Console.WriteLine();
                Console.WriteLine("Finish any unanswered application questions and submit the application in the open job tab.");
                Console.WriteLine("After submitting, type A and press Enter to record it. Type C to continue filling out the application, S to skip, or just press Enter to leave it unrecorded (auto-skips after 30 minutes).");
                if (Console.IsInputRedirected)
                {
                    keepExternalPageForTroubleshooting = true;
                    await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(externalPage, projectRoot, "LinkedIn", $"External application paused for manual review: {jobTitle}");
                    Console.WriteLine($"  Leaving external application tab open for {jobTitle} and continuing to the next LinkedIn listing.");
                    if (!sourcePage.IsClosed)
                    {
                        await sourcePage.BringToFrontAsync();
                        await sourcePage.WaitForTimeoutAsync(400);
                    }
                    return !sourcePage.IsClosed;
                }

                var handoffResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
                if (handoffResult.TimedOut)
                {
                    keepExternalPageForTroubleshooting = true;
                    if (!sourcePage.IsClosed)
                    {
                        await sourcePage.BringToFrontAsync();
                        await sourcePage.WaitForTimeoutAsync(400);
                    }
                    return !sourcePage.IsClosed;
                }

                var handoffAction = (handoffResult.Value ?? "").Trim();
                if (handoffAction.Equals("C", StringComparison.OrdinalIgnoreCase))
                {
                    var newestTab = sourcePage.Context.Pages.LastOrDefault(p => p != sourcePage && !p.IsClosed);
                    if (newestTab is not null)
                    {
                        externalPage = newestTab;
                    }
                    if (!externalPage.IsClosed)
                    {
                        await externalPage.BringToFrontAsync();
                    }
                    Console.WriteLine("  Continuing to fill out the external application...");
                    continue;
                }

                if (sourcePage.IsClosed)
                {
                    return false;
                }

                if (handoffAction.Equals("A", StringComparison.OrdinalIgnoreCase))
                {
                    if (!externalPage.IsClosed &&
                        ContainsExternalConfirmation(await externalPage.Locator("body").InnerTextAsync()))
                    {
                        Console.WriteLine("  External application confirmation detected.");
                    }
                    appliedJobs.Add(jobId);
                    await SaveListingIdsAsync(appliedJobsPath, appliedJobs);
                    Console.WriteLine("  Recorded this job as applied.");
                    return true;
                }
                if (handoffAction.Equals("S", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("  Skipped without recording.");
                    return !sourcePage.IsClosed;
                }

                keepExternalPageForTroubleshooting = true;
                return !sourcePage.IsClosed;
            }
        }
        catch (PlaywrightException ex)
        {
            keepExternalPageForTroubleshooting = true;
            Console.Error.WriteLine($"  External application error for {jobTitle} ({ex.Message}); leaving tab open and continuing to the next listing.");
            await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(externalPage, projectRoot, "LinkedIn", $"External PlaywrightException on {jobTitle}: {ex.Message}");
            if (!sourcePage.IsClosed)
            {
                try
                {
                    await sourcePage.BringToFrontAsync();
                }
                catch (PlaywrightException)
                {
                }
            }
            return !sourcePage.IsClosed;
        }
        catch
        {
            keepExternalPageForTroubleshooting = true;
            throw;
        }
        finally
        {
            if (!keepExternalPageForTroubleshooting && !externalPage.IsClosed)
            {
                await externalPage.CloseAsync();
            }
        }
    }

    private static async Task<bool> CompleteExternalApplicationAsync(
        IPage page,
        string jobTitle,
        LocalModelAnswerClient? localModel,
        string resumeText,
        string? residenceCityStateZip,
        PersonalProfile? personalProfile,
        CancellationToken cancellationToken,
        string? tailoredResumePdfPath = null,
        string? projectRoot = null)
    {
        var applyNavigationAttempted = false;
        for (var step = 0; step < 12; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (page.IsClosed)
            {
                return false;
            }

            await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 2);

            if (ContainsExternalConfirmation(await page.Locator("body").InnerTextAsync()))
            {
                return true;
            }

            if (page.Url.Contains("theladders", StringComparison.OrdinalIgnoreCase))
            {
                return await CompleteTheLaddersApplicationAsync(page, cancellationToken);
            }

            var applicationFieldCandidates = page.Locator(
                "input:not([type='hidden']):not([type='submit']):not([type='button']), textarea, select");
            var applicationFieldCount = await applicationFieldCandidates.EvaluateAllAsync<int>(
                "elements => elements.filter(element => { " +
                "const type = (element.getAttribute('type') || '').toLowerCase(); " +
                "const tag = element.tagName.toLowerCase(); " +
                "const description = [element.getAttribute('placeholder'), element.getAttribute('aria-label'), element.getAttribute('name')].filter(Boolean).join(' '); " +
                "if (element.getClientRects().length === 0 || type === 'search') return false; " +
                "if (element.closest('header, nav, [role=\"navigation\"]')) return false; " +
                "if (/search|job title/i.test(description)) return false; " +
                "if (tag === 'select' && !element.closest('form, [role=\"dialog\"]') && /^all\\s+(countries|locations|categories|departments)/i.test((element.options?.[0]?.text || '').trim())) return false; " +
                "return true; " +
                "}).length");
            if (applicationFieldCount == 0)
            {
                if (applyNavigationAttempted)
                {
                    Console.WriteLine("  The Apply button did not reveal application fields; leaving the page for manual review.");
                    return false;
                }

                var applyButtons = await GetVisibleButtonsAsync(
                    page.GetByRole(AriaRole.Button, new()
                    {
                        NameRegex = new Regex(@"\bApply\b", RegexOptions.IgnoreCase)
                    }));
                var navigationApplyButtons = new List<ILocator>();
                foreach (var button in applyButtons)
                {
                    if (!await button.EvaluateAsync<bool>("element => element.closest('form') !== null"))
                    {
                        navigationApplyButtons.Add(button);
                    }
                }
                if (navigationApplyButtons.Count == 0)
                {
                    var applyLinks = await GetVisibleButtonsAsync(
                        page.GetByRole(AriaRole.Link, new()
                        {
                            NameRegex = new Regex(@"^\s*(?:easy\s+)?apply(?:\s+(?:now|for this job|to this job|online))?\s*$", RegexOptions.IgnoreCase)
                        }));
                    navigationApplyButtons.AddRange(applyLinks);
                }

                if (navigationApplyButtons.Count == 1)
                {
                    applyNavigationAttempted = true;
                    Console.WriteLine("  No application fields are present; opening the application form with the Apply control.");
                    var pagesBefore = page.Context.Pages.ToHashSet();
                    var urlBefore = page.Url;
                    await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(
                        page,
                        navigationApplyButtons[0],
                        "LinkedIn",
                        projectRoot,
                        cancellationToken);
                    for (var wait = 0; wait < 12; wait++)
                    {
                        await page.WaitForTimeoutAsync(400);
                        var openedTab = page.Context.Pages.FirstOrDefault(p => !pagesBefore.Contains(p) && !p.IsClosed);
                        if (openedTab is not null)
                        {
                            NoTimeoutPlaywright.Configure(openedTab);
                            page = openedTab;
                            Console.WriteLine($"  Apply opened a new tab: {page.Url}");
                            await page.WaitForTimeoutAsync(500);
                            await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 3);
                            break;
                        }
                        if (!string.Equals(page.Url, urlBefore, StringComparison.OrdinalIgnoreCase))
                        {
                            await page.WaitForTimeoutAsync(600);
                            break;
                        }
                        var appearedCount = await applicationFieldCandidates.CountAsync();
                        if (appearedCount > 0)
                        {
                            break;
                        }
                    }
                    continue;
                }

                Console.WriteLine("  No application fields or unique Apply button were found; leaving the page for manual review.");
                return false;
            }

            if (IsDiagnosticRun)
            {
                Console.WriteLine("  Application fields are visible; diagnostic mode is leaving them untouched.");
                return false;
            }

            try
            {
                var draftResult = await ExternalApplicationFormAssistant.DraftBlankFieldsAsync(
                    page,
                    string.IsNullOrWhiteSpace(resumeText) ? null : localModel,
                    jobTitle,
                    resumeText,
                    residenceCityStateZip,
                    cancellationToken,
                    personalProfile,
                    tailoredResumePdfPath);
                if (draftResult.FilledCount > 0)
                {
                    Console.WriteLine($"  Filled {draftResult.FilledCount} blank field(s) from resume-supported answers.");
                }
                if (draftResult.UnansweredQuestions.Count > 0)
                {
                    Console.WriteLine("  These questions need your input:");
                    foreach (var question in draftResult.UnansweredQuestions)
                    {
                        Console.WriteLine($"    - {question}");
                    }
                    return false;
                }
            }
            catch (HttpRequestException)
            {
                Console.WriteLine("  Local model request failed; remaining form fields are left for you.");
                return false;
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Console.WriteLine("  Local model request timed out; remaining form fields are left for you.");
                return false;
            }
            catch (JsonException)
            {
                Console.WriteLine("  Local model response was invalid; remaining form fields are left for you.");
                return false;
            }

            var invalidRequired = await GetVisibleButtonsAsync(page.Locator(
                "input:required:invalid, textarea:required:invalid, select:required:invalid, " +
                "[aria-required='true']:invalid"));
            if (invalidRequired.Count > 0)
            {
                Console.WriteLine($"  {invalidRequired.Count} required field(s) still need your input.");
                return false;
            }

            var form = page.Locator("form").Last;
            var scope = await page.Locator("form").CountAsync() > 0 ? form : page.Locator("body");
            var submit = await FindUniqueVisibleButtonAsync(scope, [
                "Submit application", "Submit", "Apply now", "Send application", "Finish application"]);
            if (submit is not null)
            {
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(
                    page,
                    submit,
                    "LinkedIn",
                    projectRoot,
                    cancellationToken);
                for (var confirmationWait = 0; confirmationWait < 10; confirmationWait++)
                {
                    await page.WaitForTimeoutAsync(500);
                    if (ContainsExternalConfirmation(await page.Locator("body").InnerTextAsync()))
                    {
                        return true;
                    }
                }
                Console.WriteLine("  Submission confirmation was not detected; stopping automatic submission to avoid a duplicate.");
                return false;
            }

            var next = await FindUniqueVisibleButtonAsync(scope, ["Next", "Continue", "Review", "Proceed"]);
            if (next is not null)
            {
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(
                    page,
                    next,
                    "LinkedIn",
                    projectRoot,
                    cancellationToken);
                await page.WaitForTimeoutAsync(700);
                continue;
            }

            return false;
        }

        Console.WriteLine("  Reached the form navigation limit; leaving the remaining steps for you.");
        return false;
    }

    private static async Task<bool> CompleteTheLaddersApplicationAsync(
        IPage page,
        CancellationToken cancellationToken)
    {
        for (var section = 0; section < 4; section++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (page.IsClosed)
            {
                return false;
            }

            ILocator? saveAndNext = null;
            for (var lookupAttempt = 0; lookupAttempt < 40; lookupAttempt++)
            {
                await ScrollPageToBottomAsync(page);
                var buttons = await GetVisibleButtonsAsync(
                    page.GetByRole(AriaRole.Button, new() { Name = "Save & Go to Next Section" }));
                if (buttons.Count > 1)
                {
                    Console.WriteLine($"  TheLadders section {section + 1}: multiple Save & Go to Next Section buttons are visible.");
                    return false;
                }
                if (buttons.Count == 1)
                {
                    saveAndNext = buttons[0];
                    break;
                }
                var applyEarly = await GetVisibleButtonsAsync(
                    page.GetByRole(AriaRole.Button, new() { Name = "Apply to job" }));
                if (applyEarly.Count == 1)
                {
                    section = 4;
                    break;
                }
                await page.WaitForTimeoutAsync(500);
            }
            if (section >= 4)
            {
                break;
            }

            if (saveAndNext is null)
            {
                Console.WriteLine($"  TheLadders section {section + 1}: expected Save & Go to Next Section button was not uniquely visible.");
                return false;
            }

            await saveAndNext.ClickAsync();
            await page.WaitForTimeoutAsync(1200);
        }

        await ScrollPageToBottomAsync(page);
        var checkboxes = page.Locator("input[type='checkbox']");
        var visibleCheckboxes = new List<ILocator>();
        for (var index = 0; index < await checkboxes.CountAsync(); index++)
        {
            var checkbox = checkboxes.Nth(index);
            if (await checkbox.IsVisibleAsync() && await checkbox.IsEnabledAsync())
            {
                visibleCheckboxes.Add(checkbox);
            }
        }
        if (visibleCheckboxes.Count != 2)
        {
            Console.WriteLine($"  TheLadders final page has {visibleCheckboxes.Count} visible enabled checkboxes; expected two, so leaving it for manual review.");
            return false;
        }

        foreach (var checkbox in visibleCheckboxes)
        {
            if (!await checkbox.IsCheckedAsync())
            {
                await checkbox.CheckAsync();
            }
        }

        await ScrollPageToBottomAsync(page);
        var applyButtons = await GetVisibleButtonsAsync(
            page.GetByRole(AriaRole.Button, new() { Name = "Apply to job" }));
        var apply = applyButtons.Count == 1 ? applyButtons[0] : null;
        if (apply is null)
        {
            Console.WriteLine("  TheLadders Apply to job button was not uniquely visible; leaving the final page for manual review.");
            return false;
        }

        await apply.ClickAsync();
        for (var attempt = 0; attempt < 20; attempt++)
        {
            await page.WaitForTimeoutAsync(500);
            if (page.IsClosed)
            {
                return false;
            }
            if (ContainsExternalConfirmation(await page.Locator("body").InnerTextAsync()))
            {
                return true;
            }
        }

        Console.WriteLine("  TheLadders confirmation was not detected after Apply to job; leaving the page for manual review.");
        return false;
    }

    private static async Task ScrollPageToBottomAsync(IPage page)
    {
        await page.EvaluateAsync(
            """
            () => {
                const scrollables = Array.from(document.querySelectorAll('*'))
                    .filter(element => element.scrollHeight > element.clientHeight + 20)
                    .sort((left, right) => right.scrollHeight - left.scrollHeight);
                for (const element of scrollables) {
                    element.scrollTop = element.scrollHeight;
                }
                const scrollingElement = document.scrollingElement;
                if (scrollingElement) scrollingElement.scrollTop = scrollingElement.scrollHeight;
                window.scrollTo(0, document.documentElement.scrollHeight);
            }
            """);
        await page.WaitForTimeoutAsync(200);
    }

    private static async Task<ILocator?> FindUniqueVisibleButtonAsync(ILocator scope, IReadOnlyList<string> labels)
    {
        var matches = new List<ILocator>();
        foreach (var label in labels)
        {
            var buttons = await GetVisibleButtonsAsync(
                scope.GetByRole(AriaRole.Button, new() { NameRegex = new Regex($@"^\s*{Regex.Escape(label)}\s*$", RegexOptions.IgnoreCase) }));
            matches.AddRange(buttons);
        }
        return matches.Count == 1 ? matches[0] : null;
    }

    private static bool ContainsExternalConfirmation(string text) =>
        Regex.IsMatch(
            text,
            @"application (was )?(submitted|received)|we have received your application|thank you for applying|application has been sent",
            RegexOptions.IgnoreCase);

    private static async Task AcceptCookieBannerAsync(IPage page)
    {
        await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 5);
    }

    private static async Task<bool> ScrollResultsAsync(IPage page)
    {
        var moved = await page.EvaluateAsync<bool>(
            """
            () => {
                const viewportWidth = window.innerWidth;
                const isScrollable = element => {
                    if (element.scrollHeight <= element.clientHeight + 20) return false;
                    const overflowY = getComputedStyle(element).overflowY;
                    return overflowY !== 'visible' && overflowY !== 'clip';
                };
                const cards = Array.from(document.querySelectorAll(
                    '.job-card-container, li[data-occludable-job-id], [data-job-id], ' +
                    '[data-occludable-job-id], li.jobs-search-results__list-item, [data-view-name="job-card"]'
                ));
                let resultsPane = null;
                for (const card of cards) {
                    const cardRect = card.getBoundingClientRect();
                    if (cardRect.width < 100 || cardRect.height < 30 || cardRect.left >= viewportWidth * 0.6) continue;
                    for (let ancestor = card.parentElement; ancestor && ancestor !== document.body; ancestor = ancestor.parentElement) {
                        const rect = ancestor.getBoundingClientRect();
                        if (rect.left >= 0 && rect.right < viewportWidth * 0.65 &&
                            rect.width > 180 && isScrollable(ancestor)) {
                            resultsPane = ancestor;
                            break;
                        }
                    }
                    if (resultsPane) break;
                }

                if (!resultsPane) {
                    const paneCandidates = Array.from(document.querySelectorAll(
                        '.jobs-search-results-list, .scaffold-layout__list, ' +
                        '[data-testid="jobs-search-results-list"], [role="list"]'
                    ));
                    resultsPane = paneCandidates.find(element => {
                        const rect = element.getBoundingClientRect();
                        return rect.left >= 0 && rect.right < viewportWidth * 0.65 &&
                            rect.width > 180 && isScrollable(element);
                    }) || null;
                }

                if (resultsPane) {
                    const before = resultsPane.scrollTop;
                    const distance = Math.max(250, Math.floor(resultsPane.clientHeight * 0.8));
                    resultsPane.scrollTop = Math.min(
                        resultsPane.scrollHeight,
                        before + distance
                    );
                    resultsPane.dispatchEvent(new Event('scroll', { bubbles: true }));
                    if (resultsPane.scrollTop > before + 1) return true;
                }

                const pointX = Math.floor(viewportWidth * 0.25);
                const pointY = Math.floor(window.innerHeight * 0.62);
                let target = document.elementFromPoint(pointX, pointY);
                for (; target && target !== document.body; target = target.parentElement) {
                    if (target.scrollHeight > target.clientHeight + 20) {
                        const before = target.scrollTop;
                        target.scrollTop = Math.min(
                            target.scrollHeight,
                            before + Math.max(250, Math.floor(target.clientHeight * 0.8))
                        );
                        target.dispatchEvent(new Event('scroll', { bubbles: true }));
                        if (target.scrollTop > before + 1) return true;
                    }
                }
                return false;
            }
            """);
        if (moved)
        {
            return true;
        }

        var viewport = await page.EvaluateAsync<double[]>("() => [window.innerWidth, window.innerHeight]");
        var beforeOffset = await ReadLeftPaneScrollOffsetAsync(page);
        await page.Mouse.MoveAsync((float)(viewport[0] * 0.25), (float)(viewport[1] * 0.62));
        await page.Mouse.WheelAsync(0, (float)Math.Max(500, viewport[1] * 0.75));
        await page.WaitForTimeoutAsync(250);
        var afterOffset = await ReadLeftPaneScrollOffsetAsync(page);
        return afterOffset > beforeOffset + 1;
    }

    private static async Task<double> ReadLeftPaneScrollOffsetAsync(IPage page) =>
        await page.EvaluateAsync<double>(
            """
            () => Array.from(document.querySelectorAll('*'))
                .filter(element => {
                    const rect = element.getBoundingClientRect();
                    return element !== document.scrollingElement
                        && rect.left >= 0
                        && rect.right < window.innerWidth * 0.65
                        && rect.width > 180
                        && element.scrollHeight > element.clientHeight + 20;
                })
                .reduce((total, element) => total + element.scrollTop, 0)
            """);

    private static async Task<bool> AdvanceResultsPageAsync(IPage page, CancellationToken cancellationToken)
    {
        await DismissStaleLinkedInDialogsAsync(page);
        var nextButtons = await GetVisibleButtonsAsync(
            page.Locator("button[data-testid='pagination-controls-next-button-visible']"));
        if (nextButtons.Count != 1 || !await nextButtons[0].IsEnabledAsync())
        {
            return false;
        }

        var previousIdentities = (await ReadVisibleJobListingsAsync(page))
            .Select(listing => listing.Identity)
            .ToHashSet(StringComparer.Ordinal);
        var previousDetailsJobId = JobListingDiscovery.ExtractCurrentJobId(page.Url);
        Console.WriteLine("  Left pane is at its end; clicking LinkedIn's Next page button.");
        await NoTimeoutPlaywright.SafeScrollIntoViewAsync(nextButtons[0]);
        await nextButtons[0].ClickAsync(new LocatorClickOptions { Force = true });

        for (var attempt = 0; attempt < 30; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await page.WaitForTimeoutAsync(300);
            if (page.IsClosed)
            {
                return false;
            }

            var currentJobId = JobListingDiscovery.ExtractCurrentJobId(page.Url);
            var currentListings = await ReadVisibleJobListingsAsync(page);
            if ((currentJobId is not null && currentJobId != previousDetailsJobId) ||
                currentListings.Any(listing => !previousIdentities.Contains(listing.Identity)))
            {
                await page.WaitForTimeoutAsync(500);
                return true;
            }
        }

        Console.WriteLine("  Next page was clicked, but LinkedIn did not show different results.");
        return false;
    }

    private static async Task<ILocator?> FindVisibleEasyApplyModalAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return null;
        }

        // 1. Standard dialog selectors (pick the last VISIBLE non-messaging dialog).
        var dialogs = page.Locator("dialog[open], [role='dialog'], [aria-modal='true'], .jobs-easy-apply-modal, .artdeco-modal");
        for (var i = await dialogs.CountAsync() - 1; i >= 0; i--)
        {
            var candidate = dialogs.Nth(i);
            if (!await candidate.IsVisibleAsync())
            {
                continue;
            }
            var isMessaging = await candidate.EvaluateAsync<bool>(
                "el => Boolean(el.closest('.msg-overlay-list-bubble, .msg-overlay-conversation-bubble, aside[id*=\"msg-overlay\"]'))");
            if (!isMessaging)
            {
                return candidate;
            }
        }

        // 2. LinkedIn React SDUI Easy Apply modals may render without role="dialog".
        // Locate the modal container via the visible Dismiss button paired with Easy Apply controls/headings.
        var foundTagged = await page.EvaluateAsync<bool>(
            """
            () => {
                document.querySelectorAll('[data-job-applicator-modal]').forEach(el => el.removeAttribute('data-job-applicator-modal'));
                const isVisible = el => {
                    if (!el) return false;
                    const s = window.getComputedStyle(el);
                    if (s.display === 'none' || s.visibility === 'hidden' || s.opacity === '0') return false;
                    const r = el.getBoundingClientRect();
                    return r.width > 0 && r.height > 0;
                };
                const clean = t => (t || '').replace(/\s+/g, ' ').trim();
                const dismissButtons = Array.from(document.querySelectorAll('button')).filter(b => {
                    if (!isVisible(b)) return false;
                    const label = clean(b.innerText || b.getAttribute('aria-label') || '');
                    return /^dismiss$/i.test(label);
                });
                for (const btn of dismissButtons) {
                    let node = btn.parentElement;
                    for (let depth = 0; node && depth < 12 && node !== document.body; depth++, node = node.parentElement) {
                        const text = clean(node.innerText || '');
                        const hasApplyHeading = /\bApply to\b|\bContact info\b|\bReview your application\b|\bApplication sent\b|\b\d+\/\d+\s+pages\b/i.test(text);
                        const hasActionButton = Array.from(node.querySelectorAll('button')).some(b =>
                            isVisible(b) && /^(next|review|submit application|done)$/i.test(clean(b.innerText || b.getAttribute('aria-label') || '')));
                        if (hasApplyHeading && hasActionButton) {
                            node.setAttribute('data-job-applicator-modal', 'active');
                            return true;
                        }
                    }
                }
                return false;
            }
            """);

        if (foundTagged)
        {
            var tagged = page.Locator("[data-job-applicator-modal='active']").First;
            if (await tagged.CountAsync() > 0 && await tagged.IsVisibleAsync())
            {
                return tagged;
            }
        }

        return null;
    }

    private static async Task<ApplyResult> CompleteEasyApplyAsync(
        IPage page,
        string jobTitle,
        ConfirmedAnswerStore confirmedAnswers,
        string confirmedAnswersPath,
        QuestionAnswerStore questionAnswers,
        string questionAnswersPath,
        ResumeAnswerStore resumeAnswers,
        string resumeText,
        string? residenceCityStateZip,
        PersonalProfile? personalProfile,
        LocalModelAnswerClient? localModel,
        CancellationToken cancellationToken,
        string? tailoredResumePdfPath = null)
    {
        ILocator? modal = null;
        for (var wait = 0; wait < 10; wait++)
        {
            modal = await FindVisibleEasyApplyModalAsync(page);
            if (modal is not null)
            {
                break;
            }
            await page.WaitForTimeoutAsync(250);
        }
        if (modal is null)
        {
            return ApplyResult.UnsupportedDialog;
        }

        var reviewReached = false;
        string? previousStepSignature = null;
        var repeatedStepCount = 0;
        for (var step = 0; step < 8; step++)
        {
            var modalText = await modal.InnerTextAsync();
            if (ContainsConfirmation(modalText))
            {
                await CloseCompletedModalAsync(modal, page);
                return ApplyResult.Submitted;
            }

            var currentStepSignature = Regex.Replace(modalText, @"\s+", " ").Trim();
            if (string.Equals(currentStepSignature, previousStepSignature, StringComparison.Ordinal))
            {
                repeatedStepCount++;
                var validationErrors = await modal.EvaluateAsync<string[]>(
                    """
                    el => Array.from(el.querySelectorAll('[role="alert"], .artdeco-inline-feedback--error, [class*="error-message" i], [class*="feedback--error" i]'))
                        .map(n => (n.innerText || '').trim())
                        .filter(Boolean)
                    """);
                if (validationErrors.Length > 0)
                {
                    Console.WriteLine($"  LinkedIn Easy Apply validation error prevented advancing: {string.Join(" | ", validationErrors.Distinct())}");
                }
                else
                {
                    Console.WriteLine("  LinkedIn Easy Apply did not advance to a new step after clicking Next/Review.");
                }
                if (repeatedStepCount >= 2)
                {
                    return ApplyResult.UnsupportedDialog;
                }
            }
            else
            {
                previousStepSignature = currentStepSignature;
                repeatedStepCount = 0;
            }

            if (Regex.IsMatch(modalText, @"\breview (your )?application\b", RegexOptions.IgnoreCase))
            {
                reviewReached = true;
            }

            var inputs = modal.Locator("input:not([type='hidden']):not([type='submit']):not([type='button']), textarea, select");
            var inputCount = await inputs.CountAsync();
            var resumeFlow = Regex.IsMatch(
                modalText,
                @"\b(?:select|choose|upload|attach)\b.{0,50}\bresume\b|\bresume\b.{0,50}\b(?:select|choose|upload|attach)\b",
                RegexOptions.IgnoreCase);
            var unsupportedInput = false;
            var applicationQuestions = new List<PendingAnswerField>();
            var seenRadioGroups = new HashSet<string>(StringComparer.Ordinal);

            for (var i = 0; i < inputCount; i++)
            {
                var input = inputs.Nth(i);
                var type = (await input.GetAttributeAsync("type") ?? "").ToLowerInvariant();
                var tagName = await input.EvaluateAsync<string>("element => element.tagName.toLowerCase()");
                if (tagName == "select")
                {
                    type = "select";
                }
                else if (tagName == "textarea")
                {
                    type = "textarea";
                }

                if (!await input.IsVisibleAsync())
                {
                    if (type is not ("radio" or "checkbox"))
                    {
                        continue;
                    }

                    var optionLabel = input.Locator("xpath=ancestor::label[1]");
                    var visibleViaLabel = await optionLabel.CountAsync() > 0 && await optionLabel.IsVisibleAsync();
                    if (!visibleViaLabel)
                    {
                        var inputId = await input.GetAttributeAsync("id");
                        if (!string.IsNullOrWhiteSpace(inputId))
                        {
                            var forLabel = modal.Locator($"label[for={JsonSerializer.Serialize(inputId)}]");
                            visibleViaLabel = await forLabel.CountAsync() > 0 && await forLabel.First.IsVisibleAsync();
                        }
                    }
                    if (!visibleViaLabel && type == "radio")
                    {
                        var radioGroup = input.Locator("xpath=ancestor::*[self::fieldset or @role='radiogroup'][1]");
                        visibleViaLabel = await radioGroup.CountAsync() > 0 && await radioGroup.First.IsVisibleAsync();
                    }
                    if (!visibleViaLabel)
                    {
                        continue;
                    }
                }

                var label = string.Join(" ", new[]
                {
                    await input.GetAttributeAsync("aria-label"),
                    await input.GetAttributeAsync("placeholder"),
                    await input.GetAttributeAsync("name"),
                    await input.GetAttributeAsync("autocomplete")
                }.Where(value => !string.IsNullOrWhiteSpace(value)));

                if (type == "radio" && resumeFlow)
                {
                    continue;
                }
                if (type == "radio")
                {
                    var name = await input.GetAttributeAsync("name");
                    var groupKey = string.IsNullOrWhiteSpace(name) ? $"radio-{i}" : $"radio-{name}";
                    if (seenRadioGroups.Add(groupKey))
                    {
                        var group = await GetRadioGroupAsync(modal, name, input);
                        var question = await GetQuestionTextAsync(input);
                        applicationQuestions.Add(new PendingAnswerField(question, type, group));
                    }
                    continue;
                }

                if (type == "file" && resumeFlow && !string.IsNullOrWhiteSpace(tailoredResumePdfPath) && File.Exists(tailoredResumePdfPath))
                {
                    continue;
                }
                if (type is "file" or "password")
                {
                    unsupportedInput = true;
                    continue;
                }

                if (await input.IsDisabledAsync() || await input.GetAttributeAsync("readonly") is not null)
                {
                    continue;
                }

                if (Regex.IsMatch(label, @"\b(location|city)\b", RegexOptions.IgnoreCase) ||
                    (string.IsNullOrWhiteSpace(label) &&
                     Regex.IsMatch(modalText, @"\b(location|city|where are you located)\b", RegexOptions.IgnoreCase) &&
                     inputCount == 1 &&
                     (type == "text" || type.Length == 0)))
                {
                    var question = await GetQuestionTextAsync(input);
                    applicationQuestions.Add(new PendingAnswerField(question, type, [input]));
                    continue;
                }

                if (type == "select")
                {
                    var question = await GetQuestionTextAsync(input);
                    applicationQuestions.Add(new PendingAnswerField(question, type, [input]));
                    continue;
                }

                if (type == "checkbox")
                {
                    var labelText = await ReadControlLabelAsync(input);
                    var checkboxId = await input.GetAttributeAsync("id") ?? "";
                    if (IsFollowCompanyCheckbox(labelText, checkboxId))
                    {
                        continue;
                    }

                    var question = await GetQuestionTextAsync(input);
                    applicationQuestions.Add(new PendingAnswerField(question, type, [input]));
                }
                else
                {
                    var question = await GetQuestionTextAsync(input);
                    applicationQuestions.Add(new PendingAnswerField(question, type, [input]));
                }
            }

            var hasQuestionSection = Regex.IsMatch(
                modalText,
                @"\b(application questions?|screening questions?|additional questions?|pre-?screening questions?)\b",
                RegexOptions.IgnoreCase);
            var isQuestionPage = ManualAnswerWindow.ShouldWaitForQuestionPage(
                applicationQuestions.Count > 0,
                hasQuestionSection,
                resumeFlow,
                isReviewPage: Regex.IsMatch(modalText, @"\breview (your )?application\b", RegexOptions.IgnoreCase));

            if (!isQuestionPage)
            {
                applicationQuestions.Clear();
            }

            if (isQuestionPage)
            {
                var fieldsNeedingManualWait = new List<PendingAnswerField>();
                foreach (var qField in applicationQuestions)
                {
                    var existingVal = await GetCurrentAnswerAsync(qField);
                    if (existingVal is not null)
                    {
                        continue;
                    }
                    var profileAns = personalProfile?.AnswerForQuestion(qField.Question);
                    if (!string.IsNullOrWhiteSpace(profileAns) ||
                        (ResidenceQuestion.IsMatch(qField.Question) && !string.IsNullOrWhiteSpace(residenceCityStateZip)))
                    {
                        continue;
                    }
                    fieldsNeedingManualWait.Add(qField);
                }

                if (fieldsNeedingManualWait.Count > 0 && !Console.IsInputRedirected)
                {
                    Console.Write("\a");
                    Console.WriteLine();
                    Console.WriteLine("===============================================================");
                    Console.WriteLine("[ACTION REQUIRED] Unanswered LinkedIn Easy Apply question(s):");
                    foreach (var question in fieldsNeedingManualWait)
                    {
                        Console.WriteLine($"  - {question.Question}");
                    }
                    Console.WriteLine("===============================================================");
                }
            }

            if (unsupportedInput)
            {
                Console.WriteLine(
                    "This application has a field the app cannot safely handle. "
                    + "Complete it manually in the browser, then type C or press Enter "
                    + "to continue filling out (type S to skip; auto-skips after 30 minutes; Ctrl+C stops the run).");
                var manualResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
                if (manualResult.TimedOut || manualResult.EndOfStream || manualResult.Value is null ||
                    manualResult.Value.Trim().Equals("S", StringComparison.OrdinalIgnoreCase))
                {
                    return ApplyResult.ManualReviewPending;
                }
                continue;
            }

            if (resumeFlow)
            {
                string? uploadedFileName = null;
                if (!string.IsNullOrWhiteSpace(tailoredResumePdfPath) && File.Exists(tailoredResumePdfPath))
                {
                    var uploadedCount = await ResumeUploadAssistant.UploadResumeAsync(
                        modal,
                        cancellationToken,
                        tailoredResumePdfPath,
                        replaceExisting: true);
                    if (uploadedCount > 0)
                    {
                        uploadedFileName = Path.GetFileName(tailoredResumePdfPath);
                        await page.WaitForTimeoutAsync(1500);
                    }
                }
                if (!await SelectNewestResumeAsync(modal, uploadedFileName))
                {
                    await CloseModalAsync(modal, page);
                    return ApplyResult.UnsupportedDialog;
                }
            }

            if (isQuestionPage)
            {
                if (!await modal.IsVisibleAsync())
                {
                    return ApplyResult.UnsupportedDialog;
                }

                var stillVisibleQuestions = new List<PendingAnswerField>();
                foreach (var field in applicationQuestions)
                {
                    if (await IsPendingFieldVisibleAsync(field))
                    {
                        stillVisibleQuestions.Add(field);
                    }
                }
                if (!ManualAnswerWindow.ShouldReviewQuestionPage(
                        isQuestionPage,
                        stillVisibleQuestions.Count,
                        modalIsVisible: true))
                {
                    continue;
                }
                applicationQuestions = stillVisibleQuestions;
            }

            foreach (var pendingQuestion in applicationQuestions)
            {
                var browserAnswer = await GetCurrentAnswerAsync(pendingQuestion);
                if (string.IsNullOrWhiteSpace(pendingQuestion.Question) ||
                    !await ReviewAndApplyAnswerAsync(
                        pendingQuestion,
                        browserAnswer,
                        confirmedAnswers,
                        confirmedAnswersPath,
                        questionAnswers,
                        questionAnswersPath,
                        resumeAnswers,
                        resumeText))
                {
                    Console.WriteLine($"  Easy Apply needs manual answer for: {pendingQuestion.Question}");
                    if (Console.IsInputRedirected)
                    {
                        return ApplyResult.ManualReviewPending;
                    }
                    await CloseModalAsync(modal, page);
                    return ApplyResult.UnsupportedQuestion;
                }
            }

            if (reviewReached || Regex.IsMatch(modalText, @"\breview (your )?application\b", RegexOptions.IgnoreCase))
            {
                await ScrollModalToBottomAsync(modal);
                await page.WaitForTimeoutAsync(200);
            }

            var submitButton = modal.GetByRole(AriaRole.Button, new() { Name = "Submit application" });
            if (await submitButton.CountAsync() > 0 && await submitButton.First.IsVisibleAsync())
            {
                if (!reviewReached && !Regex.IsMatch(modalText, @"\breview (your )?application\b", RegexOptions.IgnoreCase))
                {
                    await CloseModalAsync(modal, page);
                    return ApplyResult.UnsupportedDialog;
                }
            }

            static async Task<IReadOnlyList<ILocator>> GetRadioGroupAsync(
                    ILocator modal,
                    string? groupName,
                    ILocator current)
                {
                    if (string.IsNullOrWhiteSpace(groupName))
                    {
                        return [current];
                    }

                    var radios = modal.Locator("input[type='radio']");
                    var group = new List<ILocator>();
                    for (var index = 0; index < await radios.CountAsync(); index++)
                    {
                        var radio = radios.Nth(index);
                        if (await radio.GetAttributeAsync("name") == groupName)
                        {
                            group.Add(radio);
                        }
                    }

                    return group.Count > 0 ? group : [current];
                }

            static async Task<string> GetQuestionTextAsync(ILocator control) =>
                    await control.EvaluateAsync<string>(
                        """
                        element => {
                            const text = node => (node?.innerText || node?.textContent || '').trim();
                            if (element.type === 'radio') {
                                const group = element.closest('fieldset, [role="radiogroup"], [role="group"]');
                                const legend = group?.querySelector('legend');
                                if (text(legend)) return text(legend);
                                const aria = (element.getAttribute('aria-label') || '').trim();
                                if (aria && !/^(yes|no)$/i.test(aria)) return aria;
                                if (text(group)) return text(group);
                            }

                            const ids = (element.getAttribute('aria-labelledby') || '')
                                .split(/\s+/).filter(Boolean);
                            const labelledBy = ids.map(id => document.getElementById(id))
                                .map(text).filter(Boolean).join(' ');
                            if (labelledBy) return labelledBy;

                            const labels = Array.from(element.labels || [])
                                .map(text).filter(Boolean).join(' ');
                            if (labels) return labels;
                            return element.getAttribute('aria-label')
                                || element.getAttribute('placeholder')
                                || element.getAttribute('name')
                                || element.getAttribute('autocomplete')
                                || '';
                        }
                        """);

            async Task<bool> ReviewAndApplyAnswerAsync(
                    PendingAnswerField field,
                    string? browserAnswer,
                    ConfirmedAnswerStore confirmedAnswers,
                    string confirmedAnswersPath,
                    QuestionAnswerStore questionAnswers,
                    string questionAnswersPath,
                    ResumeAnswerStore resumeAnswers,
                    string resumeText)
                {
                    if (browserAnswer is null && personalProfile?.AnswerForQuestion(field.Question) is { } personalAnswer)
                    {
                        if (await ApplyAnswerAsync(field, personalAnswer))
                        {
                            Console.WriteLine("Applied the matching answer from local personal.md.");
                            return true;
                        }

                        Console.WriteLine($"The personal.md answer for this question did not match exactly one available choice; leaving it for manual review: {field.Question}");
                    }

                    if (ResidenceQuestion.IsMatch(field.Question) &&
                        !string.IsNullOrWhiteSpace(residenceCityStateZip) &&
                        await ApplyAnswerAsync(field, residenceCityStateZip))
                    {
                        Console.WriteLine("Applied the configured residence answer for this application only.");
                        return true;
                    }

                    var sensitive = AnswerMatcher.IsSensitive(field.Question);
                    var previousAnswer = AnswerMatcher.FindPreviousAnswer(field.Question, confirmedAnswers.Entries);
                    var savedKeyValueSuggestion = browserAnswer is null
                        ? questionAnswers.FindAnswer(field.Question)
                        : new AnswerSuggestion(AnswerSuggestionKind.None, null, 0);
                    var suggestion = browserAnswer is not null
                        ? new AnswerSuggestion(AnswerSuggestionKind.None, null, 0)
                        : savedKeyValueSuggestion.Kind != AnswerSuggestionKind.None
                            ? savedKeyValueSuggestion
                            : previousAnswer.Kind == AnswerSuggestionKind.None
                                ? resumeAnswers.FindAnswer(field.Question) is { Kind: not AnswerSuggestionKind.None } resumeAnswer
                                    ? resumeAnswer
                                    : AnswerMatcher.FindResumeExcerpt(field.Question, resumeText)
                                : previousAnswer;
                    LocalAnswerDraft? localDraft = null;
                    if (browserAnswer is null && suggestion.Answer is null && localModel is not null &&
                        (field.Type is "text" or "email" or "tel" or "textarea" or "select" or "radio"))
                    {
                        var options = field.Type is "select" or "radio"
                            ? await GetAvailableOptionsAsync(field)
                            : [];
                        localDraft = await localModel.CreateDraftAsync(
                            field.Question,
                            field.Type == "radio" ? "select" : field.Type,
                            jobTitle,
                            await page.TitleAsync(),
                            resumeText,
                            options,
                            cancellationToken);
                        if (localDraft is not null)
                        {
                            suggestion = new AnswerSuggestion(AnswerSuggestionKind.ResumeAnswer, localDraft.Answer, 1);
                        }
                    }
                    if (suggestion.Answer is not null &&
                        !ManualAnswerWindow.ShouldSuggestAnswer(browserAnswer, suggestion.Answer))
                    {
                        suggestion = new AnswerSuggestion(AnswerSuggestionKind.None, null, 0);
                    }

                    if (browserAnswer is not null)
                    {
                        Console.WriteLine($"  Preserving pre-filled LinkedIn answer for \"{field.Question}\": {browserAnswer}");
                        return true;
                    }

                    Console.WriteLine();
                    Console.WriteLine($"Application question: {field.Question}");
                    if (browserAnswer is not null)
                    {
                        Console.WriteLine($"Current answer in LinkedIn: {browserAnswer}");
                        Console.WriteLine("Choose: [Y] keep the browser answer, [E] edit/replace it, [S] skip.");
                    }
                    else if (suggestion.Kind == AnswerSuggestionKind.PreviousAnswer)
                    {
                        Console.WriteLine(
                            $"Prior confirmed answer ({suggestion.Similarity:P0} Jaccard similarity to: " +
                            $"\"{suggestion.MatchedQuestion}\"): {suggestion.Answer}");
                    }
                    else if (suggestion.Kind == AnswerSuggestionKind.SavedKeyValueAnswer)
                    {
                        Console.WriteLine(
                            $"Saved key/value answer ({suggestion.Similarity:P0} match to: " +
                            $"\"{suggestion.MatchedQuestion}\"): {suggestion.Answer}");
                    }
                    else if (suggestion.Kind == AnswerSuggestionKind.ResumeExcerpt)
                    {
                        Console.WriteLine(
                            $"Resume excerpt suggestion ({suggestion.Similarity:P0} Jaccard similarity; " +
                            "quoted verbatim):");
                        Console.WriteLine($"  {suggestion.Answer}");
                    }
                    else if (suggestion.Kind == AnswerSuggestionKind.ResumeAnswer)
                    {
                        Console.WriteLine(localDraft is null
                            ? "Resume-supported answer:"
                            : "Local model draft supported by this resume evidence:");
                        if (localDraft is not null)
                        {
                            Console.WriteLine($"  Evidence: {localDraft.Evidence}");
                        }
                        Console.WriteLine($"  {suggestion.Answer}");
                    }
                    else if (suggestion.Kind == AnswerSuggestionKind.ResumeAnswerUnavailable)
                    {
                        Console.WriteLine("The resume does not provide a supported answer to this question; enter one manually or skip.");
                    }
                    else if (suggestion.Kind is AnswerSuggestionKind.AmbiguousQuestionAnswers or AnswerSuggestionKind.AmbiguousPreviousAnswers)
                    {
                        Console.WriteLine("Several similar saved questions have different answers:");
                        foreach (var answer in suggestion.ConflictingAnswers ?? [])
                        {
                            Console.WriteLine($"  Q: {answer.Question}");
                            Console.WriteLine($"  A: {answer.Answer}");
                        }
                        Console.WriteLine("No prior answer will be reused; enter this answer manually.");
                    }
                    else if (suggestion.Kind == AnswerSuggestionKind.AmbiguousResumeExcerpts)
                    {
                        Console.WriteLine("Resume excerpts were too similar to choose safely; enter an answer manually.");
                    }
                    else if (suggestion.Kind == AnswerSuggestionKind.SensitiveQuestion)
                    {
                        Console.WriteLine(
                            "Sensitive or high-impact question: prior answers and resume excerpts are not suggested or reused.");
                    }
                    else
                    {
                        Console.WriteLine("No matching confirmed answer or resume excerpt was found.");
                    }

                    if (field.Type == "radio" || field.Type == "select")
                    {
                        Console.WriteLine("Available choices:");
                        foreach (var option in await GetAvailableOptionsAsync(field))
                        {
                            Console.WriteLine($"  - {option}");
                        }
                    }

                    var forceManualAnswer = suggestion.Answer is null;
                    var preserveBrowserAnswer = browserAnswer is not null;
                    if (preserveBrowserAnswer)
                    {
                        Console.WriteLine($"  Preserving pre-filled LinkedIn answer for \"{field.Question}\": {browserAnswer}");
                        return true;
                    }

                    if (Console.IsInputRedirected)
                    {
                        return false;
                    }

                    while (true)
                    {
                        string answer;
                        if (preserveBrowserAnswer)
                        {
                            Console.WriteLine("Choose: [Y] keep the browser answer, [S] skip. The existing answer will not be overwritten.");
                            var choiceResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
                            if (choiceResult.TimedOut || choiceResult.EndOfStream || choiceResult.Value is null)
                            {
                                return false;
                            }
                            var choice = choiceResult.Value.Trim();
                            if (choice.Equals("S", StringComparison.OrdinalIgnoreCase))
                            {
                                return false;
                            }
                            if (!choice.Equals("Y", StringComparison.OrdinalIgnoreCase))
                            {
                                Console.WriteLine("Enter Y or S.");
                                continue;
                            }

                            answer = browserAnswer!;
                        }
                        else if (!forceManualAnswer)
                        {
                            Console.WriteLine("Choose: [Y] use suggestion, [E] edit/enter another answer, [S] skip.");
                            var choiceResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
                            if (choiceResult.TimedOut || choiceResult.EndOfStream || choiceResult.Value is null)
                            {
                                return false;
                            }
                            var choice = choiceResult.Value.Trim();
                            if (choice.Equals("S", StringComparison.OrdinalIgnoreCase))
                            {
                                return false;
                            }
                            if (choice.Equals("E", StringComparison.OrdinalIgnoreCase))
                            {
                                forceManualAnswer = true;
                                continue;
                            }
                            if (!choice.Equals("Y", StringComparison.OrdinalIgnoreCase))
                            {
                                Console.WriteLine("Enter Y, E, or S.");
                                continue;
                            }

                            answer = suggestion.Answer!;
                        }
                        else
                        {
                            Console.Write("Enter your answer (or leave blank to skip): ");
                            var enteredResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
                            if (enteredResult.TimedOut || enteredResult.EndOfStream || string.IsNullOrWhiteSpace(enteredResult.Value))
                            {
                                return false;
                            }
                            answer = enteredResult.Value.Trim();
                        }

                        Console.WriteLine($"Answer to apply: {answer}");
                        Console.WriteLine(preserveBrowserAnswer
                            ? "Confirm keeping this existing answer? [Y] confirm, [S] skip."
                            : "Confirm and save this exact question/answer pair locally? [Y] confirm, [E] edit, [S] skip.");
                        var confirmResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
                        if (confirmResult.TimedOut || confirmResult.EndOfStream || confirmResult.Value is null)
                        {
                            return false;
                        }
                        var confirmation = confirmResult.Value.Trim();
                        if (confirmation.Equals("S", StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                        if (!preserveBrowserAnswer &&
                            confirmation.Equals("E", StringComparison.OrdinalIgnoreCase))
                        {
                            forceManualAnswer = true;
                            continue;
                        }
                        if (!confirmation.Equals("Y", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.WriteLine(preserveBrowserAnswer
                                ? "Enter Y or S."
                                : "Enter Y, E, or S.");
                            continue;
                        }

                        if (preserveBrowserAnswer)
                        {
                            if (!await IsPendingFieldVisibleAsync(field))
                            {
                                return false;
                            }
                            if (!ManualAnswerWindow.IsUnchanged(
                                    browserAnswer,
                                    await GetCurrentAnswerAsync(field)))
                            {
                                Console.WriteLine("The browser answer changed while reviewing it. Please review again.");
                                browserAnswer = await GetCurrentAnswerAsync(field);
                                if (browserAnswer is null)
                                {
                                    preserveBrowserAnswer = false;
                                    forceManualAnswer = true;
                                }
                                continue;
                            }
                        }
                        else if (!await ApplyAnswerAsync(field, answer))
                        {
                            Console.WriteLine("That answer did not exactly match a supported option. Try the displayed option text or skip.");
                            forceManualAnswer = true;
                            continue;
                        }

                        await questionAnswers.AddAndSaveAsync(questionAnswersPath, field.Question, answer);
                        Console.WriteLine($"Saved exact question/answer key-value pair to {questionAnswersPath}.");
                        if (!sensitive)
                        {
                            await confirmedAnswers.AddAndSaveAsync(confirmedAnswersPath, field.Question, answer);
                            if (personalProfile is not null &&
                                await personalProfile.SaveLearnedAnswerAsync(field.Question, answer))
                            {
                                Console.WriteLine("Saved reusable answer to personal.md.");
                            }
                        }

                        return true;
                    }
                }

            static async Task<string?> GetCurrentAnswerAsync(PendingAnswerField field)
                {
                    if (!await IsPendingFieldVisibleAsync(field))
                    {
                        return null;
                    }

                    if (field.Type == "radio")
                    {
                        foreach (var radioControl in field.Controls)
                        {
                            if (await radioControl.IsCheckedAsync())
                            {
                                var label = await ReadControlLabelAsync(radioControl);
                                return string.IsNullOrWhiteSpace(label)
                                    ? await radioControl.GetAttributeAsync("value")
                                    : label;
                            }
                        }

                        return null;
                    }

                    var control = field.Controls[0];
                    if (field.Type == "checkbox")
                    {
                        var isChecked = await control.IsCheckedAsync();
                        return isChecked ? "Yes" : null;
                    }
                    if (field.Type == "select")
                    {
                        var selected = control.Locator("option:checked").First;
                        if (await selected.CountAsync() == 0)
                        {
                            return null;
                        }
                        var selectedValue = await selected.GetAttributeAsync("value");
                        if (string.IsNullOrWhiteSpace(selectedValue))
                        {
                            return null;
                        }
                        var selectedLabel = (await selected.InnerTextAsync()).Trim();
                        return string.IsNullOrWhiteSpace(selectedLabel) ? selectedValue : selectedLabel;
                    }

                    var value = await control.InputValueAsync();
                    return ManualAnswerWindow.HasAnswer(field.Type, value) ? value : null;
                }

            static async Task<bool> IsPendingFieldVisibleAsync(PendingAnswerField field)
                {
                    foreach (var control in field.Controls)
                    {
                        var visible = await control.IsVisibleAsync();
                        if (!visible)
                        {
                            var label = control.Locator("xpath=ancestor::label[1]");
                            visible = await label.CountAsync() > 0 && await label.IsVisibleAsync();
                        }
                        if (!visible)
                        {
                            var controlId = await control.GetAttributeAsync("id");
                            if (!string.IsNullOrWhiteSpace(controlId))
                            {
                                var forLabel = control.Page.Locator($"label[for={JsonSerializer.Serialize(controlId)}]");
                                visible = await forLabel.CountAsync() > 0 && await forLabel.First.IsVisibleAsync();
                            }
                        }
                        if (!visible && field.Type == "radio")
                        {
                            var radioGroup = control.Locator("xpath=ancestor::*[self::fieldset or @role='radiogroup'][1]");
                            visible = await radioGroup.CountAsync() > 0 && await radioGroup.First.IsVisibleAsync();
                        }

                        if (visible &&
                            string.Equals(
                                await GetQuestionTextAsync(control),
                                field.Question,
                                StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }
                    return false;
                }

            static async Task<IReadOnlyList<string>> GetAvailableOptionsAsync(PendingAnswerField field)
                {
                    var options = new List<string>();
                    if (field.Type == "radio")
                    {
                        foreach (var control in field.Controls)
                        {
                            var label = await ReadControlLabelAsync(control);
                            options.Add(string.IsNullOrWhiteSpace(label)
                                ? await control.GetAttributeAsync("value") ?? "(unlabeled option)"
                                : label);
                        }
                    }
                    else if (field.Type == "select")
                    {
                        var selectOptions = field.Controls[0].Locator("option");
                        for (var index = 0; index < await selectOptions.CountAsync(); index++)
                        {
                            var option = selectOptions.Nth(index);
                            var label = (await option.InnerTextAsync()).Trim();
                            if (!string.IsNullOrWhiteSpace(label))
                            {
                                options.Add(label);
                            }
                        }
                    }

                    return options;
                }

            static string NormalizeOrderedOption(string text) =>
                    Regex.Replace(text ?? "", @"[^\p{L}\p{N}]+", " ").Trim().ToLowerInvariant();

            static bool IsAnswerMatch(string answer, string option)
                {
                    var a = NormalizeOrderedOption(answer);
                    var o = NormalizeOrderedOption(option);
                    if (a.Length == 0 || o.Length == 0) return false;
                    if (a == o || o.StartsWith(a + " ", StringComparison.Ordinal) || o.EndsWith(" " + a, StringComparison.Ordinal)) return true;
                    if ((a == "yes" || a == "agree") && (o == "yes" || o.StartsWith("yes ") || o == "i agree" || o == "agree" || o == "i confirm" || o == "i acknowledge")) return true;
                    if (a == "no" && (o == "no" || o.StartsWith("no ") || o.Contains("not a veteran") || o.Contains("not hispanic"))) return true;
                    var isDeclineA = a.Contains("don t wish") || a.Contains("do not wish") || a.Contains("decline") || a.Contains("prefer not");
                    var isDeclineO = o.Contains("don t wish") || o.Contains("do not wish") || o.Contains("decline") || o.Contains("prefer not") || o.Contains("choose not");
                    return isDeclineA && isDeclineO;
                }

            static async Task<bool> ApplyAnswerAsync(PendingAnswerField field, string answer)
                {
                    if (field.Type == "radio")
                    {
                        var matches = new List<ILocator>();
                        if (PersonalProfile.IsReferralSourceQuestion(field.Question) && field.Controls.Count > 0)
                        {
                            matches.Add(field.Controls[0]);
                        }
                        else
                        {
                            foreach (var control in field.Controls)
                            {
                                var label = await ReadControlLabelAsync(control);
                                var value = await control.GetAttributeAsync("value") ?? "";
                                if (IsAnswerMatch(answer, label) || IsAnswerMatch(answer, value))
                                {
                                    matches.Add(control);
                                }
                            }
                        }

                        if (matches.Count != 1)
                        {
                            return false;
                        }

                        var radio = matches[0];
                        var radioId = await radio.GetAttributeAsync("id");
                        ILocator? fallbackTarget = string.IsNullOrWhiteSpace(radioId) ? null : radio.Page.Locator($"label[for={JsonSerializer.Serialize(radioId)}]");
                        if (fallbackTarget is null || await fallbackTarget.CountAsync() == 0)
                        {
                            // Locate the highest ancestor wrapping ONLY this radio button (handles LinkedIn SDUI wrappers).
                            var tagged = await radio.EvaluateAsync<bool>(
                                """
                                el => {
                                    document.querySelectorAll("[data-job-applicator-radio-target]").forEach(n => n.removeAttribute("data-job-applicator-radio-target"));
                                    let best = null;
                                    let node = el.parentElement;
                                    for (let depth = 0; node && depth < 4 && node !== document.body; depth++, node = node.parentElement) {
                                        if (node.querySelectorAll("input[type='radio']").length > 1) break;
                                        const r = node.getBoundingClientRect();
                                        if (r.width > 4 && r.height > 4 && (node.innerText || "").trim().length > 0) best = node;
                                    }
                                    if (best) { best.setAttribute("data-job-applicator-radio-target", "1"); return true; }
                                    return false;
                                }
                                """);
                            fallbackTarget = tagged ? radio.Page.Locator("[data-job-applicator-radio-target='1']").First : radio.Locator("xpath=..");
                        }
                        return await NoTimeoutPlaywright.SafeCheckAsync(radio, fallbackTarget);
                    }

                    if (field.Type == "select")
                    {
                        var select = field.Controls[0];
                        var options = select.Locator("option");
                        var matches = new List<(string? Value, string Label)>();
                        if (PersonalProfile.IsReferralSourceQuestion(field.Question))
                        {
                            for (var index = 0; index < await options.CountAsync(); index++)
                            {
                                var option = options.Nth(index);
                                if (await option.IsDisabledAsync())
                                {
                                    continue;
                                }
                                var label = (await option.InnerTextAsync()).Trim();
                                var value = await option.GetAttributeAsync("value");
                                var normLabel = NormalizeOrderedOption(label);
                                if (string.IsNullOrWhiteSpace(normLabel) ||
                                    string.IsNullOrWhiteSpace(value) ||
                                    normLabel is "select" or "select one" or "select an option" or "please select" or
                                        "please select one" or "choose" or "choose one" or "choose an option")
                                {
                                    continue;
                                }
                                matches.Add((value, label));
                                break;
                            }
                        }
                        else
                        {
                            for (var index = 0; index < await options.CountAsync(); index++)
                            {
                                var option = options.Nth(index);
                                var label = (await option.InnerTextAsync()).Trim();
                                var value = await option.GetAttributeAsync("value");
                                if (IsAnswerMatch(answer, label) || IsAnswerMatch(answer, value ?? ""))
                                {
                                    matches.Add((value, label));
                                }
                            }
                            if (matches.Count > 1)
                            {
                                var exact = matches.Where(m => NormalizeOrderedOption(m.Label) == NormalizeOrderedOption(answer)).ToList();
                                if (exact.Count == 1) matches = exact;
                            }
                        }

                        if (matches.Count != 1)
                        {
                            return false;
                        }
                        if (matches[0].Value is not null)
                        {
                            await select.SelectOptionAsync(new SelectOptionValue { Value = matches[0].Value });
                        }
                        else
                        {
                            await select.SelectOptionAsync(new SelectOptionValue { Label = matches[0].Label });
                        }
                        return true;
                    }

                    if (field.Type == "checkbox")
                    {
                        var normalizedAnswer = AnswerMatcher.Normalize(answer);
                        var shouldCheck = normalizedAnswer is "yes" or "true" or "agree";
                        if (!shouldCheck && normalizedAnswer is not ("no" or "false"))
                        {
                            return false;
                        }

                        var checkbox = field.Controls[0];
                        if (shouldCheck != await checkbox.IsCheckedAsync())
                        {
                            if (await checkbox.IsVisibleAsync())
                            {
                                if (shouldCheck)
                                {
                                    await checkbox.CheckAsync();
                                }
                                else
                                {
                                    await checkbox.UncheckAsync();
                                }
                            }
                            else
                            {
                                var label = checkbox.Locator("xpath=ancestor::label[1]");
                                if (await label.CountAsync() == 0 || !await label.IsVisibleAsync())
                                {
                                    return false;
                                }
                                await label.ClickAsync();
                            }
                        }
                        return await checkbox.IsCheckedAsync() == shouldCheck;
                    }

                    if (field.Controls.Count != 1)
                    {
                        return false;
                    }

                    var textField = field.Controls[0];
                    if (string.Equals(await textField.GetAttributeAsync("type"), "number", StringComparison.OrdinalIgnoreCase))
                    {
                        var numericAnswer = Regex.Replace(answer, @"[^\d.\-]", "");
                        if (numericAnswer.Length == 0)
                        {
                            return false;
                        }
                        await textField.FillAsync(numericAnswer);
                    }
                    else
                    {
                        await textField.FillAsync(answer);
                    }
                    return true;
                }

            if (await submitButton.CountAsync() > 0 && await submitButton.First.IsVisibleAsync())
            {
                if (IsDiagnosticRun)
                {
                    return await WaitForManualSubmissionAsync(modal, page, cancellationToken);
                }

                return await SubmitEasyApplyReviewAsync(modal, submitButton.First, page, cancellationToken);
            }

            var reviewButton = modal.GetByRole(AriaRole.Button, new() { Name = "Review", Exact = true });
            if (await reviewButton.CountAsync() > 0 && await reviewButton.IsVisibleAsync())
            {
                await reviewButton.ClickAsync();
                reviewReached = true;
                await page.WaitForTimeoutAsync(350);
                continue;
            }

            var nextButton = modal.GetByRole(AriaRole.Button, new() { Name = "Next", Exact = true });
            if (await nextButton.CountAsync() > 0 && await nextButton.IsVisibleAsync())
            {
                await nextButton.ClickAsync();
                await page.WaitForTimeoutAsync(350);
                continue;
            }

            await CloseModalAsync(modal, page);
            return ApplyResult.UnsupportedDialog;
        }

        await CloseModalAsync(modal, page);
        return ApplyResult.UnsupportedDialog;
    }

    private static async Task<bool> SelectNewestResumeAsync(ILocator modal, string? preferredFileName = null)
    {
        var radios = modal.Locator("input[type='radio']");
        var count = await radios.CountAsync();
        if (count == 0)
        {
            return true;
        }

        var chosenIndex = 0;
        var matchedPreferred = false;
        DateTime newestDate = DateTime.MinValue;
        var allResumesHaveDates = true;
        for (var i = 0; i < count; i++)
        {
            var radio = radios.Nth(i);
            var text = await ReadControlLabelAsync(radio);

            if (!string.IsNullOrWhiteSpace(preferredFileName) &&
                text.Contains(preferredFileName, StringComparison.OrdinalIgnoreCase))
            {
                chosenIndex = i;
                matchedPreferred = true;
                break;
            }

            if (!TryGetResumeDate(text, out var date))
            {
                allResumesHaveDates = false;
            }
            else if (date > newestDate)
            {
                newestDate = date;
                chosenIndex = i;
            }
        }

        if (!matchedPreferred && !allResumesHaveDates)
        {
            chosenIndex = 0;
        }

        var chosen = radios.Nth(chosenIndex);
        var chosenId = await chosen.GetAttributeAsync("id");
        var chosenForLabel = string.IsNullOrWhiteSpace(chosenId) ? null : chosen.Page.Locator($"label[for={JsonSerializer.Serialize(chosenId)}]");
        if (await NoTimeoutPlaywright.SafeCheckAsync(chosen, chosenForLabel))
        {
            return true;
        }

        var label = chosen.Locator("xpath=ancestor::label[1]");
        if (await label.CountAsync() > 0 && await label.IsVisibleAsync())
        {
            await label.ClickAsync();
            return true;
        }

        var parent = chosen.Locator("xpath=..");
        if (await parent.CountAsync() > 0 && await parent.IsVisibleAsync())
        {
            await parent.ClickAsync();
            return true;
        }

        return false;
    }

    private static bool IsFollowCompanyCheckbox(string labelText, string checkboxId) =>
        checkboxId.Contains("follow-company", StringComparison.OrdinalIgnoreCase) ||
        Regex.IsMatch(
            labelText ?? "",
            @"follow.*(?:company|stay up to date|their page)|company.*follow",
            RegexOptions.IgnoreCase);

    private static async Task ScrollModalToBottomAsync(ILocator modal)
    {
        try
        {
            await modal.EvaluateAsync(
                """
                root => {
                    const scrollTarget = el => {
                        if (el && el.scrollHeight > el.clientHeight + 5) {
                            el.scrollTop = el.scrollHeight;
                        }
                    };
                    scrollTarget(root);
                    for (const child of root.querySelectorAll('*')) {
                        const style = window.getComputedStyle(child);
                        if ((style.overflowY === 'auto' || style.overflowY === 'scroll') && child.scrollHeight > child.clientHeight + 5) {
                            child.scrollTop = child.scrollHeight;
                        }
                    }
                }
                """);
        }
        catch (PlaywrightException)
        {
        }
    }

    private static async Task UncheckFollowCompanyCheckboxAsync(ILocator modal, IPage page)
    {
        try
        {
            var checkboxes = modal.Locator("input[type='checkbox']");
            var count = await checkboxes.CountAsync();
            for (var i = 0; i < count; i++)
            {
                var checkbox = checkboxes.Nth(i);
                var labelText = await ReadControlLabelAsync(checkbox);
                var checkboxId = await checkbox.GetAttributeAsync("id") ?? "";
                if (!IsFollowCompanyCheckbox(labelText, checkboxId))
                {
                    continue;
                }

                await NoTimeoutPlaywright.SafeScrollIntoViewAsync(checkbox);
                if (!await checkbox.IsCheckedAsync())
                {
                    Console.WriteLine($"  '{labelText}' is already unchecked.");
                    continue;
                }

                // Prefer clicking the visible associated label first (handles LinkedIn custom checkboxes cleanly).
                var uncheckedOk = false;
                if (!string.IsNullOrWhiteSpace(checkboxId))
                {
                    var forLabel = page.Locator($"label[for={JsonSerializer.Serialize(checkboxId)}]");
                    if (await forLabel.CountAsync() > 0 && await forLabel.First.IsVisibleAsync())
                    {
                        await NoTimeoutPlaywright.SafeScrollIntoViewAsync(forLabel.First);
                        await forLabel.First.ClickAsync(new LocatorClickOptions { Force = true });
                        uncheckedOk = !await checkbox.IsCheckedAsync();
                    }
                }

                if (!uncheckedOk)
                {
                    var ancestorLabel = checkbox.Locator("xpath=ancestor::label[1]");
                    if (await ancestorLabel.CountAsync() > 0 && await ancestorLabel.First.IsVisibleAsync())
                    {
                        await NoTimeoutPlaywright.SafeScrollIntoViewAsync(ancestorLabel.First);
                        await ancestorLabel.First.ClickAsync(new LocatorClickOptions { Force = true });
                        uncheckedOk = !await checkbox.IsCheckedAsync();
                    }
                }

                if (!uncheckedOk)
                {
                    await checkbox.UncheckAsync(new LocatorUncheckOptions { Force = true });
                    uncheckedOk = !await checkbox.IsCheckedAsync();
                }

                if (uncheckedOk)
                {
                    Console.WriteLine($"  Unchecked '{labelText}'.");
                }
                else
                {
                    Console.WriteLine($"  Could not uncheck '{labelText}'; continuing to submit.");
                }
            }
        }
        catch (PlaywrightException ex)
        {
            Console.WriteLine($"  Could not adjust Follow company checkbox ({ex.Message}); continuing.");
        }
    }

    private static async Task<ApplyResult> SubmitEasyApplyReviewAsync(
        ILocator modal,
        ILocator submitButton,
        IPage page,
        CancellationToken cancellationToken)
    {
        await ScrollModalToBottomAsync(modal);
        await page.WaitForTimeoutAsync(250);
        await UncheckFollowCompanyCheckboxAsync(modal, page);
        await ScrollModalToBottomAsync(modal);
        await NoTimeoutPlaywright.SafeScrollIntoViewAsync(submitButton);
        await page.WaitForTimeoutAsync(200);

        Console.WriteLine("  Clicking 'Submit application'...");
        await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, submitButton, "LinkedIn", null, cancellationToken);

        for (var check = 0; check < 20; check++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (page.IsClosed)
            {
                return ApplyResult.ManualReviewPending;
            }

            var bodyText = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
            var modalVisible = await modal.IsVisibleAsync();
            var modalConfirms = modalVisible && ContainsConfirmation(await modal.InnerTextAsync());
            if (modalConfirms || ContainsConfirmation(bodyText))
            {
                Console.WriteLine("  Application submission was confirmed.");
                await CloseCompletedModalAsync(modal, page);
                return ApplyResult.Submitted;
            }

            await page.WaitForTimeoutAsync(500);
        }

        Console.WriteLine("  Submission confirmation was not detected automatically after clicking Submit application.");
        return await WaitForManualSubmissionAsync(modal, page, cancellationToken);
    }

    private static async Task<ApplyResult> WaitForManualSubmissionAsync(
        ILocator modal,
        IPage page,
        CancellationToken cancellationToken)
    {
        Console.WriteLine();
        Console.WriteLine("Review the application in the browser. The app will not submit it.");
        Console.WriteLine("Submit manually if you choose to proceed, then press Enter here so the app can verify success (auto-skips after 30 minutes).");
        var manualResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
        if (manualResult.TimedOut || manualResult.EndOfStream || manualResult.Value is null)
        {
            return ApplyResult.ManualReviewPending;
        }

        for (var check = 0; check < 20; check++)
        {
            if (page.IsClosed)
            {
                return ApplyResult.ManualReviewPending;
            }

            var bodyText = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
            var modalConfirms = await modal.IsVisibleAsync() &&
                ContainsConfirmation(await modal.InnerTextAsync());
            if (modalConfirms || ContainsConfirmation(bodyText))
            {
                await CloseCompletedModalAsync(modal, page);
                return ApplyResult.Submitted;
            }

            await page.WaitForTimeoutAsync(500);
        }

        Console.WriteLine("No submission confirmation was detected. Leaving the application open for manual review.");
        return ApplyResult.ManualReviewPending;
    }

    private static async Task DismissStaleLinkedInDialogsAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var visibleDialog = await FindVisibleEasyApplyModalAsync(page);
            if (visibleDialog is null)
            {
                return;
            }

            await CloseModalAsync(visibleDialog, page);
            await page.WaitForTimeoutAsync(250);
        }
    }

    private static async Task CloseModalAsync(ILocator modal, IPage page)
    {
        var dismiss = modal.Locator("button.artdeco-modal__dismiss, button[aria-label*='Dismiss' i], button[aria-label*='Close' i]");
        if (await dismiss.CountAsync() > 0 && await dismiss.First.IsVisibleAsync())
        {
            await dismiss.First.ClickAsync(new LocatorClickOptions { Force = true });
        }
        else
        {
            var dismissByRole = modal.GetByRole(AriaRole.Button, new() { NameRegex = new Regex(@"^\s*(Dismiss|Close)\s*$", RegexOptions.IgnoreCase) });
            if (await dismissByRole.CountAsync() > 0 && await dismissByRole.First.IsVisibleAsync())
            {
                await dismissByRole.First.ClickAsync(new LocatorClickOptions { Force = true });
            }
            else
            {
                await page.Keyboard.PressAsync("Escape");
            }
        }

        for (var wait = 0; wait < 6; wait++)
        {
            await page.WaitForTimeoutAsync(250);
            var discard = page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex(@"^\s*Discard\s*$", RegexOptions.IgnoreCase) });
            if (await discard.CountAsync() > 0 && await discard.First.IsVisibleAsync())
            {
                await discard.First.ClickAsync(new LocatorClickOptions { Force = true });
                await page.WaitForTimeoutAsync(250);
                break;
            }
            if (!await modal.IsVisibleAsync())
            {
                break;
            }
        }
    }

    private static async Task CloseCompletedModalAsync(ILocator modal, IPage page)
    {
        var done = modal.GetByRole(AriaRole.Button, new() { Name = "Done", Exact = true });
        if (await done.CountAsync() > 0 && await done.IsVisibleAsync())
        {
            await done.ClickAsync();
        }
        else
        {
            await CloseModalAsync(modal, page);
        }
    }

    private static bool TryGetResumeDate(string text, out DateTime date)
    {
        var dateMatch = DatePattern.Match(text);
        if (dateMatch.Success && DateTime.TryParse(dateMatch.Value, out date))
        {
            return true;
        }

        var relativeMatch = Regex.Match(
            text,
            @"\b(?:(today)|(yesterday)|(\d+)\s+(day|week|month|year)s?\s+ago)\b",
            RegexOptions.IgnoreCase);
        if (relativeMatch.Success)
        {
            date = DateTime.Now;
            if (relativeMatch.Groups[2].Success)
            {
                date = date.AddDays(-1);
                return true;
            }

            if (!relativeMatch.Groups[1].Success)
            {
                var amount = int.Parse(relativeMatch.Groups[3].Value);
                date = relativeMatch.Groups[4].Value.ToLowerInvariant() switch
                {
                    "day" => date.AddDays(-amount),
                    "week" => date.AddDays(-7 * amount),
                    "month" => date.AddMonths(-amount),
                    "year" => date.AddYears(-amount),
                    _ => date
                };
            }

            return true;
        }

        date = DateTime.MinValue;
        return false;
    }

    private static async Task<string> ReadControlLabelAsync(ILocator control)
    {
        return await control.EvaluateAsync<string>(
            """
            element => {
                const clean = t => (t || "").replace(/\s+/g, " ").trim();
                const labels = Array.from(element.labels || []).map(l => clean(l.innerText || l.textContent)).filter(Boolean).join(" ");
                if (labels) return labels;
                if (element.id) {
                    const forLbl = document.querySelector(`label[for="${CSS.escape(element.id)}"]`);
                    if (forLbl && clean(forLbl.innerText)) return clean(forLbl.innerText);
                }
                const ancLbl = element.closest("label");
                if (ancLbl && clean(ancLbl.innerText)) return clean(ancLbl.innerText);
                if (element.nextElementSibling && clean(element.nextElementSibling.innerText)) {
                    return clean(element.nextElementSibling.innerText);
                }
                let node = element.parentElement;
                for (let depth = 0; node && depth < 4 && node !== document.body; depth++, node = node.parentElement) {
                    const radios = node.querySelectorAll("input[type='radio'], input[type='checkbox']");
                    if (radios.length > 1) break;
                    const txt = clean(node.innerText || node.textContent);
                    if (txt) return txt;
                }
                return "";
            }
            """);
    }

    private static bool ContainsAppliedMarker(string text) =>
        Regex.IsMatch(text, @"\b(applied|application submitted)\b", RegexOptions.IgnoreCase);

    private static bool ContainsConfirmation(string text) =>
        Regex.IsMatch(text, @"application (was )?(submitted|sent)|your application has been sent|application submitted", RegexOptions.IgnoreCase);

    private static string FirstNonEmptyLine(string text) =>
        text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? "Untitled listing";

    private static async Task<HashSet<string>> LoadListingIdsAsync(string path)
    {
        if (!File.Exists(path))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        await using var stream = File.OpenRead(path);
        var values = await JsonSerializer.DeserializeAsync<List<string>>(stream);
        return new HashSet<string>(values ?? [], StringComparer.Ordinal);
    }

    private static async Task<HashSet<string>> LoadLegacyAppliedJobIdsAsync(string path)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            return ids;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            using var document = await JsonDocument.ParseAsync(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return ids;
            }

            foreach (var entry in document.RootElement.EnumerateObject())
            {
                if (entry.Name.All(char.IsDigit) &&
                    entry.Value.ValueKind == JsonValueKind.Object &&
                    entry.Value.TryGetProperty("submitted_at", out var submittedAt) &&
                    submittedAt.ValueKind == JsonValueKind.String)
                {
                    ids.Add(entry.Name);
                }
            }
        }
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"Could not import the previous application history from {path}: {ex.Message}");
        }

        return ids;
    }

    private static bool ShouldSkipApplicationUrl(string url) =>
        SkippedApplicationUrl.IsMatch(url) || ChromeExtensionJobExclusion.IsChromeExtensionPlatformUrl(url);

    private static async Task SaveListingIdsAsync(string path, HashSet<string> appliedJobs)
    {
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, appliedJobs.OrderBy(id => id).ToList(), JsonOptions);
    }

    private enum ApplyResult
    {
        Submitted,
        UnsupportedQuestion,
        UnsupportedDialog,
        UnconfirmedSubmission,
        ManualReviewPending,
        WaitInterrupted
    }

    private sealed record PendingAnswerField(
        string Question,
        string Type,
        IReadOnlyList<ILocator> Controls);

    private sealed record ExternalApplyLink(Uri Destination);
}
