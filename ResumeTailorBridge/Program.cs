using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

var scoutOnce = args.Any(a => a.Equals("--scout-once", StringComparison.OrdinalIgnoreCase));
var disableAutoScout = args.Any(a => a.Equals("--no-auto-scout", StringComparison.OrdinalIgnoreCase));
var scoutOnlyPlatforms = args
    .Where(a => a.StartsWith("--platform=", StringComparison.OrdinalIgnoreCase))
    .Select(a => a["--platform=".Length..].Trim())
    .Where(p => !string.IsNullOrWhiteSpace(p))
    .ToList();

var port = 17420;
if (int.TryParse(Environment.GetEnvironmentVariable("RESUME_BRIDGE_PORT"), out var envPort) && envPort > 1024 && envPort < 65535)
{
    port = envPort;
}

var repoRoot = FindRepositoryRoot();
RepositoryDotEnv.Load(repoRoot);

var personalPath = Path.Combine(repoRoot, "personal.md");
PersonalProfile? profile = File.Exists(personalPath) ? await PersonalProfile.LoadAsync(personalPath) : null;
var defaultResumePath = Path.Combine(repoRoot, "Resume.pdf");
var accountEmail = Environment.GetEnvironmentVariable("WORKDAY_EMAIL")?.Trim();
if (string.IsNullOrWhiteSpace(accountEmail))
{
    accountEmail = profile?.Email?.Trim();
}

var learnedLogic = await LearnedLogicStore.LoadAsync();
var queueStore = JobQueueStore.Create(repoRoot);
var scoutService = new JobScoutService(queueStore);

var scoutIntervalMinutes = 60;
if (int.TryParse(Environment.GetEnvironmentVariable("SCOUT_INTERVAL_MINUTES"), out var envInterval) && envInterval >= 0)
{
    scoutIntervalMinutes = envInterval;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

if (scoutOnce)
{
    Console.WriteLine("============================================================");
    Console.WriteLine(" Job Applicator Background Job Scout (one-shot mode)");
    Console.WriteLine($" Repository root : {repoRoot}");
    Console.WriteLine($" Queue file      : {queueStore.QueueJsonPath}");
    Console.WriteLine($" URL list file   : {queueStore.QueueTxtPath}");
    Console.WriteLine("============================================================");
    var result = await scoutService.RunScoutPassAsync(
        tbs: "qdr:d14",
        onlyPlatforms: scoutOnlyPlatforms.Count > 0 ? scoutOnlyPlatforms : null,
        cancellationToken: cts.Token);
    Console.WriteLine(string.IsNullOrWhiteSpace(result.LastError)
        ? $"Done. Added {result.LastAddedCount} new job(s) (checked {result.LastCandidatesChecked}, skipped {result.LastSkippedCount})."
        : $"Finished with error: {result.LastError}");
    return;
}

var tailorService = await ResumeTailorService.CreateAsync(repoRoot, profile);
var jsonOptions = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = false
};

var inFlightLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

using var listener = new HttpListener();
var prefix = $"http://127.0.0.1:{port}/";
listener.Prefixes.Add(prefix);
listener.Start();

Console.CancelKeyPress += (_, _) =>
{
    try { listener.Stop(); } catch { }
};

var initialCounts = await queueStore.GetCountsAsync();
Console.WriteLine("============================================================");
Console.WriteLine($" Job Applicator Bridge & Job Scout listening on {prefix}");
Console.WriteLine($" Repository root : {repoRoot}");
Console.WriteLine($" Tailor provider : {(tailorService is not null ? tailorService.Configuration.ProviderDisplayName : "Disabled (will serve default Resume.pdf)")}");
Console.WriteLine($" Default resume  : {(File.Exists(defaultResumePath) ? defaultResumePath : "NOT FOUND")}");
Console.WriteLine($" Job queue file  : {queueStore.QueueJsonPath} ({initialCounts.Pending + initialCounts.Opened} active, {initialCounts.Applied} applied)");
Console.WriteLine($" Known accounts  : {learnedLogic.RegisteredAccountCount} employer host(s)");
Console.WriteLine($" Auto-scout      : {(!disableAutoScout && scoutIntervalMinutes > 0 ? $"Every {scoutIntervalMinutes} min (on-demand via /scout/run)" : "On-demand only (/scout/run)")}");
Console.WriteLine(" Press Ctrl+C to stop.");
Console.WriteLine("============================================================");

