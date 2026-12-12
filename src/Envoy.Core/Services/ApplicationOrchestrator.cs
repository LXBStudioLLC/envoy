using Envoy.Core.Configuration;
using Envoy.Core.Models;
using Microsoft.Extensions.Logging;

namespace Envoy.Core.Services;

public class ApplicationOrchestrator
{
    private readonly ResumeParserService _parser;
    private readonly TailoringEngine _tailoring;
    private readonly CdpBrowserService _browser;
    private readonly TemplateEngine _templates;
    private readonly GenericFormFiller _genericFiller;
    private readonly IResumePdfGenerator _pdfGenerator;
    private readonly IProfileRepository _profileRepo;
    private readonly ITailoredProfileRepository _tailoredRepo;
    private readonly IApplicationLogRepository _logRepo;
    private readonly IJobEventRepository _eventRepo;
    private readonly IBrowserLauncher _browserLauncher;
    private readonly IAnswerBankRepository? _answerBank;
    private readonly EnvoySettings _settings;
    private readonly ILogger<ApplicationOrchestrator> _log;

    public ApplicationOrchestrator(
        ResumeParserService parser,
        TailoringEngine tailoring,
        CdpBrowserService browser,
        TemplateEngine templates,
        GenericFormFiller genericFiller,
        IResumePdfGenerator pdfGenerator,
        IProfileRepository profileRepo,
        ITailoredProfileRepository tailoredRepo,
        IApplicationLogRepository logRepo,
        IJobEventRepository eventRepo,
        IBrowserLauncher browserLauncher,
        EnvoySettings settings,
        ILogger<ApplicationOrchestrator> log,
        IAnswerBankRepository? answerBank = null)
    {
        _parser = parser;
        _tailoring = tailoring;
        _browser = browser;
        _templates = templates;
        _genericFiller = genericFiller;
        _pdfGenerator = pdfGenerator;
        _profileRepo = profileRepo;
        _tailoredRepo = tailoredRepo;
        _logRepo = logRepo;
        _eventRepo = eventRepo;
        _browserLauncher = browserLauncher;
        _settings = settings;
        _log = log;
        _answerBank = answerBank;
    }

    public async Task<MasterProfile> ImportResumeAsync(string pdfPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(pdfPath))
            throw new ArgumentException("Resume path is empty.", nameof(pdfPath));
        if (!File.Exists(pdfPath))
            throw new FileNotFoundException($"Resume not found at {pdfPath}", pdfPath);
        if (!pdfPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only .pdf resumes are supported.", nameof(pdfPath));

        var profile = await _parser.ParseAsync(pdfPath, ct);
        await _profileRepo.AddAsync(profile, ct);
        return profile;
    }

    /// <summary>
    /// A prepared page held open from the prepare phase so the submit phase
    /// can reuse it (APP-03 session continuity). Canonical URL key guards the
    /// reuse; cleared after consumption, abandonment, or captcha hand-off.
    /// </summary>
    private sealed record PreparedPage(string CanonicalKey, string TargetId);
    private PreparedPage? _preparedPage;

    private static string CanonicalFor(string? url) =>
        PostingKey.For(url, null, null);

    /// <summary>Review fix (#3): the page's FINAL url after navigation — the
    /// url a redirect may have changed. Falls back to the requested url when
    /// the page url cannot be read (never breaks the flow on a transport
    /// hiccup; the fallback is the conservative pre-review behavior).</summary>
    private async Task<string> LivePageUrlOrFallbackAsync(string fallback, CancellationToken ct)
    {
        try
        {
            var live = await _browser.GetPageUrlAsync(ct);
            return string.IsNullOrWhiteSpace(live) ? fallback : live;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not read the live page url; using the requested url");
            return fallback;
        }
    }

    private async Task DisposePreparedPageAsync()
    {
        var page = _preparedPage;
        _preparedPage = null;
        if (page != null && _browser.IsConnected)
            await _browser.ClosePageAsync(page.TargetId);
    }

    /// <summary>Drops the recorded page reference without closing the browser page.
    /// Used on the captcha hand-off, where the user must keep that page open.</summary>
    private void ForgetPreparedPage() => _preparedPage = null;

