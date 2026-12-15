using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public sealed record QueuedJobItem(
    string Id,
    string Url,
    string Platform,
    string Title,
    string Company,
    string Location,
    string SalaryText,
    decimal? SalaryMinUsd,
    decimal? SalaryMaxUsd,
    string SalaryStatus,
    string PostedHint,
    DateTimeOffset DiscoveredAt,
    string Status,
    DateTimeOffset UpdatedAt,
    string JobDescription);

public sealed class JobQueueFileData
{
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<QueuedJobItem> Jobs { get; set; } = [];
}

public sealed class JobQueueStore
{
    public const string StatusPending = "pending";
    public const string StatusOpened = "opened";
    public const string StatusApplied = "applied";
    public const string StatusSkipped = "skipped";

    public const string SalaryVerified180kPlus = "verified_180k_plus";
    public const string SalaryUnlisted = "unlisted";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private static readonly string[] KnownRunnerAppliedFiles =
    [
        Path.Combine("WorkdayJobSearch", "applied-jobs.json"),
        Path.Combine("IcimsJobSearch", "applied-jobs.json"),
        Path.Combine("GreenhouseJobSearch", "applied-jobs.json"),
        Path.Combine("RemoteSourceJobSearch", "applied-jobs.json"),
        Path.Combine("WorkAtAStartupJobSearch", "applied-jobs.json"),
        Path.Combine("ZipRecruiterJobSearch", "applied-jobs.json")
    ];

    private readonly string repoRoot;
    private readonly string queueJsonPath;
    private readonly string queueTxtPath;
    private readonly SemaphoreSlim gate = new(1, 1);

    private JobQueueStore(string repoRoot, string queueJsonPath, string queueTxtPath)
    {
        this.repoRoot = repoRoot;
        this.queueJsonPath = queueJsonPath;
        this.queueTxtPath = queueTxtPath;
    }

    public string QueueJsonPath => queueJsonPath;
    public string QueueTxtPath => queueTxtPath;

    public static JobQueueStore Create(string repoRoot, string? customJsonPath = null)
    {
        var jsonPath = customJsonPath ?? Path.Combine(repoRoot, "job-queue.json");
        var txtPath = Path.ChangeExtension(jsonPath, ".txt");
        return new JobQueueStore(repoRoot, jsonPath, txtPath);
    }