Task? backgroundScoutTask = null;
if (!disableAutoScout && scoutIntervalMinutes > 0 && SearchEngineFallbackHelper.HasSerperApiKey)
{
    backgroundScoutTask = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cts.Token);
            while (!cts.Token.IsCancellationRequested)
            {
                await scoutService.RunScoutPassAsync("qdr:d14", null, cts.Token);
                await Task.Delay(TimeSpan.FromMinutes(scoutIntervalMinutes), cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[JobScout Loop Error] {ex.Message}");
        }
    }, cts.Token);
}

try
{
    while (!cts.IsCancellationRequested)
    {
        HttpListenerContext ctx;
        try
        {
            ctx = await listener.GetContextAsync();
        }
        catch (HttpListenerException) when (cts.IsCancellationRequested)
        {
            break;
        }
        catch (ObjectDisposedException)
        {
            break;
        }

        _ = Task.Run(() => HandleRequestAsync(ctx, cts.Token), cts.Token);
    }
}
finally
{
    if (backgroundScoutTask is not null)
    {
        try { await backgroundScoutTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
    }
    if (tailorService is not null)
    {
        await tailorService.DisposeAsync();
    }
}

async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken cancellationToken)
{
    var req = ctx.Request;
    var res = ctx.Response;

    ApplyCorsHeaders(req, res);

    if (string.Equals(req.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
    {
        res.StatusCode = 204;
        res.Close();
        return;
    }

    var path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
    if (string.IsNullOrEmpty(path)) path = "/";

    try
    {
        if (string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) && (path == "/health" || path == "/"))
        {
            var counts = await queueStore.GetCountsAsync();
            await WriteJsonAsync(res, 200, new
            {
                ok = true,
                tailorEnabled = tailorService is not null,
                provider = tailorService?.Configuration.ProviderDisplayName ?? "Default Resume.pdf only",
                defaultResumeAvailable = File.Exists(defaultResumePath),
                defaultResumeName = File.Exists(defaultResumePath) ? Path.GetFileName(defaultResumePath) : null,
                queueFile = queueStore.QueueJsonPath,
                queueTxtFile = queueStore.QueueTxtPath,
                pendingJobs = counts.Pending,
                openedJobs = counts.Opened,
                appliedJobs = counts.Applied,
                skippedJobs = counts.Skipped,
                verified180kPending = counts.Verified180kPending,
                registeredAccounts = learnedLogic.RegisteredAccountCount,
                scout = scoutService.GetStatus()
            });
            return;
        }

        if (string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) && path == "/queue")
        {
            var statusFilter = req.QueryString["status"] ?? "active";
            var platformFilter = req.QueryString["platform"] ?? "all";
            var listedSalaryOnly = string.Equals(req.QueryString["listedSalaryOnly"], "true", StringComparison.OrdinalIgnoreCase);

            var jobs = await queueStore.GetJobsAsync(statusFilter, platformFilter, listedSalaryOnly, learnedLogic, accountEmail);
            var counts = await queueStore.GetCountsAsync();
            await WriteJsonAsync(res, 200, new
            {
                ok = true,
                queueFile = queueStore.QueueJsonPath,
                queueTxtFile = queueStore.QueueTxtPath,
                counts = new
                {
                    pending = counts.Pending,
                    opened = counts.Opened,
                    active = counts.Pending + counts.Opened,
                    applied = counts.Applied,
                    skipped = counts.Skipped,
                    verified180kPending = counts.Verified180kPending
                },
                scout = scoutService.GetStatus(),
                jobs = jobs.Select(j => FormatJobDto(j, includeDescription: false)).ToList()
            });
            return;
        }

        if (string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) && path == "/queue/next")
        {
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
            var body = await reader.ReadToEndAsync(cancellationToken);
            var input = string.IsNullOrWhiteSpace(body)
                ? new NextQueueRequest()
                : (JsonSerializer.Deserialize<NextQueueRequest>(body, jsonOptions) ?? new NextQueueRequest());

            var nextJob = await queueStore.ClaimNextPendingAsync(
                input.Platform,
                input.ListedSalaryOnly,
                learnedLogic,
                accountEmail,
                input.ExcludeId);

            var counts = await queueStore.GetCountsAsync();
            await WriteJsonAsync(res, 200, new
            {
                ok = true,
                job = nextJob is not null ? FormatJobDto(nextJob, includeDescription: true) : null,
                counts = new
                {
                    pending = counts.Pending,
                    opened = counts.Opened,
                    active = counts.Pending + counts.Opened,
                    applied = counts.Applied,
                    skipped = counts.Skipped,
                    verified180kPending = counts.Verified180kPending
                }
            });
            return;
        }

        if (string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) && path == "/queue/status")
        {
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
            var body = await reader.ReadToEndAsync(cancellationToken);
            var input = JsonSerializer.Deserialize<QueueStatusRequest>(body, jsonOptions) ?? new QueueStatusRequest();
            var idOrUrl = !string.IsNullOrWhiteSpace(input.Id) ? input.Id! : (input.Url ?? "");
            if (string.IsNullOrWhiteSpace(idOrUrl) || string.IsNullOrWhiteSpace(input.Status))
            {
                await WriteJsonAsync(res, 400, new { ok = false, error = "Both id/url and status are required." });
                return;
            }

            var updated = await queueStore.UpdateStatusAsync(idOrUrl, input.Status!);
            var counts = await queueStore.GetCountsAsync();
            await WriteJsonAsync(res, 200, new
            {
                ok = updated is not null,
                job = updated is not null ? FormatJobDto(updated, includeDescription: false) : null,
                counts = new
                {
                    pending = counts.Pending,
                    opened = counts.Opened,
                    active = counts.Pending + counts.Opened,
                    applied = counts.Applied,
                    skipped = counts.Skipped,
                    verified180kPending = counts.Verified180kPending
                }
            });
            return;
        }

        if (string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) && path == "/scout/run")
        {
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
            var body = await reader.ReadToEndAsync(cancellationToken);
            var input = string.IsNullOrWhiteSpace(body)
                ? new ScoutRunRequest()
                : (JsonSerializer.Deserialize<ScoutRunRequest>(body, jsonOptions) ?? new ScoutRunRequest());

            var current = scoutService.GetStatus();
            if (!current.IsRunning)
            {
                var tbs = string.IsNullOrWhiteSpace(input.Tbs) ? "qdr:d14" : input.Tbs!.Trim();
                _ = Task.Run(() => scoutService.RunScoutPassAsync(tbs, input.Platforms, cts.Token), cts.Token);
            }

            await WriteJsonAsync(res, 202, new
            {
                ok = true,
                started = !current.IsRunning,
                scout = scoutService.GetStatus()
            });
            return;
        }

        if (string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) && path == "/accounts")
        {
            await WriteJsonAsync(res, 200, new
            {
                ok = true,
                email = accountEmail ?? "",
                accounts = learnedLogic.GetRegisteredAccounts()
            });
            return;
        }

        if (string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) && path == "/accounts")
        {
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
            var body = await reader.ReadToEndAsync(cancellationToken);
            var input = JsonSerializer.Deserialize<RecordAccountRequest>(body, jsonOptions) ?? new RecordAccountRequest();
            var targetUrl = (input.Url ?? "").Trim();
            var emailToSave = !string.IsNullOrWhiteSpace(input.Email) ? input.Email!.Trim() : (accountEmail ?? "");
            if (string.IsNullOrWhiteSpace(targetUrl) || string.IsNullOrWhiteSpace(emailToSave))
            {
                await WriteJsonAsync(res, 400, new { ok = false, error = "Both url and email are required." });
                return;
            }

            await learnedLogic.RecordRegisteredAccountAsync(targetUrl, emailToSave);
            await WriteJsonAsync(res, 200, new
            {
                ok = true,
                host = LearnedLogicStore.ExtractHost(targetUrl),
                email = emailToSave,
                totalAccounts = learnedLogic.RegisteredAccountCount
            });
            return;
        }

        if (string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) && path == "/answers")
        {
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
            var body = await reader.ReadToEndAsync(cancellationToken);
            var input = JsonSerializer.Deserialize<LearnAnswerRequest>(body, jsonOptions) ?? new LearnAnswerRequest();
            var question = (input.Question ?? "").Trim();
            var answer = (input.Answer ?? "").Trim();
            if (string.IsNullOrWhiteSpace(question) || string.IsNullOrWhiteSpace(answer))
            {
                await WriteJsonAsync(res, 400, new { ok = false, saved = false, error = "Both question and answer are required." });
                return;
            }

            if (!PersonalProfile.ShouldSaveAnswerToPersonalMarkdown(question, answer))
            {
                await WriteJsonAsync(res, 200, new
                {
                    ok = true,
                    saved = false,
                    reason = "Filtered by safety policy (sensitive, transient, or non-reusable prompt)."
                });
                return;
            }

            var liveProfile = File.Exists(personalPath) ? await PersonalProfile.LoadAsync(personalPath) : profile;
            if (liveProfile is null)
            {
                await WriteJsonAsync(res, 404, new { ok = false, saved = false, error = "personal.md not found." });
                return;
            }

            var saved = await liveProfile.SaveLearnedAnswerAsync(question, answer);
            if (saved)
            {
                profile = liveProfile;
                var cleanKey = PersonalProfile.SanitizeQuestionKeyForMarkdown(question);
                Console.WriteLine($"[Learned Answer] Saved to personal.md: '{cleanKey}' => '{answer}'");
            }

            await WriteJsonAsync(res, 200, new
            {
                ok = true,
                saved,
                question = PersonalProfile.SanitizeQuestionKeyForMarkdown(question),
                answer
            });
            return;
        }

        if (string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) && path == "/tailor")
        {
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
            var body = await reader.ReadToEndAsync(cancellationToken);
            var input = JsonSerializer.Deserialize<TailorRequest>(body, jsonOptions) ?? new TailorRequest();

            var platform = string.IsNullOrWhiteSpace(input.Platform) ? "ChromeExtension" : input.Platform.Trim();
            var jobTitle = (input.JobTitle ?? "").Trim();
            var company = (input.Company ?? "").Trim();
            var jobUrl = (input.JobUrl ?? "").Trim();
            var jobDescription = (input.JobDescription ?? "").Trim();

            var lockKey = $"{platform}|{jobUrl}|{jobTitle}".ToLowerInvariant();
            var sem = inFlightLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
            await sem.WaitAsync(cancellationToken);
            try
            {
                TailoredResumeArtifact? artifact = null;
                if (tailorService is not null && (!string.IsNullOrWhiteSpace(jobDescription) || !string.IsNullOrWhiteSpace(jobTitle)))
                {
                    var jobCtx = new JobTailoringContext(
                        Platform: platform,
                        JobTitle: string.IsNullOrWhiteSpace(jobTitle) ? "Software Engineer" : jobTitle,
                        Company: company,
                        JobUrl: jobUrl,
                        JobDescription: jobDescription);

                    artifact = await tailorService.TailorForJobAsync(jobCtx, cancellationToken);
                }

                if (artifact is not null && File.Exists(artifact.PdfPath))
                {
                    var pdfBytes = await File.ReadAllBytesAsync(artifact.PdfPath, cancellationToken);
                    await WriteJsonAsync(res, 200, new
                    {
                        ok = true,
                        tailored = true,
                        fileName = Path.GetFileName(artifact.PdfPath),
                        pdfPath = artifact.PdfPath,
                        pdfBase64 = Convert.ToBase64String(pdfBytes),
                        provider = artifact.ProviderUsed,
                        headline = artifact.Document.TargetHeadline,
                        matchedKeywords = artifact.Document.MatchedKeywords
                    });
                    return;
                }

                if (File.Exists(defaultResumePath))
                {
                    var fallbackBytes = await File.ReadAllBytesAsync(defaultResumePath, cancellationToken);
                    await WriteJsonAsync(res, 200, new
                    {
                        ok = true,
                        tailored = false,
                        fileName = Path.GetFileName(defaultResumePath),
                        pdfPath = defaultResumePath,
                        pdfBase64 = Convert.ToBase64String(fallbackBytes),
                        provider = "Default Resume.pdf",
                        headline = "",
                        matchedKeywords = Array.Empty<string>(),
                        note = tailorService is null
                            ? "Tailoring disabled; served default Resume.pdf."
                            : "Could not tailor from current page context; served default Resume.pdf."
                    });
                    return;
                }

                await WriteJsonAsync(res, 404, new
                {
                    ok = false,
                    error = "Tailoring failed and default Resume.pdf was not found in repository root."
                });
                return;
            }
            finally
            {
                sem.Release();
            }
        }

        await WriteJsonAsync(res, 404, new { ok = false, error = $"Unknown endpoint: {req.HttpMethod} {path}" });
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[Bridge Error] {ex.Message}");
        try
        {
            await WriteJsonAsync(res, 500, new { ok = false, error = ex.Message });
        }
        catch
        {
            try { res.Close(); } catch { }
        }
    }
}

