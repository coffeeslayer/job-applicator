using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

public static class ExcludedJobTitleFilter
{
    private static readonly Regex ExcludedKeywordPattern = new(
        @"\b(?:" +
        @"data|scientists?|databases?|advisors?|interns?|android|ios|grads?|tooling|" +
        @"machine\s+learning|security|threats?|response|ops|directors?|managers?|" +
        @"designers?|strategy|junior|quality|assurance|qa|legal|researchers?|" +
        @"dev\s*ops|growth|cad|python|aws|games?|head|mechanical|electrical|civil|" +
        @"recruiters?|recruiting|talent\s+acquisition|sales|account\s+executive|marketing|finance|accounting|human\s+resources|customer\s+success" +
        @")\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string? FindExcludedKeyword(string? jobTitle)
    {
        if (string.IsNullOrWhiteSpace(jobTitle))
        {
            return null;
        }

        var match = ExcludedKeywordPattern.Match(jobTitle);
        return match.Success ? match.Value : null;
    }
}

public static class RemoteLocationFilter
{
    private static readonly Regex PlainRemoteOnlyPattern = new(
        @"^(?:fully\s+|100%\s+)?remote(?:\s+only)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex UsTokenPattern = new(
        @"\b(?:us|usa|united\s+states)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ExcludedUsPattern = new(
        @"\b(?:outside|non|except|excluding|not\s+in)\s+(?:the\s+)?(?:us|usa|united\s+states)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex RemoteFirstCompanyNoise = new(
        @"\bremote[\s-]*first(?:\s+company)?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsEligibleRemoteLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return false;
        }

        if (RemoteFirstCompanyNoise.IsMatch(label))
        {
            return false;
        }

        var canonical = Regex.Replace(label, @"\bU\.S\.A\.?", "USA", RegexOptions.IgnoreCase);
        canonical = Regex.Replace(canonical, @"\bU\.S\.?", "US", RegexOptions.IgnoreCase);
        var normalized = Regex.Replace(canonical, @"[^\p{L}\p{N}%]+", " ").Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        if (PlainRemoteOnlyPattern.IsMatch(normalized))
        {
            return true;
        }

        return (Regex.IsMatch(normalized, @"\bremote\b", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(normalized, @"\bhires\s+in\b", RegexOptions.IgnoreCase)) &&
               UsTokenPattern.IsMatch(normalized) &&
               !ExcludedUsPattern.IsMatch(normalized);
    }

    public static bool IsEligibleRemoteLocationText(string? locationText)
    {
        if (string.IsNullOrWhiteSpace(locationText))
        {
            return false;
        }

        if (IsEligibleRemoteLabel(locationText))
        {
            return true;
        }

        var segments = Regex.Split(locationText, @"[\r\n;|•]+");
        foreach (var segment in segments)
        {
            if (IsEligibleRemoteLabel(segment))
            {
                return true;
            }
        }

        return false;
    }

    public static string? ExtractRemoteLabelFromCardText(string? cardText)
    {
        if (string.IsNullOrWhiteSpace(cardText))
        {
            return null;
        }

        var cleaned = RemoteFirstCompanyNoise.Replace(cardText, " ");
        cleaned = Regex.Replace(cleaned, @"#li[\s-]?remote\b", " ", RegexOptions.IgnoreCase);
        var match = Regex.Match(
            cleaned,
            @"\b(?:" +
            @"(?:fully\s+|100%\s+)?remote(?:\s+(?:only|within|in|[-–—/|,:(])?\s*(?:the\s+)?(?:u\.?\s*s\.?a?\.?|united\s+states|uk|united\s+kingdom|canada|europe|eu|emea|apac|latam|worldwide|global|anywhere|australia|germany|france|india|ireland|mexico|brazil|spain|poland|netherlands|singapore|israel|japan)(?:\s+and\s+[a-z]+)?(?:\s+only)?\)?)?|" +
            @"(?:u\.?\s*s\.?a?\.?|united\s+states)\s*\(?\s*remote\s*\)?" +
            @")\b",
            RegexOptions.IgnoreCase);
        return match.Success ? Regex.Replace(match.Value, @"\s+", " ").Trim() : null;
    }
}

public static class MinimumSalaryFilter
{
    public const decimal MinimumAnnualSalaryUsd = 180_000m;
    private const decimal AnnualWorkHours = 2_080m;

