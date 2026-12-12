using Envoy.Core.Models;
using Envoy.Core.Services;
using Xunit;

namespace Envoy.Core.Tests;

/// <summary>
/// Review fixes #1 and #5 (both passes):
/// - the gate cannot depend on the action NAME: submit-worded plain clicks
///   AND the terminal interaction of a template are gated in code;
/// - SubmitClicked evidence is submit-semantic (word match only — a required
///   mid-form Continue is NOT evidence) and sticky once true;
/// - a declined gate never clicks; a missed submit keeps the evidence false.
/// </summary>
public sealed class TemplateSubmitEvidenceTests
{
    private sealed class Browser : IPageInteractor
    {
        public int ClickCount { get; private set; }
        public int PromptCount { get; private set; }
        public string PageUrl { get; set; } = "https://example.com/apply";
        public string PageText { get; set; } = "";
        public bool MissingElement { get; set; }

        public Task<string?> QuerySelectorAsync(string selector, CancellationToken ct = default) =>
            Task.FromResult(MissingElement ? null : "node-1");
        public Task<List<string>> QuerySelectorAllAsync(string selector, CancellationToken ct = default) =>
            Task.FromResult(MissingElement ? new List<string>() : new List<string> { "node-1" });
        public Task FocusAsync(string nodeId, CancellationToken ct = default) => Task.CompletedTask;
        public Task TypeTextAsync(string nodeId, string text, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClickAsync(string nodeId, CancellationToken ct = default) { ClickCount++; return Task.CompletedTask; }
        public Task SetFileInputAsync(string nodeId, string filePath, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> SelectOptionByCssAsync(string selector, string optionText, CancellationToken ct = default) => Task.FromResult(!MissingElement);
        public Task<string> GetPageTextAsync(CancellationToken ct = default) => Task.FromResult(PageText);
        public Task<string?> GetPageUrlAsync(CancellationToken ct = default) => Task.FromResult<string?>(PageUrl);
        public Task<byte[]> CaptureScreenshotAsync(CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task<bool> DetectCaptchaAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task NavigateAsync(string url, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static TemplateEngine Engine() =>
        new(Path.Combine(Path.GetTempPath(), "envoy-no-templates-" + Guid.NewGuid()), elementLocator: null);

    private static async Task<TemplateRunResult> Run(Browser browser, TemplateStep[] steps, Func<string, Task<bool>> gate)
    {
        var template = new SiteTemplate { Id = "t", Name = "t", UrlMatch = "example.com/*" };
        template.Steps.AddRange(steps);
        return await Engine().ExecuteTemplateAsync(template, browser, new TailoredProfile(), gate);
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
    public async Task TerminalPlainClick_IsGated_EvenWithoutSubmitWords()
    {
        // Review pass 2 (#1): a community template that ends its interactions
        // with a plain click on the send control ("Finalize") is gated — the
        // send decision, if any, lives at the terminal interaction.
        var browser = new Browser();
        var prompts = new List<string>();

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "click", Selector = "#open-form" },      // first interaction: no words, NOT terminal → ungated
            new TemplateStep { Action = "click", Selector = "#finalize-btn" }    // terminal interaction → gated
        }, msg => { prompts.Add(msg); return Task.FromResult(true); });

        Assert.Single(prompts); // only the terminal click
        Assert.Equal(2, browser.ClickCount);
        Assert.True(run.SubmitClicked);
    }

    [Fact]
    public async Task NonTerminalPlainClick_IsNotGated_WhenASubmitFollows()
    {
        // The bundled-template shape: "Apply now"/"Continue" plain clicks are
        // NOT the terminal interaction (a conditional_click submit follows) —
        // no gate friction there.
        var browser = new Browser();
        var prompts = new List<string>();

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "click", Selector = "button[aria-label='Apply now']" },
            new TemplateStep { Action = "conditional_click", Selector = "#submit", Required = true }
        }, msg => { prompts.Add(msg); return Task.FromResult(true); });

        Assert.Single(prompts); // only the conditional_click submit decision
        Assert.Equal(2, browser.ClickCount);
        Assert.True(run.SubmitClicked);
    }

    [Fact]
    public async Task PlainClickOnSubmitLikeControl_DecliningDoesNotClick()
    {
        var browser = new Browser();

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "click", Selector = "#submit_app" }
        }, _ => Task.FromResult(false)); // user declines

        Assert.Equal(0, browser.ClickCount);
        Assert.Null(run.SubmitClicked); // declined before any click could happen
    }

    [Fact]
    public async Task RequiredMidFormContinue_IsNotSubmitEvidence()
    {
        // Review pass 2 (#5): required was a bad proxy — a REQUIRED mid-form
        // conditional_click "Continue" must never set the evidence flag that
        // satisfies the orchestrator's Completed invariant.
        var browser = new Browser();

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "conditional_click", Description = "Continue to review", Selector = "#next-step", Required = true }
        }, _ => Task.FromResult(true));

        Assert.Null(run.SubmitClicked);
        Assert.Equal(1, run.FilledCount);
    }

    [Fact]
    public async Task SubmitEvidence_IsSticky_WhenALaterContinueSkips()
    {
        // Submit succeeded, then a mid-form continue's element goes missing:
        // the earlier real submit must not be erased.
        var browser = new Browser();

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "conditional_click", Selector = "#submit", Required = true },
            new TemplateStep { Action = "conditional_click", Description = "Continue", Selector = "#next" }
        }, _ => Task.FromResult(true));

        // NOTE: the continue here is the TERMINAL interaction — it is gated
        // once (safe even though it is labelled a continue; a template author
        // finishing interactions with a gated step is prompted), clicked, and
        // — because it does not read submit-like — it must NOT overwrite the
        // earlier evidence.
        Assert.True(run.SubmitClicked);
        Assert.Equal(2, browser.ClickCount);
    }

    [Fact]
    public async Task SkippedSubmit_KeepsEvidenceFalse()
    {
        var browser = new Browser { MissingElement = true };

        var run = await Run(browser, new[]
        {
            new TemplateStep { Action = "conditional_click", Selector = "#submit", Required = true }
        }, _ => Task.FromResult(true));

        Assert.False(run.SubmitClicked); // the final interaction was the (missing) submit
    }
}
