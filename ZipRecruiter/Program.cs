using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

internal static class Program
{
    private const string SearchUrl =
        "https://www.ziprecruiter.com/jobs-search?search=software+engineer&location=USA&location_explicitly_set=true&radius=1&days=30&refine_by_employment=&refine_by_location_type=only_remote&refine_by_salary=&refine_by_salary_ceil=&refine_by_apply_type=&refine_by_experience_level=&seniority_filters_explicitly_set=&apply_types_explicitly_set=&employment_types_explicitly_set=&location_types_explicitly_set=true&radius_explicitly_set=&lk=umj9nT7X8QzPUUFCMvhLVQ";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Regex SkippedApplicationHost = new(@"myworkdayjobs|talenthop|bestjobtool", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ApplyButtonName = new(
        @"^\s*(?:1[\s-]?click\s+apply|quick\s+apply|easy\s+apply|start\s+application|begin\s+application|apply(?:\s+(?:now|here|online|directly|externally|with\s+resume|on\s+company\s+(?:site|website)|for\s+(?:this\s+)?(?:role|job|position)|to\s+(?:this\s+)?(?:role|job|position)))?)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PreferredSubmitButtonName = new(
        @"^\s*(?:submit(?:\s+application)?|send(?:\s+application)?|finish(?:\s+application)?|complete\s+application)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SubmitButtonName = new(
        @"^\s*(?:submit(?:\s+application)?|send(?:\s+application)?|apply(?:\s+now)?|finish(?:\s+application)?|complete\s+application)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NextButtonName = new(@"^\s*(?:next|continue|review|proceed|save\s+and\s+continue)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AgreementButtonName = new(
        @"^\s*(?:i\s+)?(?:agree|accept|acknowledge|consent)(?:\s+(?:(?:and|&)\s+(?:continue|proceed)|to\s+(?:the\s+)?(?:terms|agreement|policy|continue|proceed)))?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ConfirmationText = new(
        @"application (?:has been|was) (?:submitted|sent|received)|thank(?:s| you) for applying|we have received your application|successfully submitted|your application is on its way|you(?:'ve| have) applied|applied with 1-click|quick apply sent",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NonUsLocationPattern = new(
        @"\b(?:canada|uk|united\s+kingdom|england|scotland|wales|ireland|europe|emea|apac|latam|germany|france|spain|poland|netherlands|india|australia|mexico|brazil|singapore|israel|japan|outside\s+(?:the\s+)?us|non[\s-]?us)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex UsLocationIndicator = new(
        @"\b(?:us|usa|u\.s\.a?\.?|united\s+states|al|ak|az|ar|ca|co|ct|de|dc|fl|ga|hi|id|il|in|ia|ks|ky|la|me|md|ma|mi|mn|ms|mo|mt|ne|nv|nh|nj|nm|ny|nc|nd|oh|ok|or|pa|ri|sc|sd|tn|tx|ut|vt|va|wa|wv|wi|wy)\b",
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
            "ZipRecruiterJobSearch");
        var profileDirectory = Path.Combine(dataDirectory, "PlaywrightProfile");
        var appliedJobsPath = Path.Combine(dataDirectory, "applied-jobs.json");
        var personalProfilePath = PersonalProfile.FindPath(Environment.CurrentDirectory, AppContext.BaseDirectory);
        var personalProfile = await PersonalProfile.LoadAsync(personalProfilePath);
        var projectRoot = Path.GetDirectoryName(personalProfilePath)!;
        using var logTee = ConsoleLogTee.Attach(projectRoot, "ZipRecruiter");
        var runnerDirectory = Path.Combine(projectRoot, "ZipRecruiter");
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
        Console.WriteLine("The browser profile is local to your Windows account. Sign in to ZipRecruiter if prompted.");

        IPlaywright? playwright = null;
        IBrowserContext? context = null;
        ResumeTailorService? resumeTailor = null;
        TaskCompletionSource? browserClosed = null;
        IPage? activePage = null;
        var keepOpenReason = "ZipRecruiter runner finished.";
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
            await searchPage.WaitForTimeoutAsync(2000);
            if (!await PauseForManualHumanVerificationAsync(searchPage, projectRoot, cancellation.Token))
            {
                keepOpenReason = "ZipRecruiter paused at a human verification check.";
                return 0;
            }
            await CookieBannerAssistant.DismissIfPresentAsync(searchPage, maxAttempts: 4);
            await WaitForSignInIfRedirectedAsync(searchPage, projectRoot, cancellation.Token);

            var scannedThisRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (!searchPage.IsClosed)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (!await PauseForManualHumanVerificationAsync(searchPage, projectRoot, cancellation.Token))
                {
                    keepOpenReason = "ZipRecruiter paused at a human verification check.";
                    break;
                }
                await WaitForSignInIfRedirectedAsync(searchPage, projectRoot, cancellation.Token);

                var listings = await WaitForListingsAsync(searchPage, TimeSpan.FromSeconds(15), cancellation.Token);
                if (listings.Count == 0 && await IsHumanVerificationGateAsync(searchPage))
                {
                    continue;
                }
                if (listings.Count == 0)
                {
                    await ReportListingDiagnosticsAsync(searchPage);
                    await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(searchPage, projectRoot, "ZipRecruiter", "No job listings found on search page");
                    if (Console.IsInputRedirected)
                    {
                        keepOpenReason = "ZipRecruiter paused: no job listings detected on the search page.";
                        Console.WriteLine(keepOpenReason);
                        return 0;
                    }

                    Console.WriteLine("Complete any verification or sign-in in Chrome, then press Enter to scan again (or type Q and Enter to exit).");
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
                    if (!string.IsNullOrWhiteSpace(listing.Url) && ShouldSkipApplicationUrl(listing.Url))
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
                    if (!IsEligibleZipRecruiterLocation(listing.Location))
                    {
                        Console.WriteLine($"Skipping non-US / non-remote listing ('{listing.Location}'): {listing.DisplayName}");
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
                    Console.WriteLine($"Selecting: {listing.DisplayName} ({(string.IsNullOrWhiteSpace(listing.Location) ? "Remote" : listing.Location)})");

                    IPage? jobPage = null;
                    IPage? applicationPopup = null;
                    var openedOwnJobTab = false;
                    var keepCurrentJobTabs = false;
                    try
                    {
                        activePage = searchPage;
                        var selectedInPane = await SelectCardInSearchPaneAsync(searchPage, listing);
                        if (selectedInPane)
                        {
                            await searchPage.WaitForTimeoutAsync(1200);
                            await CookieBannerAssistant.DismissIfPresentAsync(searchPage, maxAttempts: 2);
                            jobPage = searchPage;
                        }
                        else if (!string.IsNullOrWhiteSpace(listing.Url))
                        {
                            jobPage = await context.NewPageAsync();
                            openedOwnJobTab = true;
                            NoTimeoutPlaywright.Configure(jobPage);
                            activePage = jobPage;
                            await jobPage.GotoAsync(listing.Url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                            await jobPage.WaitForTimeoutAsync(1500);
                            await CookieBannerAssistant.DismissIfPresentAsync(jobPage, maxAttempts: 3);
                        }
                        else
                        {
                            Console.WriteLine($"Could not select or open listing: {listing.DisplayName}");
                            continue;
                        }

                        if (ShouldSkipApplicationUrl(jobPage.Url))
                        {
                            Console.WriteLine($"Skipping excluded application URL after navigation: {jobPage.Url}");
                            continue;
                        }

                        var detailLocation = await ReadDetailLocationAsync(jobPage, selectedInPane);
                        if (!string.IsNullOrWhiteSpace(detailLocation) && !IsEligibleZipRecruiterLocation(detailLocation))
                        {
                            Console.WriteLine($"Skipping non-US / non-remote listing from detail pane ('{detailLocation}'): {listing.DisplayName}");
                            continue;
                        }

                        var detailAlreadyApplied = await IsDetailAlreadyAppliedAsync(jobPage, selectedInPane);
                        if (detailAlreadyApplied)
                        {
                            Console.WriteLine($"Detail pane already shows Applied: {listing.DisplayName}");
                            appliedJobs.Add(listing.Key);
                            await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                            continue;
                        }

                        var detailPaneText = await ReadDetailPaneTextAsync(jobPage, selectedInPane);
                        var salaryCheckText = !string.IsNullOrWhiteSpace(listing.CardText)
                            ? $"{listing.CardText}\n{detailPaneText}"
                            : detailPaneText;
                        if (!MinimumSalaryFilter.MeetsMinimumSalary(salaryCheckText, out var verifiedMinSalary, out var verifiedMaxSalary, out var verifiedSalarySnippet))
                        {
                            var reason = verifiedMaxSalary > 0
                                ? $"{verifiedSalarySnippet} (max ${verifiedMaxSalary:N0})"
                                : verifiedSalarySnippet;
                            Console.WriteLine($"Skipping listing with salary range below ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0} ({reason}): {listing.DisplayName}");
                            continue;
                        }
                        Console.WriteLine(string.IsNullOrWhiteSpace(verifiedSalarySnippet)
                            ? $"No USD salary listed; proceeding under ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0} range-or-unlisted rule."
                            : $"Verified salary includes/exceeds ${MinimumSalaryFilter.MinimumAnnualSalaryUsd:N0}: {verifiedSalarySnippet} (${verifiedMinSalary:N0}–${verifiedMaxSalary:N0})");

                        var applyControls = await FindVisibleApplyControlsAsync(jobPage, selectedInPane);
                        if (applyControls.Count == 0)
                        {
                            Console.WriteLine($"No Apply control was found for {listing.DisplayName}; leaving for inspection.");
                            await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(jobPage, projectRoot, "ZipRecruiter", $"No Apply control found for {listing.DisplayName}");
                            continue;
                        }

                        var primaryApply = applyControls[0];
                        var applyLabel = await ReadControlTextAsync(primaryApply);
                        var isQuickApply = Regex.IsMatch(applyLabel, @"1[\s-]?click|quick\s+apply|easy\s+apply", RegexOptions.IgnoreCase);

                        TailoredResumeArtifact? tailoredResume = null;
                        if (resumeTailor is not null && !isQuickApply)
                        {
                            var (jdText, extractedCompany) = await JobDescriptionExtractor.ExtractFromPageAsync(jobPage, "ZipRecruiter", listing.Title);
                            var effectiveCompany = string.IsNullOrWhiteSpace(listing.Company) ? extractedCompany : listing.Company;
                            tailoredResume = await resumeTailor.TailorForJobAsync(
                                new JobTailoringContext("ZipRecruiter", listing.Title, effectiveCompany, jobPage.Url, jdText),
                                cancellation.Token);
                        }

                        var effectiveResumeText = tailoredResume?.MarkdownText ?? resumeText;
                        Console.WriteLine($"Clicking '{applyLabel}' for {listing.DisplayName}...");
                        var pagesBeforeApply = context.Pages.ToHashSet();
                        var urlBeforeApply = jobPage.Url;

                        await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(
                            jobPage,
                            primaryApply,
                            "ZipRecruiter",
                            projectRoot,
                            cancellation.Token);

                        applicationPopup = await WaitForPostApplyNavigationAsync(
                            context,
                            jobPage,
                            pagesBeforeApply,
                            isQuickApply,
                            cancellation.Token);
                        if (applicationPopup is not null)
                        {
                            Console.WriteLine($"Application opened in a separate browser tab: {applicationPopup.Url}");
                        }

                        var applicationPage = applicationPopup ?? jobPage;
                        activePage = applicationPage;

                        if (ShouldSkipApplicationUrl(applicationPage.Url))
                        {
                            Console.WriteLine($"Skipping excluded application URL: {applicationPage.Url}");
                            continue;
                        }

                        await WaitForSignInIfRedirectedAsync(applicationPage, projectRoot, cancellation.Token);
                        await CookieBannerAssistant.DismissIfPresentAsync(applicationPage, maxAttempts: 3);

                        // If it stayed on ZipRecruiter (1-Click / Quick Apply / inline modal), handle the modal/confirmation flow.
                        if (IsZipRecruiterHost(applicationPage.Url))
                        {
                            var quickOutcome = await CompleteZipRecruiterQuickApplyAsync(
                                applicationPage,
                                listing,
                                personalProfile,
                                string.IsNullOrWhiteSpace(effectiveResumeText) ? null : localModel,
                                effectiveResumeText,
                                tailoredResume?.PdfPath,
                                projectRoot,
                                cancellation.Token);

                            // Re-check in case a late popup opened or the page redirected off ZipRecruiter while checking the modal.
                            var latePopup = context.Pages.FirstOrDefault(p => !pagesBeforeApply.Contains(p) && !p.IsClosed && p != applicationPopup);
                            if (latePopup is not null)
                            {
                                NoTimeoutPlaywright.Configure(latePopup);
                                await WaitForRedirectSettleAsync(latePopup, cancellation.Token);
                                applicationPopup = latePopup;
                                applicationPage = latePopup;
                                activePage = latePopup;
                                Console.WriteLine($"Application redirected to a new tab: {applicationPage.Url}");
                            }

                            if (!IsZipRecruiterHost(applicationPage.Url))
                            {
                                // Fell through from ZipRecruiter redirect to an external company site — continue below.
                            }
                            else if (quickOutcome == ApplicationOutcome.SubmittedConfirmed)
                            {
                                appliedJobs.Add(listing.Key);
                                await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                                Console.WriteLine($"ZipRecruiter confirmed application for {listing.DisplayName}. Recorded as applied.");
                                await DismissConfirmationModalIfPresentAsync(applicationPage);
                                continue;
                            }
                            else if (quickOutcome == ApplicationOutcome.TimedOutWaitingForInput)
                            {
                                keepCurrentJobTabs = true;
                                Console.WriteLine($"Keeping tab open for {listing.DisplayName} and moving on to the next listing after 30 minutes without input.");
                                continue;
                            }
                            else if (quickOutcome == ApplicationOutcome.NeedsManual)
                            {
                                Console.WriteLine("Quick Apply modal needs your input; leaving it open for review.");
                            }
                        }

                        var continueFilling = true;
                        while (continueFilling)
                        {
                            continueFilling = false;
                            if (!IsZipRecruiterHost(applicationPage.Url))
                            {
                                if (ShouldSkipApplicationUrl(applicationPage.Url))
                                {
                                    Console.WriteLine($"Skipping excluded application URL: {applicationPage.Url}");
                                    break;
                                }

                                // External ATS / company site — tailor resume now if we skipped tailoring earlier.
                                if (tailoredResume is null && resumeTailor is not null)
                                {
                                    var (jdText, extractedCompany) = await JobDescriptionExtractor.ExtractFromPageAsync(applicationPage, "ZipRecruiter", listing.Title);
                                    var effectiveCompany = string.IsNullOrWhiteSpace(listing.Company) ? extractedCompany : listing.Company;
                                    tailoredResume = await resumeTailor.TailorForJobAsync(
                                        new JobTailoringContext("ZipRecruiter", listing.Title, effectiveCompany, applicationPage.Url, jdText),
                                        cancellation.Token);
                                    effectiveResumeText = tailoredResume?.MarkdownText ?? resumeText;
                                }

                                var externalOutcome = await CompleteExternalApplicationAsync(
                                    applicationPage,
                                    listing,
                                    personalProfile,
                                    string.IsNullOrWhiteSpace(effectiveResumeText) ? null : localModel,
                                    effectiveResumeText,
                                    tailoredResume?.PdfPath,
                                    projectRoot,
                                    cancellation.Token);

                                if (externalOutcome == ApplicationOutcome.SubmittedConfirmed)
                                {
                                    appliedJobs.Add(listing.Key);
                                    await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                                    Console.WriteLine($"Employer confirmed the application for {listing.DisplayName}. Recorded as applied.");
                                    break;
                                }
                                if (externalOutcome == ApplicationOutcome.TimedOutWaitingForInput)
                                {
                                    keepCurrentJobTabs = true;
                                    Console.WriteLine($"Keeping tab open for {listing.DisplayName} and moving on to the next listing after 30 minutes without input.");
                                    break;
                                }
                                if (externalOutcome == ApplicationOutcome.NeedsManual)
                                {
                                    Console.WriteLine("Some fields need your input; leaving the application tab open for review.");
                                }
                                else if (externalOutcome == ApplicationOutcome.SubmittedUnconfirmed)
                                {
                                    Console.WriteLine("Submit was clicked, but no confirmation message was detected. Check the open tab before recording it.");
                                    await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(applicationPage, projectRoot, "ZipRecruiter", $"Submitted unconfirmed for {listing.DisplayName}");
                                }
                            }

                            if (Console.IsInputRedirected)
                            {
                                keepCurrentJobTabs = true;
                                Console.WriteLine($"Leaving application open for {listing.DisplayName} and continuing to the next listing (non-interactive console).");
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
                                applicationPage = newestTab ?? (!applicationPage.IsClosed ? applicationPage : jobPage);
                                if (!applicationPage.IsClosed)
                                {
                                    await applicationPage.BringToFrontAsync();
                                }
                                Console.WriteLine("Continuing to fill out the application...");
                                if (IsZipRecruiterHost(applicationPage.Url))
                                {
                                    var retryQuick = await CompleteZipRecruiterQuickApplyAsync(
                                        applicationPage,
                                        listing,
                                        personalProfile,
                                        string.IsNullOrWhiteSpace(effectiveResumeText) ? null : localModel,
                                        effectiveResumeText,
                                        tailoredResume?.PdfPath,
                                        projectRoot,
                                        cancellation.Token);
                                    if (retryQuick == ApplicationOutcome.SubmittedConfirmed)
                                    {
                                        appliedJobs.Add(listing.Key);
                                        await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                                        Console.WriteLine($"ZipRecruiter confirmed application for {listing.DisplayName}. Recorded as applied.");
                                        await DismissConfirmationModalIfPresentAsync(applicationPage);
                                        break;
                                    }
                                    if (retryQuick == ApplicationOutcome.TimedOutWaitingForInput)
                                    {
                                        keepCurrentJobTabs = true;
                                        break;
                                    }
                                }
                                continueFilling = true;
                                continue;
                            }
                            if (action?.Equals("A", StringComparison.OrdinalIgnoreCase) == true)
                            {
                                appliedJobs.Add(listing.Key);
                                await SaveAppliedJobsAsync(appliedJobsPath, appliedJobs);
                                Console.WriteLine("Recorded as applied.");
                                if (IsZipRecruiterHost(applicationPage.Url))
                                {
                                    await DismissConfirmationModalIfPresentAsync(applicationPage);
                                }
                            }
                            else if (action?.Equals("S", StringComparison.OrdinalIgnoreCase) == true)
                            {
                                Console.WriteLine("Skipped without recording.");
                                if (IsZipRecruiterHost(applicationPage.Url))
                                {
                                    await DismissConfirmationModalIfPresentAsync(applicationPage);
                                }
                            }
                            else if (action is null)
                            {
                                keepCurrentJobTabs = true;
                                keepJobPagesForTroubleshooting = true;
                                keepOpenReason = $"Console input ended while reviewing {listing.DisplayName}.";
                                return 0;
                            }
                        }

                        if (!openedOwnJobTab && applicationPopup is null &&
                            !string.Equals(searchPage.Url, urlBeforeApply, StringComparison.OrdinalIgnoreCase) &&
                            !IsZipRecruiterSearchUrl(searchPage.Url))
                        {
                            await searchPage.GotoAsync(SearchUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                            await searchPage.WaitForTimeoutAsync(1200);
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
                        if (!keepCurrentJobTabs && !keepJobPagesForTroubleshooting && openedOwnJobTab && jobPage is not null && !jobPage.IsClosed)
                        {
                            await jobPage.CloseAsync();
                        }
                    }
                }

                var loadedMore = await PaginateOrScrollAsync(searchPage, scannedThisRun);
                if (loadedMore)
                {
                    continue;
                }

                if (Console.IsInputRedirected)
                {
                    keepOpenReason = $"ZipRecruiter finished scanning {scannedThisRun.Count} listing(s).";
                    Console.WriteLine(keepOpenReason);
                    break;
                }

                Console.WriteLine();
                Console.WriteLine("Scan finished. Scroll or advance pages in the ZipRecruiter tab, then press Enter to scan new results.");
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
            Console.Error.WriteLine("ZipRecruiter runner failed with an exception:");
            Console.Error.WriteLine(ex.ToString());
            await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(activePage, projectRoot, "ZipRecruiter", $"Unhandled exception: {ex.Message}");
            keepOpenReason = "ZipRecruiter runner stopped after an error.";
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

    private static bool IsZipRecruiterHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Host.EndsWith("ziprecruiter.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsZipRecruiterSearchUrl(string url) =>
        IsZipRecruiterHost(url) &&
        url.Contains("/jobs-search", StringComparison.OrdinalIgnoreCase);

    private static bool IsSignInUrl(string url) =>
        url.Contains("/authn/", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/login", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/signin", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/sign-in", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/candidate/sign-in", StringComparison.OrdinalIgnoreCase);

    private static bool ShouldSkipApplicationUrl(string url) => SkippedApplicationHost.IsMatch(url);

    private static bool IsEligibleZipRecruiterLocation(string? location)
    {
        if (string.IsNullOrWhiteSpace(location))
        {
            return true;
        }

        if (RemoteLocationFilter.IsEligibleRemoteLocationText(location))
        {
            return true;
        }

        var hasRemote = Regex.IsMatch(location, @"\bremote\b", RegexOptions.IgnoreCase);
        var hasNonUs = NonUsLocationPattern.IsMatch(location);
        var hasUs = UsLocationIndicator.IsMatch(location);

        if (hasNonUs && !hasUs)
        {
            return false;
        }

        // Reject explicit non-US remote labels (e.g., "Remote Canada", "Remote UK", "Remote Europe")
        if (hasRemote && hasNonUs && !hasUs)
        {
            return false;
        }

        // Allow "Remote" or US city/state + Remote (e.g. "Austin, TX (Remote)", "Remote, USA")
        return hasRemote && (!hasNonUs || hasUs);
    }

    private static async Task WaitForSignInIfRedirectedAsync(IPage page, string projectRoot, CancellationToken cancellationToken)
    {
        if (page.IsClosed || !IsSignInUrl(page.Url))
        {
            return;
        }

        Console.Write("\a");
        Console.WriteLine($"ZipRecruiter sign-in required ({page.Url}).");
        Console.WriteLine("Sign in directly in the open browser window (no timeout — runner will resume automatically once signed in).");
        await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "ZipRecruiter", "Waiting for ZipRecruiter sign-in");

        var lastReminder = DateTimeOffset.UtcNow;
        while (!page.IsClosed && IsSignInUrl(page.Url))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow - lastReminder > TimeSpan.FromSeconds(25))
            {
                lastReminder = DateTimeOffset.UtcNow;
                Console.WriteLine($"Still waiting for ZipRecruiter sign-in in browser (no timeout). Current page: {page.Url}");
            }
            await page.WaitForTimeoutAsync(1000);
        }

        if (!page.IsClosed)
        {
            Console.WriteLine($"Sign-in complete ({page.Url}). Continuing...");
            await page.WaitForTimeoutAsync(1000);
        }
    }

    private static bool IsTransientNavigationException(PlaywrightException ex) =>
        ex.Message.Contains("Execution context was destroyed", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("Cannot find context", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("frame was detached", StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> IsHumanVerificationGateAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            var title = await page.TitleAsync();
            if (Regex.IsMatch(title ?? "", @"just a moment|attention required|verify you are human|security check|access denied|cloudflare", RegexOptions.IgnoreCase))
            {
                return true;
            }

            return await page.EvaluateAsync<bool>(
                """
                () => {
                    const hasChallengeFrame = Boolean(document.querySelector(
                        'iframe[src*="challenges.cloudflare.com" i], iframe[src*="turnstile" i], iframe[src*="recaptcha" i], iframe[src*="hcaptcha" i], #challenge-form, #cf-challenge-running, [class*="cf-turnstile" i]'
                    ));
                    if (hasChallengeFrame) return true;

                    const bodyText = (document.body?.innerText || '').slice(0, 1200);
                    return /verify you are human|performing security verification|checking your browser|enable javascript and cookies to continue|confirm you(?:'re| are) human/i.test(bodyText);
                }
                """);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<bool> PauseForManualHumanVerificationAsync(
        IPage page,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        while (!page.IsClosed && await IsHumanVerificationGateAsync(page))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Console.Write("\a");
            Console.WriteLine();
            Console.WriteLine("===============================================================");
            Console.WriteLine($"[ACTION REQUIRED] Human verification / Cloudflare check detected on: {page.Url}");
            Console.WriteLine("Please complete the verification manually in the Chrome window.");
            Console.WriteLine("Once the intended page has loaded, press Enter here to resume (or type Q and Enter to stop).");
            Console.WriteLine("===============================================================");
            Console.WriteLine();
            await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "ZipRecruiter", "Paused for manual human verification");

            if (Console.IsInputRedirected)
            {
                Console.WriteLine("Console input is redirected; leaving browser open so you can inspect the verification gate.");
                return false;
            }

            var inputResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
            if (inputResult.TimedOut || inputResult.EndOfStream || inputResult.Value is null || inputResult.Value.Trim().Equals("Q", StringComparison.OrdinalIgnoreCase))
            {
                return false;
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
                await page.WaitForTimeoutAsync(1000);
            }
        }

        return !page.IsClosed;
    }

    private static async Task<List<JobListing>> ReadListingsAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return [];
        }

        ListingProbe[] probes;
        try
        {
            probes = await page.EvaluateAsync<ListingProbe[]>(
                """
                () => {
                    const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                    const isVisible = el => {
                        if (!el) return false;
                        const style = window.getComputedStyle(el);
                        const rect = el.getBoundingClientRect();
                        return style.visibility !== 'hidden' && style.display !== 'none' && rect.width > 10 && rect.height > 10;
                    };

                    const cardSelectors = [
                        'article[data-job-id]',
                        'div[data-job-id]',
                        '[data-testid="job-card"]',
                        '[data-testid*="job_card" i]',
                        'article.job_result',
                        '.job_result_two_pane',
                        'section article'
                    ];

                let cards = [];
                for (const sel of cardSelectors) {
                    const found = Array.from(document.querySelectorAll(sel)).filter(el => isVisible(el) && !el.closest('header, nav, footer'));
                    if (found.length > 0) {
                        cards = found;
                        break;
                    }
                }

                if (cards.length === 0) {
                    const links = Array.from(document.querySelectorAll('a[href*="/jobs/"], a[href*="/c/"], a[href*="lk="], a[href*="lvk="]'))
                        .filter(a => isVisible(a) && !a.closest('header, nav, footer'));
                    const seenCards = new Set();
                    for (const link of links) {
                        const card = link.closest('article, li, [role="listitem"], [class*="job_result" i], [class*="job-card" i], [class*="JobCard" i]') || link.parentElement;
                        if (card && !seenCards.has(card)) {
                            seenCards.add(card);
                            cards.push(card);
                        }
                    }
                }

                return cards.map((card, index) => {
                    const jobId = card.getAttribute('data-job-id') || card.dataset?.jobId || '';
                    const heading = card.querySelector('h2, h3, h1, [data-testid="job-card-title"], .job_title, [class*="title" i]');
                    const link = card.querySelector('h2 a[href], h3 a[href], a[href*="/jobs/"], a[href*="/c/"], a[href*="lk="], a[href*="lvk="], a[href]');
                    let title = clean(heading?.innerText || link?.innerText || '');
                    if (!title) {
                        const firstLine = (card.innerText || '').split(/\r?\n/).map(clean).find(l => l.length >= 4) || '';
                        title = firstLine;
                    }

                    const companyEl = card.querySelector('[data-testid="job-card-company"], .company_name, [class*="company" i], [class*="hiring" i], a[href*="/co/"]');
                    const company = companyEl && !companyEl.contains(heading) ? clean(companyEl.innerText) : '';

                    let location = '';
                    const locEl = card.querySelector('[data-testid="job-card-location"], .location, [class*="location" i]');
                    if (locEl) {
                        location = clean(locEl.innerText);
                    }
                    if (!location) {
                        const remoteEl = Array.from(card.querySelectorAll('span, div, p, li'))
                            .find(el => el.children.length <= 2 && /\bremote\b/i.test(clean(el.innerText)) && clean(el.innerText).length <= 60);
                        if (remoteEl) {
                            location = clean(remoteEl.innerText);
                        }
                    }

                    const cardText = clean(card.innerText || '');
                    return {
                        index,
                        jobId,
                        href: link?.href || '',
                        title,
                        company,
                        location,
                        cardText
                    };
                });
            }
            """);
        }
        catch (PlaywrightException ex) when (IsTransientNavigationException(ex))
        {
            return [];
        }

        var listings = new Dictionary<string, JobListing>(StringComparer.OrdinalIgnoreCase);
        foreach (var probe in probes)
        {
            if (string.IsNullOrWhiteSpace(probe.Title) || probe.Title.Length < 3)
            {
                continue;
            }
            if (Regex.IsMatch(probe.Title, @"^(?:sign\s+in|log\s+in|create\s+account|post\s+a\s+job|upload\s+resume)$", RegexOptions.IgnoreCase))
            {
                continue;
            }

            var url = "";
            if (!string.IsNullOrWhiteSpace(probe.Href) &&
                Uri.TryCreate(probe.Href, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            {
                url = uri.AbsoluteUri;
            }

            var key = !string.IsNullOrWhiteSpace(probe.JobId)
                ? $"zr:{probe.JobId.Trim()}"
                : !string.IsNullOrWhiteSpace(url)
                    ? url
                    : $"zr-title:{probe.Title.Trim().ToLowerInvariant()}|{(probe.Company ?? "").Trim().ToLowerInvariant()}";

            var location = !string.IsNullOrWhiteSpace(probe.Location)
                ? probe.Location.Trim()
                : RemoteLocationFilter.ExtractRemoteLabelFromCardText(probe.CardText) ?? "";
            var alreadyApplied = Regex.IsMatch(probe.CardText ?? "", @"\bApplied\b", RegexOptions.IgnoreCase);

            var listing = new JobListing(key, probe.JobId ?? "", url, probe.Title.Trim(), (probe.Company ?? "").Trim(), location, alreadyApplied, probe.CardText ?? "");
            if (!listings.ContainsKey(key))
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
            if (await IsHumanVerificationGateAsync(page))
            {
                return [];
            }
            var listings = await ReadListingsAsync(page);
            if (listings.Count > 0)
            {
                return listings;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        return page.IsClosed ? [] : await ReadListingsAsync(page);
    }

    private static async Task<bool> SelectCardInSearchPaneAsync(IPage page, JobListing listing)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            ILocator? target = null;
            if (!string.IsNullOrWhiteSpace(listing.JobId))
            {
                var byId = page.Locator($"[data-job-id={JsonSerializer.Serialize(listing.JobId)}]");
                if (await byId.CountAsync() > 0 && await byId.First.IsVisibleAsync())
                {
                    target = byId.First;
                }
            }

            if (target is null)
            {
                var heading = page.Locator("article h2, article h3, [data-job-id] h2, [data-job-id] h3, [data-testid='job-card'] h2, [data-testid='job-card'] h3")
                    .Filter(new LocatorFilterOptions { HasTextString = listing.Title });
                if (await heading.CountAsync() > 0 && await heading.First.IsVisibleAsync())
                {
                    target = heading.First;
                }
            }

            if (target is null)
            {
                return false;
            }

            await NoTimeoutPlaywright.SafeScrollIntoViewAsync(target);
            await target.ClickAsync();
            return true;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<string?> ReadDetailLocationAsync(IPage page, bool inSplitPane)
    {
        if (page.IsClosed)
        {
            return null;
        }

        try
        {
            var result = await page.EvaluateAsync<string>(
                """
                inSplitPane => {
                    const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                    const root = inSplitPane
                        ? (document.querySelector('[data-testid="job-details"], [data-testid*="job-detail" i], [class*="job_details" i], [class*="JobDetails" i], main aside, [role="region"][aria-label*="job" i]') || document.body)
                        : (document.querySelector('main, article') || document.body);
                    if (!root) return '';
                    const locEl = root.querySelector('[data-testid*="location" i], .location, [class*="location" i]');
                    if (locEl && clean(locEl.innerText).length <= 80) {
                        return clean(locEl.innerText);
                    }
                    const badge = Array.from(root.querySelectorAll('span, div, p, li'))
                        .find(el => el.children.length <= 2 && /\bremote\b/i.test(clean(el.innerText)) && !/\bremote[\s-]*first\b/i.test(clean(el.innerText)) && clean(el.innerText).length <= 50);
                    return badge ? clean(badge.innerText) : '';
                }
                """,
                inSplitPane);
            return string.IsNullOrWhiteSpace(result) ? null : result.Trim();
        }
        catch (PlaywrightException)
        {
            return null;
        }
    }

    private static async Task<string> ReadDetailPaneTextAsync(IPage page, bool inSplitPane)
    {
        if (page.IsClosed)
        {
            return "";
        }

        try
        {
            return await page.EvaluateAsync<string>(
                """
                inSplitPane => {
                    if (inSplitPane) {
                        const selectors = [
                            '[data-testid="job-details"]',
                            '[data-testid*="job-detail" i]',
                            '[class*="job_details" i]',
                            '[class*="JobDetails" i]',
                            '[role="region"][aria-label*="job" i]',
                            'main aside'
                        ];
                        for (const selector of selectors) {
                            const node = document.querySelector(selector);
                            if (node) {
                                const rect = node.getBoundingClientRect();
                                if (rect.width > 0 && rect.height > 0 && (node.innerText || '').trim().length > 60) {
                                    return node.innerText;
                                }
                            }
                        }
                        const rightBlocks = Array.from(document.querySelectorAll('section, article, aside, main > div'))
                            .filter(el => {
                                const rect = el.getBoundingClientRect();
                                return rect.width > 200 && rect.height > 150 && rect.left >= window.innerWidth * 0.34;
                            })
                            .sort((a, b) => (b.innerText || '').length - (a.innerText || '').length);
                        return rightBlocks.length > 0 ? (rightBlocks[0].innerText || '') : '';
                    }
                    const main = document.querySelector('main, article') || document.body;
                    return main ? (main.innerText || '') : '';
                }
                """,
                inSplitPane) ?? "";
        }
        catch (PlaywrightException)
        {
            return "";
        }
    }

    private static async Task<bool> IsDetailAlreadyAppliedAsync(IPage page, bool inSplitPane)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            return await page.EvaluateAsync<bool>(
                """
                inSplitPane => {
                    const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                    const appliedPattern = /^(?:✓\s*|✔\s*)?(?:applied(?:\s+(?:just\s+now|today|with\s+1[\s-]?click|on\s+.+))?|1[\s-]?click\s+applied|application\s+(?:submitted|sent)|already\s+applied)$/i;
                    const root = inSplitPane
                        ? (document.querySelector('[data-testid="job-details"], [data-testid*="job-detail" i], [class*="job_details" i], [class*="JobDetails" i], [role="region"][aria-label*="job" i], main aside') || null)
                        : (document.querySelector('main, article') || document.body);
                    if (!root) return false;
                    const elements = Array.from(root.querySelectorAll('button, a, [role="button"], span, div, p'));
                    return elements.some(el => {
                        if (el.children.length > 2) return false;
                        const style = window.getComputedStyle(el);
                        const rect = el.getBoundingClientRect();
                        if (style.display === 'none' || style.visibility === 'hidden' || rect.width === 0 || rect.height === 0) return false;
                        return appliedPattern.test(clean(el.innerText));
                    });
                }
                """,
                inSplitPane);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<bool> IsListingCardMarkedAppliedAsync(IPage page, JobListing listing)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            return await page.EvaluateAsync<bool>(
                """
                ({ jobId, title }) => {
                    const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                    const appliedPattern = /\b(?:applied(?:\s+(?:just\s+now|today|with\s+1[\s-]?click))?|1[\s-]?click\s+applied|application\s+(?:submitted|sent))\b/i;
                    let card = null;
                    if (jobId) {
                        card = document.querySelector(`[data-job-id="${CSS.escape(jobId)}"]`);
                    }
                    if (!card && title) {
                        const headings = Array.from(document.querySelectorAll('article h2, article h3, [data-job-id] h2, [data-job-id] h3, [data-testid="job-card"] h2, [data-testid="job-card"] h3'));
                        const match = headings.find(h => clean(h.innerText).toLowerCase() === title.toLowerCase());
                        card = match?.closest('article, [data-job-id], [data-testid="job-card"]') || null;
                    }
                    if (!card) return false;
                    const badges = Array.from(card.querySelectorAll('button, span, div, p'))
                        .filter(el => el.children.length <= 2 && clean(el.innerText).length <= 40);
                    return badges.some(el => appliedPattern.test(clean(el.innerText)));
                }
                """,
                new { jobId = listing.JobId, title = listing.Title });
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static bool IsZipRecruiterRedirectUrl(string url) =>
        string.IsNullOrWhiteSpace(url) ||
        url.Equals("about:blank", StringComparison.OrdinalIgnoreCase) ||
        (IsZipRecruiterHost(url) &&
         (url.Contains("/job-redirect", StringComparison.OrdinalIgnoreCase) ||
          url.Contains("/ek/", StringComparison.OrdinalIgnoreCase) ||
          url.Contains("/clk", StringComparison.OrdinalIgnoreCase) ||
          url.Contains("/click", StringComparison.OrdinalIgnoreCase) ||
          url.Contains("/redirect", StringComparison.OrdinalIgnoreCase) ||
          url.Contains("/apply-redirect", StringComparison.OrdinalIgnoreCase)));

    private static async Task WaitForRedirectSettleAsync(IPage page, CancellationToken cancellationToken)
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

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (!page.IsClosed && DateTimeOffset.UtcNow < deadline && IsZipRecruiterRedirectUrl(page.Url))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await page.WaitForTimeoutAsync(300);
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
    }

    private static async Task<IPage?> WaitForPostApplyNavigationAsync(
        IBrowserContext context,
        IPage jobPage,
        HashSet<IPage> pagesBeforeApply,
        bool isQuickApply,
        CancellationToken cancellationToken)
    {
        var waitWindow = isQuickApply ? TimeSpan.FromSeconds(4) : TimeSpan.FromSeconds(10);
        var deadline = DateTimeOffset.UtcNow + waitWindow;

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var popup = context.Pages.FirstOrDefault(p => !pagesBeforeApply.Contains(p) && !p.IsClosed);
            if (popup is not null)
            {
                NoTimeoutPlaywright.Configure(popup);
                await WaitForRedirectSettleAsync(popup, cancellationToken);
                return popup;
            }

            if (!jobPage.IsClosed && !IsZipRecruiterHost(jobPage.Url))
            {
                await WaitForRedirectSettleAsync(jobPage, cancellationToken);
                return null;
            }

            if (!jobPage.IsClosed && IsZipRecruiterRedirectUrl(jobPage.Url))
            {
                await WaitForRedirectSettleAsync(jobPage, cancellationToken);
                return null;
            }

            if (!jobPage.IsClosed && isQuickApply)
            {
                try
                {
                    var dialog = jobPage.Locator("[role='dialog'], [aria-modal='true']");
                    if (await dialog.CountAsync() > 0 && await dialog.First.IsVisibleAsync())
                    {
                        return null;
                    }
                    if (await HasConfirmationAsync(jobPage))
                    {
                        return null;
                    }
                }
                catch (PlaywrightException)
                {
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
        }

        return null;
    }

    private static async Task<List<ILocator>> FindVisibleApplyControlsAsync(IPage page, bool preferDetailPane)
    {
        ILocator scope = page.Locator("body");
        if (preferDetailPane)
        {
            var detailPane = page.Locator("[data-testid='job-details'], [data-testid*='job-detail' i], [class*='job_details' i], [class*='JobDetails' i]");
            if (await detailPane.CountAsync() > 0 && await detailPane.First.IsVisibleAsync())
            {
                scope = detailPane.First;
            }
        }

        var controls = new List<ILocator>();
        foreach (var role in new[] { AriaRole.Button, AriaRole.Link })
        {
            var candidates = scope.GetByRole(role, new() { NameRegex = ApplyButtonName });
            controls.AddRange(await GetVisibleLocatorsAsync(candidates));
        }

        if (controls.Count == 0)
        {
            var fallback = scope.Locator(
                "button, a, [role='button'], [data-action*='apply' i], [class*='apply' i]:not(svg):not(path), [class*='btn' i]:not(svg):not(path)");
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
                    if (ApplyButtonName.IsMatch(text))
                    {
                        controls.Add(item);
                    }
                }
                catch (PlaywrightException)
                {
                }
            }
        }

        if (!preferDetailPane && controls.Count > 1)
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

        // Scroll scrollable terms modals/page down before clicking so the agreement button is uncovered and enabled.
        await ScrollDownModalAndPageAsync(page);
        await page.WaitForTimeoutAsync(300);

        var clickedLabel = await ReadControlTextAsync(agreementControls[0]);
        Console.WriteLine($"  {reasonMessage}; clicking agreement button '{clickedLabel}'...");
        var pagesBefore = page.Context.Pages.ToHashSet();
        await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, agreementControls[0], "ZipRecruiter", projectRoot, cancellationToken);
        await page.WaitForTimeoutAsync(1500);
        var openedTab = page.Context.Pages.FirstOrDefault(p => !pagesBefore.Contains(p) && !p.IsClosed);
        if (openedTab is not null)
        {
            NoTimeoutPlaywright.Configure(openedTab);
            page = openedTab;
        }
        await WaitForRedirectSettleAsync(page, cancellationToken);
        await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 3);
        return (true, page);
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

    private static async Task<ApplicationOutcome> CompleteZipRecruiterQuickApplyAsync(
        IPage page,
        JobListing listing,
        PersonalProfile? personalProfile,
        LocalModelAnswerClient? localModel,
        string resumeText,
        string? tailoredResumePdfPath,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        for (var step = 0; step < 10; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (page.IsClosed)
            {
                return ApplicationOutcome.NeedsManual;
            }

            if (await HasConfirmationAsync(page) ||
                await IsDetailAlreadyAppliedAsync(page, inSplitPane: true) ||
                await IsListingCardMarkedAppliedAsync(page, listing))
            {
                return ApplicationOutcome.SubmittedConfirmed;
            }

            var dialog = page.Locator(
                "[role='dialog'], [aria-modal='true'], form:has([id^='screening-']), form:has([name*='question_']), [class*='modal' i]:has(form, [role='combobox'], button), [class*='Modal' i]:has(button), [class*='drawer' i]:has(button)");
            var hasContainer = await dialog.CountAsync() > 0 && await dialog.First.IsVisibleAsync();
            var hasForm = await HasVisibleApplicationFormAsync(page);
            if (!hasContainer && !hasForm)
            {
                // 1-Click Apply often completes instantly or opens a screening form after a short delay.
                for (var poll = 0; poll < 10; poll++)
                {
                    await page.WaitForTimeoutAsync(450);
                    if (await HasConfirmationAsync(page) ||
                        await IsDetailAlreadyAppliedAsync(page, inSplitPane: true) ||
                        await IsListingCardMarkedAppliedAsync(page, listing))
                    {
                        return ApplicationOutcome.SubmittedConfirmed;
                    }
                    hasContainer = await dialog.CountAsync() > 0 && await dialog.First.IsVisibleAsync();
                    hasForm = await HasVisibleApplicationFormAsync(page);
                    if (hasContainer || hasForm)
                    {
                        break;
                    }
                }

                if (!hasContainer && !hasForm)
                {
                    await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "ZipRecruiter", $"Quick Apply did not confirm or open a modal for {listing.DisplayName}");
                    return ApplicationOutcome.NeedsManual;
                }
            }

            // Fill known fields from personal.md and interactively prompt for any unknown screening questions (saving answers to personal.md).
            if (hasForm || await HasVisibleApplicationFormAsync(page))
            {
                var fillResult = await ExternalApplicationFormAssistant.DraftBlankFieldsAsync(
                    page,
                    localModel,
                    listing.Title,
                    resumeText,
                    personalProfile?.Residence,
                    cancellationToken,
                    personalProfile,
                    tailoredResumePdfPath);

                if (fillResult.FilledCount > 0)
                {
                    Console.WriteLine($"  Filled {fillResult.FilledCount} Quick Apply screening field(s).");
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
                    await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "ZipRecruiter", $"Unanswered Quick Apply questions for {listing.DisplayName}", fillResult.UnansweredQuestions);
                    return ApplicationOutcome.NeedsManual;
                }
            }

            ILocator actionScope = hasContainer ? dialog.First : page.Locator("body");
            var submitButtons = await GetVisibleLocatorsAsync(actionScope.GetByRole(AriaRole.Button, new() { NameRegex = PreferredSubmitButtonName }));
            if (submitButtons.Count == 0)
            {
                submitButtons = await GetVisibleLocatorsAsync(actionScope.GetByRole(AriaRole.Button, new() { NameRegex = SubmitButtonName }));
            }
            if (submitButtons.Count == 0 && hasContainer)
            {
                submitButtons = await FindPrimarySubmitButtonsAsync(page);
            }
            if (submitButtons.Count == 1 && await submitButtons[0].IsEnabledAsync())
            {
                Console.WriteLine($"  Clicking Quick Apply submit for {listing.DisplayName}...");
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, submitButtons[0], "ZipRecruiter", projectRoot, cancellationToken);
                await page.WaitForTimeoutAsync(2000);
                if (await HasConfirmationAsync(page) ||
                    await IsDetailAlreadyAppliedAsync(page, inSplitPane: true) ||
                    await IsListingCardMarkedAppliedAsync(page, listing))
                {
                    return ApplicationOutcome.SubmittedConfirmed;
                }
                continue;
            }

            var nextButtons = await GetVisibleLocatorsAsync(actionScope.GetByRole(AriaRole.Button, new() { NameRegex = NextButtonName }));
            if (nextButtons.Count == 0 && hasContainer)
            {
                nextButtons = await GetVisibleLocatorsAsync(page.GetByRole(AriaRole.Button, new() { NameRegex = NextButtonName }));
            }
            if (nextButtons.Count == 1 && await nextButtons[0].IsEnabledAsync())
            {
                Console.WriteLine($"  Advancing Quick Apply step {step + 1}...");
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, nextButtons[0], "ZipRecruiter", projectRoot, cancellationToken);
                await page.WaitForTimeoutAsync(1200);
                continue;
            }

            await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "ZipRecruiter", $"Quick Apply modal paused for {listing.DisplayName}");
            return ApplicationOutcome.NeedsManual;
        }

        return ApplicationOutcome.NeedsManual;
    }