    private static readonly Regex NonUsdCurrencyMarker = new(
        @"[£€₹¥]|\b(?:GBP|EUR|CAD|AUD|NZD|INR|CHF|SGD|HKD)\b|\b(?:CA|AU|NZ|SG|HK)\$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NoiseContextPattern = new(
        @"\b(?:series\s+[a-f]|seed\s+round|raised|funding|valuation|revenue|arr\b|market\s+cap|stipend|sign[\s-]?on|signing\s+bonus|relocation|reimbursement|401\s*\(?k\)?|tuition|learning\s+budget|wellness\s+budget|home\s+office|equipment\s+budget|referral\s+bonus|perk|grant)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex HourlyRangeOrSinglePattern = new(
        @"(?<![A-Za-z0-9])(?<prefix>(?:US|USD)\s*)?\$\s*(?<min>\d{2,3}(?:\.\d{1,2})?)\s*(?:(?:/\s*(?:hr|hour)|per\s+hour)\s*)?(?:[-–—]|to)\s*(?:\$\s*)?(?<max>\d{2,3}(?:\.\d{1,2})?)\s*(?:/\s*(?:hr|hour)|per\s+hour|hourly)\b|" +
        @"(?<![A-Za-z0-9])(?<prefix>(?:US|USD)\s*)?\$\s*(?<single>\d{2,3}(?:\.\d{1,2})?)\s*(?:/\s*(?:hr|hour)|per\s+hour|hourly)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AnnualRangePattern = new(
        @"(?<![A-Za-z0-9])(?<prefix>(?:CA|AU|NZ|SG|HK|US|USD)\s*)?\$\s*(?<min>\d{1,3}(?:,\d{3})+|\d+(?:\.\d+)?)\s*(?<minSuffix>[kKmM])?(?:\s*/\s*(?:yr|year|annum))?\s*(?:[-–—]|to)\s*(?:(?:CA|AU|NZ|SG|HK|US|USD)\s*)?\$?\s*(?<max>\d{1,3}(?:,\d{3})+|\d+(?:\.\d+)?)\s*(?<maxSuffix>[kKmM])?(?:\s*(?:/\s*(?:yr|year|annum)|per\s+year|annually|USD|CAD|AUD|GBP|EUR))?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AnnualSinglePattern = new(
        @"(?<![A-Za-z0-9])(?<prefix>(?:CA|AU|NZ|SG|HK|US|USD)\s*)?\$\s*(?<val>\d{1,3}(?:,\d{3})+|\d+(?:\.\d+)?)\s*(?<suffix>[kKmM])?\s*(?:/\s*(?:yr|year|annum)|per\s+year|annually)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LabeledSingleAnnualPattern = new(
        @"\b(?:base\s+salary|salary|compensation|pay|starting\s+at|up\s+to|minimum\s+of|from)\b[^$\r\n]{0,35}(?<![A-Za-z0-9])(?<prefix>(?:CA|AU|NZ|SG|HK|US|USD)\s*)?\$\s*(?<val>\d{1,3}(?:,\d{3})+|\d+(?:\.\d+)?)\s*(?<suffix>[kKmM])?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Matches ranges written without a leading '$' sign, e.g. BuiltIn's "140K-170K Annually" or "140,000 - 170,000 USD".
    private static readonly Regex DollarlessAnnualRangePattern = new(
        @"(?<![A-Za-z0-9$])(?<minK>\d{2,3}(?:\.\d+)?)\s*[kK]\s*(?:[-–—]|to)\s*(?<maxK>\d{2,3}(?:\.\d+)?)\s*[kK](?:\s*(?:/\s*(?:yr|year|annum)|per\s+year|annually|annual|usd))?\b|" +
        @"(?<![A-Za-z0-9$])(?<minFull>\d{2,3},\d{3})\s*(?:[-–—]|to)\s*(?<maxFull>\d{2,3},\d{3})\s*(?:/\s*(?:yr|year|annum)|per\s+year|annually|annual|usd)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool MeetsMinimumSalary(string? text, out decimal maxSalaryUsd, out string matchedSnippet) =>
        MeetsMinimumSalary(text, out _, out maxSalaryUsd, out matchedSnippet);

    public static bool MeetsMinimumSalary(string? text, out decimal minSalaryUsd, out decimal maxSalaryUsd, out string matchedSnippet)
    {
        if (TryExtractSalaryRangeFromText(text, out minSalaryUsd, out maxSalaryUsd, out matchedSnippet))
        {
            return maxSalaryUsd >= MinimumAnnualSalaryUsd;
        }

        minSalaryUsd = 0m;
        maxSalaryUsd = 0m;
        matchedSnippet = "";

        // If a job lists only non-USD compensation (e.g. CAD/GBP/EUR with no USD amount), skip it;
        // otherwise, when no salary is listed, allow the listing to proceed.
        if (HasNonUsdSalaryOnly(text))
        {
            matchedSnippet = "non-USD salary only";
            return false;
        }

        return true;
    }

    public static bool TryParseMinimumSalaryUsd(string? salaryText, out decimal minSalaryUsd)
    {
        if (TryExtractSalaryRangeFromText(salaryText, out minSalaryUsd, out _, out _))
        {
            return true;
        }

        minSalaryUsd = 0m;
        if (string.IsNullOrWhiteSpace(salaryText))
        {
            return false;
        }

        if (NonUsdCurrencyMarker.IsMatch(salaryText) &&
            !Regex.IsMatch(salaryText, @"\bUSD\b", RegexOptions.IgnoreCase))
        {
            return false;
        }

        var matches = Regex.Matches(
            salaryText,
            @"(?<![A-Za-z0-9])\$\s*(?<num>\d{1,3}(?:,\d{3})+|\d+(?:\.\d+)?)\s*(?<suffix>[kKmM])?\b");
        if (matches.Count == 0)
        {
            return false;
        }

        var values = new List<decimal>();
        foreach (Match m in matches)
        {
            if (TryParseScaledAmount(m.Groups["num"].Value, m.Groups["suffix"].Value, out var value) &&
                value >= 30_000m && value <= 2_000_000m)
            {
                values.Add(value);
            }
        }

        if (values.Count == 0)
        {
            return false;
        }

        minSalaryUsd = values.Min();
        return true;
    }

    public static bool TryExtractMinimumSalaryFromText(string? fullText, out decimal minSalaryUsd, out string matchedSnippet) =>
        TryExtractSalaryRangeFromText(fullText, out minSalaryUsd, out _, out matchedSnippet);

    public static bool TryExtractSalaryRangeFromText(
        string? fullText,
        out decimal minSalaryUsd,
        out decimal maxSalaryUsd,
        out string matchedSnippet)
    {
        minSalaryUsd = 0m;
        maxSalaryUsd = 0m;
        matchedSnippet = "";
        if (string.IsNullOrWhiteSpace(fullText))
        {
            return false;
        }

        var candidates = new List<(decimal MinAnnual, decimal MaxAnnual, string Snippet)>();

        foreach (Match m in AnnualRangePattern.Matches(fullText))
        {
            if (IsNonUsdPrefix(m.Groups["prefix"].Value) || IsNonUsdContext(fullText, m.Index, m.Length))
            {
                continue;
            }
            if (IsNoiseContext(fullText, m.Index, m.Length))
            {
                continue;
            }

            var minSuffix = m.Groups["minSuffix"].Value;
            var maxSuffix = m.Groups["maxSuffix"].Value;
            // Handle shorthand like "$180 - $220k" where only the upper bound carries the "k" suffix.
            var effectiveMinSuffix = string.IsNullOrEmpty(minSuffix) && !string.IsNullOrEmpty(maxSuffix)
                ? maxSuffix
                : minSuffix;

            if (!TryParseScaledAmount(m.Groups["min"].Value, effectiveMinSuffix, out var low) ||
                !TryParseScaledAmount(m.Groups["max"].Value, maxSuffix, out var high))
            {
                continue;
            }

            if (low < 30_000m || high > 2_000_000m || high < low)
            {
                continue;
            }

            candidates.Add((low, high, Regex.Replace(m.Value, @"\s+", " ").Trim()));
        }

        foreach (Match m in HourlyRangeOrSinglePattern.Matches(fullText))
        {
            if (IsNonUsdContext(fullText, m.Index, m.Length) || IsNoiseContext(fullText, m.Index, m.Length))
            {
                continue;
            }

            if (TryParseHourlyRangeMatch(m, out var lowAnnualFromHourly, out var highAnnualFromHourly))
            {
                candidates.Add((lowAnnualFromHourly, highAnnualFromHourly, Regex.Replace(m.Value, @"\s+", " ").Trim()));
            }
        }

        foreach (Match m in DollarlessAnnualRangePattern.Matches(fullText))
        {
            if (IsNonUsdContext(fullText, m.Index, m.Length) || IsNoiseContext(fullText, m.Index, m.Length))
            {
                continue;
            }

            decimal low, high;
            if (m.Groups["minK"].Success)
            {
                if (!TryParseScaledAmount(m.Groups["minK"].Value, "k", out low) ||
                    !TryParseScaledAmount(m.Groups["maxK"].Value, "k", out high))
                {
                    continue;
                }
            }
            else
            {
                if (!TryParseScaledAmount(m.Groups["minFull"].Value, "", out low) ||
                    !TryParseScaledAmount(m.Groups["maxFull"].Value, "", out high))
                {
                    continue;
                }
            }

            if (low < 30_000m || high > 2_000_000m || high < low)
            {
                continue;
            }

            candidates.Add((low, high, Regex.Replace(m.Value, @"\s+", " ").Trim()));
        }

        if (candidates.Count == 0)
        {
            foreach (Match m in AnnualSinglePattern.Matches(fullText))
            {
                if (IsNonUsdPrefix(m.Groups["prefix"].Value) || IsNonUsdContext(fullText, m.Index, m.Length) || IsNoiseContext(fullText, m.Index, m.Length))
                {
                    continue;
                }
                if (TryParseScaledAmount(m.Groups["val"].Value, m.Groups["suffix"].Value, out var value) &&
                    value >= 30_000m && value <= 2_000_000m)
                {
                    candidates.Add((value, value, Regex.Replace(m.Value, @"\s+", " ").Trim()));
                }
            }
        }

        if (candidates.Count == 0)
        {
            foreach (Match m in LabeledSingleAnnualPattern.Matches(fullText))
            {
                if (IsNonUsdPrefix(m.Groups["prefix"].Value) || IsNonUsdContext(fullText, m.Index, m.Length) || IsNoiseContext(fullText, m.Index, m.Length))
                {
                    continue;
                }
                if (TryParseScaledAmount(m.Groups["val"].Value, m.Groups["suffix"].Value, out var value) &&
                    value >= 30_000m && value <= 2_000_000m)
                {
                    candidates.Add((value, value, Regex.Replace(m.Value, @"\s+", " ").Trim()));
                }
            }
        }

        if (candidates.Count == 0)
        {
            return false;
        }

        // Prefer the highest-ceiling range so multi-zone listings pass if $180,000 falls into any eligible USD range.
        var best = candidates.OrderByDescending(c => c.MaxAnnual).ThenByDescending(c => c.MinAnnual).First();
        minSalaryUsd = best.MinAnnual;
        maxSalaryUsd = best.MaxAnnual;
        matchedSnippet = best.Snippet;
        return true;
    }

    private static bool HasNonUsdSalaryOnly(string? fullText)
    {
        if (string.IsNullOrWhiteSpace(fullText))
        {
            return false;
        }

        foreach (Match m in AnnualRangePattern.Matches(fullText))
        {
            if ((IsNonUsdPrefix(m.Groups["prefix"].Value) || IsNonUsdContext(fullText, m.Index, m.Length)) &&
                !IsNoiseContext(fullText, m.Index, m.Length))
            {
                return true;
            }
        }

        foreach (Match m in AnnualSinglePattern.Matches(fullText))
        {
            if ((IsNonUsdPrefix(m.Groups["prefix"].Value) || IsNonUsdContext(fullText, m.Index, m.Length)) &&
                !IsNoiseContext(fullText, m.Index, m.Length))
            {
                return true;
            }
        }

        return Regex.IsMatch(
            fullText,
            @"(?:[£€₹¥]|(?:GBP|EUR|CAD|AUD|NZD|CHF|SGD|HKD)\s*)\d{2,3}(?:,\d{3})+(?:\s*[-–—]\s*(?:[£€₹¥]|(?:GBP|EUR|CAD|AUD|NZD|CHF|SGD|HKD)\s*)?\d{2,3}(?:,\d{3})+)?",
            RegexOptions.IgnoreCase);
    }

    private static bool TryParseHourlyRangeMatch(Match m, out decimal lowAnnualUsd, out decimal highAnnualUsd)
    {
        lowAnnualUsd = 0m;
        highAnnualUsd = 0m;
        if (!string.IsNullOrEmpty(m.Groups["min"].Value) && !string.IsNullOrEmpty(m.Groups["max"].Value))
        {
            if (!decimal.TryParse(m.Groups["min"].Value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var lowHourly) ||
                !decimal.TryParse(m.Groups["max"].Value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var highHourly))
            {
                return false;
            }
            if (lowHourly < 15m || highHourly > 500m || highHourly < lowHourly)
            {
                return false;
            }
            lowAnnualUsd = lowHourly * AnnualWorkHours;
            highAnnualUsd = highHourly * AnnualWorkHours;
            return true;
        }

        var singleRaw = m.Groups["single"].Value;
        if (!decimal.TryParse(singleRaw, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var hourly))
        {
            return false;
        }
        if (hourly < 15m || hourly > 500m)
        {
            return false;
        }
        lowAnnualUsd = hourly * AnnualWorkHours;
        highAnnualUsd = lowAnnualUsd;
        return true;
    }

    private static bool TryParseScaledAmount(string rawNum, string suffix, out decimal value)
    {
        value = 0m;
        var cleaned = (rawNum ?? "").Replace(",", "", StringComparison.Ordinal);
        if (!decimal.TryParse(cleaned, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        if (suffix.Equals("k", StringComparison.OrdinalIgnoreCase))
        {
            value *= 1_000m;
        }
        else if (suffix.Equals("m", StringComparison.OrdinalIgnoreCase))
        {
            value *= 1_000_000m;
        }
        return value > 0;
    }

    private static bool IsNonUsdPrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return false;
        }
        return !Regex.IsMatch(prefix.Trim(), @"^US(?:D)?$", RegexOptions.IgnoreCase);
    }

    private static bool IsNonUsdContext(string text, int index, int length)
    {
        var start = Math.Max(0, index - 16);
        var end = Math.Min(text.Length, index + length + 16);
        var window = text[start..end];
        return NonUsdCurrencyMarker.IsMatch(window) &&
               !Regex.IsMatch(window, @"\bUSD\b", RegexOptions.IgnoreCase);
    }

    private static bool IsNoiseContext(string text, int index, int length)
    {
        var start = Math.Max(0, index - 45);
        var end = Math.Min(text.Length, index + length + 35);
        var window = text[start..end];
        return NoiseContextPattern.IsMatch(window);
    }
}

public readonly record struct TimedInputResult(string? Value, bool TimedOut, bool EndOfStream);

public static class ConsolePromptTimeout
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(30);

    public static async Task<TimedInputResult> ReadLineAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (Console.IsInputRedirected)
        {
            var redirected = Console.ReadLine();
            return new TimedInputResult(redirected, TimedOut: false, EndOfStream: redirected is null);
        }

        var effectiveTimeout = timeout ?? DefaultTimeout;
        var deadline = DateTimeOffset.UtcNow + effectiveTimeout;
        var buffer = new StringBuilder();

        // Drain any stale buffered keystrokes (e.g., an extra Enter pressed earlier) before waiting for this prompt.
        try
        {
            while (Console.KeyAvailable)
            {
                Console.ReadKey(intercept: true);
            }
        }
        catch (InvalidOperationException)
        {
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (DateTimeOffset.UtcNow >= deadline)
            {
                Console.WriteLine();
                Console.WriteLine($"No user input received within {(int)Math.Round(effectiveTimeout.TotalMinutes)} minute(s); keeping the tab open and moving on to the next job posting.");
                return new TimedInputResult(null, TimedOut: true, EndOfStream: false);
            }

            bool hasKey;
            try
            {
                hasKey = Console.KeyAvailable;
            }
            catch (InvalidOperationException)
            {
                var fallback = Console.ReadLine();
                return new TimedInputResult(fallback, TimedOut: false, EndOfStream: fallback is null);
            }

            if (hasKey)
            {
                while (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    deadline = DateTimeOffset.UtcNow + effectiveTimeout;

                    if (key.Key == ConsoleKey.Enter)
                    {
                        Console.WriteLine();
                        return new TimedInputResult(buffer.ToString(), TimedOut: false, EndOfStream: false);
                    }
                    if (key.Key == ConsoleKey.Backspace)
                    {
                        if (buffer.Length > 0)
                        {
                            buffer.Length--;
                            Console.Write("\b \b");
                        }
                        continue;
                    }
                    if (key.Key == ConsoleKey.Escape)
                    {
                        while (buffer.Length > 0)
                        {
                            buffer.Length--;
                            Console.Write("\b \b");
                        }
                        continue;
                    }
                    if (!char.IsControl(key.KeyChar))
                    {
                        buffer.Append(key.KeyChar);
                        Console.Write(key.KeyChar);
                    }
                }
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    public static TimedInputResult ReadLine(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ReadLineAsync(timeout, cancellationToken).GetAwaiter().GetResult();

    public static async Task<(ConsoleKeyInfo? Key, bool TimedOut)> ReadKeyAsync(
        ConsoleKey? requiredKey = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (Console.IsInputRedirected)
        {
            return (null, false);
        }

        var effectiveTimeout = timeout ?? DefaultTimeout;
        var deadline = DateTimeOffset.UtcNow + effectiveTimeout;

        try
        {
            while (Console.KeyAvailable)
            {
                Console.ReadKey(intercept: true);
            }
        }
        catch (InvalidOperationException)
        {
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (DateTimeOffset.UtcNow >= deadline)
            {
                Console.WriteLine();
                Console.WriteLine($"No user input received within {(int)Math.Round(effectiveTimeout.TotalMinutes)} minute(s); keeping the tab open and moving on to the next job posting.");
                return (null, true);
            }

            bool hasKey;
            try
            {
                hasKey = Console.KeyAvailable;
            }
            catch (InvalidOperationException)
            {
                return (null, false);
            }

            if (hasKey)
            {
                var key = Console.ReadKey(intercept: true);
                if (requiredKey is null || key.Key == requiredKey.Value)
                {
                    return (key, false);
                }
            }

            await Task.Delay(100, cancellationToken);
        }
    }
}

public enum LearnedActionKind
{
    Apply,
    Next,
    Submit,
    Dismiss,
    Login
}

public enum LoginResolutionOutcome
{
    OpenedLogin,
    UserHandledInBrowser,
    NoPreApplyLogin,
    Skip,
    TimedOut
}

public enum BlockerResolutionKind
{
    ClickedLearnedButton,
    ManualHandled,
    AlreadySubmitted,
    ReloadProfile,
    SkipListing,
    SkipDomain
}

public sealed record BlockerResolution(
    BlockerResolutionKind Kind,
    string? LearnedLabel = null,
    string? Host = null);

public enum ErrorRecoveryAction
{
    Retry,
    MarkApplied,
    SkipListing,
    SkipDomain,
    Quit
}

public static class NoTimeoutPlaywright
{
    public static void Configure(IBrowserContext context)
    {
        context.SetDefaultTimeout(0);
        context.SetDefaultNavigationTimeout(0);
        _ = InstallCursorHighlighterAsync(context);
        foreach (var page in context.Pages)
        {
            Configure(page);
        }
        context.Page += (_, page) => Configure(page);
    }

    public static void Configure(IPage page)
    {
        page.SetDefaultTimeout(0);
        page.SetDefaultNavigationTimeout(0);
        _ = InjectCursorHighlighterIntoPageAsync(page);
    }

    private const string CursorHighlightScript = """
        (() => {
            if (window.__agyCursorHighlightInstalled) return;
            window.__agyCursorHighlightInstalled = true;

            const ensureElements = () => {
                const host = document.documentElement || document.body;
                if (!host) return null;

                let style = document.getElementById('__agy_cursor_style');
                if (!style) {
                    style = document.createElement('style');
                    style.id = '__agy_cursor_style';
                    style.textContent = `
                        #__agy_cursor_ring {
                            position: fixed;
                            left: -100px;
                            top: -100px;
                            width: 28px;
                            height: 28px;
                            margin-left: -14px;
                            margin-top: -14px;
                            border-radius: 9999px;
                            border: 3px solid #ff3b30;
                            background: rgba(255, 214, 10, 0.28);
                            box-shadow: 0 0 12px rgba(255, 59, 48, 0.85), 0 0 0 2px rgba(255, 255, 255, 0.9);
                            pointer-events: none !important;
                            z-index: 2147483647;
                            transition: transform 0.08s ease-out, left 0.04s linear, top 0.04s linear;
                        }
                        #__agy_cursor_ring.__clicking {
                            transform: scale(0.75);
                            background: rgba(255, 59, 48, 0.45);
                        }
                        .__agy_click_ripple {
                            position: fixed;
                            width: 18px;
                            height: 18px;
                            margin-left: -9px;
                            margin-top: -9px;
                            border-radius: 9999px;
                            border: 3px solid #ff3b30;
                            background: rgba(255, 214, 10, 0.45);
                            pointer-events: none !important;
                            z-index: 2147483647;
                            animation: __agy_ripple_anim 0.65s ease-out forwards;
                        }
                        @keyframes __agy_ripple_anim {
                            0% { transform: scale(0.8); opacity: 1; }
                            100% { transform: scale(3.2); opacity: 0; }
                        }
                        .__agy_target_flash {
                            outline: 3px solid #ff3b30 !important;
                            outline-offset: 2px !important;
                            box-shadow: 0 0 14px rgba(255, 59, 48, 0.7) !important;
                        }
                    `;
                    (document.head || host).appendChild(style);
                }

                let ring = document.getElementById('__agy_cursor_ring');
                if (!ring) {
                    ring = document.createElement('div');
                    ring.id = '__agy_cursor_ring';
                    host.appendChild(ring);
                }
                return ring;
            };

            const moveRing = (x, y) => {
                if (typeof x !== 'number' || typeof y !== 'number' || (x === 0 && y === 0)) return;
                const ring = ensureElements();
                if (!ring) return;
                ring.style.left = `${x}px`;
                ring.style.top = `${y}px`;
            };

            const spawnRipple = (x, y, target) => {
                const ring = ensureElements();
                if (!ring) return;
                if ((x === 0 && y === 0) && target && typeof target.getBoundingClientRect === 'function') {
                    const rect = target.getBoundingClientRect();
                    if (rect.width > 0 || rect.height > 0) {
                        x = rect.left + rect.width / 2;
                        y = rect.top + rect.height / 2;
                    }
                }
                moveRing(x, y);
                ring.classList.add('__clicking');
                setTimeout(() => ring.classList.remove('__clicking'), 180);

                if (x > 0 || y > 0) {
                    const ripple = document.createElement('div');
                    ripple.className = '__agy_click_ripple';
                    ripple.style.left = `${x}px`;
                    ripple.style.top = `${y}px`;
                    (document.documentElement || document.body)?.appendChild(ripple);
                    setTimeout(() => ripple.remove(), 700);
                }

                if (target && target.classList && target !== document.documentElement && target !== document.body) {
                    target.classList.add('__agy_target_flash');
                    setTimeout(() => target.classList.remove('__agy_target_flash'), 750);
                }
            };

            document.addEventListener('pointermove', e => moveRing(e.clientX, e.clientY), true);
            document.addEventListener('mousemove', e => moveRing(e.clientX, e.clientY), true);
            document.addEventListener('pointerdown', e => spawnRipple(e.clientX, e.clientY, e.target), true);
            document.addEventListener('click', e => spawnRipple(e.clientX, e.clientY, e.target), true);
            document.addEventListener('focusin', e => {
                const target = e.target;
                if (!target || typeof target.getBoundingClientRect !== 'function') return;
                const rect = target.getBoundingClientRect();
                if (rect.width > 0 || rect.height > 0) {
                    moveRing(rect.left + rect.width / 2, rect.top + rect.height / 2);
                }
            }, true);

            if (document.readyState === 'loading') {
                document.addEventListener('DOMContentLoaded', ensureElements, { once: true });
            } else {
                ensureElements();
            }
        })();
        """;

    private static async Task InstallCursorHighlighterAsync(IBrowserContext context)
    {
        try
        {
            await context.AddInitScriptAsync(CursorHighlightScript);
        }
        catch (PlaywrightException)
        {
        }
    }

    private static async Task InjectCursorHighlighterIntoPageAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return;
        }
        try
        {
            await page.EvaluateAsync(CursorHighlightScript);
        }
        catch (PlaywrightException)
        {
        }
    }

    public static async Task SafeScrollIntoViewAsync(ILocator locator)
    {
        try
        {
            await locator.EvaluateAsync(
                "el => { if (el && typeof el.scrollIntoView === 'function') { el.scrollIntoView({ block: 'center', inline: 'nearest' }); } }");
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
        }
    }

    public static TaskCompletionSource TrackBrowserClose(IBrowserContext context)
    {
        var browserClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Close += (_, _) => browserClosed.TrySetResult();
        return browserClosed;
    }

    public static async Task KeepBrowserOpenUntilClosedAsync(
        IBrowserContext? context,
        TaskCompletionSource? browserClosed,
        string reason)
    {
        if (context is null || browserClosed is null || browserClosed.Task.IsCompleted)
        {
            return;
        }

        Console.WriteLine();
        Console.WriteLine($"{reason}");
        Console.WriteLine("Browser is being kept open (no timeout — it will never be closed automatically).");
        Console.WriteLine("Close the browser window manually when you are finished inspecting it to exit.");
        await browserClosed.Task;
    }

    public static async Task DumpPageDiagnosticsAsync(
        IPage? page,
        string projectRoot,
        string runnerName,
        string reason,
        IReadOnlyList<string>? unansweredQuestions = null,
        IFrame? contentFrame = null)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return;
        }

        try
        {
            var logsDir = Path.Combine(projectRoot, "logs");
            Directory.CreateDirectory(logsDir);
            var safeRunner = Regex.Replace(runnerName.ToLowerInvariant(), @"[^a-z0-9_-]+", "-").Trim('-');
            if (string.IsNullOrWhiteSpace(safeRunner))
            {
                safeRunner = "runner";
            }

            var diagnosticsPath = Path.Combine(logsDir, $"{safeRunner}-stall.json");
            object? pageSnapshot = null;
            object? frameSnapshot = null;
            string? url = null;
            string? frameUrl = null;
            string? title = null;

            const string snapshotScript =
                """
                () => {
                    const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                    const isVisible = el => {
                        if (!el) return false;
                        const style = window.getComputedStyle(el);
                        if (style.display === 'none' || style.visibility === 'hidden') return false;
                        const rect = el.getBoundingClientRect();
                        return rect.width > 0 || rect.height > 0;
                    };

                    const buttons = Array.from(document.querySelectorAll('button, input[type="submit"], input[type="button"], [role="button"], a[href]'))
                        .filter(isVisible)
                        .slice(0, 60)
                        .map(el => ({
                            tag: el.tagName.toLowerCase(),
                            role: el.getAttribute('role') || '',
                            type: el.getAttribute('type') || '',
                            text: clean(el.innerText || el.value || el.getAttribute('aria-label') || '').slice(0, 120),
                            disabled: Boolean(el.disabled || el.getAttribute('aria-disabled') === 'true'),
                            testId: el.getAttribute('data-testid') || el.getAttribute('data-cy') || ''
                        }))
                        .filter(b => b.text.length > 0 || b.testId.length > 0);

                    const controls = Array.from(document.querySelectorAll('input, textarea, select, [role="combobox"], [role="radiogroup"], [role="radio"], [role="checkbox"]'))
                        .slice(0, 120)
                        .map(el => {
                            const type = (el.getAttribute('type') || '').toLowerCase();
                            if (type === 'hidden') return null;
                            const rect = el.getBoundingClientRect();
                            const visible = isVisible(el);
                            const labels = el.labels ? Array.from(el.labels).map(l => clean(l.innerText)).filter(Boolean) : [];
                            const ancestorLabel = el.closest('label') ? clean(el.closest('label').innerText) : '';
                            const container = el.closest('fieldset, [role="radiogroup"], [role="group"], .field, .form-field, [class*="question" i], [class*="field" i]');
                            return {
                                tag: el.tagName.toLowerCase(),
                                type,
                                role: el.getAttribute('role') || '',
                                name: el.getAttribute('name') || '',
                                id: el.id || '',
                                visible,
                                width: Math.round(rect.width),
                                height: Math.round(rect.height),
                                disabled: Boolean(el.disabled || el.getAttribute('aria-disabled') === 'true'),
                                required: Boolean(el.required || el.getAttribute('aria-required') === 'true'),
                                invalid: Boolean(el.matches?.(':invalid') || el.getAttribute('aria-invalid') === 'true'),
                                checked: Boolean(el.checked || el.getAttribute('aria-checked') === 'true'),
                                value: typeof el.value === 'string' ? el.value.slice(0, 120) : '',
                                ariaLabel: clean(el.getAttribute('aria-label') || ''),
                                placeholder: clean(el.getAttribute('placeholder') || ''),
                                labels,
                                ancestorLabel: ancestorLabel.slice(0, 160),
                                containerText: clean(container?.innerText || '').slice(0, 260)
                            };
                        })
                        .filter(Boolean);

                    const errors = Array.from(document.querySelectorAll('[role="alert"], .error, [class*="error" i], [class*="invalid" i]'))
                        .filter(isVisible)
                        .map(el => clean(el.innerText))
                        .filter(t => t.length > 0)
                        .slice(0, 20);

                    return {
                        buttons,
                        controls,
                        errors,
                        bodySnippet: (document.body?.innerText || '').slice(0, 2500)
                    };
                }
                """;

            if (page is not null && !page.IsClosed)
            {
                url = page.Url;
                try
                {
                    title = await page.TitleAsync();
                }
                catch (PlaywrightException)
                {
                }

                try
                {
                    pageSnapshot = await page.EvaluateAsync<JsonElement>(snapshotScript);
                }
                catch (PlaywrightException ex)
                {
                    pageSnapshot = new { captureError = ex.Message };
                }

                var targetFrame = contentFrame;
                if (targetFrame is null || targetFrame == page.MainFrame || targetFrame.IsDetached)
                {
                    targetFrame = page.Frames.FirstOrDefault(f =>
                        f != page.MainFrame &&
                        !f.IsDetached &&
                        (f.Name.Contains("icims", StringComparison.OrdinalIgnoreCase) ||
                         f.Url.Contains("icims.com", StringComparison.OrdinalIgnoreCase)));
                }

                if (targetFrame is not null && targetFrame != page.MainFrame && !targetFrame.IsDetached)
                {
                    frameUrl = targetFrame.Url;
                    try
                    {
                        frameSnapshot = await targetFrame.EvaluateAsync<JsonElement>(snapshotScript);
                    }
                    catch (PlaywrightException ex)
                    {
                        frameSnapshot = new { captureError = ex.Message };
                    }
                }
            }

            var payload = new
            {
                timestamp = DateTimeOffset.Now,
                runner = runnerName,
                reason,
                url,
                frameUrl,
                title,
                unansweredQuestions = unansweredQuestions ?? [],
                pageSnapshot,
                frameSnapshot
            };

            await File.WriteAllTextAsync(
                diagnosticsPath,
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"  [Diagnostics] Wrote stall snapshot to {diagnosticsPath}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [Diagnostics] Failed to write stall snapshot: {ex.Message}");
        }
    }

