using Envoy.Core.Models;
using Envoy.Core.Services;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Envoy.Core.Tests;

/// <summary>
/// Wave 14 (the learning loop): what the user hand-fills on needs-human
/// fields comes back as bank-ready (question, answer) pairs — text from the
/// boxes they typed into, Yes/No from toggles they clicked — and nothing
/// they left empty or too short to ever bank-match.
/// </summary>
public sealed class AnswerHarvestTests
{
    private sealed class FakeEnumerator(List<FormFieldInfo> fields) : IFormFieldEnumerator
    {
        public Task<List<FormFieldInfo>> EnumerateAsync(CancellationToken ct = default) => Task.FromResult(fields);
    }

    private sealed class FakeActuator : IFormFieldActuator
    {
        public Task<bool> FillTextAsync(string s, string v, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SelectOptionAsync(string s, string o, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SetCheckedAsync(string s, bool c, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> UploadFileAsync(string s, string f, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> ExistsAsync(string s, CancellationToken ct = default) => Task.FromResult(false);
        public Task<IReadOnlyList<(string Text, string Selector)>> FindNavigationButtonsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<(string, string)>>(Array.Empty<(string, string)>());
        public Task<bool> ClickByCssAsync(string selector, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class StaticBank(IReadOnlyList<AnswerBankEntry> entries) : IAnswerBankRepository
    {
        public Task<List<AnswerBankEntry>> GetAllAsync(CancellationToken ct = default) => Task.FromResult(entries.ToList());
        public Task AddOrUpdateAsync(string q, string a, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static FormFieldInfo Field(int i, string type, string label, string currentValue) =>
        new(i, type, label, "#envoy-field-" + i, false, Array.Empty<string>(), currentValue);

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

    private static GenericFormFiller NewFiller(params FormFieldInfo[] after) =>
        new(new FakeEnumerator(after.ToList()), new FakeActuator(),
            new FormFieldMapper(new OllamaService(new CannedProvider()), new StaticBank(Array.Empty<AnswerBankEntry>())));

    [Fact]
    public async Task Harvest_ReadsBackTextUserTyped()
    {
        var before = new[] { Field(0, "textarea", "Tell us about your worst debugging experience", "") };
        var after = new[]
        {
            Field(0, "textarea", "Tell us about your worst debugging experience", "  I once deleted prod. It was educational.  "),
            Field(1, "text", "First Name", "Mary") // not a needs-human field: never harvested
        };

        var harvested = await NewFiller(after).HarvestUserAnswersAsync(before);

        var pair = Assert.Single(harvested);
        Assert.Equal("Tell us about your worst debugging experience", pair.Question);
        Assert.Equal("I once deleted prod. It was educational.", pair.Answer); // trimmed
    }

    [Theory]
    [InlineData("checked | on", "Yes")]
    [InlineData("unchecked", "No")]
    public async Task Harvest_ToggleStateReadsBackAsYesNo(string currentValue, string expected)
    {
        var before = new[] { Field(0, "checkbox", "Are you over 18?", "") };
        var after = new[] { Field(0, "checkbox", "Are you over 18?", currentValue) };

        var harvested = await NewFiller(after).HarvestUserAnswersAsync(before);

        Assert.Equal(expected, Assert.Single(harvested).Answer);
    }

    [Fact]
    public async Task Harvest_EmptyOrDisappearedFieldsAreNotLearned()
    {
        var before = new[]
        {
            Field(0, "textarea", "Why do you want this role?", ""),
            Field(1, "text", "Notice period?", "")
        };
        var after = new[]
        {
            Field(0, "textarea", "Why do you want this role?", "  "), // the user skipped it too
            Field(1, "text", "Different question entirely", "Immediate") // re-ordered page: the label is gone
        };

        var harvested = await NewFiller(after).HarvestUserAnswersAsync(before);

        Assert.Empty(harvested);
    }

    [Fact]
    public async Task Harvest_AmbiguousToggleReadsAreNotLearned()
    {
        // "selected" (a mistake state) must NOT become an answer.
        var before = new[] { Field(0, "checkbox", "Are you legally authorized?", "") };
        var after = new[] { Field(0, "checkbox", "Are you legally authorized?", "selected-ish") };

        var harvested = await NewFiller(after).HarvestUserAnswersAsync(before);

        Assert.Empty(harvested);
    }

    [Fact]
    public async Task Harvest_SkipsVeryShortQuestions()
    {
        var before = new[] { Field(0, "text", "ab", "x") }; // too thin to ever bank-match
        var after = new[] { Field(0, "text", "ab", "x") };

        var harvested = await NewFiller(after).HarvestUserAnswersAsync(before);

        Assert.Empty(harvested);
    }
}