object FormatJobDto(QueuedJobItem j, bool includeDescription) => new
{
    id = j.Id,
    url = j.Url,
    platform = j.Platform,
    title = j.Title,
    company = j.Company,
    location = j.Location,
    salaryText = j.SalaryText,
    salaryMinUsd = j.SalaryMinUsd,
    salaryMaxUsd = j.SalaryMaxUsd,
    salaryStatus = j.SalaryStatus,
    postedHint = j.PostedHint,
    discoveredAt = j.DiscoveredAt,
    status = j.Status,
    updatedAt = j.UpdatedAt,
    accountStatus = JobQueueStore.ComputeAccountStatus(j.Platform, j.Url, learnedLogic, accountEmail),
    jobDescription = includeDescription ? j.JobDescription : null,
    hasDescription = !string.IsNullOrWhiteSpace(j.JobDescription)
};

void ApplyCorsHeaders(HttpListenerRequest req, HttpListenerResponse res)
{
    var origin = req.Headers["Origin"];
    if (!string.IsNullOrEmpty(origin) &&
        (origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
         origin.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
         origin.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase)))
    {
        res.Headers["Access-Control-Allow-Origin"] = origin;
    }
    else
    {
        res.Headers["Access-Control-Allow-Origin"] = "*";
    }
    res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
    res.Headers["Access-Control-Allow-Headers"] = "Content-Type";
    res.Headers["Access-Control-Allow-Private-Network"] = "true";
}