    public static async Task<bool> SafeCheckAsync(ILocator input, ILocator? labelFallback = null)
    {
        try
        {
            if (await input.IsCheckedAsync())
            {
                return true;
            }
        }
        catch (PlaywrightException)
        {
            return false;
        }

        try
        {
            var isVisuallyHiddenOrCovered = await input.EvaluateAsync<bool>(
                """
                el => {
                    const style = window.getComputedStyle(el);
                    const rect = el.getBoundingClientRect();
                    if (style.opacity === '0' || style.visibility === 'hidden' || rect.width <= 2 || rect.height <= 2) {
                        return true;
                    }
                    const cx = rect.left + rect.width / 2;
                    const cy = rect.top + rect.height / 2;
                    const topEl = document.elementFromPoint(cx, cy);
                    if (!topEl) return false;
                    return topEl !== el && !el.contains(topEl);
                }
                """);

            if (!isVisuallyHiddenOrCovered && await input.IsVisibleAsync())
            {
                await SafeScrollIntoViewAsync(input);
                await input.CheckAsync(new LocatorCheckOptions { Force = true });
                return await input.IsCheckedAsync();
            }
        }
        catch (PlaywrightException)
        {
        }

        if (labelFallback is not null)
        {
            try
            {
                if (await labelFallback.CountAsync() > 0 && await labelFallback.First.IsVisibleAsync())
                {
                    await SafeScrollIntoViewAsync(labelFallback.First);
                    await labelFallback.First.ClickAsync(new LocatorClickOptions { Force = true });
                    if (await input.IsCheckedAsync())
                    {
                        return true;
                    }
                }
            }
            catch (PlaywrightException)
            {
            }
        }

        try
        {
            var associatedLabel = input.Locator("xpath=ancestor::label[1]");
            if (await associatedLabel.CountAsync() > 0 && await associatedLabel.First.IsVisibleAsync())
            {
                await associatedLabel.First.ClickAsync(new LocatorClickOptions { Force = true });
                if (await input.IsCheckedAsync())
                {
                    return true;
                }
            }
        }
        catch (PlaywrightException)
        {
        }

        try
        {
            await input.CheckAsync(new LocatorCheckOptions { Force = true });
            return await input.IsCheckedAsync();
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    public static async Task<string> SafeGetBodyTextAsync(IPage page)
    {
        if (page.IsClosed)
        {
            return "";
        }

        try
        {
            return await page.Locator("body").InnerTextAsync();
        }
        catch (PlaywrightException)
        {
            return "";
        }
    }

    public static async Task ClickWithOverlayCheckAsync(
        IPage page,
        ILocator target,
        string? runnerName = null,
        string? projectRoot = null,
        CancellationToken cancellationToken = default)
    {
        var loggedOverlay = false;
        while (!page.IsClosed)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 2);
            await SafeScrollIntoViewAsync(target);

            string? blockerDescription = null;
            try
            {
                blockerDescription = await target.EvaluateAsync<string?>(
                    """
                    el => {
                        if (!el) return null;
                        const rect = el.getBoundingClientRect();
                        if (rect.width <= 0 || rect.height <= 0) return null;
                        const cx = rect.left + rect.width / 2;
                        const cy = rect.top + rect.height / 2;
                        if (cx < 0 || cy < 0 || cx > window.innerWidth || cy > window.innerHeight) return null;
                        const topEl = document.elementFromPoint(cx, cy);
                        if (!topEl || topEl === el || el.contains(topEl) || topEl.contains(el)) return null;
                        const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                        const tag = topEl.tagName ? topEl.tagName.toLowerCase() : 'element';
                        const id = topEl.id ? `#${topEl.id}` : '';
                        const cls = typeof topEl.className === 'string' && topEl.className.trim()
                            ? '.' + topEl.className.trim().split(/\s+/).slice(0, 2).join('.')
                            : '';
                        const snippet = clean(topEl.innerText || topEl.getAttribute?.('aria-label') || '').slice(0, 80);
                        return `${tag}${id}${cls}${snippet ? ` ("${snippet}")` : ''}`;
                    }
                    """);
            }
            catch (PlaywrightException)
            {
                blockerDescription = null;
            }

            if (string.IsNullOrEmpty(blockerDescription))
            {
                await target.ClickAsync();
                return;
            }

            var dismissed = await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 3);
            if (dismissed)
            {
                await page.WaitForTimeoutAsync(250);
                continue;
            }

            if (!loggedOverlay)
            {
                loggedOverlay = true;
                Console.WriteLine(
                    $"  Click target is covered by an overlay ({blockerDescription}); waiting for the overlay to clear (no timeout)...");
                if (!string.IsNullOrWhiteSpace(projectRoot) && !string.IsNullOrWhiteSpace(runnerName))
                {
                    await DumpPageDiagnosticsAsync(
                        page,
                        projectRoot,
                        runnerName,
                        $"Click target covered by overlay: {blockerDescription}");
                }
            }

            await page.WaitForTimeoutAsync(500);
        }
    }
}

public static class CookieBannerAssistant
{
    private static readonly string[] FallbackExactLabels =
    [
        "Accept all cookies",
        "Accept All Cookies",
        "Accept all",
        "Accept All",
        "Allow all cookies",
        "Allow all",
        "Accept cookies",
        "Accept Cookies",
        "Agree and continue",
        "Accept & continue",
        "Accept",
        "I agree",
        "I accept",
        "Got it",
        "OK",
        "Ok",
        "Okay"
    ];

