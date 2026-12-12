using Envoy.Core.Models;
using Envoy.Core.Services;
using Xunit;

namespace Envoy.Core.Tests;

/// <summary>
/// Review-pass fixes (#1/#5): the submit gate cannot depend on the action
/// NAME. A plain "click" whose selector/description/fingerprint reads
/// submit-ish is gated in code and drives the same SubmitClicked evidence;
/// a conditional_click used for a mid-form Continue must never satisfy the
/// orchestrator's Completed invariant; and once true, the flag is sticky.
/// </summary>
public sealed class TemplateSubmitEvidenceTests
{
    private sealed class Browser : IPageInteractor
    {
        public int ClickCount { get; private set; }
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

    private static async Task<TemplateRunResult> RunOne(TemplateStep step, Func<string, Task<bool>> gate)
    {
        var browser = new Browser();
        return await Engine().ExecuteTemplateAsync(
            new SiteTemplate { Id = "t", Name = "t", UrlMatch = "example.com/*", Steps = { step } },
            browser, new TailoredProfile(),
            gate);
    }

    [Theory]
    [InlineData("#submit_app", null, true)]
    [InlineData("button[type='submit']", null, true)]
    [InlineData(null, "Submit application", true)]
    [InlineData("button[aria-label='Apply now']", null, false)]
    [InlineData("#finalize-btn", null, false)]
    public void SubmitLikeDetection_KeysOffTheWords(string? selector, string? description, bool expected)
    {
        var step = new TemplateStep { Action = "click", Selector = selector, Description = description };
        Assert.Equal(expected, TemplateEngine.IsSubmitLike(step));
    }

    [Fact]
    public async Task FingerprintTypeSubmit_CountsAsSubmitLike()
    {
        var step = new TemplateStep
        {
            Action = "click",
            Selector = "#apply-final",
            Fingerprint = new Fingerprint { Tag = "button", Attributes = new Dictionary<string, string> { ["type"] = "submit" } }
        };

        var prompted = 0;
        var run = await RunOne(step, _ => { prompted++; return Task.FromResult(true); });

        Assert.Equal(1, prompted); // gated in code
        Assert.True(run.SubmitClicked);
    }

    [Fact]
    public async Task PlainClickOnSubmitLikeControl_IsGated_AndSetsEvidence()
    {
        var prompted = 0;
        var browser = new Browser();

        var run = await Engine().ExecuteTemplateAsync(
            new SiteTemplate
            {
                Id = "t",
                Name = "t",
                UrlMatch = "example.com/*",
                Steps = { new TemplateStep { Action = "click", Selector = "#submit_app", Description = "Send it" } }
            },
            browser, new TailoredProfile(),
            _ => { prompted++; return Task.FromResult(true); });

        Assert.Equal(1, prompted);
        Assert.Equal(1, browser.ClickCount);
        Assert.True(run.SubmitClicked);
    }

    [Fact]
    public async Task PlainClickOnSubmitLikeControl_DecliningDoesNotClick()
    {
        var browser = new Browser();

        var run = await Engine().ExecuteTemplateAsync(
            new SiteTemplate
            {
                Id = "t",
                Name = "t",
                UrlMatch = "example.com/*",
                Steps = { new TemplateStep { Action = "click", Selector = "#submit_app" } }
            },
            browser, new TailoredProfile(),
            _ => Task.FromResult(false)); // user declines

        Assert.Equal(0, browser.ClickCount);
        Assert.Null(run.SubmitClicked); // declined before any click could happen
    }

    [Fact]
    public async Task PlainNonSubmitClick_IsNotGated()
    {
        // The aggregator-template flow: apply/continue plain clicks carry no
        // submit wording — the human-gate friction must not appear there.
        var prompted = 0;
        var browser = new Browser();

        var run = await Engine().ExecuteTemplateAsync(
            new SiteTemplate
            {
                Id = "t",
                Name = "t",
                UrlMatch = "example.com/*",
                Steps = { new TemplateStep { Action = "click", Selector = "button[aria-label='Apply now']" } }
            },
            browser, new TailoredProfile(),
            _ => { prompted++; return Task.FromResult(true); });

        Assert.Equal(0, prompted);
        Assert.Equal(1, browser.ClickCount);
        Assert.Null(run.SubmitClicked);
    }

    [Fact]
    public async Task ContinueConditionalClick_NeverSetsEvidence()
    {
        var run = await RunOne(
            new TemplateStep { Action = "conditional_click", Description = "Continue to review", Selector = "#next-step" },
            _ => Task.FromResult(true));

        Assert.Null(run.SubmitClicked); // a Continue decision is not a submit
        Assert.Equal(1, run.FilledCount);
    }

    [Fact]
    public async Task SubmitEvidence_IsSticky_WhenALaterContinueSkips()
    {
        // Submit step succeeded (required), then a CONTINUE step's element
        // goes missing: the earlier real submit must not be erased.
        var browser = new Browser();

        var run = await Engine().ExecuteTemplateAsync(
            new SiteTemplate
            {
                Id = "t",
                Name = "t",
                UrlMatch = "example.com/*",
                Steps =
                {
                    new TemplateStep { Action = "conditional_click", Selector = "#submit", Required = true },
                    new TemplateStep { Action = "conditional_click", Description = "Continue", Selector = "#next", RequireConfirmation = true }
                }
            },
            browser, new TailoredProfile(),
            _ => Task.FromResult(true));

        Assert.True(run.SubmitClicked);
    }

    [Fact]
    public async Task SkippedSubmit_KeepsEvidenceFalse()
    {
        var browser = new Browser { MissingElement = true };

        var run = await Engine().ExecuteTemplateAsync(
            new SiteTemplate
            {
                Id = "t",
                Name = "t",
                UrlMatch = "example.com/*",
                Steps = { new TemplateStep { Action = "conditional_click", Selector = "#submit", Required = true } }
            },
            browser, new TailoredProfile(),
            _ => Task.FromResult(true));

        Assert.False(run.SubmitClicked);
    }
}