async Task WriteJsonAsync(HttpListenerResponse res, int statusCode, object payload)
{
    var json = JsonSerializer.Serialize(payload, jsonOptions);
    var bytes = Encoding.UTF8.GetBytes(json);
    res.StatusCode = statusCode;
    res.ContentType = "application/json; charset=utf-8";
    res.ContentLength64 = bytes.Length;
    await res.OutputStream.WriteAsync(bytes);
    res.Close();
}

static string FindRepositoryRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "personal.md")) ||
            File.Exists(Path.Combine(dir.FullName, "experience-bank.md")))
        {
            return dir.FullName;
        }
        dir = dir.Parent;
    }

    var cwd = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (cwd is not null)
    {
        if (File.Exists(Path.Combine(cwd.FullName, "personal.md")) ||
            File.Exists(Path.Combine(cwd.FullName, "experience-bank.md")))
        {
            return cwd.FullName;
        }
        cwd = cwd.Parent;
    }

    return Directory.GetCurrentDirectory();
}

sealed class TailorRequest
{
    public string? Platform { get; set; }
    public string? JobTitle { get; set; }
    public string? Company { get; set; }
    public string? JobUrl { get; set; }
    public string? JobDescription { get; set; }
}

sealed class NextQueueRequest
{
    public string? Platform { get; set; }
    public bool ListedSalaryOnly { get; set; }
    public string? ExcludeId { get; set; }
}

sealed class QueueStatusRequest
{
    public string? Id { get; set; }
    public string? Url { get; set; }
    public string? Status { get; set; }
}

sealed class ScoutRunRequest
{
    public string? Tbs { get; set; }
    public string[]? Platforms { get; set; }
}

sealed class RecordAccountRequest
{
    public string? Url { get; set; }
    public string? Email { get; set; }
}

sealed class LearnAnswerRequest
{
    public string? Question { get; set; }
    public string? Answer { get; set; }
    public string? Url { get; set; }
}