    public static async Task<bool> DismissIfPresentAsync(IPage page, int maxAttempts = 4, int delayMs = 300)
    {
        if (page.IsClosed)
        {
            return false;
        }

        var dismissedAny = false;
        for (var attempt = 0; attempt < Math.Max(1, maxAttempts); attempt++)
        {
            if (page.IsClosed)
            {
                return dismissedAny;
            }

            var dismissedThisPass = false;
            try
            {
                foreach (var frame in page.Frames)
                {
                    if (page.IsClosed || frame.IsDetached)
                    {
                        continue;
                    }

                    var clickedLabel = await TryDismissInFrameAsync(frame);
                    if (!string.IsNullOrWhiteSpace(clickedLabel))
                    {
                        Console.WriteLine($"  Dismissed cookie banner using '{clickedLabel}'.");
                        dismissedAny = true;
                        dismissedThisPass = true;
                        await page.WaitForTimeoutAsync(350);
                        break;
                    }
                }

                if (!dismissedThisPass)
                {
                    var fallbackLabel = await TryDismissFallbackExactButtonAsync(page);
                    if (!string.IsNullOrWhiteSpace(fallbackLabel))
                    {
                        Console.WriteLine($"  Dismissed cookie banner using '{fallbackLabel}'.");
                        dismissedAny = true;
                        dismissedThisPass = true;
                        await page.WaitForTimeoutAsync(350);
                    }
                }
            }
            catch (PlaywrightException ex) when (
                ex.Message.Contains("Execution context was destroyed", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("navigation", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("Frame was detached", StringComparison.OrdinalIgnoreCase))
            {
                await page.WaitForTimeoutAsync(500);
                continue;
            }
            catch (PlaywrightException)
            {
                return dismissedAny;
            }

            if (dismissedThisPass)
            {
                // Re-check once in case a second banner layer or delayed overlay appeared.
                continue;
            }

            if (dismissedAny)
            {
                return true;
            }

            if (attempt + 1 < maxAttempts)
            {
                await page.WaitForTimeoutAsync(delayMs);
            }
        }

        return dismissedAny;
    }

    private static async Task<string?> TryDismissInFrameAsync(IFrame frame)
    {
        try
        {
            return await frame.EvaluateAsync<string?>(
                """
                () => {
                    const clean = text => (text || '').replace(/\s+/g, ' ').trim();
                    const isVisible = el => {
                        if (!el) return false;
                        const style = window.getComputedStyle(el);
                        if (!style || style.display === 'none' || style.visibility === 'hidden' || parseFloat(style.opacity || '1') === 0) {
                            return false;
                        }
                        const rect = el.getBoundingClientRect();
                        return rect.width > 1 && rect.height > 1;
                    };
                    const isDisabled = el => Boolean(
                        el.disabled ||
                        el.getAttribute?.('aria-disabled') === 'true' ||
                        el.hasAttribute?.('disabled'));
                    const getLabel = el => clean(
                        el.innerText ||
                        el.textContent ||
                        el.value ||
                        el.getAttribute?.('aria-label') ||
                        el.getAttribute?.('title') ||
                        '');

                    const collectRoots = root => {
                        const roots = [root];
                        const queue = [root];
                        while (queue.length > 0) {
                            const current = queue.shift();
                            let elements;
                            try {
                                elements = current.querySelectorAll('*');
                            } catch {
                                continue;
                            }
                            for (const el of elements) {
                                if (el.shadowRoot) {
                                    roots.push(el.shadowRoot);
                                    queue.push(el.shadowRoot);
                                }
                            }
                        }
                        return roots;
                    };

                    const queryAllDeep = (roots, selector) => {
                        const results = [];
                        for (const root of roots) {
                            try {
                                for (const el of root.querySelectorAll(selector)) {
                                    results.push(el);
                                }
                            } catch {
                            }
                        }
                        return results;
                    };

                    const roots = collectRoots(document);

                    // 1. Known cookie consent manager accept-button selectors (high precision).
                    const knownSelectors = [
                        '#onetrust-accept-btn-handler',
                        '#CybotCookiebotDialogBodyLevelButtonLevelOptinAllowAll',
                        '#CybotCookiebotDialogBodyButtonAccept',
                        '#accept-recommended-btn-handler',
                        '#didomi-notice-agree-button',
                        'button[data-testid="uc-accept-all-button"]',
                        'button.osano-cm-accept-all',
                        'button.osano-cm-accept',
                        'button.cky-btn-accept',
                        'button[data-cookiefirst-action="accept"]',
                        'button[data-tid="banner-accept"]',
                        '.qc-cmp2-summary-buttons button[mode="primary"]',
                        '[id*="onetrust" i] button[id*="accept" i]',
                        '[id*="cookie" i] button[id*="accept" i]',
                        '[class*="cookie" i] button[class*="accept" i]',
                        '[id*="consent" i] button[id*="accept" i]',
                        '[class*="consent" i] button[class*="accept" i]',
                        'button[data-testid*="cookie" i][data-testid*="accept" i]',
                        'button[data-testid*="consent" i][data-testid*="accept" i]'
                    ];

                    for (const selector of knownSelectors) {
                        const candidates = queryAllDeep(roots, selector).filter(el => isVisible(el) && !isDisabled(el));
                        if (candidates.length > 0) {
                            const target = candidates[0];
                            const label = getLabel(target) || selector;
                            target.click();
                            return label;
                        }
                    }

                    // 2. Generic visible cookie/consent banner or modal detection (works for custom banners like Playlist/Mindbody).
                    const blockedContainerPattern = /\b(captcha|recaptcha|hcaptcha|turnstile|cloudflare|verify you are human|confirm you'?re a human|security code|verification code|sign in|log in)\b/i;
                    const cookieTextPattern = /\b(cookies?|similar tools|tracking technologies|privacy preferences|we value your privacy|your privacy choices|cookie settings|cookie policy)\b/i;
                    const cookieAttrPattern = /(cookie|consent|gdpr|onetrust|cookiebot|osano|ketch|didomi|transcend|trustarc|privacy-banner|privacy-modal)/i;
                    const negativeLabelPattern = /\b(settings?|manage|preferences?|customi[sz]e|reject|decline|deny|refuse|necessary only|essential only|opt[\s-]?out|do not sell|policy|policies|privacy|learn more|more info|details|save preferences)\b/i;

                    const exactPriorities = [
                        /^accept\s+all\s+cookies?$/i,
                        /^accept\s+all$/i,
                        /^allow\s+all\s+cookies?$/i,
                        /^allow\s+all$/i,
                        /^accept\s+cookies?$/i,
                        /^agree\s*(?:&|and)\s*(?:continue|close|proceed)$/i,
                        /^accept\s*(?:&|and)\s*(?:continue|close|proceed)$/i,
                        /^yes,?\s*i\s*(?:agree|accept)$/i,
                        /^i\s+accept\s+all$/i,
                        /^accept$/i,
                        /^i\s+agree$/i,
                        /^i\s+accept$/i,
                        /^agree$/i,
                        /^got\s+it$/i,
                        /^ok$/i,
                        /^okay$/i,
                        /^i\s+understand$/i,
                        /^continue$/i
                    ];

                    const partialPattern = /\b(accept all|allow all|accept cookie|i accept|i agree|got it|agree\s*&|accept\s*&)\b/i;

                    const scoreButton = el => {
                        const label = getLabel(el);
                        if (!label || label.length > 48) return -1;
                        if (negativeLabelPattern.test(label)) return -1;
                        for (let i = 0; i < exactPriorities.length; i++) {
                            if (exactPriorities[i].test(label)) {
                                return 100 - i;
                            }
                        }
                        if (partialPattern.test(label)) {
                            return 40;
                        }
                        return -1;
                    };

                    const containerCandidates = queryAllDeep(
                        roots,
                        '[role="dialog"], [role="alertdialog"], [aria-modal="true"], [id*="cookie" i], [class*="cookie" i], [id*="consent" i], [class*="consent" i], [id*="privacy" i], [class*="privacy" i], [data-testid*="cookie" i], [data-testid*="consent" i], aside, section, footer, div');

                    let bestButton = null;
                    let bestScore = -1;
                    let bestArea = Infinity;

                    for (const container of containerCandidates) {
                        if (!container || container === document.body || container === document.documentElement) continue;
                        if (!isVisible(container)) continue;

                        const shadow = container.shadowRoot;
                        const text = clean(
                            (container.innerText || container.textContent || '') +
                            (shadow ? ' ' + (shadow.textContent || '') : ''));
                        if (text.length < 15 || text.length > 2600) continue;
                        if (blockedContainerPattern.test(text)) continue;

                        const attrs = `${container.id || ''} ${typeof container.className === 'string' ? container.className : ''} ${container.getAttribute?.('aria-label') || ''} ${container.getAttribute?.('data-testid') || ''}`;
                        const style = window.getComputedStyle(container);
                        const isOverlayLike =
                            style.position === 'fixed' ||
                            style.position === 'sticky' ||
                            container.getAttribute?.('role') === 'dialog' ||
                            container.getAttribute?.('role') === 'alertdialog' ||
                            container.getAttribute?.('aria-modal') === 'true' ||
                            cookieAttrPattern.test(attrs);

                        if (!isOverlayLike) continue;
                        if (!cookieTextPattern.test(text) && !cookieAttrPattern.test(attrs)) continue;

                        const rect = container.getBoundingClientRect();
                        const area = rect.width * rect.height;

                        const clickableSelector = 'button, [role="button"], a, input[type="button"], input[type="submit"]';
                        const clickables = [
                            ...container.querySelectorAll(clickableSelector),
                            ...(shadow ? shadow.querySelectorAll(clickableSelector) : [])
                        ];
                        for (const clickable of clickables) {
                            if (!isVisible(clickable) || isDisabled(clickable)) continue;
                            // Avoid clicking external policy links unless explicitly button-like with strong accept label
                            if (clickable.tagName === 'A') {
                                const href = (clickable.getAttribute('href') || '').trim();
                                if (href && href !== '#' && !href.startsWith('javascript:') && !clickable.getAttribute('role')) {
                                    continue;
                                }
                            }
                            const score = scoreButton(clickable);
                            if (score > bestScore || (score === bestScore && score > 0 && area < bestArea)) {
                                bestScore = score;
                                bestArea = area;
                                bestButton = clickable;
                            }
                        }
                    }

                    if (bestButton && bestScore > 0) {
                        const label = getLabel(bestButton);
                        bestButton.click();
                        return label;
                    }

                    // 3. Dedicated cookie iframe fallback (when the whole iframe IS the consent dialog).
                    if (window.self !== window.top) {
                        const frameText = clean(document.body?.innerText || '');
                        if (frameText.length >= 15 && frameText.length <= 3500 &&
                            cookieTextPattern.test(frameText) &&
                            !blockedContainerPattern.test(frameText)) {
                            const clickables = queryAllDeep(
                                roots,
                                'button, [role="button"], input[type="button"], input[type="submit"]');
                            for (const clickable of clickables) {
                                if (!isVisible(clickable) || isDisabled(clickable)) continue;
                                const score = scoreButton(clickable);
                                if (score > bestScore) {
                                    bestScore = score;
                                    bestButton = clickable;
                                }
                            }
                            if (bestButton && bestScore > 0) {
                                const label = getLabel(bestButton);
                                bestButton.click();
                                return label;
                            }
                        }
                    }

                    return null;
                }
                """);
        }
        catch (PlaywrightException)
        {
            return null;
        }
    }

    private static async Task<string?> TryDismissFallbackExactButtonAsync(IPage page)
    {
        var bodyText = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
        if (!Regex.IsMatch(bodyText, @"\b(cookies?|similar tools|tracking technologies|privacy preferences|cookie settings)\b", RegexOptions.IgnoreCase))
        {
            return null;
        }

        foreach (var label in FallbackExactLabels)
        {
            var locator = page.GetByRole(AriaRole.Button, new() { Name = label, Exact = true });
            var count = await locator.CountAsync();
            var visibleButtons = new List<ILocator>();
            for (var index = 0; index < count; index++)
            {
                var candidate = locator.Nth(index);
                if (await candidate.IsVisibleAsync() && await candidate.IsEnabledAsync())
                {
                    visibleButtons.Add(candidate);
                }
            }

            if (visibleButtons.Count == 1)
            {
                await visibleButtons[0].ClickAsync(new LocatorClickOptions { Force = true });
                return label;
            }
        }

        return null;
    }
}

public sealed class ConsoleLogTee : IDisposable
{
    private readonly TextWriter originalOut;
    private readonly TextWriter originalErr;
    private readonly StreamWriter fileWriter;
    private readonly object writeLock = new();
    private readonly TeeTextWriter outTee;
    private readonly TeeTextWriter errTee;
    private bool disposed;

    private ConsoleLogTee(TextWriter originalOut, TextWriter originalErr, StreamWriter fileWriter)
    {
        this.originalOut = originalOut;
        this.originalErr = originalErr;
        this.fileWriter = fileWriter;
        outTee = new TeeTextWriter(originalOut, fileWriter, writeLock, prefix: null);
        errTee = new TeeTextWriter(originalErr, fileWriter, writeLock, prefix: "[ERR] ");
        Console.SetOut(outTee);
        Console.SetError(errTee);
    }

    public static ConsoleLogTee Attach(string projectRoot, string runnerName)
    {
        var logsDir = Path.Combine(projectRoot, "logs");
        Directory.CreateDirectory(logsDir);
        var safeRunner = Regex.Replace(runnerName.ToLowerInvariant(), @"[^a-z0-9_-]+", "-").Trim('-');
        if (string.IsNullOrWhiteSpace(safeRunner))
        {
            safeRunner = "runner";
        }

        var logPath = Path.Combine(logsDir, $"{safeRunner}.log");
        var stream = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true
        };
        var tee = new ConsoleLogTee(Console.Out, Console.Error, writer);
        Console.WriteLine($"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {runnerName} runner started (timeouts disabled; browser will stay open; log: {logPath}).");
        return tee;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        Console.SetOut(originalOut);
        Console.SetError(originalErr);
        lock (writeLock)
        {
            fileWriter.Dispose();
        }
    }

    private sealed class TeeTextWriter : TextWriter
    {
        private readonly TextWriter primary;
        private readonly StreamWriter logFile;
        private readonly object sync;
        private readonly string? prefix;

        public TeeTextWriter(TextWriter primary, StreamWriter logFile, object sync, string? prefix)
        {
            this.primary = primary;
            this.logFile = logFile;
            this.sync = sync;
            this.prefix = prefix;
        }

        public override Encoding Encoding => primary.Encoding;

        public override void Write(char value)
        {
            lock (sync)
            {
                primary.Write(value);
                logFile.Write(value);
            }
        }

        public override void Write(string? value)
        {
            lock (sync)
            {
                primary.Write(value);
                logFile.Write(value);
            }
        }

        public override void WriteLine(string? value)
        {
            lock (sync)
            {
                primary.WriteLine(value);
                if (prefix is not null && !string.IsNullOrEmpty(value))
                {
                    logFile.Write(prefix);
                }
                logFile.WriteLine(value);
            }
        }
    }
}

public sealed class LearnedLogicData
{
    public HashSet<string> SkippedDomains { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<string>> ApplyButtonLabelsByHost { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<string>> NextButtonLabelsByHost { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<string>> SubmitButtonLabelsByHost { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<string>> DismissButtonLabelsByHost { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<string>> LoginButtonLabelsByHost { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> GlobalLoginButtonLabels { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> LoginUrlsByHost { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> NoPreApplyLoginHosts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> RegisteredAccountEmailsByHost { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<string>> ConfirmationPhrasesByHost { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> QuestionAnswers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class LearnedLogicStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string path;
    private LearnedLogicData data;

    private LearnedLogicStore(string path, LearnedLogicData data)
    {
        this.path = path;
        this.data = data;
    }

    public string FilePath => path;

    public static string GetDefaultPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "JobApplicator",
            "learned-logic.json");

    public static async Task<LearnedLogicStore> LoadAsync(string? customPath = null)
    {
        var resolvedPath = customPath ?? GetDefaultPath();
        var data = await ReadDataAsync(resolvedPath);
        return new LearnedLogicStore(resolvedPath, data);
    }

    public static string ExtractHost(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url) &&
            Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host.ToLowerInvariant();
        }
        return "unknown";
    }

    public bool IsSkippedDomain(string? url)
    {
        var host = ExtractHost(url);
        if (host == "unknown")
        {
            return false;
        }

        return data.SkippedDomains.Any(domain =>
            host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<string> GetLearnedButtons(string? url, LearnedActionKind kind)
    {
        var host = ExtractHost(url);
        var map = GetButtonMap(data, kind);
        return map.TryGetValue(host, out var labels) ? labels : [];
    }

    public IReadOnlyList<string> GetLearnedLoginButtons(string? url)
    {
        var host = ExtractHost(url);
        var combined = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (data.LoginButtonLabelsByHost.TryGetValue(host, out var hostLabels))
        {
            foreach (var label in hostLabels)
            {
                if (!string.IsNullOrWhiteSpace(label) && seen.Add(label))
                {
                    combined.Add(label);
                }
            }
        }
        foreach (var label in data.GlobalLoginButtonLabels)
        {
            if (!string.IsNullOrWhiteSpace(label) && seen.Add(label))
            {
                combined.Add(label);
            }
        }
        return combined;
    }

    public string? GetLearnedLoginUrl(string? url)
    {
        var host = ExtractHost(url);
        return data.LoginUrlsByHost.TryGetValue(host, out var loginUrl) && !string.IsNullOrWhiteSpace(loginUrl)
            ? loginUrl
            : null;
    }

    public bool IsNoPreApplyLoginHost(string? url)
    {
        var host = ExtractHost(url);
        return host != "unknown" && data.NoPreApplyLoginHosts.Contains(host);
    }

    public int RegisteredAccountCount => data.RegisteredAccountEmailsByHost.Count;

    public IReadOnlyDictionary<string, string> GetRegisteredAccounts() =>
        new Dictionary<string, string>(data.RegisteredAccountEmailsByHost, StringComparer.OrdinalIgnoreCase);

    public bool HasRegisteredAccount(string? url, string? email = null)
    {
        var host = ExtractHost(url);
        if (host == "unknown")
        {
            return false;
        }
        if (!data.RegisteredAccountEmailsByHost.TryGetValue(host, out var storedEmail) ||
            string.IsNullOrWhiteSpace(storedEmail))
        {
            return false;
        }
        return string.IsNullOrWhiteSpace(email) ||
               storedEmail.Equals(email.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public async Task RecordRegisteredAccountAsync(string? url, string? email)
    {
        var host = ExtractHost(url);
        var trimmedEmail = (email ?? "").Trim();
        if (host == "unknown" || string.IsNullOrWhiteSpace(trimmedEmail))
        {
            return;
        }

        if (data.RegisteredAccountEmailsByHost.TryGetValue(host, out var existing) &&
            existing.Equals(trimmedEmail, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await UpdateAndSaveAsync(current => current.RegisteredAccountEmailsByHost[host] = trimmedEmail);
    }

    public async Task AddLoginButtonLabelAsync(string? url, string label, bool alsoRememberGlobally = true)
    {
        var host = ExtractHost(url);
        var trimmed = Regex.Replace(label ?? "", @"\s+", " ").Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        await UpdateAndSaveAsync(current =>
        {
            if (host != "unknown")
            {
                if (!current.LoginButtonLabelsByHost.TryGetValue(host, out var list))
                {
                    list = [];
                    current.LoginButtonLabelsByHost[host] = list;
                }
                if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(trimmed);
                }
            }
            if (alsoRememberGlobally && trimmed.Length >= 3)
            {
                current.GlobalLoginButtonLabels.Add(trimmed);
            }
        });
    }

    public async Task SaveLoginUrlAsync(string? url, string loginUrl)
    {
        var host = ExtractHost(url);
        var trimmedUrl = (loginUrl ?? "").Trim();
        if (host == "unknown" || string.IsNullOrWhiteSpace(trimmedUrl))
        {
            return;
        }

        await UpdateAndSaveAsync(current => current.LoginUrlsByHost[host] = trimmedUrl);
    }

    public async Task AddNoPreApplyLoginHostAsync(string? url)
    {
        var host = ExtractHost(url);
        if (host == "unknown")
        {
            return;
        }

        await UpdateAndSaveAsync(current => current.NoPreApplyLoginHosts.Add(host));
    }

    public IReadOnlyList<string> GetConfirmationPhrases(string? url)
    {
        var host = ExtractHost(url);
        return data.ConfirmationPhrasesByHost.TryGetValue(host, out var phrases) ? phrases : [];
    }

    public bool MatchesLearnedConfirmation(string? url, string pageText)
    {
        if (string.IsNullOrWhiteSpace(pageText))
        {
            return false;
        }

        foreach (var phrase in GetConfirmationPhrases(url))
        {
            if (!string.IsNullOrWhiteSpace(phrase) &&
                pageText.Contains(phrase, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public string? TryGetAnswer(string question)
    {
        var normalized = NormalizeKey(question);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        if (data.QuestionAnswers.TryGetValue(normalized, out var exact) &&
            !string.IsNullOrWhiteSpace(exact))
        {
            return exact;
        }

        return null;
    }

    public async Task AddSkippedDomainAsync(string? url)
    {
        var host = ExtractHost(url);
        if (host == "unknown")
        {
            return;
        }

        await UpdateAndSaveAsync(current => current.SkippedDomains.Add(host));
    }

    public async Task AddButtonLabelAsync(string? url, LearnedActionKind kind, string label)
    {
        var host = ExtractHost(url);
        var trimmed = Regex.Replace(label ?? "", @"\s+", " ").Trim();
        if (host == "unknown" || string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        await UpdateAndSaveAsync(current =>
        {
            var map = GetButtonMap(current, kind);
            if (!map.TryGetValue(host, out var list))
            {
                list = [];
                map[host] = list;
            }
            if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(trimmed);
            }
        });
    }

    public async Task AddConfirmationPhraseAsync(string? url, string phrase)
    {
        var host = ExtractHost(url);
        var trimmed = Regex.Replace(phrase ?? "", @"\s+", " ").Trim();
        if (host == "unknown" || string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        await UpdateAndSaveAsync(current =>
        {
            if (!current.ConfirmationPhrasesByHost.TryGetValue(host, out var list))
            {
                list = [];
                current.ConfirmationPhrasesByHost[host] = list;
            }
            if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(trimmed);
            }
        });
    }

    public async Task SaveQuestionAnswerAsync(string question, string answer)
    {
        var normalized = NormalizeKey(question);
        var trimmedAnswer = answer.Trim();
        if (string.IsNullOrWhiteSpace(normalized) || string.IsNullOrWhiteSpace(trimmedAnswer))
        {
            return;
        }

        await UpdateAndSaveAsync(current => current.QuestionAnswers[normalized] = trimmedAnswer);
    }

    private async Task UpdateAndSaveAsync(Action<LearnedLogicData> mutate)
    {
        // Reload latest from disk first so concurrent runners do not overwrite each other's learned rules.
        var latest = await ReadDataAsync(path);
        MergeInto(data, latest);
        mutate(latest);
        data = latest;

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, data, JsonOptions);
            }
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static async Task<LearnedLogicData> ReadDataAsync(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return new LearnedLogicData();
        }

        try
        {
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var loaded = await JsonSerializer.DeserializeAsync<LearnedLogicData>(stream);
            if (loaded is null)
            {
                return new LearnedLogicData();
            }

            return NormalizeCollections(loaded);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Console.Error.WriteLine($"Could not read learned logic at {filePath}; starting fresh: {ex.Message}");
            return new LearnedLogicData();
        }
    }

    private static LearnedLogicData NormalizeCollections(LearnedLogicData loaded) => new()
    {
        SkippedDomains = new HashSet<string>(loaded.SkippedDomains ?? [], StringComparer.OrdinalIgnoreCase),
        ApplyButtonLabelsByHost = new Dictionary<string, List<string>>(loaded.ApplyButtonLabelsByHost ?? [], StringComparer.OrdinalIgnoreCase),
        NextButtonLabelsByHost = new Dictionary<string, List<string>>(loaded.NextButtonLabelsByHost ?? [], StringComparer.OrdinalIgnoreCase),
        SubmitButtonLabelsByHost = new Dictionary<string, List<string>>(loaded.SubmitButtonLabelsByHost ?? [], StringComparer.OrdinalIgnoreCase),
        DismissButtonLabelsByHost = new Dictionary<string, List<string>>(loaded.DismissButtonLabelsByHost ?? [], StringComparer.OrdinalIgnoreCase),
        LoginButtonLabelsByHost = new Dictionary<string, List<string>>(loaded.LoginButtonLabelsByHost ?? [], StringComparer.OrdinalIgnoreCase),
        GlobalLoginButtonLabels = new HashSet<string>(loaded.GlobalLoginButtonLabels ?? [], StringComparer.OrdinalIgnoreCase),
        LoginUrlsByHost = new Dictionary<string, string>(loaded.LoginUrlsByHost ?? [], StringComparer.OrdinalIgnoreCase),
        NoPreApplyLoginHosts = new HashSet<string>(loaded.NoPreApplyLoginHosts ?? [], StringComparer.OrdinalIgnoreCase),
        RegisteredAccountEmailsByHost = new Dictionary<string, string>(loaded.RegisteredAccountEmailsByHost ?? [], StringComparer.OrdinalIgnoreCase),
        ConfirmationPhrasesByHost = new Dictionary<string, List<string>>(loaded.ConfirmationPhrasesByHost ?? [], StringComparer.OrdinalIgnoreCase),
        QuestionAnswers = new Dictionary<string, string>(loaded.QuestionAnswers ?? [], StringComparer.OrdinalIgnoreCase)
    };

    private static void MergeInto(LearnedLogicData source, LearnedLogicData target)
    {
        foreach (var domain in source.SkippedDomains)
        {
            target.SkippedDomains.Add(domain);
        }

        MergeListMap(source.ApplyButtonLabelsByHost, target.ApplyButtonLabelsByHost);
        MergeListMap(source.NextButtonLabelsByHost, target.NextButtonLabelsByHost);
        MergeListMap(source.SubmitButtonLabelsByHost, target.SubmitButtonLabelsByHost);
        MergeListMap(source.DismissButtonLabelsByHost, target.DismissButtonLabelsByHost);
        MergeListMap(source.LoginButtonLabelsByHost, target.LoginButtonLabelsByHost);
        MergeListMap(source.ConfirmationPhrasesByHost, target.ConfirmationPhrasesByHost);

        foreach (var label in source.GlobalLoginButtonLabels)
        {
            target.GlobalLoginButtonLabels.Add(label);
        }
        foreach (var (host, loginUrl) in source.LoginUrlsByHost)
        {
            target.LoginUrlsByHost.TryAdd(host, loginUrl);
        }
        foreach (var host in source.NoPreApplyLoginHosts)
        {
            target.NoPreApplyLoginHosts.Add(host);
        }
        foreach (var (host, email) in source.RegisteredAccountEmailsByHost)
        {
            if (!string.IsNullOrWhiteSpace(email))
            {
                target.RegisteredAccountEmailsByHost.TryAdd(host, email);
            }
        }

        foreach (var (k, v) in source.QuestionAnswers)
        {
            target.QuestionAnswers.TryAdd(k, v);
        }
    }

    private static void MergeListMap(Dictionary<string, List<string>> source, Dictionary<string, List<string>> target)
    {
        foreach (var (host, labels) in source)
        {
            if (!target.TryGetValue(host, out var existing))
            {
                existing = [];
                target[host] = existing;
            }
            foreach (var label in labels)
            {
                if (!existing.Contains(label, StringComparer.OrdinalIgnoreCase))
                {
                    existing.Add(label);
                }
            }
        }
    }

    private static Dictionary<string, List<string>> GetButtonMap(LearnedLogicData target, LearnedActionKind kind) =>
        kind switch
        {
            LearnedActionKind.Apply => target.ApplyButtonLabelsByHost,
            LearnedActionKind.Next => target.NextButtonLabelsByHost,
            LearnedActionKind.Submit => target.SubmitButtonLabelsByHost,
            LearnedActionKind.Dismiss => target.DismissButtonLabelsByHost,
            LearnedActionKind.Login => target.LoginButtonLabelsByHost,
            _ => target.NextButtonLabelsByHost
        };

    private static string NormalizeKey(string question) =>
        Regex.Replace(question ?? "", @"[^\p{L}\p{N}]+", " ").Trim().ToLowerInvariant();
}

public static class InteractiveBlockerResolver
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task WritePendingQuestionsAsync(
        string projectRoot,
        string runnerName,
        string jobTitle,
        string jobUrl,
        IReadOnlyList<string> questions)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return;
        }

        var pendingPath = Path.Combine(projectRoot, "pending-questions.json");
        var payload = new
        {
            runner = runnerName,
            jobTitle,
            jobUrl,
            timestamp = DateTimeOffset.UtcNow,
            unansweredQuestions = questions
        };
        await File.WriteAllTextAsync(pendingPath, JsonSerializer.Serialize(payload, JsonOptions));
    }

    public static void ClearPendingQuestions(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return;
        }

        var pendingPath = Path.Combine(projectRoot, "pending-questions.json");
        if (File.Exists(pendingPath))
        {
            try
            {
                File.Delete(pendingPath);
            }
            catch (IOException)
            {
            }
        }
    }

    public static async Task<List<ILocator>> FindLearnedButtonsAsync(
        IPage page,
        LearnedLogicStore? store,
        LearnedActionKind kind,
        IFrame? secondaryFrame = null)
    {
        var results = new List<ILocator>();
        if (store is null || page.IsClosed)
        {
            return results;
        }

        var frames = new List<IFrame>();
        if (secondaryFrame is not null && !secondaryFrame.IsDetached && secondaryFrame != page.MainFrame)
        {
            frames.Add(secondaryFrame);
        }
        frames.Add(page.MainFrame);

        var labels = store.GetLearnedButtons(page.Url, kind);
        foreach (var label in labels)
        {
            foreach (var frame in frames)
            {
                try
                {
                    var buttonMatches = frame.GetByRole(AriaRole.Button, new() { Name = label, Exact = true });
                    for (var i = 0; i < await buttonMatches.CountAsync(); i++)
                    {
                        var candidate = buttonMatches.Nth(i);
                        if (await candidate.IsVisibleAsync() && !await candidate.IsDisabledAsync())
                        {
                            results.Add(candidate);
                        }
                    }

                    if (kind == LearnedActionKind.Apply)
                    {
                        var linkMatches = frame.GetByRole(AriaRole.Link, new() { Name = label, Exact = true });
                        for (var i = 0; i < await linkMatches.CountAsync(); i++)
                        {
                            var candidate = linkMatches.Nth(i);
                            if (await candidate.IsVisibleAsync())
                            {
                                results.Add(candidate);
                            }
                        }
                    }
                }
                catch (PlaywrightException)
                {
                }
            }
        }

        return results;
    }

    public static async Task<bool> TryDismissLearnedPopupsAsync(IPage page, LearnedLogicStore? store)
    {
        var dismissButtons = await FindLearnedButtonsAsync(page, store, LearnedActionKind.Dismiss);
        if (dismissButtons.Count != 1)
        {
            return false;
        }

        try
        {
            await dismissButtons[0].ClickAsync();
            Console.WriteLine("  Dismissed popup using learned rule for this site.");
            return true;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    public static async Task<(string? Answer, PersonalProfile? UpdatedProfile)> AskAndLearnQuestionAsync(
        string question,
        string fieldType,
        IReadOnlyList<string> availableChoices,
        string jobTitle,
        string jobUrl,
        string runnerName,
        string? personalProfilePath,
        PersonalProfile? currentProfile,
        LearnedLogicStore? learnedLogic,
        CancellationToken cancellationToken)
    {
        var projectRoot = string.IsNullOrWhiteSpace(personalProfilePath)
            ? ""
            : Path.GetDirectoryName(personalProfilePath) ?? "";

        await WritePendingQuestionsAsync(projectRoot, runnerName, jobTitle, jobUrl, [question]);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Console.WriteLine();
            Console.WriteLine("===============================================================");
            Console.WriteLine($"[QUESTION NEEDED - {runnerName}] {jobTitle}");
            Console.WriteLine($"  Field ({fieldType}): {question}");
            if (availableChoices.Count > 0)
            {
                Console.WriteLine("  Available choices:");
                for (var i = 0; i < availableChoices.Count; i++)
                {
                    Console.WriteLine($"    [{i + 1}] {availableChoices[i]}");
                }
            }
            Console.WriteLine("  No timeout — waiting for your reply whenever you're ready.");
            Console.WriteLine("  Type your answer (or choice number) to fill & save it to personal.md so we never ask again.");
            Console.WriteLine("  Or type: [R] reload personal.md | [M] handle manually in browser | [S] skip field");
            Console.WriteLine("===============================================================");
            Console.Write("Your answer: ");

            var readResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
            if (readResult.TimedOut || readResult.EndOfStream || readResult.Value is null)
            {
                return (null, currentProfile);
            }

            var trimmed = readResult.Value.Trim();
            if (trimmed.Length == 0 || trimmed.Equals("M", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("  Leaving this field for manual browser input.");
                return (null, currentProfile);
            }
            if (trimmed.Equals("S", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("  Skipping this field.");
                return (null, currentProfile);
            }
            if (trimmed.Equals("R", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(personalProfilePath))
                {
                    var reloaded = await PersonalProfile.LoadAsync(personalProfilePath);
                    var found = reloaded?.AnswerForQuestion(question);
                    if (!string.IsNullOrWhiteSpace(found))
                    {
                        Console.WriteLine($"  Loaded answer from updated personal.md: {found}");
                        ClearPendingQuestions(projectRoot);
                        return (found, reloaded);
                    }
                    Console.WriteLine("  Reloaded personal.md, but no matching answer was found yet.");
                    currentProfile = reloaded ?? currentProfile;
                }
                continue;
            }

            string resolvedAnswer = trimmed;
            if (availableChoices.Count > 0 &&
                int.TryParse(trimmed, out var choiceNumber) &&
                choiceNumber >= 1 &&
                choiceNumber <= availableChoices.Count)
            {
                resolvedAnswer = availableChoices[choiceNumber - 1];
            }

            if (learnedLogic is not null)
            {
                await learnedLogic.SaveQuestionAnswerAsync(question, resolvedAnswer);
            }

            var updatedProfile = currentProfile;
            if (!string.IsNullOrWhiteSpace(personalProfilePath))
            {
                updatedProfile = await PersonalProfile.SaveAnswerAsync(personalProfilePath, question, resolvedAnswer);
                Console.WriteLine($"  Saved to personal.md & learned logic so future runs answer automatically: \"{resolvedAnswer}\"");
            }
            else
            {
                Console.WriteLine($"  Saved to learned logic: \"{resolvedAnswer}\"");
            }

            ClearPendingQuestions(projectRoot);
            return (resolvedAnswer, updatedProfile);
        }
    }

    public static async Task<BlockerResolution> AskAndLearnActionAsync(
        IPage page,
        string runnerName,
        string jobTitle,
        string blockerReason,
        LearnedActionKind defaultActionKind,
        LearnedLogicStore? learnedLogic,
        CancellationToken cancellationToken,
        bool autoClickSaveAndContinue = true,
        IFrame? secondaryFrame = null)
    {
        var host = LearnedLogicStore.ExtractHost(page.IsClosed ? null : page.Url);
        var controls = await DiscoverVisibleClickableControlsAsync(page, secondaryFrame);

        if (autoClickSaveAndContinue)
        {
            var saveAndContinue = controls.FirstOrDefault(c =>
                Regex.IsMatch(c.Label, @"^\s*save\s*(?:&|and)\s*continue\s*$", RegexOptions.IgnoreCase));
            if (saveAndContinue is not null)
            {
                Console.WriteLine($"  Auto-selecting '{saveAndContinue.Label}' (Save and Continue rule)...");
                try
                {
                    await NoTimeoutPlaywright.SafeScrollIntoViewAsync(saveAndContinue.Locator);
                    await saveAndContinue.Locator.ClickAsync(new LocatorClickOptions { Timeout = 4000 });
                    return new BlockerResolution(BlockerResolutionKind.ClickedLearnedButton, saveAndContinue.Label, host);
                }
                catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
                {
                    try
                    {
                        await saveAndContinue.Locator.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 4000 });
                        return new BlockerResolution(BlockerResolutionKind.ClickedLearnedButton, saveAndContinue.Label, host);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Console.WriteLine();
            Console.WriteLine("===============================================================");
            Console.WriteLine($"[GUIDANCE NEEDED - {runnerName}] {jobTitle}");
            Console.WriteLine($"  Page: {(page.IsClosed ? "(closed)" : page.Url)}");
            Console.WriteLine($"  Reason: {blockerReason}");
            if (controls.Count > 0)
            {
                Console.WriteLine("  Visible buttons/links I can click and remember for this site:");
                for (var i = 0; i < controls.Count; i++)
                {
                    Console.WriteLine($"    [{i + 1}] ({controls[i].Role}) {controls[i].Label}");
                }
            }
            else
            {
                Console.WriteLine("  No obvious clickable buttons were detected on this page.");
            }
            Console.WriteLine("  No timeout — waiting for your guidance whenever you're ready.");
            Console.WriteLine($"  Enter a number [1-{controls.Count}] to click & remember as '{defaultActionKind}' for {host},");
            Console.WriteLine("  or prefix with role: N:<num> (Next), U:<num> (Submit), P:<num> (Apply), X:<num> (Dismiss popup).");
            Console.WriteLine("  Or type: [M] I handled it in browser (re-check) | [A] already submitted | [R] reload personal.md | [S] skip job | [D] always skip this domain");
            Console.WriteLine("===============================================================");
            Console.Write("Your choice: ");

            var rawResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
            if (rawResult.TimedOut || rawResult.EndOfStream || rawResult.Value is null)
            {
                return new BlockerResolution(BlockerResolutionKind.SkipListing, Host: host);
            }

            var input = rawResult.Value.Trim();
            if (input.Equals("M", StringComparison.OrdinalIgnoreCase) || input.Length == 0)
            {
                return new BlockerResolution(BlockerResolutionKind.ManualHandled, Host: host);
            }
            if (input.Equals("A", StringComparison.OrdinalIgnoreCase))
            {
                await OfferToLearnConfirmationPhraseAsync(page, learnedLogic, cancellationToken);
                return new BlockerResolution(BlockerResolutionKind.AlreadySubmitted, Host: host);
            }
            if (input.Equals("R", StringComparison.OrdinalIgnoreCase))
            {
                return new BlockerResolution(BlockerResolutionKind.ReloadProfile, Host: host);
            }
            if (input.Equals("S", StringComparison.OrdinalIgnoreCase))
            {
                return new BlockerResolution(BlockerResolutionKind.SkipListing, Host: host);
            }
            if (input.Equals("D", StringComparison.OrdinalIgnoreCase))
            {
                if (learnedLogic is not null && host != "unknown")
                {
                    await learnedLogic.AddSkippedDomainAsync(page.Url);
                    Console.WriteLine($"  Remembered: future jobs on '{host}' will be skipped automatically.");
                }
                return new BlockerResolution(BlockerResolutionKind.SkipDomain, Host: host);
            }

            var actionKind = defaultActionKind;
            var numberText = input;
            if (input.Length > 2 && input[1] == ':')
            {
                actionKind = char.ToUpperInvariant(input[0]) switch
                {
                    'P' => LearnedActionKind.Apply,
                    'N' => LearnedActionKind.Next,
                    'U' => LearnedActionKind.Submit,
                    'X' => LearnedActionKind.Dismiss,
                    _ => defaultActionKind
                };
                numberText = input[2..].Trim();
            }

            if (int.TryParse(numberText, out var selectedIndex) &&
                selectedIndex >= 1 &&
                selectedIndex <= controls.Count)
            {
                var chosen = controls[selectedIndex - 1];
                try
                {
                    await NoTimeoutPlaywright.SafeScrollIntoViewAsync(chosen.Locator);
                    await chosen.Locator.ClickAsync(new LocatorClickOptions { Timeout = 5000 });
                }
                catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
                {
                    Console.WriteLine($"  Clicking '{chosen.Label}' failed ({ex.Message}); trying forced click...");
                    try
                    {
                        await chosen.Locator.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 5000 });
                    }
                    catch (Exception forcedEx) when (forcedEx is PlaywrightException or TimeoutException)
                    {
                        Console.WriteLine($"  Forced click also failed: {forcedEx.Message}. Complete it in the browser and type M.");
                        continue;
                    }
                }

                if (learnedLogic is not null && host != "unknown")
                {
                    await learnedLogic.AddButtonLabelAsync(page.Url, actionKind, chosen.Label);
                    Console.WriteLine($"  Learned: on '{host}', '{chosen.Label}' is a '{actionKind}' control. Future runs will use it automatically.");
                }

                return new BlockerResolution(BlockerResolutionKind.ClickedLearnedButton, chosen.Label, host);
            }

            Console.WriteLine("  Unrecognized input. Enter a listed number, or M / A / R / S / D.");
        }
    }

    public static async Task<bool?> AskAndLearnConfirmationAsync(
        IPage page,
        string runnerName,
        string jobTitle,
        LearnedLogicStore? learnedLogic,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Console.WriteLine();
            Console.WriteLine("===============================================================");
            Console.WriteLine($"[CONFIRMATION CHECK - {runnerName}] {jobTitle}");
            Console.WriteLine("  I could not automatically confirm whether this application was submitted.");
            Console.WriteLine("  No timeout — waiting for your reply whenever you're ready.");
            Console.WriteLine("  [Y] Yes, it was submitted (record as applied & learn confirmation phrase)");
            Console.WriteLine("  [N] No, not submitted (leave unrecorded)");
            Console.WriteLine("  [R] Re-check the browser page");
            Console.WriteLine("===============================================================");
            Console.Write("Submitted? [Y/N/R]: ");

            var inputResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
            if (inputResult.TimedOut || inputResult.EndOfStream || inputResult.Value is null)
            {
                return false;
            }
            var input = inputResult.Value.Trim();
            if (input.Equals("N", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (input.Equals("Y", StringComparison.OrdinalIgnoreCase))
            {
                await OfferToLearnConfirmationPhraseAsync(page, learnedLogic, cancellationToken);
                return true;
            }
            if (input.Equals("R", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }
    }

    public static async Task<ErrorRecoveryAction> AskOnErrorAsync(
        IPage? page,
        string runnerName,
        string jobTitle,
        Exception ex,
        LearnedLogicStore? learnedLogic,
        CancellationToken cancellationToken)
    {
        var url = page is not null && !page.IsClosed ? page.Url : null;
        var host = LearnedLogicStore.ExtractHost(url);

        Console.Error.WriteLine();
        Console.Error.WriteLine("===============================================================");
        Console.Error.WriteLine($"[RUNNER BLOCKER / ERROR - {runnerName}] {jobTitle}");
        if (!string.IsNullOrWhiteSpace(url))
        {
            Console.Error.WriteLine($"  Page: {url}");
        }
        Console.Error.WriteLine($"  Error: {ex.GetType().Name}: {ex.Message}");
        Console.Error.WriteLine(ex.ToString());
        Console.Error.WriteLine("===============================================================");

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Console.WriteLine("Browser is staying open with no timeout. How would you like to proceed?");
            Console.WriteLine("  [R] Retry this listing (after fixing anything in the browser)");
            Console.WriteLine("  [A] Mark this listing as applied and continue");
            Console.WriteLine("  [S] Skip this listing and continue");
            if (host != "unknown")
            {
                Console.WriteLine($"  [D] Always skip domain '{host}' in future runs and continue");
            }
            Console.WriteLine("  [Q] Quit runner cleanly");
            Console.Write("Your choice: ");

            var choiceResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
            if (choiceResult.TimedOut)
            {
                return ErrorRecoveryAction.SkipListing;
            }
            var choice = choiceResult.Value?.Trim();
            if (choice is null || choice.Equals("Q", StringComparison.OrdinalIgnoreCase))
            {
                return ErrorRecoveryAction.Quit;
            }
            if (choice.Equals("R", StringComparison.OrdinalIgnoreCase))
            {
                return ErrorRecoveryAction.Retry;
            }
            if (choice.Equals("A", StringComparison.OrdinalIgnoreCase))
            {
                return ErrorRecoveryAction.MarkApplied;
            }
            if (choice.Equals("S", StringComparison.OrdinalIgnoreCase))
            {
                return ErrorRecoveryAction.SkipListing;
            }
            if (choice.Equals("D", StringComparison.OrdinalIgnoreCase) && host != "unknown")
            {
                if (learnedLogic is not null)
                {
                    await learnedLogic.AddSkippedDomainAsync(url);
                    Console.WriteLine($"  Remembered: future jobs on '{host}' will be skipped automatically.");
                }
                return ErrorRecoveryAction.SkipDomain;
            }
        }
    }

    private static async Task OfferToLearnConfirmationPhraseAsync(
        IPage page,
        LearnedLogicStore? learnedLogic,
        CancellationToken cancellationToken)
    {
        if (learnedLogic is null || page.IsClosed)
        {
            return;
        }

        var host = LearnedLogicStore.ExtractHost(page.Url);
        if (host == "unknown")
        {
            return;
        }

        var bodyText = await NoTimeoutPlaywright.SafeGetBodyTextAsync(page);
        var candidateLines = bodyText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Regex.Replace(line, @"\s+", " ").Trim())
            .Where(line => line.Length is >= 8 and <= 120)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();

        if (candidateLines.Count == 0)
        {
            return;
        }

        Console.WriteLine($"  To auto-detect submission next time on '{host}', pick a confirmation phrase from this page (or press Enter to skip):");
        for (var i = 0; i < candidateLines.Count; i++)
        {
            Console.WriteLine($"    [{i + 1}] {candidateLines[i]}");
        }
        Console.Write("  Phrase number or custom text (Enter to skip): ");
        var replyResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
        var reply = replyResult.TimedOut ? null : replyResult.Value?.Trim();
        if (string.IsNullOrWhiteSpace(reply))
        {
            return;
        }

        var phrase = int.TryParse(reply, out var idx) && idx >= 1 && idx <= candidateLines.Count
            ? candidateLines[idx - 1]
            : reply;
        await learnedLogic.AddConfirmationPhraseAsync(page.Url, phrase);
        Console.WriteLine($"  Learned confirmation phrase for '{host}': \"{phrase}\"");
    }

    private sealed record VisibleControl(string Role, string Label, ILocator Locator);

    public static async Task<bool> TryOpenLearnedLoginAsync(
        IPage page,
        LearnedLogicStore? learnedLogic,
        IFrame? secondaryFrame = null,
        CancellationToken cancellationToken = default)
    {
        if (learnedLogic is null || page.IsClosed)
        {
            return false;
        }

        var host = LearnedLogicStore.ExtractHost(page.Url);
        var learnedLabels = learnedLogic.GetLearnedLoginButtons(page.Url);
        if (learnedLabels.Count > 0)
        {
            var controls = await DiscoverVisibleClickableControlsAcrossFramesAsync(page, secondaryFrame);
            foreach (var learnedLabel in learnedLabels)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var match = controls.FirstOrDefault(c => c.Label.Equals(learnedLabel, StringComparison.OrdinalIgnoreCase))
                    ?? controls.FirstOrDefault(c => c.Label.Contains(learnedLabel, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    Console.WriteLine($"  Using learned login control '{match.Label}' for {host}...");
                    if (await TryClickLocatorSafelyAsync(match.Locator))
                    {
                        await page.WaitForTimeoutAsync(1200);
                        return true;
                    }
                }
            }
        }

        var learnedUrl = learnedLogic.GetLearnedLoginUrl(page.Url);
        if (!string.IsNullOrWhiteSpace(learnedUrl) &&
            !page.Url.Equals(learnedUrl, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"  Opening learned login URL for {host}: {learnedUrl}");
            try
            {
                await page.GotoAsync(learnedUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                await page.WaitForTimeoutAsync(1200);
                return true;
            }
            catch (PlaywrightException)
            {
            }
        }

        return false;
    }

    public static async Task<LoginResolutionOutcome> PromptAndLearnLoginLocationAsync(
        IPage page,
        string runnerName,
        string jobDisplayName,
        LearnedLogicStore? learnedLogic,
        bool allowNoPreApplyOption,
        IFrame? secondaryFrame = null,
        CancellationToken cancellationToken = default)
    {
        if (page.IsClosed)
        {
            return LoginResolutionOutcome.Skip;
        }

        var urlBeforePrompt = page.Url;
        var host = LearnedLogicStore.ExtractHost(urlBeforePrompt);
        var controls = await DiscoverVisibleClickableControlsAcrossFramesAsync(page, secondaryFrame);

        Console.Write("\a");
        Console.WriteLine();
        Console.WriteLine("===============================================================");
        Console.WriteLine($"[WHERE TO LOG IN?] ({runnerName}) {jobDisplayName}");
        Console.WriteLine($"Host: {host}");
        Console.WriteLine("Could not automatically figure out where to log in on this page.");
        if (controls.Count > 0)
        {
            Console.WriteLine("Visible links/buttons on this page:");
            for (var i = 0; i < controls.Count; i++)
            {
                Console.WriteLine($"  [{i + 1}] ({controls[i].Role}) {controls[i].Label}");
            }
        }
        Console.WriteLine("Tell me where to log in so I remember it for next time (auto-skips after 30 minutes):");
        if (controls.Count > 0)
        {
            Console.WriteLine($"  - Enter a number [1-{controls.Count}] to click that button/link and remember it");
        }
        Console.WriteLine("  - Type the button/link text to find, click, and remember it");
        Console.WriteLine($"  - Paste a login URL (https://...) to open and remember for {host}");
        Console.WriteLine("  - Or click the login button / sign in yourself in the browser, then press Enter (I'll remember the login URL if you navigated)");
        if (allowNoPreApplyOption)
        {
            Console.WriteLine($"  - Type N if {host} only logs in AFTER clicking Apply (remembered for next time)");
        }
        Console.WriteLine("  - Type S to skip this job");
        Console.WriteLine("===============================================================");
        Console.Write("Login location / choice: ");

        var replyResult = await ConsolePromptTimeout.ReadLineAsync(cancellationToken: cancellationToken);
        if (replyResult.TimedOut)
        {
            return LoginResolutionOutcome.TimedOut;
        }
        if (replyResult.EndOfStream)
        {
            return LoginResolutionOutcome.Skip;
        }

        var reply = (replyResult.Value ?? "").Trim();
        if (reply.Equals("S", StringComparison.OrdinalIgnoreCase))
        {
            return LoginResolutionOutcome.Skip;
        }

        if (allowNoPreApplyOption && reply.Equals("N", StringComparison.OrdinalIgnoreCase))
        {
            if (learnedLogic is not null)
            {
                await learnedLogic.AddNoPreApplyLoginHostAsync(urlBeforePrompt);
                Console.WriteLine($"  Remembered: {host} logs in after clicking Apply.");
            }
            return LoginResolutionOutcome.NoPreApplyLogin;
        }

        if (string.IsNullOrWhiteSpace(reply))
        {
            // User interacted directly in the browser. If they navigated to a dedicated login URL on this host, remember it.
            if (!page.IsClosed &&
                learnedLogic is not null &&
                !page.Url.Equals(urlBeforePrompt, StringComparison.OrdinalIgnoreCase) &&
                Regex.IsMatch(page.Url, @"(?:login|signin|sign-in|log-in|auth|account|candidate)", RegexOptions.IgnoreCase))
            {
                await learnedLogic.SaveLoginUrlAsync(urlBeforePrompt, page.Url);
                Console.WriteLine($"  Learned login URL for {host}: {page.Url}");
            }
            return LoginResolutionOutcome.UserHandledInBrowser;
        }

        if (Uri.TryCreate(reply, UriKind.Absolute, out var explicitUri) &&
            (explicitUri.Scheme == Uri.UriSchemeHttp || explicitUri.Scheme == Uri.UriSchemeHttps))
        {
            if (learnedLogic is not null)
            {
                await learnedLogic.SaveLoginUrlAsync(urlBeforePrompt, reply);
                Console.WriteLine($"  Saved login URL for {host}: {reply}");
            }
            try
            {
                await page.GotoAsync(reply, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                await page.WaitForTimeoutAsync(1200);
                return LoginResolutionOutcome.OpenedLogin;
            }
            catch (PlaywrightException ex)
            {
                Console.WriteLine($"  Could not navigate to '{reply}': {ex.Message}");
                return LoginResolutionOutcome.UserHandledInBrowser;
            }
        }

        VisibleControl? chosen = null;
        if (int.TryParse(reply, out var index) && index >= 1 && index <= controls.Count)
        {
            chosen = controls[index - 1];
        }
        else
        {
            // Refresh controls in case the page updated, then match by exact or partial label text.
            controls = await DiscoverVisibleClickableControlsAcrossFramesAsync(page, secondaryFrame);
            chosen = controls.FirstOrDefault(c => c.Label.Equals(reply, StringComparison.OrdinalIgnoreCase))
                ?? controls.FirstOrDefault(c => c.Label.Contains(reply, StringComparison.OrdinalIgnoreCase));
        }

        var labelToRemember = chosen?.Label ?? reply;
        if (learnedLogic is not null && !string.IsNullOrWhiteSpace(labelToRemember))
        {
            await learnedLogic.AddLoginButtonLabelAsync(urlBeforePrompt, labelToRemember);
            Console.WriteLine($"  Learned login control '{labelToRemember}' for {host} (and future portals).");
        }

        if (chosen is not null)
        {
            Console.WriteLine($"  Clicking '{chosen.Label}'...");
            await TryClickLocatorSafelyAsync(chosen.Locator);
            await page.WaitForTimeoutAsync(1200);
            return LoginResolutionOutcome.OpenedLogin;
        }

        Console.WriteLine($"  Could not find a visible control matching '{reply}' right now, but saved it for next time.");
        return LoginResolutionOutcome.UserHandledInBrowser;
    }

    private static async Task<bool> TryClickLocatorSafelyAsync(ILocator locator)
    {
        try
        {
            await NoTimeoutPlaywright.SafeScrollIntoViewAsync(locator);
            await locator.ClickAsync(new LocatorClickOptions { Timeout = 4000 });
            return true;
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
        }

        try
        {
            await locator.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 4000 });
            return true;
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            return false;
        }
    }

    private static async Task<List<VisibleControl>> DiscoverVisibleClickableControlsAcrossFramesAsync(IPage page, IFrame? secondaryFrame)
    {
        var results = new List<VisibleControl>();
        if (page.IsClosed)
        {
            return results;
        }

        var frames = new List<IFrame>();
        if (secondaryFrame is not null && !secondaryFrame.IsDetached && secondaryFrame != page.MainFrame)
        {
            frames.Add(secondaryFrame);
        }
        frames.Add(page.MainFrame);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var frame in frames)
        {
            try
            {
                var elements = frame.Locator("button, input[type='submit'], input[type='button'], a[href], [role='button']");
                var count = Math.Min(await elements.CountAsync(), 140);
                for (var i = 0; i < count && results.Count < 25; i++)
                {
                    var el = elements.Nth(i);
                    if (!await el.IsVisibleAsync())
                    {
                        continue;
                    }

                    var label = await el.EvaluateAsync<string>(
                        "node => (node.innerText || node.value || node.getAttribute('aria-label') || node.getAttribute('title') || '').replace(/\\s+/g, ' ').trim()");
                    if (string.IsNullOrWhiteSpace(label) || label.Length > 80)
                    {
                        continue;
                    }

                    var tag = await el.EvaluateAsync<string>("node => node.tagName.toLowerCase()");
                    var role = tag == "a" ? "link" : "button";
                    if (seen.Add($"{role}:{label}"))
                    {
                        results.Add(new VisibleControl(role, label, el));
                    }
                }
            }
            catch (PlaywrightException)
            {
            }
        }

        return results;
    }

    private static async Task<List<VisibleControl>> DiscoverVisibleClickableControlsAsync(IPage page, IFrame? secondaryFrame = null)
    {
        var results = new List<VisibleControl>();
        if (page.IsClosed)
        {
            return results;
        }

        var frames = new List<IFrame>();
        if (secondaryFrame is not null && !secondaryFrame.IsDetached && secondaryFrame != page.MainFrame)
        {
            frames.Add(secondaryFrame);
        }
        else
        {
            var autoContentFrame = page.Frames.FirstOrDefault(f =>
                f != page.MainFrame &&
                !f.IsDetached &&
                (f.Name.Contains("icims", StringComparison.OrdinalIgnoreCase) ||
                 f.Url.Contains("icims.com", StringComparison.OrdinalIgnoreCase)));
            if (autoContentFrame is not null)
            {
                frames.Add(autoContentFrame);
            }
        }
        frames.Add(page.MainFrame);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var frame in frames)
        {
            try
            {
                var elements = frame.Locator("button, input[type='submit'], input[type='button'], a[href], [role='button']");
                var count = Math.Min(await elements.CountAsync(), 120);
                for (var i = 0; i < count && results.Count < 25; i++)
                {
                    var el = elements.Nth(i);
                    if (!await el.IsVisibleAsync())
                    {
                        continue;
                    }

                    var isSkipOrOffscreen = await el.EvaluateAsync<bool>(
                        """
                        node => {
                            const rect = node.getBoundingClientRect();
                            if (rect.width <= 2 || rect.height <= 2) return true;
                            if (rect.right <= 0 || rect.bottom <= 0) return true;
                            const id = (node.id || '').toLowerCase();
                            const cls = typeof node.className === 'string' ? node.className.toLowerCase() : '';
                            if (id.includes('skiplink') || cls.includes('sr-only') || cls.includes('visually-hidden')) return true;
                            const label = (node.innerText || node.value || node.getAttribute('aria-label') || '').replace(/\s+/g, ' ').trim();
                            return /^skip\s+(?:branding|to\s+main\s+content|navigation)$/i.test(label);
                        }
                        """);
                    if (isSkipOrOffscreen)
                    {
                        continue;
                    }

                    var label = await el.EvaluateAsync<string>(
                        "node => (node.innerText || node.value || node.getAttribute('aria-label') || '').replace(/\\s+/g, ' ').trim()");
                    if (string.IsNullOrWhiteSpace(label) || label.Length > 80)
                    {
                        continue;
                    }

                    var tag = await el.EvaluateAsync<string>("node => node.tagName.toLowerCase()");
                    var role = tag == "a" ? "link" : "button";
                    if (seen.Add($"{role}:{label}"))
                    {
                        results.Add(new VisibleControl(role, label, el));
                    }
                }
            }
            catch (PlaywrightException)
            {
            }
        }

        return results;
    }
}

public sealed record SearchEngineResult(
    string Href,
    string Title,
    string Snippet,
    string Cite,
    bool IsSearchEngineRedirect);

public static class SearchEngineFallbackHelper
{
    private static readonly HttpClient SharedHttpClient = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static bool _serperFreeTierPlainQueryOnly;

    public static string? GetSerperApiKey()
    {
        var key = Environment.GetEnvironmentVariable("SERPER_API_KEY")?.Trim();
        if (string.IsNullOrWhiteSpace(key) ||
            key.StartsWith("replace-with-", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return key;
    }

    public static bool HasSerperApiKey => !string.IsNullOrWhiteSpace(GetSerperApiKey());

    public static string ToSerperFreeTierQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return "";
        }

        // Serper free accounts reject `site:`, `inurl:`, and quoted `"..."` operators,
        // while plain queries like `myworkdayjobs Software Engineer Remote` or
        // `boards greenhouse Software Engineer Remote` succeed and return real ATS URLs.
        var rewritten = Regex.Replace(query, @"\b(?:site|inurl|intitle):", "", RegexOptions.IgnoreCase);
        rewritten = Regex.Replace(rewritten, @"\.(?:com|io|org|net|co)\b", "", RegexOptions.IgnoreCase);
        rewritten = rewritten.Replace(".", " ").Replace("\"", " ");
        return Regex.Replace(rewritten, @"\s+", " ").Trim();
    }

    public static async Task<(List<SearchEngineResult> Results, int RawOrganicCount, string ActiveTbs)> SearchViaSerperAsync(
        string query,
        string? requiredDomain,
        string tbs = "qdr:d14",
        int page = 1,
        int num = 10,
        CancellationToken cancellationToken = default)
    {
        var apiKey = GetSerperApiKey();
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(query))
        {
            return ([], 0, tbs);
        }

        var effectiveQuery = _serperFreeTierPlainQueryOnly ? ToSerperFreeTierQuery(query) : query;
        var (results, rawCount, rejectedPattern) = await ExecuteSerperQueryAsync(apiKey, effectiveQuery, requiredDomain, tbs, page, num, cancellationToken);
        if (rejectedPattern && !_serperFreeTierPlainQueryOnly)
        {
            _serperFreeTierPlainQueryOnly = true;
            effectiveQuery = ToSerperFreeTierQuery(query);
            Console.WriteLine($"  Serper free account blocks operator syntax; retrying with plain Google query: '{effectiveQuery}'");
            (results, rawCount, _) = await ExecuteSerperQueryAsync(apiKey, effectiveQuery, requiredDomain, tbs, page, num, cancellationToken);
        }

        if (results.Count > 0 || rawCount > 0 || page > 1 ||
            (!string.Equals(tbs, "qdr:d", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(tbs, "qdr:d14", StringComparison.OrdinalIgnoreCase)))
        {
            return (results, rawCount, tbs);
        }

        var fallbackTbs = string.Equals(tbs, "qdr:d14", StringComparison.OrdinalIgnoreCase) ? "qdr:m" : "qdr:w";
        var fallbackLabel = fallbackTbs == "qdr:m" ? "Past month (qdr:m)" : "Past week (qdr:w)";
        Console.WriteLine($"Serper Google Search ({tbs}) returned 0 results for '{effectiveQuery}'; trying {fallbackLabel}...");
        var (fallbackResults, fallbackRawCount, _) = await ExecuteSerperQueryAsync(apiKey, effectiveQuery, requiredDomain, fallbackTbs, page, num, cancellationToken);
        return (fallbackResults, fallbackRawCount, fallbackTbs);
    }

    private static async Task<(List<SearchEngineResult> Results, int RawOrganicCount, bool RejectedPattern)> ExecuteSerperQueryAsync(
        string apiKey,
        string query,
        string? requiredDomain,
        string? tbs,
        int page,
        int num,
        CancellationToken cancellationToken)
    {
        try
        {
            var payload = new Dictionary<string, object>
            {
                ["q"] = query,
                ["num"] = Math.Clamp(num, 10, 100),
                ["page"] = Math.Max(1, page),
                ["gl"] = "us",
                ["hl"] = "en"
            };
            if (!string.IsNullOrWhiteSpace(tbs))
            {
                payload["tbs"] = tbs;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, "https://google.serper.dev/search");
            request.Headers.Add("X-API-KEY", apiKey);
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var response = await SharedHttpClient.SendAsync(request, cancellationToken);
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var isPatternError = (int)response.StatusCode == 400 &&
                                     json.Contains("Query pattern not allowed", StringComparison.OrdinalIgnoreCase);
                if (!isPatternError)
                {
                    Console.WriteLine($"Serper Google Search API returned HTTP {(int)response.StatusCode}: {json[..Math.Min(json.Length, 200)]}");
                }
                return ([], 0, isPatternError);
            }

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("organic", out var organic) ||
                organic.ValueKind != JsonValueKind.Array)
            {
                return ([], 0, false);
            }

            var rawCount = organic.GetArrayLength();
            var output = new List<SearchEngineResult>();
            foreach (var item in organic.EnumerateArray())
            {
                var link = item.TryGetProperty("link", out var l) ? (l.GetString() ?? "").Trim() : "";
                var displayedLink = item.TryGetProperty("displayedLink", out var dl) ? (dl.GetString() ?? "").Trim() : "";
                var title = item.TryGetProperty("title", out var t) ? (t.GetString() ?? "").Trim() : "";
                var snippet = item.TryGetProperty("snippet", out var s) ? (s.GetString() ?? "").Trim() : "";
                var date = item.TryGetProperty("date", out var d) ? (d.GetString() ?? "").Trim() : "";

                if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    continue;
                }

                var isRedirect = IsSearchEngineOutboundRedirect(uri);
                if (!string.IsNullOrWhiteSpace(requiredDomain))
                {
                    var hostMatches = uri.Host.Contains(requiredDomain, StringComparison.OrdinalIgnoreCase);
                    var displayMatches = displayedLink.Contains(requiredDomain, StringComparison.OrdinalIgnoreCase);
                    var titleMatches = title.Contains(requiredDomain, StringComparison.OrdinalIgnoreCase);
                    if (!hostMatches && !(isRedirect && (displayMatches || titleMatches || query.Contains($"site:{requiredDomain}", StringComparison.OrdinalIgnoreCase))))
                    {
                        continue;
                    }
                }

                var combinedSnippet = string.IsNullOrWhiteSpace(date) ? snippet : $"{date} — {snippet}";
                var citeText = !string.IsNullOrWhiteSpace(displayedLink) ? displayedLink : uri.Host;
                output.Add(new SearchEngineResult(link, title, combinedSnippet, citeText, isRedirect));
            }

            return (output, rawCount, false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Console.WriteLine($"Serper Google Search API error: {ex.Message}");
            return ([], 0, false);
        }
    }

    private static readonly Regex SearchEngineHostPattern = new(
        @"(?:^|\.)(?:google\.[a-z.]+|googleusercontent\.com|gstatic\.com|googleapis\.com|bing\.com|microsoft\.com|msn\.com|live\.com|duckduckgo\.com|duck\.com|brave\.com)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsSearchEngineHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) && SearchEngineHostPattern.IsMatch(host);

    public static bool IsSearchEngineOutboundRedirect(Uri uri)
    {
        if (!IsSearchEngineHost(uri.Host))
        {
            return false;
        }

        var path = uri.AbsolutePath;
        return (uri.Host.Contains("google.", StringComparison.OrdinalIgnoreCase) &&
                (path.Equals("/goto", StringComparison.OrdinalIgnoreCase) ||
                 path.Equals("/url", StringComparison.OrdinalIgnoreCase))) ||
               (uri.Host.Contains("bing.com", StringComparison.OrdinalIgnoreCase) &&
                path.StartsWith("/ck/a", StringComparison.OrdinalIgnoreCase)) ||
               (uri.Host.Contains("duckduckgo.com", StringComparison.OrdinalIgnoreCase) &&
                path.StartsWith("/l/", StringComparison.OrdinalIgnoreCase)) ||
               (uri.Host.Contains("brave.com", StringComparison.OrdinalIgnoreCase) &&
                path.StartsWith("/go/", StringComparison.OrdinalIgnoreCase));
    }

    public static string UnwrapSearchResultUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return "";
        }

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return trimmed;
        }

        var query = ParseQueryString(uri.Query);

        // Google /url?q=... or /url?url=...
        if (uri.Host.Contains("google.", StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.Equals("/url", StringComparison.OrdinalIgnoreCase))
        {
            if (query.TryGetValue("q", out var q) && IsHttpUrl(q))
            {
                return q;
            }
            if (query.TryGetValue("url", out var u) && IsHttpUrl(u))
            {
                return u;
            }
        }

        // DuckDuckGo /l/?uddg=...
        if (uri.Host.Contains("duckduckgo.com", StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.StartsWith("/l/", StringComparison.OrdinalIgnoreCase))
        {
            if (query.TryGetValue("uddg", out var uddg) && IsHttpUrl(uddg))
            {
                return uddg;
            }
        }

        // Bing /ck/a?...&u=a1<base64url>
        if (uri.Host.Contains("bing.com", StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.StartsWith("/ck/a", StringComparison.OrdinalIgnoreCase))
        {
            if (query.TryGetValue("u", out var encoded) && !string.IsNullOrWhiteSpace(encoded))
            {
                var payload = encoded.StartsWith("a1", StringComparison.OrdinalIgnoreCase)
                    ? encoded[2..]
                    : encoded;
                if (TryDecodeBase64Url(payload, out var decoded) && IsHttpUrl(decoded))
                {
                    return decoded;
                }
            }
        }

        return trimmed;
    }

    public static string GetActiveEngineName(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "Search";
        }
        if (url.Contains("brave.com", StringComparison.OrdinalIgnoreCase))
        {
            return "Brave Search";
        }
        if (url.Contains("bing.com", StringComparison.OrdinalIgnoreCase))
        {
            return "Bing";
        }
        if (url.Contains("duckduckgo.com", StringComparison.OrdinalIgnoreCase))
        {
            return "DuckDuckGo";
        }
        if (url.Contains("google.", StringComparison.OrdinalIgnoreCase))
        {
            return "Google";
        }
        return "Search";
    }

    public static async Task<List<SearchEngineResult>> ReadCurrentSearchPageResultsAsync(
        IPage page,
        string? requiredDomain = null)
    {
        if (page.IsClosed)
        {
            return [];
        }

        var url = page.Url ?? "";
        var isBrave = url.Contains("brave.com", StringComparison.OrdinalIgnoreCase);
        var isBing = url.Contains("bing.com", StringComparison.OrdinalIgnoreCase);
        var isDuckDuckGo = url.Contains("duckduckgo.com", StringComparison.OrdinalIgnoreCase);

        try
        {
            var waitSelector = isBrave
                ? "#results [data-type='web'] a[href], #results .snippet a[href], main [data-pos] a[href]"
                : isBing
                    ? "li.b_algo h2 a[href], li.b_algo a[href]"
                    : isDuckDuckGo
                        ? "article[data-testid='result'] a[data-testid='result-title-a'], a.result__a[href], h2 a[href]"
                        : "a[href]:has(h3), h3 a[href]";

            for (var wait = 0; wait < 12 && !page.IsClosed; wait++)
            {
                if (await page.Locator(waitSelector).CountAsync() > 0)
                {
                    break;
                }
                await page.WaitForTimeoutAsync(400);
            }

            var probes = await page.EvaluateAsync<RawSearchProbe[]>(
                """
                () => {
                    const clean = t => (t || '').replace(/\s+/g, ' ').trim();
                    const host = (window.location.hostname || '').toLowerCase();
                    const results = [];

                    if (host.includes('brave.com')) {
                        let cards = Array.from(document.querySelectorAll('#results [data-type="web"], #results .snippet[data-type="web"]'));
                        if (cards.length === 0) {
                            cards = Array.from(document.querySelectorAll('#results .snippet, main [data-pos]'));
                        }
                        for (const card of cards) {
                            if (card.closest('[data-type="ad"], .ad, header, nav, footer')) continue;
                            const links = Array.from(card.querySelectorAll('a[href]')).filter(a => {
                                const h = a.getAttribute('href') || '';
                                return h && !h.startsWith('#') && !h.startsWith('javascript:');
                            });
                            const primary =
                                links.find(a => a.matches('a.l1, a.heading-serpresult') || Boolean(a.querySelector('.title, .snippet-title'))) ||
                                links.find(a => {
                                    const h = a.href || '';
                                    return /^https?:\/\//i.test(h) && (!h.includes('search.brave.com') || h.includes('/go/'));
                                });
                            if (!primary) continue;
                            const href = primary.href || primary.getAttribute('href') || '';
                            const titleEl = card.querySelector('.title, .snippet-title') || primary;
                            const title = clean(titleEl.innerText || primary.innerText);
                            if (!href || !title) continue;
                            const cite = clean(card.querySelector('cite, .snippet-url, .netloc, .t-secondary')?.innerText || '');
                            const snippet = clean(card.innerText).slice(0, 600);
                            results.push({ href, title, snippet, cite });
                        }
                        return results;
                    }

                    if (host.includes('bing.com')) {
                        const cards = Array.from(document.querySelectorAll('li.b_algo'));
                        for (const card of cards) {
                            if (card.closest('.b_ad, [data-ad]')) continue;
                            const a = card.querySelector('h2 a[href]') || card.querySelector('a[href]');
                            if (!a) continue;
                            const href = a.href || a.getAttribute('href') || '';
                            const title = clean(a.innerText);
                            if (!href || !title) continue;
                            const cite = clean(card.querySelector('cite, .b_attribution')?.innerText || '');
                            const snippet = clean(card.innerText).slice(0, 600);
                            results.push({ href, title, snippet, cite });
                        }
                        return results;
                    }

                    if (host.includes('duckduckgo.com')) {
                        let cards = Array.from(document.querySelectorAll('article[data-testid="result"], .result:not(.result--ad)'));
                        if (cards.length === 0) {
                            cards = Array.from(document.querySelectorAll('ol.react-results--main li'));
                        }
                        for (const card of cards) {
                            if (card.closest('[data-layout="ad"], .result--ad')) continue;
                            const a = card.querySelector('a[data-testid="result-title-a"][href], h2 a[href], a.result__a[href]');
                            if (!a) continue;
                            const href = a.href || a.getAttribute('href') || '';
                            const title = clean(a.innerText);
                            if (!href || !title) continue;
                            const cite = clean(card.querySelector('a[data-testid="result-extras-url-link"], .result__url, span[class*="url" i]')?.innerText || '');
                            const snippet = clean(card.innerText).slice(0, 600);
                            results.push({ href, title, snippet, cite });
                        }
                        return results;
                    }

                    // Google organic results
                    const resultAnchors = Array.from(document.querySelectorAll('a[href]'))
                        .filter(a => {
                            if (a.closest('header, nav, footer, [role="navigation"]')) return false;
                            return Boolean(a.querySelector('h3') || a.closest('h3'));
                        });

                    const candidates = resultAnchors.length > 0
                        ? resultAnchors
                        : Array.from(document.querySelectorAll('#search a[href], #rso a[href], main a[href]'))
                            .filter(a => !a.closest('header, nav, footer, [role="navigation"]'));

                    for (const a of candidates) {
                        const rawHref = a.getAttribute('href') || a.href || '';
                        if (!rawHref || rawHref.startsWith('#') || rawHref.startsWith('javascript:')) continue;
                        const href = a.href || rawHref;
                        const h3 = a.querySelector('h3') || a.closest('h3') || a.closest('div')?.querySelector('h3');
                        const title = clean(h3 ? h3.innerText : a.innerText);
                        if (!href || !title) continue;
                        const card = a.closest('div.g, div.MjjYud, div[data-hveid]') || a.parentElement?.parentElement;
                        const snippet = clean(card ? card.innerText : title).slice(0, 600);
                        const cite = clean(card?.querySelector('cite')?.innerText || '');
                        results.push({ href, title, snippet, cite });
                    }
                    return results;
                }
                """);

            var output = new List<SearchEngineResult>();
            foreach (var probe in probes)
            {
                var unwrapped = UnwrapSearchResultUrl(probe.Href);
                if (!Uri.TryCreate(unwrapped, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    continue;
                }

                var isRedirect = IsSearchEngineOutboundRedirect(uri);
                if (IsSearchEngineHost(uri.Host) && !isRedirect)
                {
                    continue;
                }

                // On Brave/Bing/DuckDuckGo, require the unwrapped URL or displayed cite/snippet to actually match the target ATS domain.
                if (!string.IsNullOrWhiteSpace(requiredDomain) && (isBrave || isBing || isDuckDuckGo))
                {
                    var hostMatches = uri.Host.Contains(requiredDomain, StringComparison.OrdinalIgnoreCase);
                    var citeMatches = (!string.IsNullOrWhiteSpace(probe.Cite) &&
                                       probe.Cite.Contains(requiredDomain, StringComparison.OrdinalIgnoreCase)) ||
                                      (!string.IsNullOrWhiteSpace(probe.Snippet) &&
                                       probe.Snippet.Contains(requiredDomain, StringComparison.OrdinalIgnoreCase));
                    if (!hostMatches && !(isRedirect && citeMatches))
                    {
                        continue;
                    }
                }

                output.Add(new SearchEngineResult(unwrapped, probe.Title, probe.Snippet, probe.Cite, isRedirect));
            }

            return output;
        }
        catch (PlaywrightException)
        {
            return [];
        }
    }

    public static async Task<bool> OpenPrimaryOrFallbackSearchAsync(
        IPage page,
        string searchQuery,
        string? requiredDomain,
        CancellationToken cancellationToken)
    {
        if (page.IsClosed || string.IsNullOrWhiteSpace(searchQuery))
        {
            return false;
        }

        var encodedQuery = Uri.EscapeDataString(searchQuery);
        var targets = new (string Label, string Url)[]
        {
            ("Brave Search (Past month)", $"https://search.brave.com/search?q={encodedQuery}&source=web&tf=pm"),
            ("Brave Search (Past week)", $"https://search.brave.com/search?q={encodedQuery}&source=web&tf=pw"),
            ("DuckDuckGo (Past month)", $"https://duckduckgo.com/?q={encodedQuery}&df=m"),
            ("Bing (Past month)", $"https://www.bing.com/search?q={encodedQuery}&filters=ex1%3a%22ez3%22"),
            ("DuckDuckGo (Past week)", $"https://duckduckgo.com/?q={encodedQuery}&df=w"),
            ("Bing (Past week)", $"https://www.bing.com/search?q={encodedQuery}&filters=ex1%3a%22ez2%22"),
            ("Brave Search (all time)", $"https://search.brave.com/search?q={encodedQuery}&source=web"),
            ("DuckDuckGo (all time)", $"https://duckduckgo.com/?q={encodedQuery}"),
            ("Bing (all time)", $"https://www.bing.com/search?q={encodedQuery}")
        };

        for (var i = 0; i < targets.Length; i++)
        {
            var (label, targetUrl) = targets[i];
            cancellationToken.ThrowIfCancellationRequested();
            if (page.IsClosed)
            {
                return false;
            }

            Console.WriteLine(i == 0
                ? $"Opening {label}: {targetUrl}"
                : $"Trying fallback {label}: {targetUrl}");
            try
            {
                await page.GotoAsync(targetUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 0 });
                await page.WaitForTimeoutAsync(1800);
                await CookieBannerAssistant.DismissIfPresentAsync(page, maxAttempts: 2);

                var results = await ReadCurrentSearchPageResultsAsync(page, requiredDomain);
                var minExpected = label.Contains("Past 24 hours", StringComparison.OrdinalIgnoreCase) ? 3 : 1;
                if (results.Count >= minExpected)
                {
                    Console.WriteLine($"{label} returned {results.Count} matching result(s) for '{requiredDomain ?? searchQuery}'.");
                    return true;
                }
                Console.WriteLine($"  {label} returned only {results.Count} result(s) matching '{requiredDomain ?? searchQuery}'; trying next engine/window...");
            }
            catch (PlaywrightException ex)
            {
                Console.WriteLine($"  {label} failed: {ex.Message}");
            }
        }

        return false;
    }

    public static Task<bool> TryFallbackToBingOrDuckDuckGoAsync(
        IPage page,
        string searchQuery,
        string? requiredDomain,
        CancellationToken cancellationToken) =>
        OpenPrimaryOrFallbackSearchAsync(page, searchQuery, requiredDomain, cancellationToken);

    public static async Task<bool> AdvanceSearchNextPageAsync(
        IPage page,
        CancellationToken cancellationToken,
        string? requiredDomain = null)
    {
        if (page.IsClosed)
        {
            return false;
        }

        var url = page.Url ?? "";
        var isBrave = url.Contains("brave.com", StringComparison.OrdinalIgnoreCase);
        var isBing = url.Contains("bing.com", StringComparison.OrdinalIgnoreCase);
        var isDuckDuckGo = url.Contains("duckduckgo.com", StringComparison.OrdinalIgnoreCase);
        var engineName = GetActiveEngineName(url);

        try
        {
            await page.EvaluateAsync("() => window.scrollTo(0, document.body.scrollHeight)");
            await page.WaitForTimeoutAsync(800);

            var selectors = isBrave
                ? new[] { "#pagination a:has-text('Next')", "a[aria-label*='Next' i]", "a[href*='offset=']:has-text('Next')", "button:has-text('Next')", "a:has-text('Next')" }
                : isBing
                    ? new[] { "a.sb_pagN", "a[title='Next page']", "a[aria-label='Next page']", "a:has-text('Next')" }
                    : isDuckDuckGo
                        ? new[] { "button#more-results", "button:has-text('More results')", "a.result--more__btn" }
                        : new[] { "#pnnext", "a[aria-label='Next']", "a[aria-label='Next page']", "a:has-text('More results')", "a:has-text('Next')" };

            ILocator? nextControl = null;
            foreach (var selector in selectors)
            {
                var locator = page.Locator(selector);
                var count = await locator.CountAsync();
                for (var i = 0; i < count; i++)
                {
                    var item = locator.Nth(i);
                    if (await item.IsVisibleAsync() && await item.IsEnabledAsync())
                    {
                        nextControl = item;
                        break;
                    }
                }
                if (nextControl is not null)
                {
                    break;
                }
            }

            if (nextControl is null)
            {
                return false;
            }

            var previousUrl = page.Url;
            var previousCount = (await ReadCurrentSearchPageResultsAsync(page, requiredDomain)).Count;
            Console.WriteLine($"Advancing to next page of {engineName} search results...");
            await NoTimeoutPlaywright.SafeScrollIntoViewAsync(nextControl);
            await nextControl.ClickAsync();
            await page.WaitForTimeoutAsync(2000);

            if (isDuckDuckGo)
            {
                return (await ReadCurrentSearchPageResultsAsync(page, requiredDomain)).Count > previousCount;
            }

            return !string.Equals(page.Url, previousUrl, StringComparison.OrdinalIgnoreCase) ||
                   (await ReadCurrentSearchPageResultsAsync(page, requiredDomain)).Count > 0;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    public static async Task WaitForSearchRedirectSettleAsync(IPage page, CancellationToken cancellationToken)
    {
        if (page.IsClosed)
        {
            return;
        }

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(12);
        while (!page.IsClosed && DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Uri.TryCreate(page.Url, UriKind.Absolute, out var uri) &&
                (!IsSearchEngineHost(uri.Host) || !IsSearchEngineOutboundRedirect(uri)))
            {
                break;
            }

            try
            {
                var redirectLink = page.Locator("a[href^='http']:not([href*='google.com']):not([href*='bing.com']):not([href*='duckduckgo.com']):not([href*='brave.com'])");
                if (await redirectLink.CountAsync() > 0 && await redirectLink.First.IsVisibleAsync())
                {
                    await redirectLink.First.ClickAsync();
                }
            }
            catch (PlaywrightException)
            {
            }

            await page.WaitForTimeoutAsync(300);
        }
    }

    private static bool IsHttpUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return result;
        }

        var trimmed = query.TrimStart('?');
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx <= 0)
            {
                continue;
            }
            var key = Uri.UnescapeDataString(pair[..idx].Replace('+', ' '));
            var val = Uri.UnescapeDataString(pair[(idx + 1)..].Replace('+', ' '));
            result[key] = val;
        }
        return result;
    }

    private static bool TryDecodeBase64Url(string input, out string decoded)
    {
        decoded = "";
        try
        {
            var normalized = input.Replace('-', '+').Replace('_', '/');
            switch (normalized.Length % 4)
            {
                case 2: normalized += "=="; break;
                case 3: normalized += "="; break;
            }
            var bytes = Convert.FromBase64String(normalized);
            decoded = Encoding.UTF8.GetString(bytes).Trim();
            return !string.IsNullOrWhiteSpace(decoded);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private sealed class RawSearchProbe
    {
        [System.Text.Json.Serialization.JsonPropertyName("href")]
        public string Href { get; set; } = "";

        [System.Text.Json.Serialization.JsonPropertyName("title")]
        public string Title { get; set; } = "";

        [System.Text.Json.Serialization.JsonPropertyName("snippet")]
        public string Snippet { get; set; } = "";

        [System.Text.Json.Serialization.JsonPropertyName("cite")]
        public string Cite { get; set; } = "";
    }
}