    public async Task<PreparedApplication> PrepareApplicationAsync(Guid masterProfileId, string jobUrl, KnownPosting? knownPosting = null, CancellationToken ct = default)
    {
        var master = await _profileRepo.GetByIdAsync(masterProfileId, ct)
            ?? throw new InvalidOperationException("Master profile not found");

        // ── APP-02 fast path: the posting already came from discovery with its
        // description in hand — no scrape needed. One click → LLM tailoring,
        // no browser navigation at all in the prepare phase.
        var hasKnownJd = !string.IsNullOrWhiteSpace(knownPosting?.DescriptionText)
            && knownPosting!.DescriptionText.Length >= 120;

        // APP-03: the tailoring run is bound to the flow's cancel token.
        // local + cloud both observe it (linked CTS handles the timeout).
        string jobDescription;

        if (hasKnownJd)
        {
            jobDescription = knownPosting!.DescriptionText;
        }
        else
        {
            jobDescription = await ScrapeJobDescriptionAsync(jobUrl, ct);
        }

        // Step 2: Tailor resume
        // APP-15 resume/retry policy: if a TailoredProfile already exists for
        // the same master profile + URL (e.g. after a captcha hand-off or a
        // failed fill), REUSE it — no LLM spin-up, no new DB row.
        TailoredProfile tailored;
        var existingForUrl = (await _tailoredRepo.GetByMasterProfileIdAsync(masterProfileId, ct))
            .Where(t => t.JobUrl == jobUrl)
            .OrderByDescending(t => t.CreatedAt)
            .FirstOrDefault();

        var reused = existingForUrl is not null;
        if (!reused)
        {
            try
            {
                tailored = await _tailoring.TailorAsync(masterProfileId, jobUrl, jobDescription, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // User cancel mid-tailoring: clean up the held page and surface.
                await DisposePreparedPageAsync();
                throw;
            }
        }
        else
        {
            tailored = existingForUrl!;
            _log.LogInformation("Reusing existing tailored profile {Id} for {JobUrl} (no LLM run)", tailored.Id, jobUrl);
        }

        // APP-02: discovery already knows the company/title; the heuristic
        // extraction inside the tailor step is a fallback for postings we
        // surfaced ourselves.
        if (knownPosting is not null)
        {
            if (string.IsNullOrWhiteSpace(tailored.Company))
                tailored.Company = knownPosting.Company;
            if (string.IsNullOrWhiteSpace(tailored.JobTitle))
                tailored.JobTitle = knownPosting.JobTitle;
        }

        // Step 3: Generate PDF
        if (tailored.SafetyResult.Passed)
        {
            var pdfBytes = _pdfGenerator.Generate(tailored);
            // Shared with TemplateEngine (the upload reader) so the paths always match;
            // the untrusted Company/JobTitle are sanitized inside ResumeFilePath.
            var pdfPath = ResumeFilePath.For(tailored.TailoredData.Name, tailored.Company, tailored.JobTitle);
            Directory.CreateDirectory(Path.GetDirectoryName(pdfPath)!);
            await File.WriteAllBytesAsync(pdfPath, pdfBytes, ct);

            // APP-10: a cover letter beside the resume when one was generated
            // (the user reads it there if the site's upload accepts two files).
            if (!string.IsNullOrWhiteSpace(tailored.CoverLetterText))
            {
                var letterPath = Path.ChangeExtension(pdfPath, ".cover-letter.txt");
                await File.WriteAllTextAsync(letterPath, tailored.CoverLetterText, ct);
            }
        }

        return new PreparedApplication(tailored, jobDescription);
    }

    /// <summary>APP-16: the debug port finally read from settings (was dead config).</summary>
    internal int DebugPortOrDefault()
    {
        var raw = _settings.ChromeDebuggingPort;
        if (int.TryParse(raw, out var port) && port is > 0 and <= 65535)
            return port;
        return 9222;
    }

    /// <summary>
    /// Extracted from PrepareApplicationAsync: scrape a JD through the CDP
    /// browser (with the session-continuity guarantees of APP-03), returning
    /// "" on failure instead of failing the whole flow.
    /// </summary>
    private async Task<string> ScrapeJobDescriptionAsync(string jobUrl, CancellationToken ct)
    {
        var browserType = _browserLauncher.GetSelectedBrowserType() ?? BrowserType.Chrome;
        if (!await _browserLauncher.IsRunningWithDebuggingAsync(browserType, DebugPortOrDefault()))
        {
            var launched = await _browserLauncher.LaunchAsync(browserType, DebugPortOrDefault());
            if (!launched)
            {
                throw new InvalidOperationException("Could not launch browser. Please ensure a supported browser is installed and try again.");
            }
        }

        string jobDescription = "";
        if (!int.TryParse(_settings.ChromeDebuggingPort, out var debugPort) || debugPort <= 0)
            debugPort = 9222;
        var connected = await _browser.ConnectAsync(debugPort, ct);

        if (!connected)
        {
            _log.LogWarning("Could not connect to browser for {JobUrl}; tailoring will run with empty job description", jobUrl);
            return jobDescription;
        }

        string? targetId = null;
        try
        {
            targetId = await _browser.CreatePageAsync(ct);
            if (targetId != null)
            {
                await _browser.AttachToPageAsync(targetId, ct);
                await _browser.NavigateAsync(jobUrl, ct);
                jobDescription = await _browser.GetPageTextAsync(ct);

                // APP-03: keep the page + the connection for the submit
                // phase. This saves a second full page navigation per
                // application; the page is consumed or cleaned up there.
                _preparedPage = new PreparedPage(CanonicalFor(jobUrl), targetId);
            }
            else
            {
                _log.LogWarning("Failed to create CDP page for {JobUrl}; tailoring will run with empty job description", jobUrl);
            }
        }
        catch (OperationCanceledException)
        {
            // User cancel mid-navigation: mirror the WS-close behavior the
            // old flow had, but still avoid leaving an orphan page behind.
            if (targetId != null)
                await _browser.ClosePageAsync(targetId);
            await _browser.CloseAsync(CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to fetch job description from {JobUrl}; tailoring will run with empty job description", jobUrl);
            if (targetId != null && _browser.IsConnected)
                await _browser.ClosePageAsync(targetId); // half-fetched page: don't hold it open
        }

        return jobDescription;
    }

    public async Task<ApplicationLog> SubmitApplicationAsync(
        Guid tailoredProfileId,
        ExecutionMode mode,
        Func<string, Task<bool>> onConfirmationRequired,
        GhostScoreSnapshot? ghostScore = null,
        Func<string, Task<bool>>? onDuplicateDetected = null,
        CancellationToken ct = default)
    {
        var tailored = await _tailoredRepo.GetByIdAsync(tailoredProfileId, ct)
            ?? throw new InvalidOperationException($"Tailored profile {tailoredProfileId} not found.");

        // ── APP-04 duplicate guard ──────────────────────────────────────
        // Consult the ledger BEFORE any browser work: a completed submission
        // to the same posting is a blocked re-submit unless the user,
        // explicitly prompted, says otherwise. Nothing here touches the
        // browser, so a duplicate never even launches.
        var priorLogs = await _logRepo.GetAllWithoutScreenshotsAsync(ct);
        var (blocked, duplicateMessage) = DuplicateApplyCheck.Evaluate(
            priorLogs, tailored.JobUrl, tailored.Company, tailored.JobTitle,
            _settings.DuplicateApplyWindowDays, DateTime.UtcNow);

        if (blocked)
        {
            var overrideConfirmed = onDuplicateDetected is not null
                && await onDuplicateDetected(duplicateMessage);

            if (!overrideConfirmed)
            {
                var skipLog = new ApplicationLog
                {
                    TailoredProfileId = tailoredProfileId,
                    JobUrl = tailored.JobUrl,
                    JobTitle = tailored.JobTitle,
                    Company = tailored.Company,
                    Mode = mode,
                    Status = ApplicationStatus.DuplicateSkipped,
                    ErrorMessage = duplicateMessage,
                    GhostRiskScore = ghostScore?.RiskScore,
                    GhostRiskBand = ghostScore?.Band,
                    StartedAt = DateTime.UtcNow,
                    CompletedAt = DateTime.UtcNow
                };
                await _logRepo.AddAsync(skipLog, ct);
                _log.LogInformation("Duplicate submission to {Url} blocked ({Message})", tailored.JobUrl, duplicateMessage);
                return skipLog;
            }

            _log.LogInformation("Duplicate detected for {Url} but the user chose to apply anyway", tailored.JobUrl);
        }

        var log = new ApplicationLog
        {
            TailoredProfileId = tailoredProfileId,
            JobUrl = tailored.JobUrl,
            JobTitle = tailored.JobTitle,
            Company = tailored.Company,
            Mode = mode,
            Status = ApplicationStatus.InProgress,
            GhostRiskScore = ghostScore?.RiskScore,
            GhostRiskBand = ghostScore?.Band
        };

        await _logRepo.AddAsync(log, ct);

        // Review fix (#4): set inside the gate wrapper when a submit is
        // approved (human or policy) so the catch below can tell a
        // pre-approval failure (honest Failed) from a post-approval one
        // (ambiguous — park for the human, never Failed).
        var submitApproved = false;

        try
        {
            // Ensure browser is running
            var browserType = _browserLauncher.GetSelectedBrowserType() ?? BrowserType.Chrome;
            if (!await _browserLauncher.IsRunningWithDebuggingAsync(browserType, DebugPortOrDefault()))
            {
                var launched = await _browserLauncher.LaunchAsync(browserType, DebugPortOrDefault());
                if (!launched)
                {
                    log.Status = ApplicationStatus.Failed;
                    log.ErrorMessage = "Could not launch browser. Please ensure a supported browser is installed.";
                    await _logRepo.UpdateAsync(log, ct);
                    return log;
                }
            }

            // Safety check: anomalies trigger Safe Mode
            if (mode == ExecutionMode.Stealth && (tailored.SafetyResult?.Passed == false))
            {
                log.Mode = ExecutionMode.Safe;
                log.Status = ApplicationStatus.SafeModeStopped;
                await onConfirmationRequired("Safety check failed. Switching to Safe Mode. Please review the tailored resume before proceeding.");
                await _logRepo.UpdateAsync(log, ct);
                return log;
            }

            // Audit fix: in Full-Auto nobody is watching, so a safety-flagged
            // resume (including the LLM-timeout fallback that returns the
            // original unchanged and FAILS the check) used to sail straight
            // through the auto-approving gate. A flagged resume parks as an
            // honest failure instead: the queue shows the note, and the retry
            // re-uses the prepared profile so nothing is lost — but nothing is
            // sent until the user has looked at the resume.
            if (mode == ExecutionMode.FullAuto && (tailored.SafetyResult?.Passed == false))
            {
                log.Status = ApplicationStatus.Failed;
                log.ErrorMessage = "Full-Auto stood down: the tailored resume failed the safety check. Review the tailored resume (and its flags) before running this application.";
                log.VerificationNote = "safety-guardrailed: full-auto stood down";
                await _logRepo.UpdateAsync(log, ct);
                return log;
            }

            // ── Browser page acquisition (APP-03 session continuity) ────────
            var canonicalUrl = CanonicalFor(tailored.JobUrl);
            var reusePage = _preparedPage is not null
                && _browser.IsConnected
                && string.Equals(_preparedPage.CanonicalKey, canonicalUrl, StringComparison.Ordinal);

            if (reusePage)
            {
                _log.LogInformation("Reusing the prepared page for {Url} (no second navigation)", tailored.JobUrl);
            }
            else
            {
                // A stale or different-URL prepared page is abandoned: close it
                // so we don't orphan browser tabs, then take the fresh path.
                await DisposePreparedPageAsync();
            }

            if (!reusePage)
            {
                if (!await _browser.ConnectAsync(DebugPortOrDefault(), ct))
                {
                    log.Status = ApplicationStatus.Failed;
                    log.ErrorMessage = "Could not connect to Chrome.";
                    await _logRepo.UpdateAsync(log, ct);
                    return log;
                }

                var targetId = await _browser.CreatePageAsync(ct);
                if (targetId != null)
                {
                    await _browser.AttachToPageAsync(targetId, ct);

                    // Record the fresh page too (not just prepare-phase pages):
                    // without this, a fresh navigation per application was never
                    // tracked and never closed — an orphan tab per submission.
                    _preparedPage = new PreparedPage(canonicalUrl, targetId);
                }

                await _browser.NavigateAsync(tailored.JobUrl, ct);
            }

            // Capture before screenshot (honors the CaptureScreenshots opt-out)
            if (_settings.CaptureScreenshots)
                log.BeforeScreenshot = await _browser.CaptureScreenshotAsync(ct);

            // Human-verification hand-off (constraint: surfaced, never fought).
            // Rate limits share the CAPTCHA contract (audit fix: they were
            // missing entirely, and the phrase-level pre-check only ran once).
            if (await _browser.DetectRateLimitAsync(ct))
            {
                log.Status = ApplicationStatus.RequiresCaptcha;
                log.VerificationNote = "the site is rate-limiting or blocking access";
                await _logRepo.UpdateAsync(log, ct);
                await onConfirmationRequired("The site is rate-limiting access right now. Envoy doesn't push through those. Try again later, or finish this one by hand in the browser.");
                return log;
            }

            // CAPTCHA check
            if (await _browser.DetectCaptchaAsync(ct))
            {
                log.Status = ApplicationStatus.RequiresCaptcha;
                await onConfirmationRequired("CAPTCHA detected. Envoy doesn't solve those. Finish it in the browser, then run the application again.");
                await _logRepo.UpdateAsync(log, ct);
                return log;
            }

            // Match template — against the page's FINAL url (review fix #3):
            // redirects between navigation and the form change which board
            // template (and which classifier verdict) actually applies.
            var liveUrl = await LivePageUrlOrFallbackAsync(tailored.JobUrl, ct);
            var template = _templates.MatchTemplate(liveUrl);
            if (template == null)
            {
                // APP-09: no hand template → the generic field mapper covers the
                // page. Envoy fills what it safely can; the human completes the
                // rest and SENDS. Never invented values, never auto-submit.
                var generic = await _genericFiller.FillAsync(tailored, tailored.TailoredData, ct);

                log.SiteTemplateId = "generic-fill";
                log.RequiredFieldCount = generic.FieldCount;
                log.FilledFieldCount = generic.FilledCount;
                log.VerificationNote = generic.NeedsHuman.Count > 0
                    ? "needs human: " + string.Join("; ", generic.NeedsHuman.Take(8))
                    : "generic fill complete";

                log.Status = ApplicationStatus.NeedsUserSubmit;
                await _logRepo.UpdateAsync(log, ct);

                var summary = $"Auto-fill done: {generic.FilledCount} of {generic.FieldCount} fields filled." +
                    (generic.NeedsHuman.Count > 0
                        ? $" Finish these by hand: {string.Join(", ", generic.NeedsHuman.Take(6))}" +
                          (generic.NeedsHuman.Count > 6 ? $" (+{generic.NeedsHuman.Count - 6} more)" : "") + "."
                        : "") +
                    " Review the form in the browser and click the site's Submit yourself; nothing is sent by Envoy here.";
                await onConfirmationRequired(summary);

                // Wave 14 (the learning loop): whatever the user typed by hand
                // into the needs-human fields goes back into the answer bank —
                // the next application with the same questions maps itself.
                // Never breaks the fill outcome on harvest failure.
                try
                {
                    if (_answerBank is not null && generic.NeedsHumanFields.Count > 0)
                    {
                        var learned = await _genericFiller.HarvestUserAnswersAsync(generic.NeedsHumanFields, ct);
                        foreach (var (question, answer) in learned)
                            await _answerBank.AddOrUpdateAsync(question, answer, ct);
                        if (learned.Count > 0)
                            _log.LogInformation("Learned {Count} stored answer(s) from the user's hand-filled pass", learned.Count);
                    }
                }
                catch (Exception harvestEx)
                {
                    _log.LogWarning(harvestEx, "Answer harvest failed (ignored)");
                }

                return log;
            }

            log.SiteTemplateId = template.Id;

            // ── APP-12: the gate wrapper ─────────────────────────────────
            // The gate decides: Full-Auto auto-approves ONLY when the policy
            // allows this posting (company ATS + trusted host + window) —
            // aggregator/unknown sites and inhabitants of the human gate stay
            // human. `mode` and the ledger keep the record honest either way.
            //
            // Review fix (#3): the policy is judged against the page's FINAL
            // url, not the url we navigated to — an ATS posting that redirects
            // to an aggregator/interstitial is no longer auto-approved on the
            // strength of the pre-navigation host (the reverse direction
            // stays conservative: copilot-only).
            //
            // Review fix (#4): the wrapper records WHEN a submit was approved
            // (human or policy) so the outer catch can tell a PRE-approval
            // failure (honest Failed — nothing was sent) from a POST-approval
            // one (ambiguous — park for the human, never Failed).
            var logsForPolicy = Append(log, priorLogs);
            var autoApprovesGate = mode == ExecutionMode.FullAuto
                && FullAutoPolicy.IsAllowed(liveUrl, _settings, logsForPolicy, DateTime.UtcNow);

            if (autoApprovesGate)
            {
                log.VerificationNote = "full-auto: policy-approved submission (final url: " + liveUrl + ")";
                _log.LogInformation("Full-Auto submitting {Url} (policy allowed on the final page url)", liveUrl);
            }

            Func<string, Task<bool>> gate = async msg =>
            {
                if (autoApprovesGate)
                {
                    submitApproved = true;
                    return true;
                }
                log.Status = ApplicationStatus.SafeModeStopped;
                await _logRepo.UpdateAsync(log, ct);

                var approved = await onConfirmationRequired(msg);
                // A "no" at the gate is a deliberate decision by a human who just
                // read the evidence — record it as its own status, distinct from
                // the safety-check auto-halt that shares this callback shape.
                if (approved)
                    submitApproved = true;
                log.Status = approved
                    ? ApplicationStatus.InProgress
                    : ApplicationStatus.DeclinedByUser;
                await _logRepo.UpdateAsync(log, ct);
                return approved;
            };

            var run = await _templates.ExecuteTemplateAsync(template, _browser, tailored, gate, ct);

            // Review pass 4 (#2b): a DECLINED click AFTER a real send is
            // housekeeping (the user closed a later prompt), not a refusal —
            // recording "Declined" on a sent application invited a duplicate.
            // Fall through to the normal completion flow; the post-submit
            // challenge check below still applies.
            if (run.SubmitClicked == true && log.Status == ApplicationStatus.DeclinedByUser)
            {
                log.Status = ApplicationStatus.InProgress;
            }

            // ── APP-05: honest completion ───────────────────────────────────
            log.RequiredFieldCount = run.RequiredTotal;
            log.FilledFieldCount = run.RequiredTotal - run.RequiredMissing;

            if (run.RequiredMissing > 0 || (run.RequiredTotal > 0 && run.SkippedCount > 0 && run.RequiredTotal == run.RequiredMissing))
            {
                // The engine skipped required fields (element missing, unknown
                // profile field, missing file). A "Completed" here would be a
                // lie; fail with what actually happened.
                log.Status = ApplicationStatus.Failed;
                log.ErrorMessage = $"Filled {run.RequiredTotal - run.RequiredMissing} of {run.RequiredTotal} required fields " +
                                   $"({run.SkippedCount} step(s) skipped). The page likely changed or the profile is missing data; " +
                                   "try again, or check the template/profile.";
                log.VerificationNote = "required-missing: " + run.RequiredMissing;

                // Final screenshot still valuable for diagnosis
                if (_settings.CaptureScreenshots)
                    log.AfterScreenshot = await _browser.CaptureScreenshotAsync(ct);
                return log;
            }

            // Final screenshot (honors the CaptureScreenshots opt-out)
            if (_settings.CaptureScreenshots)
                log.AfterScreenshot = await _browser.CaptureScreenshotAsync(ct);

            if (log.Status != ApplicationStatus.SafeModeStopped
                && log.Status != ApplicationStatus.DeclinedByUser)
            {
                // Honest completion (deepened): a template run only earns
                // "Completed" when the submit click actually happened. The old
                // path let a run whose submit element could not be found finish
                // as Completed — a phantom submission that then permanently
                // blocked the real retry through the duplicate guard.
                if (run.SubmitClicked != true)
                {
                    log.Status = ApplicationStatus.Failed;
                    // Review fix (#1) wording: do not claim "Nothing was sent"
                    // categorically, and NEVER invite a second application
                    // before the human has checked the page — a send may have
                    // landed that the evidence cannot attest to.
                    log.ErrorMessage = "The run ended without a confirmed submit click. " +
                                       "Check the posting page in the browser FIRST: if the application actually went through, do not run it again; " +
                                       "if it did not go through, either submit by hand or re-run after checking the template/profile.";
                    log.VerificationNote = "submit click unconfirmed";
                }
                else
                {
                    // Constraint-3 audit fix: a bot-check or rate-limit that
                    // appears AFTER the submit click is a hand-off — it used to
                    // book a Completed application (at best "unverified").
                    if (await _browser.DetectCaptchaAsync(ct) || await _browser.DetectRateLimitAsync(ct))
                    {
                        log.Status = ApplicationStatus.RequiresCaptcha;
                        log.VerificationNote = "a human-verification or rate-limit page appeared after the submit click — finish in the browser, then re-run the application";
                        return log;
                    }

                    log.Status = ApplicationStatus.Completed;
                    log.VerifiedSubmission = run.VerifyPassed;
                    if (run.VerifyNote is not null)
                        log.VerificationNote = run.VerifyNote;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // A cancel mid-submit is AMBIGUOUS: the click may or may not have
            // happened, so claiming Failed (invites a resubmit → a real double
            // application) and claiming Completed (a lie) are both wrong. Park
            // it for the human: the queue maps NeedsUserSubmit to
            // NeedsUserSend, the standalone Apply flow shows the same
            // "yours to send" state.
            log.Status = ApplicationStatus.NeedsUserSubmit;
            log.ErrorMessage = "The run was cancelled while the submit was in flight. Check the posting page in the browser before applying again.";
        }
        catch (Exception ex)
        {
            // Review fix (#4): a POST-approval exception (screenshot, verify,
            // challenge re-check, transport) is AMBIGUOUS — the submit click
            // may already have landed on the ATS. Recording Failed there
            // invites a resubmit and a real duplicate. Pre-approval
            // exceptions are honest Failed: nothing was attempted.
            if (submitApproved)
            {
                log.Status = ApplicationStatus.NeedsUserSubmit;
                log.ErrorMessage = $"The run was interrupted after the submit was approved ({ex.Message}). Check the posting page in the browser before applying again.";
            }
            else
            {
                log.Status = ApplicationStatus.Failed;
                log.ErrorMessage = ex.Message;
            }
        }
        finally
        {
            // Keep the page open when the human still needs it: a captcha
            // hand-off, the generic-fill "press the site's Submit" state, a
            // declined gate (leave the filled form for manual review), and a
            // safety stop. In every other case the page is consumed (or
            // abandoned) and can be closed.
            if (log.Status is ApplicationStatus.RequiresCaptcha
                or ApplicationStatus.NeedsUserSubmit
                or ApplicationStatus.DeclinedByUser
                or ApplicationStatus.SafeModeStopped)
            {
                ForgetPreparedPage();
            }
            else
            {
                try { await DisposePreparedPageAsync(); }
                catch { /* cleanup must never mask the real outcome */ }
            }

            // Review pass 2 (#4): the outcome has already been decided by the
            // catch above — cleanup/persist failures here must NEVER replace
            // it with an exception (the queue would map the throw to Failed
            // even though the submit may have landed).
            log.CompletedAt = DateTime.UtcNow;
            try
            {
                await _logRepo.UpdateAsync(log, CancellationToken.None);
            }
            catch (Exception persistEx)
            {
                _log.LogWarning(persistEx, "Final application-log persist failed; the in-memory outcome stands (returned to the caller)");
            }
            try
            {
                await _browser.CloseAsync(CancellationToken.None);
            }
            catch { /* cleanup must never mask the real outcome */ }
        }

        await RecordLedgerEventAsync(log, ghostScore);

        return log;
    }

    private static List<ApplicationLog> Append(ApplicationLog extra, List<ApplicationLog> existing)
    {
        // The just-started InProgress row isn't on disk yet; appending it
        // locally keeps the policy's trust count total.
        var copy = existing.ToList();
        copy.Add(extra);
        return copy;
    }

    // The scoreboard ledger is bookkeeping — failing to record it must never
    // change the outcome of a submit flow that already ran.
    private async Task RecordLedgerEventAsync(ApplicationLog log, GhostScoreSnapshot? ghostScore)
    {
        try
        {
            var jobEvent = JobEvent.FromApplication(log, ghostScore);
            if (jobEvent != null)
                await _eventRepo.AddAsync(jobEvent, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to record scoreboard event for application {LogId}", log.Id);
        }
    }
}
