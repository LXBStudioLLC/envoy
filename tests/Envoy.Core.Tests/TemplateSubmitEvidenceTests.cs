using Envoy.Core.Models;
using Envoy.Core.Services;
using Xunit;

namespace Envoy.Core.Tests;

/// <summary>
/// Review fixes #1 and #5 (both passes) + pass-4 refinements (#2/#3/#4):
/// - the gate cannot depend on the action NAME: submit-worded plain clicks
///   AND send-capable clicks inside the structured send window (after form
///   data began, or in a click-only template) are gated in code — NOT keyed
///   to the terminal interaction, which moves whenever anything follows the
///   send (share clicks, declined "Done", missing elements);
/// - evidence is submit-SEMANTIC (word match only; a required mid-form
///   Continue is gated but manufactures no evidence) and sticky once true;
/// - a declined click AFTER a real send is recorded as sent (the repair is
///   in the orchestrator; the engine preserves the evidence);
/// - a select step that navigates the page stops the run with evidence
///   unset — the send state is unknown, never claimed.
/// </summary>
public sealed class TemplateSubmitEvidenceTests
{
    private sealed class Browser : IPageInteractor
    {
        public int ClickCount { get; private set; }
        public List<string> Prompts { get; } = new();
        public string PageUrl { get; set; } = "https://example.com/apply";
        public string PageText { get; set; } = "";
        public bool MissingElement { get; set; }

        /// <summary>After this many successful clicks, lookups go missing (for sticky-on-miss tests).</summary>
        public int ClicksBeforeMissing { get; set; } = int.MaxValue;

        /// <summary>When true, a successful select option change also navigates the page.</summary>
        public bool NavigateOnSelect { get; set; }

        public Task<string?> QuerySelectorAsync(string selector, CancellationToken ct = default) =>
            Task.FromResult(MissingElement || ClickCount >= ClicksBeforeMissing ? null : "node-1");
        public Task<List<string>> QuerySelectorAllAsync(string selector, CancellationToken ct = default) =>
            Task.FromResult(MissingElement || ClickCount >= ClicksBeforeMissing ? new List<string>() : new List<string> { "node-1" });
        public Task FocusAsync(string nodeId, CancellationToken ct = default) => Task.CompletedTask;
        public Task TypeTextAsync(string nodeId, string text, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClickAsync(string nodeId, CancellationToken ct = default) { ClickCount++; return Task.CompletedTask; }
        public Task SetFileInputAsync(string nodeId, string filePath, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> SelectOptionByCssAsync(string selector, string optionText, CancellationToken ct = default)
        {
            if (NavigateOnSelect) PageUrl = "https://example.com/submitted";
            return Task.FromResult(!MissingElement);
        }
        public Task<string> GetPageTextAsync(CancellationToken ct = default) => Task.FromResult(PageText);
        public Task<string?> GetPageUrlAsync(CancellationToken ct = default) => Task.FromResult<string?>(PageUrl);
        public Task<byte[]> CaptureScreenshotAsync(CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task<bool> DetectCaptchaAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task NavigateAsync(string url, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class CannedProfile : TailoredProfile
    {
        public CannedProfile()
        {
            MasterProfileId = Guid.NewGuid();
            JobUrl = "https://example.com/apply";
            Company = "c";
            JobTitle = "t";
            JobDescriptionText = new string('d', 150);
            TailoredData = new MasterProfile { Name = "Mary Ann Smith", Email = "mary@example.com" };
        }
    }

    private static TemplateEngine Engine() =>
        new(Path.Combine(Path.GetTempPath(), "envoy-no-templates-" + Guid.NewGuid()), elementLocator: null);

    private static async Task<TemplateRunResult> Run(Browser browser, TemplateStep[] steps, Func<string, Task<bool>> gate)
    {
        var template = new SiteTemplate { Id = "t", Name = "t", UrlMatch = "example.com/*" };
        template.Steps.AddRange(steps);
        return await Engine().ExecuteTemplateAsync(template, browser, new CannedProfile(), gate);
    }

    [Theory]
    [InlineData("#submit_app", null, true)]
    [InlineData("button[type='submit']", null, true)]
    [InlineData(null, "Submit application", true)]
    [InlineData(null, "Send application", true)]
    [InlineData("#finalize-btn", null, true)]
    [InlineData("button[aria-label='Apply now']", null, false)]
    public void SubmitLikeDetection_KeysOffTheWords(string? selector, string? description, bool expected)
    {
        var step = new TemplateStep { Action = "click", Selector = selector, Description = description };
        Assert.Equal(expected, TemplateEngine.IsSubmitLike(step));
    }

    [Fact]
    public async Task FingerprintTypeSubmit_CountsAsSubmitLike()
    {
        var browser = new Browser();
        var prompted = 0;
        var run = await Run(browser, new[]
        {
            new TemplateStep
            {
                Action = "click",
                Selector = "#apply-final",
                Fingerprint = new Fingerprint { Tag = "button", Attributes = new Dictionary<string, string> { ["type"] = "submit" } }
            }
        }, _ => { prompted++; return Task.FromResult(true); });

        Assert.Equal(1, prompted); // gated in code
        Assert.True(run.SubmitClicked);
    }

    [Fact]
    public async Task SendBeforeAFill_IsGatedAndEvidenced()
    {
        // Pass-4 fill-window: the template begins with a submit-worded click.
        var browser = new Browser();
        var prompted = 0;
        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "click", Selector = "#submit_app", Description = "Send it" }
        }, _ => { prompted++; return Task.FromResult(true); });

        Assert.Equal(1, prompted);
        Assert.True(run.SubmitClicked);
    }

    [Fact]
    public async Task ClickOnlyTemplate_GatesEveryPlainClick()
    {
        // Review pass 4 (#2a): a send followed by an unrelated click — under
        // the old terminal rule the send was ungated and the share got the
        // gate. In a click-only template EVERY plain click is send-capable.
        var browser = new Browser();
        var prompts = new List<string>();

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "click", Selector = "#real-send" },
            new TemplateStep { Action = "click", Selector = "#share", Description = "Share on social" }
        }, msg => { prompts.Add(msg); return Task.FromResult(true); });

