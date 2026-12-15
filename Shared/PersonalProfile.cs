using System.Text.RegularExpressions;

public sealed record PersonalProfile(
    string? Residence,
    string? Email,
    string? LegalFirstName,
    string? LegalLastName,
    string? SalaryExpectations,
    string? Citizenship,
    string? RequiresSponsorship,
    string? VeteranStatus,
    string? Race,
    string? Gender,
    string? Pronouns,
    string? PrivacyConsent,
    string? AiIntegrityAgreement,
    string? ReferralSource,
    string? LinkedInUrl,
    string? AddressLine1 = null,
    string? PostalCode = null,
    string? Country = null,
    string? PreferredFirstName = null,
    string? CurrentEmployer = null,
    string? CurrentJobTitle = null,
    string? School = null,
    string? Degree = null,
    string? Over18 = null,
    string? EmploymentRestrictions = null,
    string? RelatedToEmployee = null,
    string? ReferredByEmployee = null,
    string? RecentGovernmentEmployment = null,
    string? AiAgentsExperience = null,
    string? ApplicationCertification = null,
    string? ProfessionalCertifications = null,
    string? HispanicOrLatino = null,
    string? SexualOrientation = null,
    string? TransgenderIdentity = null,
    string? Disability = null,
    string? ActiveDuty = null,
    string? PreviouslyEmployedAtBox = null,
    string? WillingToRelocate = null,
    string? ResidesInUnitedStates = null,
    IReadOnlyDictionary<string, string>? AdditionalEntries = null,
    string? LegalName = null,
    string? Address = null,
    string? Clearance = null,
    string? AuthorizedToWork = null,
    string? Phone = null,
    string? ResumeFile = null,
    string? ClearanceLevel = null,
    string? SourcePath = null)
{
    private static readonly Regex EntryPattern = new(
        @"(?im)^\s*(?:[-*]\s+(?<key>[^:\r\n]+?)|(?<key>[\p{L}][\p{L}\p{N} /_-]*?))\s*:\s*(?<value>.+?)\s*$",
        RegexOptions.Compiled);

    public static string FindPath(params string[] startingPaths)
    {
        foreach (var startingPath in startingPaths)
        {
            var directory = new DirectoryInfo(Path.GetFullPath(startingPath));
            while (directory is not null)
            {
                var candidate = Path.Combine(directory.FullName, "personal.md");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                directory = directory.Parent;
            }
        }

        return Path.Combine(Path.GetFullPath(startingPaths[0]), "personal.md");
    }

    public static async Task<PersonalProfile?> LoadAsync(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in EntryPattern.Matches(await File.ReadAllTextAsync(path)))
        {
            var normalizedKey = Normalize(match.Groups["key"].Value);
            var val = match.Groups["value"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(normalizedKey) && !string.IsNullOrWhiteSpace(val))
            {
                values[normalizedKey] = val;
            }
        }

        string? Read(params string[] keys) => keys
            .Select(Normalize)
            .Where(values.ContainsKey)
            .Select(key => values[key])
            .FirstOrDefault();

        var legalFirst = Read("Legal first name", "First name");
        var legalLast = Read("Legal last name", "Last name");
        var legalName = Read("Legal name", "Full legal name") ??
            string.Join(' ', new[] { legalFirst, legalLast }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var addressLine1 = Read("Address Line 1", "Street address");
        var residence = Read("Residence", "Location");
        var fullAddress = Read("Address", "Full address") ??
            (string.IsNullOrWhiteSpace(addressLine1) ? residence : $"{addressLine1}, {residence}");

        return new PersonalProfile(
            residence,
            Read("Email", "Email address"),
            legalFirst,
            legalLast,
            Read("Salary expectations", "Salary"),
            Read("US citizenship", "Citizenship"),
            Read("Requires sponsorship", "Visa sponsorship"),
            Read("Veteran status", "Veteran"),
            Read("Race/ethnicity", "Race"),
            Read("Gender"),
            Read("Pronouns"),
            Read("Privacy consent", "Privacy"),
            Read("AI integrity agreement", "AI integrity"),
            Read("Referral source", "How did you hear about this job"),
            Read("LinkedIn profile URL", "LinkedIn URL"),
            addressLine1,
            Read("Postal Code", "ZIP Code", "ZIP"),
            Read("Country"),
            Read("Preferred name", "Preferred first name", "First name"),
            Read("Current employer", "Current company"),
            Read("Current job title", "Current title"),
            Read("School", "University"),
            Read("Degree"),
            Read("Over 18", "18 or older"),
            Read("Non-compete or other employment restriction", "Non-compete", "Employment restriction"),
            Read("Related to a current OneStream employee", "Related to an employee"),
            Read("Referred by a current OneStream employee", "Employee referral"),
            Read("Served in the U.S. armed forces or worked for a government employer in the past five years"),
            Read("Experience launching AI agents into production", "AI agent experience"),
            Read("Application answers certification", "Application certification"),
            Read("Professional certifications", "Certifications"),
            Read("Hispanic/Latino", "Hispanic Latino", "Hispanic/Latino status", "Hispanic or Latino"),
            Read("Sexual orientation"),
            Read("Transgender identity", "Transgender"),
            Read("Disability or chronic condition", "Disability"),
            Read("Currently active member of the U.S. Armed Forces", "Active duty"),
            Read("Previously employed at Box", "Worked at Box"),
            Read("Willing to relocate or commute to a designated office three days per week", "Willing to relocate"),
            Read("Currently resides in the United States", "Resides in the United States", "Currently located in the United States", "Located in the United States"),
            values,
            legalName,
            fullAddress,
            Read("Eligible for U.S. Government Clearance", "Government clearance", "Security clearance", "Clearance") ?? "Yes",
            Read("Legally authorized to work in the United States", "Authorized to work in the United States", "Work authorization") ?? "Yes",
            Read("Phone", "Phone number", "Mobile", "Telephone"),
            Read("Resume file", "Resume path"),
            Read("Security clearance level", "Clearance level"),
            path);
    }

    private static readonly Regex UnsavableQuestionPattern = new(
        @"\b(?:security\s+code|verification\s+code|one[\s-]?time|otp|confirm\s+you(?:'re|\s+are)\s+a\s+human|verify\s+you\s+are\s+human|captcha|password|passcode|pin\s+code|ssn|social\s+security|bank\s+account|routing\s+number|credit\s+card|date\s+of\s+birth|dob|automated\s+applicant|select\s+the\s+word|attention\s+check|honeypot|upload\s+resume|attach\s+resume|cover\s+letter)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex UnsavableAnswerPattern = new(
        @"\b(?:i\s+am\s+a\s+human|i\s+am\s+an?\s+(?:ai|bot)|automated\s+program|not\s+a\s+(?:bot|robot))\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool ShouldSaveAnswerToPersonalMarkdown(string? question, string? answer)
    {
        if (string.IsNullOrWhiteSpace(question) || string.IsNullOrWhiteSpace(answer))
        {
            return false;
        }

        var cleanKey = SanitizeQuestionKeyForMarkdown(question);
        if (cleanKey.Length < 3 || cleanKey.Length > 260)
        {
            return false;
        }

        var cleanAnswer = Regex.Replace(answer, @"\s+", " ").Trim();
        if (cleanAnswer.Length == 0 || cleanAnswer.Length > 1500)
        {
            return false;
        }

        return !UnsavableQuestionPattern.IsMatch(cleanKey) &&
               !UnsavableAnswerPattern.IsMatch(cleanAnswer);
    }

    public static string SanitizeQuestionKeyForMarkdown(string? question)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return "";
        }

        var cleaned = Regex.Replace(question, @"(?i)\r?\n\s*(?:select\.\.\.|locate\s+me|choose\.\.\.|please\s+select)\s*$", "");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        cleaned = cleaned.TrimEnd('*', ':', ' ');
        cleaned = Regex.Replace(cleaned, @"\s*:\s*", " - ").Trim();
        return cleaned;
    }

    public Task<bool> SaveLearnedAnswerAsync(string question, string answer, string? fallbackPath = null)
    {
        if (!ShouldSaveAnswerToPersonalMarkdown(question, answer))
        {
            return Task.FromResult(false);
        }

        var cleanKey = SanitizeQuestionKeyForMarkdown(question);
        var cleanAnswer = Regex.Replace(answer, @"\s+", " ").Trim();
        var normalizedKey = Normalize(cleanKey);
        if (AdditionalEntries is Dictionary<string, string> mutable && !string.IsNullOrWhiteSpace(normalizedKey))
        {
            mutable[normalizedKey] = cleanAnswer;
        }

        var targetPath = !string.IsNullOrWhiteSpace(SourcePath)
            ? SourcePath
            : !string.IsNullOrWhiteSpace(fallbackPath)
                ? fallbackPath
                : FindPath(Environment.CurrentDirectory, AppContext.BaseDirectory);
        return SaveLearnedAnswerToFileAsync(targetPath, cleanKey, cleanAnswer);
    }

    public static async Task<bool> SaveLearnedAnswerToFileAsync(string path, string question, string answer)
    {
        if (string.IsNullOrWhiteSpace(path) || !ShouldSaveAnswerToPersonalMarkdown(question, answer))
        {
            return false;
        }

        var cleanKey = SanitizeQuestionKeyForMarkdown(question);
        var cleanAnswer = Regex.Replace(answer, @"\s+", " ").Trim();
        var normalizedKey = Normalize(cleanKey);
        var entryLine = $"- {cleanKey}: {cleanAnswer}";

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var lines = File.Exists(path)
                    ? (await File.ReadAllLinesAsync(path)).ToList()
                    : ["# Personal application answers", ""];

                var replaced = false;
                for (var index = 0; index < lines.Count; index++)
                {
                    var match = EntryPattern.Match(lines[index]);
                    if (!match.Success)
                    {
                        continue;
                    }

                    var existingKey = Normalize(match.Groups["key"].Value);
                    if (existingKey.Equals(normalizedKey, StringComparison.OrdinalIgnoreCase))
                    {
                        lines[index] = entryLine;
                        replaced = true;
                        break;
                    }
                }

                if (!replaced)
                {
                    while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
                    {
                        lines.RemoveAt(lines.Count - 1);
                    }
                    lines.Add(entryLine);
                }

                await File.WriteAllTextAsync(path, string.Join(Environment.NewLine, lines) + Environment.NewLine);
                return true;
            }
            catch (IOException) when (attempt < 4)
            {
                await Task.Delay(150 * (attempt + 1));
            }
        }

        return false;
    }

    public string? AnswerForQuestion(string question)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return null;
        }

        var normalized = Regex.Replace(question, @"[^\p{L}\p{N}]+", " ").Trim();

        if (AdditionalEntries is not null &&
            AdditionalEntries.TryGetValue(normalized, out var exact))
        {
            return exact;
        }
        // Match terms/notices/acknowledgement checkboxes & Yes/No prompts BEFORE contact-field checks
        // so long legal disclosures that mention "email address", "phone", "state", etc. always answer Yes.
        if (Regex.IsMatch(
                normalized,
                @"\b(?:i\s+have\s+read\s+and\s+agree|i\s+(?:hereby\s+)?acknowledge\s+that\s+i\s+have\s+read|i\s+(?:hereby\s+)?(?:acknowledge|agree|certify|confirm)\s+(?:and\s+(?:agree|understand)\s+)?(?:to\s+)?(?:the\s+)?(?:above|these|this)|by\s+checking\s+(?:the\s+|this\s+)?box|checking\s+the\s+checkbox\s+above\s+is\s+equivalent\s+to\s+a\s+handwritten\s+signature|terms\s+and\s+conditions|terms\s+of\s+use|privacy\s+policy\s+and\s+terms|applicant\s+privacy\s+(?:notice|policy)|candidate\s+privacy\s+(?:notice|policy)|interview\s+recording|recording\s+consent|ai\s+notetaker|record\s+and\s+transcribe|use\s+artificial\s+intelligence|use\s+of\s+ai|withdraw\s+your\s+consent|applicant\s+(?:notices|acknowledgements?)|electronic\s+acknowledgements?|please\s+review\s+and\s+acknowledge|read\s+and\s+understood\s+the\s+above)\b",
                RegexOptions.IgnoreCase) &&
            !Regex.IsMatch(normalized, @"^\s*(?:electronic\s+)?signature\s*$", RegexOptions.IgnoreCase) &&
            !normalized.StartsWith("what is your", StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("enter your", StringComparison.OrdinalIgnoreCase))
        {
            return PrivacyConsent ?? ApplicationCertification ?? "Yes";
        }
        if (normalized.Equals("date", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("today s date", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("todays date", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("current date", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("date signed", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("signature date", StringComparison.OrdinalIgnoreCase))
        {
            return DateTime.Now.ToString("MM/dd/yyyy");
        }
        if (normalized.Contains("employee id", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (normalized.Equals("email", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("email address", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("what is your email", StringComparison.OrdinalIgnoreCase))
        {
            return Email;
        }
        if (normalized.Contains("country phone code", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("phone country code", StringComparison.OrdinalIgnoreCase))
        {
            return AdditionalEntries?.GetValueOrDefault("country phone code") ?? "United States of America (+1)";
        }
        if (normalized.Contains("phone device type", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("phone type", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("device type", StringComparison.OrdinalIgnoreCase))
        {
            return AdditionalEntries?.GetValueOrDefault("phone device type") ?? "Mobile";
        }
        if ((normalized.Equals("phone", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("phone number", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("mobile number", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("telephone", StringComparison.OrdinalIgnoreCase)) &&
            !ContainsWord(normalized, "sms") &&
            !normalized.Contains("text message", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("consent", StringComparison.OrdinalIgnoreCase))
        {
            return Phone;
        }
        if (normalized.Equals("first name", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("legal first name", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("what is your first name", StringComparison.OrdinalIgnoreCase))
        {
            return LegalFirstName;
        }
        if (normalized.Equals("last name", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("legal last name", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("preferred last name", StringComparison.OrdinalIgnoreCase) ||
            ContainsWord(normalized, "surname") ||
            normalized.StartsWith("what is your last name", StringComparison.OrdinalIgnoreCase))
        {
            return LegalLastName;
        }
        if (normalized.Contains("legal name", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("full legal name", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("full name", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("name", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("what is your legal name", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("what is your name", StringComparison.OrdinalIgnoreCase))
        {
            return LegalName ?? $"{LegalFirstName} {LegalLastName}".Trim();
        }
        if (normalized.Contains("address line 1", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("street address", StringComparison.OrdinalIgnoreCase))
        {
            return AddressLine1;
        }
        if (normalized.Contains("what is your address", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("address", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("current address", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("mailing address", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("home address", StringComparison.OrdinalIgnoreCase))
        {
            return Address ?? AddressLine1 ?? Residence;
        }
        if (normalized.Contains("postal code", StringComparison.OrdinalIgnoreCase) ||
            ContainsWord(normalized, "zip"))
        {
            return PostalCode;
        }
        if (Regex.IsMatch(
                normalized,
                @"\b(?:cuba|iran|north\s+korea|syria|crimea|luhansk|donetsk|sanctioned\s+countr|embargoed\s+countr|ofac)\b",
                RegexOptions.IgnoreCase))
        {
            return "No";
        }
        if (normalized.Contains("country", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("authorized to work", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("authorization to work", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("employment authorization", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("allowed to work", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("eligible to work", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("right to work", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("work authorization", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("work permit", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("sponsor", StringComparison.OrdinalIgnoreCase) &&
            !ContainsWord(normalized, "visa") &&
            !normalized.Contains("citizen", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("live in the country", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("reside in the country", StringComparison.OrdinalIgnoreCase))
        {
            return Country;
        }
        if (normalized.Contains("preferred first name", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("preferred name", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("name you go by", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("nickname", StringComparison.OrdinalIgnoreCase))
        {
            return PreferredFirstName ?? LegalFirstName;
        }
        if (normalized.Contains("school", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("university", StringComparison.OrdinalIgnoreCase))
        {
            return School;
        }
        if (ContainsWord(normalized, "degree"))
        {
            return Degree;
        }
        if ((normalized.Contains("current company", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("current employer", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("most recent company", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("most recent employer", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("company employed by", StringComparison.OrdinalIgnoreCase)) &&
            !normalized.Contains("non compete", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("noncompete", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("non competition", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("non solicitation", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("agreement", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("restrict", StringComparison.OrdinalIgnoreCase))
        {
            return CurrentEmployer;
        }
        if (normalized.StartsWith("current job title", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("current title", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("current or most recent job title", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("current or most recent title", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("most recent job title", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("most recent title", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("title held", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("current role", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("current role ", StringComparison.OrdinalIgnoreCase))
        {
            return CurrentJobTitle;
        }
        if (normalized.Contains("professional certification", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("certifications do you currently hold", StringComparison.OrdinalIgnoreCase))
        {
            return ProfessionalCertifications;
        }
        if (normalized.Contains("open source", StringComparison.OrdinalIgnoreCase) &&
            (normalized.Contains("link", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("project", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("contribution", StringComparison.OrdinalIgnoreCase)))
        {
            return "https://github.com/coffeeslayer/job-applicator";
        }
        if ((normalized.Contains("primary programming language", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("main programming language", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("programming language and or framework", StringComparison.OrdinalIgnoreCase)) &&
            !normalized.StartsWith("is ", StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("are ", StringComparison.OrdinalIgnoreCase))
        {
            return ".Net, TypeScript";
        }
        if ((normalized.Contains("adjustment", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("accommodation", StringComparison.OrdinalIgnoreCase)) &&
            (normalized.Contains("interview", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("hiring", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("accessible", StringComparison.OrdinalIgnoreCase)))
        {
            return "None";
        }
        if (normalized.Contains("github", StringComparison.OrdinalIgnoreCase))
        {
            return AdditionalEntries?.GetValueOrDefault("github");
        }
        if ((ContainsWord(normalized, "website") ||
             normalized.Contains("web site", StringComparison.OrdinalIgnoreCase) ||
             ContainsWord(normalized, "homepage") ||
             normalized.Contains("home page", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("personal site", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("personal url", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("personal link", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("other url", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("other link", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("blog url", StringComparison.OrdinalIgnoreCase) ||
             normalized.Equals("blog", StringComparison.OrdinalIgnoreCase)) &&
            !normalized.Contains("linkedin", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("hear about", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("learn about", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("find out about", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("how did you", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("company website", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("our website", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("visited", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("privacy", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("terms", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("policy", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("agree", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("consent", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("cookie", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("customer", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("client", StringComparison.OrdinalIgnoreCase))
        {
            return AdditionalEntries?.GetValueOrDefault("website") ??
                   AdditionalEntries?.GetValueOrDefault("personal website") ??
                   "https://firmqr.com";
        }
        if ((normalized.Equals("portfolio", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("portfolio url", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("portfolio link", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("online portfolio", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("personal portfolio", StringComparison.OrdinalIgnoreCase)) &&
            !normalized.Contains("customer", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("client", StringComparison.OrdinalIgnoreCase))
        {
            return AdditionalEntries?.GetValueOrDefault("github");
        }
        if (normalized.Contains("start date year", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("start year", StringComparison.OrdinalIgnoreCase))
        {
            var isEducation = normalized.Contains("education", StringComparison.OrdinalIgnoreCase) ||
                              normalized.Contains("school", StringComparison.OrdinalIgnoreCase) ||
                              normalized.Contains("college", StringComparison.OrdinalIgnoreCase) ||
                              normalized.Contains("university", StringComparison.OrdinalIgnoreCase) ||
                              normalized.Contains("degree", StringComparison.OrdinalIgnoreCase);
            return isEducation
                ? AdditionalEntries?.GetValueOrDefault("education start year") ?? "2004"
                : AdditionalEntries?.GetValueOrDefault("start date year") ?? "2024";
        }
        if (normalized.Contains("end date year", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("end year", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("graduation year", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("year graduated", StringComparison.OrdinalIgnoreCase))
        {
            var isEducation = normalized.Contains("graduation", StringComparison.OrdinalIgnoreCase) ||
                              normalized.Contains("graduated", StringComparison.OrdinalIgnoreCase) ||
                              normalized.Contains("education", StringComparison.OrdinalIgnoreCase) ||
                              normalized.Contains("school", StringComparison.OrdinalIgnoreCase) ||
                              normalized.Contains("college", StringComparison.OrdinalIgnoreCase) ||
                              normalized.Contains("university", StringComparison.OrdinalIgnoreCase) ||
                              normalized.Contains("degree", StringComparison.OrdinalIgnoreCase);
            return isEducation
                ? AdditionalEntries?.GetValueOrDefault("graduation year") ?? "2006"
                : AdditionalEntries?.GetValueOrDefault("end date year") ?? "2026";
        }
        if (Regex.IsMatch(normalized, @"^\s*(?:your\s+)?initials\d*\s*$", RegexOptions.IgnoreCase) ||
            (ContainsWord(normalized, "initials") && !normalized.Contains("middle", StringComparison.OrdinalIgnoreCase)))
        {
            var first = !string.IsNullOrWhiteSpace(LegalFirstName) ? LegalFirstName.Trim()[0].ToString() : "J";
            var last = !string.IsNullOrWhiteSpace(LegalLastName) ? LegalLastName.Trim()[0].ToString() : "S";
            return (first + last).ToUpperInvariant();
        }
        if (normalized.Contains("date available", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("available to start", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("available date", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("when can you start", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("earliest start", StringComparison.OrdinalIgnoreCase) ||
            (normalized.Contains("start date", StringComparison.OrdinalIgnoreCase) &&
             !normalized.Contains("education", StringComparison.OrdinalIgnoreCase) &&
             !normalized.Contains("employment", StringComparison.OrdinalIgnoreCase) &&
             !normalized.Contains("previous", StringComparison.OrdinalIgnoreCase) &&
             !normalized.Contains("work", StringComparison.OrdinalIgnoreCase)))
        {
            var twoWeeks = DateTime.Today.AddDays(14);
            if (ContainsWord(normalized, "month"))
            {
                return twoWeeks.ToString("MMMM", System.Globalization.CultureInfo.InvariantCulture);
            }
            if (ContainsWord(normalized, "day"))
            {
                return twoWeeks.Day.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            if (ContainsWord(normalized, "year"))
            {
                return twoWeeks.Year.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            return twoWeeks.ToString("MM/dd/yyyy", System.Globalization.CultureInfo.InvariantCulture);
        }
        if (normalized.Contains("notice period", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("availability", StringComparison.OrdinalIgnoreCase))
        {
            return AdditionalEntries?.GetValueOrDefault("notice period") ?? "2 weeks";
        }
        if (normalized.Contains("main programming language", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("primary programming language", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("primary language", StringComparison.OrdinalIgnoreCase))
        {
            if (ContainsWord(normalized, "c") && question.Contains("C#", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("dotnet", StringComparison.OrdinalIgnoreCase) ||
                question.Contains(".NET", StringComparison.OrdinalIgnoreCase) ||
                ContainsWord(normalized, "typescript") ||
                ContainsWord(normalized, "javascript"))
            {
                return "Yes";
            }

            if (ContainsWord(normalized, "go") ||
                ContainsWord(normalized, "golang") ||
                ContainsWord(normalized, "python") ||
                ContainsWord(normalized, "rust") ||
                ContainsWord(normalized, "ruby") ||
                ContainsWord(normalized, "php") ||
                ContainsWord(normalized, "java") ||
                ContainsWord(normalized, "scala") ||
                ContainsWord(normalized, "kotlin") ||
                ContainsWord(normalized, "swift") ||
                ContainsWord(normalized, "elixir") ||
                ContainsWord(normalized, "erlang") ||
                ContainsWord(normalized, "perl") ||
                question.Contains("C++", StringComparison.OrdinalIgnoreCase))
            {
                return "No";
            }
        }
        if ((ContainsWord(normalized, "python") || ContainsWord(normalized, "linux")) &&
            !(question.Contains("C#", StringComparison.OrdinalIgnoreCase) ||
              question.Contains(".NET", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("dotnet", StringComparison.OrdinalIgnoreCase) ||
              ContainsWord(normalized, "typescript") ||
              ContainsWord(normalized, "javascript") ||
              ContainsWord(normalized, "react") ||
              ContainsWord(normalized, "angular") ||
              ContainsWord(normalized, "azure")))
        {
            return normalized.Contains("how many years", StringComparison.OrdinalIgnoreCase)
                ? "0"
                : "No";
        }
        if (normalized.Contains("language", StringComparison.OrdinalIgnoreCase) &&
            (normalized.Contains("speak", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("fluent", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("native", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("business level", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("proficiency", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("proficient", StringComparison.OrdinalIgnoreCase)))
        {
            return AdditionalEntries?.GetValueOrDefault("languages spoken at a native or business level") ?? "English";
        }
        if (normalized.Contains("background check", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("background investigation", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("drug screen", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("drug test", StringComparison.OrdinalIgnoreCase))
        {
            return "Yes";
        }
        if (normalized.Contains("secondary employment", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("competes with", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("competitive in nature", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("conflict of interest", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("1 ownership", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("disqualified or recused", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("recused yourself", StringComparison.OrdinalIgnoreCase))
        {
            return AdditionalEntries?.GetValueOrDefault("secondary or competing employment or conflict of interest") ?? "No";
        }
        if (normalized.Contains("healthcare provider", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("government official", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("government military or civilian", StringComparison.OrdinalIgnoreCase) ||
            (normalized.Contains("currently", StringComparison.OrdinalIgnoreCase) &&
             normalized.Contains("government", StringComparison.OrdinalIgnoreCase) &&
             normalized.Contains("employee", StringComparison.OrdinalIgnoreCase)))
        {
            return AdditionalEntries?.GetValueOrDefault("healthcare provider or government official") ?? "No";
        }
        if (normalized.Contains("essential functions", StringComparison.OrdinalIgnoreCase))
        {
            return AdditionalEntries?.GetValueOrDefault("can perform essential job functions with or without reasonable accommodation") ?? "Yes";
        }
        if ((normalized.Contains("text you", StringComparison.OrdinalIgnoreCase) ||
             ContainsWord(normalized, "sms") ||
             normalized.Contains("text message", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("text messages", StringComparison.OrdinalIgnoreCase)) &&
            (normalized.Contains("updates", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("application", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("notifications", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("opt in", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("hiring", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("interview", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("recruit", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("reminder", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("receive", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("receiving", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("consent", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("message and data rates", StringComparison.OrdinalIgnoreCase)))
        {
            return AdditionalEntries?.GetValueOrDefault("sms text application updates consent") ?? "Yes";
        }
        if (normalized.Contains("resume", StringComparison.OrdinalIgnoreCase) &&
            (normalized.Contains("updated", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("included", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("most recent", StringComparison.OrdinalIgnoreCase)))
        {
            return AdditionalEntries?.GetValueOrDefault("resume updated and included") ?? "Yes";
        }
        if (normalized.Contains("california applicant", StringComparison.OrdinalIgnoreCase))
        {
            var residentState = ExtractStateName(Residence);
            if (!string.Equals(residentState, "California", StringComparison.OrdinalIgnoreCase))
            {
                return AdditionalEntries?.GetValueOrDefault("california applicant notice") ?? "Not Applicable";
            }
        }
        if (normalized.Contains("state specific notices", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("ccpa notification", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("please review and acknowledge", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("i acknowledge that i have read", StringComparison.OrdinalIgnoreCase))
        {
            return PrivacyConsent ?? ApplicationCertification ?? "Yes";
        }
        if ((!normalized.Contains("referred by", StringComparison.OrdinalIgnoreCase) &&
             !normalized.Contains("related to", StringComparison.OrdinalIgnoreCase) &&
             !normalized.Contains("relative", StringComparison.OrdinalIgnoreCase) &&
             !normalized.Contains("i currently work here", StringComparison.OrdinalIgnoreCase) &&
             (Regex.IsMatch(normalized, @"\b(ex|former|prior|previous|current)\b(?:\s+\w+){0,12}\s+\b(?:employee|employees|contractor|worker|intern|associate|team\s+member)\b", RegexOptions.IgnoreCase) ||
              Regex.IsMatch(normalized, @"\bcurrently\s+(?:an?\s+)?(?:employee|contractor|worker)\b", RegexOptions.IgnoreCase))) ||
            ((normalized.Contains("employed at", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("employed by", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("employed with", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("work at", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("worked at", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("work for", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("worked for", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("worked with", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("previously employed", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("previously been employed", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("currently performing work", StringComparison.OrdinalIgnoreCase)) &&
             (normalized.Contains("ever", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("previously", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("prior", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("past", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("currently", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("full time employee", StringComparison.OrdinalIgnoreCase))))
        {
            if (normalized.Contains("box", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(PreviouslyEmployedAtBox))
            {
                return PreviouslyEmployedAtBox;
            }
            return AdditionalEntries?.GetValueOrDefault("default answer for prior employer questions") ?? "No";
        }
        if (normalized.Contains("if the role is fully remote", StringComparison.OrdinalIgnoreCase) ||
            (normalized.Contains("workplace type", StringComparison.OrdinalIgnoreCase) &&
             normalized.Contains("remote", StringComparison.OrdinalIgnoreCase)))
        {
            return AdditionalEntries?.GetValueOrDefault("remote workplace availability") ?? "Yes, I can work this way now.";
        }
        if (normalized.Contains("relocate", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("commute", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("in office", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("days in office", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(normalized, @"\b(?:work|come|be)\s+in\s+(?:the\s+|our\s+)?(?:\w+\s+){0,3}office\b", RegexOptions.IgnoreCase) ||
            normalized.Contains("onsite", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("on site", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("headquarters", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("hybrid", StringComparison.OrdinalIgnoreCase))
        {
            return WillingToRelocate ?? "No";
        }
        if (normalized.Contains("local to", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("bay area", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("san francisco", StringComparison.OrdinalIgnoreCase))
        {
            return AdditionalEntries?.GetValueOrDefault("local to the san francisco bay area") ?? "No";
        }
        if (IsStateSelectionQuestion(normalized))
        {
            return ExtractStateName(Residence) ?? AdditionalEntries?.GetValueOrDefault("state") ?? Residence;
        }
        if (!normalized.StartsWith("where ", StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("which ", StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("what ", StringComparison.OrdinalIgnoreCase) &&
            (normalized.Contains("currently reside in the united states", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("located in the united states", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("living in the united states", StringComparison.OrdinalIgnoreCase) ||
             ((normalized.Contains("in the united states", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("in the u s", StringComparison.OrdinalIgnoreCase) ||
               Regex.IsMatch(normalized, @"\bin\s+(?:the\s+)?(?:us|usa)\b", RegexOptions.IgnoreCase)) &&
              (normalized.Contains("based", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("located", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("reside", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("residing", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("living", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("work from", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("working from", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("currently", StringComparison.OrdinalIgnoreCase)))))
        {
            return ResidesInUnitedStates ?? "Yes";
        }
        if (normalized.Contains("consent to process", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("terms and conditions", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("terms of use", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("acknowledge that i have read and understood", StringComparison.OrdinalIgnoreCase))
        {
            return PrivacyConsent ?? "Yes";
        }
        if (normalized.Contains("over 18", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("18 or older", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("at least 18", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("18 years old", StringComparison.OrdinalIgnoreCase))
        {
            return Over18 ?? "Yes";
        }
        if (normalized.Contains("non compete", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("noncompete", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("non competition", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("noncompetition", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("non solicitation", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("nonsolicitation", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("non disclosure", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("nondisclosure", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("non interference", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("fair competition", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("restriction on your activities", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("post employment restriction", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("employment agreement", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("restrictive covenant", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("other agreement", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("restrict your employment", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("restrict your ability to work", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("subject to an agreement", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("subject to any agreement", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("agreement with a former employer", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("agreement with a current or former employer", StringComparison.OrdinalIgnoreCase))
        {
            return EmploymentRestrictions ?? "No";
        }
        if (normalized.Contains("relative", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("familial", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("family member", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("family relationship", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("related to anyone", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("related to a current", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("related to an employee", StringComparison.OrdinalIgnoreCase))
        {
            return RelatedToEmployee ?? AdditionalEntries?.GetValueOrDefault("default answer for employee relatives") ?? "No";
        }
        if (normalized.Contains("if yes", StringComparison.OrdinalIgnoreCase) &&
            (normalized.Contains("name", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("relationship", StringComparison.OrdinalIgnoreCase)))
        {
            return AdditionalEntries?.GetValueOrDefault("name and relationship of relatives at company") ?? "None";
        }
        if (normalized.Contains("referred by a current", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("employee referral", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(normalized, @"\breferred by (?:an?\s+)?(?:\w+\s+){0,3}employee\b", RegexOptions.IgnoreCase))
        {
            return AdditionalEntries?.GetValueOrDefault("default answer for employee referral questions") ?? ReferredByEmployee ?? "No";
        }
        if (normalized.Contains("veteran", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("military service", StringComparison.OrdinalIgnoreCase))
        {
            return VeteranStatus ?? "I don't wish to answer";
        }
        if (normalized.Contains("served in the u s armed forces", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("employed by any u s federal", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("employed by a government entity", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("government entity", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("government agency", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("government employer", StringComparison.OrdinalIgnoreCase) ||
            (normalized.Contains("armed forces", StringComparison.OrdinalIgnoreCase) &&
             (normalized.Contains("past five", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("past 5", StringComparison.OrdinalIgnoreCase))))
        {
            return RecentGovernmentEmployment ?? "No";
        }
        if ((normalized.Contains("blog post", StringComparison.OrdinalIgnoreCase) ||
             ContainsWord(normalized, "article") ||
             ContainsWord(normalized, "paper") ||
             normalized.Contains("recently read", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("you ve read", StringComparison.OrdinalIgnoreCase)) &&
            (normalized.Contains("agentic", StringComparison.OrdinalIgnoreCase) ||
             ContainsWord(normalized, "ai") ||
             ContainsWord(normalized, "llm") ||
             normalized.Contains("favorite", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("stood out", StringComparison.OrdinalIgnoreCase)))
        {
            return AdditionalEntries?.GetValueOrDefault("favorite blog post article or paper related to agentic development") ??
                   "https://pauldjohnston.medium.com/agentic-development-best-practices-0e23ab07c1f8 It emphasizes on guardrails and safety. Developers are still needed to be a human in the loop so agentic development is a tool, not a replacement.";
        }
        if (!normalized.Contains("which of the following", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("best describes", StringComparison.OrdinalIgnoreCase) &&
            (normalized.Contains("ai assisted", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("agentic tools", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("how are you using ai", StringComparison.OrdinalIgnoreCase) ||
             ((normalized.Contains("using ai", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("use ai", StringComparison.OrdinalIgnoreCase)) &&
              (normalized.Contains("day to day", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("specific example", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("build or ship", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("engineering work", StringComparison.OrdinalIgnoreCase)))))
        {
            return AdditionalEntries?.GetValueOrDefault("how are you using ai assisted or agentic tools in your day to day engineering work") ??
                   "Using desktop agentic coding tools to increase velocity and build POCs faster as well. I create automations to streamline my tickets, draft a PR, do a personal code review, and submit. After that my other automations use MCP servers to keep track of my tickets as they move through Github and updates my Jira tickets accordingly.";
        }
        if (normalized.Contains("currently use ai tools", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("use ai tools in work", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("how you use ai tools", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("use ai tools today", StringComparison.OrdinalIgnoreCase))
        {
            return AdditionalEntries?.GetValueOrDefault("how you currently use ai tools in work life") ??
                   "I am an advanced AI user and have directly used AI to completely systemize actions and workflows.";
        }
        if (normalized.Contains("great fit for this role", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("good fit for this role", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("strong fit for this role", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("right fit for this role", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("best fit for this role", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("fit for this position", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("fit for the role", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("fit for this job", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("why should we hire you", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("makes you a great fit", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("makes you a good fit", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("makes you a strong candidate", StringComparison.OrdinalIgnoreCase) ||
            ((normalized.Contains("why are you a", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("why do you think you", StringComparison.OrdinalIgnoreCase)) &&
             ContainsWord(normalized, "fit")))
        {
            return AdditionalEntries?.GetValueOrDefault("why do you think you re a great fit for this role") ??
                   "I have years of experience on different team dynamics and a broad set of skills that I love to expand on.";
        }
        if (normalized.Contains("years of", StringComparison.OrdinalIgnoreCase) &&
            normalized.Contains("backend", StringComparison.OrdinalIgnoreCase))
        {
            return AdditionalEntries?.GetValueOrDefault("years of professional backend development experience") ?? "15";
        }
        if ((normalized.Contains("ai agents", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("ai agent", StringComparison.OrdinalIgnoreCase)) &&
            !normalized.Contains("automated applicant", StringComparison.OrdinalIgnoreCase) &&
            (normalized.Contains("experience", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("production", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("launch", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("build", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("deploy", StringComparison.OrdinalIgnoreCase)))
        {
            return AiAgentsExperience;
        }
        if (normalized.Contains("fraud detection", StringComparison.OrdinalIgnoreCase) ||
            (normalized.Contains("tofu", StringComparison.OrdinalIgnoreCase) &&
             normalized.Contains("acknowledge", StringComparison.OrdinalIgnoreCase)))
        {
            return AdditionalEntries?.GetValueOrDefault("third party applicant fraud detection platform consent") ?? "Yes";
        }
        if (normalized.Contains("portfolio of enterprise federal customers", StringComparison.OrdinalIgnoreCase) ||
            (normalized.Contains("federal customer", StringComparison.OrdinalIgnoreCase) &&
             (normalized.Contains("owned", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("portfolio", StringComparison.OrdinalIgnoreCase))))
        {
            return AdditionalEntries?.GetValueOrDefault("owned a portfolio of enterprise federal customers") ?? "No";
        }
        if (normalized.Contains("sexual orientation", StringComparison.OrdinalIgnoreCase))
        {
            return SexualOrientation ?? "I don't wish to answer";
        }
        if (normalized.Contains("transgender", StringComparison.OrdinalIgnoreCase))
        {
            return TransgenderIdentity ?? "I don't wish to answer";
        }
        if (normalized.Contains("disability", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("chronic condition", StringComparison.OrdinalIgnoreCase))
        {
            return Disability ?? "I don't wish to answer";
        }
        if ((normalized.Contains("hispanic", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("latino", StringComparison.OrdinalIgnoreCase)) &&
            !normalized.Contains("race", StringComparison.OrdinalIgnoreCase))
        {
            return HispanicOrLatino ?? "I don't wish to answer";
        }
        if ((normalized.Contains("certify", StringComparison.OrdinalIgnoreCase) &&
             (normalized.Contains("answers", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("application", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("statements", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("true", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("complete", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("accurate", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("truthful", StringComparison.OrdinalIgnoreCase))) ||
            (normalized.Contains("falsification", StringComparison.OrdinalIgnoreCase) &&
             normalized.Contains("misrepresentation", StringComparison.OrdinalIgnoreCase)) ||
            (normalized.Contains("statements made in this application", StringComparison.OrdinalIgnoreCase) &&
             normalized.Contains("true and complete", StringComparison.OrdinalIgnoreCase)))
        {
            return ApplicationCertification ?? "Yes";
        }
        if (ContainsAll(normalized, "linkedin", "profile") || ContainsAll(normalized, "linkedin", "url"))
        {
            if (normalized.StartsWith("did you", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("have you", StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(LinkedInUrl) ? "No" : "Yes";
            }
            return LinkedInUrl;
        }
        if (ContainsAll(normalized, "ai", "integrity") ||
            (normalized.Contains("without the use of ai", StringComparison.OrdinalIgnoreCase) &&
             (normalized.Contains("interview", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("assessment", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("confirm", StringComparison.OrdinalIgnoreCase) ||
              normalized.Contains("responses are your own", StringComparison.OrdinalIgnoreCase))) ||
            normalized.Contains("confirm that your responses are your own", StringComparison.OrdinalIgnoreCase))
        {
            return "Yes";
        }
        if (normalized.Contains("privacy", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("data protection", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("data transfer", StringComparison.OrdinalIgnoreCase) ||
            ContainsWord(normalized, "gdpr") ||
            normalized.Contains("terms of service", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("terms and conditions", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("applicant terms", StringComparison.OrdinalIgnoreCase) ||
            (ContainsWord(normalized, "consent") &&
             !normalized.Contains("automated applicant", StringComparison.OrdinalIgnoreCase) &&
             !normalized.Contains("captcha", StringComparison.OrdinalIgnoreCase) &&
             !normalized.Contains("human", StringComparison.OrdinalIgnoreCase)))
        {
            return PrivacyConsent ?? "Yes";
        }
        if (normalized.Contains("pronoun", StringComparison.OrdinalIgnoreCase))
        {
            return Pronouns ?? "I don't wish to answer";
        }
        if (normalized.Contains("veteran", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("military service", StringComparison.OrdinalIgnoreCase))
        {
            return VeteranStatus ?? "I don't wish to answer";
        }
        if (normalized.Contains("active member", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("active duty", StringComparison.OrdinalIgnoreCase))
        {
            return ActiveDuty ?? "I don't wish to answer";
        }
        if (ContainsWord(normalized, "race") ||
            normalized.Contains("ethnicity", StringComparison.OrdinalIgnoreCase))
        {
            return Race ?? "I don't wish to answer";
        }
        if (normalized.Contains("gender", StringComparison.OrdinalIgnoreCase) ||
            ContainsWord(normalized, "sex"))
        {
            return Gender ?? "I don't wish to answer";
        }
        if (normalized.Contains("salary", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("compensation", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("pay expectation", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("desired pay", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("expected pay", StringComparison.OrdinalIgnoreCase))
        {
            return SalaryExpectations;
        }
        if ((normalized.Contains("authorized to work", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("authorization to work", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("eligible to work", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("allowed to work", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("right to work", StringComparison.OrdinalIgnoreCase)) &&
            normalized.Contains("without", StringComparison.OrdinalIgnoreCase) &&
            (normalized.Contains("sponsor", StringComparison.OrdinalIgnoreCase) || ContainsWord(normalized, "visa")))
        {
            return AuthorizedToWork ?? Citizenship ?? "Yes";
        }
        if (normalized.Contains("sponsor", StringComparison.OrdinalIgnoreCase) ||
            ContainsWord(normalized, "visa") ||
            normalized.Contains("require work authorization", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("need work authorization", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("require employment authorization", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("need employment authorization", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("require authorization to work", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("need authorization to work", StringComparison.OrdinalIgnoreCase))
        {
            return RequiresSponsorship ?? "No";
        }
        if (normalized.Contains("clearance", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("security clearance", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("government clearance", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(ClearanceLevel) &&
                (normalized.Contains("level", StringComparison.OrdinalIgnoreCase) ||
                 normalized.Contains("type", StringComparison.OrdinalIgnoreCase) ||
                 normalized.Contains("which clearance", StringComparison.OrdinalIgnoreCase) ||
                 normalized.Contains("what clearance", StringComparison.OrdinalIgnoreCase)))
            {
                return ClearanceLevel;
            }
            return Clearance ?? "Yes";
        }
        if (normalized.Contains("citizen", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("u s person", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("export control", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("work authorization", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("authorization to work", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("authorized to work", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("allowed to work", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("eligible to work", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("employment eligibility", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("proof of your identity", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("right to work", StringComparison.OrdinalIgnoreCase))
        {
            return AuthorizedToWork ?? Citizenship ?? "Yes";
        }
        if (IsReferralSourceQuestion(question))
        {
            return ReferralSource ?? "LinkedIn";
        }
        if ((normalized.Equals("state", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("current state", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("state province", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("state of residence", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("what state", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("which state", StringComparison.OrdinalIgnoreCase) ||
             normalized.Contains("state territory", StringComparison.OrdinalIgnoreCase)) &&
            !ContainsWord(normalized, "city") &&
            !ContainsWord(normalized, "zip") &&
            !normalized.Contains("united states", StringComparison.OrdinalIgnoreCase))
        {
            return ExtractStateName(Residence) ?? Residence;
        }
        if (ContainsWord(normalized, "location") && ContainsWord(normalized, "city"))
        {
            return ExtractCityState(Residence) ?? Residence;
        }
        if (ContainsWord(normalized, "city") &&
            !ContainsWord(normalized, "state") &&
            !ContainsWord(normalized, "zip"))
        {
            return ExtractCityName(Residence) ?? Residence;
        }
        if (ContainsWord(normalized, "city") ||
            ContainsWord(normalized, "zip") ||
            ContainsWord(normalized, "location") ||
            normalized.Contains("residing", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("where do you currently live", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("where do you live", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("where are you currently based", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("where are you based", StringComparison.OrdinalIgnoreCase))
        {
            return Residence;
        }
        if (normalized.Contains("voluntary", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("self identify", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("demographic", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("equal employment", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("eeo", StringComparison.OrdinalIgnoreCase))
        {
            return AdditionalEntries?.GetValueOrDefault("default answer for unanswered voluntary eeo questions") ?? "I don't wish to answer";
        }

        if (AdditionalEntries is not null)
        {
            foreach (var (key, value) in AdditionalEntries)
            {
                if (key.Length >= 14 &&
                    normalized.Length >= 14 &&
                    normalized.Contains(key, StringComparison.OrdinalIgnoreCase))
                {
                    return value;
                }
                if (normalized.Length >= 16 &&
                    key.Length >= normalized.Length &&
                    normalized.Length * 10 >= key.Length * 6 &&
                    key.Contains(normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return value;
                }
            }
        }

        return null;
    }

    public static async Task<PersonalProfile?> SaveAnswerAsync(string path, string question, string answer)
    {
        var cleanQuestion = Regex.Replace(question ?? "", @"[\r\n]+", " ");
        cleanQuestion = Regex.Replace(cleanQuestion, @"\s+", " ").Trim().TrimEnd('*', ':').Trim();
        var cleanAnswer = Regex.Replace(answer ?? "", @"[\r\n]+", " ").Trim();
        if (string.IsNullOrWhiteSpace(cleanQuestion) || string.IsNullOrWhiteSpace(cleanAnswer))
        {
            return await LoadAsync(path);
        }

        // Replace colons inside the key so EntryPattern splits unambiguously on the key/value separator.
        var safeKey = cleanQuestion.Replace(":", " -", StringComparison.Ordinal);
        var targetNormalized = Normalize(safeKey);
        var formattedLine = $"- {safeKey}: {cleanAnswer}";

        var lines = File.Exists(path)
            ? (await File.ReadAllLinesAsync(path)).ToList()
            : ["# Personal application answers", ""];

        var replaced = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var match = EntryPattern.Match(lines[i]);
            if (match.Success &&
                string.Equals(Normalize(match.Groups["key"].Value), targetNormalized, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = formattedLine;
                replaced = true;
                break;
            }
        }

        if (!replaced)
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
            {
                lines.Add(formattedLine);
            }
            else
            {
                lines.Add(formattedLine);
            }
        }

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllLinesAsync(tempPath, lines);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }

        return await LoadAsync(path);
    }

    public static bool IsStateSelectionQuestion(string question)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return false;
        }

        var normalized = Normalize(question);
        if (ContainsWord(normalized, "city") ||
            ContainsWord(normalized, "zip") ||
            normalized.Contains("state specific notices", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("california applicant", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("state whether", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return normalized.Equals("state", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("current state", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("state province", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("state of residence", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("what state", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("which state", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("state territory", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("list the state", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("select the state", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("enter the state", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("specify the state", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("indicate the state", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("state that you", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("state where you", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("state in which you", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("state do you", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("state will you", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("state are you", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("state you plan", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("state you reside", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("state you live", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("state you work", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("u s state", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("us state", StringComparison.OrdinalIgnoreCase);
    }

    public static string? TryGetStateAbbreviation(string? stateName)
    {
        if (string.IsNullOrWhiteSpace(stateName)) return null;
        return stateName.Trim().ToLowerInvariant() switch
        {
            "alabama" => "AL", "alaska" => "AK", "arizona" => "AZ", "arkansas" => "AR",
            "california" => "CA", "colorado" => "CO", "connecticut" => "CT", "delaware" => "DE",
            "district of columbia" => "DC", "florida" => "FL", "georgia" => "GA", "hawaii" => "HI",
            "idaho" => "ID", "illinois" => "IL", "indiana" => "IN", "iowa" => "IA",
            "kansas" => "KS", "kentucky" => "KY", "louisiana" => "LA", "maine" => "ME",
            "maryland" => "MD", "massachusetts" => "MA", "michigan" => "MI", "minnesota" => "MN",
            "mississippi" => "MS", "missouri" => "MO", "montana" => "MT", "nebraska" => "NE",
            "nevada" => "NV", "new hampshire" => "NH", "new jersey" => "NJ", "new mexico" => "NM",
            "new york" => "NY", "north carolina" => "NC", "north dakota" => "ND", "ohio" => "OH",
            "oklahoma" => "OK", "oregon" => "OR", "pennsylvania" => "PA", "rhode island" => "RI",
            "south carolina" => "SC", "south dakota" => "SD", "tennessee" => "TN", "texas" => "TX",
            "utah" => "UT", "vermont" => "VT", "virginia" => "VA", "washington" => "WA",
            "west virginia" => "WV", "wisconsin" => "WI", "wyoming" => "WY",
            _ => null
        };
    }

    private static string? ExtractCityState(string? residence)
    {
        if (string.IsNullOrWhiteSpace(residence)) return null;
        var match = Regex.Match(residence, @"^\s*(?<city>[^,]+),\s*(?<state>[A-Za-z]{2})\b");
        return match.Success
            ? $"{match.Groups["city"].Value.Trim()}, {match.Groups["state"].Value.ToUpperInvariant()}"
            : null;
    }

    private static string? ExtractCityName(string? residence)
    {
        if (string.IsNullOrWhiteSpace(residence)) return null;
        var comma = residence.IndexOf(',');
        return comma > 0 ? residence[..comma].Trim() : null;
    }

    public static string? TryExpandStateAbbreviation(string? abbrev)
    {
        if (string.IsNullOrWhiteSpace(abbrev)) return null;
        return abbrev.Trim().ToUpperInvariant() switch
        {
            "AL" => "Alabama", "AK" => "Alaska", "AZ" => "Arizona", "AR" => "Arkansas",
            "CA" => "California", "CO" => "Colorado", "CT" => "Connecticut", "DE" => "Delaware",
            "DC" => "District of Columbia", "FL" => "Florida", "GA" => "Georgia", "HI" => "Hawaii",
            "ID" => "Idaho", "IL" => "Illinois", "IN" => "Indiana", "IA" => "Iowa",
            "KS" => "Kansas", "KY" => "Kentucky", "LA" => "Louisiana", "ME" => "Maine",
            "MD" => "Maryland", "MA" => "Massachusetts", "MI" => "Michigan", "MN" => "Minnesota",
            "MS" => "Mississippi", "MO" => "Missouri", "MT" => "Montana", "NE" => "Nebraska",
            "NV" => "Nevada", "NH" => "New Hampshire", "NJ" => "New Jersey", "NM" => "New Mexico",
            "NY" => "New York", "NC" => "North Carolina", "ND" => "North Dakota", "OH" => "Ohio",
            "OK" => "Oklahoma", "OR" => "Oregon", "PA" => "Pennsylvania", "RI" => "Rhode Island",
            "SC" => "South Carolina", "SD" => "South Dakota", "TN" => "Tennessee", "TX" => "Texas",
            "UT" => "Utah", "VT" => "Vermont", "VA" => "Virginia", "WA" => "Washington",
            "WV" => "West Virginia", "WI" => "Wisconsin", "WY" => "Wyoming",
            _ => null
        };
    }

    private static string? ExtractStateName(string? residence)
    {
        if (string.IsNullOrWhiteSpace(residence)) return null;
        var match = Regex.Match(residence, @",\s*([A-Za-z]{2})\b");
        if (!match.Success) return null;
        return TryExpandStateAbbreviation(match.Groups[1].Value) ?? match.Groups[1].Value;
    }

    private static bool ContainsAll(string text, params string[] words) =>
        words.All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static bool ContainsWord(string text, string word) =>
        Regex.IsMatch(text, $@"\b{Regex.Escape(word)}\b", RegexOptions.IgnoreCase);

    public static bool IsReferralSourceQuestion(string? question)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return false;
        }

        var normalized = Normalize(question);
        if (normalized.Contains("referred by", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("who referred", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("employee referral", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("referral name", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("name of the person", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("referrer", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return normalized.Contains("about us", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("how did you hear", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("how did you learn about", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("how did you find out about", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("where did you hear", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("where did you learn about", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("referral source", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("application source", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("job source", StringComparison.OrdinalIgnoreCase) ||
               Regex.IsMatch(
                   normalized,
                   @"\b(?:how|where)\s+did\s+you\s+(?:\w+\s+){0,3}(?:hear|learn|find(?:\s+out)?|discover|come\s+across)\s+(?:about|of|this|the|our|us)\b",
                   RegexOptions.IgnoreCase) ||
               Regex.IsMatch(
                   normalized,
                   @"\b(?:how|where)\s+did\s+you\s+(?:\w+\s+){0,3}(?:hear|learn|find|discover|come\s+across)\b.*\b(?:role|job|position|opportunity|opening|employer|company)\b",
                   RegexOptions.IgnoreCase);
    }

    private static string Normalize(string text) =>
        Regex.Replace(text, @"[^\p{L}\p{N}]+", " ").Trim();
}
