# Job Applicator Autofill (Chrome Extension)

A personal Manifest V3 Chrome Extension that autofills job applications right in your regular Chrome browser — including **iCIMS** (top-level pages, `#icims_content_iframe`, and double-nested `#icims_formFrame` IForms), **Greenhouse**, **Ashby**, **Lever**, **Workday**, **Dropbox**, and general ATS forms — backed by your `personal.md`.

Because it runs as a human-in-the-loop helper inside your real Chrome profile, you don't run into automated Playwright browser fingerprints, and you stay in full control to review every field and click **Submit / Next** yourself.

## Features
- **Automatic Per-Job Resume Tailoring & Upload** *(via local `ResumeTailorBridge`)*:
  - Captures the Job Title, Company, and Job Description automatically as you view job postings (including inside iCIMS iframes) so the JD is already cached when you reach the Create Account / Upload Resume step.
  - Calls the local `ResumeTailorBridge` (`http://127.0.0.1:17420`), which reuses `Shared/ResumeTailor.cs` (`experience-bank.md` + your `.env` Gemini/local LLM + 2-page PDF renderer + `tailored-resumes/` archive) and attaches the tailored PDF directly into the `<input type="file">` (including hidden iCIMS / Workday upload inputs) — then automatically snaps iCIMS's resume-parsed address back to `Navarre, FL`.
- **Auto-fill on load for Login / Create Account screens** *(toggleable in popup)*: Automatically fills email/login, password + confirm password, iCIMS email-gate US phone country code & phone number, and privacy/GDPR/terms checkboxes the moment you land on a job portal sign-in or create-account screen (including SPA switches like Workday's **Create Account** view and iCIMS nested iframes). Scoped strictly to job/ATS portals so it never touches non-job sites.
- **All-frame support (`all_frames: true`)**: Scans and fills fields inside nested iframes (`#icims_content_iframe` and `#icims_formFrame`), lazy-loaded `_icimsDropdown` / ARIA comboboxes, `#dropdown` phone country code selectors, multi-selects, radio groups, checkboxes, and React/Vue controlled inputs.
- **Cascading second pass**: Re-scans after 700ms so dynamically revealed conditional questions (like State after Country, or follow-up questions after Yes/No) are filled automatically.
- **Built-in profile rules**:
  - **2-weeks start date**: Any "when can you start" / "Date Available to Start" question (single date input or split Month/Day/Year) is computed dynamically as 14 days from today.
  - **Resume-parsed address fixer**: Overrides resume-parsed `San Francisco, California` back to `2601 Stormy Circle, Navarre, FL 32566` (toggleable in popup).
  - **Education & Work History**: Clicking **Fill + Work History & Education** fills Troy University (`January 2004`–`June 2006`, GPA `3.1`), removes any bogus `COMPTIA` education row, and fills all 6 employers from `personal.md` (RSAC, Allata, SkyBridge Tactical, Bering Straits, Alabama College of Osteopathic Medicine, DSCI).
  - **GDPR / privacy consent**: Re-dispatches `input`/`change` events so disabled `Next`/`Continue` buttons unlock.
  - **Missing required highlight**: Any required (`*`) field the extension couldn't answer is highlighted in amber and listed in the popup.
- **Safe by design**: Never clicks `Submit`/`Next` automatically, never interacts with CAPTCHAs, and never hardcodes passwords in files (optional portal password is saved locally in `chrome.storage.local` only).

## Install in Chrome (Load Unpacked)
1. Open Chrome and navigate to `chrome://extensions`.
2. Turn on **Developer mode** (toggle in the top-right corner).
3. Click **Load unpacked**.
4. Select this folder:
   ```
   c:\Users\18502\Documents\Repos\Job Applicator\ChromeExtension
   ```
5. *(Optional)* Click the puzzle-piece icon in Chrome's toolbar and pin **Job Applicator Autofill**.

## How to Use
- **Floating HUD bar**: On supported ATS / job application pages, click **⚡ Fill Form** (or **📋 Work/Edu** on Employment Application / IForm pages) in the bottom-right pill.
- **Keyboard shortcut**: Press **`Alt+Shift+F`** on any tab to fill all frames immediately.
- **Extension popup**: Click the toolbar icon to run a fill, see which fields were filled and which required fields still need your input, toggle options, or save an optional local portal password.

## Updating Your Profile from `personal.md`
You have two ways to keep the extension synced with `personal.md`:
1. **In the popup (no reload needed)**: Click **Import personal.md** and pick `c:\Users\18502\Documents\Repos\Job Applicator\personal.md`.
2. **Via PowerShell (updates bundled `default-profile.json`)**:
   ```powershell
   .\ChromeExtension\sync-profile.ps1
   ```
   Then click the reload icon on the extension card in `chrome://extensions`.
