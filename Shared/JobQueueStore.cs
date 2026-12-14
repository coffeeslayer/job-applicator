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
        if (host.Contains("lever.co", StringComparison.OrdinalIgnoreCase))
        {
            path = Regex.Replace(path, @"/apply/?$", "", RegexOptions.IgnoreCase);
            return $"{uri.Scheme}://{host}{path}";
        }
        if (host.Contains("ashbyhq.com", StringComparison.OrdinalIgnoreCase))
        {
            path = Regex.Replace(path, @"/application/?$", "", RegexOptions.IgnoreCase);
            return $"{uri.Scheme}://{host}{path}";
        }

        return $"{uri.Scheme}://{host}{path}";
    }

    public static string DetectPlatformFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "Other";
        }
        if (url.Contains("myworkdayjobs.com", StringComparison.OrdinalIgnoreCase)) return "Workday";
        if (url.Contains("icims.com", StringComparison.OrdinalIgnoreCase)) return "Icims";
        if (url.Contains("greenhouse.io", StringComparison.OrdinalIgnoreCase)) return "Greenhouse";
        if (url.Contains("ashbyhq.com", StringComparison.OrdinalIgnoreCase)) return "Ashby";
        if (url.Contains("lever.co", StringComparison.OrdinalIgnoreCase)) return "Lever";
        return "Other";
    }

    public static bool IsNoAccountPlatform(string? platform) =>
        string.Equals(platform, "Greenhouse", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "Ashby", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(platform, "Lever", StringComparison.OrdinalIgnoreCase);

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
