// Shared profile normalization & semantic question-to-answer matcher
// Ported from Shared/PersonalProfile.cs & LinkedIn/LocalModelAnswerAssistant.cs

(function (global) {
  const STATE_ABBR_TO_NAME = {
    AL: "Alabama", AK: "Alaska", AZ: "Arizona", AR: "Arkansas", CA: "California",
    CO: "Colorado", CT: "Connecticut", DE: "Delaware", FL: "Florida", GA: "Georgia",
    HI: "Hawaii", ID: "Idaho", IL: "Illinois", IN: "Indiana", IA: "Iowa",
    KS: "Kansas", KY: "Kentucky", LA: "Louisiana", ME: "Maine", MD: "Maryland",
    MA: "Massachusetts", MI: "Michigan", MN: "Minnesota", MS: "Mississippi", MO: "Missouri",
    MT: "Montana", NE: "Nebraska", NV: "Nevada", NH: "New Hampshire", NJ: "New Jersey",
    NM: "New Mexico", NY: "New York", NC: "North Carolina", ND: "North Dakota", OH: "Ohio",
    OK: "Oklahoma", OR: "Oregon", PA: "Pennsylvania", RI: "Rhode Island", SC: "South Carolina",
    SD: "South Dakota", TN: "Tennessee", TX: "Texas", UT: "Utah", VT: "Vermont",
    VA: "Virginia", WA: "Washington", WV: "West Virginia", WI: "Wisconsin", WY: "Wyoming",
    DC: "District of Columbia"
  };

  const MONTHS_FULL = [
    "January", "February", "March", "April", "May", "June",
    "July", "August", "September", "October", "November", "December"
  ];
  const MONTHS_SHORT = [
    "Jan", "Feb", "Mar", "Apr", "May", "Jun",
    "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"
  ];

  function normalizeText(text) {
    return (text || "")
      .replace(/[’‘`]/g, "'")
      .replace(/[^\p{L}\p{N}]+/gu, " ")
      .trim()
      .toLowerCase();
  }

  function normalizeNoApostrophe(text) {
    return normalizeText((text || "").replace(/['’‘]/g, ""));
  }

  function isPlaceholderText(text) {
    const n = normalizeText(text);
    if (!n) return true;
    const exact = new Set([
      "select", "select one", "select an option", "please select",
      "please select one", "choose", "choose one", "choose an option",
      "none selected", "no options", "loading", "make a selection",
      "type to search", "please select a country", "please select a source",
      "please select a state", "select country", "select state"
    ]);
    return exact.has(n) || n.startsWith("please select ");
  }

  function parsePersonalMarkdown(mdText) {
    const entries = {};
    const workHistory = [];
    let inWorkHistory = false;

    for (const rawLine of (mdText || "").split(/\r?\n/)) {
      const line = rawLine.trim();
      if (/^##\s+Detailed Work History/i.test(line)) {
        inWorkHistory = true;
        continue;
      }
      if (/^##\s+/.test(line)) {
        inWorkHistory = false;
        continue;
      }
      if (!line.startsWith("- ")) continue;

      if (inWorkHistory) {
        const m = line.match(/^\-\s+\*\*(.+?)\*\*\s*\(([^)]+)\):\s*(.+)$/);
        if (m) {
          const item = { company: m[1].trim(), dates: m[2].trim() };
          const rest = m[3];
          const addr = rest.match(/Address\s+`([^`]+)`/);
          if (addr) item.fullAddress = addr[1].trim();
          const sup = rest.match(/Supervisor:\s*`([^`]+)`(?:\s*\(`([^`]+)`\))?/);
          if (sup) {
            item.supervisorName = sup[1].trim();
            if (sup[2]) item.supervisorTitle = sup[2].trim();
          }
          const ph = rest.match(/Phone:\s*`([^`]+)`/);
          if (ph) item.phone = ph[1].trim();
          const mc = rest.match(/May We Contact:\s*`([^`]+)`/);
          if (mc) item.mayContact = mc[1].trim();
          const rfl = rest.match(/Reason for leaving:\s*`([^`]+)`/);
          if (rfl) item.reasonForLeaving = rfl[1].trim();
          if (item.fullAddress) {
            const sp = item.fullAddress.match(/^(.+),\s*([^,]+),\s*([A-Z]{2})\s+(\d{5}(?:-\d{4})?)$/);
            if (sp) {
              item.street = sp[1].trim();
              item.city = sp[2].trim();
              item.stateAbbr = sp[3].trim();
              item.zip = sp[4].trim();
            }
          }
          workHistory.push(item);
          continue;
        }
        inWorkHistory = false;
      }

      const body = line.slice(2);
      const colonIdx = body.indexOf(":");
      if (colonIdx <= 0) continue;
      const key = body.slice(0, colonIdx).trim();
      const val = body.slice(colonIdx + 1).trim();
      if (key) entries[key] = val;
    }

    return { entries, workHistory };
  }

  function buildProfileIndex(profileObj) {
    const rawEntries = (profileObj && profileObj.entries) || {};
    const normMap = new Map();
    for (const [k, v] of Object.entries(rawEntries)) {
      const nk = normalizeText(k);
      if (nk && !normMap.has(nk)) {
        normMap.set(nk, String(v));
      }
    }

    const read = (...keys) => {
      for (const k of keys) {
        const val = normMap.get(normalizeText(k));
        if (val !== undefined && val !== "") return val;
      }
      return "";
    };

    const residence = read("Residence");
    let city = "";
    if (residence.includes(",")) {
      city = residence.split(",")[0].trim();
    }

    const firstName = read("Legal first name", "Preferred first name", "First name") || "Jonathon";
    const lastName = read("Legal last name", "Last name") || "Smith";
    const fullName = read("Full legal name", "Legal name") || `${firstName} ${lastName}`.trim();
    const initials = `${firstName[0] || "J"}${lastName[0] || "S"}`.toUpperCase();

    return {
      rawEntries,
      normMap,
      workHistory: (profileObj && profileObj.workHistory) || [],
      firstName,
      preferredName: read("Preferred name", "Preferred first name") || firstName,
      lastName,
      fullName,
      initials,
      email: read("Email"),
      phone: read("Phone"),
      phoneType: read("Phone Device Type") || "Mobile",
      countryPhoneCode: read("Country Phone Code") || "United States of America (+1)",
      street: read("Address Line 1", "Street address", "Address"),
      city: city || "Navarre",
      state: read("State") || "Florida",
      zip: read("Postal Code", "Postal") || "32566",
      country: read("Country") || "United States",
      residence: residence || "Navarre, FL 32566",
      linkedIn: read("LinkedIn profile URL", "LinkedIn"),
      github: read("GitHub profile URL", "GitHub"),
      website: read("Website", "Personal website", "Website URL"),
      school: read("School") || "Troy University",
      degree: read("Degree") || "Bachelor's Degree",
      major: read("Field of Study", "Discipline") || "Computer Information Systems",
      eduStartMonth: read("Education start month") || "January",
      eduStartYear: read("Education start year") || "2004",
      eduEndMonth: read("Education end month") || "June",
      eduEndYear: read("Education end year", "Graduation year") || "2006",
      gpa: read("GPA") || "3.1",
      certifications: read("Professional certifications"),
      salary: read("Salary expectations") || "$180,000",
      clearanceLevel: read("Security clearance level") || "Top Secret",
      veteranStatus: read("Veteran Status") || "I don't wish to answer",
      race: read("Race/Ethnicity") || "I don't wish to answer",
      gender: read("Gender") || "I don't wish to answer",
      pronouns: read("Pronouns") || "I don't wish to answer",
      sexualOrientation: read("Sexual orientation") || "I don't wish to answer",
      disabilityStatus: read("Disability status") || "I don't wish to answer",
      hispanicLatino: read("Hispanic/Latino") || "I don't wish to answer",
      transgender: read("Transgender identity") || "I don't wish to answer",
      referralSource: read("Referral source", "How did you learn about") || "LinkedIn",
      areaOfExpertise: read("Area of Expertise") || "Engineering-Software",
      currentEmployer: read("Current or most recent employer", "Current employer", "Company name") || "RSAC",
      currentJobTitle: read("Current or most recent job title", "What is your current/most recent job title?", "Current job title") || "Software Engineer",
      travelPercent: read("What percentage of travel are you willing to consider?") || "0%",
      relocate: read("Are you open to relocating?") || "No",
      read
    };
  }

  function getTwoWeeksDate() {
    const d = new Date();
    d.setDate(d.getDate() + 14);
    return d;
  }

  function formatMMDDYYYY(d) {
    const mm = String(d.getMonth() + 1).padStart(2, "0");
    const dd = String(d.getDate()).padStart(2, "0");
    return `${mm}/${dd}/${d.getFullYear()}`;
  }

  function formatYYYYMMDD(d) {
    const mm = String(d.getMonth() + 1).padStart(2, "0");
    const dd = String(d.getDate()).padStart(2, "0");
    return `${d.getFullYear()}-${mm}-${dd}`;
  }

  function answerForQuestion(profile, question, fieldMeta = {}) {
    if (!profile) return null;
    const rawQ = (question || "").trim();
    const n = normalizeText(rawQ);
    const idName = normalizeText(`${fieldMeta.id || ""} ${fieldMeta.name || ""} ${fieldMeta.dataAutomationId || ""}`);

    // 1. Exact personal.md lookup first
    if (n && profile.normMap.has(n)) {
      return profile.normMap.get(n);
    }

    // 2. Password fields (only if user configured password in chrome.storage.local)
    if (fieldMeta.type === "password") {
      return fieldMeta.password || null;
    }

    // 3. Initials & electronic signature / legal attestations
    if (/^(?:your\s+)?initials\d*$/.test(n) || (/\binitials\b/.test(n) && !n.includes("middle"))) {
      return profile.initials;
    }

    if (fieldMeta.type === "checkbox") {
      if (/\b(?:opt out|unsubscribe|do not contact)\b/.test(n)) {
        return null;
      }
      if (!fieldMeta.required && /\b(?:eu|eea|uk|european union|united kingdom)\s+resident\b/.test(n)) {
        return null;
      }
      if (
        /\b(?:i do not want to answer|i do not wish to answer|i don t wish to answer|i do not wish to self identify|decline to self identify|decline to specify)\b/.test(n) ||
        /\b(?:signature|handwritten signature|privacy|policy|terms|conditions|consent|agree|accept|acknowledge|certify|jury waiver|at will|truthful|gdpr|data protection|background check|drug)\b/.test(n) ||
        idName.includes("accept gdpr") ||
        idName.includes("gdpr consent") ||
        idName.includes("createaccountcheckbox") ||
        /^signature\d*$/.test(idName)
      ) {
        return "Yes";
      }
    }

    // Company-agnostic Interview Recording / AI Notetaker consent -> always Yes
    if (/\b(?:interview recording|recording consent|ai notetaker|record and transcribe|consent to be recorded|audio or video recording)\b/.test(n) &&
        !/^(?:opt out|do not record|decline)\b/.test(n)) {
      return "Yes";
    }

    if (
      /\b(?:i have read and agree|i hereby acknowledge|i certify that|at will|truthful|true complete and accurate|acknowledge that i have read|jury waiver|drug screen|drug test|background check|perform the essential|perform the duties|with or without accommodation|use of ai|use artificial intelligence|artificial intelligence ai|automated decision|withdraw your consent|applicant privacy notice|applicant privacy policy|candidate privacy notice|privacy notice|consent to the use)\b/.test(n) &&
      !/^(?:opt out|do not consent|decline)\b/.test(n)
    ) {
      return "Yes";
    }

    // 4. Two weeks start date
    if (
      (/\b(?:date available|available to start|available date|when can you start|earliest start)\b/.test(n) ||
        (/\bstart date\b/.test(n) && !/\b(?:education|employment|work|previous|school|employer)\b/.test(n))) &&
      !idName.includes("education") &&
      !idName.includes("experience")
    ) {
      const twoWeeks = getTwoWeeksDate();
      if (/\bmonth\b/.test(n) || idName.endsWith("month")) return MONTHS_FULL[twoWeeks.getMonth()];
      if (/\bday\b/.test(n) || idName.endsWith("date") || idName.endsWith("day")) return String(twoWeeks.getDate());
      if (/\byear\b/.test(n) || idName.endsWith("year")) return String(twoWeeks.getFullYear());
      if (fieldMeta.type === "date") return formatYYYYMMDD(twoWeeks);
      return formatMMDDYYYY(twoWeeks);
    }

    // 4b. Current date (sign-off / Form CC-305 Disability / Signature Date / Today's Date)
    if (
      (n === "date" || /^(?:today s date|todays date|current date|date signed|signature date|date of signature|sign date)$/.test(n)) &&
      !idName.includes("birth") &&
      !idName.includes("education") &&
      !idName.includes("experience") &&
      !idName.includes("start") &&
      !idName.includes("end")
    ) {
      const today = new Date();
      if (fieldMeta.type === "date") return formatYYYYMMDD(today);
      return formatMMDDYYYY(today);
    }

    // Optional internal Employee ID (e.g. Form CC-305 "Employee ID (if applicable)") -> leave blank
    if (/\bemployee\s*id\b/.test(n) || idName.includes("employeeid")) {
      return null;
    }

    if (/\b(?:notice period)\b/.test(n)) return "2 weeks";

    // 5. Contact & Identity
    if (
      idName.includes("personprofilefields login") ||
      /^(?:login|username|email login|username or email address)$/.test(n)
    ) {
      return profile.email;
    }
    if (
      fieldMeta.type === "email" ||
      n === "email" ||
      n === "e mail" ||
      n === "e mail address" ||
      n === "email address" ||
      idName === "email" ||
      idName.includes("css loginname") ||
      idName.includes("personprofilefields email")
    ) {
      return profile.email;
    }

    if (/\b(?:phone country code|country phone code|country code)\b/.test(n) || idName.includes("countrycode") || idName === "rcf3601") {
      return profile.countryPhoneCode;
    }
    if (/\b(?:phone device type|phone type|device type)\b/.test(n) ||
        idName.includes("phonetype") ||
        idName.includes("phone device") ||
        idName.includes("phonedevice") ||
        idName.includes("devicetype")) {
      return profile.phoneType;
    }
    if (
      (fieldMeta.type === "tel" ||
        n === "phone" ||
        n === "number" ||
        n === "phone number" ||
        n === "mobile number" ||
        n === "telephone" ||
        idName.includes("phonenumber") ||
        idName.includes("css phonenumber") ||
        idName === "rcf3602") &&
      !/\b(?:sms|text message|consent|employer|supervisor|reference|source)\b/.test(n)
    ) {
      return profile.phone;
    }

    if (/\b(?:sms|text message)\b/.test(n) && /\b(?:consent|opt in|receive|agree|communication|updates)\b/.test(n)) {
      return "Yes";
    }

    if (/\b(?:preferred first name|preferred name)\b/.test(n)) return profile.preferredName;
    if (/\b(?:legal first name|first name)\b/.test(n) && !/\b(?:reference|supervisor|referral|relative)\b/.test(n)) return profile.firstName;
    if (/\b(?:legal last name|last name|surname|family name)\b/.test(n) && !/\b(?:reference|supervisor|referral|relative)\b/.test(n)) return profile.lastName;
    if (/^(?:full name|your name|legal name|full legal name|name)$/.test(n) && !/\b(?:company|employer|school|supervisor|referral|certification)\b/.test(n)) {
      return profile.fullName;
    }

    // 6. Address (excluding Education/Employer sub-blocks)
    if (!/\b(?:school|education|employer|company|work history|office|headquarters)\b/.test(n) && !idName.includes("education")) {
      if (idName.includes("addresstype") || (n === "type" && fieldMeta.sectionHint && /address/i.test(fieldMeta.sectionHint))) {
        return "Home";
      }
      if (idName.includes("addressstreet1") || /^(?:address|address line 1|street address|current address line 1|street)$/.test(n)) {
        return profile.street;
      }
      if (idName.includes("addresscity") || n === "city") {
        return profile.city;
      }
      if (idName.includes("addressstate") || /^(?:state|state province|province)$/.test(n)) {
        return profile.state;
      }
      if (idName.includes("addresszip") || /\b(?:zip|postal code|zip code|zip postal code|primary residence)\b/.test(n)) {
        return profile.zip;
      }
      if (idName.includes("addresscountry") || n === "country") {
        return profile.country;
      }
      if (/\b(?:current location|residence)\b/.test(n)) {
        return `US - ${profile.state}`;
      }
    }

    if (/\btime zone\b/.test(n) || idName === "rcf3077") {
      return "Central Standard Time";
    }

    // 7. Links & Open Source / Technical Stack / Interview Accommodations
    if (/\b(?:open source|oss|public repos?|code samples?)\b/.test(n) && /\b(?:link|links|share|url|project|projects|contribution|contributions|repo|own)\b/.test(n)) {
      return "https://github.com/coffeeslayer/job-applicator";
    }
    if (/\blinkedin\b/.test(n)) return profile.linkedIn;
    if (/\bgithub\b/.test(n)) return profile.github;
    if (/\b(?:website|portfolio|personal site)\b/.test(n)) return profile.website;
    if (/\b(?:primary programming language|main programming language|preferred programming language|programming language and or framework)\b/.test(n) &&
        !fieldMeta.isYesNo && !/^(?:is|are|do|does)\b/.test(n)) {
      return ".Net, TypeScript";
    }
    if (/\b(?:adjustments?|accommodations?)\b/.test(n) && /\b(?:interview|hiring|assist you|accessible|inclusive)\b/.test(n)) {
      return "None";
    }

    // 8. Referral / Source
    if (/\b(?:how did you hear|how did you learn|source|referred by|hear about this role|hear about us)\b/.test(n) && !/\b(?:name|email|phone)\b/.test(n)) {
      return profile.referralSource;
    }
    if (/^please specify$/.test(n) || /\bif other please specify\b/.test(n)) {
      return profile.referralSource;
    }
    if (/\b(?:referred by a|employee referral)\b/.test(n) && /\b(?:name|enter)\b/.test(n)) {
      return "N/A";
    }

    // 9. Work Authorization, Citizenship, Sponsorship, Age, OFAC/Sanctioned Countries
    if (/\b(?:cuba|iran|north korea|syria|crimea|luhansk|donetsk|sanctioned countr|embargoed countr|ofac)\b/.test(n)) return "No";
    if (/\b(?:18 years|at least 18|over 18|18 or older|legal age to work|age of majority)\b/.test(n)) return "Yes";
    if (/\b(?:work permit|if not 18)\b/.test(n)) return "Not Applicable";
    if (/\b(?:opt|optional practical training)\b/.test(n)) return "N/A";
    // IMPORTANT: Check "authorized/eligible to work ... WITHOUT visa sponsorship/EAD" BEFORE generic sponsorship -> No!
    if (/\b(?:authorized to work|legally authorized|eligible to work|legally permitted to work|right to work|unrestricted.*work)\b/.test(n) &&
        /\bwithout\b/.test(n)) {
      return "Yes";
    }
    if (/\b(?:sponsorship|visa transfer|h 1b|immigration sponsorship|immigration support|require employer support|require.*support.*work)\b/.test(n)) return "No";
    if (/\b(?:located|based|reside|residing|live|living)\s+in\s+(?:the\s+)?(?:us|u s|usa|united states)\b/.test(n)) return "Yes";
    if (/\b(?:authorized to work|legally authorized|eligible to work|legally permitted to work|right to work|u s citizen|us citizen|u s person|us person|citizenship status|proof of u s citizenship|work authorization)\b/.test(n)) {
      if (/\bcitizenship status\b/.test(n) || idName.includes("visastatus")) return "US Citizen";
      return "Yes";
    }

    // 10. Clearance, Expertise, Travel, Relocation, Salary, Certifications
    if (/\b(?:clearance type|clearance level|active security clearance|highest level of us government security clearance|security clearance)\b/.test(n)) {
      if (fieldMeta.isYesNo) return "Yes";
      return profile.clearanceLevel;
    }
    if (/\b(?:area of expertise)\b/.test(n) || idName.includes("currentposition")) {
      return profile.areaOfExpertise;
    }
    if (/\b(?:percentage of travel|willing to travel|travel)\b/.test(n)) {
      return profile.travelPercent;
    }
    if (/\brelocat/.test(n)) {
      return profile.relocate;
    }
    if (/\b(?:salary|compensation|base pay|desired pay)\b/.test(n)) {
      if (fieldMeta.digitsOnly || fieldMeta.type === "number") return "180000";
      return profile.salary;
    }
    if (/\b(?:certification|licenses)\b/.test(n)) {
      return profile.certifications;
    }

    // 11. Prior employment, Relatives, Non-compete, Gov/Military, Separation, Background
    if (/\b(?:non ?compet\w*|non ?solicit\w*|non ?disclos\w*|non ?interference|fair competition|restrictive covenant|restriction on your activities|post employment restriction\w*|employment agreements?|employment obligations|subject to.*agreement|bound by.*agreement|conflict of interest|client partner or competitor|competitor of)\b/.test(n)) return "No";
    if (/\b(?:involuntarily separated|resigned in lieu|terminated for cause|debarred|excluded from.*(?:federal|healthcare|medicare|medicaid)|oig)\b/.test(n)) return "No";
    if (/\b(?:if yes please provide|if yes list names|if yes to the previous|if no please put|if no please answer)\b/.test(n)) return "not applicable";
    if (/\b(?:written discipline|not meeting minimum expectations)\b/.test(n)) return "N/A Not a current Team Member";
    if (/\b(?:government entity|government agency|government employer|employed by a government|employed by any.*government|federal state or local|executive branch|government employee|military personnel|federal government employee|public sector)\b/.test(n)) return "No";
    if (!/\b(?:referred by|related to|relative|family member|i currently work here)\b/.test(n) &&
        (/\b(?:previously worked|worked previously|ever worked|worked at|worked for|consulted for|ever been employed|previously employed|previously been employed|currently employed|current employee|former employee|rehire)\b/.test(n) ||
         /\b(?:current|former|ex|prior|previous)\b(?:\s+\w+){0,12}\s+\b(?:employee|employees|contractor|worker|intern|associate|team member)\b/.test(n))) return "No";
    if (/\b(?:relatives?|family members?|related to|personal relationship)\b/.test(n) ||
        /\b(?:close friends?|household)\b.*\b(?:employed|work(?:ing)?\s+(?:at|for))\b/.test(n)) return "No";
    if (/\b(?:pled guilty|convicted|arrested|criminal|felony|misdemeanor|civil action|intentional tort|breach of trust|money laundering|controlled substances|pretrial diversion|misappropriation|forfeited bond|license.*revoked)\b/.test(n)) return "No";
    if (/\b(?:late arrivals|times disciplined|disciplinary)\b/.test(n)) return "0";
    if (/\b(?:reliable internet|25 mbps|ethernet cable|hotspot|high speed internet|home office|comfortable working remote|willing to work remote)\b/.test(n)) return "Yes";
    if (/\b(?:willing to commute|willing to work onsite|work onsite|in office|hybrid schedule|future job openings|email me about future)\b/.test(n)) return "No";

    // 12. Education
    if (/\b(?:highest level of education|degree)\b/.test(n)) return profile.degree;
    if (/\b(?:school|university|college|institution)\b/.test(n) && !/\b(?:high school)\b/.test(n)) return profile.school;
    if (/\b(?:major|field of study|area of study|discipline)\b/.test(n)) return profile.major;
    if (/\b(?:did you graduate|graduated)\b/.test(n)) return "Yes";
    if (/\bgpa\b/.test(n)) return profile.gpa;

    if (/\b(?:current|most recent)\b.*\b(?:employer|company|organization)\b/.test(n) &&
        !/\b(?:non compete|non solicitation|restrictive|agreement|previously|ever|worked|employed|contact|may we|supervisor|phone|address)\b/.test(n)) {
      return profile.currentEmployer;
    }
    if (/\b(?:current|most recent)\b.*\b(?:job title|title|role|position)\b/.test(n) &&
        !/\b(?:supervisor|manager|reference|target|desired|applying)\b/.test(n)) {
      return profile.currentJobTitle;
    }

    // 13. Experience years
    if (/\b(?:years of (?:relevant )?(?:professional |work |software |engineering )?experience|total years of (?:professional )?experience|how many years of (?:relevant )?(?:professional )?experience)\b/.test(n) &&
        !/\b(?:go\b|golang|rust|ruby|php|scala|kotlin|swift|ios|android|salesforce|sap|postgresql|postgres|azure openai|pre sales)\b/.test(n)) {
      if (fieldMeta.isYesNo) return "Yes";
      return "15+";
    }
    if (/\b(?:18 20 years|12 years|5 years|3 5 years|cloud database|aws eks aurora|software engineering experience|related technology experience)\b/.test(n)) {
      if (fieldMeta.isYesNo) return "Yes";
      return "15";
    }

    // 14. EEO (Gender, Race, Hispanic, Veteran, Disability, Pronouns, Sexual Orientation, Transgender) -> always Decline
    if (/\b(?:sexual orientation)\b/.test(n)) return profile.sexualOrientation;
    if (/\b(?:transgender)\b/.test(n)) return profile.transgender;
    if (/\b(?:pronouns)\b/.test(n)) return profile.pronouns;
    if (/\b(?:hispanic|latino)\b/.test(n) && !/\brace\b/.test(n)) {
      if (fieldMeta.isYesNo) return "No";
      return profile.hispanicLatino;
    }
    if (/\b(?:race|ethnicity)\b/.test(n) || idName.includes("race") || idName.includes("ethnicity")) return profile.race;
    if (/\b(?:gender|sex)\b/.test(n) && !/\b(?:transgender|sexual orientation)\b/.test(n)) return profile.gender;
    if (/\b(?:veteran)\b/.test(n) || idName.includes("veteran")) return profile.veteranStatus;
    if (/\b(?:disability)\b/.test(n) || idName.includes("disability")) return profile.disabilityStatus;

    // 15. Loose fuzzy lookup against personal.md (Jaccard >= 0.55) for reworded questions
    if (n && n.split(" ").length >= 4 && !/^\s*why\s+(?:do\s+you\s+want|are\s+you\s+interested|this\s+company|\w+\s*$)/.test(n)) {
      const stop = new Set(["the", "a", "an", "to", "of", "in", "for", "on", "at", "by", "or", "and", "is", "are", "you", "your", "do", "does", "be", "with", "this", "that", "as", "from", "will", "have", "any"]);
      const qTokens = new Set(n.split(" ").filter(t => t.length >= 2 && !stop.has(t)));
      if (qTokens.size >= 3) {
        let bestScore = 0;
        let bestVal = null;
        for (const [k, v] of profile.normMap.entries()) {
          if (!v || k.split(" ").length < 4) continue;
          if (/^\s*why\s+/.test(k)) continue;
          const kTokens = new Set(k.split(" ").filter(t => t.length >= 2 && !stop.has(t)));
          if (kTokens.size < 3) continue;
          let inter = 0;
          for (const t of qTokens) if (kTokens.has(t)) inter++;
          const union = qTokens.size + kTokens.size - inter;
          const score = union > 0 ? inter / union : 0;
          if (score > bestScore) {
            bestScore = score;
            bestVal = v;
          }
        }
        if (bestScore >= 0.55 && bestVal) {
          return bestVal;
        }
      }
    }

    // 16. Loose Yes/No heuristic for choice controls (dropdowns, radios, toggles) so the user can review/override
    if (fieldMeta.isYesNo || fieldMeta.isSelectLike || fieldMeta.type === "radio") {
      if (/\b(?:high school|ged|bachelor|college degree|four year degree)\b/.test(n)) return "Yes";
      if (/\b(?:within the last|have you ever|have you been|do you know anyone|are you currently employed by|are you subject to|do you have any (?:agreement|restriction|conflict))\b/.test(n)) {
        return "No";
      }
      if (/^(?:do you have|are you able|are you comfortable|are you willing|can you|do you possess|do you hold|do you agree|do you consent)\b/.test(n) &&
          !/\b(?:agreement|restriction|conflict|relative|family|sponsor|visa|relocat|commute|onsite|in office|hybrid|travel|criminal|convict|felony|debar|exclud|govern|former|previously)\b/.test(n)) {
        return "Yes";
      }
    }

    return null;
  }

  function answersEqual(answer, optionText, question = "") {
    const a = normalizeText(answer);
    const o = normalizeText(optionText);
    if (!a || !o || isPlaceholderText(optionText)) return false;

    const aNoApos = normalizeNoApostrophe(answer);
    const oNoApos = normalizeNoApostrophe(optionText);
    if (a === o || aNoApos === oNoApos) return true;

    // Yes / Agree / Consent / Acknowledge / Accept
    if ((a === "yes" || a === "agree" || a === "true" || a === "acknowledge") &&
        (o === "yes" || o.startsWith("yes ") ||
         o === "i agree" || o === "agree" || o.startsWith("i agree ") ||
         o === "i confirm" || o === "confirm" || o.startsWith("i confirm ") ||
         o === "i consent" || o === "consent" || o.startsWith("i consent ") ||
         o === "i acknowledge" || o === "acknowledge" || o === "acknowledged" || o.startsWith("i acknowledge ") || o.startsWith("acknowledge ") ||
         o === "i accept" || o === "accept" || o.startsWith("i accept "))) {
      return true;
    }

    // No
    if (a === "no" &&
        !o.includes("identify as a veteran") &&
        (o === "no" || o.startsWith("no ") || o.includes("never worked") || o.includes("not previously") || o.includes("not a veteran") || o.includes("not a protected veteran") || o.includes("have not been employed") || o.includes("don t have an agreement") || o.includes("do not have an agreement") || o.includes("do not require"))) {
      return true;
    }

    // Not Applicable / N/A
    if ((a === "not applicable" || a === "n a") &&
        (o === "not applicable" || o === "n a" || o.startsWith("n a ") || o.startsWith("not applicable"))) {
      return true;
    }

    // Work Authorization long iCIMS text
    if (/\b(?:work authorization|authorized to work)\b/i.test(question) &&
        (a === "yes" || a.includes("us citizen") || a.includes("authorized")) &&
        /authorized to work/i.test(optionText) &&
        !/not authorized/i.test(optionText) &&
        (/do not require sponsorship|without sponsorship|no sponsorship/i.test(optionText) || !/require sponsorship/i.test(optionText))) {
      return true;
    }

    // US Citizen
    if ((a === "yes" || a === "us citizen" || a === "u s citizen") &&
        (o === "us citizen" || o === "u s citizen" || o.startsWith("us citizen "))) {
      return true;
    }

    // Top Secret <-> TS
    if (a === "top secret" && (o === "ts" || o === "top secret" || o.startsWith("top secret "))) return true;

    // Country / Phone Country Code (avoid Minor Outlying / Virgin Islands)
    if ((a.includes("united states") || a === "us") &&
        o.includes("united states") &&
        !o.includes("minor outlying") &&
        !o.includes("virgin islands")) {
      return true;
    }

    // Degree
    if ((aNoApos === "bachelors degree" || aNoApos === "bachelor of science" || aNoApos === "bs") &&
        (oNoApos === "bachelors degree" || oNoApos === "bs" || oNoApos === "bachelor of science" ||
         oNoApos === "undergraduate degree bachelors" || oNoApos.includes("bachelor"))) {
      return true;
    }

    // Major / Field of study
    if (a.includes("computer information systems") &&
        (o.includes("computer information") || o.includes("computer info") || o.includes("computer science"))) {
      return true;
    }

    // Race
    if ((a === "white" || a.startsWith("white ")) && /\bwhite\b/.test(o)) return true;

    // Gender
    if (a === "male" && (o === "male" || o === "man")) return true;

    // Veteran
    if ((a.includes("not a veteran") || a.includes("not a protected veteran")) &&
        !o.includes("identify as a veteran") &&
        (o === "no" || o.includes("not a veteran") || o.includes("not a protected veteran"))) {
      return true;
    }

    // Decline / Prefer not to answer / Opt Out (use apostrophe-stripped text so "don't" matches "dont")
    const isDeclineText = (txt) =>
      txt.includes("dont wish") ||
      txt.includes("do not wish") ||
      txt.includes("do not want") ||
      txt.includes("dont want") ||
      txt.includes("not wish to") ||
      txt.includes("wish not to") ||
      txt.includes("prefer not") ||
      txt.includes("rather not") ||
      txt.includes("decline") ||
      txt.includes("choose not") ||
      txt.includes("do not disclose") ||
      txt.includes("dont disclose") ||
      txt.includes("do not provide") ||
      txt.includes("undisclosed") ||
      txt.includes("not disclosed") ||
      txt === "opt out" ||
      txt === "no response";
    if (isDeclineText(aNoApos) && isDeclineText(oNoApos)) {
      return true;
    }

    // Time Zone
    if (a.includes("central") && o.includes("central")) return true;

    // Referral source (LinkedIn -> Internet - LinkedIn or LinkedIn or Job Board)
    if (a === "linkedin" && (o === "linkedin" || o.includes("linkedin"))) return true;

    // Numeric years experience matching (e.g. "15+" -> "15+", "15+ years", "15 or more", "Over 15")
    const rawA = String(answer || "").trim();
    const rawO = String(optionText || "").trim();
    if (/^15\+?$/.test(rawA)) {
      if (/^(?:15\+|15\s*\+\s*years?|15\s+or\s+more(?:\s+years?)?|more\s+than\s+15(?:\s+years?)?|over\s+15(?:\s+years?)?)$/i.test(rawO)) {
        return true;
      }
      if (/^(?:10\+|10\s*\+\s*years?|10\s*(?:-|to)\s*15(?:\s+years?)?)$/i.test(rawO) && !rawA.includes("+")) {
        return true;
      }
    }

    // Phone device type synonyms (Mobile <-> Mobile Phone / Cell / Cellular / Home Cellular)
    if (/\b(?:phone|device)\b/i.test(question) &&
        (a === "mobile" || a === "mobile phone" || a === "cell" || a === "cell phone" || a === "cellular" || a === "home cellular") &&
        (o === "mobile" || o === "mobile phone" || o === "cell" || o === "cell phone" || o === "cellular" || o === "home cellular")) {
      return true;
    }

    // Month matching (January <-> Jan <-> 1)
    const mIdx = MONTHS_FULL.findIndex(m => m.toLowerCase() === a);
    if (mIdx >= 0) {
      if (o === MONTHS_SHORT[mIdx].toLowerCase() || o === String(mIdx + 1) || o === String(mIdx + 1).padStart(2, "0")) {
        return true;
      }
    }

    return false;
  }

  global.JobApplicatorMatcher = {
    STATE_ABBR_TO_NAME,
    MONTHS_FULL,
    MONTHS_SHORT,
    normalizeText,
    isPlaceholderText,
    parsePersonalMarkdown,
    buildProfileIndex,
    getTwoWeeksDate,
    formatMMDDYYYY,
    formatYYYYMMDD,
    answerForQuestion,
    answersEqual
  };
})(window);