    private static async Task<ApplicationOutcome> CompleteExternalApplicationAsync(
        IPage page,
        JobListing listing,
        PersonalProfile? personalProfile,
        LocalModelAnswerClient? localModel,
        string resumeText,
        string? tailoredResumePdfPath,
        string projectRoot,
        CancellationToken cancellationToken)
    {
        await WaitForRedirectSettleAsync(page, cancellationToken);

        var applyNavigationAttempts = 0;
        var agreementAttempts = 0;
        for (var step = 0; step < 12; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (page.IsClosed)
            {
                return ApplicationOutcome.NeedsManual;
            }

            if (!await PauseForManualHumanVerificationAsync(page, projectRoot, cancellationToken))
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
                var applyControls = await FindVisibleApplyControlsAsync(page, preferDetailPane: false);
                if (applyControls.Count >= 1)
                {
                    applyNavigationAttempts++;
                    var clickedLabel = await ReadControlTextAsync(applyControls[0]);
                    Console.WriteLine(applyControls.Count == 1
                        ? $"  No application form visible yet on company site; clicking '{clickedLabel}'..."
                        : $"  No application form visible yet on company site ({applyControls.Count} Apply controls found); clicking '{clickedLabel}'...");
                    var pagesBefore = page.Context.Pages.ToHashSet();
                    await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, applyControls[0], "ZipRecruiter", projectRoot, cancellationToken);
                    await page.WaitForTimeoutAsync(1500);
                    var openedTab = page.Context.Pages.FirstOrDefault(p => !pagesBefore.Contains(p) && !p.IsClosed);
                    if (openedTab is not null)
                    {
                        NoTimeoutPlaywright.Configure(openedTab);
                        page = openedTab;
                        await WaitForRedirectSettleAsync(page, cancellationToken);
                        Console.WriteLine($"  Company Apply button opened a new tab: {page.Url}");
                    }
                    else
                    {
                        await WaitForRedirectSettleAsync(page, cancellationToken);
                    }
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
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
            {
                Console.WriteLine($"Could not draft answers via local model; leaving the application open for review. ({ex.Message})");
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
                // Some sites (e.g., Oracle Cloud HCM) open a scrollable Terms & Conditions modal when checking the terms checkbox.
                // Scroll down and click the modal's AGREE button before reporting a stall.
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
                foreach (var q in fillResult.UnansweredQuestions)
                {
                    Console.WriteLine($"  * {q}");
                }
                Console.WriteLine("===============================================================");
                Console.WriteLine();
                await NoTimeoutPlaywright.DumpPageDiagnosticsAsync(page, projectRoot, "ZipRecruiter", $"Unanswered questions for {listing.DisplayName}", fillResult.UnansweredQuestions);
                return ApplicationOutcome.NeedsManual;
            }

            var submitButtons = await FindPrimarySubmitButtonsAsync(page);
            if (submitButtons.Count == 1 && await submitButtons[0].IsEnabledAsync())
            {
                Console.WriteLine($"All required fields look answered. Submitting application for {listing.DisplayName}...");
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, submitButtons[0], "ZipRecruiter", projectRoot, cancellationToken);
                await page.WaitForTimeoutAsync(2500);
                if (await HasConfirmationAsync(page))
                {
                    return ApplicationOutcome.SubmittedConfirmed;
                }
                await page.WaitForTimeoutAsync(2000);
                return await HasConfirmationAsync(page) ? ApplicationOutcome.SubmittedConfirmed : ApplicationOutcome.SubmittedUnconfirmed;
            }

            var nextButtons = await GetVisibleLocatorsAsync(page.GetByRole(AriaRole.Button, new() { NameRegex = NextButtonName }));
            if (nextButtons.Count == 1 && await nextButtons[0].IsEnabledAsync())
            {
                Console.WriteLine($"Advancing application wizard (step {step + 1})...");
                await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, nextButtons[0], "ZipRecruiter", projectRoot, cancellationToken);
                await page.WaitForTimeoutAsync(1500);
                continue;
            }

