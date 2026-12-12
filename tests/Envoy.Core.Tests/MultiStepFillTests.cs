using Envoy.Core.Models;
using Envoy.Core.Services;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Envoy.Core.Tests;

/// <summary>
/// Wave 15 (multi-step generic fill): the filler walks Continue/Next steps
/// (safe words ONLY — never anything submit-adjacent, never the same button
/// twice, at most four passes), fills each step it can, and totals the work
/// honestly across steps.
/// </summary>
public sealed class MultiStepFillTests
{
    private sealed class SequenceEnumerator(List<FormFieldInfo>[] pages) : IFormFieldEnumerator
    {
        private int _call;
        public Task<List<FormFieldInfo>> EnumerateAsync(CancellationToken ct = default) =>
            Task.FromResult(pages[Math.Min(_call++, pages.Length - 1)]);
    }

    /// <summary>Clicks are recorded; the actuator "clicks" exactly the buttons
    /// its scripted nav list offers.</summary>
    private sealed class SteppingActuator(List<(string Text, string Selector)>[] navPages) : IFormFieldActuator
    {
        private int _navCall;
        public List<string> Clicked { get; } = new();

        public Task<bool> FillTextAsync(string selector, string value, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SelectOptionAsync(string selector, string optionText, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SetCheckedAsync(string selector, bool check, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> UploadFileAsync(string selector, string filePath, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> ExistsAsync(string selector, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> ClickByCssAsync(string selector, CancellationToken ct = default) { Clicked.Add(selector); return Task.FromResult(true); }
        public Task<IReadOnlyList<(string Text, string Selector)>> FindNavigationButtonsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<(string, string)>>(navPages[Math.Min(_navCall++, navPages.Length - 1)]);
    }

    private sealed class CannedProvider : ILLMProvider
    {
        public string PlanJson { get; set; } = "{}";
        public string ProviderId => "canned";
        public string DisplayName => "Canned";
        public string Description => "canned plan";
        public bool RequiresApiKey => false;
        public bool IsLocal => true;
        public Task<bool> IsAvailableAsync() => Task.FromResult(true);
        public Task<List<LLMModelInfo>> ListModelsAsync() => Task.FromResult(new List<LLMModelInfo>());
        public Task<string> CompleteAsync(string prompt, string systemPrompt, string? modelId, CancellationToken ct = default) => Task.FromResult(PlanJson);
        public Task<T?> CompleteJsonAsync<T>(string prompt, string systemPrompt, string? modelId, CancellationToken ct = default)
        {
            try { return Task.FromResult(System.Text.Json.JsonSerializer.Deserialize<T>(PlanJson)); }
            catch (System.Text.Json.JsonException) { return Task.FromResult(default(T)); }
        }
    }

    private sealed class StaticBank(IReadOnlyList<AnswerBankEntry> entries) : IAnswerBankRepository
    {
        public Task<List<AnswerBankEntry>> GetAllAsync(CancellationToken ct = default) => Task.FromResult(entries.ToList());
        public Task AddOrUpdateAsync(string q, string a, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static FormFieldInfo TextField(int page, string label) =>
        new(page, "text", label, "#envoy-field-" + page, false, Array.Empty<string>(), "");

    private static GenericFormFiller Filler(IFormFieldEnumerator enumerator, IFormFieldActuator actuator) =>
        new(enumerator, actuator,
            new FormFieldMapper(new OllamaService(new CannedProvider()), new StaticBank(Array.Empty<AnswerBankEntry>())));

    private static TailoredProfile Tailored() => new()
    {
        MasterProfileId = Guid.NewGuid(),
        JobUrl = "https://x.com/1",
        Company = "c",
        JobTitle = "t",
        JobDescriptionText = "A role. " + new string('d', 150),
        TailoredData = new MasterProfile { Name = "Mary Ann Smith", Email = "mary@example.com", Skills = new List<string> { "C#" } }
    };

    [Theory]
    [InlineData("Continue", true)]
    [InlineData("Next step", true)]
    [InlineData("Skip this step", true)]
    [InlineData("Save and continue", true)]
    [InlineData("Submit application", false)]
    [InlineData("Apply now", false)]
    [InlineData("Send", false)]
    public void SafeNavigation_WordsOnly(string text, bool expected)
    {
        Assert.Equal(expected, FormStepNav.IsSafeNavigationText(text));
    }

    [Fact]
    public void SafeNavigation_NeverMatchesSubmitWording_InAnyPosition()
    {
        Assert.False(FormStepNav.IsSafeNavigationText("Continue and submit"));
        Assert.False(FormStepNav.IsSafeNavigationText("Apply & Continue"));
    }

    [Fact]
    public async Task FillAsync_WalksContinueSteps_AndTotalsAcrossPages()
    {
        // Page 1: email (fills) + a Continue; page 2: a "why" box (needs human)
        // + Save and continue; page 3: a zip (unmapped → needs human), no nav.
        var plans = new[]
        {
            """{"fields":[{"index":0,"action":"fill","value_source":"pf:email"}]}""",
            """{"fields":[{"index":0,"action":"needs_human"}]}""",
            """{"fields":[{"index":0,"action":"needs_human"}]}"""
        };

        var mapper = new FormFieldMapper(new OllamaService(new ScriptedProvider(plans)),
            new StaticBank(Array.Empty<AnswerBankEntry>()));

        var enumerator = new SequenceEnumerator(new[]
        {
            new List<FormFieldInfo> { new(0, "email", "Email Address", "#f0", false, Array.Empty<string>(), "") },
            new List<FormFieldInfo> { new(0, "textarea", "Why do you want this role?", "#f1", false, Array.Empty<string>(), "") },
            new List<FormFieldInfo> { new(0, "text", "Zip Code", "#f2", false, Array.Empty<string>(), "") }
        });
        var actuator = new SteppingActuator(new[]
        {
            new List<(string, string)> { ("Continue", "#nav-continue") },
            new List<(string, string)> { ("Save and continue", "#nav-save") },
            new List<(string, string)>()
        });
        var filler = new GenericFormFiller(enumerator, actuator, mapper);

        var result = await filler.FillAsync(Tailored(), Tailored().TailoredData);

        Assert.Equal(2, actuator.Clicked.Count);                    // walked two Continue steps
        Assert.Equal(3, result.FieldCount);                         // email + why + zip
        Assert.Equal(1, result.FilledCount);                        // only the email
        Assert.Contains(result.NeedsHuman, n => n.Contains("Why do you want"));
        Assert.Contains(result.NeedsHuman, n => n.Contains("Zip Code"));
        Assert.Equal(2, result.NeedsHumanFields.Count);             // the two hand-off fields are harvestable
    }

    [Fact]
    public async Task FillAsync_NeverClicksASubmitAdjacentButton()
    {
        var plans = new[] { """{"fields":[{"index":0,"action":"needs_human"}]}""" };
        var mapper = new FormFieldMapper(new OllamaService(new ScriptedProvider(plans)),
            new StaticBank(Array.Empty<AnswerBankEntry>()));

        var enumerator = new SequenceEnumerator(new[]
        {
            new List<FormFieldInfo> { new(0, "text", "Referred by", "#f0", false, Array.Empty<string>(), "") }
        });
        // The page offers ONLY submit-adjacent buttons: the filler must walk none.
        var actuator = new SteppingActuator(new[]
        {
            new List<(string, string)> { ("Submit application", "#nav-submit"), ("Apply now", "#nav-apply") },
            new List<(string, string)>()
        });
        var filler = new GenericFormFiller(enumerator, actuator, mapper);

        await filler.FillAsync(Tailored(), Tailored().TailoredData);

        Assert.Empty(actuator.Clicked);
    }

    /// <summary>Serves the CURRENT scripted plan (each CompleteJsonAsync call pops the next) —
    /// one mapper "LLM pass" per multi-step page.</summary>
    private sealed class ScriptedProvider(string[] plans) : ILLMProvider
    {
        private int _call;
        public string ProviderId => "scripted";
        public string DisplayName => "Scripted";
        public string Description => "scripted";
        public bool RequiresApiKey => false;
        public bool IsLocal => true;
        public Task<bool> IsAvailableAsync() => Task.FromResult(true);
        public Task<List<LLMModelInfo>> ListModelsAsync() => Task.FromResult(new List<LLMModelInfo>());
        public Task<string> CompleteAsync(string prompt, string systemPrompt, string? modelId, CancellationToken ct = default)
            => Task.FromResult(plans[Math.Min(_call, plans.Length - 1)]);
        public Task<T?> CompleteJsonAsync<T>(string prompt, string systemPrompt, string? modelId, CancellationToken ct = default)
            => Task.FromResult(System.Text.Json.JsonSerializer.Deserialize<T>(plans[Math.Min(_call++, plans.Length - 1)]));
    }
}