    public static string BuildCanonicalJobId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "";
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return url.Trim().ToLowerInvariant();
        }

        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.TrimEnd('/');

        // Workday: deduplicate by host + requisition ID across URL locale/location variants
        if (host.EndsWith("myworkdayjobs.com", StringComparison.OrdinalIgnoreCase))
        {
            path = Regex.Replace(path, @"/apply(?:/.*)?$", "", RegexOptions.IgnoreCase);
            var wdMatch = Regex.Match(path, @"_([A-Za-z0-9\-]{4,})$");
            if (wdMatch.Success)
            {
                return $"{host}::{wdMatch.Groups[1].Value.ToLowerInvariant()}";
            }
            return $"{uri.Scheme}://{host}{path}".ToLowerInvariant();
        }

        // iCIMS: deduplicate by host + numeric job id
        if (host.EndsWith("icims.com", StringComparison.OrdinalIgnoreCase))
        {
            var icimsMatch = Regex.Match(path, @"/jobs/(\d+)", RegexOptions.IgnoreCase);
            if (icimsMatch.Success)
            {
                return $"{host}::icims-{icimsMatch.Groups[1].Value}";
            }
        }

        // Greenhouse: board + numeric job id
        if (host.Contains("greenhouse.io", StringComparison.OrdinalIgnoreCase))
        {
            var ghMatch = Regex.Match(path, @"^/([^/]+)/jobs/(\d+)", RegexOptions.IgnoreCase);
            if (ghMatch.Success)
            {
                return $"greenhouse::{ghMatch.Groups[1].Value.ToLowerInvariant()}::{ghMatch.Groups[2].Value}";
            }
        }

        // Ashby: org + job guid
        if (host.Contains("ashbyhq.com", StringComparison.OrdinalIgnoreCase))
        {
            path = Regex.Replace(path, @"/application/?$", "", RegexOptions.IgnoreCase);
            return $"{uri.Scheme}://{host}{path}".ToLowerInvariant();
        }

        // Lever: org + job guid
        if (host.Contains("lever.co", StringComparison.OrdinalIgnoreCase))
        {
            path = Regex.Replace(path, @"/apply/?$", "", RegexOptions.IgnoreCase);
            return $"{uri.Scheme}://{host}{path}".ToLowerInvariant();
        }

        // SmartRecruiters: company + posting id
        if (host.Contains("smartrecruiters.com", StringComparison.OrdinalIgnoreCase))
        {
            var srMatch = Regex.Match(path, @"^/([^/]+)/([A-Za-z0-9\-]+)", RegexOptions.IgnoreCase);
            if (srMatch.Success)
            {
                return $"smartrecruiters::{srMatch.Groups[1].Value.ToLowerInvariant()}::{srMatch.Groups[2].Value.Split('-')[0].ToLowerInvariant()}";
            }
        }

        // Workable: company + shortcode
        if (host.Contains("workable.com", StringComparison.OrdinalIgnoreCase))
        {
            var wkMatch = Regex.Match(path, @"^/([^/]+)/j/([A-Za-z0-9]+)", RegexOptions.IgnoreCase);
            if (wkMatch.Success)
            {
                return $"workable::{wkMatch.Groups[1].Value.ToLowerInvariant()}::{wkMatch.Groups[2].Value.ToLowerInvariant()}";
            }
        }

        // Rippling / BambooHR / Jobvite / Breezy / Recruitee / JazzHR / Pinpoint: strip /apply suffix
        path = Regex.Replace(path, @"/(?:apply|application)/?$", "", RegexOptions.IgnoreCase);
        return $"{uri.Scheme}://{host}{path}".ToLowerInvariant();
    }

    public static string NormalizeUrlForStorage(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "";
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return url.Trim();
        }

        var host = uri.Host;
        var path = uri.AbsolutePath.TrimEnd('/');
        if (host.EndsWith("myworkdayjobs.com", StringComparison.OrdinalIgnoreCase))
        {
            path = Regex.Replace(path, @"/apply(?:/.*)?$", "", RegexOptions.IgnoreCase);
            return $"{uri.Scheme}://{host}{path}";
        }
        if (host.EndsWith("icims.com", StringComparison.OrdinalIgnoreCase))
        {
            path = Regex.Replace(path, @"/(?:login|candidate)(?:/.*)?$", "/job", RegexOptions.IgnoreCase);
            return $"{uri.Scheme}://{host}{path}";
        }
        if (host.Contains("lever.co", StringComparison.OrdinalIgnoreCase) ||
            host.Contains("workable.com", StringComparison.OrdinalIgnoreCase) ||
            host.Contains("smartrecruiters.com", StringComparison.OrdinalIgnoreCase) ||
            host.Contains("rippling.com", StringComparison.OrdinalIgnoreCase))
        {
            path = Regex.Replace(path, @"/apply/?$", "", RegexOptions.IgnoreCase);
            return $"{uri.Scheme}://{host}{path}";
        }
        if (host.Contains("ashbyhq.com", StringComparison.OrdinalIgnoreCase))
        {
            path = Regex.Replace(path, @"/application/?$", "", RegexOptions.IgnoreCase);
            return $"{uri.Scheme}://{host}{path}";
        }
        // Preserve query string for Taleo / Paylocity / Paycom / BrassRing / UKG where job ID lives in query params
        if (!string.IsNullOrWhiteSpace(uri.Query) &&
            (host.Contains("taleo.net", StringComparison.OrdinalIgnoreCase) ||
             host.Contains("paylocity.com", StringComparison.OrdinalIgnoreCase) ||
             host.Contains("paycomonline.net", StringComparison.OrdinalIgnoreCase) ||
             host.Contains("brassring.com", StringComparison.OrdinalIgnoreCase) ||
             host.Contains("ultipro.com", StringComparison.OrdinalIgnoreCase) ||
             host.Contains("ukg.net", StringComparison.OrdinalIgnoreCase) ||
             host.Contains("dayforcehcm.com", StringComparison.OrdinalIgnoreCase)))
        {
            return $"{uri.Scheme}://{host}{path}{uri.Query}";
        }

        return $"{uri.Scheme}://{host}{path}";
    }

    public static string DetectPlatformFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "Other";
        }
        if (url.Contains("myworkdayjobs.com", StringComparison.OrdinalIgnoreCase) || url.Contains("workday.com", StringComparison.OrdinalIgnoreCase)) return "Workday";
        if (url.Contains("icims.com", StringComparison.OrdinalIgnoreCase)) return "Icims";
        if (url.Contains("greenhouse.io", StringComparison.OrdinalIgnoreCase)) return "Greenhouse";
        if (url.Contains("ashbyhq.com", StringComparison.OrdinalIgnoreCase)) return "Ashby";
        if (url.Contains("lever.co", StringComparison.OrdinalIgnoreCase)) return "Lever";
        if (url.Contains("smartrecruiters.com", StringComparison.OrdinalIgnoreCase)) return "SmartRecruiters";
        if (url.Contains("workable.com", StringComparison.OrdinalIgnoreCase)) return "Workable";
        if (url.Contains("rippling.com", StringComparison.OrdinalIgnoreCase)) return "Rippling";
        if (url.Contains("bamboohr.com", StringComparison.OrdinalIgnoreCase)) return "BambooHR";
        if (url.Contains("jobvite.com", StringComparison.OrdinalIgnoreCase)) return "Jobvite";
        if (url.Contains("breezy.hr", StringComparison.OrdinalIgnoreCase)) return "BreezyHR";
        if (url.Contains("recruitee.com", StringComparison.OrdinalIgnoreCase)) return "Recruitee";
        if (url.Contains("applytojob.com", StringComparison.OrdinalIgnoreCase) || url.Contains("jazzhr.com", StringComparison.OrdinalIgnoreCase)) return "JazzHR";
        if (url.Contains("pinpointhq.com", StringComparison.OrdinalIgnoreCase)) return "Pinpoint";
        if (url.Contains("paylocity.com", StringComparison.OrdinalIgnoreCase)) return "Paylocity";
        if (url.Contains("paycomonline.net", StringComparison.OrdinalIgnoreCase)) return "Paycom";
        if (url.Contains("ultipro.com", StringComparison.OrdinalIgnoreCase) || url.Contains("ukg.net", StringComparison.OrdinalIgnoreCase)) return "UKG";
        if (url.Contains("dayforcehcm.com", StringComparison.OrdinalIgnoreCase)) return "Dayforce";
        if (url.Contains("successfactors.com", StringComparison.OrdinalIgnoreCase)) return "SuccessFactors";
        if (url.Contains("taleo.net", StringComparison.OrdinalIgnoreCase)) return "Taleo";
        if (url.Contains("avature.net", StringComparison.OrdinalIgnoreCase)) return "Avature";
        if (url.Contains("brassring.com", StringComparison.OrdinalIgnoreCase)) return "BrassRing";
        if (url.Contains("workatastartup.com", StringComparison.OrdinalIgnoreCase)) return "WorkAtAStartup";
        if (url.Contains("builtin.com", StringComparison.OrdinalIgnoreCase)) return "BuiltIn";
        if (url.Contains("dice.com", StringComparison.OrdinalIgnoreCase)) return "Dice";
        if (url.Contains("ziprecruiter.com", StringComparison.OrdinalIgnoreCase)) return "ZipRecruiter";
        if (url.Contains("remotesource.com", StringComparison.OrdinalIgnoreCase)) return "RemoteSource";
        return "Other";
    }

    public static bool IsNoAccountPlatform(string? platform) =>
        string.Equals(platform, "Greenhouse", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "Ashby", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "Lever", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "SmartRecruiters", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "Workable", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "Rippling", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "BambooHR", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "Jobvite", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "BreezyHR", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "Recruitee", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "JazzHR", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "Pinpoint", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "BuiltIn", StringComparison.OrdinalIgnoreCase);

    public async Task<HashSet<string>> LoadAllKnownAppliedIdsAsync(bool includeExternalRunners = true)
    {
        var applied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (includeExternalRunners)
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (var rel in KnownRunnerAppliedFiles)
            {
                var full = Path.Combine(localAppData, rel);
                if (!File.Exists(full))
                {
                    continue;
                }
                try
                {
                    var text = await File.ReadAllTextAsync(full);
                    var urls = JsonSerializer.Deserialize<List<string>>(text);
                    if (urls is null) continue;
                    foreach (var url in urls)
                    {
                        var id = BuildCanonicalJobId(url);
                        if (!string.IsNullOrWhiteSpace(id)) applied.Add(id);
                    }
                }
                catch
                {
                }
            }
        }

        var data = await ReadUnlockedAsync();
        foreach (var job in data.Jobs)
        {
            if (string.Equals(job.Status, StatusApplied, StringComparison.OrdinalIgnoreCase))
            {
                applied.Add(job.Id);
            }
        }

        return applied;
    }

    public async Task<IReadOnlyList<QueuedJobItem>> GetJobsAsync(
        string? statusFilter = null,
        string? platformFilter = null,
        bool listedSalaryOnly = false,
        LearnedLogicStore? learnedLogic = null,
        string? accountEmail = null)
    {
        await gate.WaitAsync();
        try
        {
            var data = await ReadUnlockedAsync();
            return SortJobs(
                data.Jobs.Where(job => MatchesFilters(job, statusFilter, platformFilter, listedSalaryOnly)),
                learnedLogic,
                accountEmail).ToList();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<(int Pending, int Opened, int Applied, int Skipped, int Verified180kPending)> GetCountsAsync()
    {
        await gate.WaitAsync();
        try
        {
            var data = await ReadUnlockedAsync();
            var pending = 0;
            var opened = 0;
            var applied = 0;
            var skipped = 0;
            var verifiedPending = 0;
            foreach (var j in data.Jobs)
            {
                switch ((j.Status ?? "").ToLowerInvariant())
                {
                    case StatusPending:
                        pending++;
                        if (string.Equals(j.SalaryStatus, SalaryVerified180kPlus, StringComparison.OrdinalIgnoreCase))
                            verifiedPending++;
                        break;
                    case StatusOpened:
                        opened++;
                        if (string.Equals(j.SalaryStatus, SalaryVerified180kPlus, StringComparison.OrdinalIgnoreCase))
                            verifiedPending++;
                        break;
                    case StatusApplied:
                        applied++;
                        break;
                    case StatusSkipped:
                        skipped++;
                        break;
                }
            }
            return (pending, opened, applied, skipped, verifiedPending);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<int> UpsertDiscoveredJobsAsync(
        IEnumerable<QueuedJobItem> discoveredJobs,
        HashSet<string>? externalAppliedIds = null)
    {
        await gate.WaitAsync();
        try
        {
            var data = await ReadUnlockedAsync();
            var byId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < data.Jobs.Count; i++)
            {
                byId[data.Jobs[i].Id] = i;
            }

            var added = 0;
            var changed = false;
            foreach (var raw in discoveredJobs)
            {
                var canonicalId = string.IsNullOrWhiteSpace(raw.Id) ? BuildCanonicalJobId(raw.Url) : raw.Id;
                if (string.IsNullOrWhiteSpace(canonicalId))
                {
                    continue;
                }
                if (externalAppliedIds is not null && externalAppliedIds.Contains(canonicalId))
                {
                    continue;
                }

                var normalized = raw with
                {
                    Id = canonicalId,
                    Url = NormalizeUrlForStorage(raw.Url),
                    Platform = string.IsNullOrWhiteSpace(raw.Platform) ? DetectPlatformFromUrl(raw.Url) : raw.Platform,
                    JobDescription = (raw.JobDescription ?? "").Length > 12_000
                        ? raw.JobDescription![..12_000]
                        : (raw.JobDescription ?? "")
                };

                if (byId.TryGetValue(canonicalId, out var existingIndex))
                {
                    var existing = data.Jobs[existingIndex];
                    // Preserve user decisions (applied / skipped / opened), only enrich missing metadata/JD
                    if ((existing.Status == StatusPending || existing.Status == StatusOpened) &&
                        (string.IsNullOrWhiteSpace(existing.JobDescription) && !string.IsNullOrWhiteSpace(normalized.JobDescription) ||
                         string.IsNullOrWhiteSpace(existing.SalaryText) && !string.IsNullOrWhiteSpace(normalized.SalaryText)))
                    {
                        data.Jobs[existingIndex] = existing with
                        {
                            Title = string.IsNullOrWhiteSpace(existing.Title) ? normalized.Title : existing.Title,
                            Company = string.IsNullOrWhiteSpace(existing.Company) ? normalized.Company : existing.Company,
                            Location = string.IsNullOrWhiteSpace(existing.Location) ? normalized.Location : existing.Location,
                            SalaryText = string.IsNullOrWhiteSpace(existing.SalaryText) ? normalized.SalaryText : existing.SalaryText,
                            SalaryMinUsd = existing.SalaryMinUsd ?? normalized.SalaryMinUsd,
                            SalaryMaxUsd = existing.SalaryMaxUsd ?? normalized.SalaryMaxUsd,
                            SalaryStatus = string.Equals(existing.SalaryStatus, SalaryVerified180kPlus, StringComparison.OrdinalIgnoreCase)
                                ? existing.SalaryStatus
                                : normalized.SalaryStatus,
                            JobDescription = existing.JobDescription.Length >= normalized.JobDescription.Length
                                ? existing.JobDescription
                                : normalized.JobDescription,
                            UpdatedAt = DateTimeOffset.UtcNow
                        };
                        changed = true;
                    }
                    continue;
                }

                data.Jobs.Add(normalized);
                byId[canonicalId] = data.Jobs.Count - 1;
                added++;
                changed = true;
            }

            if (changed || !File.Exists(queueJsonPath))
            {
                data.UpdatedAt = DateTimeOffset.UtcNow;
                await WriteUnlockedAsync(data);
            }

            return added;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<QueuedJobItem?> ClaimNextPendingAsync(
        string? platformFilter = null,
        bool listedSalaryOnly = false,
        LearnedLogicStore? learnedLogic = null,
        string? accountEmail = null,
        string? excludeId = null)
    {
        await gate.WaitAsync();
        try
        {
            var data = await ReadUnlockedAsync();
            var candidates = SortJobs(
                data.Jobs.Where(j =>
                    (string.Equals(j.Status, StatusPending, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(j.Status, StatusOpened, StringComparison.OrdinalIgnoreCase)) &&
                    (string.IsNullOrWhiteSpace(excludeId) || !j.Id.Equals(excludeId, StringComparison.OrdinalIgnoreCase)) &&
                    MatchesFilters(j, null, platformFilter, listedSalaryOnly)),
                learnedLogic,
                accountEmail).ToList();

            // Prefer strictly pending items before re-serving already opened ones
            var chosen = candidates.FirstOrDefault(j => string.Equals(j.Status, StatusPending, StringComparison.OrdinalIgnoreCase))
                ?? candidates.FirstOrDefault();
            if (chosen is null)
            {
                return null;
            }

            var idx = data.Jobs.FindIndex(j => j.Id.Equals(chosen.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && !string.Equals(data.Jobs[idx].Status, StatusOpened, StringComparison.OrdinalIgnoreCase))
            {
                data.Jobs[idx] = data.Jobs[idx] with
                {
                    Status = StatusOpened,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
                data.UpdatedAt = DateTimeOffset.UtcNow;
                await WriteUnlockedAsync(data);
                return data.Jobs[idx];
            }

            return chosen;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<QueuedJobItem?> UpdateStatusAsync(string idOrUrl, string newStatus, bool syncToRunnerAppliedFile = true)
    {
        var normalizedStatus = (newStatus ?? "").Trim().ToLowerInvariant();
        if (normalizedStatus is not (StatusPending or StatusOpened or StatusApplied or StatusSkipped))
        {
            return null;
        }

        var canonicalId = BuildCanonicalJobId(idOrUrl);
        QueuedJobItem? updatedItem = null;

        await gate.WaitAsync();
        try
        {
            var data = await ReadUnlockedAsync();
            var idx = data.Jobs.FindIndex(j =>
                j.Id.Equals(idOrUrl, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(canonicalId) && j.Id.Equals(canonicalId, StringComparison.OrdinalIgnoreCase)) ||
                j.Url.Equals(idOrUrl, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            updatedItem = data.Jobs[idx] with
            {
                Status = normalizedStatus,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            data.Jobs[idx] = updatedItem;
            data.UpdatedAt = DateTimeOffset.UtcNow;
            await WriteUnlockedAsync(data);
        }
        finally
        {
            gate.Release();
        }

        if (syncToRunnerAppliedFile && updatedItem is not null && normalizedStatus == StatusApplied)
        {
            await AppendToRunnerAppliedJobsAsync(updatedItem.Platform, updatedItem.Url);
        }

        return updatedItem;
    }

    public static string ComputeAccountStatus(string? platform, string? url, LearnedLogicStore? learnedLogic, string? accountEmail)
    {
        if (IsNoAccountPlatform(platform))
        {
            return "no_account";
        }
        if (learnedLogic is not null && learnedLogic.HasRegisteredAccount(url, accountEmail))
        {
            return "has_account";
        }
        return "new_employer";
    }

    private static bool MatchesFilters(QueuedJobItem job, string? statusFilter, string? platformFilter, bool listedSalaryOnly)
    {
        if (!string.IsNullOrWhiteSpace(statusFilter) &&
            !statusFilter.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            if (statusFilter.Equals("active", StringComparison.OrdinalIgnoreCase))
            {
                if (!job.Status.Equals(StatusPending, StringComparison.OrdinalIgnoreCase) &&
                    !job.Status.Equals(StatusOpened, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            else if (!job.Status.Equals(statusFilter, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(platformFilter) &&
            !platformFilter.Equals("all", StringComparison.OrdinalIgnoreCase) &&
            !job.Platform.Equals(platformFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (listedSalaryOnly &&
            !string.Equals(job.SalaryStatus, SalaryVerified180kPlus, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static IEnumerable<QueuedJobItem> SortJobs(
        IEnumerable<QueuedJobItem> items,
        LearnedLogicStore? learnedLogic,
        string? accountEmail)
    {
        return items
            // 1. Verified $180k+ salary listings first
            .OrderByDescending(j => string.Equals(j.SalaryStatus, SalaryVerified180kPlus, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            // 2. Smart friction order: No-Account (Greenhouse/Ashby/Lever) -> Has Account -> New Employer
            .ThenBy(j => ComputeAccountStatus(j.Platform, j.Url, learnedLogic, accountEmail) switch
            {
                "no_account" => 0,
                "has_account" => 1,
                _ => 2
            })
            // 3. Pending before opened
            .ThenBy(j => string.Equals(j.Status, StatusPending, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            // 4. Highest listed salary first, then newest discovered
            .ThenByDescending(j => j.SalaryMaxUsd ?? 0m)
            .ThenByDescending(j => j.DiscoveredAt);
    }

    private async Task<JobQueueFileData> ReadUnlockedAsync()
    {
        if (!File.Exists(queueJsonPath))
        {
            return new JobQueueFileData();
        }
        try
        {
            var json = await File.ReadAllTextAsync(queueJsonPath);
            var parsed = JsonSerializer.Deserialize<JobQueueFileData>(json, JsonOptions);
            return parsed ?? new JobQueueFileData();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Console.Error.WriteLine($"[JobQueueStore] Could not read {queueJsonPath}; starting fresh: {ex.Message}");
            return new JobQueueFileData();
        }
    }

    private async Task WriteUnlockedAsync(JobQueueFileData data)
    {
        var dir = Path.GetDirectoryName(queueJsonPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempJson = $"{queueJsonPath}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(data, JsonOptions);
        await File.WriteAllTextAsync(tempJson, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tempJson, queueJsonPath, overwrite: true);

        // Also export a clean, human-readable text list of pending/opened URLs for inspection or offline import.
        var lines = new List<string>
        {
            $"# Job Applicator Queue — Updated {data.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}",
            "# Pending / Opened US Remote Software Engineer jobs ($180k+ or unlisted salary)"
        };
        foreach (var job in SortJobs(
                     data.Jobs.Where(j =>
                         j.Status.Equals(StatusPending, StringComparison.OrdinalIgnoreCase) ||
                         j.Status.Equals(StatusOpened, StringComparison.OrdinalIgnoreCase)),
                     learnedLogic: null,
                     accountEmail: null))
        {
            var salaryBadge = !string.IsNullOrWhiteSpace(job.SalaryText) ? $" | {job.SalaryText}" : "";
            lines.Add($"# [{job.Platform}] {job.Title} — {job.Company} ({job.Location}{salaryBadge})");
            lines.Add(job.Url);
        }
        var tempTxt = $"{queueTxtPath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllLinesAsync(tempTxt, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tempTxt, queueTxtPath, overwrite: true);
    }

    private static async Task AppendToRunnerAppliedJobsAsync(string platform, string url)
    {
        var folder = platform.ToLowerInvariant() switch
        {
            "workday" => "WorkdayJobSearch",
            "icims" => "IcimsJobSearch",
            "greenhouse" => "GreenhouseJobSearch",
            _ => null
        };
        if (folder is null || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var dir = Path.Combine(localAppData, folder);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "applied-jobs.json");
            var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(path))
            {
                var existing = JsonSerializer.Deserialize<List<string>>(await File.ReadAllTextAsync(path));
                if (existing is not null)
                {
                    foreach (var item in existing) list.Add(item);
                }
            }
            if (list.Add(NormalizeUrlForStorage(url)))
            {
                var sorted = list.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
                var json = JsonSerializer.Serialize(sorted, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(path, json);
            }
        }
        catch
        {
        }
    }
}

public static class ChromeExtensionJobExclusion
{
    // Exact set of ATS & job-board domains managed by the Chrome Extension and Background Job Scout.
    private static readonly Regex ChromeExtensionPortalPattern = new(
        @"(?:icims\.com|myworkdayjobs\.com|workday\.com|greenhouse\.io|ashbyhq\.com|lever\.co|dropbox\.jobs|smartrecruiters\.com|workable\.com|bamboohr\.com|jobvite\.com|rippling\.com|taleo\.net|successfactors\.com|ultipro\.com|ukg\.net|dayforcehcm\.com|paylocity\.com|paycomonline\.net|brassring\.com|avature\.net|breezy\.hr|recruitee\.com|jazzhr\.com|applytojob\.com|pinpointhq\.com|workatastartup\.com|builtin\.com|ziprecruiter\.com|remotesource\.com)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly object CacheLock = new();
    private static string? cachedPath;
    private static DateTime cachedWriteUtc;
    private static HashSet<string> cachedIds = new(StringComparer.OrdinalIgnoreCase);
    private static List<(string NormTitle, string NormCompany, string RawTitle, string RawCompany, string Status)> cachedEntries = [];

    public static bool IsChromeExtensionPlatformUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) && ChromeExtensionPortalPattern.IsMatch(url);

    public static string? ResolveQueueJsonPath(string? startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory))
        {
            return null;
        }
        var dir = new DirectoryInfo(startDirectory);
        for (var depth = 0; depth < 4 && dir is not null; depth++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "job-queue.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    public static bool ShouldSkipForChromeExtension(
        string? startDirectory,
        string? externalUrl,
        string? title,
        string? companyOrCardText,
        out string reason)
    {
        if (IsChromeExtensionPlatformUrl(externalUrl))
        {
            var platform = JobQueueStore.DetectPlatformFromUrl(externalUrl);
            reason = $"Chrome Extension platform ({platform})";
            return true;
        }

        var queuePath = ResolveQueueJsonPath(startDirectory);
        if (queuePath is null)
        {
            reason = "";
            return false;
        }

        return ShouldSkipUsingQueueFile(queuePath, externalUrl, title, companyOrCardText, out reason);
    }

    public static bool ShouldSkipUsingQueueFile(
        string queueJsonPath,
        string? externalUrl,
        string? title,
        string? companyOrCardText,
        out string reason)
    {
        if (IsChromeExtensionPlatformUrl(externalUrl))
        {
            var platform = JobQueueStore.DetectPlatformFromUrl(externalUrl);
            reason = $"Chrome Extension platform ({platform})";
            return true;
        }

        var (ids, entries) = LoadQueueSnapshot(queueJsonPath);

        if (!string.IsNullOrWhiteSpace(externalUrl))
        {
            var canonicalId = JobQueueStore.BuildCanonicalJobId(externalUrl);
            if (!string.IsNullOrWhiteSpace(canonicalId) && ids.Contains(canonicalId))
            {
                reason = $"already tracked in Chrome Extension job-queue.json ({canonicalId})";
                return true;
            }
        }

        var normTitle = NormalizeForMatch(title);
        var normContext = NormalizeForMatch(companyOrCardText);
        if (normTitle.Length >= 6 && normContext.Length >= 2)
        {
            foreach (var entry in entries)
            {
                if (entry.NormTitle.Length < 6 || entry.NormCompany.Length < 2)
                {
                    continue;
                }
                var companyMatches = normContext.Contains(entry.NormCompany, StringComparison.Ordinal) ||
                                     entry.NormCompany.Contains(normContext, StringComparison.Ordinal);
                if (!companyMatches)
                {
                    continue;
                }
                if (normTitle == entry.NormTitle ||
                    (entry.NormTitle.Length >= 10 && normTitle.Contains(entry.NormTitle, StringComparison.Ordinal)) ||
                    (normTitle.Length >= 10 && entry.NormTitle.Contains(normTitle, StringComparison.Ordinal)))
                {
                    reason = $"already in Chrome Extension queue ({entry.RawTitle} @ {entry.RawCompany} [{entry.Status}])";
                    return true;
                }
            }
        }

        reason = "";
        return false;
    }

    private static (HashSet<string> Ids, List<(string NormTitle, string NormCompany, string RawTitle, string RawCompany, string Status)> Entries) LoadQueueSnapshot(string queueJsonPath)
    {
        lock (CacheLock)
        {
            if (!File.Exists(queueJsonPath))
            {
                return (new HashSet<string>(StringComparer.OrdinalIgnoreCase), []);
            }

            var writeUtc = File.GetLastWriteTimeUtc(queueJsonPath);
            if (string.Equals(cachedPath, queueJsonPath, StringComparison.OrdinalIgnoreCase) && writeUtc == cachedWriteUtc)
            {
                return (cachedIds, cachedEntries);
            }

            try
            {
                var json = File.ReadAllText(queueJsonPath);
                var data = JsonSerializer.Deserialize<JobQueueFileData>(json, ReadOptions);
                var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var entries = new List<(string, string, string, string, string)>();
                if (data?.Jobs is not null)
                {
                    foreach (var job in data.Jobs)
                    {
                        if (!string.IsNullOrWhiteSpace(job.Id)) ids.Add(job.Id);
                        if (!string.IsNullOrWhiteSpace(job.Url))
                        {
                            var id = JobQueueStore.BuildCanonicalJobId(job.Url);
                            if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
                        }
                        var nt = NormalizeForMatch(job.Title);
                        var nc = NormalizeForMatch(job.Company);
                        if (nt.Length >= 6 && nc.Length >= 2)
                        {
                            entries.Add((nt, nc, job.Title, job.Company, job.Status));
                        }
                    }
                }
                cachedPath = queueJsonPath;
                cachedWriteUtc = writeUtc;
                cachedIds = ids;
                cachedEntries = entries;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                return (cachedIds, cachedEntries);
            }

            return (cachedIds, cachedEntries);
        }
    }

    private static string NormalizeForMatch(string? text) =>
        Regex.Replace(text ?? "", @"[^\p{L}\p{N}]+", " ").Trim().ToLowerInvariant();
}