        Assert.Equal(2, prompts.Count);
        Assert.Equal(2, browser.ClickCount);
        Assert.True(run.SubmitClicked); // sticky: the real send clicked first
    }

    [Fact]
    public async Task DeclinedClickAfterSend_KeepsEvidenceTrue()
    {
        // Review pass 4 (#2b): approve the submit, decline a later "Done" —
        // the engine returns early BUT the evidence stays true so the
        // orchestrator repair can record the run as sent, never Declined.
        var browser = new Browser();
        var gateCalls = 0;

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "conditional_click", Selector = "#send", Description = "Submit application", Required = true },
            new TemplateStep { Action = "click", Selector = "#done", Description = "Done" }
        }, _ => { gateCalls++; return Task.FromResult(gateCalls == 1); });

        Assert.Equal(2, gateCalls);
        Assert.Equal(1, browser.ClickCount); // "Done" was declined: never clicked
        Assert.True(run.SubmitClicked);
    }

    [Fact]
    public async Task OpenFormThenFills_NeverClaimsSubmitted()
    {
        // Review pass 4 (#3): a template that opens the form and fills it,
        // leaving the send to the human — the OPEN click happens BEFORE any
        // form data, so it is not send-capable: no gate, no evidence. The
        // orchestrator's unconfirmed-submit refusal (not a phantom
        // Completed) is what such a run earns.
        var browser = new Browser();

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "click", Selector = "#open-form", Description = "Apply now" },
            new TemplateStep { Action = "fill", Selector = "#email", FieldId = "email", Required = true },
            new TemplateStep { Action = "upload", Selector = "input[type='file']", ValueFrom = "generated_pdf_path", Required = true }
        }, _ => Task.FromResult(true));

        Assert.Empty(browser.Prompts);
        Assert.Equal(1, browser.ClickCount);
        Assert.Null(run.SubmitClicked);
    }

    [Fact]
    public async Task PlainClickAfterFillIsGated_ContinueAfterFillIsNot()
    {
        // The bundled Indeed shape: email fill, then a CONTINUE click (safe
        // navigation wording: ungated), then the word-matched submit (gated).
        var browser = new Browser();
        var prompts = new List<string>();

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "fill", Selector = "#email", FieldId = "email", Required = true },
            new TemplateStep { Action = "click", Selector = "#continue", Description = "Continue to review" },
            new TemplateStep { Action = "conditional_click", Selector = "#submit", Description = "Submit Indeed application", Required = true }
        }, msg => { prompts.Add(msg); return Task.FromResult(true); });

        Assert.Single(prompts); // only the submit decision
        Assert.Equal(2, browser.ClickCount);
        Assert.True(run.SubmitClicked);
    }

    [Fact]
    public async Task RequiredContinueEvidence_StaysNull()
    {
        // Pass-2 review (#5) pin, refined pass 4: a REQUIRED mid-form
        // conditional_click "Continue" is gated (a decision step) but
        /// manufactures no submit evidence.
        var browser = new Browser();
        var prompts = new List<string>();

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "conditional_click", Description = "Continue to review", Selector = "#next-step", Required = true }
        }, msg => { prompts.Add(msg); return Task.FromResult(true); });

        Assert.Single(prompts); // the decision gate still fires
        Assert.Null(run.SubmitClicked);
        Assert.Equal(1, browser.ClickCount);
    }

    [Fact]
    public async Task SubmitEvidence_IsSticky_WhenALaterContinueClicks()
    {
        var browser = new Browser();

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "conditional_click", Selector = "#submit", Required = true },
            new TemplateStep { Action = "conditional_click", Description = "Continue", Selector = "#next" }
        }, _ => Task.FromResult(true));

        Assert.True(run.SubmitClicked);
        Assert.Equal(2, browser.ClickCount);
    }

    [Fact]
    public async Task SubmitEvidence_IsSticky_WhenALaterContinueSkips()
    {
        // The Continue's element goes missing AFTER the real send: the miss
        // branch must not overwrite sticky evidence.
        var browser = new Browser { ClicksBeforeMissing = 1 };

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "conditional_click", Selector = "#submit", Required = true },
            new TemplateStep { Action = "conditional_click", Description = "Continue", Selector = "#next" }
        }, _ => Task.FromResult(true));

        Assert.Equal(1, browser.ClickCount);
        Assert.True(run.SubmitClicked);
    }

    [Fact]
    public async Task SkippedSubmit_KeepsEvidenceFalse()
    {
        var browser = new Browser { MissingElement = true };

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "conditional_click", Selector = "#submit", Required = true }
        }, _ => Task.FromResult(true));

        Assert.False(run.SubmitClicked);
    }

    [Fact]
    public async Task SelectThatNavigates_StopsTheRunWithUnsetEvidence()
    {
        // Review pass 4 (#4): a select wired to the form's submit() is an
        // ungated send path — after the change navigates the page, the run
        // must stop with evidence unset (never Completed) and nothing
        // further filled.
        var browser = new Browser { NavigateOnSelect = true };
        var prompted = 0;

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "select", Selector = "#country", FieldId = "email" },
            new TemplateStep { Action = "fill", Selector = "#phone", FieldId = "phone", Required = true }
        }, _ => { prompted++; return Task.FromResult(true); });

        Assert.Null(run.SubmitClicked);
        Assert.Equal(0, run.FilledCount); // the navigated select is not counted as handled
        Assert.Equal(1, prompted); // the human hand-off fires
    }

    /// <summary>
    /// Review pass 4 pin (the bunded-template prompt matrix): in Copilot mode
    /// each shipped template prompts EXACTLY ONCE (its submit decision) — the
    /// fill-window gate must not add friction to open/apply/continue clicks,
    /// and the submit decision must always gate. Locks the fill-window
    /// semantics against accidental friction or friction removal.
    /// </summary>
    [Theory]
    [InlineData("greenhouse-default.json", 1)]
    [InlineData("lever-default.json", 1)]
    [InlineData("workday-default.json", 2)]
    [InlineData("linkedin-easy-apply.json", 2)]
    [InlineData("indeed-apply.json", 3)]
    public async Task ShippedTemplates_PromptExactlyOnce_AtTheSubmitDecision(string templateFile, int expectedClicks)
    {
        var browser = new Browser();
        var prompts = new List<string>();
        var engine = new TemplateEngine(Path.Combine(AppContext.BaseDirectory, "Templates"));
        var template = engine.MatchTemplate(
            templateFile switch
            {
                "greenhouse-default.json" => "https://boards.greenhouse.io/example/jobs/123",
                "lever-default.json" => "https://jobs.lever.co/example/123",
                "workday-default.json" => "https://wd5.myworkdayjobs.com/example/job/123",
                "linkedin-easy-apply.json" => "https://www.linkedin.com/jobs/view/123",
                _ => "https://www.indeed.com/viewjob?jk=123"
            });

        Assert.NotNull(template);

        var run = await engine.ExecuteTemplateAsync(template!, browser, new CannedProfile(),
            msg => { prompts.Add(msg); return Task.FromResult(true); });

        Assert.Single(prompts);
        Assert.True(run.SubmitClicked);
        Assert.Equal(expectedClicks, browser.ClickCount);
    }
}