            // Conditional fallback: if no fields were filled and no Submit/Next button exists, check for a secondary Apply button on the company page.
            if (fillResult.FilledCount == 0 && applyNavigationAttempts < 3)
            {
                var applyControls = await FindVisibleApplyControlsAsync(page, preferDetailPane: false);
                if (applyControls.Count >= 1)
                {
                    applyNavigationAttempts++;
                    var clickedLabel = await ReadControlTextAsync(applyControls[0]);
                    Console.WriteLine($"  Application form not found yet; clicking secondary Apply control '{clickedLabel}'...");
                    var pagesBefore = page.Context.Pages.ToHashSet();
                    await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, applyControls[0], "ZipRecruiter", projectRoot, cancellationToken);
                    await page.WaitForTimeoutAsync(1500);
                    var openedTab = page.Context.Pages.FirstOrDefault(p => !pagesBefore.Contains(p) && !p.IsClosed);
                    if (openedTab is not null)
                    {
                        NoTimeoutPlaywright.Configure(openedTab);
                        page = openedTab;
                        await WaitForRedirectSettleAsync(page, cancellationToken);
                    }
                    else
                    {
                        await WaitForRedirectSettleAsync(page, cancellationToken);
                    }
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
        var preferred = await GetVisibleLocatorsAsync(page.GetByRole(AriaRole.Button, new() { NameRegex = PreferredSubmitButtonName }));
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

        var fallback = await GetVisibleLocatorsAsync(page.GetByRole(AriaRole.Button, new() { NameRegex = SubmitButtonName }));
        if (fallback.Count > 1)
        {
            var inForm = new List<ILocator>();
            foreach (var button in fallback)
            {
                try
                {
                    var isInForm = await button.EvaluateAsync<bool>(
                        "el => Boolean(el.closest('form')) && (el.getAttribute('type') || '').toLowerCase() === 'submit'");
                    if (isInForm)
                    {
                        inForm.Add(button);
                    }
                }
                catch (PlaywrightException)
                {
                }
            }
            if (inForm.Count == 1)
            {
                return inForm;
            }
        }
        return fallback;
    }

