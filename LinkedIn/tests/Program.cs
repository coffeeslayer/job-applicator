using System.Net;
using System.Text.Json;

static class AnswerMatcherTests
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--live-tailor", StringComparer.OrdinalIgnoreCase))
        {
            return await RunLiveTailorSmokeTestAsync();
        }
        var tests = new (string Name, Action Run)[]
        {
            ("normalizes case and punctuation", NormalizesQuestions),
            ("reuses an answer at exactly 50% Jaccard similarity", AcceptsThresholdBoundary),
            ("does not reuse answers below 50% similarity", RejectsBelowThreshold),
            ("flags conflicting equally similar prior answers", FlagsAmbiguousAnswers),
            ("flags equally similar resume excerpts", FlagsAmbiguousResumeExcerpts),
            ("never suggests reuse for sensitive questions", BlocksSensitiveQuestions),
            ("does not reuse sensitive stored answers for other questions", BlocksSensitiveSourceAnswers),
            ("does not excerpt sensitive resume details", BlocksSensitiveResumeExcerpts),
            ("suggests only configured, resume-supported answers", SuggestsConfiguredResumeAnswers),
            ("does not suggest answers for unsupported or sensitive questions", LeavesUnsupportedResumeAnswersBlank),
            ("suggests answers only when the field is blank", SuggestsAnswersOnlyForBlankFields),
            ("resolves repository-root resume.md", ResolvesProjectRootResumePath),
            ("keeps the scan session available until explicit exit", HandlesPostScanActions),
            ("discovers listings from card attributes and job links", DiscoversJobListings),
            ("separates result cards from the selected details job ID", DistinguishesResultCardsFromDetails),
            ("starts a fresh mouse-idle window and preserves browser answers", DetectsMouseIdleWaitAndManualAnswers),
            ("selects an external Apply link before the no-Easy-Apply skip path", SelectsSupportedApplyButton),
            ("recognizes accessible external Apply links and unwraps LinkedIn redirects", DetectsExternalApplyLinks),
            ("resumes only after manual handoff and a live source page", ValidatesExternalApplyHandoff),
            ("suggests only a verbatim resume excerpt", SuggestsResumeExcerpt)
        };

        foreach (var test in tests)
        {
            test.Run();
            Console.WriteLine($"PASS {test.Name}");
        }

        await PersistsOnlyExplicitlyAddedAnswers();
        Console.WriteLine("PASS persists confirmed answer records");
        await LoadsConfiguredResumeAnswers();
        Console.WriteLine("PASS loads only supported local resume-answer keys");
        LocalModelConfigurationIsLoopbackOnly();
        Console.WriteLine("PASS restricts local model endpoints to loopback");
        await DraftsRequireVerbatimResumeEvidence();
        Console.WriteLine("PASS local drafts require verbatim resume evidence and matching choices");
        await DraftsContactDetailsOnlyFromExactResumeText();
        Console.WriteLine("PASS contact details must occur verbatim in the resume");
        await LeavesHighImpactFieldsManual();
        Console.WriteLine("PASS local model is not queried for high-impact questions");
        ValidatesResumeTailorGuardrailsAndRendering();
        Console.WriteLine("PASS resume tailor enforces factual guardrails and renders markdown/HTML");
        await AnswersStateRestrictionsSmsPrivacyAndCertificationRules();
        Console.WriteLine("PASS answers state location, non-compete/non-solicitation, SMS opt-in, privacy/terms, and truthfulness certification rules");
        await SavesLearnedAnswersToPersonalMarkdownSafely();
        Console.WriteLine("PASS saves reusable learned answers to personal.md while filtering unsafe prompts");
        EnforcesMinimumSalary180kUsdFilter();
        Console.WriteLine("PASS enforces $180,000 minimum USD salary filter");
        ParsesTailoredExperienceRolesAndDates();
        Console.WriteLine("PASS parses tailored resume experience roles and Workday date ranges");
        await ManagesJobQueueStoreDedupSortingAndStatuses();
        Console.WriteLine("PASS manages job queue persistence, deduplication, priority sorting, and statuses");
        EvaluatesAtsScoutPostingsAndFilters();
        Console.WriteLine("PASS evaluates ATS scout JSON payloads and Remote/$180k/title filters");
        return 0;
    }

    private static void NormalizesQuestions()
    {
        var first = AnswerMatcher.Normalize("Are you experienced with React?");
        var second = AnswerMatcher.Normalize("React, experienced!");
        Equal(first, second);
    }

    private static void AcceptsThresholdBoundary()
    {
        var result = AnswerMatcher.FindPreviousAnswer(
            "React dotnet",
            [Entry("React dotnet cloud cloudops", "Yes")]);
        Equal(AnswerSuggestionKind.PreviousAnswer, result.Kind);
        Equal(0.5, result.Similarity, 0.000001);
        Equal("Yes", result.Answer);
    }

    private static void RejectsBelowThreshold()
    {
        var result = AnswerMatcher.FindPreviousAnswer(
            "React dotnet",
            [Entry("React dotnet cloud cloudops azure", "Yes")]);
        Equal(AnswerSuggestionKind.None, result.Kind);
    }

    private static void FlagsAmbiguousAnswers()
    {
        var result = AnswerMatcher.FindPreviousAnswer(
            "Are you experienced with React?",
            [
                Entry("Are you experienced with React?", "Yes"),
                Entry("Are you experienced with React?", "No")
            ]);
        Equal(AnswerSuggestionKind.AmbiguousPreviousAnswers, result.Kind);
        Equal<string?>(null, result.Answer);
        Equal(2, result.ConflictingAnswers?.Count ?? 0);
    }

    private static void BlocksSensitiveQuestions()
    {
        var questions = new[]
        {
            "Are you authorized to work in the United States?",
            "Will you now or in the future require visa sponsorship?",
            "Do you have a disability?",
            "What is your veteran status?",
            "Have you ever been convicted of a crime?",
            "What are your salary expectations?",
            "Please self-identify your race and ethnicity.",
            "What is your personal email address?",
            "What is your phone number?"
        };

        foreach (var question in questions)
        {
            var result = AnswerMatcher.FindPreviousAnswer(question, [Entry(question, "Yes")]);
            Equal(AnswerSuggestionKind.SensitiveQuestion, result.Kind);
            Equal(AnswerSuggestionKind.SensitiveQuestion, AnswerMatcher.FindResumeExcerpt(question, "Authorized to work in the US.").Kind);
        }
    }

    private static void FlagsAmbiguousResumeExcerpts()
    {
        var result = AnswerMatcher.FindResumeExcerpt(
            "React production applications",
            "Built React applications for production teams.\nManaged React production applications for finance.");
        Equal(AnswerSuggestionKind.AmbiguousResumeExcerpts, result.Kind);
        Equal<string?>(null, result.Answer);
    }

    private static void BlocksSensitiveSourceAnswers()
    {
        var result = AnswerMatcher.FindPreviousAnswer(
            "What was your experience with React?",
            [Entry("What was your experience with React salary?", "100000")]);
        Equal(AnswerSuggestionKind.None, result.Kind);
    }

    private static void BlocksSensitiveResumeExcerpts()
    {
        var result = AnswerMatcher.FindResumeExcerpt(
            "What was your React experience?",
            "React experience salary expectations are $100,000.");
        Equal(AnswerSuggestionKind.None, result.Kind);
    }

    private static void SuggestsConfiguredResumeAnswers()
    {
        var answers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["professional_software_engineering_years"] = "15",
            ["csharp_dotnet_experience"] = "Yes",
            ["client_facing_technical_consulting_or_presales"] = "Yes",
            ["production_software_systems_experience"] = "Yes"
        };

        var years = AnswerMatcher.FindResumeAnswer(
            "How many years of professional software engineering experience do you have?",
            answers);
        Equal(AnswerSuggestionKind.ResumeAnswer, years.Kind);
        Equal("15", years.Answer);

        var dotnet = AnswerMatcher.FindResumeAnswer(
            "Do you have professional experience developing applications with C#/.NET?",
            answers);
        Equal(AnswerSuggestionKind.ResumeAnswer, dotnet.Kind);
        Equal("Yes", dotnet.Answer);

        var consulting = AnswerMatcher.FindResumeAnswer(
            "Do you have client-facing technical consulting or pre-sales experience?",
            answers);
        Equal(AnswerSuggestionKind.ResumeAnswer, consulting.Kind);
        Equal("Yes", consulting.Answer);

        var production = AnswerMatcher.FindResumeAnswer(
            "Have you personally designed and deployed production software systems?",
            answers);
        Equal(AnswerSuggestionKind.ResumeAnswer, production.Kind);
        Equal("Yes", production.Answer);
    }

    private static void LeavesUnsupportedResumeAnswersBlank()
    {
        var answers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["professional_software_engineering_years"] = "15"
        };

        var azureYears = AnswerMatcher.FindResumeAnswer(
            "How many years of hands-on Microsoft Azure experience do you have?",
            answers);
        Equal(AnswerSuggestionKind.ResumeAnswerUnavailable, azureYears.Kind);
        Equal<string?>(null, azureYears.Answer);

        var workAuthorization = AnswerMatcher.FindResumeAnswer(
            "Are you legally authorized to work in the United States?",
            new Dictionary<string, string> { ["work_authorization"] = "Yes" });
        Equal(AnswerSuggestionKind.SensitiveQuestion, workAuthorization.Kind);
        Equal<string?>(null, workAuthorization.Answer);
    }

    private static void SuggestsAnswersOnlyForBlankFields()
    {
        Equal(true, ManualAnswerWindow.ShouldSuggestAnswer(null, "15"));
        Equal(true, ManualAnswerWindow.ShouldSuggestAnswer("", "Yes"));
        Equal(false, ManualAnswerWindow.ShouldSuggestAnswer("Already answered", "15"));
        Equal(false, ManualAnswerWindow.ShouldSuggestAnswer("No", "Yes"));
        Equal(false, ManualAnswerWindow.ShouldSuggestAnswer(null, null));
    }

    private static void ResolvesProjectRootResumePath()
    {
        var root = Path.Combine(Path.GetTempPath(), $"LinkedInJobSearchTests-{Guid.NewGuid():N}");
        var linkedinProject = Path.Combine(root, "LinkedIn");
        var executableDirectory = Path.Combine(linkedinProject, "bin", "Debug", "net8.0");
        Directory.CreateDirectory(executableDirectory);
        try
        {
            File.WriteAllText(Path.Combine(linkedinProject, "LinkedInJobSearch.csproj"), "");
            Equal(
                linkedinProject,
                ResumePaths.FindProjectRoot(executableDirectory, Path.GetTempPath()));
            Equal(
                Path.Combine(root, "resume.md"),
                ResumePaths.GetResumePath(linkedinProject));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void HandlesPostScanActions()
    {
        Equal(ScanCompletionAction.Rescan, ScanCompletion.ParseAction(""));
        Equal(ScanCompletionAction.Rescan, ScanCompletion.ParseAction("   "));
        Equal(ScanCompletionAction.Exit, ScanCompletion.ParseAction("q"));
        Equal(ScanCompletionAction.Exit, ScanCompletion.ParseAction(" Q "));
        Equal(ScanCompletionAction.Invalid, ScanCompletion.ParseAction("x"));
        Equal(ScanCompletionAction.Exit, ScanCompletion.ParseAction(null));
    }

    private static void DiscoversJobListings()
    {
        Equal(
            "4489288400",
            JobListingDiscovery.ExtractJobId("4489288400", null, []));
        Equal(
            "1234567890",
            JobListingDiscovery.ExtractJobId(null, "1234567890", []));
        Equal(
            "9876543210",
            JobListingDiscovery.ExtractJobId(
                null,
                null,
                ["/jobs/view/9876543210/?trackingId=example"]));
        Equal<string?>(
            null,
            JobListingDiscovery.ExtractJobId(null, null, ["/jobs/view/not-a-job"]));
    }

    private static void DistinguishesResultCardsFromDetails()
    {
        Equal(
            "4489288400",
            JobListingDiscovery.ExtractCurrentJobId(
                "https://www.linkedin.com/jobs/search-results/?currentJobId=4489288400"));
        Equal<string?>(
            null,
            JobListingDiscovery.ExtractCurrentJobId(
                "https://www.linkedin.com/jobs/search-results/?keywords=software"));
        Equal(
            true,
            JobListingDiscovery.IsLeftPaneCandidate(20, 100, 430, 180, 1400, 900, "Senior Software Engineer"));
        Equal(
            false,
            JobListingDiscovery.IsLeftPaneCandidate(800, 100, 500, 300, 1400, 900, "Senior Software Engineer"));
        Equal(
            JobListingDiscovery.CreateIdentity(null, "Senior Software Engineer"),
            JobListingDiscovery.CreateIdentity(null, "  Senior   Software Engineer "));
    }

    private static void LocalModelConfigurationIsLoopbackOnly()
    {
        var config = LocalModelConfiguration.Parse("http://127.0.0.1:1234/v1", "local-model");
        Equal(new Uri("http://127.0.0.1:1234/v1/models"), config.GetModelsUri());
        Equal(new Uri("http://127.0.0.1:1234/v1/chat/completions"), config.GetChatCompletionsUri());

        foreach (var endpoint in new[]
                 {
                     "https://api.example.com/v1",
                     "http://192.0.2.1:1234/v1",
                     "http://127.0.0.1:1234/v1?redirect=https://example.com"
                 })
        {
            try
            {
                LocalModelConfiguration.Parse(endpoint, "model");
                throw new InvalidOperationException($"Expected non-local endpoint to be rejected: {endpoint}");
            }
            catch (InvalidDataException)
            {
            }
        }
    }

    private static async Task DraftsRequireVerbatimResumeEvidence()
    {
        const string resume = "Developed C# software for production systems.";
        var handler = new StubHttpMessageHandler(
            ModelResponse("""{"answer":"C# and .NET","evidence":"Developed C# software for production systems.","reason":"The resume states this experience."}"""),
            ModelResponse("""{"answer":"10 years","evidence":"I have 10 years of experience.","reason":"Estimated from the resume."}"""));
        using var httpClient = new HttpClient(handler);
        using var model = new LocalModelAnswerClient(
            LocalModelConfiguration.Parse("http://127.0.0.1:1234/v1", "test-model"),
            httpClient);

        var draft = await model.CreateDraftAsync(
            "Describe your C# experience",
            "text",
            "Software Engineer",
            "Application",
            resume,
            [],
            CancellationToken.None);
        Equal("C# and .NET", draft?.Answer);
        Equal(resume, draft?.Evidence);
        Equal(new Uri("http://127.0.0.1:1234/v1/chat/completions"), handler.RequestUris[0]);

        var unsupported = await model.CreateDraftAsync(
            "How many years of experience do you have?",
            "text",
            "Software Engineer",
            "Application",
            resume,
            [],
            CancellationToken.None);
        Equal<LocalAnswerDraft?>(null, unsupported);
        Equal(2, handler.RequestUris.Count);
    }

    private static async Task LeavesHighImpactFieldsManual()
    {
        var handler = new StubHttpMessageHandler();
        using var httpClient = new HttpClient(handler);
        using var model = new LocalModelAnswerClient(
            LocalModelConfiguration.Parse("http://127.0.0.1:1234/v1", "test-model"),
            httpClient);
        var draft = await model.CreateDraftAsync(
            "Will you now or in the future require visa sponsorship?",
            "text",
            "Software Engineer",
            "Application",
            "The resume says nothing about work authorization.",
            [],
            CancellationToken.None);
        Equal<LocalAnswerDraft?>(null, draft);
        Equal(0, handler.RequestUris.Count);
        Equal(true, LocalModelAnswerClient.IsHighImpactQuestion("visaSponsorship"));
        Equal(true, LocalModelAnswerClient.IsHighImpactQuestion("work_authorization"));
    }

    private static async Task DraftsContactDetailsOnlyFromExactResumeText()
    {
        const string resume = "Email: user@example.com\nLocation: United States";
        var handler = new StubHttpMessageHandler(
            ModelResponse("""{"answer":"user@example.com","evidence":"Email: user@example.com","reason":"Copied from the resume."}"""),
            ModelResponse("""{"answer":"other@example.com","evidence":"Email: user@example.com","reason":"Guessed contact detail."}"""),
            ModelResponse("""{"answer":"USA","evidence":"Location: United States","reason":"Abbreviated country."}"""));
        using var httpClient = new HttpClient(handler);
        using var model = new LocalModelAnswerClient(
            LocalModelConfiguration.Parse("http://127.0.0.1:1234/v1", "test-model"),
            httpClient);

        var email = await model.CreateDraftAsync(
            "Email address",
            "email",
            "Software Engineer",
            "Application",
            resume,
            [],
            CancellationToken.None);
        Equal("user@example.com", email?.Answer);

        var guessedEmail = await model.CreateDraftAsync(
            "Email address",
            "email",
            "Software Engineer",
            "Application",
            resume,
            [],
            CancellationToken.None);
        Equal<LocalAnswerDraft?>(null, guessedEmail);

        var invalidChoice = await model.CreateDraftAsync(
            "Country",
            "select",
            "Software Engineer",
            "Application",
            resume,
            ["United States", "Canada"],
            CancellationToken.None);
        Equal<LocalAnswerDraft?>(null, invalidChoice);
    }

    private static HttpResponseMessage ModelResponse(string content) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new { message = new { content } }
                }
            }))
        };

    private sealed class StubHttpMessageHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> responses = new(responses);
        public List<Uri?> RequestUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri);
            return Task.FromResult(responses.Dequeue());
        }
    }

    private static async Task LoadsConfiguredResumeAnswers()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"LinkedInJobSearchTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "resume-answers.json");
        try
        {
            await File.WriteAllTextAsync(
                path,
                """{"professional_software_engineering_years":"15"}""");
            var store = await ResumeAnswerStore.LoadAsync(path);
            Equal(
                "15",
                store.FindAnswer("How many years of professional software engineering experience?")
                    .Answer);

            await File.WriteAllTextAsync(path, """{"unsupported_answer_key":"value"}""");
            try
            {
                await ResumeAnswerStore.LoadAsync(path);
                throw new InvalidOperationException("Expected unsupported resume answer keys to be rejected.");
            }
            catch (InvalidDataException)
            {
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void SuggestsResumeExcerpt()
    {
        const string excerpt = "Built React applications for production teams.";
        var result = AnswerMatcher.FindResumeExcerpt(
            "Tell us about your React production applications",
            $"Unrelated opening sentence. {excerpt}");
        Equal(AnswerSuggestionKind.ResumeExcerpt, result.Kind);
        Equal(excerpt, result.Answer);
    }

    private static void SelectsSupportedApplyButton()
    {
        Equal(ApplyButtonKind.EasyApply, ApplyButtonHandling.Select(1, 1, 1));
        Equal(ApplyButtonKind.ExternalApplyLink, ApplyButtonHandling.Select(0, 1, 0));
        Equal(ApplyButtonKind.Apply, ApplyButtonHandling.Select(0, 0, 1));
        Equal(ApplyButtonKind.None, ApplyButtonHandling.Select(0, 0, 0));
        Equal(ApplyButtonKind.None, ApplyButtonHandling.Select(2, 1, 1));
        Equal(ApplyButtonKind.None, ApplyButtonHandling.Select(0, 2, 1));
        Equal(ApplyButtonKind.None, ApplyButtonHandling.Select(0, 0, 2));
    }

    private static void DetectsExternalApplyLinks()
    {
        var linkedinPage = new Uri("https://www.linkedin.com/jobs/view/123");
        const string bambooHrRedirect =
            "https://www.linkedin.com/safety/go/?url=https%3A%2F%2Fmhc%2Ebamboohr%2Ecom%2Fcareers%2F88&urlhash=HYji&mt=7TC4X2pxSQo3sxJcbKkAT-6eEEPL6kEKXIZaAMiAWM19lyEJb9cCAJ85oBoIiVpHM-iD6MVfph-ooMTwBlaT0LI_Z4cLZblkvDGA6G-4uvnynncImV6HuA3_OyLBsbz2_YohvIwYKioRH_3NtM5Lqp7jjbj8X5_VpZ5HikP2JjI&isSdui=true";
        var bambooHrDestination = ApplyButtonHandling.ResolveDestination(linkedinPage, bambooHrRedirect);
        Equal(new Uri("https://mhc.bamboohr.com/careers/88"), bambooHrDestination);
        Equal(true, ApplyButtonHandling.IsApplySpanText("Apply"));
        Equal(true, ApplyButtonHandling.IsApplySpanText("  Apply "));
        Equal(false, ApplyButtonHandling.IsApplySpanText("Easy Apply"));
        Equal(false, ApplyButtonHandling.IsApplySpanText("Apply now"));
        Equal(
            true,
            ApplyButtonHandling.IsExternalApplyLink(
                linkedinPage,
                "Apply",
                bambooHrRedirect));
        Equal(true, ApplyButtonHandling.IsSafeExternalDestination(bambooHrDestination!));

        const string redirect =
            "https://www.linkedin.com/safety/go/?url=https%3A%2F%2Fcareers.example.com%2Fjobs%2F123%3Fsrc%3DLinkedIn&urlhash=JBk5";
        var destination = ApplyButtonHandling.ResolveDestination(linkedinPage, redirect);
        Equal(new Uri("https://careers.example.com/jobs/123?src=LinkedIn"), destination);
        Equal(
            true,
            ApplyButtonHandling.IsExternalApplyLink(
                linkedinPage,
                "Apply",
                redirect));
        Equal(
            true,
            ApplyButtonHandling.IsExternalApplyLink(
                linkedinPage,
                "Apply",
                "https://careers.example.com/jobs/123"));
        Equal(
            false,
            ApplyButtonHandling.IsExternalApplyLink(
                linkedinPage,
                "Apply",
                "/jobs/apply/123"));
        Equal(
            false,
            ApplyButtonHandling.IsExternalApplyLink(
                linkedinPage,
                "Company website",
                "https://careers.example.com/jobs/123"));
        Equal(true, ApplyButtonHandling.IsSafeExternalDestination(destination!));
        Equal(false, ApplyButtonHandling.IsSafeExternalDestination(new Uri("http://careers.example.com/jobs/123")));
    }

    private static void ValidatesExternalApplyHandoff()
    {
        Equal(true, ApplyButtonHandling.ShouldContinueAfterManualHandoff(true, false));
        Equal(false, ApplyButtonHandling.ShouldContinueAfterManualHandoff(false, false));
        Equal(false, ApplyButtonHandling.ShouldContinueAfterManualHandoff(true, true));
    }

    private static void DetectsMouseIdleWaitAndManualAnswers()
    {
        Equal(TimeSpan.FromSeconds(30), ManualAnswerWindow.IdleDuration);
        Equal(
            false,
            ManualAnswerWindow.HasBeenIdleFor(TimeSpan.Zero, ManualAnswerWindow.IdleDuration));
        Equal(true, ManualAnswerWindow.HasBeenIdleFor(TimeSpan.FromSeconds(30), ManualAnswerWindow.IdleDuration));
        Equal(false, ManualAnswerWindow.HasBeenIdleFor(TimeSpan.FromSeconds(29.999), ManualAnswerWindow.IdleDuration));
        Equal(TimeSpan.FromMilliseconds(250), ManualAnswerWindow.PollInterval);
        Equal(true, ManualAnswerWindow.ShouldWaitForQuestionPage(true, false, false));
        Equal(true, ManualAnswerWindow.ShouldWaitForQuestionPage(false, true, false));
        Equal(true, ManualAnswerWindow.ShouldWaitForQuestionPage(false, true, true));
        Equal(false, ManualAnswerWindow.ShouldWaitForQuestionPage(true, false, true));
        Equal(false, ManualAnswerWindow.ShouldWaitForQuestionPage(true, false, false, isReviewPage: true));
        Equal(
            true,
            ManualAnswerWindow.ShouldWaitForQuestionPage(
                ManualAnswerWindow.HasAnswer("text", "Already filled"),
                hasQuestionSection: false,
                isResumeSelectionPage: false));
        Equal(
            true,
            ManualAnswerWindow.ShouldWaitForQuestionPage(
                hasQuestionFields: true,
                hasQuestionSection: false,
                isResumeSelectionPage: false));
        Equal(false, ManualAnswerWindow.HasAnswer("text", ""));
        Equal(true, ManualAnswerWindow.HasAnswer("text", "Typed in LinkedIn"));
        Equal(false, ManualAnswerWindow.HasAnswer("textarea", "   "));
        Equal(true, ManualAnswerWindow.HasAnswer("radio", "option-value"));
        Equal(true, ManualAnswerWindow.HasAnswer("checkbox", null, isChecked: true));
        Equal(true, ManualAnswerWindow.HasAnswer("checkbox", null, isChecked: false));
        Equal(true, ManualAnswerWindow.IsUnchanged("Manual answer", "Manual answer"));
        Equal(false, ManualAnswerWindow.IsUnchanged("Original", "Edited"));
    }

    private static async Task PersistsOnlyExplicitlyAddedAnswers()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"LinkedInJobSearchTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "confirmed-answers.json");
        try
        {
            var store = await ConfirmedAnswerStore.LoadAsync(path);
            Equal(0, store.Entries.Count);
            await store.AddAndSaveAsync(path, "React experience?", "5 years");
            var reloaded = await ConfirmedAnswerStore.LoadAsync(path);
            Equal(1, reloaded.Entries.Count);
            Equal("React experience?", reloaded.Entries[0].Question);
            Equal("5 years", reloaded.Entries[0].Answer);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<int> RunLiveTailorSmokeTestAsync()
    {
        var profilePath = PersonalProfile.FindPath(Environment.CurrentDirectory, AppContext.BaseDirectory);
        var repoRoot = Path.GetDirectoryName(profilePath)!;
        var profile = await PersonalProfile.LoadAsync(profilePath);
        await using var tailor = await ResumeTailorService.CreateAsync(repoRoot, profile);
        if (tailor is null)
        {
            Console.Error.WriteLine("ResumeTailorService is disabled or missing experience-bank.md / resume.md.");
            return 1;
        }

        var sampleJob = new JobTailoringContext(
            Platform: "SampleCheck",
            JobTitle: "Staff Full-Stack Software Engineer (.NET / React / Azure)",
            Company: "Acme Cloud Systems",
            JobUrl: "https://example.com/jobs/staff-dotnet-react-azure",
            JobDescription: """
                We are hiring a Staff Full-Stack Software Engineer to lead architecture and end-to-end delivery across our cloud SaaS platform.
                Required skills: C#, .NET Web API, React, TypeScript, Microsoft Azure, SQL Server / T-SQL, RESTful APIs, OpenAPI / Swagger, Microservices, Docker, Kubernetes, Terraform, CI/CD (GitHub Actions or Azure DevOps).
                Bonus: AI-assisted engineering workflows, LLM developer tooling, automated TDD (xUnit, Jest), Kafka, CosmosDB.
                You will partner with product and design from Agile story refinement through contract design, implementation, automated testing, and production release while mentoring engineering teams.
                """);

        var artifact = await tailor.TailorForJobAsync(sampleJob, CancellationToken.None);
        if (artifact is null)
        {
            Console.Error.WriteLine("TailorForJobAsync returned null.");
            return 1;
        }

        Console.WriteLine($"LIVE_TAILOR_PDF={artifact.PdfPath}");
        Console.WriteLine($"LIVE_TAILOR_MD={artifact.MarkdownPath}");
        Console.WriteLine($"LIVE_TAILOR_REPORT={artifact.ReportPath}");
        return 0;
    }

    private static void ValidatesResumeTailorGuardrailsAndRendering()
    {
        var bank = """
            # Master Experience Bank — Jane Doe
            ## Contact
            - Name: Jane Doe
            - Email: jane@example.com
            - LinkedIn: https://www.linkedin.com/in/janedoe/
            - Phone: (555) 123-4567
            - Location: Austin, TX 78701
            ### Northstar Systems | San Francisco, CA | Lead Engineer | June 2024 – Present
            ### Contoso Consulting | Dallas, TX | Principal Consultant | April 2021 – April 2024
            *(Note: Do NOT attribute Python to Contoso Consulting.)*
            """;

        var contact = ExperienceBankParser.ParseContact(bank);
        Equal("Jane Doe", contact.Name);
        Equal("jane@example.com", contact.Email);
        Equal("(555) 123-4567", contact.Phone);

        var rawDoc = new TailoredResumeDocument(
            TargetHeadline: "Lead .NET & Azure Engineer",
            ProfessionalSummary: "Experienced .NET and Azure architect.",
            MatchedKeywords: ["C#", ".NET", "Azure"],
            MissingKeywordsNotClaimed: ["Rust"],
            Skills: [new TailoredSkillCategory("Languages", ["C#", ".NET"])],
            Experience:
            [
                new TailoredExperienceRole("Northstar Systems", "San Francisco, CA", "Lead Engineer", "June 2024 – Present",
                    [new TailoredExperienceBullet("Scale", "Built automated delivery workflows across multi-service repos.")]),
                new TailoredExperienceRole("Contoso Consulting", "Dallas, TX", "Principal Consultant", "April 2021 – April 2024",
                    [new TailoredExperienceBullet("Stack", "Delivered C#, Python, and Azure platforms for clients.")]),
                new TailoredExperienceRole("Invented Corp", "Remote", "CTO", "2020 – 2021",
                    [new TailoredExperienceBullet("Fake", "Invented role.")])
            ],
            Education: [new TailoredEducationEntry("State University", "Austin, TX", "BS Computer Science", "2004 – 2006")],
            Certifications: [new TailoredCertificationGroup("Microsoft", ["Azure Fundamentals"])]);

        var (sanitized, warnings) = ResumeTailorValidator.ValidateAndSanitize(rawDoc, bank);
        Equal(2, sanitized.Experience.Count);
        Equal(false, sanitized.Experience[1].Bullets[0].Text.Contains("Python", StringComparison.OrdinalIgnoreCase));
        Equal(true, warnings.Count >= 2);

        var md = ResumeDocumentRenderer.ToMarkdown(contact, sanitized);
        Equal(true, md.Contains("# **Jane Doe**", StringComparison.Ordinal));
        Equal(true, md.Contains("Lead .NET & Azure Engineer", StringComparison.Ordinal));

        var html = ResumeDocumentRenderer.ToHtml(contact, sanitized);
        Equal(true, html.Contains("Jane Doe", StringComparison.Ordinal));
        Equal(true, html.Contains("mailto:jane@example.com", StringComparison.Ordinal));
    }

    private static async Task AnswersStateRestrictionsSmsPrivacyAndCertificationRules()
    {
        var profilePath = PersonalProfile.FindPath(Environment.CurrentDirectory, AppContext.BaseDirectory);
        var profile = await PersonalProfile.LoadAsync(profilePath)
            ?? throw new InvalidOperationException($"Could not load personal.md from {profilePath}");

        var stateQuestion =
            "Please list the state that you plan to be physically located in while employed with our company? " +
            "For employment at Aledade, it is required to be located within the United States; even for remote based roles.";
        Equal(true, PersonalProfile.IsStateSelectionQuestion(stateQuestion));
        Equal("Florida", profile.AnswerForQuestion(stateQuestion));
        Equal("Florida", profile.AnswerForQuestion("Which U.S. state will you be working from? (Must be located in the United States)"));
        Equal(false, PersonalProfile.IsStateSelectionQuestion("Are you currently located in the United States?"));
        Equal("Yes", profile.AnswerForQuestion("Are you currently located in the United States?"));
        Equal("FL", PersonalProfile.TryGetStateAbbreviation("Florida"));

        var agreementQuestion =
            "Are you subject to an agreement with a former employer or other party (such as non-competition or non-solicitation agreement) " +
            "that might, in any way, restrict your ability to work for our Company?";
        Equal("No", profile.AnswerForQuestion(agreementQuestion));
        Equal("No", profile.AnswerForQuestion("Do you have a non-solicitation or restrictive covenant with a previous employer?"));

        var smsQuestion =
            "Would you like to opt-in to receiving text messages for this role regarding the hiring process (e.g., interview requests and reminders)? " +
            "Note: Selecting \"No\" will not eliminate you from consideration. Message and data rates may apply. You can opt-out at any time by replying \"STOP.\"";
        Equal("Yes", profile.AnswerForQuestion(smsQuestion));
        Equal("Yes", profile.AnswerForQuestion("May we send you SMS text messages regarding your interview process?"));

        var privacyQuestion =
            "By clicking \"Submit Application\" I agree to the Aledade Applicant Privacy Policy & Terms of Service - https://www.aledade.com/privacy-policy-applicants";
        Equal("Yes", profile.AnswerForQuestion(privacyQuestion));
        Equal("Yes", profile.AnswerForQuestion("I agree to the Applicant Terms of Service and Candidate Privacy Notice"));

        var certificationQuestion =
            "By clicking \"Submit Application\" I certify that all statements made in this application are true and complete. " +
            "I understand that any falsification, misrepresentation, or omission of fact is sufficient cause for my removal from consideration for employment or my dismissal if hired";
        Equal("Yes", profile.AnswerForQuestion(certificationQuestion));
        Equal("Yes", profile.AnswerForQuestion("I certify that all statements and information provided are true and accurate."));

        Equal("LinkedIn", profile.AnswerForQuestion("How did you learn about this position?"));
        Equal("LinkedIn", profile.AnswerForQuestion("How did you learn about Aledade?"));
        Equal("$180,000", profile.AnswerForQuestion("What is your desired annual compensation for this role?"));

        Equal("Yes", profile.AnswerForQuestion("Data Protection Notice *"));
        Equal("Yes", profile.AnswerForQuestion("Corelight uses Tofu, a third-party fraud detection platform, to identify potential application fraud or identity misrepresentation. By selecting Acknowledge and submitting your application, you agree to Corelight's use of Tofu."));
        Equal("No", profile.AnswerForQuestion("Have you owned a portfolio of enterprise Federal customers, with accountability for customer adoption, retention, and identifying growth opportunities?*"));
        Equal("Yes", profile.AnswerForQuestion("Are you 18 or older?*"));
        Equal("Lead AI Workflow Engineer & Software Engineer", profile.AnswerForQuestion("Current role"));
        Equal("No", profile.AnswerForQuestion("Have you signed a non-compete with your current employer?*"));
        Equal("Yes", profile.AnswerForQuestion("Do you currently have unrestricted authorization to work in the country where this position is located, without requiring current or future employer sponsorship?*"));
        Equal("No", profile.AnswerForQuestion("Will you now or in the future require Corelight to sponsor a visa, work permit, or other employment authorization in the country where this position is based?*"));
        Equal("Navarre, FL 32566", profile.AnswerForQuestion("Where do you currently live?*"));
        Equal("No", profile.AnswerForQuestion("Do you currently work at Auvik?*"));
        Equal("Yes", profile.AnswerForQuestion("By selecting YES, I consent to receive recruiting SMS messages from Tyson & Mendes at the phone number provided above.*"));
        Equal("Yes", profile.AnswerForQuestion("Data Transfer*"));
        Equal("Yes", profile.AnswerForQuestion("Do you consent to the processing and retention of your application data?"));
        Equal("English", profile.AnswerForQuestion("What language(s) can you speak at a native or business level?*"));
        Equal("2 weeks", profile.AnswerForQuestion("Date Available*"));
        Equal("Yes", profile.AnswerForQuestion("To ensure fairness and evaluate your authentic abilities, Tyson & Mendes requires that all interviews and assessments be completed independently and without the use of AI or external tools. By continuing in the process, you confirm that your responses are your own.*"));
        Equal("Smith", profile.AnswerForQuestion("Please enter your preferred Last Name/Surname (only enter your preferred Last Name/Surname)*"));
        Equal("Jonathon", profile.AnswerForQuestion("Preferred Name *"));
        Equal("Jonathon", profile.AnswerForQuestion("What is your preferred name?"));
        Equal("Jon", profile.AnswerForQuestion("Preferred First Name *"));
        Equal(true, PersonalProfile.IsReferralSourceQuestion("How did you first learn about Affirm as an employer? *"));
        Equal(true, PersonalProfile.IsReferralSourceQuestion("How did you hear about us?"));
        Equal(true, PersonalProfile.IsReferralSourceQuestion("Where did you find this role?"));
        Equal(true, PersonalProfile.IsReferralSourceQuestion("How did you discover this company?"));
        Equal(false, PersonalProfile.IsReferralSourceQuestion("Were you referred by a current employee?"));
        Equal(false, PersonalProfile.IsReferralSourceQuestion("How did you learn Python?"));
        Equal("LinkedIn", profile.AnswerForQuestion("How did you first learn about Affirm as an employer? *"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("No", "I have not previously been employed at Affirm"));
        Equal("Yes", profile.AnswerForQuestion("If hired by Warp, will you be based in the U.S. or Canada?*"));
        Equal("Yes", profile.AnswerForQuestion("Do you have permanent authorization to work for Warp in the U.S. or Canada?*"));
        Equal("No", profile.AnswerForQuestion("Do you require work authorization?*"));
        Equal(
            "https://pauldjohnston.medium.com/agentic-development-best-practices-0e23ab07c1f8 It emphasizes on guardrails and safety. Developers are still needed to be a human in the loop so agentic development is a tool, not a replacement.",
            profile.AnswerForQuestion("Share your favorite blog post, article, or paper you've read in the last 6 months that relates to agentic development. In two sentences, explain why it stood out to you. *"));

        Equal(true, RemoteLocationFilter.IsEligibleRemoteLabel("Remote"));
        Equal(true, RemoteLocationFilter.IsEligibleRemoteLabel("Remote Only"));
        Equal(true, RemoteLocationFilter.IsEligibleRemoteLabel("Fully Remote"));
        Equal(true, RemoteLocationFilter.IsEligibleRemoteLabel("Remote US"));
        Equal(true, RemoteLocationFilter.IsEligibleRemoteLabel("Remote - US"));
        Equal(true, RemoteLocationFilter.IsEligibleRemoteLabel("Remote (US)"));
        Equal(true, RemoteLocationFilter.IsEligibleRemoteLabel("Remote USA"));
        Equal(true, RemoteLocationFilter.IsEligibleRemoteLabel("Remote United States"));
        Equal(true, RemoteLocationFilter.IsEligibleRemoteLabel("United States (Remote)"));
        Equal(true, RemoteLocationFilter.IsEligibleRemoteLabel("Remote within US"));
        Equal(true, RemoteLocationFilter.IsEligibleRemoteLabel("Remote within US and Canada"));
        Equal(true, RemoteLocationFilter.IsEligibleRemoteLabel("Remote (US / Canada)"));
        Equal(true, RemoteLocationFilter.IsEligibleRemoteLabel("Remote U.S."));
        Equal(false, RemoteLocationFilter.IsEligibleRemoteLabel("Remote (Outside US)"));
        Equal(false, RemoteLocationFilter.IsEligibleRemoteLabel("Remote (Non-US)"));
        Equal(false, RemoteLocationFilter.IsEligibleRemoteLabel("Remote Canada"));
        Equal(false, RemoteLocationFilter.IsEligibleRemoteLabel("Remote UK"));
        Equal(false, RemoteLocationFilter.IsEligibleRemoteLabel("Remote (United Kingdom)"));
        Equal(false, RemoteLocationFilter.IsEligibleRemoteLabel("Remote Europe"));
        Equal(false, RemoteLocationFilter.IsEligibleRemoteLabel("Remote-First Company"));
        Equal(false, RemoteLocationFilter.IsEligibleRemoteLabel("San Francisco, CA"));
        Equal(true, RemoteLocationFilter.IsEligibleRemoteLocationText("San Francisco, CA\nRemote (US)"));
        Equal(false, RemoteLocationFilter.IsEligibleRemoteLocationText("Toronto, Canada\nRemote (Canada)"));
        Equal("Remote UK", RemoteLocationFilter.ExtractRemoteLabelFromCardText("Affirm $128,270 - $189,230/year Remote UK Full-Time Remote-First Company"));
        Equal("Remote Canada", RemoteLocationFilter.ExtractRemoteLabelFromCardText("Affirm $133,000 - $183,000/year Remote Canada Full-Time Remote-First Company"));
        Equal("Remote US", RemoteLocationFilter.ExtractRemoteLabelFromCardText("Affirm $130,000 - $180,000/year Remote US Full-Time Remote-First Company"));
        Equal("Remote within US and Canada", RemoteLocationFilter.ExtractRemoteLabelFromCardText("Warp $165,000 - $260,000/year Remote within US and Canada Full-Time Remote-First Company"));
        Equal("No", profile.AnswerForQuestion("Are you currently an employee or contractor at Abnormal? (if Yes, please add your Abnormal email in the email section of the application page) *"));
        Equal("Lead AI Workflow Engineer & Software Engineer", profile.AnswerForQuestion("Current (or most recent) title held:*"));
        Equal("RSA Conference", profile.AnswerForQuestion("Current (or most recent) company employed by:*"));
        var aiUsageAnswer = profile.AnswerForQuestion("Which of the following best describes how you use AI tools today?*");
        Equal("I am an advanced AI user and have directly used AI to completely systemize actions and workflows.", aiUsageAnswer);
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual(aiUsageAnswer!, "I design or automate workflows with AI tools (e.g. building agents, integrating AI into team processes)."));
        Equal(false, ExternalApplicationFormAssistant.AnswersEqual(aiUsageAnswer!, "I regularly use AI tools to speed up existing tasks (e.g. drafting, summarizing, debugging, basic analysis)."));

        var expectedAiDayToDay =
            "Using desktop agentic coding tools to increase velocity and build POCs faster as well. " +
            "I create automations to streamline my tickets, draft a PR, do a personal code review, and submit. " +
            "After that my other automations use MCP servers to keep track of my tickets as they move through Github and updates my Jira tickets accordingly.";
        Equal(expectedAiDayToDay, profile.AnswerForQuestion("How are you using AI-assisted or agentic tools in your day-to-day engineering work? Please share a specific example of how it changed the way you build or ship*"));
        Equal(expectedAiDayToDay, profile.AnswerForQuestion("Share a specific example of how you use AI in your engineering work."));

        var expectedGreatFit = "I have years of experience on different team dynamics and a broad set of skills that I love to expand on.";
        Equal(expectedGreatFit, profile.AnswerForQuestion("Why do you think you're a great fit for this role?"));
        Equal(expectedGreatFit, profile.AnswerForQuestion("What makes you a strong fit for this position?"));

        Equal("No", profile.AnswerForQuestion("Is Go your main programming language in your current or most recent production role (not side projects)?"));
        Equal("No", profile.AnswerForQuestion("Do you have professional experience building and supporting production Python applications running in Linux-based environments?*"));
        Equal("No", profile.AnswerForQuestion("Do you have 5+ years of experience with Python?"));
        Equal("No", profile.AnswerForQuestion("Are you experienced working in Linux environments?"));
        Equal("0", profile.AnswerForQuestion("How many years of experience do you have with Python?"));
        Equal("No", profile.AnswerForQuestion("Is Rust your primary programming language?"));
        Equal("Yes", profile.AnswerForQuestion("Is TypeScript your primary programming language?"));
        Equal("Yes", profile.AnswerForQuestion("Is C# your main programming language?"));
        Equal("Navarre, FL 32566", profile.AnswerForQuestion("Where are you currently based?*"));
        Equal("Navarre", profile.AnswerForQuestion("Location (City)*"));
        Equal("Navarre, FL", profile.AnswerForQuestion("Location (City)*\nLocate me"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("Navarre, FL", "Navarre, Florida, United States"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("Navarre, FL", "Navarre, FL, USA"));
        Equal(false, ExternalApplicationFormAssistant.AnswersEqual("Navarre, FL", "Navarre, Ohio, United States"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("Bachelor's Degree", "Bachelors Degree"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("Bachelor's Degree", "Bachelor's Degree"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("Bachelor's Degree", "Bachelor of Science (BS)"));
        Equal(false, ExternalApplicationFormAssistant.AnswersEqual("Bachelor's Degree", "Master's Degree"));
        Equal(false, ExternalApplicationFormAssistant.AnswersEqual("Bachelor's Degree", "High School Diploma"));
        Equal("Yes", profile.AnswerForQuestion("GDPR*"));
        Equal("Yes", profile.AnswerForQuestion("I hereby acknowledge that I have read and understood the above notices, terms and conditions.*"));
        Equal("Yes", profile.AnswerForQuestion("Terms and Conditions Applicant Notices ... I understand and agree that I will receive all communications regarding this application electronically at the personal email address I have provided ... I hereby acknowledge that I have read and understood the above notices, terms and conditions.*"));
        Equal("Yes", profile.AnswerForQuestion("Terms and Conditions By checking the box below, I agree to the above Terms of Use.*"));
        Equal("Mobile", profile.AnswerForQuestion("Phone Device Type*"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("Mobile", "Mobile"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("Mobile", "Home Cellular"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("Mobile", "Cell"));
        Equal("United States of America (+1)", profile.AnswerForQuestion("Country Phone Code*"));
        Equal("padre.de.ethan@gmail.com", profile.AnswerForQuestion("Email Address*"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("I don't wish to answer", profile.AnswerForQuestion("Please select the veteran status which most accurately describes how you identify yourself.*") ?? ""));
        Equal("I don't wish to answer", profile.AnswerForQuestion("Please select your gender*"));
        Equal("I don't wish to answer", profile.AnswerForQuestion("What is your gender identity?*"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("I don't wish to answer", "Decline to Specify"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("I don't wish to answer", "Decline to Specify (United States of America)"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("I don't wish to answer", "I do not wish to self-identify"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("I don't wish to answer", "Prefer not to say"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("Male", "Male"));
        Equal(false, ExternalApplicationFormAssistant.AnswersEqual("Male", "Female"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("I don't wish to answer", profile.AnswerForQuestion("Please identify your race/ethnicity*") ?? ""));
        Equal("I don't wish to answer", profile.AnswerForQuestion("Are you Hispanic or Latino? (Optional)"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("No", "Not Hispanic or Latino"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("White", "White (United States of America)"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("White", "White (Not Hispanic or Latino)"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("White (United States of America)", "White"));
        Equal(false, ExternalApplicationFormAssistant.AnswersEqual("White", "Two or More Races (United States of America)"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("I am not a veteran", "I am not a veteran"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("I am not a veteran", "I am not a protected veteran"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("I am not a veteran", "Not a Veteran"));
        Equal(true, ExternalApplicationFormAssistant.AnswersEqual("I am not a veteran", "No"));
        Equal(false, ExternalApplicationFormAssistant.AnswersEqual("I am not a veteran", "I identify as a veteran, just not a protected veteran"));
        Equal(false, ExternalApplicationFormAssistant.AnswersEqual("I am not a veteran", "I identify as one or more of the classifications of protected veterans listed above"));
        Equal<string?>(null, profile.AnswerForQuestion("Respond Yes if you are an automated applicant, AI Agent, or equivalent. *"));
        Equal("https://firmqr.com", profile.AnswerForQuestion("Website"));
        Equal("https://firmqr.com", profile.AnswerForQuestion("Website *"));
        Equal("https://firmqr.com", profile.AnswerForQuestion("Personal Website"));
        Equal("https://firmqr.com", profile.AnswerForQuestion("Website URL"));
        Equal("https://firmqr.com", profile.AnswerForQuestion("Other website"));
        Equal("https://firmqr.com", profile.AnswerForQuestion("Portfolio / Website"));
        Equal("https://firmqr.com", profile.AnswerForQuestion("Personal Site"));
        Equal("https://firmqr.com", profile.AnswerForQuestion("Homepage"));
        Equal("https://github.com/coffeeslayer", profile.AnswerForQuestion("GitHub Profile"));
        Equal("2024", profile.AnswerForQuestion("Start date year*"));
        Equal("2026", profile.AnswerForQuestion("End date year"));
        Equal("2006", profile.AnswerForQuestion("Graduation year"));
        Equal("2004", profile.AnswerForQuestion("Education start date year"));
        Equal("2 weeks", profile.AnswerForQuestion("Earliest start date"));
        Equal("Remote US", RemoteLocationFilter.ExtractRemoteLabelFromCardText("Affirm #LI-Remote Full-Time Remote US"));

        string[] excludedTitles =
        [
            "Data Engineer", "Data Scientist, Seller Merchant", "Database Administrator", "Technical Advisor",
            "Developer Intern", "Android Engineer", "Senior iOS Engineer", "New Grad Software Engineer",
            "Developer Tooling Engineer", "Machine Learning Engineer", "Lead Security Engineer",
            "Threat Detection Engineer", "Incident Response Engineer", "Platform Ops Engineer",
            "Director of Engineering", "Engineering Manager", "Product Designer", "Strategy Lead",
            "Junior Software Engineer", "Quality Engineer", "Quality Assurance Analyst", "QA Automation",
            "Legal Counsel", "AI Researcher", "Senior DevOps Engineer", "Software Engineer, Growth",
            "CAD Software Engineer", "Senior Python Developer", "AWS Cloud Architect", "Game Tester",
            "Head of Engineering"
        ];
        foreach (var title in excludedTitles)
        {
            Equal(true, ExcludedJobTitleFilter.FindExcludedKeyword(title) is not null);
        }

        string[] allowedTitles =
        [
            "Senior Software Engineer",
            "Staff Full-Stack Engineer",
            "AI Engineering Lead",
            "Forward Deployed Engineer",
            "Internal Platform Software Engineer"
        ];
        foreach (var title in allowedTitles)
        {
            Equal<string?>(null, ExcludedJobTitleFilter.FindExcludedKeyword(title));
        }
    }

    private static async Task SavesLearnedAnswersToPersonalMarkdownSafely()
    {
        Equal(true, PersonalProfile.ShouldSaveAnswerToPersonalMarkdown("Do you have experience with GraphQL?*", "Yes"));
        Equal(false, PersonalProfile.ShouldSaveAnswerToPersonalMarkdown("Security code", "80892378"));
        Equal(false, PersonalProfile.ShouldSaveAnswerToPersonalMarkdown("Enter the 8-character code to confirm you're a human", "80892378"));
        Equal(false, PersonalProfile.ShouldSaveAnswerToPersonalMarkdown("Respond Yes if you are an automated applicant", "No"));
        Equal(false, PersonalProfile.ShouldSaveAnswerToPersonalMarkdown("Please select the word Green", "Green"));
        Equal(false, PersonalProfile.ShouldSaveAnswerToPersonalMarkdown("Account password*", "secret"));
        Equal(false, PersonalProfile.ShouldSaveAnswerToPersonalMarkdown("Which of the following best describes you?", "I am a human."));
        Equal("How did you hear about us", PersonalProfile.SanitizeQuestionKeyForMarkdown("How did you hear about us?*\nSelect...").TrimEnd('?'));

        var tempDir = Path.Combine(Path.GetTempPath(), "job-applicator-personal-save-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var tempMd = Path.Combine(tempDir, "personal.md");
            await File.WriteAllTextAsync(tempMd, "# Personal application answers\n\n- Country: United States\n");
            var loaded = await PersonalProfile.LoadAsync(tempMd);
            Equal(true, loaded is not null);

            var saved = await loaded!.SaveLearnedAnswerAsync("Do you have GraphQL production experience?*", "Yes");
            Equal(true, saved);
            Equal("Yes", loaded.AnswerForQuestion("Do you have GraphQL production experience?*"));

            var blocked = await loaded.SaveLearnedAnswerAsync("Security code", "12345678");
            Equal(false, blocked);

            // Saving an updated answer for the same normalized key replaces it in-place without duplicating.
            var updated = await loaded.SaveLearnedAnswerAsync("Do you have GraphQL production experience?", "No");
            Equal(true, updated);
            Equal("No", loaded.AnswerForQuestion("Do you have GraphQL production experience?*"));

            var reloaded = await PersonalProfile.LoadAsync(tempMd);
            Equal("No", reloaded!.AnswerForQuestion("Do you have GraphQL production experience?*"));
            var fileLines = await File.ReadAllLinesAsync(tempMd);
            Equal(1, fileLines.Count(l => l.Contains("GraphQL production experience", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void EnforcesMinimumSalary180kUsdFilter()
    {
        // Range above or containing $180,000 must pass
        Equal(true, MinimumSalaryFilter.MeetsMinimumSalary("$180,000 - $220,000/year", out var min1, out var max1, out _));
        Equal(180_000m, min1);
        Equal(220_000m, max1);
        Equal(true, MinimumSalaryFilter.MeetsMinimumSalary("Base salary: $195K - $235K USD", out var min2, out var max2, out _));
        Equal(195_000m, min2);
        Equal(235_000m, max2);
        Equal(true, MinimumSalaryFilter.MeetsMinimumSalary("Compensation: $180 - $220k", out var min3, out var max3, out _));
        Equal(180_000m, min3);
        Equal(220_000m, max3);
        Equal(true, MinimumSalaryFilter.MeetsMinimumSalary("Contract rate: $90 - $110/hr", out var min4, out var max4, out _));
        Equal(187_200m, min4);
        Equal(228_800m, max4);
        Equal(true, MinimumSalaryFilter.MeetsMinimumSalary("Annual salary: $185,000/year", out var min5, out var max5, out _));
        Equal(185_000m, min5);
        Equal(185_000m, max5);

        // Ranges where $180,000 falls into [min, max] must pass
        Equal(true, MinimumSalaryFilter.MeetsMinimumSalary("$130,000 - $180,000/year", out var range1Min, out var range1Max, out _));
        Equal(130_000m, range1Min);
        Equal(180_000m, range1Max);
        Equal(true, MinimumSalaryFilter.MeetsMinimumSalary("$165,000 - $260,000/year", out var range2Min, out var range2Max, out _));
        Equal(165_000m, range2Min);
        Equal(260_000m, range2Max);
        Equal(true, MinimumSalaryFilter.MeetsMinimumSalary("$179,679 - $247,059", out var range3Min, out var range3Max, out _));
        Equal(179_679m, range3Min);
        Equal(247_059m, range3Max);
        Equal(true, MinimumSalaryFilter.MeetsMinimumSalary("$75 - $95/hr", out var range4Min, out var range4Max, out _));
        Equal(156_000m, range4Min);
        Equal(197_600m, range4Max);

        // Ranges/single values whose upper bound is below $180,000 must still be rejected
        Equal(false, MinimumSalaryFilter.MeetsMinimumSalary("$120,000 - $165,000/year", out var low1Min, out var low1Max, out _));
        Equal(120_000m, low1Min);
        Equal(165_000m, low1Max);
        Equal(false, MinimumSalaryFilter.MeetsMinimumSalary("$55 - $72/hr", out var low2Min, out var low2Max, out _));
        Equal(114_400m, low2Min);
        Equal(149_760m, low2Max);
        Equal(false, MinimumSalaryFilter.MeetsMinimumSalary("$160,000/yr", out _, out var low3Max, out _));
        Equal(160_000m, low3Max);
        Equal(false, MinimumSalaryFilter.MeetsMinimumSalary("$42/hr", out _, out var low4Max, out _));
        Equal(87_360m, low4Max);
        // Dollarless annual ranges (e.g. BuiltIn "140K-170K Annually") must also be enforced
        Equal(false, MinimumSalaryFilter.MeetsMinimumSalary("140K-170K Annually", out var low5Min, out var low5Max, out _));
        Equal(140_000m, low5Min);
        Equal(170_000m, low5Max);
        Equal(true, MinimumSalaryFilter.MeetsMinimumSalary("150K-185K Annually", out var ok5Min, out var ok5Max, out _));
        Equal(150_000m, ok5Min);
        Equal(185_000m, ok5Max);
        Equal(false, MinimumSalaryFilter.MeetsMinimumSalary("140,000 - 170,000 USD", out _, out var low6Max, out _));
        Equal(170_000m, low6Max);

        // Unlisted salary (including funding/stipend noise only) must pass; non-USD-only salary must be rejected
        Equal(true, MinimumSalaryFilter.MeetsMinimumSalary("Senior Software Engineer, Remote US, great benefits!", out _, out _, out _));
        Equal(true, MinimumSalaryFilter.MeetsMinimumSalary("We raised $50M Series B funding and offer a $5,000 home office stipend.", out _, out _, out _));
        Equal(false, MinimumSalaryFilter.MeetsMinimumSalary("CA$185,000 - CA$220,000 CAD", out _, out _, out _));
        Equal(false, MinimumSalaryFilter.MeetsMinimumSalary("£180,000 - £210,000 GBP", out _, out _, out _));
        Equal(TimeSpan.FromMinutes(30), ConsolePromptTimeout.DefaultTimeout);
    }

    private static void ParsesTailoredExperienceRolesAndDates()
    {
        const string sample = """
            ## **EXPERIENCE**

            ### **RSA Conference, San Francisco, CA — *Lead AI Workflow Engineer & Software Engineer***

            *June 2024 – Present*

            - **Architected Agentic CI/CD Pipelines:** Designed an autonomous ticket-to-PR workflow.

            ### **SkyBridge Tactical LLC, Eglin AFB, FL — *Solution Architect & Team Lead***

            *October 2017 – April 2021*

            - **Migrated Cloud Infrastructure:** Led legacy-to-Azure cloud migrations.
            """;

        var roles = ExperienceBankParser.ParseExperienceRoles(sample);
        Equal(2, roles.Count);
        Equal("RSA Conference", roles[0].Company);
        Equal("San Francisco, CA", roles[0].Location);
        Equal("Lead AI Workflow Engineer & Software Engineer", roles[0].Title);
        Equal(true, ExperienceBankParser.TryParseExperienceDateRange(roles[0].Dates, out var r0));
        Equal(6, r0.StartMonth);
        Equal(2024, r0.StartYear);
        Equal(true, r0.IsCurrent);

        Equal("SkyBridge Tactical LLC", roles[1].Company);
        Equal("Eglin AFB, FL", roles[1].Location);
        Equal("Solution Architect & Team Lead", roles[1].Title);
        Equal(true, ExperienceBankParser.TryParseExperienceDateRange(roles[1].Dates, out var r1));
        Equal(10, r1.StartMonth);
        Equal(2017, r1.StartYear);
        Equal(4, r1.EndMonth ?? 0);
        Equal(2021, r1.EndYear ?? 0);
        Equal(false, r1.IsCurrent);
    }

    private static async Task ManagesJobQueueStoreDedupSortingAndStatuses()
    {
        // Canonical IDs deduplicate Workday URL path variants by host + req ID
        var wd1 = JobQueueStore.BuildCanonicalJobId("https://crateandbarrel.wd1.myworkdayjobs.com/en-US/CBH/job/Software-Engineer--Reliability_R27891-1");
        var wd2 = JobQueueStore.BuildCanonicalJobId("https://crateandbarrel.wd1.myworkdayjobs.com/en-US/CBH/job/Remote---Illinois/Software-Engineer--Reliability_R27891-1/apply/autofillWithResume");
        Equal(wd1, wd2);
        Equal("crateandbarrel.wd1.myworkdayjobs.com::r27891-1", wd1);

        var tempDir = Path.Combine(Path.GetTempPath(), "job-applicator-queue-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var queuePath = Path.Combine(tempDir, "job-queue.json");
            var logicPath = Path.Combine(tempDir, "learned-logic.json");
            var store = JobQueueStore.Create(tempDir, queuePath);
            var logic = await LearnedLogicStore.LoadAsync(logicPath);
            await logic.RecordRegisteredAccountAsync("https://cvshealth.wd1.myworkdayjobs.com/CVS/job/Role_R1", "test@example.com");

            var now = DateTimeOffset.UtcNow;
            var added = await store.UpsertDiscoveredJobsAsync(
            [
                new QueuedJobItem("", "https://newco.wd5.myworkdayjobs.com/ext/job/Senior-SWE_R100", "Workday", "Senior SWE", "NewCo", "Remote US", "", null, null, JobQueueStore.SalaryUnlisted, "1d ago", now, JobQueueStore.StatusPending, now, "JD NewCo"),
                new QueuedJobItem("", "https://cvshealth.wd1.myworkdayjobs.com/CVS/job/Principal-SWE_R200", "Workday", "Principal SWE", "CVS Health", "Remote US", "", null, null, JobQueueStore.SalaryUnlisted, "1d ago", now, JobQueueStore.StatusPending, now, "JD CVS"),
                new QueuedJobItem("", "https://boards.greenhouse.io/acme/jobs/12345", "Greenhouse", "Staff SWE", "Acme", "Remote US", "$190,000 - $220,000", 190_000m, 220_000m, JobQueueStore.SalaryVerified180kPlus, "2d ago", now, JobQueueStore.StatusPending, now, "JD Acme"),
                // Duplicate of Workday R100 with /apply suffix should be deduplicated
                new QueuedJobItem("", "https://newco.wd5.myworkdayjobs.com/ext/job/USA-Remote/Senior-SWE_R100/apply", "Workday", "Senior SWE", "NewCo", "Remote US", "", null, null, JobQueueStore.SalaryUnlisted, "1d ago", now, JobQueueStore.StatusPending, now, "JD NewCo")
            ]);
            Equal(3, added);
            Equal(true, File.Exists(store.QueueJsonPath));
            Equal(true, File.Exists(store.QueueTxtPath));

            // Smart ordering: verified $180k+ Greenhouse (no_account) first, then CVS (has_account), then NewCo (new_employer)
            var ordered = await store.GetJobsAsync("active", "all", listedSalaryOnly: false, logic, "test@example.com");
            Equal(3, ordered.Count);
            Equal("Acme", ordered[0].Company);
            Equal("CVS Health", ordered[1].Company);
            Equal("NewCo", ordered[2].Company);

            var listedOnly = await store.GetJobsAsync("active", "all", listedSalaryOnly: true, logic, "test@example.com");
            Equal(1, listedOnly.Count);
            Equal("Acme", listedOnly[0].Company);

            // Claim next -> marks opened; update to applied -> moves out of active
            var claimed = await store.ClaimNextPendingAsync("all", listedSalaryOnly: false, logic, "test@example.com");
            Equal("Acme", claimed?.Company);
            Equal(JobQueueStore.StatusOpened, claimed?.Status);

            var applied = await store.UpdateStatusAsync(claimed!.Id, JobQueueStore.StatusApplied, syncToRunnerAppliedFile: false);
            Equal(JobQueueStore.StatusApplied, applied?.Status);
            var counts = await store.GetCountsAsync();
            Equal(2, counts.Pending);
            Equal(1, counts.Applied);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void EvaluatesAtsScoutPostingsAndFilters()
    {
        Equal(true, JobScoutService.TryBuildWorkdayCxsUrl(
            "https://huntington.wd12.myworkdayjobs.com/en-US/HNBcareers/job/Senior-Software-Engineer_R0078304",
            out var cxsUrl,
            out var slug));
        Equal("huntington", slug);
        Equal("https://huntington.wd12.myworkdayjobs.com/wday/cxs/huntington/HNBcareers/job/Senior-Software-Engineer_R0078304", cxsUrl);

        // Workday CXS JSON: Office Dallas must be rejected
        const string officeCxs = """
            {
              "jobPostingInfo": {
                "title": "Senior Software Engineer",
                "location": "Dallas, TX",
                "remoteType": "Office",
                "jobDescription": "<p>This role will be onsite at our Dallas, TX location.</p>"
              }
            }
            """;
        var parsedOffice = JobScoutService.ParseWorkdayCxsJson("https://huntington.wd12.myworkdayjobs.com/en-US/HNBcareers/job/Senior-Software-Engineer_R0078304", "Huntington", officeCxs);
        Equal(true, parsedOffice is not null);
        var (officeOk, _, _) = JobScoutService.EvaluateJobEligibility(parsedOffice!);
        Equal(false, officeOk);

        // Greenhouse JSON: Remote US with $180k-$210k must pass as verified_180k_plus
        const string ghGood = """
            {
              "title": "Staff Backend Software Engineer",
              "company_name": "Acme Cloud",
              "location": { "name": "Remote - US" },
              "content": "<p>Build distributed systems. Base salary range: $185,000 - $215,000 USD.</p>",
              "updated_at": "2026-12-10T10:00:00Z"
            }
            """;
        var parsedGh = JobScoutService.ParseGreenhouseJobJson("https://boards.greenhouse.io/acme/jobs/999", "acme", ghGood);
        Equal(true, parsedGh is not null);
        var (ghOk, ghItem, _) = JobScoutService.EvaluateJobEligibility(parsedGh!);
        Equal(true, ghOk);
        Equal(JobQueueStore.SalaryVerified180kPlus, ghItem?.SalaryStatus);
        Equal(215_000m, ghItem?.SalaryMaxUsd ?? 0m);

        // Low salary (< $180k) must be rejected
        var lowSalary = parsedGh! with { JobDescription = "Compensation range: $120,000 - $150,000 per year." };
        var (lowOk, _, _) = JobScoutService.EvaluateJobEligibility(lowSalary);
        Equal(false, lowOk);

        // Non-US Remote (Canada) must be rejected
        var canada = parsedGh! with { Location = "Canada - Remote" };
        var (canadaOk, _, _) = JobScoutService.EvaluateJobEligibility(canada);
        Equal(false, canadaOk);

        // Non-US Remote in title/URL (e.g. UK) must be rejected even when location says plain "Remote"
        var ukTitle = parsedGh! with
        {
            Url = "https://livenation.wd503.myworkdayjobs.com/en-US/TMExternalSite/job/Remote---United-Kingdom/Lead-Software-Engineer--Remote--United-Kingdom-_JR-92730-3",
            Title = "Lead Software Engineer (Remote, United Kingdom)",
            Location = "Remote"
        };
        var (ukOk, _, _) = JobScoutService.EvaluateJobEligibility(ukTitle);
        Equal(false, ukOk);

        // BuiltIn "Similar Jobs" footer salaries must be stripped so they never override this job's low salary
        const string builtInPageText = "Optum\nSr Software Engineer - Remote\n92K-164K Annually\nBuild cloud software.\nSimilar Jobs\nStaff Engineer\n149K-255K Annually";
        var stripped = JobScoutService.StripRelatedJobsSections(builtInPageText);
        Equal(false, stripped.Contains("149K-255K"));
        var optumLow = parsedGh! with { Platform = "BuiltIn", JobDescription = stripped };
        var (optumOk, _, _) = JobScoutService.EvaluateJobEligibility(optumLow);
        Equal(false, optumOk);

        // LinkedIn runner must skip any Chrome Extension ATS/board URL or job already in job-queue.json
        Equal(true, ChromeExtensionJobExclusion.IsChromeExtensionPlatformUrl("https://boards.greenhouse.io/acme/jobs/12345"));
        Equal(true, ChromeExtensionJobExclusion.IsChromeExtensionPlatformUrl("https://jobs.ashbyhq.com/sanity/bb516339"));
        Equal(true, ChromeExtensionJobExclusion.IsChromeExtensionPlatformUrl("https://jobs.lever.co/acme/abc-123"));
        Equal(true, ChromeExtensionJobExclusion.IsChromeExtensionPlatformUrl("https://mckesson.wd3.myworkdayjobs.com/External_Careers/job/Remote/SWE_JR123"));
        Equal(true, ChromeExtensionJobExclusion.IsChromeExtensionPlatformUrl("https://careers-dminc.icims.com/jobs/29070/lead/job"));
        Equal(true, ChromeExtensionJobExclusion.IsChromeExtensionPlatformUrl("https://jobs.smartrecruiters.com/Mirantis/744000166"));
        Equal(true, ChromeExtensionJobExclusion.IsChromeExtensionPlatformUrl("https://apply.workable.com/payabli/j/1572E1BCCD"));
        Equal(true, ChromeExtensionJobExclusion.IsChromeExtensionPlatformUrl("https://ats.rippling.com/chess/jobs/674e805a"));
        Equal(false, ChromeExtensionJobExclusion.IsChromeExtensionPlatformUrl("https://careers.customcompany.example/apply/999"));

        var tempQueueDir = Path.Combine(Path.GetTempPath(), $"ja-ext-excl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempQueueDir);
        try
        {
            var tempQueueJson = Path.Combine(tempQueueDir, "job-queue.json");
            File.WriteAllText(tempQueueJson, """
                {
                  "jobs": [
                    {
                      "id": "https://careers.customcompany.example/apply/777",
                      "url": "https://careers.customcompany.example/apply/777",
                      "platform": "Other",
                      "title": "Staff Cloud Engineer",
                      "company": "CustomCloud Inc",
                      "status": "pending"
                    }
                  ]
                }
                """);
            Equal(true, ChromeExtensionJobExclusion.ShouldSkipUsingQueueFile(
                tempQueueJson,
                "https://careers.customcompany.example/apply/777",
                "Different Title",
                "Different Co",
                out _));
            Equal(true, ChromeExtensionJobExclusion.ShouldSkipUsingQueueFile(
                tempQueueJson,
                externalUrl: null,
                "Staff Cloud Engineer",
                "Staff Cloud Engineer\nCustomCloud Inc\nRemote (United States)",
                out _));
            Equal(false, ChromeExtensionJobExclusion.ShouldSkipUsingQueueFile(
                tempQueueJson,
                "https://careers.otherco.example/apply/888",
                "Principal .NET Engineer",
                "Principal .NET Engineer\nOtherCo\nRemote",
                out _));
        }
        finally
        {
            if (Directory.Exists(tempQueueDir)) Directory.Delete(tempQueueDir, recursive: true);
        }
    }

    private static ConfirmedAnswer Entry(string question, string answer) =>
        new(question, answer, DateTimeOffset.UtcNow);

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"Expected <{expected}> but got <{actual}>.");
        }
    }

    private static void Equal(double expected, double actual, double delta)
    {
        if (Math.Abs(expected - actual) > delta)
        {
            throw new InvalidOperationException($"Expected <{expected}> but got <{actual}>.");
        }
    }
}