    private static async Task DismissConfirmationModalIfPresentAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return;
        }

        try
        {
            var closeButtons = await GetVisibleLocatorsAsync(
                page.Locator("[role='dialog'] button[aria-label*='close' i], [role='dialog'] button:has-text('Close'), [role='dialog'] button:has-text('Done'), [role='dialog'] button:has-text('Continue searching'), [aria-modal='true'] button[aria-label*='close' i]"));
            if (closeButtons.Count > 0)
            {
                await closeButtons[0].ClickAsync();
                await page.WaitForTimeoutAsync(400);
            }
        }
        catch (PlaywrightException)
        {
        }
    }

    private static async Task<bool> PaginateOrScrollAsync(IPage page, HashSet<string> alreadySeen)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            // Scroll both the page and any scrollable left-hand job list rail so pagination controls enter the viewport.
            await page.EvaluateAsync(
                """
                () => {
                    const scrollables = Array.from(document.querySelectorAll('div, section, main, aside'))
                        .filter(el => {
                            const style = window.getComputedStyle(el);
                            const rect = el.getBoundingClientRect();
                            return style.display !== 'none' &&
                                style.visibility !== 'hidden' &&
                                rect.height > 200 &&
                                (style.overflowY === 'auto' || style.overflowY === 'scroll') &&
                                el.scrollHeight > el.clientHeight + 50;
                        });
                    for (const el of scrollables) {
                        el.scrollTop = el.scrollHeight;
                    }
                    window.scrollTo(0, document.body.scrollHeight);
                }
                """);
            await page.WaitForTimeoutAsync(1200);

            var nextControl = await FindPaginationNextControlAsync(page);
            if (nextControl is not null)
            {
                var nextHref = await nextControl.EvaluateAsync<string>("el => (el.tagName === 'A' && el.href) ? el.href : ''");
                Console.WriteLine("Advancing to next page of ZipRecruiter results...");
                await NoTimeoutPlaywright.SafeScrollIntoViewAsync(nextControl);
                await page.WaitForTimeoutAsync(300);

                if (!string.IsNullOrWhiteSpace(nextHref) &&
                    Uri.TryCreate(nextHref, UriKind.Absolute, out var nextUri) &&
                    (nextUri.Scheme == Uri.UriSchemeHttp || nextUri.Scheme == Uri.UriSchemeHttps) &&
                    !string.Equals(nextHref, page.Url, StringComparison.OrdinalIgnoreCase))
                {
                    await page.GotoAsync(nextHref, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
                    await page.WaitForTimeoutAsync(2000);
                }
                else
                {
                    await NoTimeoutPlaywright.ClickWithOverlayCheckAsync(page, nextControl, "ZipRecruiter");
                    await page.WaitForTimeoutAsync(2000);
                }
            }

            var afterListings = await ReadListingsAsync(page);
            return afterListings.Any(l => !alreadySeen.Contains(l.Key));
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<ILocator?> FindPaginationNextControlAsync(IPage page)
    {
        var candidates = new List<ILocator>();
        var exactSelectors = new[]
        {
            "a[rel='next']",
            "a[title='Next Page' i]",
            "a[aria-label='Next Page' i]",
            "button[aria-label='Next Page' i]",
            "a[title='Next' i]",
            "a[aria-label='Next' i]",
            "button[aria-label='Next' i]",
            "a[aria-label='Go to next page' i]",
            "button[aria-label='Go to next page' i]"
        };
        foreach (var selector in exactSelectors)
        {
            candidates.AddRange(await GetVisibleLocatorsAsync(page.Locator(selector)));
        }

        if (candidates.Count == 0)
        {
            var nextLinkRegex = new Regex(@"^\s*(?:next(?:\s+page)?|go\s+to\s+next\s+page)\s*$", RegexOptions.IgnoreCase);
            var nextButtonRegex = new Regex(@"^\s*(?:next(?:\s+page)?|go\s+to\s+next\s+page|load\s+more|show\s+more)\s*$", RegexOptions.IgnoreCase);
            candidates.AddRange(await GetVisibleLocatorsAsync(page.GetByRole(AriaRole.Link, new() { NameRegex = nextLinkRegex })));
            candidates.AddRange(await GetVisibleLocatorsAsync(page.GetByRole(AriaRole.Button, new() { NameRegex = nextButtonRegex })));
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (!await candidate.IsEnabledAsync())
                {
                    continue;
                }

                var isValidPagination = await candidate.EvaluateAsync<bool>(
                    """
                    el => {
                        if (el.getAttribute('aria-disabled') === 'true' || el.hasAttribute('disabled')) return false;
                        // Never mistake a job card link (e.g. "NextGen Platform Software Developer") for pagination.
                        if (el.closest('article, [data-testid*="job-card" i], [data-testid*="job-listing" i]')) return false;
                        const label = [
                            el.getAttribute('aria-label') || '',
                            el.getAttribute('title') || '',
                            (el.innerText || '').trim()
                        ].join(' ').trim();
                        if (label && !/\b(?:next|load\s+more|show\s+more)\b/i.test(label) && el.getAttribute('rel') !== 'next') return false;
                        if (el.tagName === 'A') {
                            const href = (el.getAttribute('href') || '').toLowerCase();
                            if (href.includes('/c/') || href.includes('/jobs/') || href.includes('/job-redirect')) return false;
                        }
                        return true;
                    }
                    """);
                if (isValidPagination)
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

    private static async Task ReportListingDiagnosticsAsync(IPage page)
    {
        if (page.IsClosed)
        {
            Console.WriteLine("The ZipRecruiter tab closed before listings could be read.");
            return;
        }

        var linkCount = await page.Locator("a[href]").CountAsync();
        var candidates = await page.Locator("a[href]").EvaluateAllAsync<string[]>(
            "links => links.slice(0, 15).map(link => `${(link.innerText || '').trim().replace(/\\s+/g, ' ').slice(0, 70)} | ${link.href}`)");
        Console.WriteLine($"Saw {linkCount} link(s), but no ZipRecruiter job cards matched.");
        Console.WriteLine($"Current page: {page.Url}");
        foreach (var candidate in candidates.Where(c => !string.IsNullOrWhiteSpace(c)))
        {
            Console.WriteLine($"  Link: {candidate}");
        }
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
                    const isVisible = el => {
                        if (!el) return false;
                        const style = window.getComputedStyle(el);
                        const rect = el.getBoundingClientRect();
                        return style.visibility !== 'hidden' && style.display !== 'none' && rect.width > 0 && rect.height > 0;
                    };

                    const candidates = Array.from(document.querySelectorAll(
                        'input:not([type="hidden"]):not([type="submit"]):not([type="button"]):not([type="search"]), textarea, select, [role="combobox"]'
                    )).filter(el => {
                        if (!isVisible(el)) return false;
                        if (el.closest('header, nav, footer, [role="search"], [class*="cookie" i], [id*="cookie" i], [class*="search" i], [class*="job-alert" i], [class*="newsletter" i]')) {
                            return false;
                        }
                        const meta = `${el.name || ''} ${el.id || ''} ${el.placeholder || ''} ${el.getAttribute('aria-label') || ''}`.toLowerCase();
                        if (/\b(?:search|keyword|locale|language|currency)\b/.test(meta)) {
                            return false;
                        }
                        return true;
                    });

                    // A file input (resume upload) or at least 2 real form controls strongly indicates an active application form.
                    const hasFileInput = document.querySelectorAll('input[type="file"]').length > 0;
                    if (hasFileInput) return true;
                    if (candidates.length >= 2) return true;

                    // Single input inside an active application dialog or form asking for name/email/phone/resume.
                    return candidates.some(el => {
                        const meta = `${el.name || ''} ${el.id || ''} ${el.placeholder || ''} ${el.getAttribute('aria-label') || ''}`.toLowerCase();
                        return /\b(?:first.?name|last.?name|full.?name|phone|resume|cv|linkedin)\b/.test(meta);
                    });
                }
                """);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<bool> HasConfirmationAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return false;
        }

        try
        {
            var bodyText = await page.Locator("body").InnerTextAsync();
            return ConfirmationText.IsMatch(bodyText);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<List<ILocator>> GetVisibleLocatorsAsync(ILocator locator)
    {
        var visible = new List<ILocator>();
        var count = await locator.CountAsync();
        for (var index = 0; index < count; index++)
        {
            var item = locator.Nth(index);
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

    private static void LoadDotEnv(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        foreach (var rawLine in File.ReadAllLines(path))
        {
            var trimmed = rawLine.Trim();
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

    private sealed record JobListing(
        string Key,
        string JobId,
        string Url,
        string Title,
        string Company,
        string Location,
        bool AlreadyApplied,
        string CardText = "")
    {
        public string DisplayName => string.IsNullOrWhiteSpace(Company) ? Title : $"{Title} ({Company})";
    }

    private sealed class ListingProbe
    {
        [JsonPropertyName("index")]
        public int Index { get; set; }

        [JsonPropertyName("jobId")]
        public string JobId { get; set; } = "";

        [JsonPropertyName("href")]
        public string Href { get; set; } = "";

        [JsonPropertyName("title")]
        public string Title { get; set; } = "";

        [JsonPropertyName("company")]
        public string Company { get; set; } = "";

        [JsonPropertyName("location")]
        public string Location { get; set; } = "";

        [JsonPropertyName("cardText")]
        public string CardText { get; set; } = "";
    }
}
